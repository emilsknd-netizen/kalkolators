using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Kalkolators;

/// <summary>
/// Graphing mode: a list of y = f(x) functions on the left and an interactive plot on the right.
/// </summary>
public partial class GraphingView : UserControl
{
    private sealed class FunctionRow
    {
        public required Border Root;
        public required TextBox Box;
        public required TextBlock Error;
        public required Color Color;
        public Func<double, double>? F;
    }

    private readonly List<FunctionRow> _rows = new();
    private int _colorIndex;

    public GraphingView()
    {
        InitializeComponent();
        AddRow("sin(x)");
        AddRow("");
        Loaded += (_, _) => _rows[^1].Box.Focus();
    }

    private void AddFunction_Click(object sender, RoutedEventArgs e) => AddRow("").Box.Focus();

    private FunctionRow AddRow(string text)
    {
        var color = PlotControl.Palette[_colorIndex++ % PlotControl.Palette.Length];

        var swatch = new Ellipse
        {
            Width = 12, Height = 12, Fill = new SolidColorBrush(color),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0)
        };
        var label = new TextBlock
        {
            Text = "y =", FontSize = 16, FontFamily = new FontFamily("Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
        };
        var box = new TextBox { Style = (Style)FindResource("FnBox"), Text = text };
        var remove = new Button
        {
            Style = (Style)FindResource("IconBtn"), Content = "✕", FontSize = 13,
            Width = 30, Height = 30, ToolTip = "Remove", Margin = new Thickness(4, 0, 0, 0)
        };
        var error = new TextBlock
        {
            FontSize = 12,
            FontFamily = new FontFamily("Segoe UI"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(46, 4, 0, 0), Visibility = Visibility.Collapsed
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(label, 1); Grid.SetColumn(box, 2); Grid.SetColumn(remove, 3);
        Grid.SetRow(error, 1); Grid.SetColumnSpan(error, 4);
        grid.Children.Add(swatch); grid.Children.Add(label); grid.Children.Add(box);
        grid.Children.Add(remove); grid.Children.Add(error);

        var root = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 6, 8), Margin = new Thickness(0, 0, 0, 6), Child = grid
        };

        // Theme colours by reference, so these rows recolour by themselves.
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        error.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        root.SetResourceReference(Border.BackgroundProperty, "Surface");

        var row = new FunctionRow { Root = root, Box = box, Error = error, Color = color };
        _rows.Add(row);
        FunctionsPanel.Children.Add(root);

        box.TextChanged += (_, _) => { Compile(row); Redraw(); };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            int i = _rows.IndexOf(row);
            (i == _rows.Count - 1 ? AddRow("") : _rows[i + 1]).Box.Focus();
            e.Handled = true;
        };
        remove.Click += (_, _) =>
        {
            _rows.Remove(row);
            FunctionsPanel.Children.Remove(root);
            if (_rows.Count == 0) AddRow("");
            Redraw();
        };

        Compile(row);
        Redraw();
        return row;
    }

    private static void Compile(FunctionRow row)
    {
        string text = row.Box.Text.Trim();
        // Accept "y = ..." or "f(x) = ..." typed in by habit.
        int eq = text.IndexOf('=');
        if (eq >= 0) text = text[(eq + 1)..].Trim();

        row.F = null;
        row.Error.Visibility = Visibility.Collapsed;
        if (text.Length == 0) return;
        try
        {
            row.F = FunctionParser.Parse(text);
        }
        catch (Exception ex) when (ex is FormatException or Engine.MathError)
        {
            row.Error.Text = ex.Message;
            row.Error.Visibility = Visibility.Visible;
        }
    }

    private void Redraw() =>
        Plot.SetCurves(_rows.Where(r => r.F != null).Select(r => new Curve(r.F!, r.Color)));
}
