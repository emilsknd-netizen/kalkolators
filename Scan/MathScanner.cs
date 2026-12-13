using System.Text;
using System.Text.RegularExpressions;
using Kalkolators.Engine;
using Windows.Media.Ocr;

namespace Kalkolators.Scan;

/// <summary>A math problem found on screen. <see cref="Box"/> is in captured-image pixels.</summary>
/// <param name="Stacked">Written in a column (numbers stacked over an answer line): the answer goes underneath.</param>
/// <param name="AnswerAt">An empty box drawn for the answer ("18 ÷ 6 = □"): the answer goes in it.</param>
public sealed record Detection(string Key, System.Windows.Rect Box, Solution Solution, Node Overlay, bool Stacked = false,
                               System.Windows.Rect? AnswerAt = null);

/// <summary>Finds solvable math in OCR output and solves it.</summary>
public static class MathScanner
{
    private const string Allowed = "0123456789x+-*/=().^²³√π";

    /// <summary>Solves a problem read by the math reader (already in Solver syntax).</summary>
    public static Detection? FromMath(string text, System.Windows.Rect box)
    {
        text = text.Trim().TrimStart('=').Trim();
        while (text.EndsWith('=')) text = text[..^1].TrimEnd();
        if (!text.Any(char.IsDigit)) return null;
        // Something to work out: an operation, a root, a power or a fraction ("x7" alone is a misreading).
        if (!Regex.IsMatch(text, @"[+\-−*×/÷=^√²³]|\d\s*\(")) return null;
        Solution sol;
        try { sol = Solver.Solve(text); }
        catch { return null; }
        var overlay = OverlayFor(sol);
        return overlay == null ? null : new Detection(Ast.ToText(sol.Problem), box, sol, overlay);
    }

    /// <summary>Finds the problems in one line of recognized words (boxes in capture pixels).</summary>
    public static List<Detection> FromLine(IEnumerable<(string Text, System.Windows.Rect Box)> words)
    {
        var found = new List<Detection>();
        // Split the line into runs of consecutive "mathy" words.
        var run = new List<(string Text, System.Windows.Rect Box)>();
        bool first = true;
        foreach (var (text, box) in words.Append((null!, default)))
        {
            // A list label at the start of the line ("1)", "2.", "b)") isn't part of the problem.
            bool label = first && text != null && Regex.IsMatch(text.Trim(), @"^\(?(\d{1,2}|[a-hA-H])[).]$");
            first = false;
            string? norm = text == null || label ? null : Normalize(text); // null entry flushes the last run
            if (norm != null) { run.Add((norm, box)); continue; }
            if (run.Count > 0 && TrySolve(run, out var det)) found.Add(det!);
            run.Clear();
        }
        return found;
    }

    /// <summary>Dates and clock times (13.12.2026, 2026-12-13, 12/13/2026, 11:56) aren't problems to solve.</summary>
    private static bool LooksLikeDateOrTime(List<(string Text, System.Windows.Rect Box)> run)
    {
        foreach (var (t, _) in run)
        {
            if (Regex.IsMatch(t, @"\d+\.\d+\.\d+")) return true;              // 13.12.2026, 1.2.3
            if (Regex.IsMatch(t, @"^\d{4}-\d{1,2}-\d{1,2}$")) return true;    // 2026-12-13
            if (Regex.IsMatch(t, @"^\d{1,2}/\d{1,2}/\d{2,4}$")) return true;  // 12/13/2026
        }
        // A lone "11:56" (read as 11/56) is a clock.
        return run.Count == 1 && Regex.IsMatch(run[0].Text, @"^\d{1,2}/\d{2}$");
    }

    /// <summary>Maps OCR look-alikes to math symbols; null if the word isn't math.</summary>
    internal static string? Normalize(string word)
    {
        var sb = new StringBuilder(word.Length);
        foreach (char ch in word)
        {
            sb.Append(ch switch
            {
                '×' or '·' or '•' => '*',
                '÷' or ':' => '/',
                '−' or '–' or '—' or '_' => '-',
                'X' => 'x',
                ',' => '.',
                _ => ch
            });
        }
        string s = sb.ToString();
        if (s.Any(char.IsDigit))
        {
            // Letters OCR often confuses with digits, when they sit among digits.
            s = new string(s.Select(c => c switch { 'O' or 'o' => '0', 'l' or 'I' or '|' => '1', 'q' => '9', _ => c }).ToArray());
        }
        else if (s is "q" or "g") s = "9"; // a "9" with a straight tail, between an operator and "="
        return s.Length > 0 && s.All(c => Allowed.Contains(c)) ? s : null;
    }

    private static bool TrySolve(List<(string Text, System.Windows.Rect Box)> run, out Detection? det)
    {
        det = null;
        string text = string.Join(" ", run.Select(r => r.Text)).Trim();
        text = text.TrimStart('=').Trim();
        // "1 + 3 =" asks for the answer. A trailing "-" is almost always a misread "=".
        // A trailing ":" (read as "/") is a misread "=" too: nothing ends in a division sign.
        while (text.EndsWith('=') || text.EndsWith('-') || text.EndsWith('/')) text = text[..^1].TrimEnd();

        if (!text.Any(char.IsDigit) || !Regex.IsMatch(text, @"[+\-*/^=√²³]")) return false;
        if (LooksLikeDateOrTime(run)) return false;

        // "3 x 4" or "3x4" is a multiplication sign; "2x + 3 = 7" is the variable.
        text = text.Contains('=')
            ? Regex.Replace(text, @"(?<=\d)\s+x\s+(?=\d)", " * ")
            : Regex.Replace(text, @"(?<=\d)\s*x\s*(?=[\d(])", " * ");

        Solution sol;
        try { sol = Solver.Solve(text); }
        catch { return false; }

        var overlay = OverlayFor(sol);
        if (overlay == null) return false;

        double l = run.Min(r => r.Box.Left), t = run.Min(r => r.Box.Top);
        double rgt = run.Max(r => r.Box.Right), btm = run.Max(r => r.Box.Bottom);
        det = new Detection(Ast.ToText(sol.Problem), new System.Windows.Rect(l, t, rgt - l, btm - t), sol, overlay);
        return true;
    }

    /// <summary>What to write next to the problem, e.g. "= 4" or "x = 2".</summary>
    private static Node? OverlayFor(Solution s)
    {
        switch (s.Kind)
        {
            case "Calculate" when s.Steps.Count > 0:
            {
                var a = s.Answers[0];
                return new Eq(new Var(""), a.Math, a.Prefix ?? "=");
            }
            case "Solve for x":
                return s.Answers.Count == 1 ? s.Answers[0].Math : new Seq(s.Answers.Take(3).Select(a => a.Math).ToList(), ",");
            case "Check":
                return new Var(s.Note?.Contains("true") == true ? "✓" : "✗");
            case "Simplify" when s.Steps.Count > 0:
                return new Eq(new Var(""), s.Answers[0].Math);
            default:
                return null;
        }
    }
}
