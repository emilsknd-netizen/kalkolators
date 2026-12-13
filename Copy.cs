using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Kalkolators.Engine;

namespace Kalkolators;

/// <summary>Copying results: click to copy, a right-click menu, and a small "Copied" note.</summary>
public static class Copy
{
    /// <summary>
    /// Text that pastes well into other apps: a plain minus sign, no spaces between digit groups
    /// ("1 234,5" style grouping would paste as separate numbers).
    /// </summary>
    public static string Clean(string s)
    {
        s = s.Replace('−', '-').Replace(' ', ' ').Replace(' ', ' ').Trim();
        s = Regex.Replace(s, @"(?<=\d) (?=\d)", "");
        return s;
    }

    /// <summary>Plain text for a formula, e.g. "91 + 12√13" or "x = -1 ± √5".</summary>
    public static string MathText(Node n)
    {
        var s = Ast.ToText(n);
        s = Regex.Replace(s, @"√\((\d+(?:\.\d+)?|[a-zπe])\)", "√$1"); // √(13) → √13
        s = Regex.Replace(s, @" {2,}", " ");
        return Clean(s);
    }

    /// <summary>Puts text on the clipboard and shows "Copied" next to the element.</summary>
    public static void ToClipboard(string text, FrameworkElement? near = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try { Clipboard.SetText(text); break; }
            catch when (attempt < 4) { System.Threading.Thread.Sleep(30); } // clipboard busy in another app
            catch { return; }
        }
        if (near != null) ShowCopied(near, text);
    }

    private static Popup? _note;

    private static void ShowCopied(FrameworkElement near, string text)
    {
        if (_note != null) _note.IsOpen = false;
        string shown = text.Length > 40 ? text[..39] + "…" : text;
        var label = new TextBlock { Text = "Copied  " + shown, FontSize = 13, FontFamily = new("Segoe UI"), Margin = new Thickness(12, 6, 12, 6) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var border = new Border { CornerRadius = new CornerRadius(8), Child = label, BorderThickness = new Thickness(1) };
        border.SetResourceReference(Border.BackgroundProperty, "PillBg");
        border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var popup = new Popup
        {
            Child = border, PlacementTarget = near, Placement = PlacementMode.Mouse,
            AllowsTransparency = true, StaysOpen = true, IsHitTestVisible = false, VerticalOffset = 18,
        };
        _note = popup;
        popup.IsOpen = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        timer.Tick += (_, _) => { timer.Stop(); popup.IsOpen = false; };
        timer.Start();
    }

    /// <summary>
    /// Makes an element copyable: clicking copies <paramref name="text"/> (unless <paramref name="click"/> is
    /// false), and right-clicking offers Copy, plus "Copy decimal" when <paramref name="decimalText"/> gives one.
    /// </summary>
    public static void Attach(FrameworkElement el, Func<string?> text, Func<string?>? decimalText = null, bool click = true,
                              string copyLabel = "Copy")
    {
        if (click)
        {
            el.Cursor = Cursors.Hand;
            el.ToolTip ??= "Click to copy";
            // A transparent background makes the whole area clickable, not just the drawn strokes.
            switch (el)
            {
                case Panel p when p.Background == null: p.Background = System.Windows.Media.Brushes.Transparent; break;
                case Border b when b.Background == null: b.Background = System.Windows.Media.Brushes.Transparent; break;
                case TextBlock t when t.Background == null: t.Background = System.Windows.Media.Brushes.Transparent; break;
                case Viewbox { Child: Panel p } when p.Background == null: p.Background = System.Windows.Media.Brushes.Transparent; break;
                case Viewbox { Child: Border b } when b.Background == null: b.Background = System.Windows.Media.Brushes.Transparent; break;
            }
            el.MouseLeftButtonUp += (_, e) =>
            {
                if (text() is { } t) { ToClipboard(t, el); e.Handled = true; }
            };
        }

        var menu = new ContextMenu();
        var copy = new MenuItem { Header = copyLabel };
        copy.Click += (_, _) => { if (text() is { } t) ToClipboard(t, el); };
        menu.Items.Add(copy);
        if (decimalText != null)
        {
            var dec = new MenuItem { Header = "Copy decimal" };
            dec.Click += (_, _) => { if (decimalText() is { } t) ToClipboard(t, el); };
            menu.Items.Add(dec);
            menu.Opened += (_, _) => dec.Visibility = decimalText() == null ? Visibility.Collapsed : Visibility.Visible;
        }
        el.ContextMenu = menu;
    }

    /// <summary>Adds an extra item to an element's copy menu.</summary>
    public static void AddMenuItem(FrameworkElement el, string header, Func<string?> text)
    {
        el.ContextMenu ??= new ContextMenu();
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => { if (text() is { } t) ToClipboard(t, el); };
        el.ContextMenu.Items.Add(item);
    }
}
