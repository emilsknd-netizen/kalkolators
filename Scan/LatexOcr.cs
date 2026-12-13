using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Kalkolators.Scan;

/// <summary>
/// Reads typeset math (roots, fractions, powers) from an image and returns LaTeX.
/// Uses the LaTeX-OCR model (pix2tex, MIT licence) in the ONNX form published by RapidAI's
/// RapidLaTeXOCR (MIT); the pre-processing and decoding below follow that project's code.
/// Runs entirely on this PC.
/// </summary>
public sealed class LatexOcr : IDisposable
{
    private const int MaxW = 672, MaxH = 192, MinW = 32, MinH = 32;
    private const float Mean = 0.7931f * 255, Std = 0.1738f * 255;
    private const long Bos = 1, Eos = 2;
    private const int MaxTokens = 100;

    private readonly InferenceSession _resizer, _encoder, _decoder;
    private readonly string[] _vocab;
    private readonly object _lock = new();

    private LatexOcr(InferenceSession resizer, InferenceSession encoder, InferenceSession decoder, string[] vocab)
    {
        _resizer = resizer; _encoder = encoder; _decoder = decoder; _vocab = vocab;
    }

    /// <summary>Loads the models built into the app (or from a "Models" folder next to it). Null if they're missing.</summary>
    public static LatexOcr? TryLoad()
    {
        var opts = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        opts.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
        byte[]? Load(string name)
        {
            var asm = Assembly.GetExecutingAssembly();
            using var s = asm.GetManifestResourceStream("Kalkolators.Models." + name);
            if (s != null) { var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray(); }
            var path = Path.Combine(AppContext.BaseDirectory, "Models", name);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        var r = Load("image_resizer.onnx"); var e = Load("encoder.onnx");
        var d = Load("decoder.onnx"); var t = Load("tokenizer.json");
        if (r == null || e == null || d == null || t == null) return null;

        using var doc = JsonDocument.Parse(t);
        var vocabJson = doc.RootElement.GetProperty("model").GetProperty("vocab");
        int size = vocabJson.EnumerateObject().Max(p => p.Value.GetInt32()) + 1;
        var vocab = new string[size];
        foreach (var p in vocabJson.EnumerateObject()) vocab[p.Value.GetInt32()] = p.Name;

        return new LatexOcr(new InferenceSession(r, opts), new InferenceSession(e, opts), new InferenceSession(d, opts), vocab);
    }

    public void Dispose() { _resizer.Dispose(); _encoder.Dispose(); _decoder.Dispose(); }

    /// <summary>Reads the math in a BGRA image region. Null if nothing sensible came out.</summary>
    public string? Read(byte[] bgra, int stride, int x0, int y0, int w, int h)
    {
        // Grey levels 0..255
        var g = new float[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y0 + y) * stride + (x0 + x) * 4;
                g[y * w + x] = 0.299f * bgra[i + 2] + 0.587f * bgra[i + 1] + 0.114f * bgra[i];
            }
        var img = new Gray(g, w, h);

        lock (_lock)
        {
            var input = MinMax(Pad(img));
            if (input == null) return null;
            var tensor = Prepare(input, out _);
            // The resizer model predicts the width at which the formula reads best; repeat until it settles.
            int ww = input.W, hh = input.H; double r = 1;
            for (int it = 0; it < 10; it++)
            {
                hh = Math.Max(1, (int)(hh * r));
                var resized = Resize(input, ww, hh);
                var padded = MinMax(Pad(resized));
                if (padded == null) break;
                tensor = Prepare(padded, out _);
                using var res = _resizer.Run(new[] { NamedOnnxValue.CreateFromTensor("input", tensor) });
                var logits = res.First().AsEnumerable<float>().ToArray();
                int best = 0;
                for (int i = 1; i < logits.Length; i++) if (logits[i] > logits[best]) best = i;
                int newW = (best + 1) * 32;
                if (newW == padded.W) break;
                r = (double)newW / padded.W;
                ww = newW;
            }

            // Encode the image, then write out tokens one at a time.
            using var enc = _encoder.Run(new[] { NamedOnnxValue.CreateFromTensor("input", tensor) });
            var context = enc.First().AsTensor<float>().ToDenseTensor();
            var tokens = new List<long> { Bos };
            for (int step = 0; step < MaxTokens; step++)
            {
                var x = new DenseTensor<long>(tokens.ToArray(), new[] { 1, tokens.Count });
                var mask = new DenseTensor<bool>(Enumerable.Repeat(true, tokens.Count).ToArray(), new[] { 1, tokens.Count });
                using var dec = _decoder.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor("x", x),
                    NamedOnnxValue.CreateFromTensor("mask", mask),
                    NamedOnnxValue.CreateFromTensor("context", context),
                });
                var o = dec.First().AsTensor<float>();
                int vocab = o.Dimensions[2], last = o.Dimensions[1] - 1;
                int bestTok = 0; float bestVal = float.NegativeInfinity;
                for (int v = 0; v < vocab; v++)
                {
                    float val = o[0, last, v];
                    if (val > bestVal) { bestVal = val; bestTok = v; }
                }
                if (bestTok == Eos) break;
                tokens.Add(bestTok);
            }
            if (tokens.Count >= MaxTokens) return null; // ran away: not a formula
            return PostProcess(Detokenize(tokens.Skip(1)));
        }
    }

    // ---------- tokens to text ----------

    private string Detokenize(IEnumerable<long> tokens)
    {
        var sb = new StringBuilder();
        foreach (var t in tokens)
        {
            if (t < 0 || t >= _vocab.Length) continue;
            var s = _vocab[t];
            if (s is "[PAD]" or "[BOS]" or "[EOS]") continue;
            sb.Append(s);
        }
        return sb.ToString().Replace("Ġ", " ").Trim();
    }

    /// <summary>Removes spaces the tokenizer leaves between LaTeX tokens (same rules as LaTeX-OCR).</summary>
    private static string PostProcess(string s)
    {
        const string letter = "[a-zA-Z]", noletter = @"[\W_^\d]";
        var textReg = new Regex(@"(\\(operatorname|mathrm|text|mathbf)\s?\*? {.*?})");
        s = textReg.Replace(s, m => m.Value.Replace(" ", ""));
        while (true)
        {
            string news = Regex.Replace(s, $@"(?!\\ )({noletter})\s+?({noletter})", "$1$2");
            news = Regex.Replace(news, $@"(?!\\ )({noletter})\s+?({letter})", "$1$2");
            news = Regex.Replace(news, $@"({letter})\s+?({noletter})", "$1$2");
            if (news == s) return s;
            s = news;
        }
    }

    // ---------- image preparation (as in LaTeX-OCR) ----------

    private sealed record Gray(float[] P, int W, int H);

    /// <summary>Stretch contrast, make the text dark on white, crop to the text, pad to multiples of 32.</summary>
    private static Gray? Pad(Gray img)
    {
        float min = img.P.Min(), max = img.P.Max();
        if (max - min < 1) return null;
        var d = img.P.Select(v => (v - min) / (max - min) * 255).ToArray();
        bool lightBackground = d.Average() > 128;
        if (!lightBackground) for (int i = 0; i < d.Length; i++) d[i] = 255 - d[i];

        // A dark frame around the crop (a light picture shown on a dark screen) isn't part of the formula:
        // trim edge rows and columns that are mostly dark.
        int fx0 = 0, fy0 = 0, fx1 = img.W - 1, fy1 = img.H - 1;
        bool DarkRow(int y) { int n = 0; for (int x = fx0; x <= fx1; x++) if (d[y * img.W + x] < 128) n++; return n > (fx1 - fx0 + 1) / 2; }
        bool DarkCol(int x) { int n = 0; for (int y = fy0; y <= fy1; y++) if (d[y * img.W + x] < 128) n++; return n > (fy1 - fy0 + 1) / 2; }
        for (bool more = true; more && fx1 - fx0 > 8 && fy1 - fy0 > 8;)
        {
            more = false;
            if (DarkRow(fy0)) { fy0++; more = true; }
            if (DarkRow(fy1)) { fy1--; more = true; }
            if (DarkCol(fx0)) { fx0++; more = true; }
            if (DarkCol(fx1)) { fx1--; more = true; }
        }
        // ...and the thin anti-aliased edge just inside it.
        if (fx0 > 0) fx0 = Math.Min(fx0 + 2, fx1); if (fy0 > 0) fy0 = Math.Min(fy0 + 2, fy1);
        if (fx1 < img.W - 1) fx1 = Math.Max(fx1 - 2, fx0); if (fy1 < img.H - 1) fy1 = Math.Max(fy1 - 2, fy0);

        int x0 = img.W, y0 = img.H, x1 = -1, y1 = -1;
        for (int y = fy0; y <= fy1; y++)
            for (int x = fx0; x <= fx1; x++)
                if (d[y * img.W + x] < 128)
                {
                    if (x < x0) x0 = x; if (x > x1) x1 = x;
                    if (y < y0) y0 = y; if (y > y1) y1 = y;
                }
        if (x1 < 0) return null;
        int cw = x1 - x0 + 1, ch = y1 - y0 + 1;
        int pw = (cw + 31) / 32 * 32, ph = (ch + 31) / 32 * 32;
        var p = new float[pw * ph];
        Array.Fill(p, 255f);
        for (int y = 0; y < ch; y++)
            Array.Copy(d, (y0 + y) * img.W + x0, p, y * pw, cw);
        return new Gray(p, pw, ph);
    }

    /// <summary>Shrink to fit 672×192; pad up to 32×32.</summary>
    private static Gray? MinMax(Gray? img)
    {
        if (img == null) return null;
        double ratio = Math.Max((double)img.W / MaxW, (double)img.H / MaxH);
        if (ratio > 1)
            img = Resize(img, Math.Max(1, (int)(img.W / ratio)), Math.Max(1, (int)(img.H / ratio)));
        if (img.W < MinW || img.H < MinH)
        {
            int nw = Math.Max(img.W, MinW), nh = Math.Max(img.H, MinH);
            var p = new float[nw * nh];
            Array.Fill(p, 255f);
            for (int y = 0; y < img.H; y++) Array.Copy(img.P, y * img.W, p, y * nw, img.W);
            img = new Gray(p, nw, nh);
        }
        return img;
    }

    private static DenseTensor<float> Prepare(Gray img, out int w)
    {
        w = img.W;
        var t = new DenseTensor<float>(new[] { 1, 1, img.H, img.W });
        var span = t.Buffer.Span;
        for (int i = 0; i < img.P.Length; i++) span[i] = (img.P[i] - Mean) / Std;
        return t;
    }

    /// <summary>Area-averaging when shrinking, bilinear when enlarging.</summary>
    private static Gray Resize(Gray? src, int dw, int dh)
    {
        if (src == null) throw new ArgumentNullException(nameof(src));
        if (dw == src.W && dh == src.H) return src;
        var o = new float[dw * dh];
        double sx = (double)src.W / dw, sy = (double)src.H / dh;
        for (int y = 0; y < dh; y++)
            for (int x = 0; x < dw; x++)
            {
                double fx0 = x * sx, fx1 = fx0 + sx, fy0 = y * sy, fy1 = fy0 + sy;
                if (sx <= 1 && sy <= 1)
                {
                    double cx = Math.Clamp((x + 0.5) * sx - 0.5, 0, src.W - 1), cy = Math.Clamp((y + 0.5) * sy - 0.5, 0, src.H - 1);
                    int ix = (int)cx, iy = (int)cy, ix1 = Math.Min(ix + 1, src.W - 1), iy1 = Math.Min(iy + 1, src.H - 1);
                    double ax = cx - ix, ay = cy - iy;
                    o[y * dw + x] = (float)((1 - ay) * ((1 - ax) * src.P[iy * src.W + ix] + ax * src.P[iy * src.W + ix1])
                                          + ay * ((1 - ax) * src.P[iy1 * src.W + ix] + ax * src.P[iy1 * src.W + ix1]));
                    continue;
                }
                double sum = 0, area = 0;
                for (int yy = (int)fy0; yy < Math.Min(src.H, (int)Math.Ceiling(fy1)); yy++)
                {
                    double wy = Math.Min(fy1, yy + 1) - Math.Max(fy0, yy);
                    for (int xx = (int)fx0; xx < Math.Min(src.W, (int)Math.Ceiling(fx1)); xx++)
                    {
                        double wx = Math.Min(fx1, xx + 1) - Math.Max(fx0, xx);
                        sum += src.P[yy * src.W + xx] * wx * wy;
                        area += wx * wy;
                    }
                }
                o[y * dw + x] = (float)(area > 0 ? sum / area : 255);
            }
        return new Gray(o, dw, dh);
    }
}
