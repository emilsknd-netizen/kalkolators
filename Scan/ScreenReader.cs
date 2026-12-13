using System.Text.RegularExpressions;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Kalkolators.Scan;

/// <summary>
/// Reads the math in a screen capture:
/// 1. finds the lines of text and reads them all at once, stacked at a comfortable size;
/// 2. short lines that came back empty or only partly solved (typical for lines made only of
///    numbers and symbols, like "1 + 3 =") are read again on their own at a few smaller sizes,
///    where Windows' recognizer handles them much better;
/// 3. for each line, the most complete problem wins.
/// </summary>
public static class ScreenReader
{
    // (text height in px, margin in line-heights) tried for hard lines, most useful first
    private static readonly (int Height, double Pad)[] Retries = { (15, 1.5), (20, 0.6), (25, 1.5), (15, 0.6), (20, 1.5), (25, 0.6) };
    private const int MaxRetryLines = 12;

    public sealed record Result(List<Detection> Detections, TextLines.Layout? Layout, List<string> Log);

    // Math-reader results by picture, so formulas already read aren't read again every scan.
    private static readonly Dictionary<ulong, string?> MathCache = new();
    private const int MaxNewMathReads = 2; // per scan; more get picked up on the next scans

    /// <param name="cutAtEdges">A live screen view: text running into its left or right edge continues out
    /// of view, so a problem there is incomplete and is left out.</param>
    public static async Task<Result> ReadAsync(OcrEngine engine, LatexOcr? math, byte[] px, int w, int h, bool log = false,
                                             int maxNewMathReads = MaxNewMathReads, bool cutAtEdges = false)
    {
        var first = await ReadOnceAsync(engine, math, px, w, h, log, maxNewMathReads, cutAtEdges);
        if (first.Detections.Count > 0 || w < 400 || h < 120) return first;

        // Nothing found: large, soft text (a zoomed picture, or one enlarged by display scaling) breaks
        // into pieces at full size. At half size it is ordinary, sharp text.
        var (half, hw, hh) = await Task.Run(() => Half(px, w, h));
        var second = await ReadOnceAsync(engine, math, half, hw, hh, log, maxNewMathReads, cutAtEdges);
        if (log) first.Log.Add($"half size: {second.Detections.Count} found");
        first.Log.AddRange(second.Log);
        if (second.Detections.Count == 0) return first;
        var scaled = second.Detections.Select(d => d with
        {
            Box = new Rect(d.Box.X * 2, d.Box.Y * 2, d.Box.Width * 2, d.Box.Height * 2)
        }).ToList();
        return new Result(scaled, first.Layout, first.Log);
    }

    /// <summary>Halves a BGRA image (2×2 averages).</summary>
    private static (byte[] Px, int W, int H) Half(byte[] px, int w, int h)
    {
        int hw = w / 2, hh = h / 2;
        var o = new byte[hw * hh * 4];
        for (int y = 0; y < hh; y++)
            for (int x = 0; x < hw; x++)
            {
                int a = ((2 * y) * w + 2 * x) * 4, b = a + 4, c = a + w * 4, d = c + 4, i = (y * hw + x) * 4;
                for (int k = 0; k < 3; k++) o[i + k] = (byte)((px[a + k] + px[b + k] + px[c + k] + px[d + k] + 2) / 4);
                o[i + 3] = 255;
            }
        return (o, hw, hh);
    }

    private static async Task<Result> ReadOnceAsync(OcrEngine engine, LatexOcr? math, byte[] px, int w, int h, bool log,
                                                    int maxNewMathReads, bool cutAtEdges)
    {
        var notes = new List<string>();
        List<TextLines.Block> blocks = new();
        var layout = await Task.Run(() => TextLines.Build(px, w, h, out blocks));
        if (layout == null && blocks.Count == 0) return new Result(new(), null, notes);
        if (layout?.Source != null) px = layout.Source; // with answer boxes painted out

        // Pass 1: everything at once.
        var perStrip = new List<(string Text, Rect Box)>[layout?.Strips.Count ?? 0];
        for (int i = 0; i < perStrip.Length; i++) perStrip[i] = new();
        if (layout != null)
        using (var bmp = SoftwareBitmap.CreateCopyFromBuffer(layout.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
                   layout.Width, layout.Height, BitmapAlphaMode.Premultiplied))
        {
            var result = await engine.RecognizeAsync(bmp);
            foreach (var line in result.Lines)
                foreach (var word in line.Words)
                {
                    var r = word.BoundingRect;
                    var box = layout.ToSource(new Rect(r.X, r.Y, r.Width, r.Height), out int strip);
                    perStrip[strip].Add((word.Text, box));
                }
            for (int i = 0; i < perStrip.Length; i++) perStrip[i] = FixWords(perStrip[i], layout);
        }

        if (log && layout != null)
        {
            notes.Add("answer boxes: " + string.Join("  ", layout.AnswerBoxes.Select(b => $"[{b.X},{b.Y} {b.Width}x{b.Height}]")));
            notes.Add("divide signs: " + string.Join("  ", layout.DivideSigns.Select(b => $"[{b.X},{b.Y} {b.Width}x{b.Height}]")));
            notes.Add("signs: " + string.Join("  ", layout.Operators.Select(o => $"{o.Op}[{o.Box.X},{o.Box.Y} {o.Box.Width}x{o.Box.Height}]")));
        }

        // Rows with empty answer boxes ("15 + 8 = 15 + 5 + □ = □ + 3 = □"): each box gets the number that
        // makes its part of the row equal to the rest. Their words aren't read again below.
        var chained = new List<Detection>();
        var claimed = new List<Rect>();
        if (layout != null && layout.AnswerBoxes.Count > 0)
        {
            var done = new HashSet<Rect>();
            foreach (var seed in layout.AnswerBoxes.OrderBy(b => b.X))
            {
                if (done.Contains(seed)) continue;
                bool InBand(Rect r) { double c = r.Y + r.Height / 2; return c >= seed.Top && c <= seed.Bottom; }
                var tokens = new List<(string Text, Rect Box)>();
                for (int i = 0; i < perStrip.Length; i++)
                {
                    var l = layout.Strips[i].Line;
                    if (InBand(new Rect(l.X, l.Y, l.Width, l.Height))) tokens.AddRange(perStrip[i]);
                }
                // Signs no word covers (a lone "=" between two boxes isn't read at all).
                foreach (var (op, r) in layout.Operators)
                    if (InBand(r) && !tokens.Any(t => { var b = t.Box; b.Inflate(2, 2); return b.Contains(Center(r)); }))
                        tokens.Add((op.ToString(), r));
                tokens.AddRange(layout.AnswerBoxes.Where(InBand).Select(b => (BoxChain.Slot, b)));
                // The part of the row around this box: no wide gaps.
                tokens = tokens.OrderBy(t => t.Box.X).ToList();
                int si = tokens.FindIndex(t => t.Box == seed);
                double maxGap = 2.5 * seed.Height;
                int a = si, z = si;
                while (a > 0 && tokens[a].Box.X - tokens[a - 1].Box.Right < maxGap) a--;
                while (z < tokens.Count - 1 && tokens[z + 1].Box.X - tokens[z].Box.Right < maxGap) z++;
                var group = tokens.GetRange(a, z - a + 1);
                foreach (var t in group) if (t.Text == BoxChain.Slot) done.Add(t.Box);
                var found = BoxChain.Solve(group);
                if (log) notes.Add($"box row: \"{string.Join(" ", group.Select(t => t.Text))}\" -> {Describe(found)}");
                if (found.Count == 0) continue;
                chained.AddRange(found);
                var area = group[0].Box;
                foreach (var t in group) area.Union(t.Box);
                claimed.Add(area);
            }
        }

        // Column problems first (numbers stacked over an answer line); their lines aren't read again below.
        var stacked = ColumnMath.Find(perStrip);

        // Column problems that plain reading missed in part: pairs of lines, one above the other with
        // the lower one ending on an answer line (or with a number read above it). Missing rows are
        // read again on their own, then by the math reader (handwriting-style fonts).
        int newReads = 0;
        async Task<string?> ReadMath(Int32Rect r)
        {
            if (math == null || r.Width < 4 || r.Height < 4) return null;
            ulong key = RegionHash(px, w, r.X, r.Y, r.Width, r.Height);
            string? latex; bool cached;
            lock (MathCache) cached = MathCache.TryGetValue(key, out latex);
            if (cached) return latex;
            if (newReads >= maxNewMathReads) return null;
            newReads++;
            latex = await Task.Run(() => math.Read(px, w * 4, r.X, r.Y, r.Width, r.Height));
            lock (MathCache) { if (MathCache.Count > 400) MathCache.Clear(); MathCache[key] = latex; }
            return latex;
        }
        async Task<string> ReadPlain(Int32Rect r, int textHeight)
        {
            var crop = await Task.Run(() => TextLines.CropRect(px, w, h, r, textHeight, 30));
            using var bmp = SoftwareBitmap.CreateCopyFromBuffer(crop.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
                crop.Width, crop.Height, BitmapAlphaMode.Premultiplied);
            var res = await engine.RecognizeAsync(bmp);
            return string.Join(" ", res.Lines.SelectMany(l => l.Words).Select(x => x.Text));
        }
        async Task<string> ReadSideBySide(IList<Int32Rect> areas, int textHeight, double gap = 1.2, int size = 36, bool useMath = false)
        {
            var (p, pw, ph) = await Task.Run(() => TextLines.SideBySide(px, w, h, areas, textHeight, size, gap));
            if (useMath)
            {
                // The math reader on the joined-up numbers (handwriting-like fonts plain reading gives up on).
                if (math == null) return "";
                ulong key = RegionHash(p, pw, 0, 0, pw, ph);
                string? latex; bool cached;
                lock (MathCache) cached = MathCache.TryGetValue(key, out latex);
                if (!cached)
                {
                    if (newReads >= maxNewMathReads) return "";
                    newReads++;
                    latex = await Task.Run(() => math.Read(p, pw * 4, 0, 0, pw, ph));
                    lock (MathCache) { if (MathCache.Count > 400) MathCache.Clear(); MathCache[key] = latex; }
                }
                if (latex == null) return "";
                // Only digits are expected here: Greek letters that look like handwritten digits are digits.
                latex = Regex.Replace(latex, @"\\(sigma|varsigma|delta|partial)(?![a-zA-Z])", "6");
                latex = Regex.Replace(latex, @"\\(tau)(?![a-zA-Z])", "7");
                latex = Regex.Replace(latex, @"\\(vartheta)(?![a-zA-Z])", "9");
                return Regex.Replace(latex, @"\\[a-zA-Z]+|[{}\\~ ]", "");
            }
            if (log && Environment.GetEnvironmentVariable("KALKOLATORS_SCAN_DUMP") is { Length: > 0 } dump)
            {
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
                    pw, ph, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, p, pw * 4)));
                using var fs = System.IO.File.Create(System.IO.Path.Combine(dump, $"pair-{areas[0].X}-{areas[0].Y}.png"));
                enc.Save(fs);
            }
            using var bmp = SoftwareBitmap.CreateCopyFromBuffer(p.AsBuffer(), BitmapPixelFormat.Bgra8, pw, ph, BitmapAlphaMode.Premultiplied);
            var res = await engine.RecognizeAsync(bmp);
            return string.Join(" ", res.Lines.SelectMany(l => l.Words).Select(x => x.Text));
        }
        // A row cut out tightly, without the answer line under it.
        Int32Rect Tight(Int32Rect l, double? floor)
        {
            int px0 = Math.Max(2, l.Height / 4), py = Math.Max(2, l.Height / 8);
            int x0 = Math.Max(0, l.X - px0), y0 = Math.Max(0, l.Y - py);
            int x1 = Math.Min(w, l.X + l.Width + px0), y1 = Math.Min(h, l.Y + l.Height + py);
            if (floor != null) y1 = Math.Min(y1, (int)floor.Value - 1);
            return new Int32Rect(x0, y0, x1 - x0, Math.Max(1, y1 - y0));
        }

        // A short line read badly as a whole: split it into numbers and signs (signs told by their shape)
        // and read just the numbers, joined up ("6 × 7" -> "67", split after one digit).
        async Task<Detection?> ReadByParts(Int32Rect line)
        {
            var area = Tight(line, null);
            var pieces = TextLines.Pieces(px, w, h, area);
            if (pieces.Count < 3 || pieces.Count > 24) return null;
            int lineH = pieces.Max(p => p.Height);
            int bgI = (area.Y * w + area.X) * 4;
            int bgL = (px[bgI + 2] * 299 + px[bgI + 1] * 587 + px[bgI] * 114) / 1000;
            var seq = new List<(char? Op, List<Int32Rect> Digits)>();
            foreach (var p in pieces)
            {
                var op = TextLines.OperatorShape(px, w, h, p, bgL, lineH);
                if (op != null) { seq.Add((op, new())); continue; }
                if (p.Height < 0.5 * lineH) { if (log) notes.Add($"   pieces: small {p.Width}x{p.Height} of {lineH}"); return null; } // something small that isn't a sign
                var prev = seq.Count > 0 ? seq[^1] : default;
                if (seq.Count > 0 && prev.Op == null && p.X - (prev.Digits[^1].X + prev.Digits[^1].Width) <= 0.6 * lineH)
                    prev.Digits.Add(p);
                else seq.Add((null, new() { p }));
            }
            if (log) notes.Add($"   pieces: {string.Join(" ", pieces.Select(p => $"{p.Width}x{p.Height}"))} -> {string.Join("", seq.Select(s => s.Op?.ToString() ?? $"[{s.Digits.Count}]"))}");
            while (seq.Count > 0 && seq[^1].Op == '=') seq.RemoveAt(seq.Count - 1);
            // Must alternate: number, sign, number, ...
            if (seq.Count < 3 || seq.Count % 2 == 0) return null;
            for (int i = 0; i < seq.Count; i++) if ((i % 2 == 0) != (seq[i].Op == null)) return null;
            var groups = seq.Where(s => s.Op == null).ToList();
            var rects = groups.Select(g =>
            {
                int gx0 = g.Digits.Min(d => d.X), gx1 = g.Digits.Max(d => d.X + d.Width);
                return new Int32Rect(Math.Max(0, gx0 - 2), area.Y, Math.Min(w, gx1 + 2) - Math.Max(0, gx0 - 2), area.Height);
            }).ToList();
            string joined = await ReadSideBySide(rects, lineH, 0.5);
            var digits = Regex.Replace(joined, @"\s", "");
            int total = groups.Sum(g => g.Digits.Count);
            List<string>? nums = null;
            if (digits.Length == total)
            {
                nums = new();
                int at = 0;
                foreach (var g in groups)
                {
                    var n = ColumnMath.TopNumber(digits.Substring(at, g.Digits.Count));
                    if (n == null) { nums = null; break; }
                    nums.Add(n); at += g.Digits.Count;
                }
            }
            if (nums == null) // try again: bigger, and then with the math reader
                foreach (var (size, useMath) in new[] { (56, false), (40, true) })
                {
                    string again = Regex.Replace(await ReadSideBySide(rects, lineH, 0.5, size, useMath), @"\s", "");
                    if (log) notes.Add($"   by parts: {(useMath ? "math reader" : $"at {size}px")} \"{again}\"");
                    if (again.Length != total) continue;
                    var list = new List<string>();
                    int at2 = 0;
                    foreach (var g in groups)
                    {
                        var n = ColumnMath.TopNumber(again.Substring(at2, g.Digits.Count), lenient: useMath);
                        if (n == null) { list = null; break; }
                        list.Add(n); at2 += g.Digits.Count;
                    }
                    if (list != null) { nums = list; break; }
                }
            if (nums == null) // touching digits make the count differ: read them apart instead
            {
                var apartText = await ReadSideBySide(rects, lineH, 1.4);
                if (log) notes.Add($"   by parts: joined \"{joined}\", apart \"{apartText}\"");
                var apart = apartText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (apart.Length != groups.Count) return null;
                nums = apart.Select(a => ColumnMath.TopNumber(a)).ToList()!;
                if (nums.Any(n => n == null)) return null;
            }
            var sb = new System.Text.StringBuilder();
            int k = 0;
            foreach (var s in seq)
                sb.Append(s.Op == null ? nums[k++] : s.Op switch { '×' => " * ", '÷' => " / ", '−' => " - ", '=' => " = ", _ => " + " });
            var box = new Rect(area.X, area.Y, area.Width, area.Height);
            var det = MathScanner.FromMath(sb.ToString(), box);
            if (log) notes.Add($"   by parts: \"{string.Join("", seq.Select(s => s.Op?.ToString() ?? $"[{s.Digits.Count}]"))}\" read \"{joined}\" -> {det?.Key ?? "-"}");
            return det;
        }

        if (layout != null)
        {
            var strips = layout.Strips;
            for (int bi = 0; bi < strips.Count; bi++)
            {
                var B = strips[bi].Line;
                double bh = B.Height;
                // A small operator to its left can be a line of its own ("×" is shorter than digits): include it.
                foreach (var o in strips)
                {
                    var l = o.Line;
                    if (l.Equals(B) || l.X >= B.X || B.X - (l.X + l.Width) > 3 * bh || l.Height > bh) continue;
                    double oc = l.Y + l.Height / 2.0;
                    if (oc < B.Y || oc > B.Y + B.Height) continue;
                    int nx = l.X, ny = Math.Min(l.Y, B.Y);
                    B = new Int32Rect(nx, ny, B.X + B.Width - nx, Math.Max(l.Y + l.Height, B.Y + B.Height) - ny);
                }
                var bRect = new Rect(B.X, B.Y, B.Width, B.Height);
                if (stacked.Any(d => d.Box.Contains(Center(bRect)))) continue;
                // The answer line under it.
                var rule = layout.Rules
                    .Where(r => r.Top >= B.Y + 0.6 * bh && r.Top <= B.Y + B.Height + 0.9 * bh)
                    .Where(r => r.Left <= B.X + 0.5 * bh && r.Right >= B.X + B.Width - 0.5 * bh && r.Width <= 6 * Math.Max(B.Width, bh))
                    .OrderBy(r => r.Top).Cast<Rect?>().FirstOrDefault();
                // The line above it.
                int ai = -1;
                for (int j = 0; j < strips.Count; j++)
                {
                    var A = strips[j].Line;
                    if (j == bi || Math.Abs(A.Height - bh) > 0.5 * bh) continue;
                    double gap = B.Y - (A.Y + A.Height);
                    if (gap < -0.3 * bh || gap > 1.3 * bh) continue;
                    bool aligned = rule != null
                        ? A.X >= rule.Value.Left - 0.5 * bh && A.X + A.Width <= rule.Value.Right + 0.5 * bh
                        : Math.Abs(A.X + A.Width - (B.X + B.Width)) <= Math.Max(0.9 * bh, 10);
                    if (!aligned || A.X + A.Width <= B.X) continue;
                    if (ai < 0 || A.Y > strips[ai].Line.Y) ai = j;
                }
                if (ai < 0) continue;
                var Aline = strips[ai].Line;
                var aRect = new Rect(Aline.X, Aline.Y, Aline.Width, Aline.Height);
                if (stacked.Any(d => d.Box.Contains(Center(aRect)))) continue;

                string? top = ColumnMath.TopNumber(string.Join(" ", perStrip[ai].OrderBy(x => x.Box.X).Select(x => x.Text)));
                if (top == null && rule == null) continue; // without an answer line, only for numbers that read cleanly
                string? topLatex = null;
                var box = aRect; box.Union(bRect);
                if (rule != null) box.Union(new Rect(box.X, rule.Value.Top, box.Width, rule.Value.Height));
                box.Height += 0.45 * bh;

                // Both rows side by side on one line read far better than either alone ("40   x 7").
                string pair = await ReadSideBySide(new[] { Tight(Aline, null), Tight(B, rule?.Top) }, (int)bh);
                var pairDet = ColumnMath.FromPair(pair, top, box);
                if (log) notes.Add($"column @{B.X},{B.Y}: side by side \"{pair}\" -> {pairDet?.Key ?? "-"}");
                if (pairDet != null) { stacked.Add(pairDet); continue; }

                // Still unread: tell the operator by its shape, and read just the two numbers side by side.
                var split = TextLines.SplitOperator(px, w, h, Tight(B, rule?.Top));
                if (split != null && rule != null)
                {
                    string nums = await ReadSideBySide(new[] { Tight(Aline, null), split.Value.Number }, (int)bh);
                    var two = ColumnMath.TwoNumbers(nums);
                    Detection? numDet = null;
                    if (two != null && (top == null || two.Value.Top == top))
                        numDet = ColumnMath.Make(two.Value.Top, split.Value.Op, two.Value.Bottom, box);
                    if (log) notes.Add($"column @{B.X},{B.Y}: operator {split.Value.Op}, numbers \"{nums}\" -> {numDet?.Key ?? "-"}");
                    if (numDet != null) { stacked.Add(numDet); continue; }

                    // A lone digit often isn't read at all: join it onto the top number ("61" + "9" → "619").
                    var aTight = Tight(Aline, null);
                    int digits = TextLines.CountPieces(px, w, h, aTight);
                    string joined = await ReadSideBySide(new[] { aTight, split.Value.Number }, (int)bh, 0.35);
                    var parts = ColumnMath.Joined(joined, digits);
                    if (parts != null && (top == null || parts.Value.Top == top))
                        numDet = ColumnMath.Make(parts.Value.Top, split.Value.Op, parts.Value.Bottom, box);
                    if (log) notes.Add($"column @{B.X},{B.Y}: joined \"{joined}\" ({digits} on top) -> {numDet?.Key ?? "-"}");
                    if (numDet != null) { stacked.Add(numDet); continue; }
                }

                if (top == null) { topLatex = await ReadMath(Tight(Aline, null)); if (topLatex != null) top = ColumnMath.TopNumber(topLatex); }
                if (top == null) { if (log) notes.Add($"column @{B.X},{B.Y}: top unread ({topLatex ?? "-"})"); continue; }
                string first = string.Join(" ", perStrip[bi].OrderBy(x => x.Box.X).Select(x => x.Text));
                var det = ColumnMath.Make(top, first, box);
                string again = "", latex = "-";
                if (det == null) { again = await ReadPlain(B, B.Height); det = ColumnMath.Make(top, again, box); }
                if (det == null)
                {
                    var l = await ReadMath(Tight(B, rule?.Top));
                    latex = l ?? "-";
                    if (l != null) det = ColumnMath.Make(top, l, box);
                }
                if (log) notes.Add($"column @{B.X},{B.Y}: top {top} {(topLatex != null ? $"({topLatex}) " : "")}row \"{first}\" / \"{again}\" / {latex} rule={rule != null} -> {det?.Key ?? "-"}");
                if (det != null) stacked.Add(det);
            }
        }
        var stackedBoxes = stacked.Select(d => d.Box).Concat(claimed).ToList();
        bool InStacked(Rect r) => stackedBoxes.Any(b => b.Contains(Center(r)));
        if (log) foreach (var d in stacked) notes.Add($"column problem: {d.Key} {d.Box}");

        var detections = new List<Detection>();
        var uncertain = new HashSet<Detection>(); // found only by re-reading a line: worth a second opinion
        var fromMath = new HashSet<Detection>();  // read by the math reader (pass 3)
        int retries = 0;
        for (int i = 0; i < (layout?.Strips.Count ?? 0); i++)
        {
            var strip = layout!.Strips[i];
            var words = perStrip[i].Where(x => !InStacked(x.Box)).OrderBy(x => x.Box.X).ToList();
            if (words.Count == 0 && perStrip[i].Count > 0)
            {
                if (log) notes.Add($"line {i} @{strip.Line.X},{strip.Line.Y}: \"{string.Join(" ", perStrip[i].Select(x => x.Text))}\" -> column problem");
                continue; // all of it is part of column problems
            }
            var best = MathScanner.FromLine(words);
            if (log) notes.Add($"line {i} @{strip.Line.X},{strip.Line.Y} h{strip.LineHeight}: \"{string.Join(" ", words.Select(x => x.Text))}\" -> {Describe(best)}");

            // Pass 2: retry short lines that look unread or only partly solved.
            // (A picture is read once, so it can take more re-reads than live scanning several times a second.)
            if (retries < (maxNewMathReads > MaxNewMathReads ? 60 : MaxRetryLines) && NeedsRetry(strip, words, best))
            {
                retries++;
                // Each re-read votes; the reading seen most often wins (a longer misreading such as
                // "1 + 32" for "1 + 3 =" shouldn't beat the common one).
                var votes = new Dictionary<string, (int Count, List<Detection> Found)>();
                if (best.Count > 0) votes[Describe(best)] = (1, best);
                foreach (var (height, pad) in Retries)
                {
                    var crop = await Task.Run(() => TextLines.Crop(px, w, h, strip, height, pad));
                    using var bmp = SoftwareBitmap.CreateCopyFromBuffer(crop.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
                        crop.Width, crop.Height, BitmapAlphaMode.Premultiplied);
                    var result = await engine.RecognizeAsync(bmp);
                    var cw = result.Lines.SelectMany(l => l.Words).Select(wd =>
                    {
                        var r = wd.BoundingRect;
                        return (wd.Text, new Rect(crop.Source.X + r.X / crop.Scale, crop.Source.Y + r.Y / crop.Scale,
                                                  r.Width / crop.Scale, r.Height / crop.Scale));
                    }).OrderBy(x => x.Item2.X).ToList();
                    cw = FixWords(cw, layout);
                    var found = MathScanner.FromLine(cw);
                    if (log) notes.Add($"   retry h{height} pad{pad}: \"{string.Join(" ", cw.Select(x => x.Text))}\" -> {Describe(found)}");
                    if (found.Count == 0) continue;
                    string k = Describe(found);
                    votes[k] = votes.TryGetValue(k, out var v) ? (v.Count + 1, v.Found) : (1, found);
                    if (votes[k].Count >= 2 && Coverage(found, strip) > 0.8) break; // agreed, and complete
                }
                if (votes.Count > 0)
                {
                    var winner = votes.Values.OrderByDescending(v => v.Count).ThenByDescending(v => Coverage(v.Found, strip))
                                      .ThenByDescending(v => Score(v.Found)).First();
                    if (!ReferenceEquals(winner.Found, best))
                    {
                        best = winner.Found;
                        // Read only once, or only on re-reading a line that first read as nothing: unsure.
                        if (winner.Count < 2 || words.Count == 0) foreach (var d in best) uncertain.Add(d);
                    }
                }
            }
            if ((best.Count == 0 || Coverage(best, strip) < 0.75) && strip.Glyphs <= 24 && strip.LineHeight >= 10)
            {
                var parts = await ReadByParts(strip.Line);
                if (parts != null && (best.Count == 0 || parts.Box.Width > best.Sum(d => d.Box.Width) * 1.2))
                {
                    foreach (var d in best) uncertain.Remove(d);
                    best = new() { parts };
                }
            }
            if (log && best.Count > 0) notes.Add($"   kept: {string.Join(" ; ", best.Select(d => $"{d.Key} {d.Box} unsure={uncertain.Contains(d)}"))}");
            detections.AddRange(best);
        }

        detections.RemoveAll(d => InStacked(d.Box));

        // Pass 3: typeset math (roots, fractions, powers) goes through the math reader.
        if (math != null)
        {
            // Problems found only by re-reading a line get a second opinion on the whole line too.
            if (layout != null)
                foreach (var strip in layout.Strips)
                {
                    var lineRect = new Rect(strip.Line.X, strip.Line.Y, strip.Line.Width, strip.Line.Height);
                    lineRect.Inflate(0, strip.LineHeight); // re-read boxes can come out taller than the line
                    if (!uncertain.Any(d => lineRect.Contains(Center(d.Box)))) continue;
                    if (log) notes.Add($"second opinion for line @{strip.Line.X},{strip.Line.Y}");
                    blocks.Insert(0, new TextLines.Block(strip.Line, strip.Glyphs, true));
                }

            var allWords = perStrip.SelectMany(x => x).ToList();
            foreach (var block in blocks.OrderByDescending(b => b.Structured).ThenBy(b => b.Box.Y))
            {
                var area = new Rect(block.Box.X, block.Box.Y, block.Box.Width, block.Box.Height);
                if (InStacked(area) || stackedBoxes.Any(b => Overlap(b, area) > 0.5)) continue; // a column problem
                var probe = area; probe.Inflate(6, 6);
                var inside = allWords.Where(x => probe.Contains(Center(x.Box))).ToList();
                var solvedHere = detections.Where(d => probe.Contains(Center(d.Box)) && !uncertain.Contains(d)).ToList();
                bool found = solvedHere.Count > 0;
                if (!IsMathCandidate(block, inside, found, solvedHere.Select(d => d.Box).ToList()))
                {
                    if (log) notes.Add($"skip block @{block.Box.X},{block.Box.Y} {block.Box.Width}x{block.Box.Height} structured={block.Structured} words=\"{string.Join(" ", inside.Select(x => x.Text))}\" solved={found}");
                    continue;
                }

                // Read with some margin, from cache when this exact picture was read before.
                int pad = Math.Max(4, block.Box.Height / 6);
                int x0 = Math.Max(0, block.Box.X - pad), y0 = Math.Max(0, block.Box.Y - pad);
                int x1 = Math.Min(w, block.Box.X + block.Box.Width + pad), y1 = Math.Min(h, block.Box.Y + block.Box.Height + pad);
                ulong key = RegionHash(px, w, x0, y0, x1 - x0, y1 - y0);
                string? latex;
                bool cached;
                lock (MathCache) cached = MathCache.TryGetValue(key, out latex);
                if (!cached)
                {
                    if (newReads >= maxNewMathReads) continue;
                    newReads++;
                    latex = await Task.Run(() => math.Read(px, w * 4, x0, y0, x1 - x0, y1 - y0));
                    lock (MathCache)
                    {
                        if (MathCache.Count > 400) MathCache.Clear();
                        MathCache[key] = latex;
                    }
                }
                var text = latex == null ? null : LatexToText.Convert(latex);
                var det = text == null ? null : MathScanner.FromMath(text, area);
                if (log) notes.Add($"block @{block.Box.X},{block.Box.Y} {block.Box.Width}x{block.Box.Height} structured={block.Structured}{(cached ? " (cached)" : "")}: {latex} -> {text} -> {det?.Key ?? "-"}");
                if (det == null) continue;
                // The math reader is better at formulas: it replaces what plain text reading found here,
                // unless its block only covers part of that problem (widely spaced problems can be cut up).
                var here = detections.Where(d => probe.Contains(Center(d.Box)) ||
                                                 (uncertain.Contains(d) && d.Box.IntersectsWith(area))).ToList();
                if (here.Any(d => d.Box.Width > area.Width * 1.15)) continue;
                detections.RemoveAll(here.Contains);
                detections.Add(det);
                fromMath.Add(det);
            }
        }

        detections.AddRange(stacked);
        detections.AddRange(chained);

        if (cutAtEdges)
        {
            // Text touching the left or right edge of the view is cut off; so is a problem on that line.
            const int edge = 3;
            var cutLines = (layout?.Strips ?? new List<TextLines.Strip>())
                .Where(s => s.Line.X <= edge || s.Line.X + s.Line.Width >= w - edge)
                .Select(s => new Rect(0, s.Line.Y, w, s.Line.Height)).ToList();
            // (Only for problems read as text lines: a block the math reader read can reach the edge just
            // because something else on screen touches it.)
            int before = detections.Count;
            bool Touches(Rect r) => r.X <= edge || r.Right >= w - edge;
            detections.RemoveAll(d => fromMath.Contains(d)
                ? !Touches(d.Box) && InkAtEdge(px, w, h, d.Box)
                : cutLines.Any(r => r.Contains(Center(d.Box))) || Touches(d.Box) || InkAtEdge(px, w, h, d.Box));
            if (log && detections.Count < before)
                notes.Add($"cut off at the edge: {before - detections.Count} left out");
        }

        // An empty box right after a problem ("18 ÷ 6 = □") is where its answer goes.
        if (layout != null && layout.AnswerBoxes.Count > 0)
            for (int i = 0; i < detections.Count; i++)
            {
                var d = detections[i];
                if (d.Stacked || d.AnswerAt != null || d.Solution.Kind != "Calculate" || d.Solution.Answers.Count == 0) continue;
                var slot = layout.AnswerBoxes
                    .Where(b => b.Left >= d.Box.Right - 4 && b.Left - d.Box.Right < 2.5 * Math.Max(d.Box.Height, 20))
                    .Where(b => Math.Abs((b.Top + b.Bottom) / 2 - (d.Box.Top + d.Box.Bottom) / 2) < 0.5 * b.Height)
                    .OrderBy(b => b.Left).Cast<Rect?>().FirstOrDefault();
                if (slot == null) continue;
                detections[i] = d with { AnswerAt = slot };
            }

        // The same problem seen twice (e.g. repeated on screen) is kept once per place.
        var unique = detections.GroupBy(d => (d.Key, (int)(d.Box.Y / 20))).Select(g => g.First()).ToList();
        return new Result(unique, layout, notes);
    }

    private static Point Center(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    /// <summary>Corrects plain text reading with what the shapes show: words inside an answer box are
    /// dropped (an empty box reads as "0" or "D"), and a "+" where a "÷" is drawn becomes "÷".</summary>
    private static List<(string Text, Rect Box)> FixWords(List<(string Text, Rect Box)> words, TextLines.Layout? layout)
    {
        if (layout == null || (layout.AnswerBoxes.Count == 0 && layout.Operators.Count == 0)) return words;
        var result = new List<(string Text, Rect Box)>();
        foreach (var (text, box) in words)
        {
            var c = Center(box);
            if (layout.AnswerBoxes.Any(b => { var r = b; r.Inflate(4, 4); return r.Contains(c); })) continue;
            var t = text;
            var probe = box; probe.Inflate(box.Height * 0.2, box.Height * 0.3);
            int signs = layout.DivideSigns.Count(s => probe.Contains(Center(s)));
            for (int k = 0; k < signs; k++)
            {
                int at = t.IndexOfAny(new[] { '+', '-', '−', '–', ':', 't', '•' });
                if (at < 0) break;
                t = t[..at] + "÷" + t[(at + 1)..];
            }
            if (signs > 0 && !t.Contains('÷') && t.All(ch => !char.IsDigit(ch))) t = "÷"; // read as something else
            // A "+" or "=" drawn here, read as something else entirely ("_f_" in some math fonts).
            if (!t.Any(char.IsDigit) && !t.Any(ch => "+=÷-−×*/".Contains(ch)))
            {
                var op = layout.Operators.Where(o => probe.Contains(Center(o.Box))).Select(o => o.Op).ToList();
                if (op.Count == 1) t = op[0].ToString();
            }
            result.Add((t, box));
        }
        // Signs between words that no word covers: put them in.
        if (result.Count >= 2)
        {
            double top = result.Min(x => x.Box.Top), bottom = result.Max(x => x.Box.Bottom);
            double left = result.Min(x => x.Box.Left), right = result.Max(x => x.Box.Right);
            foreach (var (op, r) in layout.Operators)
            {
                var c = Center(r);
                if (c.Y < top || c.Y > bottom || c.X < left || c.X > right) continue;
                if (result.Any(x => { var b = x.Box; b.Inflate(2, 2); return b.Contains(c); })) continue;
                result.Add((op.ToString(), r));
            }
            // A short dash between two numbers, at the height of their middle, read as nothing: a minus.
            double band = bottom - top;
            foreach (var r in layout.Rules)
            {
                var c = Center(r);
                if (r.Width > 1.5 * band || r.Width < 0.2 * band || c.Y < top + 0.3 * band || c.Y > bottom - 0.3 * band) continue;
                if (result.Any(x => { var b = x.Box; b.Inflate(2, 2); return b.Contains(c); })) continue;
                var leftWord = result.Where(x => x.Box.Right <= c.X).OrderByDescending(x => x.Box.Right).FirstOrDefault();
                var rightWord = result.Where(x => x.Box.Left >= c.X).OrderBy(x => x.Box.Left).FirstOrDefault();
                if (leftWord.Text == null || rightWord.Text == null) continue;
                if (!char.IsDigit(leftWord.Text[^1]) || !char.IsDigit(rightWord.Text[0])) continue;
                result.Add(("−", r));
            }
            result = result.OrderBy(x => x.Box.X).ToList();
        }
        return result;
    }

    /// <summary>How much of <paramref name="r"/> lies inside <paramref name="a"/> (0..1).</summary>
    private static double Overlap(Rect a, Rect r)
    {
        var i = Rect.Intersect(a, r);
        return i.IsEmpty || r.Width * r.Height <= 0 ? 0 : i.Width * i.Height / (r.Width * r.Height);
    }

    /// <summary>
    /// The problem ends close to the left or right edge of the view, and something is drawn right at that
    /// edge in its rows: its line probably continues out of view (thin slivers of cut-off characters
    /// don't count as characters, so the line itself can look complete).
    /// </summary>
    private static bool InkAtEdge(byte[] px, int w, int h, Rect box)
    {
        double near = 2 * box.Height;
        int y0 = Math.Max(0, (int)box.Y), y1 = Math.Min(h - 1, (int)box.Bottom);
        bool Ink(int x0, int x1)
        {
            int min = 255, max = 0;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    int i = (y * w + x) * 4;
                    int l = (px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000;
                    if (l < min) min = l; if (l > max) max = l;
                }
            return max - min > 60;
        }
        if (w - box.Right < near && Ink(w - 3, w - 1)) return true;
        if (box.X < near && Ink(0, 2)) return true;
        return false;
    }

    /// <summary>Is this block worth the (slower) math reader?</summary>
    private static bool IsMathCandidate(TextLines.Block block, List<(string Text, Rect Box)> words, bool alreadySolved,
                                        List<Rect> solved)
    {
        string all = string.Concat(words.Select(x => x.Text));
        int letters = all.Count(char.IsLetter);
        bool hasMathSign = all.Any(c => "+-−–—×÷=*/^√()".Contains(c));
        bool proseLike = words.Count(x => x.Text.Count(char.IsLetter) >= 3) >= 2 && letters > 0.7 * all.Length && !hasMathSign;
        if (proseLike) return false;                       // ordinary text (even if underlined)
        if (words.Count(x => x.Text.Count(char.IsLetter) >= 3) >= 6) return false; // a paragraph, not one formula
        if (block.Structured) return true;                 // fraction bars, root lines, powers
        if (alreadySolved && !UnreadEdge(block, solved)) return false; // plain text reading already handled it
        if (words.Count == 0)                              // unread shapes: maybe symbols only,
            return block.Glyphs >= 3 && block.Box.Width >= 40; // but not a scrap of a bigger, broken-up picture
        return hasMathSign;                                // something mathy that didn't solve
    }

    /// <summary>
    /// Shapes at the start or end of the block that the solved problem doesn't cover, such as a leading
    /// root sign that plain text reading skipped: that reading is then probably missing part of the problem.
    /// </summary>
    private static bool UnreadEdge(TextLines.Block block, List<Rect> solved)
    {
        if (solved.Count == 0) return false;
        double gap = Math.Max(8, 0.4 * Math.Min(block.Box.Height, 80));
        double left = solved.Min(r => r.X) - block.Box.X;
        double right = block.Box.X + block.Box.Width - solved.Max(r => r.Right);
        return left > gap || right > gap;
    }

    private static ulong RegionHash(byte[] px, int stride4, int x0, int y0, int w, int h)
    {
        ulong hash = 14695981039346656037UL ^ (ulong)w ^ ((ulong)h << 24);
        for (int y = y0; y < y0 + h; y += 2)
            for (int x = x0; x < x0 + w; x += 2)
            {
                int i = (y * stride4 + x) * 4;
                hash = (hash ^ (ulong)(px[i] + px[i + 1] + px[i + 2])) * 1099511628211UL;
            }
        return hash;
    }

    private static readonly HashSet<string> Instructions = new()
    {
        "solve", "calculate", "simplify", "evaluate", "compute", "find", "expand", "factor", "factorise", "factorize",
    };

    private static bool NeedsRetry(TextLines.Strip strip, List<(string Text, Rect Box)> words, List<Detection> best)
    {
        if (strip.Glyphs > 40 || strip.Line.Width > 40 * strip.LineHeight) return false; // long text lines read fine
        if (strip.LineHeight < 14) return false;                                          // small text reads fine; tiny bits are fragments
        if (best.Count > 0) return Coverage(best, strip) < 0.6;                         // partly solved
        if (words.Count == 0) return true;                                                // nothing read
        // Only part of the line was read ("56" of "56 ÷ 8 ="): the rest was probably skipped.
        double read = words.Sum(x => x.Box.Width);
        if (read < 0.6 * strip.Line.Width && words.Any(x => x.Text.Any(char.IsDigit))) return true;
        // "Solve:" or "Calculate" with nothing solvable after it: the problem itself was probably skipped.
        if (words.Any(x => Instructions.Contains(x.Text.TrimEnd(':', '.').ToLowerInvariant()))) return true;
        // Something was read: retry only if it contains a math sign (not plain text like "page 12").
        return words.Any(x => x.Text.Any(c => "+-−–—×÷=*/".Contains(c)));
    }

    /// <summary>How much of the line's width the found problems cover.</summary>
    private static double Coverage(List<Detection> found, TextLines.Strip strip) =>
        found.Sum(d => d.Box.Width) / Math.Max(1, strip.Line.Width);

    private static int Score(List<Detection> found) => found.Sum(d => d.Key.Count(c => c != ' '));

    private static string Describe(List<Detection> d) => d.Count == 0 ? "-" : string.Join(" ; ", d.Select(x => x.Key));
}
