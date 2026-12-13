using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Kalkolators.Engine;

namespace Kalkolators;

/// <summary>
/// Draws an expression tree as real math: stacked fractions, raised exponents,
/// radical signs and brackets that grow with their contents.
/// </summary>
public static class MathRenderer
{
    private static readonly FontFamily Font = new("Segoe UI");
    private static Brush Muted => Theme.B("TextDim");

    public static FrameworkElement Render(Node n, double size, Brush foreground) =>
        new Builder(size, foreground).Build(n);

    private sealed class Builder(double s, Brush fg)
    {
        private double Line => Math.Max(1, s * 0.055);

        public FrameworkElement Build(Node n) => n switch
        {
            Num u => NumEl(u),
            Var v => Text(v.Name, italic: v.Name.Length == 1 && char.IsLetter(v.Name[0]) || v.Name.StartsWith("x")),
            Const c => Text(c.Name, italic: c.Name == "e"),
            Eq e => Row(Build(e.L), Op(e.Rel), Build(e.R)),
            Seq q => Row(q.Items.SelectMany((it, i) => i == 0
                ? new[] { Build(it) }
                : new[] { Word(q.Sep), Build(it) }).ToArray()),
            Bin { Op: '/' } b => Frac(b.L, b.R),
            Bin b => Row(Child(b, b.L, false), BinOp(b), Child(b, b.R, true)),
            Neg g => Row(Text("−"), Child(g, g.A, true)),
            PlusMinus p => Row(Text("±"), Child(p, p.A, true)),
            Pow p => PowEl(Child(p, p.B, false), new Builder(Math.Max(9, s * 0.68), fg).Build(p.E)),
            Fn { Name: "sqrt" } f => Sqrt(Build(f.A)),
            Fn { Name: "abs" } f => Abs(Build(f.A)),
            Fn f => Row(Text(FnLabel(f.Name)), Parens(Build(f.A))),
            _ => Text("?")
        };

        private static string FnLabel(string name) => name switch
        {
            "asin" => "sin⁻¹", "acos" => "cos⁻¹", "atan" => "tan⁻¹",
            _ => name
        };

        private FrameworkElement Child(Node parent, Node child, bool right) =>
            Ast.NeedsParens(parent, child, right, stacked: true) ? Parens(Build(child)) : Build(child);

        private FrameworkElement NumEl(Num u)
        {
            if (u.Literal == null && u.Exact is { IsInteger: false } r)
            {
                var frac = Frac(Num.Of(r.Abs().N), Num.Of(r.D));
                return r.Sign < 0 ? Row(Text("−"), frac) : frac;
            }
            return Text(Ast.NumText(u));
        }

        private FrameworkElement? BinOp(Bin b) => b.Op switch
        {
            '*' when b.Implicit => null,
            '*' => Op("×"),
            '-' => Op("−"),
            _ => Op(b.Op.ToString())
        };

        private TextBlock Text(string t, bool italic = false) => new()
        {
            Text = t, FontSize = s, FontFamily = Font, Foreground = fg,
            FontStyle = italic ? FontStyles.Italic : FontStyles.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };

        private TextBlock Op(string t)
        {
            var tb = Text(t);
            tb.Margin = new Thickness(s * 0.22, 0, s * 0.22, 0);
            return tb;
        }

        private TextBlock Word(string t) => new()
        {
            Text = t, FontSize = s * 0.7, FontFamily = Font, Foreground = Muted,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(s * 0.6, 0, s * 0.6, 0)
        };

        private static StackPanel Row(params FrameworkElement?[] items)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            foreach (var it in items)
            {
                if (it == null) continue;
                it.VerticalAlignment = VerticalAlignment.Center;
                sp.Children.Add(it);
            }
            return sp;
        }

        private FrameworkElement Frac(Node top, Node bottom)
        {
            var inner = new Builder(Math.Max(10, s * 0.9), fg);
            var t = inner.Build(top);
            var b = inner.Build(bottom);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.VerticalAlignment = VerticalAlignment.Bottom;
            t.Margin = new Thickness(0, 0, 0, -s * 0.08);
            b.HorizontalAlignment = HorizontalAlignment.Center;
            b.VerticalAlignment = VerticalAlignment.Top;
            b.Margin = new Thickness(0, -s * 0.16, 0, 0);

            // Equal-height rows keep the fraction bar on the centre line.
            var g = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(s * 0.1, 0, s * 0.1, 0) };
            Grid.SetIsSharedSizeScope(g, true);
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, SharedSizeGroup = "Half" });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, SharedSizeGroup = "Half" });
            var bar = new Rectangle
            {
                Height = Line, Fill = fg,
                Margin = new Thickness(-s * 0.06, s * 0.06, -s * 0.06, s * 0.06)
            };
            Grid.SetRow(bar, 1);
            Grid.SetRow(b, 2);
            g.Children.Add(t);
            g.Children.Add(bar);
            g.Children.Add(b);
            return g;
        }

        private FrameworkElement PowEl(FrameworkElement b, FrameworkElement e)
        {
            var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
            b.Measure(inf);
            double shift = Math.Max(0, b.DesiredSize.Height / 2 - s * 0.34);
            e.Margin = new Thickness(s * 0.04, 0, 0, 2 * shift); // lifts the exponent while keeping layout honest
            return Row(b, e);
        }

        private FrameworkElement Sqrt(FrameworkElement arg)
        {
            var border = new Border
            {
                BorderBrush = fg, BorderThickness = new Thickness(0, Line, 0, 0),
                Padding = new Thickness(s * 0.06, s * 0.02, s * 0.05, 0), Child = arg
            };
            var hook = new Path
            {
                Data = Geometry.Parse("M0,0.62 L0.2,0.52 L0.48,1 L1,0"), Stretch = Stretch.Fill,
                Stroke = fg, StrokeThickness = Line, Width = s * 0.5,
                StrokeLineJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Stretch
            };
            var g = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(s * 0.04, s * 0.05, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(border, 1);
            g.Children.Add(hook);
            g.Children.Add(border);
            return g;
        }

        private FrameworkElement Abs(FrameworkElement arg) => new Border
        {
            BorderBrush = fg, BorderThickness = new Thickness(Line, 0, Line, 0),
            Padding = new Thickness(s * 0.12, 0, s * 0.12, 0), Margin = new Thickness(s * 0.06, s * 0.1, s * 0.06, s * 0.1),
            Child = arg, VerticalAlignment = VerticalAlignment.Center
        };

        private FrameworkElement Parens(FrameworkElement content)
        {
            Path Bracket(string data) => new()
            {
                Data = Geometry.Parse(data), Stretch = Stretch.Fill, Stroke = fg,
                StrokeThickness = Line * 1.1, Width = s * 0.2,
                Margin = new Thickness(s * 0.05, s * 0.14, s * 0.05, s * 0.1),
                VerticalAlignment = VerticalAlignment.Stretch
            };
            var g = new Grid { VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i < 3; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var left = Bracket("M1,0 C0,0.3 0,0.7 1,1");
            var right = Bracket("M0,0 C1,0.3 1,0.7 0,1");
            Grid.SetColumn(content, 1);
            Grid.SetColumn(right, 2);
            g.Children.Add(left);
            g.Children.Add(content);
            g.Children.Add(right);
            return g;
        }
    }
}
