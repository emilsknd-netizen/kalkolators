using System.Text;

namespace Kalkolators.Scan;

/// <summary>
/// Turns LaTeX from the math reader into the Solver's plain syntax:
/// \sqrt{13}\cdot(12+7\sqrt{13}) → √(13)*(12+7√(13)), \frac{a}{b} → ((a)/(b)), x^{2} → x^(2).
/// Returns null for anything the Solver can't use (text, inequalities, other letters …).
/// </summary>
public static class LatexToText
{
    public static string? Convert(string latex)
    {
        try
        {
            var p = new P(latex.Trim());
            string s = p.Seq(endOn: '\0');
            s = s.Trim().TrimEnd('.', ',', ';').Trim();
            return s.Length == 0 ? null : s;
        }
        catch (FormatException) { return null; }
    }

    private static readonly HashSet<string> Functions = new()
    {
        "sin", "cos", "tan", "arcsin", "arccos", "arctan", "sinh", "cosh", "tanh", "ln", "log", "exp"
    };

    private static readonly HashSet<string> Ignored = new()
    {
        ",", ";", ":", "!", " ", "quad", "qquad", "displaystyle", "textstyle", "scriptstyle", "left", "right",
        "big", "Big", "bigg", "Bigg", "bigl", "bigr", "Bigl", "Bigr", "biggl", "biggr", "limits", "nolimits"
    };

    private sealed class P
    {
        private readonly string _s;
        private int _i;
        public P(string s) => _s = s;

        private char Peek => _i < _s.Length ? _s[_i] : '\0';

        private static FormatException Fail() => new("not usable");

        /// <summary>A run of items until <paramref name="endOn"/> (or the end).</summary>
        public string Seq(char endOn)
        {
            var sb = new StringBuilder();
            while (_i < _s.Length && Peek != endOn)
                sb.Append(Item());
            if (endOn != '\0')
            {
                if (Peek != endOn) throw Fail();
                _i++;
            }
            return sb.ToString();
        }

        /// <summary>One {group} or single item, as used for arguments: \frac12, x^2.</summary>
        private string Arg()
        {
            SkipSpaces();
            if (Peek == '{') { _i++; return Seq('}'); }
            if (Peek == '\\') return Item();
            if (_i >= _s.Length) throw Fail();
            return Item();
        }

        private void SkipSpaces() { while (Peek == ' ') _i++; }

        private string Item()
        {
            char c = Peek;
            switch (c)
            {
                case ' ': _i++; return "";
                case '{': _i++; return "(" + Seq('}') + ")";
                case '}': throw Fail();
                case '^':
                {
                    _i++;
                    string e = Arg();
                    return "^(" + e + ")";
                }
                case '_': throw Fail(); // subscripts (x_1, log_2) aren't supported
                case '~': _i++; return "";
                case '\\': return Command();
            }
            _i++;
            if (char.IsDigit(c) || "+-=()[]|./*".Contains(c)) return c.ToString();
            if (c == 'x' || c == 'X') return "x";
            if (c == ',')
            {
                // 3,5 → 3.5 between digits; otherwise a list or punctuation: unusable
                bool between = _i >= 2 && char.IsDigit(_s[_i - 2]) && char.IsDigit(Peek);
                if (between) return ".";
                if (_i >= _s.Length) return "";
                throw Fail();
            }
            if (c == '\'' || c == '!') throw Fail();
            if (char.IsLetter(c))
            {
                // A function name written without a backslash (sin, cos, ln …)
                foreach (var f in Functions)
                    if (_s.AsSpan(_i - 1).StartsWith(f) ) { _i += f.Length - 1; return f; }
                if (c == 'e' && !char.IsLetter(Peek)) return "e";
                throw Fail();
            }
            throw Fail();
        }

        private string Command()
        {
            _i++; // backslash
            if (_i >= _s.Length) throw Fail();
            if (!char.IsLetter(Peek))
            {
                char sym = Peek; _i++;
                return sym switch
                {
                    '{' => "(", '}' => ")", '|' => "|",
                    ',' or ';' or ':' or '!' or ' ' => "",
                    '%' => throw Fail(),
                    _ => throw Fail()
                };
            }
            int start = _i;
            while (char.IsLetter(Peek)) _i++;
            string name = _s[start.._i];

            if (Ignored.Contains(name))
            {
                if (name is "left" or "right")
                {
                    SkipSpaces();
                    if (Peek == '.') { _i++; return ""; } // \left. … \right| etc.
                }
                return "";
            }
            if (Functions.Contains(name)) return name;
            switch (name)
            {
                case "cdot": case "times": case "ast": return "*";
                case "div": return "/";
                case "pm": return "±";
                case "pi": return "π";
                case "frac": case "dfrac": case "tfrac":
                {
                    string a = Arg(), b = Arg();
                    return "((" + a + ")/(" + b + "))";
                }
                case "sqrt":
                {
                    SkipSpaces();
                    string? index = null;
                    if (Peek == '[')
                    {
                        _i++;
                        index = Seq(']');
                    }
                    string a = Arg();
                    return index == null ? "√(" + a + ")" : "((" + a + ")^(1/(" + index + ")))";
                }
                case "mathrm": case "mathbf": case "mathit": case "operatorname": case "boldsymbol":
                {
                    string inner = Arg();
                    return inner;
                }
                case "lbrace": return "(";
                case "rbrace": return ")";
                case "lvert": case "rvert": case "vert": case "mid": return "|";
                case "lbrack": return "(";
                case "rbrack": return ")";
                default: throw Fail(); // \text, \le, \alpha, … : not something the Solver handles
            }
        }
    }
}
