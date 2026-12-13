using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Kalkolators.Engine;
using static Kalkolators.SolutionCards;

namespace Kalkolators;

/// <summary>
/// Solver mode: type a problem with the math keyboard (or the real one), press Solve,
/// and get the answer, a step-by-step explanation and a graph.
/// </summary>
public partial class SolverView : UserControl
{
    // ---------- keyboard layouts ----------

    /// <summary>A key: what it shows, what it types, and how far to step the caret back (to land inside brackets).</summary>
    private sealed record KeyDef(string Label, string Insert, int Back = 0, bool Digit = false);

    private static KeyDef D(string d) => new(d, d, 0, true);
    private static KeyDef K(string label, string insert, int back = 0) => new(label, insert, back);

    private const string Left = "{LEFT}", Right = "{RIGHT}", BackSpace = "{BACK}", Clear = "{CLEAR}";

    private static readonly KeyDef[][] BasicKeys =
    {
        new[] { K("x", "x"), K("(", "("), K(")", ")"), K("x²", "²"), K("xⁿ", "^"), K("√", "√()", 1) },
        new[] { D("7"), D("8"), D("9"), K("÷", "÷"), K("←", Left), K("→", Right) },
        new[] { D("4"), D("5"), D("6"), K("×", "×"), K("⌫", BackSpace), K("AC", Clear) },
        new[] { D("1"), D("2"), D("3"), K("−", "−"), K("=", "="), K("a/b", "()/()", 4) },
        new[] { D("0"), D("."), K("π", "π"), K("+", "+"), K("|x|", "||", 1), K("x³", "³") },
    };

    private static readonly KeyDef[][] FunctionKeys =
    {
        new[] { K("sin", "sin()", 1), K("cos", "cos()", 1), K("tan", "tan()", 1), K("ln", "ln()", 1), K("log", "log()", 1), K("eˣ", "e^") },
        new[] { K("sin⁻¹", "asin()", 1), K("cos⁻¹", "acos()", 1), K("tan⁻¹", "atan()", 1), K("√", "√()", 1), K("|x|", "||", 1), K("e", "e") },
        new[] { K("x", "x"), K("x²", "²"), K("x³", "³"), K("xⁿ", "^"), K("(", "("), K(")", ")") },
        new[] { K("sinh", "sinh()", 1), K("cosh", "cosh()", 1), K("tanh", "tanh()", 1), K("floor", "floor()", 1), K("round", "round()", 1), K("π", "π") },
        new[] { K("←", Left), K("→", Right), K("⌫", BackSpace), K("AC", Clear), K("=", "="), K("a/b", "()/()", 4) },
    };

    private static readonly string[] Examples =
    {
        "2x + 3 = 7", "x² − 5x + 6 = 0", "3/4 + 5/6", "(2 + 3)² × 4 − 10", "√144 − 2³",
        "2(x − 1) = x + 4", "x² = 18", "x² + 2x − 4 = 0", "(x + 2)(x − 3)", "x³ − 6x² + 11x − 6 = 0", "sin(x) = 0.5",
    };

    private Action _redrawResults = () => { }; // rebuilds the right side, e.g. after a theme change

    public SolverView()
    {
        InitializeComponent();
        BuildKeyboard(BasicKeys);
        UpdatePreview();
        ShowWelcome();
        Loaded += (_, _) => Input.Focus();
        Theme.Changed += () =>
        {
            BuildKeyboard(TabFunctions.IsChecked == true ? FunctionKeys : BasicKeys);
            UpdatePreview();
            _redrawResults();
        };
    }

    // ================= input =================

    private void Tab_Click(object sender, RoutedEventArgs e) =>
        BuildKeyboard(TabFunctions.IsChecked == true ? FunctionKeys : BasicKeys);

    private void BuildKeyboard(KeyDef[][] layout)
    {
        KeyGrid.Children.Clear();
        KeyGrid.RowDefinitions.Clear();
        KeyGrid.ColumnDefinitions.Clear();
        int cols = layout.Max(r => r.Length);
        for (int r = 0; r < layout.Length; r++) KeyGrid.RowDefinitions.Add(new RowDefinition());
        for (int c = 0; c < cols; c++) KeyGrid.ColumnDefinitions.Add(new ColumnDefinition());

        for (int r = 0; r < layout.Length; r++)
            for (int c = 0; c < layout[r].Length; c++)
            {
                var def = layout[r][c];
                var btn = new Button
                {
                    Style = (Style)FindResource(def.Digit ? "NumBtn" : "OpBtn"),
                    Content = def.Label, Tag = def, Margin = new Thickness(3),
                    FontSize = def.Label.Length > 3 ? 15 : 19
                };
                if (def.Insert == Clear) btn.Foreground = ErrorBrush;
                btn.Click += (_, _) => Press(def);
                Grid.SetRow(btn, r);
                Grid.SetColumn(btn, c);
                KeyGrid.Children.Add(btn);
            }
    }

    private void Press(KeyDef def)
    {
        var box = Input;
        switch (def.Insert)
        {
            case Left: box.CaretIndex = Math.Max(0, box.CaretIndex - 1); break;
            case Right: box.CaretIndex = Math.Min(box.Text.Length, box.CaretIndex + 1); break;
            case BackSpace:
                if (box.SelectionLength > 0) box.SelectedText = "";
                else if (box.CaretIndex > 0)
                {
                    int i = box.CaretIndex;
                    box.Text = box.Text.Remove(i - 1, 1);
                    box.CaretIndex = i - 1;
                }
                break;
            case Clear:
                box.Clear();
                ShowWelcome();
                break;
            default:
                int start = box.SelectionStart;
                box.Text = box.Text.Remove(start, box.SelectionLength).Insert(start, def.Insert);
                box.CaretIndex = start + def.Insert.Length - def.Back;
                break;
        }
        box.Focus();
    }

    private void Input_TextChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

    private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Solve(); e.Handled = true; }
        else if (e.Key == Key.H && Keyboard.Modifiers == ModifierKeys.Control) { ShowHistory(); e.Handled = true; }
    }

    private void UpdatePreview()
    {
        string t = Input.Text;
        Placeholder.Visibility = t.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (t.Trim().Length == 0)
        {
            InputPreview.Content = new TextBlock
            {
                Text = "?", FontSize = 44, FontFamily = Font, Foreground = Divider, FontWeight = FontWeights.SemiBold
            };
            return;
        }
        try
        {
            InputPreview.Content = MathRenderer.Render(Ast.Parse(t), 42, TextMain);
        }
        catch
        {
            // Half-typed input: show it as plain text until it becomes valid math.
            InputPreview.Content = new TextBlock { Text = t, FontSize = 34, FontFamily = Font, Foreground = TextDim };
        }
    }

    // ================= solving =================

    private void Solve_Click(object sender, RoutedEventArgs e) => Solve();

    private void Solve()
    {
        string text = Input.Text.Trim();
        if (text.Length == 0) return;
        try
        {
            var sol = Solver.Solve(text);
            ShowSolution(sol);
            SolverHistory.Add(text, AnswerText(sol));
        }
        catch (Exception ex) when (ex is MathError or FormatException)
        {
            ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError("Something went wrong: " + ex.Message);
        }
        ResultScroll.ScrollToTop();
        Input.Focus();
    }

    private void SolveExample(string text)
    {
        Input.Text = text;
        Input.CaretIndex = text.Length;
        Solve();
    }

    // ================= result pages =================

    private void ShowWelcome()
    {
        _redrawResults = ShowWelcome;
        ResultsPanel.Children.Clear();
        var sp = new StackPanel { Margin = new Thickness(8, 40, 8, 0) };

        sp.Children.Add(new Border
        {
            Width = 84, Height = 84, CornerRadius = new CornerRadius(22), Background = CardBg,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = MathRenderer.Render(new Fn("sqrt", new Var("x")), 34, Accent)
        });
        sp.Children.Add(Label("What would you like to solve?", 28, TextMain, FontWeights.SemiBold, new Thickness(0, 22, 0, 6)));
        sp.Children.Add(Label("Type a problem with the keyboard and press Solve. You'll get the answer, " +
                              "a step-by-step explanation and a graph.", 16, TextDim, FontWeights.Normal, new Thickness(0, 0, 0, 26)));

        if (SolverHistory.Items.Count > 0)
        {
            var head = new DockPanel { Margin = new Thickness(2, 0, 0, 8) };
            var all = new Button
            {
                Style = (Style)FindResource("OpBtn"), Height = 28,
                Content = new TextBlock { Text = "See all", FontSize = 13, Margin = new Thickness(12, 0, 12, 0) },
            };
            all.Click += (_, _) => ShowHistory();
            DockPanel.SetDock(all, Dock.Right);
            head.Children.Add(all);
            head.Children.Add(Label("RECENT", 13, TextDim, FontWeights.Bold, new Thickness(0, 6, 0, 0)));
            sp.Children.Add(head);
            sp.Children.Add(ChipPanel(SolverHistory.Items.Take(8).Select(h => h.Problem)));
            sp.Children.Add(new Border { Height = 18 });
        }
        sp.Children.Add(Label("TRY AN EXAMPLE", 13, TextDim, FontWeights.Bold, new Thickness(2, 0, 0, 8)));
        sp.Children.Add(ChipPanel(Examples));
        ResultsPanel.Children.Add(sp);
    }

    private WrapPanel ChipPanel(IEnumerable<string> problems)
    {
        var wrap = new WrapPanel();
        foreach (var ex in problems)
        {
            FrameworkElement content;
            try { content = MathRenderer.Render(Ast.Parse(ex), 18, TextMain); }
            catch { content = Label(ex, 16, TextMain, FontWeights.Normal, default); }
            var chip = new Button
            {
                Style = (Style)FindResource("OpBtn"), Margin = new Thickness(0, 0, 8, 8),
                MinHeight = 46, Content = new Border { Padding = new Thickness(16, 6, 16, 6), Child = content }
            };
            string text = ex;
            chip.Click += (_, _) => SolveExample(text);
            wrap.Children.Add(chip);
        }
        return wrap;
    }

    // ================= history =================

    private void History_Click(object sender, RoutedEventArgs e) => ShowHistory();

    /// <summary>The answers as one line of plain text, e.g. "x₁ = 2, x₂ = 3".</summary>
    private static string AnswerText(Solution sol) =>
        string.Join(", ", sol.Answers.Select(a => (a.Prefix ?? "") + Copy.MathText(a.Math)));

    private void ShowHistory()
    {
        _redrawResults = ShowHistory;
        ResultsPanel.Children.Clear();
        var items = SolverHistory.Items;

        var head = new DockPanel { Margin = new Thickness(4, 0, 0, 12) };
        if (items.Count > 0)
        {
            var clear = new Button
            {
                Style = (Style)FindResource("OpBtn"), Height = 34, Foreground = ErrorBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = "Clear history", FontSize = 14, Margin = new Thickness(14, 0, 14, 0) },
            };
            clear.Click += (_, _) =>
            {
                if (MessageBox.Show(Window.GetWindow(this), "Remove all problems from the history?", "Clear history",
                                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                SolverHistory.Clear();
                ShowHistory();
            };
            DockPanel.SetDock(clear, Dock.Right);
            head.Children.Add(clear);
        }
        var title = new StackPanel();
        title.Children.Add(Label("History", 28, TextMain, FontWeights.SemiBold, default));
        title.Children.Add(Label(items.Count == 0 ? "Nothing here yet" : items.Count == 1 ? "1 problem" : $"{items.Count} problems",
                                 14, TextDim, FontWeights.Normal, new Thickness(0, 2, 0, 0)));
        head.Children.Add(title);
        ResultsPanel.Children.Add(head);

        if (items.Count == 0)
        {
            ResultsPanel.Children.Add(Card(Label("Problems you solve show up here, with their answers. " +
                                                 "Click one to see its solution again.", 16, TextDim, FontWeights.Normal, default)));
            return;
        }

        string? lastDay = null;
        foreach (var entry in items.ToList())
        {
            string day = DayLabel(entry.When);
            if (day != lastDay)
            {
                ResultsPanel.Children.Add(Label(day.ToUpperInvariant(), 13, TextDim, FontWeights.Bold,
                                                new Thickness(6, lastDay == null ? 0 : 12, 0, 6)));
                lastDay = day;
            }
            ResultsPanel.Children.Add(HistoryRow(entry));
        }
    }

    private static string DayLabel(DateTime when)
    {
        var d = when.Date;
        if (d == DateTime.Today) return "Today";
        if (d == DateTime.Today.AddDays(-1)) return "Yesterday";
        return d.Year == DateTime.Today.Year ? d.ToString("d MMMM") : d.ToString("d MMMM yyyy");
    }

    private FrameworkElement HistoryRow(SolverHistory.Entry entry)
    {
        FrameworkElement problem;
        try { problem = MathRenderer.Render(Ast.Parse(entry.Problem), 22, TextMain); }
        catch { problem = Label(entry.Problem, 18, TextMain, FontWeights.Normal, default); }

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new Viewbox
        {
            Child = problem, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, MaxHeight = 60
        });
        if (entry.Answer.Length > 0)
            text.Children.Add(new TextBlock
            {
                Text = entry.Answer.Contains('=') ? entry.Answer : "= " + entry.Answer,
                FontSize = 16, FontFamily = Font, Foreground = Accent, Margin = new Thickness(0, 6, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

        var time = Label(entry.When.ToString("t"), 13, TextDim, FontWeights.Normal, new Thickness(12, 0, 8, 0));
        time.VerticalAlignment = VerticalAlignment.Center;
        var remove = new Button
        {
            Style = (Style)FindResource("OpBtn"), Width = 34, Height = 34, ToolTip = "Remove from history",
            VerticalAlignment = VerticalAlignment.Center,
            Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12 },
        };
        remove.Click += (_, e) => { SolverHistory.Remove(entry); ShowHistory(); e.Handled = true; };

        var row = new DockPanel();
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(time, Dock.Right);
        row.Children.Add(remove);
        row.Children.Add(time);
        row.Children.Add(text);

        // Inner border lights up on hover, over the card colour.
        var inner = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(12), Padding = new Thickness(18, 12, 10, 12), Child = row };
        var card = new Border
        {
            Background = CardBg, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 0, 8), Child = inner,
            Cursor = Cursors.Hand, ToolTip = "Click to see the solution again · right-click to copy",
        };
        card.MouseEnter += (_, _) => inner.Background = Theme.B("HoverBg");
        card.MouseLeave += (_, _) => inner.Background = Brushes.Transparent;
        card.MouseLeftButtonUp += (_, _) => SolveExample(entry.Problem);
        Copy.Attach(card, () => entry.Problem, click: false, copyLabel: "Copy problem");
        if (entry.Answer.Length > 0) Copy.AddMenuItem(card, "Copy answer", () => entry.Answer);
        return card;
    }

    private void ShowError(string message)
    {
        _redrawResults = () => ShowError(message);
        ResultsPanel.Children.Clear();
        var sp = new StackPanel();
        sp.Children.Add(Label("CAN'T SOLVE THIS YET", 13, ErrorBrush, FontWeights.Bold, new Thickness(0, 0, 0, 8)));
        sp.Children.Add(Label(message, 20, TextMain, FontWeights.SemiBold, new Thickness(0, 0, 0, 10)));
        sp.Children.Add(Label("Check the problem for typos. Use x as the variable, * or × for multiplication, " +
                              "/ for fractions and ^ for powers.", 15, TextDim, FontWeights.Normal, default));
        ResultsPanel.Children.Add(Card(sp));
    }

    private void ShowSolution(Solution sol)
    {
        _redrawResults = () => ShowSolution(sol);
        ResultsPanel.Children.Clear();
        foreach (var card in SolutionCards.Build(sol)) ResultsPanel.Children.Add(card);
    }
}