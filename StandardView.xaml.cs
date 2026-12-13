using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Kalkolators;

/// <summary>
/// Expression-style calculator: everything you press (numbers, operators and
/// functions like √, x², 1/x, %) is written into the display as an expression,
/// e.g. "√25 + 3²", and evaluated with normal precedence when "=" is pressed.
/// </summary>
public partial class StandardView : UserControl
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const int MaxDigits = 20;

    private const string Sqrt = "√", Square = "²", Inverse = "⁻¹", Pct = "%";

    private readonly List<string> _tokens = new();
    private decimal? _result;          // last "=" result
    private bool _afterResult;         // the display shows a finished result
    private string _history = "";

    public StandardView()
    {
        InitializeComponent();
        Refresh();
        Copy.Attach(DisplayText, CurrentValue);
        Copy.AddMenuItem(DisplayText, "Copy expression", () => _afterResult ? null : Copy.Clean(DisplayText.Text));
        Copy.Attach(PreviewText, () => PreviewText.Text.Length == 0 ? null : Copy.Clean(PreviewText.Text.TrimStart('=', ' ')));
        Copy.Attach(HistoryText, () => HistoryText.Text.Length == 0 ? null : Copy.Clean(HistoryText.Text));
    }

    /// <summary>What Ctrl+C or a click on the display copies: the result, or the live preview's value.</summary>
    private string? CurrentValue()
    {
        var preview = PreviewText.Text.Trim();
        if (!_afterResult && preview.StartsWith("=")) return Copy.Clean(preview.TrimStart('=', ' '));
        return Copy.Clean(DisplayText.Text);
    }

    // ---------- input ----------

    private void Button_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Button { Tag: string tag }) Handle(tag);
    }

    /// <summary>Typed characters, forwarded by the main window. Returns true if used.</summary>
    public bool HandleText(string t)
    {
        string? cmd = t switch
        {
            "0" or "1" or "2" or "3" or "4" or "5" or "6" or "7" or "8" or "9" => t,
            "." or "," => ".",
            "+" => "+",
            "-" => "−",
            "*" or "x" or "X" => "×",
            "/" => "÷",
            "=" => "=",
            "%" => "%",
            "@" => "SQRT",
            "r" or "R" => "INV",
            "q" or "Q" => "SQR",
            _ => null
        };
        if (cmd != null) Handle(cmd);
        return cmd != null;
    }

    /// <summary>Special keys, forwarded by the main window. Returns true if used.</summary>
    public bool HandleKey(Key key)
    {
        if (key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (CurrentValue() is { } v) Copy.ToClipboard(v, DisplayText);
            return true;
        }
        string? cmd = key switch
        {
            Key.Enter => "=",
            Key.Back => "BACK",
            Key.Escape => "C",
            Key.Delete => "CE",
            Key.F9 => "NEG",
            _ => null
        };
        if (cmd != null) Handle(cmd);
        return cmd != null;
    }

    // ---------- editing the expression ----------

    private void Handle(string cmd)
    {
        switch (cmd)
        {
            case var d when d.Length == 1 && (char.IsDigit(d[0]) || d == "."): Digit(d); break;
            case "+" or "−" or "×" or "÷": BinaryOp(cmd); break;
            case "SQRT": Prefix(Sqrt); break;
            case "SQR": Postfix(Square); break;
            case "INV": Postfix(Inverse); break;
            case "%": Postfix(Pct); break;
            case "NEG": Negate(); break;
            case "BACK": Backspace(); break;
            case "CE": ClearEntry(); break;
            case "C": ClearAll(); break;
            case "=": Evaluate(); return;
        }
        Refresh();
    }

    private string? Last => _tokens.Count > 0 ? _tokens[^1] : null;
    private static bool IsNumber(string? t) => t != null && (char.IsDigit(t[0]) || t[0] is '.' or '-');
    private static bool IsBinOp(string? t) => t is "+" or "−" or "×" or "÷";
    private static bool IsPostfix(string? t) => t is Square or Inverse or Pct;

    /// <summary>After a result, operators continue from it; numbers start fresh.</summary>
    private void LeaveResult(bool keepResult)
    {
        if (!_afterResult) return;
        _afterResult = false;
        _tokens.Clear();
        if (keepResult && _result.HasValue) _tokens.Add(Format(_result.Value));
    }

    private void Digit(string d)
    {
        LeaveResult(keepResult: false);
        if (IsPostfix(Last)) _tokens.Add("×");               // "5² 3" → "5² × 3"

        if (IsNumber(Last))
        {
            string n = Last!;
            if (d == "." && n.Contains('.')) return;
            if (n.Count(char.IsDigit) >= MaxDigits) return;
            n = n is "0" or "-0" && d != "." ? n[..^1] + d : n + d;
            _tokens[^1] = n;
        }
        else
        {
            _tokens.Add(d == "." ? "0." : d);
        }
    }

    private void BinaryOp(string op)
    {
        LeaveResult(keepResult: true);
        if (_tokens.Count == 0) _tokens.Add("0");
        if (Last == Sqrt) return;                             // "√ +" makes no sense
        if (IsBinOp(Last)) _tokens[^1] = op;                  // replace operator
        else _tokens.Add(op);
    }

    private void Prefix(string fn)
    {
        LeaveResult(keepResult: false);
        if (IsNumber(Last) || IsPostfix(Last)) _tokens.Add("×"); // "2√9" → "2 × √9"
        _tokens.Add(fn);
    }

    private void Postfix(string fn)
    {
        LeaveResult(keepResult: true);
        if (IsNumber(Last) || IsPostfix(Last)) _tokens.Add(fn);
    }

    private void Negate()
    {
        LeaveResult(keepResult: true);
        if (!IsNumber(Last)) return;
        string n = Last!;
        _tokens[^1] = n.StartsWith('-') ? n[1..] : "-" + n;
    }

    private void Backspace()
    {
        if (_afterResult) { _history = ""; return; }
        if (_tokens.Count == 0) return;
        string t = Last!;
        if (IsNumber(t) && t.Length > 1 && t != "-0")
        {
            t = t[..^1];
            if (t == "-") _tokens.RemoveAt(_tokens.Count - 1);
            else _tokens[^1] = t;
        }
        else _tokens.RemoveAt(_tokens.Count - 1);
    }

    private void ClearEntry()
    {
        if (_afterResult) { ClearAll(); return; }
        if (IsNumber(Last)) _tokens.RemoveAt(_tokens.Count - 1);
    }

    private void ClearAll()
    {
        _tokens.Clear();
        _result = null;
        _afterResult = false;
        _history = "";
    }

    private void Evaluate()
    {
        if (_afterResult || _tokens.Count == 0) return;
        var tokens = Complete(_tokens);
        if (tokens.Count == 0) return;

        string expr = ToText(tokens);
        try
        {
            decimal value = new Parser(tokens).Run();
            _result = value;
            _history = expr + " =";
            _afterResult = true;
            _tokens.Clear();
            Refresh();
        }
        catch (CalcException ex) { ShowError(ex.Message, expr); }
        catch (OverflowException) { ShowError("Overflow", expr); }
    }

    /// <summary>Drops a dangling operator / √ at the end so a half-typed expression still evaluates.</summary>
    private static List<string> Complete(List<string> src)
    {
        var t = new List<string>(src);
        while (t.Count > 0 && (IsBinOp(t[^1]) || t[^1] == Sqrt)) t.RemoveAt(t.Count - 1);
        return t;
    }

    // ---------- display ----------

    private void Refresh()
    {
        if (_afterResult && _result.HasValue)
        {
            DisplayText.Text = Pretty(Format(_result.Value));
            PreviewText.Text = "";
        }
        else
        {
            DisplayText.Text = _tokens.Count == 0 ? "0" : ToText(_tokens);
            PreviewText.Text = LivePreview();
        }
        HistoryText.Text = _history;
    }

    private string LivePreview()
    {
        var t = Complete(_tokens);
        if (t.Count < 2) return "";                           // just a number: nothing to preview
        try { return "= " + Pretty(Format(new Parser(t).Run())); }
        catch { return ""; }
    }

    private static string ToText(IEnumerable<string> tokens)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var t in tokens)
        {
            if (IsBinOp(t)) sb.Append(' ').Append(t).Append(' ');
            else if (IsNumber(t)) sb.Append(Pretty(t));
            else sb.Append(t);
        }
        return sb.ToString();
    }

    private void ShowError(string msg, string expr)
    {
        _tokens.Clear();
        _result = null;
        _afterResult = false;
        _history = expr;
        DisplayText.Text = msg;
        PreviewText.Text = "";
        HistoryText.Text = _history;
    }

    private static string Format(decimal v)
    {
        string s = Math.Round(v, 16).ToString(Inv);
        if (s.Contains('.')) s = s.TrimEnd('0').TrimEnd('.');
        return s == "-0" ? "0" : s;
    }

    /// <summary>Digit grouping ("1 234 567.5") and a real minus sign.</summary>
    private static string Pretty(string s)
    {
        bool neg = s.StartsWith('-');
        if (neg) s = s[1..];
        int dot = s.IndexOf('.');
        string intPart = dot >= 0 ? s[..dot] : s;
        string rest = dot >= 0 ? s[dot..] : "";
        if (intPart.Length > 3 && intPart.All(char.IsDigit))
            intPart = decimal.Parse(intPart, Inv).ToString("#,0", Inv).Replace(',', ' ');
        return (neg ? "−" : "") + intPart + rest;
    }

    // ---------- evaluation ----------

    private sealed class CalcException(string message) : Exception(message);

    /// <summary>
    /// Recursive-descent parser over the token list.
    ///   expr    := term (("+" | "−") term)*
    ///   term    := prefix (("×" | "÷") prefix)*
    ///   prefix  := "√" prefix | postfix
    ///   postfix := number ("²" | "⁻¹" | "%")*
    /// "a + b%" and "a − b%" mean a ± (a·b/100), like a regular calculator.
    /// </summary>
    private sealed class Parser(List<string> tokens)
    {
        private int _pos;

        public decimal Run()
        {
            decimal v = Expr();
            if (_pos != tokens.Count) throw new CalcException("Invalid input");
            return v;
        }

        private string? Peek => _pos < tokens.Count ? tokens[_pos] : null;

        private decimal Expr()
        {
            decimal v = Term();
            while (Peek is "+" or "−")
            {
                string op = tokens[_pos++];
                int start = _pos;
                decimal r = Term();
                bool barePercent = _pos - start == 2 && tokens[_pos - 1] == Pct;
                if (barePercent) r = v * r;                   // r is already b/100
                v = op == "+" ? v + r : v - r;
            }
            return v;
        }

        private decimal Term()
        {
            decimal v = PrefixExpr();
            while (Peek is "×" or "÷")
            {
                string op = tokens[_pos++];
                decimal r = PrefixExpr();
                if (op == "×") v *= r;
                else
                {
                    if (r == 0) throw new CalcException("Cannot divide by zero");
                    v /= r;
                }
            }
            return v;
        }

        private decimal PrefixExpr()
        {
            if (Peek == Sqrt)
            {
                _pos++;
                decimal v = PrefixExpr();
                if (v < 0) throw new CalcException("Invalid input");
                return (decimal)Math.Sqrt((double)v);
            }
            return PostfixExpr();
        }

        private decimal PostfixExpr()
        {
            string? t = Peek;
            if (!IsNumber(t)) throw new CalcException("Invalid input");
            _pos++;
            decimal v = decimal.Parse(t!, NumberStyles.Float, Inv);
            while (IsPostfix(Peek))
            {
                switch (tokens[_pos++])
                {
                    case Square: v *= v; break;
                    case Inverse:
                        if (v == 0) throw new CalcException("Cannot divide by zero");
                        v = 1m / v; break;
                    case Pct: v /= 100m; break;
                }
            }
            return v;
        }
    }
}
