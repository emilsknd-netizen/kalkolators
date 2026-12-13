using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Kalkolators.Scan;

/// <summary>
/// Windows' text recognition reads normal-sized text well but often skips large or
/// widely spaced math such as "1 + 3 =". This finds the lines of text in a screenshot
/// by their shapes, scales each line to a height the recognizer likes, and stacks them
/// into one compact image, so the whole screen can be read in one pass.
/// </summary>
public static class TextLines
{
    private const int TargetHeight = 30; // line height (px) that reads ordinary text reliably
    private const int Gap = 26;          // spacing between stacked lines
    private const int Margin = 16;
    private const int MaxStrips = 150;

    /// <summary>One line of text: where it is on screen and where it was put in the stacked image.</summary>
    public sealed record Strip(Int32Rect Source, double ScaleX, double ScaleY, int Top, int Height,
                               Int32Rect Line, int LineHeight, int Glyphs);

    public sealed record Layout(byte[] Pixels, int Width, int Height, List<Strip> Strips)
    {
        /// <summary>The picture the lines were cut from (answer boxes painted out).</summary>
        public byte[]? Source { get; init; }
        /// <summary>Empty boxes to write an answer in ("18 ÷ 6 = □").</summary>
        public List<Rect> AnswerBoxes { get; init; } = new();
        /// <summary>Division signs (÷), which plain text reading often takes for "+".</summary>
        public List<Rect> DivideSigns { get; init; } = new();
        /// <summary>"+", "=" and "÷" told by their shape, for fonts text reading gets wrong (math fonts on web pages).</summary>
        public List<(char Op, Rect Box)> Operators { get; init; } = new();
        /// <summary>Short horizontal rules (answer lines under column problems, fraction bars).</summary>
        public List<Rect> Rules { get; init; } = new();

        /// <summary>Maps a box in the stacked image back to screen-capture pixels.</summary>
        public Rect ToSource(Rect r, out int strip)
        {
            double cy = r.Y + r.Height / 2;
            strip = Strips.FindLastIndex(s => s.Top - Gap / 2.0 <= cy);
            if (strip < 0) strip = 0;
            var s = Strips[strip];
            return new Rect(s.Source.X + (r.X - Margin) / s.ScaleX, s.Source.Y + (r.Y - s.Top) / s.ScaleY,
                            r.Width / s.ScaleX, r.Height / s.ScaleY);
        }
    }

    /// <summary>A cluster of shapes that may be one formula (fraction bars and root lines included).</summary>
    public sealed record Block(Int32Rect Box, int Glyphs, bool Structured);

    public static Layout? Build(byte[] px, int w, int h) => Build(px, w, h, out _);

    public static Layout? Build(byte[] px, int w, int h, out List<Block> blocks)
    {
        var bars = new List<Box>();
        var glyphs = FindGlyphs(px, w, h, bars);
        RemoveDottedLines(glyphs);
        var answerBoxes = FindAnswerBoxes(px, w, h, glyphs);
        if (answerBoxes.Count > 0) px = Blank(px, w, h, answerBoxes); // so the box isn't read as "0" or "1"
        px = CloseOpenFours(px, w, h, glyphs);
        var divides = FindDivideSigns(px, w, h, glyphs);
        var operators = FindPlusAndEquals(px, w, h, glyphs);
        blocks = FindBlocks(glyphs, bars);
        var lines = GroupLines(new List<Box>(glyphs));
        // A line of one shape is kept only if it's shaped like a character (a lone "4" in a column sum),
        // not a dot, a rule or an icon-sized blob.
        lines.RemoveAll(l => l.Count < 2 && !(l.Height >= 10 && l.Height <= 160 && (l.X1 - l.X0) >= 0.15 * l.Height && (l.X1 - l.X0) <= 1.2 * l.Height)
                             || l.Height < 8 || l.Height > 300);
        if (lines.Count == 0) return null;
        static Rect R(Box b) => new(b.X0, b.Y0, b.W, b.H);
        lines.Sort((a, b) => a.Y0 != b.Y0 ? a.Y0.CompareTo(b.Y0) : a.X0.CompareTo(b.X0));
        if (lines.Count > MaxStrips) lines.RemoveRange(MaxStrips, lines.Count - MaxStrips);

        // Cut out and scale each line.
        var parts = new List<(BitmapSource Bmp, Strip Strip)>();
        int top = Margin, width = 0;
        foreach (var l in lines)
        {
            int padY = Math.Max(4, l.Height / 4), padX = Math.Max(6, l.Height / 2);
            int x0 = Math.Max(0, l.X0 - padX), y0 = Math.Max(0, l.Y0 - padY);
            int x1 = Math.Min(w, l.X1 + padX), y1 = Math.Min(h, l.Y1 + padY);
            var src = new Int32Rect(x0, y0, x1 - x0, y1 - y0);
            double scale = Math.Clamp((double)TargetHeight / l.Height, 0.1, 3);
            double scaleX = scale;
            if (src.Width * scaleX > 9000) scaleX = 9000.0 / src.Width;

            var crop = new byte[src.Width * src.Height * 4];
            for (int y = 0; y < src.Height; y++)
                Buffer.BlockCopy(px, ((y0 + y) * w + x0) * 4, crop, y * src.Width * 4, src.Width * 4);
            BitmapSource bmp = BitmapSource.Create(src.Width, src.Height, 96, 96, PixelFormats.Bgra32, null, crop, src.Width * 4);
            if (Math.Abs(scale - 1) > 0.01 || Math.Abs(scaleX - 1) > 0.01)
                bmp = new TransformedBitmap(bmp, new ScaleTransform(scaleX, scale));

            if (top + bmp.PixelHeight + Margin > 9900) break;
            parts.Add((bmp, new Strip(src, scaleX, scale, top, bmp.PixelHeight,
                new Int32Rect(l.X0, l.Y0, l.X1 - l.X0, l.Y1 - l.Y0), l.Height, l.Count)));
            width = Math.Max(width, bmp.PixelWidth);
            top += bmp.PixelHeight + Gap;
        }

        int W = width + Margin * 2, H = top - Gap + Margin;
        var outPx = new byte[W * H * 4];
        int row = 0;
        foreach (var (bmp, strip) in parts)
        {
            var p = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
            bmp.CopyPixels(p, bmp.PixelWidth * 4, 0);
            // Fill this line's band (including the gap above it) with its own background colour.
            byte b = p[0], g = p[1], r = p[2];
            int bandEnd = strip.Top + strip.Height + (strip == parts[^1].Strip ? Margin : Gap / 2);
            for (int y = row; y < Math.Min(H, bandEnd); y++)
                for (int x = 0; x < W; x++)
                {
                    int i = (y * W + x) * 4;
                    outPx[i] = b; outPx[i + 1] = g; outPx[i + 2] = r; outPx[i + 3] = 255;
                }
            row = bandEnd;
            for (int y = 0; y < bmp.PixelHeight; y++)
                Buffer.BlockCopy(p, y * bmp.PixelWidth * 4, outPx, ((strip.Top + y) * W + Margin) * 4, bmp.PixelWidth * 4);
        }
        for (int i = 3; i < outPx.Length; i += 4) outPx[i] = 255;
        return new Layout(outPx, W, H, parts.Select(p => p.Strip).ToList())
        {
            Source = px,
            AnswerBoxes = answerBoxes.Select(R).ToList(),
            DivideSigns = divides.Select(R).ToList(),
            Operators = operators.Select(o => (o.Op, R(o.Box))).Concat(divides.Select(d => ('÷', R(d)))).ToList(),
            Rules = bars.Concat(glyphs.Where(g => g.W >= 3 * g.H && g.W >= 6)).Select(R).ToList(),
        };
    }

    /// <summary>
    /// Cuts one line out on its own, scaled so its text is <paramref name="targetHeight"/> px tall,
    /// with <paramref name="pad"/> line-heights of margin around it. Returns the pixels plus the
    /// source rectangle and scale, for mapping recognized boxes back.
    /// </summary>
    public static (byte[] Pixels, int Width, int Height, Int32Rect Source, double Scale) Crop(
        byte[] px, int w, int h, Strip strip, int targetHeight, double pad)
    {
        var l = strip.Line;
        int lh = Math.Max(1, strip.LineHeight);
        int padX = (int)(lh * pad * 1.3) + 4, padY = (int)(lh * pad) + 4;
        int x0 = Math.Max(0, l.X - padX), y0 = Math.Max(0, l.Y - padY);
        int x1 = Math.Min(w, l.X + l.Width + padX), y1 = Math.Min(h, l.Y + l.Height + padY);
        var src = new Int32Rect(x0, y0, x1 - x0, y1 - y0);
        double scale = Math.Clamp((double)targetHeight / lh, 0.05, 3);

        var crop = new byte[src.Width * src.Height * 4];
        for (int y = 0; y < src.Height; y++)
            Buffer.BlockCopy(px, ((y0 + y) * w + x0) * 4, crop, y * src.Width * 4, src.Width * 4);
        BitmapSource bmp = BitmapSource.Create(src.Width, src.Height, 96, 96, PixelFormats.Bgra32, null, crop, src.Width * 4);
        bmp = new TransformedBitmap(bmp, new ScaleTransform(scale, scale));
        int bw = Math.Max(1, bmp.PixelWidth), bh = Math.Max(1, bmp.PixelHeight);
        var outPx = new byte[bw * bh * 4];
        bmp.CopyPixels(outPx, bw * 4, 0);
        for (int i = 3; i < outPx.Length; i += 4) outPx[i] = 255;
        return (outPx, bw, bh, src, scale);
    }

    /// <summary>Cuts out any rectangle, scaled so text <paramref name="textHeight"/> px tall becomes
    /// <paramref name="targetHeight"/> px, with a margin.</summary>
    public static (byte[] Pixels, int Width, int Height, Int32Rect Source, double Scale) CropRect(
        byte[] px, int w, int h, Int32Rect r, int textHeight, int targetHeight)
    {
        var strip = new Strip(r, 1, 1, 0, r.Height, r, Math.Max(1, textHeight), 2);
        return Crop(px, w, h, strip, targetHeight, 0.6);
    }

    // ---------- glyphs: connected areas of contrast edges ----------

    private readonly record struct Box(int X0, int Y0, int X1, int Y1) // X1/Y1 exclusive
    {
        public int W => X1 - X0;
        public int H => Y1 - Y0;
    }

    private static List<Box> FindGlyphs(byte[] px, int w, int h, List<Box> bars)
    {
        var lum = new byte[w * h];
        for (int i = 0, j = 0; i < lum.Length; i++, j += 4)
            lum[i] = (byte)((px[j + 2] * 299 + px[j + 1] * 587 + px[j] * 114) / 1000);

        const int T = 40;
        var edge = new bool[w * h];
        // Compare with neighbours 1 and 2 pixels away, so soft (blurry, zoomed) text has edges too.
        const int T2 = 55;
        for (int y = 0; y < h - 2; y++)
        {
            int o = y * w;
            for (int x = 0; x < w - 2; x++)
            {
                int v = lum[o + x];
                if (Math.Abs(v - lum[o + x + 1]) > T || Math.Abs(v - lum[o + x + w]) > T ||
                    Math.Abs(v - lum[o + x + 2]) > T2 || Math.Abs(v - lum[o + x + 2 * w]) > T2)
                    edge[o + x] = true;
            }
        }

        var boxes = new List<Box>();
        var stack = new Stack<int>();
        for (int start = 0; start < edge.Length; start++)
        {
            if (!edge[start]) continue;
            edge[start] = false;
            stack.Push(start);
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = 0, y1 = 0;
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int x = p % w, y = p / w;
                if (x < x0) x0 = x; if (x > x1) x1 = x;
                if (y < y0) y0 = y; if (y > y1) y1 = y;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= h) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx;
                        if (nx < 0 || nx >= w) continue;
                        int q = ny * w + nx;
                        if (edge[q]) { edge[q] = false; stack.Push(q); }
                    }
                }
            }
            var box = new Box(x0, y0, x1 + 2, y1 + 2);
            // Skip window borders, rules, frames and big pictures.
            if (box.H > 320 || box.W > 600) continue;
            if (box.W > 25 * box.H && box.W > 60) { if (box.H <= 8) bars.Add(box); continue; } // fraction bar, root line, rule
            if (box.H <= 6 && box.W >= 8 * box.H && box.W >= 20) bars.Add(box); // shorter bars: also part of text ("=", "−")
            if (box.H > 12 * box.W && box.H > 40) continue;
            boxes.Add(box);
        }
        return boxes;
    }

    /// <summary>Removes dotted and dashed lines (worksheet borders, separators): five or more small or thin
    /// shapes lined up in a row or column, close together.</summary>
    private static void RemoveDottedLines(List<Box> glyphs)
    {
        static bool Mark(Box b) => Math.Max(b.W, b.H) <= 16 || b.W >= 4 * b.H || b.H >= 4 * b.W;
        var marks = glyphs.Where(Mark).ToList();
        var remove = new HashSet<Box>();
        foreach (bool vertical in new[] { true, false })
        {
            // Sort along the line, and chain marks whose centres line up across it.
            var sorted = marks.OrderBy(b => vertical ? b.X0 + b.X1 : b.Y0 + b.Y1).ToList();
            var used = new HashSet<Box>();
            foreach (var seed in sorted)
            {
                if (used.Contains(seed)) continue;
                double c = vertical ? (seed.X0 + seed.X1) / 2.0 : (seed.Y0 + seed.Y1) / 2.0;
                var row = sorted.Where(b => Math.Abs((vertical ? (b.X0 + b.X1) / 2.0 : (b.Y0 + b.Y1) / 2.0) - c) <= 4)
                                .OrderBy(b => vertical ? b.Y0 : b.X0).ToList();
                foreach (var b in row) used.Add(b);
                var chain = new List<Box>();
                for (int i = 0; i <= row.Count; i++)
                {
                    if (i < row.Count && chain.Count > 0)
                    {
                        var p = chain[^1]; var b = row[i];
                        int gap = vertical ? b.Y0 - p.Y1 : b.X0 - p.X1;
                        int size = Math.Max(12, vertical ? Math.Max(p.H, b.H) : Math.Max(p.W, b.W));
                        if (gap <= 2 * size) { chain.Add(b); continue; }
                    }
                    if (chain.Count >= 5) foreach (var x in chain) remove.Add(x);
                    chain.Clear();
                    if (i < row.Count) chain.Add(row[i]);
                }
            }
        }
        glyphs.RemoveAll(remove.Contains);
    }

    /// <summary>Empty rectangles about the size of the text: boxes for an answer. Taken out of the glyphs
    /// so they aren't read as "0" or "D".</summary>
    private static List<Box> FindAnswerBoxes(byte[] px, int w, int h, List<Box> glyphs)
    {
        byte L(int x, int y) { int i = (y * w + x) * 4; return (byte)((px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000); }
        var found = new List<Box>();
        foreach (var b in glyphs)
        {
            if (b.W < 18 || b.H < 18 || b.W > 400 || b.H > 300 || b.W > 4 * b.H || b.W < 0.8 * b.H) continue;
            // Inside: plain, one colour.
            int ix0 = b.X0 + Math.Max(4, b.W / 6), ix1 = b.X1 - Math.Max(4, b.W / 6);
            int iy0 = b.Y0 + Math.Max(4, b.H / 6), iy1 = b.Y1 - Math.Max(4, b.H / 6);
            if (ix1 - ix0 < 6 || iy1 - iy0 < 6) continue;
            int lo = 255, hi = 0;
            for (int y = iy0; y < iy1; y += 2)
                for (int x = ix0; x < ix1; x += 2) { int v = L(x, y); if (v < lo) lo = v; if (v > hi) hi = v; }
            if (hi - lo > 30) continue;
            int bg = (lo + hi) / 2;
            // Its sides: a line all the way along each one (a "0" or "O" has no corners or straight sides).
            bool Side(bool horizontal, int fixedPos, int from, int to)
            {
                int hit = 0, n = 0;
                for (int t = from; t < to; t += 2)
                {
                    n++;
                    for (int d = -1; d <= 4; d++)
                    {
                        int x = horizontal ? t : fixedPos + (fixedPos < (b.X0 + b.X1) / 2 ? d : -d);
                        int y = horizontal ? fixedPos + (fixedPos < (b.Y0 + b.Y1) / 2 ? d : -d) : t;
                        if (x < 0 || y < 0 || x >= w || y >= h) continue;
                        if (Math.Abs(L(x, y) - bg) > 25) { hit++; break; }
                    }
                }
                return n > 0 && hit >= 0.9 * n;
            }
            // (Rounded corners, as on web pages, are allowed: the sides are checked from a little way in.)
            int ex = Math.Max(3, b.W / 10), ey = Math.Max(3, b.H / 10);
            if (Side(true, b.Y0, b.X0 + ex, b.X1 - ex) && Side(true, b.Y1 - 2, b.X0 + ex, b.X1 - ex) &&
                Side(false, b.X0, b.Y0 + ey, b.Y1 - ey) && Side(false, b.X1 - 2, b.Y0 + ey, b.Y1 - ey))
                found.Add(b);
        }
        glyphs.RemoveAll(found.Contains);
        return found;
    }

    /// <summary>Puts several areas side by side on one line (e.g. the rows of a column problem, which read
    /// badly on their own), scaled so text <paramref name="textHeight"/> px tall becomes <paramref name="target"/> px.</summary>
    public static (byte[] Pixels, int Width, int Height) SideBySide(byte[] px, int w, int h, IList<Int32Rect> areas, int textHeight, int target,
                                                                  double gapFactor = 1.2)
    {
        double s = Math.Clamp((double)target / Math.Max(1, textHeight), 0.1, 4);
        int margin = target, gap = (int)(target * gapFactor);
        var parts = new List<(byte[] P, int W, int H)>();
        foreach (var a in areas)
        {
            var crop = new byte[a.Width * a.Height * 4];
            for (int y = 0; y < a.Height; y++) Buffer.BlockCopy(px, ((a.Y + y) * w + a.X) * 4, crop, y * a.Width * 4, a.Width * 4);
            BitmapSource bmp = BitmapSource.Create(a.Width, a.Height, 96, 96, PixelFormats.Bgra32, null, crop, a.Width * 4);
            bmp = new TransformedBitmap(bmp, new ScaleTransform(s, s));
            var p = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
            bmp.CopyPixels(p, bmp.PixelWidth * 4, 0);
            parts.Add((p, bmp.PixelWidth, bmp.PixelHeight));
        }
        int W = margin * 2 + parts.Sum(p => p.W) + gap * (parts.Count - 1), H = margin * 2 + parts.Max(p => p.H);
        var o = new byte[W * H * 4];
        int bi = (areas[0].Y * w + areas[0].X) * 4; // background: the corner of the first area
        for (int i = 0; i < o.Length; i += 4) { o[i] = px[bi]; o[i + 1] = px[bi + 1]; o[i + 2] = px[bi + 2]; o[i + 3] = 255; }
        int x0 = margin;
        foreach (var (p, pw, ph) in parts)
        {
            int y0 = margin + (H - 2 * margin - ph) / 2;
            for (int y = 0; y < ph; y++) Buffer.BlockCopy(p, y * pw * 4, o, ((y0 + y) * W + x0) * 4, pw * 4);
            x0 += pw + gap;
        }
        for (int i = 3; i < o.Length; i += 4) o[i] = 255;
        return (o, W, H);
    }

    /// <summary>How many separate characters (runs of columns with ink) an area holds.</summary>
    public static int CountPieces(byte[] px, int w, int h, Int32Rect r)
    {
        byte L(int x, int y) { int i = (y * w + x) * 4; return (byte)((px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000); }
        int bg = L(r.X, r.Y), n = 0;
        bool prev = false;
        for (int x = r.X; x < r.X + r.Width; x++)
        {
            bool ink = false;
            for (int y = r.Y; y < r.Y + r.Height && !ink; y++) ink = Math.Abs(L(x, y) - bg) > 70;
            if (ink && !prev) n++;
            prev = ink;
        }
        return n;
    }

    /// <summary>The separate characters of an area (runs of columns with ink), each cut to its ink.</summary>
    public static List<Int32Rect> Pieces(byte[] px, int w, int h, Int32Rect r)
    {
        byte L(int x, int y) { int i = (y * w + x) * 4; return (byte)((px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000); }
        int bg = L(r.X, r.Y);
        bool Ink(int x, int y) => Math.Abs(L(x, y) - bg) > 70;
        var list = new List<Int32Rect>();
        int x0 = -1;
        for (int x = r.X; x <= r.X + r.Width; x++)
        {
            bool ink = false;
            if (x < r.X + r.Width) for (int y = r.Y; y < r.Y + r.Height && !ink; y++) ink = Ink(x, y);
            if (ink && x0 < 0) x0 = x;
            if (!ink && x0 >= 0)
            {
                int y0 = r.Y + r.Height, y1 = r.Y;
                for (int xx = x0; xx < x; xx++) for (int y = r.Y; y < r.Y + r.Height; y++) if (Ink(xx, y)) { y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
                list.Add(new Int32Rect(x0, y0, x - x0, y1 - y0 + 1));
                x0 = -1;
            }
        }
        return list;
    }

    /// <summary>Which operator a character is, by its shape: "+", "−", "×", "÷" or "=" (null for anything else).
    /// <paramref name="bg"/> is the background brightness, <paramref name="lineH"/> the height of the digits.</summary>
    public static char? OperatorShape(byte[] px, int w, int h, Int32Rect p, int bg, int lineH)
    {
        byte L(int x, int y) { int i = (y * w + x) * 4; return (byte)((px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000); }
        bool Ink(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && Math.Abs(L(x, y) - bg) > 70;
        int W = p.Width, H = p.Height;
        if (W < 3 || H > 0.85 * lineH || W > 1.6 * lineH) return null;
        int x0 = p.X, x1 = p.X + W, y0 = p.Y, y1 = p.Y + H;
        if (H <= 0.35 * W && W >= 4) return '−'; // a flat bar (an "=" has two, and is taller)
        int cx = x0 + W / 2;
        var runs = new List<(int From, int To)>();
        int? open = null;
        for (int y = y0; y <= y1; y++)
        {
            bool ink = y < y1 && (Ink(cx - 1, y) || Ink(cx, y) || Ink(cx + 1, y));
            if (ink && open == null) open = y;
            if (!ink && open != null) { runs.Add((open.Value, y)); open = null; }
        }
        int Span(int y) { int n = 0; for (int x = x0; x < x1; x++) if (Ink(x, y)) n++; return n; }
        if (runs.Count == 3 && Span((runs[1].From + runs[1].To) / 2) >= 0.7 * W) return '÷';
        if (runs.Count == 2 && Span((runs[0].From + runs[0].To) / 2) >= 0.7 * W && Span((runs[1].From + runs[1].To) / 2) >= 0.7 * W
            && runs[0].To - runs[0].From <= 0.35 * H && runs[1].To - runs[1].From <= 0.35 * H) return '=';
        if (runs.Count != 1 || W < 4 || H < 4 || W > 1.7 * H || H > 1.7 * W) return null;
        int down = runs[0].To - runs[0].From;
        int my = y0 + H / 2, across = 0;
        for (int x = x0; x < x1; x++) if (Ink(x, my - 1) || Ink(x, my) || Ink(x, my + 1)) across++;
        bool Corner(int cx0, int cy0)
        {
            int qw = Math.Max(1, W * 3 / 10), qh = Math.Max(1, H * 3 / 10);
            for (int y = cy0; y < cy0 + qh; y++) for (int x = cx0; x < cx0 + qw; x++) if (Ink(x, y)) return true;
            return false;
        }
        int rx = x1 - Math.Max(1, W * 3 / 10), ry = y1 - Math.Max(1, H * 3 / 10);
        bool tl = Corner(x0, y0), tr = Corner(rx, y0), bl = Corner(x0, ry), br = Corner(rx, ry);
        if (down >= 0.85 * H && across >= 0.85 * W && !tl && !tr && !bl && !br) return '+';
        if (tl && tr && bl && br && down < 0.85 * H) return '×';
        return null;
    }

    /// <summary>Splits the operator off the front of a row ("× 6", "+ 21"), recognising it by its shape:
    /// "×" crosses corner to corner, "+" has a stroke straight down the middle, "−" is a flat bar.
    /// Returns the operator and the area of the number after it, or null.</summary>
    public static (char Op, Int32Rect Number)? SplitOperator(byte[] px, int w, int h, Int32Rect row)
    {
        if (row.Width < 6 || row.Height < 6) return null;
        byte L(int x, int y) { int i = (y * w + x) * 4; return (byte)((px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000); }
        int bg = L(row.X, row.Y);
        bool Ink(int x, int y) => Math.Abs(L(x, y) - bg) > 70;
        int X1 = row.X + row.Width, Y1 = row.Y + row.Height;
        var col = new bool[row.Width];
        int iy0 = Y1, iy1 = row.Y;
        for (int x = row.X; x < X1; x++)
            for (int y = row.Y; y < Y1; y++)
                if (Ink(x, y)) { col[x - row.X] = true; iy0 = Math.Min(iy0, y); iy1 = Math.Max(iy1, y); }
        int inkH = iy1 - iy0 + 1;
        if (inkH < 6) return null;
        // Pieces: runs of columns with ink.
        var pieces = new List<(int From, int To)>();
        for (int x = 0; x < col.Length; x++)
        {
            if (!col[x]) continue;
            int s = x; while (x < col.Length && col[x]) x++;
            pieces.Add((row.X + s, row.X + x));
        }
        if (pieces.Count < 2) return null;
        var (ox0, ox1) = pieces[0];
        int oy0 = Y1, oy1 = row.Y;
        for (int x = ox0; x < ox1; x++) for (int y = row.Y; y < Y1; y++) if (Ink(x, y)) { oy0 = Math.Min(oy0, y); oy1 = Math.Max(oy1, y); }
        int W = ox1 - ox0, H = oy1 - oy0 + 1;
        if (H > 0.8 * inkH || W > 1.5 * inkH) return null; // a digit, not an operator
        if (pieces[1].From - ox1 < 1) return null;

        char op;
        int cx = (ox0 + ox1) / 2, cy = (oy0 + oy1) / 2;
        int down = 0; for (int y = oy0; y <= oy1; y++) if (Ink(cx, y) || Ink(Math.Max(ox0, cx - 1), y) || Ink(Math.Min(ox1 - 1, cx + 1), y)) down++;
        int across = 0; for (int x = ox0; x < ox1; x++) if (Ink(x, cy) || Ink(x, cy - 1) || Ink(x, cy + 1)) across++;
        bool Corner(int x0, int y0)
        {
            int qw = Math.Max(2, W / 4), qh = Math.Max(2, H / 4);
            for (int y = y0; y < y0 + qh; y++) for (int x = x0; x < x0 + qw; x++) if (x < ox1 && y <= oy1 && Ink(x, y)) return true;
            return false;
        }
        int qx = ox1 - Math.Max(2, W / 4), qy = oy1 + 1 - Math.Max(2, H / 4);
        bool corners = Corner(ox0, oy0) && Corner(qx, oy0) && Corner(ox0, qy) && Corner(qx, qy);
        if (H <= 0.35 * W && W >= 4) op = '-';
        else if (down >= 0.8 * H && across >= 0.8 * W && !corners) op = '+';
        else if (corners && down < 0.8 * H) op = '×';
        else return null;
        int nx0 = pieces[1].From;
        int nx1 = pieces[^1].To;
        return (op, new Int32Rect(nx0, row.Y, nx1 - nx0, row.Height));
    }

    /// <summary>
    /// Handwriting-style fonts draw "4" open at the top (like "Ч"), which text reading doesn't know.
    /// Each one found is redrawn as a printed "4": the left upright is replaced by a slanted stroke
    /// from the top of the right upright down to the crossbar. Returns a changed copy, or the same picture.
    /// </summary>
    private static byte[] CloseOpenFours(byte[] px, int w, int h, List<Box> glyphs)
    {
        byte L(byte[] p, int x, int y) { int i = (y * w + x) * 4; return (byte)((p[i + 2] * 299 + p[i + 1] * 587 + p[i] * 114) / 1000); }
        byte[]? o = null;
        foreach (var g in glyphs)
        {
            int W = g.W, H = g.H;
            if (H < 12 || H > 200 || W < 0.35 * H || W > 1.1 * H) continue;
            int x0 = g.X0, y0 = g.Y0, x1 = Math.Min(w, g.X1), y1 = Math.Min(h, g.Y1);
            int bg = L(px, Math.Max(0, x0 - 1), Math.Max(0, y0 - 1));
            bool Ink(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && Math.Abs(L(px, x, y) - bg) > 70;

            // Ink extent (the box is a little bigger than the ink).
            int ix0 = x1, ix1 = x0, iy0 = y1, iy1 = y0;
            for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++)
                if (Ink(x, y)) { ix0 = Math.Min(ix0, x); ix1 = Math.Max(ix1, x); iy0 = Math.Min(iy0, y); iy1 = Math.Max(iy1, y); }
            int iw = ix1 - ix0 + 1, ih = iy1 - iy0 + 1;
            if (ih < 10 || iw < 0.3 * ih || iw > 1.0 * ih) continue;
            int Run(int x) { int n = 0; for (int y = iy0; y <= iy1; y++) if (Ink(x, y)) n++; return n; }

            // Right upright: a column in the right part inked nearly top to bottom.
            int rx = -1;
            for (int x = ix1; x >= ix0 + iw / 2; x--) if (Run(x) >= 0.85 * ih) { rx = x; break; }
            if (rx < 0) continue;
            int rxl = rx; while (rxl - 1 > ix0 && Run(rxl - 1) >= 0.85 * ih) rxl--; // its left edge
            // Left upright: left columns inked from the top down to about the middle, not below.
            int leftW = Math.Max(2, (rxl - ix0) / 3);
            bool upper = false, lower = false;
            for (int x = ix0; x < ix0 + leftW; x++)
            {
                for (int y = iy0; y < iy0 + ih / 4; y++) if (Ink(x, y)) upper = true;
                for (int y = iy0 + (int)(0.72 * ih); y <= iy1; y++) if (Ink(x, y)) lower = true;
            }
            if (!upper || lower) continue;
            // Crossbar: a row between a third and three quarters down, inked from the left upright to the right one.
            int barY = -1, bestSpan = 0;
            for (int y = iy0 + ih / 3; y <= iy0 + 3 * ih / 4; y++)
            {
                int n = 0; for (int x = ix0; x < rxl; x++) if (Ink(x, y)) n++;
                if (n > bestSpan) { bestSpan = n; barY = y; }
            }
            if (barY < 0 || bestSpan < 0.75 * (rxl - ix0)) continue;
            // Open at the top: nothing between the two uprights there.
            bool open = true;
            int gapX0 = ix0 + leftW + 1;
            for (int y = iy0; y < iy0 + ih / 6 && open; y++) for (int x = gapX0; x < rxl - 1; x++) if (Ink(x, y)) { open = false; break; }
            if (!open || rxl - gapX0 < 3) continue;
            // Bar thickness = stroke width.
            int barTop = barY, barBot = barY;
            int mx = (ix0 + rxl) / 2;
            while (barTop - 1 > iy0 && Ink(mx, barTop - 1)) barTop--;
            while (barBot + 1 < iy1 && Ink(mx, barBot + 1)) barBot++;
            int sw = Math.Max(2, barBot - barTop + 1);

            o ??= (byte[])px.Clone();
            // Ink colour: the darkest-contrast pixel on the right upright.
            int ii = ((iy0 + ih / 2) * w + (rxl + rx) / 2) * 4;
            byte cb = px[ii], cg = px[ii + 1], cr = px[ii + 2];
            int bi = (Math.Max(0, y0 - 1) * w + Math.Max(0, x0 - 1)) * 4;
            byte bb = px[bi], bgc = px[bi + 1], br = px[bi + 2];
            // Rub out the left upright (everything above the bar, left of the right upright)...
            for (int y = iy0; y < barTop; y++)
                for (int x = ix0; x < rxl; x++)
                { int i = (y * w + x) * 4; o[i] = bb; o[i + 1] = bgc; o[i + 2] = br; }
            // ...and draw the slanted stroke from the top of the right upright to the left end of the bar.
            double ax = rxl + sw / 2.0, ay = iy0 + sw / 2.0, bx = ix0 + sw / 2.0, by = (barTop + barBot) / 2.0;
            int steps = (int)Math.Ceiling(Math.Max(Math.Abs(ax - bx), Math.Abs(ay - by))) * 2;
            for (int s = 0; s <= steps; s++)
            {
                double t = (double)s / steps, cx = ax + (bx - ax) * t, cy = ay + (by - ay) * t;
                for (int dy = -sw / 2; dy <= sw / 2; dy++)
                    for (int dx = -sw / 2; dx <= sw / 2; dx++)
                    {
                        int x = (int)Math.Round(cx) + dx, y = (int)Math.Round(cy) + dy;
                        if (x < 0 || y < 0 || x >= w || y >= h) continue;
                        int i = (y * w + x) * 4; o[i] = cb; o[i + 1] = cg; o[i + 2] = cr;
                    }
            }
        }
        return o ?? px;
    }

    /// <summary>"+" (two strokes crossing in the middle, nothing in the corners) and "=" (two short bars
    /// one above the other), found from the pixels.</summary>
    private static List<(char Op, Box Box)> FindPlusAndEquals(byte[] px, int w, int h, List<Box> glyphs)
    {
        byte L(int x, int y) { int i = (y * w + x) * 4; return (byte)((px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000); }
        var found = new List<(char, Box)>();
        foreach (var g in glyphs)
        {
            if (g.W < 6 || g.W > 100 || g.H > 100) continue;
            int bg = L(Math.Max(0, g.X0 - 1), Math.Max(0, g.Y0 - 1));
            bool Ink(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && Math.Abs(L(x, y) - bg) > 60;
            bool Seen(Box r) => found.Any(f => f.Item2.X0 < r.X1 && r.X0 < f.Item2.X1 && f.Item2.Y0 < r.Y1 && r.Y0 < f.Item2.Y1);

            // "=": one bar here (the other is its own shape) or both bars in one shape.
            Box er = g.W >= 2.5 * g.H
                ? new Box(g.X0, Math.Max(0, (g.Y0 + g.Y1) / 2 - (int)(0.6 * g.W)), g.X1, Math.Min(h, (g.Y0 + g.Y1) / 2 + (int)(0.6 * g.W) + 1))
                : g;
            if (g.W >= 1.2 * g.H && !Seen(er))
            {
                int cx = (er.X0 + er.X1) / 2;
                var runs = new List<(int From, int To)>();
                int? open = null;
                for (int y = er.Y0; y <= er.Y1; y++)
                {
                    bool ink = y < er.Y1 && (Ink(cx - 1, y) || Ink(cx, y) || Ink(cx + 1, y));
                    if (ink && open == null) open = y;
                    if (!ink && open != null) { runs.Add((open.Value, y)); open = null; }
                }
                if (runs.Count == 2)
                {
                    int Span(int y) { int n = 0; for (int x = er.X0; x < er.X1; x++) if (Ink(x, y)) n++; return n; }
                    int s1 = Span((runs[0].From + runs[0].To) / 2), s2 = Span((runs[1].From + runs[1].To) / 2);
                    int t1 = runs[0].To - runs[0].From, t2 = runs[1].To - runs[1].From, gap = runs[1].From - runs[0].To;
                    int bw = er.X1 - er.X0;
                    bool clear = true;
                    for (int y = runs[0].To; y < runs[1].From && clear; y++) for (int x = er.X0; x < er.X1; x++) if (Ink(x, y)) { clear = false; break; }
                    if (clear && s1 >= 0.6 * bw && s2 >= 0.6 * bw && Math.Abs(s1 - s2) <= 0.25 * bw &&
                        t1 <= 0.3 * bw && t2 <= 0.3 * bw && gap >= 1 && gap <= 0.7 * bw)
                    {
                        found.Add(('=', new Box(er.X0, runs[0].From, er.X1, runs[1].To)));
                        continue;
                    }
                }
            }

            // "+".
            if (g.H < 6 || g.W < 0.6 * g.H || g.W > 1.6 * g.H || Seen(g)) continue;
            int ix0 = g.X1, ix1 = g.X0, iy0 = g.Y1, iy1 = g.Y0, inkN = 0;
            for (int y = g.Y0; y < Math.Min(h, g.Y1); y++) for (int x = g.X0; x < Math.Min(w, g.X1); x++)
                if (Ink(x, y)) { inkN++; ix0 = Math.Min(ix0, x); ix1 = Math.Max(ix1, x); iy0 = Math.Min(iy0, y); iy1 = Math.Max(iy1, y); }
            int iw = ix1 - ix0 + 1, ih = iy1 - iy0 + 1;
            if (iw < 5 || ih < 5 || iw < 0.7 * ih || iw > 1.4 * ih || inkN > 0.5 * iw * ih) continue;
            int mx = (ix0 + ix1) / 2, my = (iy0 + iy1) / 2;
            int down = 0, across = 0;
            for (int y = iy0; y <= iy1; y++) if (Ink(mx - 1, y) || Ink(mx, y) || Ink(mx + 1, y)) down++;
            for (int x = ix0; x <= ix1; x++) if (Ink(x, my - 1) || Ink(x, my) || Ink(x, my + 1)) across++;
            if (down < 0.9 * ih || across < 0.9 * iw) continue;
            bool CornerEmpty(int x0, int y0)
            {
                int qw = Math.Max(1, iw * 3 / 10), qh = Math.Max(1, ih * 3 / 10);
                for (int y = y0; y < y0 + qh; y++) for (int x = x0; x < x0 + qw; x++) if (Ink(x, y)) return false;
                return true;
            }
            int rx = ix1 + 1 - Math.Max(1, iw * 3 / 10), ry = iy1 + 1 - Math.Max(1, ih * 3 / 10);
            if (CornerEmpty(ix0, iy0) && CornerEmpty(rx, iy0) && CornerEmpty(ix0, ry) && CornerEmpty(rx, ry))
                found.Add(('+', new Box(ix0, iy0, ix1 + 1, iy1 + 1)));
        }
        return found;
    }

    /// <summary>A copy of the picture with the given areas painted in the colour just inside them.</summary>
    private static byte[] Blank(byte[] px, int w, int h, List<Box> areas)
    {
        var o = (byte[])px.Clone();
        foreach (var a in areas)
        {
            int si = ((a.Y0 + a.H / 2) * w + a.X0 + a.W / 2) * 4;
            for (int y = Math.Max(0, a.Y0 - 2); y < Math.Min(h, a.Y1 + 2); y++)
                for (int x = Math.Max(0, a.X0 - 2); x < Math.Min(w, a.X1 + 2); x++)
                {
                    int i = (y * w + x) * 4;
                    o[i] = px[si]; o[i + 1] = px[si + 1]; o[i + 2] = px[si + 2]; o[i + 3] = 255;
                }
        }
        return o;
    }

    /// <summary>"÷": a short bar with a dot centred above and below it. Found from the pixels: straight
    /// down the middle there are three marks (dot, bar, dot), where a "+" has one long stroke.</summary>
    private static List<Box> FindDivideSigns(byte[] px, int w, int h, List<Box> glyphs)
    {
        byte L(int x, int y) { int i = (y * w + x) * 4; return (byte)((px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000); }
        var found = new List<Box>();
        foreach (var g in glyphs)
        {
            if (g.W < 7 || g.W > 120) continue;
            Box r;
            if (g.W >= 2.5 * g.H) // the bar alone (its dots are separate shapes): look above and below it
            {
                int cy = (g.Y0 + g.Y1) / 2, reach = (int)(1.0 * g.W);
                r = new Box(g.X0, Math.Max(0, cy - reach), g.X1, Math.Min(h, cy + reach + 1));
            }
            else if (g.H <= 1.6 * g.W) r = g;
            else continue;
            if (found.Any(f => f.X0 < r.X1 && r.X0 < f.X1 && f.Y0 < r.Y1 && r.Y0 < f.Y1)) continue;

            int bg = L(Math.Max(0, r.X0 - 1), Math.Max(0, r.Y0 - 1));
            // Two tries: small signs blur together where dot and bar are close, so also count only the darkest pixels.
            Box? hit = null;
            // Also look a little above and below: a dot can join the bar as one shape and the other stay apart.
            var tall = new Box(g.X0, Math.Max(0, g.Y0 - (int)(0.6 * g.W)), g.X1, Math.Min(h, g.Y1 + (int)(0.6 * g.W)));
            foreach (var area in new[] { r, tall })
            {
                foreach (int thr in new[] { 70, 100, 130, 45 })
                {
                    hit = DivideAt(area, thr);
                    if (hit != null) break;
                }
                if (hit != null) break;
            }
            if (hit != null) found.Add(hit.Value);
            continue;

            Box? DivideAt(Box r, int thr)
            {
            bool Ink(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && Math.Abs(L(x, y) - bg) > thr;
            int cx = (r.X0 + r.X1) / 2;
            // Marks down the middle.
            var runs = new List<(int From, int To)>();
            int? open = null;
            for (int y = r.Y0; y <= r.Y1; y++)
            {
                bool ink = y < r.Y1 && (Ink(cx - 1, y) || Ink(cx, y) || Ink(cx + 1, y));
                if (ink && open == null) open = y;
                if (!ink && open != null) { runs.Add((open.Value, y)); open = null; }
            }
            if (runs.Count != 3) return null;
            int H = r.Y1 - r.Y0;
            var (top, mid, bot) = (runs[0], runs[1], runs[2]);
            if (top.To - top.From > 0.4 * H || bot.To - bot.From > 0.4 * H || mid.To - mid.From > 0.3 * H) return null;
            // Clear rows between the marks, all the way across (a "6" or "8" joins up at the side).
            bool Clear(int y0, int y1)
            {
                for (int y = y0; y < y1; y++)
                    for (int x = r.X0; x < r.X1; x++) if (Ink(x, y)) return false;
                return true;
            }
            if (!Clear(top.To, mid.From) || !Clear(mid.To, bot.From)) return null;
            // The bar: across most of the width, at the middle mark's height.
            int my = (mid.From + mid.To) / 2, across = 0;
            for (int x = r.X0; x < r.X1; x++) if (Ink(x, my)) across++;
            if (across < 0.6 * (r.X1 - r.X0)) return null;
            // The dots: narrower than the bar.
            int DotWidth(int y) { int n = 0; for (int x = r.X0; x < r.X1; x++) if (Ink(x, y)) n++; return n; }
            if (DotWidth((top.From + top.To) / 2) > 0.7 * across || DotWidth((bot.From + bot.To) / 2) > 0.7 * across) return null;
            return new Box(r.X0, top.From, r.X1, bot.To);
            }
        }
        return found;
    }

    // ---------- blocks: shapes close together in any direction ----------

    private static List<Block> FindBlocks(List<Box> glyphs, List<Box> bars)
    {
        var e = glyphs.Select(g => (Box: g, Bar: false)).Concat(bars.Select(b => (Box: b, Bar: true)))
                      .OrderBy(x => x.Box.X0).ToList();
        int n = e.Count;
        if (n == 0 || n > 20000) return new();
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }

        for (int i = 0; i < n; i++)
        {
            var a = e[i];
            int reach = a.Box.X1 + (int)(0.8 * Math.Max(a.Box.H, 100));
            for (int j = i + 1; j < n && e[j].Box.X0 <= reach; j++)
            {
                var b = e[j];
                double s;
                if (a.Bar && b.Bar) continue;
                if (a.Bar) s = b.Box.H;
                else if (b.Bar) s = a.Box.H;
                else
                {
                    int lo = Math.Min(a.Box.H, b.Box.H), hi = Math.Max(a.Box.H, b.Box.H);
                    s = lo >= 0.25 * hi ? hi : lo * 2.0; // dots and small marks only join what's right next to them
                }
                int hgap = Math.Max(0, Math.Max(a.Box.X0, b.Box.X0) - Math.Min(a.Box.X1, b.Box.X1));
                int vgap = Math.Max(0, Math.Max(a.Box.Y0, b.Box.Y0) - Math.Min(a.Box.Y1, b.Box.Y1));
                if (hgap <= 0.8 * s && vgap <= 0.35 * s) parent[Find(i)] = Find(j);
            }
        }

        var blocks = new List<Block>();
        foreach (var grp in Enumerable.Range(0, n).GroupBy(Find))
        {
            var items = grp.Select(i => e[i]).ToList();
            var gl = items.Where(x => !x.Bar).Select(x => x.Box).ToList();
            if (gl.Count == 0) continue;
            int x0 = items.Min(x => x.Box.X0), y0 = items.Min(x => x.Box.Y0);
            int x1 = items.Max(x => x.Box.X1), y1 = items.Max(x => x.Box.Y1);
            int bw = x1 - x0, bh = y1 - y0;
            if (bh < 10 || bh > 400 || bw < 16 || bw > 30 * bh) continue;
            bool hasBar = items.Any(x => x.Bar);
            if (gl.Count < 2 && !hasBar) continue;

            // Raised small shapes (powers) also mean the layout matters.
            int hmax = gl.Max(g => g.H);
            var big = gl.Where(g => g.H >= 0.7 * hmax).ToList();
            double mid = (big.Min(g => g.Y0) + big.Max(g => g.Y1)) / 2.0;
            bool raised = gl.Any(g => g.H < 0.7 * hmax && g.H > 0.25 * hmax && g.Y1 < mid);
            blocks.Add(new Block(new Int32Rect(x0, y0, bw, bh), gl.Count, hasBar || raised));
        }
        return MergeRows(blocks);
    }

    /// <summary>Joins pieces of one formula that sit side by side, e.g. "√13" and "·(12 + 7√13)".</summary>
    private static List<Block> MergeRows(List<Block> blocks)
    {
        bool changed = true;
        while (changed && blocks.Count < 400)
        {
            changed = false;
            for (int i = 0; i < blocks.Count && !changed; i++)
                for (int j = i + 1; j < blocks.Count && !changed; j++)
                {
                    var a = blocks[i].Box; var b = blocks[j].Box;
                    int minH = Math.Min(a.Height, b.Height), maxH = Math.Max(a.Height, b.Height);
                    if (minH < 0.4 * maxH) continue;
                    int vOverlap = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
                    int hGap = Math.Max(a.X, b.X) - Math.Min(a.X + a.Width, b.X + b.Width);
                    if (vOverlap < 0.5 * minH || hGap > 0.6 * minH) continue;
                    int x0 = Math.Min(a.X, b.X), y0 = Math.Min(a.Y, b.Y);
                    int x1 = Math.Max(a.X + a.Width, b.X + b.Width), y1 = Math.Max(a.Y + a.Height, b.Y + b.Height);
                    blocks[i] = new Block(new Int32Rect(x0, y0, x1 - x0, y1 - y0), blocks[i].Glyphs + blocks[j].Glyphs,
                                          blocks[i].Structured || blocks[j].Structured);
                    blocks.RemoveAt(j);
                    changed = true;
                }
        }
        blocks.RemoveAll(b => b.Box.Width > 30 * b.Box.Height);
        return blocks;
    }

    // ---------- lines: glyphs side by side at the same height ----------

    private sealed class Line
    {
        public int X0, X1, Y0, Y1;      // overall bounds
        public int BandY0, BandY1;      // height of the main (not tiny) glyphs
        public int Count;
        public int Height => BandY1 - BandY0;
        public Line(Box b) { X0 = b.X0; X1 = b.X1; Y0 = BandY0 = b.Y0; Y1 = BandY1 = b.Y1; Count = 1; }

        public void Add(Box b)
        {
            X0 = Math.Min(X0, b.X0); X1 = Math.Max(X1, b.X1);
            Y0 = Math.Min(Y0, b.Y0); Y1 = Math.Max(Y1, b.Y1);
            if (b.H >= 0.45 * Height) { BandY0 = Math.Min(BandY0, b.Y0); BandY1 = Math.Max(BandY1, b.Y1); }
            Count++;
        }
    }

    private static List<Line> GroupLines(List<Box> glyphs)
    {
        glyphs.Sort((a, b) => a.X0.CompareTo(b.X0));
        var active = new List<Line>();
        var done = new List<Line>();
        foreach (var g in glyphs)
        {
            // Lines that ended too far to the left can't grow any more.
            for (int i = active.Count - 1; i >= 0; i--)
            {
                var l = active[i];
                if (g.X0 - l.X1 > 1.3 * Math.Max(l.Height, 10) + 4) { done.Add(l); active.RemoveAt(i); }
            }

            Line? best = null;
            double bestOverlap = 0;
            foreach (var l in active)
            {
                int overlap = Math.Min(g.Y1, l.BandY1) - Math.Max(g.Y0, l.BandY0);
                if (overlap < 0.4 * Math.Min(g.H, l.Height)) continue;
                if (g.H > 2.5 * l.Height && l.Count > 2) continue; // much taller: something else
                double gap = g.X0 - l.X1;
                if (gap > 1.3 * Math.Max(Math.Max(l.Height, g.H), 10) + 4) continue;
                double score = (double)overlap / Math.Max(1, Math.Min(g.H, l.Height));
                if (score > bestOverlap) { bestOverlap = score; best = l; }
            }
            if (best != null) best.Add(g); else active.Add(new Line(g));
        }
        done.AddRange(active);
        return done;
    }
}
