using System.Text.RegularExpressions;
using System.Windows;
using Kalkolators.Engine;

namespace Kalkolators.Scan;

/// <summary>
/// A row with empty answer boxes, as on worksheets and practice sites:
/// <code>18 ÷ 6 = □          15 + 8 = 15 + 5 + □ = □ + 3 = □</code>
/// Every part between "=" signs has the same value; each box gets the number that makes its part
/// equal to a part without a box.
/// </summary>
public static class BoxChain
{
    public const string Slot = "□";

    /// <summary>Solves the boxes in a row of words and boxes (box entries have the text <see cref="Slot"/>).</summary>
    public static List<Detection> Solve(List<(string Text, Rect Box)> tokens)
    {
        var found = new List<Detection>();
        // The math around the boxes: stop at words that aren't math ("(enter only the answer!)").
        var run = new List<(string Text, Rect Box)>();
        var runs = new List<List<(string Text, Rect Box)>>();
        foreach (var t in tokens.OrderBy(t => t.Box.X))
        {
            string? norm = t.Text == Slot ? Slot : MathScanner.Normalize(t.Text);
            if (norm == null) { if (run.Count > 0) runs.Add(run); run = new(); continue; }
            // A number right after a box starts the next problem ("18 ÷ 6 = □   40 ÷ 8 = □").
            if (run.Count > 0 && run[^1].Text == Slot && norm != Slot && (char.IsDigit(norm[0]) || norm[0] == '('))
            { runs.Add(run); run = new(); }
            run.Add((norm, t.Box));
        }
        if (run.Count > 0) runs.Add(run);

        foreach (var r in runs)
        {
            var boxes = r.Where(t => t.Text == Slot).Select(t => t.Box).ToList();
            if (boxes.Count == 0) continue;
            // Two boxes in a row with nothing read between them: an "=" that wasn't read.
            var parts = new List<string>();
            for (int i = 0; i < r.Count; i++)
            {
                if (i > 0 && r[i].Text == Slot && r[i - 1].Text == Slot) parts.Add("=");
                parts.Add(r[i].Text);
            }
            string text = string.Join(" ", parts);
            // "3 x 4" is a multiplication sign (the boxes become x below).
            text = Regex.Replace(text, @"(?<=\d)\s*[xX]\s*(?=\d)", " * ");
            if (text.Contains('x')) continue; // a real equation: not a box row
            // A trailing "=" before the last box may be missing: "… + 3 □" reads as "… + 3 = □".
            text = Regex.Replace(text, @"(?<=[\d)])\s+□\s*$", " = □");

            var segments = text.Split('=').Select(s => s.Trim()).ToList();
            if (segments.Count < 2 || segments.Any(s => s.Count(c => c == '□') > 1)) continue;
            string? known = segments.FirstOrDefault(s => !s.Contains('□') && s.Any(char.IsDigit));
            if (known == null) continue;
            known = known.Trim('+', '-', '*', '/', ' ');

            int k = 0;
            var dets = new List<Detection>();
            foreach (var seg in segments)
            {
                if (!seg.Contains('□')) continue;
                var box = boxes[k++];
                Solution sol;
                try
                {
                    if (seg == "□") sol = Engine.Solver.Solve(known);
                    else
                    {
                        sol = Engine.Solver.Solve(seg.Replace("□", "x") + " = " + known);
                        if (sol.Kind != "Solve for x" || sol.Answers.Count != 1) continue;
                    }
                }
                catch { continue; }
                if (sol.Answers.Count == 0) continue;
                // What goes in the box: the number itself, not "x = 3".
                var value = sol.Answers[0].Math is Eq eq ? eq.R : sol.Answers[0].Math;
                dets.Add(new Detection(boxes.Count == 1 ? text : $"{text} #{k}", box, sol, value, AnswerAt: box));
            }
            if (dets.Count == 0) continue;
            // The red frame goes around the question only (not the answer boxes); every box's answer shares it.
            var q = r.Where(t => t.Text != Slot).ToList();
            if (q.Count == 0) continue;
            var question = q[0].Box;
            foreach (var t in q) question.Union(t.Box);
            for (int i = 0; i < dets.Count; i++) dets[i] = dets[i] with { Box = question };
            found.AddRange(dets);
        }
        return found;
    }
}
