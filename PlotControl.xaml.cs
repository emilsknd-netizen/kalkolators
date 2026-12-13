using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Kalkolators;

public sealed record Curve(Func<double, double> F, Color Color);

/// <summary>
/// Interactive function plot: drag to pan, wheel to zoom, hover to trace the nearest curve.
/// Used by Graphing mode and by the Solver's graph card.
/// </summary>
public partial class PlotControl : UserControl
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly Color[] Palette =
    {
        Color.FromRgb(0x4C, 0xC2, 0xFF), Color.FromRgb(0xFF, 0x6B, 0x6B), Color.FromRgb(0x7E, 0xE7, 0x87),
        Color.FromRgb(0xF2, 0xCC, 0x60), Color.FromRgb(0xD2, 0xA8, 0xFF), Color.FromRgb(0xFF, 0x9F, 0x43),
    };

    private const double DefaultScale = 50;   // pixels per unit
    private const double MinScale = 1e-4, MaxScale = 1e7;

    private List<Curve> _curves = new();
    private List<Point> _marks = new();

    // View: world point (_cx, _cy) sits at the centre of the plot.
    private double _cx, _cy, _scale = DefaultScale;
    private (double cx, double cy, double scale) _home = (0, 0, DefaultScale);
    private (double xMin, double xMax, double yCenter)? _pendingFrame;

    private Point? _dragFrom;
    private double _dragCx, _dragCy;

    public PlotControl()
    {
        InitializeComponent();
        // Redraw in the new colours when the theme changes (only while on screen).
        Loaded += (_, _) => { Theme.Changed += Redraw; Redraw(); };
        Unloaded += (_, _) => Theme.Changed -= Redraw;
    }

    public void SetCurves(IEnumerable<Curve> curves, IEnumerable<Point>? marks = null)
    {
        _curves = curves.ToList();
        _marks = marks?.ToList() ?? new List<Point>();
        Redraw();
    }

    /// <summary>Shows x from <paramref name="xMin"/> to <paramref name="xMax"/>; this also becomes the "home" view.</summary>
    public void Frame(double xMin, double xMax, double yCenter)
    {
        _pendingFrame = (xMin, xMax, yCenter);
        Redraw();
    }

    // ---------- coordinates ----------

    private double W => PlotCanvas.ActualWidth;
    private double H => PlotCanvas.ActualHeight;
    private double ToPx(double x) => W / 2 + (x - _cx) * _scale;
    private double ToPy(double y) => H / 2 - (y - _cy) * _scale;
    private double ToX(double px) => _cx + (px - W / 2) / _scale;
    private double ToY(double py) => _cy - (py - H / 2) / _scale;

    // ---------- drawing ----------

    private static Brush MinorGrid => Theme.B("GridMinor");
    private static Brush MajorGrid => Theme.B("GridMajor");
    private static Brush AxisBrush => Theme.B("AxisBrush");
    private static Brush LabelBrush => Theme.B("TextDim");

    private void Redraw()
    {
        double w = W, h = H;
        PlotCanvas.Children.Clear();
        if (w <= 0 || h <= 0) return;

        if (_pendingFrame is { } f)
        {
            _scale = Math.Clamp(w / (f.xMax - f.xMin), MinScale, MaxScale);
            _cx = (f.xMin + f.xMax) / 2;
            _cy = f.yCenter;
            _home = (_cx, _cy, _scale);
            _pendingFrame = null;
        }

        double xMin = ToX(0), xMax = ToX(w), yMin = ToY(h), yMax = ToY(0);
        var (step, minor) = NiceStep(90 / _scale);

        AddLines(minor, xMin, xMax, yMin, yMax, MinorGrid);
        AddLines(step, xMin, xMax, yMin, yMax, MajorGrid);

        double ax = ToPx(0), ay = ToPy(0);
        var axes = new StreamGeometry();
        using (var g = axes.Open())
        {
            if (ax >= 0 && ax <= w) { g.BeginFigure(new Point(ax, 0), false, false); g.LineTo(new Point(ax, h), true, false); }
            if (ay >= 0 && ay <= h) { g.BeginFigure(new Point(0, ay), false, false); g.LineTo(new Point(w, ay), true, false); }
        }
        PlotCanvas.Children.Add(new Path { Data = axes, Stroke = AxisBrush, StrokeThickness = 1.2 });

        // Axis labels, pinned to the edge when the axis is off-screen.
        double labelY = Math.Clamp(ay + 3, 2, h - 18);
        double labelX = Math.Clamp(ax + 5, 4, w - 60);
        for (long i = (long)Math.Ceiling(xMin / step); i * step <= xMax; i++)
            if (i != 0) AddLabel(FormatNum(i * step), ToPx(i * step) + 3, labelY);
        for (long i = (long)Math.Ceiling(yMin / step); i * step <= yMax; i++)
            if (i != 0) AddLabel(FormatNum(i * step), labelX, ToPy(i * step) - 16);
        if (ax >= 0 && ax <= w && ay >= 0 && ay <= h) AddLabel("0", ax + 5, ay + 3);

        foreach (var c in _curves) DrawCurve(c.F, c.Color, w, h);

        foreach (var m in _marks)
        {
            var dot = new Ellipse { Width = 12, Height = 12, Fill = Theme.B("MarkFill"), Stroke = LabelBrush, StrokeThickness = 1 };
            Canvas.SetLeft(dot, ToPx(m.X) - 6);
            Canvas.SetTop(dot, ToPy(m.Y) - 6);
            PlotCanvas.Children.Add(dot);
        }
    }

    private void AddLines(double step, double xMin, double xMax, double yMin, double yMax, Brush brush)
    {
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            for (long i = (long)Math.Ceiling(xMin / step); i * step <= xMax; i++)
            {
                double px = Math.Round(ToPx(i * step)) + 0.5;
                g.BeginFigure(new Point(px, 0), false, false);
                g.LineTo(new Point(px, H), true, false);
            }
            for (long i = (long)Math.Ceiling(yMin / step); i * step <= yMax; i++)
            {
                double py = Math.Round(ToPy(i * step)) + 0.5;
                g.BeginFigure(new Point(0, py), false, false);
                g.LineTo(new Point(W, py), true, false);
            }
        }
        geo.Freeze();
        PlotCanvas.Children.Add(new Path { Data = geo, Stroke = brush, StrokeThickness = 1 });
    }

    private void AddLabel(string text, double x, double y)
    {
        var tb = new TextBlock { Text = text, Foreground = LabelBrush, FontSize = 11.5, FontFamily = new FontFamily("Segoe UI") };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        PlotCanvas.Children.Add(tb);
    }

    private void DrawCurve(Func<double, double> f, Color color, double w, double h)
    {
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            bool penDown = false;
            double prevPy = 0;
            for (double px = -1; px <= w + 1; px += 0.5)    // half-pixel sampling for smooth curves
            {
                double y = Eval(f, ToX(px));
                if (!double.IsFinite(y)) { penDown = false; continue; }

                double py = ToPy(y);
                // Lift the pen across vertical jumps (asymptotes like tan x or 1/x).
                if (penDown && Math.Abs(py - prevPy) > h * 1.5) penDown = false;

                var pt = new Point(px, Math.Clamp(py, -h * 4, h * 5));
                if (!penDown) { g.BeginFigure(pt, false, false); penDown = true; }
                else g.LineTo(pt, true, true);
                prevPy = py;
            }
        }
        geo.Freeze();
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        PlotCanvas.Children.Add(new Path
        {
            Data = geo, Stroke = brush, StrokeThickness = 2.5,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        });
    }

    private static double Eval(Func<double, double> f, double x)
    {
        try { return f(x); } catch { return double.NaN; }
    }

    /// <summary>Picks a 1/2/5 × 10ⁿ grid step at least <paramref name="raw"/> units wide.</summary>
    private static (double step, double minor) NiceStep(double raw)
    {
        double p = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double m = raw / p;
        double mant = m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10;
        double step = mant * p;
        return (step, step / (mant == 2 ? 4 : 5));
    }

    private static string FormatNum(double v)
    {
        if (Math.Abs(v) < 1e-12) return "0";
        return v.ToString("G6", Inv).Replace("-", "−");
    }

    // ---------- interaction ----------

    private void PlotArea_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void PlotArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = e.GetPosition(PlotCanvas);
        _dragCx = _cx;
        _dragCy = _cy;
        PlotArea.CaptureMouse();
        PlotArea.Cursor = Cursors.SizeAll;
        TraceCanvas.Children.Clear();
    }

    private void PlotArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = null;
        PlotArea.ReleaseMouseCapture();
        PlotArea.Cursor = Cursors.Cross;
    }

    private void PlotArea_MouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(PlotCanvas);
        if (_dragFrom is Point from)
        {
            _cx = _dragCx - (p.X - from.X) / _scale;
            _cy = _dragCy + (p.Y - from.Y) / _scale;
            Redraw();
        }
        else Trace(p);

        CoordText.Text = $"x = {FormatNum(Round(ToX(p.X)))}    y = {FormatNum(Round(ToY(p.Y)))}";
    }

    private void PlotArea_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_dragFrom != null) return;
        TraceCanvas.Children.Clear();
        CoordText.Text = "";
    }

    private void PlotArea_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        Zoom(e.Delta > 0 ? 1.2 : 1 / 1.2, e.GetPosition(PlotCanvas));
        Trace(e.GetPosition(PlotCanvas));
        e.Handled = true; // don't scroll the page the plot sits in
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Zoom(1.5, new Point(W / 2, H / 2));
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Zoom(1 / 1.5, new Point(W / 2, H / 2));

    private void ResetView_Click(object sender, RoutedEventArgs e)
    {
        (_cx, _cy, _scale) = _home;
        Redraw();
    }

    /// <summary>Zooms while keeping the world point under <paramref name="at"/> fixed.</summary>
    private void Zoom(double factor, Point at)
    {
        double wx = ToX(at.X), wy = ToY(at.Y);
        _scale = Math.Clamp(_scale * factor, MinScale, MaxScale);
        _cx = wx - (at.X - W / 2) / _scale;
        _cy = wy + (at.Y - H / 2) / _scale;
        Redraw();
    }

    /// <summary>Shows a dot and the value on the curve closest to the mouse.</summary>
    private void Trace(Point p)
    {
        TraceCanvas.Children.Clear();
        double x = ToX(p.X);
        Curve? best = null;
        double bestY = 0, bestDist = 30;   // only snap within 30 px
        foreach (var c in _curves)
        {
            double y = Eval(c.F, x);
            if (!double.IsFinite(y)) continue;
            double dist = Math.Abs(ToPy(y) - p.Y);
            if (dist < bestDist) { bestDist = dist; best = c; bestY = y; }
        }
        if (best == null) return;

        double py = ToPy(bestY);
        var dot = new Ellipse
        {
            Width = 11, Height = 11, Fill = new SolidColorBrush(best.Color),
            Stroke = Theme.B("MarkFill"), StrokeThickness = 2
        };
        Canvas.SetLeft(dot, p.X - 5.5);
        Canvas.SetTop(dot, py - 5.5);
        TraceCanvas.Children.Add(dot);

        var tag = new Border
        {
            Background = Theme.B("TagBg"),
            BorderBrush = new SolidColorBrush(best.Color), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 3),
            Child = new TextBlock
            {
                Text = $"({FormatNum(Round(x))}, {FormatNum(Round(bestY))})",
                Foreground = Theme.B("TextBrush"), FontSize = 12.5, FontFamily = new FontFamily("Segoe UI")
            }
        };
        Canvas.SetLeft(tag, Math.Min(p.X + 10, W - 150));
        Canvas.SetTop(tag, Math.Clamp(py - 30, 2, H - 26));
        TraceCanvas.Children.Add(tag);
    }

    /// <summary>Rounds to a precision that matches the current zoom level.</summary>
    private double Round(double v)
    {
        int digits = Math.Clamp((int)Math.Ceiling(Math.Log10(_scale)) + 1, 0, 12);
        return Math.Round(v, digits);
    }
}
