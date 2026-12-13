using System.Text.RegularExpressions;
using System.Windows;

namespace Kalkolators.Scan;

/// <summary>
/// Problems written in columns, as on school worksheets:
/// <code>
///    124
///  +  21
///  -----
/// </code>
/// Numbers stacked right-aligned, the last one with an operator in front, are one problem.
/// </summary>
public static class ColumnMath
{
    private sealed record Group(string Text, Rect Box);

    private static readonly Regex NumberOnly = new(@"^\d[\d ]*(\.\d+)?$");
    private static readonly Regex OpNumber = new(@"^([+\-−–—×xX*÷/:])\s*(\d[\d ]*(?:\.\d+)?)$");

    /// <summary>Finds column problems in the recognized lines (each a list of words with boxes).</summary>
    public static List<Detection> Find(IEnumerable<List<(string Text, Rect Box)>> lines)
    {
        var groups = JoinOperators(lines.SelectMany(Split).ToList());
        var numbers = groups.Where(g => NumberOnly.IsMatch(g.Text)).ToList();
        var found = new List<Detection>();
        var usedTops = new HashSet<Group>();

        foreach (var bottom in groups)
        {
            var m = OpNumber.Match(bottom.Text);
            if (!m.Success) continue;
            double h = bottom.Box.Height;

            // The numbers above it, right-aligned with it, nearest first.
            var stack = new List<Group>();
            var below = bottom;
            while (true)
            {
                var above = numbers
                    .Where(t => !usedTops.Contains(t) && !stack.Contains(t))
                    .Where(t => Aligned(t, below, h))
                    .OrderByDescending(t => t.Box.Bottom)
                    .FirstOrDefault();
                if (above == null) break;
                stack.Add(above);
                below = above;
            }
            if (stack.Count == 0) continue;
            stack.Reverse(); // top to bottom

            string op = m.Groups[1].Value switch
            {
                "×" or "x" or "X" or "*" => "*",
                "÷" or "/" or ":" => "/",
                "+" => "+",
                _ => "-",
            };
            var parts = stack.Select(t => Digits(t.Text)).Append(Digits(m.Groups[2].Value));
            string expr = string.Join($" {op} ", parts);

            var box = bottom.Box;
            foreach (var t in stack) box.Union(t.Box);
            box.Height += 0.45 * h; // the answer line under it
            var det = MathScanner.FromMath(expr, box);
            if (det == null) continue;
            foreach (var t in stack) usedTops.Add(t);
            found.Add(det with { Stacked = true });
        }
        return found;
    }

    /// <summary>The number in a row read on its own ("30", "1 000", "4l"), or null. <paramref name="lenient"/>:
    /// the row is known to hold a number (it's in a column problem), so letters alone may stand for digits.</summary>
    public static string? TopNumber(string row, bool lenient = false)
    {
        var t = Plain(row).Trim();
        if (lenient) t = new string(t.Select(c => c switch
        {
            'H' or 'h' or 'Y' or 'y' or 'u' => '4', 'G' or 'b' => '6', 'T' => '7', 'Z' or 'z' => '2', _ => c,
        }).ToArray());
        t = FixDigits(t, lenient);
        return NumberOnly.IsMatch(t) ? Digits(t) : null;
    }

    /// <summary>Two numbers read side by side: the top row and the number of the row under it.</summary>
    public static (string Top, string Bottom)? TwoNumbers(string text)
    {
        var parts = Plain(text).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return null;
        var a = TopNumber(parts[0], true); var b = TopNumber(parts[1], true);
        return a == null || b == null ? null : (a, b);
    }

    /// <summary>Two numbers read joined up ("618" for 61 over 8): split after <paramref name="topDigits"/> characters.</summary>
    public static (string Top, string Bottom)? Joined(string text, int topDigits)
    {
        var t = Plain(text).Replace(" ", "");
        if (topDigits < 1 || t.Length <= topDigits) return null;
        var a = TopNumber(t[..topDigits], true); var b = TopNumber(t[topDigits..], true);
        return a == null || b == null ? null : (a, b);
    }

    /// <summary>A column problem from its numbers and operator.</summary>
    public static Detection? Make(string top, char op, string bottom, Rect box)
    {
        string o = op switch { '×' => "*", '÷' => "/", '+' => "+", _ => "-" };
        var det = MathScanner.FromMath($"{top} {o} {bottom}", box);
        return det == null ? null : det with { Stacked = true };
    }

    /// <summary>A column problem from both rows read side by side ("40 x 7", "40 x7"). The top number,
    /// if it was already read cleanly, has to agree.</summary>
    public static Detection? FromPair(string text, string? knownTop, Rect box)
    {
        var m = Regex.Match(Plain(text).Trim(), @"^(\S+(?: \S+)?)\s+([+\-−–—×xX*÷/:]\s*\S+)$");
        if (!m.Success) m = Regex.Match(Plain(text).Trim(), @"^(\S+)\s*([+\-−–—×xX*÷/:]\s*\S+)$");
        if (!m.Success) return null;
        var top = TopNumber(m.Groups[1].Value);
        if (top == null || (knownTop != null && top != knownTop)) return null;
        return Make(top, m.Groups[2].Value, box);
    }

    /// <summary>A column problem from the top number and the separately read row under it ("×4", "+ 17").</summary>
    public static Detection? Make(string top, string bottomRow, Rect box)
    {
        var b = Regex.Replace(Plain(bottomRow).Trim(), @"^([+\-−–—×xX*÷/:])\s*", "$1 ");
        b = FixDigits(b);
        var m = OpNumber.Match(b);
        if (!m.Success) return null;
        string op = m.Groups[1].Value switch
        {
            "×" or "x" or "X" or "*" => "*",
            "÷" or "/" or ":" => "/",
            "+" => "+",
            _ => "-",
        };
        var det = MathScanner.FromMath($"{Digits(top)} {op} {Digits(m.Groups[2].Value)}", box);
        return det == null ? null : det with { Stacked = true };
    }

    /// <summary>Is <paramref name="top"/> directly above <paramref name="below"/>, with their right edges lined up?</summary>
    private static bool Aligned(Group top, Group below, double h)
    {
        double gap = below.Box.Top - top.Box.Bottom;
        if (gap < -0.3 * h || gap > 1.3 * h) return false;
        if (Math.Abs(top.Box.Height - below.Box.Height) > 0.5 * h) return false; // same size of writing
        if (Math.Abs(top.Box.Right - below.Box.Right) > Math.Max(0.9 * h, 10)) return false;
        return top.Box.Right > below.Box.Left; // overlapping columns
    }

    private static string Digits(string s) => s.Replace(" ", "");

    /// <summary>Letters read in place of digits inside a number ("1 ooo" → "1 000", "l5" → "15", "x q" → "x 9").
    /// A number on its own needs at least one real digit; after an operator, a single look-alike will do.</summary>
    private static string FixDigits(string s, bool lenient = false)
    {
        var m = Regex.Match(s, @"^([+\-−–—×xX*÷/:]\s*)?([\doOlI|!qgSB ]+)$");
        if (!m.Success) return s;
        bool op = m.Groups[1].Success && m.Groups[1].Value.Length > 0;
        if (!op && !lenient && !m.Groups[2].Value.Any(char.IsDigit)) return s;
        var num = new string(m.Groups[2].Value.Select(c => c switch
        {
            'o' or 'O' => '0', 'l' or 'I' or '|' or '!' => '1', 'q' or 'g' => '9', 'S' => '5', 'B' => '8', _ => c,
        }).ToArray());
        return m.Groups[1].Value + num;
    }

    /// <summary>The math reader's LaTeX as plain characters: "\underline{\times8}" → "×8".</summary>
    private static string Plain(string s)
    {
        if (!s.Contains('\\') && !s.Contains('{')) return s;
        s = Regex.Replace(s, @"\\(times|cdot|ast|propto|otimes)(?![a-zA-Z])", "×");
        s = Regex.Replace(s, @"\\div(?![a-zA-Z])", "÷");
        s = Regex.Replace(s, @"\\(pm|mp)(?![a-zA-Z])", "+");
        s = Regex.Replace(s, @"\\[a-zA-Z]+", "");
        s = Regex.Replace(s, @"[{}^_~\\,;:\s]", "");
        return s;
    }

    private static readonly Regex LoneOp = new(@"^[+\-−–—×xX*÷/:]$");

    /// <summary>A lone operator and the number just right of it on the same row become one group,
    /// even when they were found as separate lines.</summary>
    private static List<Group> JoinOperators(List<Group> groups)
    {
        foreach (var op in groups.Where(g => LoneOp.IsMatch(g.Text)).ToList())
        {
            double h = op.Box.Height;
            var num = groups
                .Where(g => g != op && NumberOnly.IsMatch(g.Text))
                .Where(g => g.Box.Left > op.Box.Left && g.Box.Left - op.Box.Right < 4 * Math.Max(h, g.Box.Height))
                .Where(g => Math.Abs((g.Box.Top + g.Box.Bottom) / 2 - (op.Box.Top + op.Box.Bottom) / 2) < 0.5 * g.Box.Height)
                .OrderBy(g => g.Box.Left).FirstOrDefault();
            if (num == null) continue;
            var box = num.Box; box.Union(op.Box);
            groups.Remove(op); groups.Remove(num);
            groups.Add(new Group($"{op.Text} {num.Text}", box with { Height = num.Box.Height, Y = num.Box.Y }));
        }
        return groups;
    }

    /// <summary>Splits a line where words are far apart (several problems side by side).</summary>
    private static IEnumerable<Group> Split(List<(string Text, Rect Box)> words)
    {
        if (words.Count == 0) yield break;
        var sorted = words.OrderBy(w => w.Box.X).ToList();
        double h = sorted.Select(w => w.Box.Height).OrderBy(x => x).ElementAt(sorted.Count / 2);
        var cur = new List<(string Text, Rect Box)> { sorted[0] };
        for (int i = 1; i <= sorted.Count; i++)
        {
            // A lone operator belongs to the number after it, even with a wide gap ("+    78").
            bool loneOp = cur.Count == 1 && Regex.IsMatch(cur[0].Text.Trim(), @"^[+\-−–—×xX*÷/:]$");
            double maxGap = loneOp ? 4 * h : 1.3 * h;
            if (i < sorted.Count && sorted[i].Box.X - sorted[i - 1].Box.Right < maxGap) { cur.Add(sorted[i]); continue; }
            var box = cur[0].Box;
            foreach (var w in cur) box.Union(w.Box);
            yield return new Group(FixDigits(string.Join(" ", cur.Select(w => w.Text)).Trim()), box);
            if (i < sorted.Count) cur = new() { sorted[i] };
        }
    }
}
