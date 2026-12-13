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
        blocks = FindBlocks(glyphs, bars);
        var lines = GroupLines(new List<Box>(glyphs));
        // A line of one shape is kept only if it's shaped like a character (a lone "4" in a column sum),
        // not a dot, a rule or an icon-sized blob.
        lines.RemoveAll(l => l.Count < 2 && !(l.Height >= 10 && l.Height <= 160 && (l.X1 - l.X0) >= 0.15 * l.Height && (l.X1 - l.X0) <= 1.2 * l.Height)
                             || l.Height < 8 || l.Height > 300);
        if (lines.Count == 0) return null;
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
        return new Layout(outPx, W, H, parts.Select(p => p.Strip).ToList());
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
