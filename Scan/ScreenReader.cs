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

        // Column problems first (numbers stacked over an answer line); their lines aren't read again below.
        var stacked = ColumnMath.Find(perStrip);

        // A column problem whose bottom row is one or two lone characters ("×    4"): plain reading
        // returns nothing for single characters, so read the row under such a number as one piece.
        if (layout != null)
            foreach (var (topText, topBox) in ColumnMath.LooseNumbers(perStrip, stacked))
            {
                double th = topBox.Height;
                var under = layout.Strips.Select((s, i) => (s, i)).Where(x => perStrip[x.i].Count == 0).Where(x =>
                {
                    var l = x.s.Line;
                    double gap = l.Y - topBox.Bottom;
                    return gap > -0.3 * th && gap < 1.3 * th && Math.Abs(l.Height - th) < 0.6 * th
                           && l.X + l.Width <= topBox.Right + 0.9 * th && l.X + l.Width > topBox.Left - 4 * th;
                }).ToList();
                if (!under.Any(x => Math.Abs(x.s.Line.X + x.s.Line.Width - topBox.Right) <= Math.Max(0.9 * th, 10))) continue;
                int rx0 = under.Min(x => x.s.Line.X), ry0 = under.Min(x => x.s.Line.Y);
                int rx1 = under.Max(x => x.s.Line.X + x.s.Line.Width), ry1 = under.Max(x => x.s.Line.Y + x.s.Line.Height);
                var row = new Int32Rect(rx0, ry0, rx1 - rx0, ry1 - ry0);
                var box = topBox;
                box.Union(new Rect(row.X, row.Y, row.Width, row.Height));
                box.Height += 0.45 * th;

                var crop = await Task.Run(() => TextLines.CropRect(px, w, h, row, (int)th, 30));
                string read;
                using (var bmp = SoftwareBitmap.CreateCopyFromBuffer(crop.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
                           crop.Width, crop.Height, BitmapAlphaMode.Premultiplied))
                {
                    var res = await engine.RecognizeAsync(bmp);
                    read = string.Join(" ", res.Lines.SelectMany(l => l.Words).Select(x => x.Text));
                }
                var det = ColumnMath.Make(topText, read, box);
                string? latex = null;
                if (det == null && math != null)
                {
                    int pad = Math.Max(4, (int)(th / 3));
                    int x0 = Math.Max(0, row.X - pad), y0 = Math.Max(0, row.Y - pad);
                    int x1 = Math.Min(w, row.X + row.Width + pad), y1 = Math.Min(h, row.Y + row.Height + pad);
                    latex = await Task.Run(() => math.Read(px, w * 4, x0, y0, x1 - x0, y1 - y0));
                    if (latex != null) det = ColumnMath.Make(topText, LatexToText.Convert(latex) ?? latex, box);
                }
                if (log) notes.Add($"row under {topText}: \"{read}\" / {latex ?? "-"} -> {det?.Key ?? "-"}");
                if (det != null) stacked.Add(det);
            }

        var stackedBoxes = stacked.Select(d => d.Box).ToList();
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
                        // Read only once, or only on re-reading a line that first read as nothing: unsure.
                        if (winner.Count < 2 || words.Count == 0) foreach (var d in best) uncertain.Add(d);
                    }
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
            int newReads = 0;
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

        // The same problem seen twice (e.g. repeated on screen) is kept once per place.
        var unique = detections.GroupBy(d => (d.Key, (int)(d.Box.Y / 20))).Select(g => g.First()).ToList();
        return new Result(unique, layout, notes);
    }

    private static Point Center(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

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
