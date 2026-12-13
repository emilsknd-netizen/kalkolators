using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Kalkolators;

/// <summary>
/// Settings mode: theme, accent colour and Scan highlight colour. Changes apply at once and are saved.
/// </summary>
public partial class SettingsView : UserControl
{
    private bool _updating;

    public SettingsView()
    {
        InitializeComponent();
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        AboutNote.Text = $"Version {v?.ToString(3)} · Settings are saved automatically.";
        Theme.Changed += Rebuild;
        Rebuild();
    }

    private void Rebuild()
    {
        BuildThemes();
        BuildAccents();
        BuildScanColors();
        _updating = true;
        CaptureSwitch.IsChecked = Theme.Settings.ShowInCapture;
        _updating = false;
    }

    private void CaptureSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        bool on = CaptureSwitch.IsChecked == true;
        if (on != Theme.Settings.ShowInCapture) Theme.Update(s => s.ShowInCapture = on);
    }

    // ================= theme =================

    private void BuildThemes()
    {
        ThemePanel.Children.Clear();
        foreach (var (name, label) in Theme.Themes)
        {
            bool selected = Theme.Settings.Theme == name;
            FrameworkElement preview = name == "System"
                ? SplitPreview()
                : Preview(Theme.Palette(name), Theme.AccentFor(Theme.Settings.Accent, name == "Light"));

            var text = new TextBlock
            {
                Text = label, FontFamily = new FontFamily("Segoe UI"), FontSize = 13.5,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 2),
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, selected ? "TextBrush" : "TextSoft");

            var stack = new StackPanel();
            stack.Children.Add(new Viewbox { Width = 112, Child = preview });
            stack.Children.Add(text);
            ThemePanel.Children.Add(Choice(stack, selected, label, () => Theme.Update(s => s.Theme = name),
                new CornerRadius(10), new Thickness(6)));
        }
    }

    /// <summary>A small picture of a window in the given colours.</summary>
    private static FrameworkElement Preview(Dictionary<string, Color> p, Color accent)
    {
        Brush B(string key) => new SolidColorBrush(p[key]);
        var canvas = new Canvas { Width = 128, Height = 80 };
        void Rect(double x, double y, double w, double h, Brush fill, double r = 0)
        {
            var rc = new Rectangle { Width = w, Height = h, Fill = fill, RadiusX = r, RadiusY = r };
            Canvas.SetLeft(rc, x); Canvas.SetTop(rc, y);
            canvas.Children.Add(rc);
        }
        Rect(0, 0, 128, 12, B("TitleBg"));
        Rect(8, 18, 64, 54, B("Surface"), 5);                     // card
        Rect(14, 26, 40, 5, B("TextBrush"), 2.5);                 // heading
        Rect(14, 36, 50, 4, B("TextDim"), 2);                     // text
        Rect(14, 44, 34, 4, B("TextDim"), 2);
        Rect(14, 56, 30, 10, new SolidColorBrush(accent), 5);     // accent pill
        for (int r = 0; r < 3; r++)                                // keypad
            for (int c = 0; c < 2; c++)
                Rect(80 + c * 21, 18 + r * 19, 18, 16,
                     c == 1 && r == 2 ? new SolidColorBrush(accent) : B("NumBtnBg"), 3);
        return new Border
        {
            Width = 128, Height = 80, CornerRadius = new CornerRadius(6), Background = B("WindowBg"),
            Child = canvas, ClipToBounds = true,
            Clip = new RectangleGeometry(new Rect(0, 0, 128, 80), 6, 6)
        };
    }

    /// <summary>"Use Windows setting": half dark, half light.</summary>
    private static FrameworkElement SplitPreview()
    {
        var dark = Preview(Theme.Palette("Dark"), Theme.AccentFor(Theme.Settings.Accent, false));
        var light = Preview(Theme.Palette("Light"), Theme.AccentFor(Theme.Settings.Accent, true));
        light.Clip = new PathGeometry(new[]
        {
            new PathFigure(new Point(80, 0), new PathSegment[]
            {
                new LineSegment(new Point(128, 0), false), new LineSegment(new Point(128, 80), false),
                new LineSegment(new Point(48, 80), false),
            }, true)
        });
        var g = new Grid { Width = 128, Height = 80 };
        g.Children.Add(dark);
        g.Children.Add(light);
        return g;
    }

    // ================= accent =================

    private void BuildAccents()
    {
        AccentPanel.Children.Clear();
        string current = Theme.Settings.Accent;
        foreach (var (name, hex) in Theme.Accents)
        {
            bool selected = string.Equals(current, hex, StringComparison.OrdinalIgnoreCase);
            AccentPanel.Children.Add(Swatch(name, Theme.AccentFor(hex, Theme.IsLight), selected,
                () => Theme.Update(s => s.Accent = hex)));
        }
        AccentPanel.Children.Add(Swatch("Windows", Theme.WindowsAccent(Theme.IsLight), current == "Windows",
            () => Theme.Update(s => s.Accent = "Windows"), "Follow the Windows accent colour"));

        // Custom colour box shows the current colour when it isn't one of the presets.
        bool custom = current != "Windows" && !Theme.Accents.Any(a => string.Equals(a.Hex, current, StringComparison.OrdinalIgnoreCase));
        _updating = true;
        if (custom && !CustomAccent.IsKeyboardFocused) CustomAccent.Text = current.ToUpperInvariant();
        else if (!custom && !CustomAccent.IsKeyboardFocused) CustomAccent.Text = "";
        _updating = false;
        UpdateCustomPreview();

        var shown = Theme.C("AccentBrush");
        bool adjusted = current != "Windows" && Theme.TryHex(current, out var chosen) && chosen != shown;
        AccentNote.Text = adjusted
            ? (Theme.IsLight
                ? $"On a light theme this colour is shown a little darker ({Theme.ToHex(shown)}) so text in it stays readable."
                : $"On a dark theme this colour is shown a little lighter ({Theme.ToHex(shown)}) so text in it stays readable.")
            : "";
        AccentNote.Visibility = adjusted ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CustomAccent_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateCustomPreview();
        if (_updating) return;
        if (Theme.TryHex(CustomAccent.Text, out var c))
        {
            string hex = Theme.ToHex(c);
            if (!string.Equals(hex, Theme.Settings.Accent, StringComparison.OrdinalIgnoreCase))
                Theme.Update(s => s.Accent = hex);
        }
    }

    private void UpdateCustomPreview()
    {
        bool ok = Theme.TryHex(CustomAccent.Text, out var c);
        CustomPreview.Background = ok ? new SolidColorBrush(c) : Brushes.Transparent;
        CustomHint.Text = CustomAccent.Text.Trim().Length == 0 ? "Type a colour code, e.g. #FF8800"
                        : ok ? "" : "Use 6 hex digits, like #FF8800";
    }

    // ================= scan colour =================

    private void BuildScanColors()
    {
        ScanPanel.Children.Clear();
        foreach (var (name, hex) in Theme.ScanColors)
        {
            bool selected = string.Equals(Theme.Settings.ScanColor, hex, StringComparison.OrdinalIgnoreCase);
            ScanPanel.Children.Add(Swatch(name, Theme.Hex(hex), selected, () => Theme.Update(s => s.ScanColor = hex)));
        }
    }

    // ================= building blocks =================

    private FrameworkElement Swatch(string name, Color color, bool selected, Action pick, string? tip = null)
    {
        var g = new Grid { Width = 40, Height = 40 };
        var ring = new Ellipse { StrokeThickness = 2.5 };
        if (selected) ring.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        g.Children.Add(ring);
        g.Children.Add(new Ellipse { Width = 30, Height = 30, Fill = new SolidColorBrush(color) });
        if (selected)
            g.Children.Add(new Path
            {
                Data = Geometry.Parse("M0,4 L3.5,7.5 L10,0"), StrokeThickness = 2.2, Width = 12, Height = 10,
                Stroke = Theme.Luminance(color) > 0.45 ? Brushes.Black : Brushes.White,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            });

        var label = new TextBlock
        {
            Text = name, FontFamily = new FontFamily("Segoe UI"), FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0)
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, selected ? "TextBrush" : "TextDim");

        var stack = new StackPanel { Width = 58 };
        stack.Children.Add(g);
        stack.Children.Add(label);
        return Choice(stack, false, tip ?? name, pick, new CornerRadius(8), new Thickness(2, 4, 2, 4), showBorder: false);
    }

    /// <summary>A clickable tile (a real button, so it works with the keyboard too); selected tiles get an accent border.</summary>
    private Button Choice(UIElement content, bool selected, string tip, Action pick,
                                 CornerRadius radius, Thickness padding, bool showBorder = true)
    {
        var b = new Button
        {
            Style = (Style)FindResource("ChoiceBtn"),
            Content = content, Padding = padding, ToolTip = tip,
            BorderThickness = new Thickness(showBorder ? (selected ? 2 : 1) : 0)
        };
        AutomationProperties.SetName(b, tip);
        if (showBorder) b.SetResourceReference(Control.BorderBrushProperty, selected ? "AccentBrush" : "LineBrush");
        b.Click += (_, _) => pick();
        return b;
    }

    private void Reset_Click(object sender, RoutedEventArgs e) => Theme.Reset();
}
