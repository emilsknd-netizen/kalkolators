using System.Runtime.InteropServices;

namespace Kalkolators.Scan;

/// <summary>Copies a rectangle of the screen into a BGRA pixel buffer (top-down rows).</summary>
internal static class ScreenCapture
{
    private const int SrcCopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000; // include other layered (transparent) windows

    public static byte[] Capture(int x, int y, int width, int height)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = CreateCompatibleDC(screen);
        IntPtr bmp = CreateCompatibleBitmap(screen, width, height);
        IntPtr old = SelectObject(mem, bmp);
        try
        {
            BitBlt(mem, 0, 0, width, height, screen, x, y, SrcCopy | CaptureBlt);
            SelectObject(mem, old);

            var info = new BitmapInfo
            {
                Size = Marshal.SizeOf<BitmapInfoHeaderOnly>(),
                Width = width,
                Height = -height, // negative = top-down
                Planes = 1,
                BitCount = 32,
            };
            var pixels = new byte[width * height * 4];
            GetDIBits(mem, bmp, 0, (uint)height, pixels, ref info, 0);
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255; // opaque
            try { RemoveCursor(pixels, x, y, width, height); } catch { /* never let this stop a scan */ }
            return pixels;
        }
        finally
        {
            DeleteObject(bmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // ---------- the mouse pointer ----------
    // Normally the pointer isn't part of a screen copy, but with some settings (a larger or coloured pointer,
    // some graphics drivers) Windows draws it into the screen itself, and then it gets read as a stroke or a
    // digit. If the pointer is found in the copy, it is painted over with what surrounds it.

    /// <summary>The current pointer drawn on black and on white (BGRA), with its size and hotspot.</summary>
    internal static (byte[] OnBlack, byte[] OnWhite, int W, int H, int HotX, int HotY, int X, int Y)? RenderCursor()
    {
        var ci = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref ci) || (ci.Flags & 1) == 0 || ci.Cursor == IntPtr.Zero) return null;
        if (!GetIconInfo(ci.Cursor, out var ii)) return null;
        try
        {
            var bm = new BitmapObj();
            IntPtr src = ii.Color != IntPtr.Zero ? ii.Color : ii.Mask;
            if (GetObject(src, Marshal.SizeOf<BitmapObj>(), ref bm) == 0) return null;
            int w = bm.Width, h = ii.Color != IntPtr.Zero ? bm.Height : bm.Height / 2;
            if (w <= 0 || h <= 0 || w > 512 || h > 512) return null;
            byte[] Draw(byte fill)
            {
                IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), bmp = CreateCompatibleBitmap(screen, w, h);
                IntPtr old = SelectObject(mem, bmp);
                try
                {
                    var px = new byte[w * h * 4];
                    for (int i = 0; i < px.Length; i++) px[i] = fill;
                    var info = new BitmapInfo { Size = Marshal.SizeOf<BitmapInfoHeaderOnly>(), Width = w, Height = -h, Planes = 1, BitCount = 32 };
                    SetDIBits(mem, bmp, 0, (uint)h, px, ref info, 0);
                    DrawIconEx(mem, 0, 0, ci.Cursor, w, h, 0, IntPtr.Zero, 3 /* DI_NORMAL */);
                    SelectObject(mem, old);
                    GetDIBits(mem, bmp, 0, (uint)h, px, ref info, 0);
                    return px;
                }
                finally { DeleteObject(bmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen); }
            }
            return (Draw(0), Draw(255), w, h, ii.HotX, ii.HotY, ci.X, ci.Y);
        }
        finally
        {
            if (ii.Mask != IntPtr.Zero) DeleteObject(ii.Mask);
            if (ii.Color != IntPtr.Zero) DeleteObject(ii.Color);
        }
    }

    private static void RemoveCursor(byte[] px, int x, int y, int width, int height)
    {
        var c = RenderCursor();
        if (c == null) return;
        var (onBlack, onWhite, cw, ch, hx, hy, cx, cy) = c.Value;
        EraseCursor(px, width, height, cx - hx - x, cy - hy - y, onBlack, onWhite, cw, ch);
    }

    /// <summary>
    /// If the pointer (drawn on black and white: <paramref name="onBlack"/>, <paramref name="onWhite"/>) appears
    /// in the picture at (<paramref name="ox"/>, <paramref name="oy"/>), paints it over with the colours beside
    /// it and returns true. Leaves the picture alone when the pointer isn't in it.
    /// </summary>
    internal static bool EraseCursor(byte[] px, int w, int h, int ox, int oy, byte[] onBlack, byte[] onWhite, int cw, int ch)
    {
        if (ox >= w || oy >= h || ox + cw <= 0 || oy + ch <= 0) return false;
        // Each pointer pixel: 0 = see-through, 1 = solid colour, 2 = inverts what's under it, 3 = partly see-through.
        var kind = new byte[cw * ch];
        for (int i = 0; i < kind.Length; i++)
        {
            int j = i * 4;
            int b = (onBlack[j] + onBlack[j + 1] + onBlack[j + 2]) / 3, wv = (onWhite[j] + onWhite[j + 1] + onWhite[j + 2]) / 3;
            kind[i] = (byte)(Math.Abs(b - wv) < 24 ? 1 : b < 24 && wv > 231 ? 0 : b > 231 && wv < 24 ? 2 : 3);
        }
        int Lum(int i) => (px[i] + px[i + 1] + px[i + 2]) / 3;
        // The nearest see-through pixel in the same row, inside the picture (what's around the pointer).
        int Beside(int cx, int cy)
        {
            for (int d = 1; d < cw + 2; d++)
                foreach (int nx in new[] { cx - d, cx + d })
                {
                    int ix = ox + nx, iy = oy + cy;
                    if (ix < 0 || ix >= w || iy < 0 || iy >= h) continue;
                    if (nx >= 0 && nx < cw && kind[cy * cw + nx] != 0) continue;
                    return (iy * w + ix) * 4;
                }
            return -1;
        }

        int solid = 0, solidMatch = 0, inv = 0, invMatch = 0;
        for (int cy = 0; cy < ch; cy++)
            for (int cx = 0; cx < cw; cx++)
            {
                int ix = ox + cx, iy = oy + cy;
                if (ix < 0 || iy < 0 || ix >= w || iy >= h) continue;
                int k = kind[cy * cw + cx], i = (iy * w + ix) * 4, j = (cy * cw + cx) * 4;
                if (k == 1)
                {
                    solid++;
                    if (Math.Abs(px[i] - onBlack[j]) < 40 && Math.Abs(px[i + 1] - onBlack[j + 1]) < 40 && Math.Abs(px[i + 2] - onBlack[j + 2]) < 40) solidMatch++;
                }
                else if (k == 2)
                {
                    inv++;
                    int n = Beside(cx, cy);
                    if (n >= 0 && Math.Abs(Lum(i) - (255 - Lum(n))) < 60 && Math.Abs(Lum(i) - Lum(n)) > 100) invMatch++;
                }
            }
        bool present = solid >= 10 ? solidMatch >= 0.9 * solid : inv >= 10 && invMatch >= 0.8 * inv;
        if (!present) return false;

        // Paint over it (left to right, so each pixel takes the colour beside it).
        var copy = (byte[])px.Clone();
        for (int cy = 0; cy < ch; cy++)
            for (int cx = 0; cx < cw; cx++)
            {
                int ix = ox + cx, iy = oy + cy;
                if (ix < 0 || iy < 0 || ix >= w || iy >= h || kind[cy * cw + cx] == 0) continue;
                int n = Beside(cx, cy);
                if (n < 0) continue;
                int i = (iy * w + ix) * 4;
                px[i] = copy[n]; px[i + 1] = copy[n + 1]; px[i + 2] = copy[n + 2];
            }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public int Size, Flags; public IntPtr Cursor; public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public bool IsIcon; public int HotX, HotY; public IntPtr Mask, Color; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapObj { public int Type, Width, Height, WidthBytes; public short Planes, BitsPixel; public IntPtr Bits; }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr obj, int size, ref BitmapObj bm);
    [DllImport("gdi32.dll")]
    private static extern int SetDIBits(IntPtr hdc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BitmapInfo info, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeaderOnly
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        public int Colors; // bmiColors[1], unused for 32-bit
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BitmapInfo info, uint usage);
}
