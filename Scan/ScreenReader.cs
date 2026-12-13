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

    public static async Task<Result> ReadAsync(OcrEngine engine, LatexOcr? math, byte[] px, int w, int h, bool log = false,
                                             int maxNewMathReads = MaxNewMathReads)
    {
        var notes = new List<string>();
        List<TextLines.Block> blocks = new();
        var layout = await Task.Run(() => TextLines.Build(px, w, h, out blocks));
        if (layout == null && blocks.Count == 0) return new Result(new(), null, notes);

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
        }

        var detections = new List<Detection>();
        var uncertain = new HashSet<Detection>(); // found only by re-reading a line: worth a second opinion
        int retries = 0;
        for (int i = 0; i < (layout?.Strips.Count ?? 0); i++)
        {
            var strip = layout!.Strips[i];
            var words = perStrip[i].OrderBy(x => x.Box.X).ToList();
            var best = MathScanner.FromLine(words);
            if (log) notes.Add($"line {i} @{strip.Line.X},{strip.Line.Y} h{strip.LineHeight}: \"{string.Join(" ", words.Select(x => x.Text))}\" -> {Describe(best)}");

            // Pass 2: retry short lines that look unread or only partly solved.
            if (retries < MaxRetryLines && NeedsRetry(strip, words, best))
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
                        if (winner.Count < 2) foreach (var d in best) uncertain.Add(d); // read only once: unsure
                    }
                }
            }
            if (log && best.Count > 0) notes.Add($"   kept: {string.Join(" ; ", best.Select(d => $"{d.Key} {d.Box} unsure={uncertain.Contains(d)}"))}");
            detections.AddRange(best);
        }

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
            int newReads = 0;
            foreach (var block in blocks.OrderByDescending(b => b.Structured).ThenBy(b => b.Box.Y))
            {
                var area = new Rect(block.Box.X, block.Box.Y, block.Box.Width, block.Box.Height);
                var probe = area; probe.Inflate(6, 6);
                var inside = allWords.Where(x => probe.Contains(Center(x.Box))).ToList();
                bool found = detections.Any(d => probe.Contains(Center(d.Box)) && !uncertain.Contains(d));
                if (!IsMathCandidate(block, inside, found))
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
            }
        }

        // The same problem seen twice (e.g. repeated on screen) is kept once per place.
        var unique = detections.GroupBy(d => (d.Key, (int)(d.Box.Y / 20))).Select(g => g.First()).ToList();
        return new Result(unique, layout, notes);
    }

    private static Point Center(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    /// <summary>Is this block worth the (slower) math reader?</summary>
    private static bool IsMathCandidate(TextLines.Block block, List<(string Text, Rect Box)> words, bool alreadySolved)
    {
        string all = string.Concat(words.Select(x => x.Text));
        int letters = all.Count(char.IsLetter);
        bool hasMathSign = all.Any(c => "+-−–—×÷=*/^√()".Contains(c));
        bool proseLike = words.Count(x => x.Text.Count(char.IsLetter) >= 3) >= 2 && letters > 0.7 * all.Length && !hasMathSign;
        if (proseLike) return false;                       // ordinary text (even if underlined)
        if (words.Count(x => x.Text.Count(char.IsLetter) >= 3) >= 6) return false; // a paragraph, not one formula
        if (block.Structured) return true;                 // fraction bars, root lines, powers
        if (alreadySolved) return false;                   // plain text reading already handled it
        if (words.Count == 0) return block.Glyphs >= 3;    // unread shapes: maybe symbols only
        return hasMathSign;                                // something mathy that didn't solve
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
