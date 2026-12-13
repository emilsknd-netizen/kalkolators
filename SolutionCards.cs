using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Kalkolators.Engine;

namespace Kalkolators;

/// <summary>
/// Builds the result cards for a solution (answer, "How to solve" steps, graph).
/// Shared by the Solver and Scan modes.
/// </summary>
public static class SolutionCards
{
    // Current theme colours (see Theme.cs). Content built with these is rebuilt when the theme changes.
    public static Brush CardBg => Theme.B("Surface");
    public static Brush Accent => Theme.B("AccentBrush");
    public static Brush AccentText => Theme.B("AccentText");
    public static Brush TextMain => Theme.B("TextBrush");
    public static Brush TextSoft => Theme.B("TextSoft");
    public static Brush TextDim => Theme.B("TextDim");
    public static Brush Divider => Theme.B("LineBrush");
    public static Brush ErrorBrush => Theme.B("ErrorBrush");
    public static readonly FontFamily Font = new("Segoe UI");

    /// <param name="compact">Smaller sizes for narrow side panels.</param>
    public static IEnumerable<UIElement> Build(Solution sol, bool compact = false)
    {
        yield return AnswerCard(sol, compact);
        if (sol.Steps.Count > 0) yield return StepsCard(sol.Steps, compact);
        if (GraphCard(sol, compact) is { } graph) yield return graph;
    }

    private static Border AnswerCard(Solution sol, bool compact)
    {
        var main = new StackPanel();
        main.Children.Add(Label(sol.Kind.ToUpperInvariant(), 13, Accent, FontWeights.Bold, new Thickness(0, 0, 0, 10)));
        var problem = Fit(MathRenderer.Render(sol.Problem, compact ? 22 : 24, TextSoft));
        Copy.Attach(problem, () => Copy.MathText(sol.Problem));
        main.Children.Add(problem);
        main.Children.Add(new Rectangle { Height = 1, Fill = Divider, Margin = new Thickness(0, 16, 0, 14) });

        double size = sol.Answers.Count > 2 || compact ? 28 : 36;
        foreach (var a in sol.Answers)
        {
            FrameworkElement math = MathRenderer.Render(a.Math, size, TextMain);
            if (a.Prefix != null)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(new TextBlock
                {
                    Text = a.Prefix + " ", FontSize = size, FontFamily = Font, Foreground = TextMain,
                    VerticalAlignment = VerticalAlignment.Center
                });
                row.Children.Add(math);
                math = row;
            }
            math.Margin = new Thickness(0, 4, 0, 0);
            var fitted = Fit(math);
            string answerText = (a.Prefix != null ? a.Prefix + " " : "") + Copy.MathText(a.Math);
            string? decimalText = DecimalOf(a.Detail);
            Copy.Attach(fitted, () => answerText, decimalText == null ? null : () => decimalText);
            main.Children.Add(fitted);
            if (a.Detail != null)
            {
                var detail = Label(a.Detail, 16, TextDim, FontWeights.Normal, new Thickness(2, 2, 0, 8));
                string detailText = decimalText ?? Copy.Clean(a.Detail.TrimStart('=', ' '));
                Copy.Attach(detail, () => detailText);
                main.Children.Add(detail);
            }
        }
        if (sol.Note != null)
            main.Children.Add(Label(sol.Note, 15, TextDim, FontWeights.Normal, new Thickness(2, 10, 0, 0)));
        return Card(main, compact);
    }

    /// <summary>The decimal in a detail line such as "≈ 1.236"; null if it isn't one.</summary>
    private static string? DecimalOf(string? detail)
    {
        if (detail == null) return null;
        var m = System.Text.RegularExpressions.Regex.Match(detail.Trim(), @"^≈\s*(.+)$");
        return m.Success ? Copy.Clean(m.Groups[1].Value) : null;
    }

    private static Border StepsCard(List<Step> steps, bool compact)
    {
        var body = new StackPanel();
        var list = new StackPanel();

        Border ToggleContent(bool shown) => new()
        {
            Padding = new Thickness(14, 0, 14, 0),
            Child = Label(shown ? "Hide steps" : "Show steps", 14, TextSoft, FontWeights.SemiBold, default)
        };
        var toggle = new Button
        {
            Style = (Style)Application.Current.FindResource("OpBtn"), Height = 34,
            VerticalAlignment = VerticalAlignment.Top, Content = ToggleContent(true)
        };
        toggle.Click += (_, _) =>
        {
            bool show = list.Visibility != Visibility.Visible;
            list.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = ToggleContent(show);
        };

        var header = new DockPanel();
        DockPanel.SetDock(toggle, Dock.Right);
        header.Children.Add(toggle);
        var title = new StackPanel();
        title.Children.Add(Label("How to solve", 20, TextMain, FontWeights.SemiBold, default));
        title.Children.Add(Label($"{steps.Count} step{(steps.Count == 1 ? "" : "s")}", 14, TextDim, FontWeights.Normal, default));
        header.Children.Add(title);
        body.Children.Add(header);

        double badgeCol = compact ? 40 : 46;
        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            bool last = i == steps.Count - 1;
            var row = new Grid { Margin = new Thickness(0, 18, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(badgeCol) });
            row.ColumnDefinitions.Add(new ColumnDefinition());

            row.Children.Add(new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
                Background = last ? Accent : Divider,
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock
                {
                    Text = (i + 1).ToString(), FontSize = 14, FontWeight = FontWeights.Bold, FontFamily = Font,
                    Foreground = last ? AccentText : TextMain,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            });

            var content = new StackPanel();
            content.Children.Add(Label(s.Title, 16, TextSoft, FontWeights.SemiBold, new Thickness(0, 4, 0, 0)));
            if (s.Note != null) content.Children.Add(Label(s.Note, 14, TextDim, FontWeights.Normal, new Thickness(0, 2, 0, 0)));
            if (s.Math != null)
            {
                var math = MathRenderer.Render(s.Math, compact ? 22 : 24, TextMain);
                math.Margin = new Thickness(0, 10, 0, 0);
                var fitted = Fit(math);
                var stepMath = s.Math;
                Copy.Attach(fitted, () => Copy.MathText(stepMath));
                content.Children.Add(fitted);
            }
            Grid.SetColumn(content, 1);
            row.Children.Add(content);
            list.Children.Add(row);

            if (!last)
                list.Children.Add(new Rectangle { Height = 1, Fill = Divider, Margin = new Thickness(badgeCol, 18, 0, 0) });
        }
        body.Children.Add(list);
        return Card(body, compact);
    }

    private static Border? GraphCard(Solution sol, bool compact)
    {
        var curves = new List<Curve>();
        var legend = new WrapPanel { Margin = new Thickness(0, 6, 0, 12) };
        foreach (var node in sol.Curves)
        {
            Func<double, double> f;
            try { f = Ast.Compile(node); } catch { continue; }
            var color = PlotControl.Palette[curves.Count % PlotControl.Palette.Length];
            curves.Add(new Curve(f, color));

            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 22, 4) };
            item.Children.Add(new Ellipse
            {
                Width = 10, Height = 10, Fill = new SolidColorBrush(color),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
            });
            item.Children.Add(MathRenderer.Render(new Eq(new Var("y"), node), 16, TextSoft));
            legend.Children.Add(item);
        }
        if (curves.Count == 0) return null;

        var marks = new List<Point>();
        foreach (var r in sol.Roots)
        {
            double y = curves[0].F(r);
            if (double.IsFinite(y)) marks.Add(new Point(r, y));
        }

        var plot = new PlotControl { Height = compact ? 280 : 380 };
        plot.SetCurves(curves, marks);
        if (marks.Count > 0)
        {
            double lo = marks.Min(m => m.X), hi = marks.Max(m => m.X);
            double pad = Math.Max(4, (hi - lo) * 0.45);
            plot.Frame(lo - pad, hi + pad, marks.Average(m => m.Y));
        }
        else plot.Frame(-10, 10, 0);

        var body = new StackPanel();
        body.Children.Add(Label("Graph", 20, TextMain, FontWeights.SemiBold, default));
        if (marks.Count > 0)
            body.Children.Add(Label("The dots mark the solutions.", 14, TextDim, FontWeights.Normal, new Thickness(0, 2, 0, 0)));
        body.Children.Add(legend);
        body.Children.Add(plot);
        return Card(body, compact);
    }

    // ---------- building blocks ----------

    public static Border Card(UIElement child, bool compact = false) => new()
    {
        Background = CardBg, CornerRadius = new CornerRadius(14),
        Padding = compact ? new Thickness(16, 16, 16, 18) : new Thickness(24, 20, 24, 22),
        Margin = new Thickness(0, 0, 0, 14), Child = child
    };

    public static TextBlock Label(string text, double size, Brush fg, FontWeight weight, Thickness margin) => new()
    {
        Text = text, FontSize = size, Foreground = fg, FontWeight = weight, FontFamily = Font,
        TextWrapping = TextWrapping.Wrap, Margin = margin
    };

    /// <summary>Shrinks wide math to fit the card instead of clipping it.</summary>
    public static Viewbox Fit(FrameworkElement math) => new()
    {
        Child = math, StretchDirection = StretchDirection.DownOnly, Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Left
    };
}
