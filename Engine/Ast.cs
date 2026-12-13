using System.Globalization;
using System.Numerics;

namespace Kalkolators.Engine;

// ---------- expression tree ----------

public abstract record Node;

/// <summary>A number: exact when <see cref="Exact"/> is set, otherwise an approximation.</summary>
public sealed record Num(Rational? Exact, double Value, string? Literal = null) : Node
{
    /// <summary>Keeps a decimal the way it was written ("0.5" stays 0.5, not ½).</summary>
    public static Num Decimal(Rational r, string literal) => new(r, r.ToDouble(), literal);
    public static Num Of(Rational r) => new(r, r.ToDouble());
    public static Num Approx(double v) => new(null, v);
    public bool IsNegative => Exact is { } r ? r.Sign < 0 : Value < 0;
}
public sealed record Var(string Name) : Node;
public sealed record Const(string Name, double Value) : Node;
/// <summary>Binary operator: + − * / or ± (display only).</summary>
public sealed record Bin(char Op, Node L, Node R, bool Implicit = false) : Node;
public sealed record Neg(Node A) : Node;
public sealed record PlusMinus(Node A) : Node;
public sealed record Pow(Node B, Node E) : Node;
public sealed record Fn(string Name, Node A) : Node;
public sealed record Eq(Node L, Node R, string Rel = "=") : Node;
/// <summary>Several items shown side by side, e.g. "x = 2  or  x = 3".</summary>
public sealed record Seq(IReadOnlyList<Node> Items, string Sep) : Node;

/// <summary>Parsing, printing and evaluating expression trees.</summary>
public static class Ast
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly Dictionary<string, Func<double, double>> Funcs = new()
    {
        ["sin"] = Math.Sin, ["cos"] = Math.Cos, ["tan"] = Math.Tan,
        ["asin"] = Math.Asin, ["acos"] = Math.Acos, ["atan"] = Math.Atan,
        ["sinh"] = Math.Sinh, ["cosh"] = Math.Cosh, ["tanh"] = Math.Tanh,
        ["sqrt"] = Math.Sqrt, ["abs"] = Math.Abs, ["exp"] = Math.Exp,
        ["ln"] = Math.Log, ["log"] = Math.Log10,
        ["floor"] = Math.Floor, ["ceil"] = Math.Ceiling, ["round"] = Math.Round,
        ["sign"] = v => double.IsNaN(v) ? double.NaN : Math.Sign(v),
    };

    // Longest first, so "sinh" wins over "sin" and "exp" over "e".
    private static readonly string[] Names = Funcs.Keys
        .Concat(new[] { "pi", "π", "e", "x" })
        .OrderByDescending(n => n.Length)
        .ToArray();

    // ---------- parsing ----------

    private record struct Tok(char Kind, string Text, Rational Value); // n=number, i=name, o=operator

    /// <summary>Parses an expression or an equation ("2x + 3 = 7").</summary>
    public static Node Parse(string text)
    {
        var tokens = Tokenize(text);
        if (tokens.Count == 0) throw new FormatException("Type a math problem first");
        return new Parser(tokens).Top();
    }

    private static List<Tok> Tokenize(string s)
    {
        s = s.ToLowerInvariant();
        var list = new List<Tok>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (char.IsDigit(c) || c is '.' or ',')
            {
                int start = i;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] is '.' or ',')) i++;
                string num = s[start..i].Replace(',', '.');
                if (num == "." || num.Count(ch => ch == '.') > 1) throw new FormatException($"Bad number \"{num}\"");
                list.Add(new Tok('n', num, Rational.ParseDecimal(num)));
                continue;
            }

            if (char.IsLetter(c))
            {
                string? name = Names.FirstOrDefault(n =>
                    i + n.Length <= s.Length && string.CompareOrdinal(s, i, n, 0, n.Length) == 0);
                if (name == null)
                {
                    int end = i;
                    while (end < s.Length && char.IsLetter(s[end])) end++;
                    throw new FormatException($"Unknown name \"{s[i..end]}\" (use x as the variable)");
                }
                list.Add(new Tok('i', name, default));
                i += name.Length;
                continue;
            }

            char op = c switch
            {
                '×' or '·' => '*',
                '÷' or ':' => '/',
                '−' or '–' => '-',
                '[' or '{' => '(',
                ']' or '}' => ')',
                _ => c
            };
            if ("+-*/^()|²³√=".IndexOf(op) < 0) throw new FormatException($"Unexpected \"{c}\"");
            list.Add(new Tok('o', op.ToString(), default));
            i++;
        }
        return list;
    }

    private sealed class Parser(List<Tok> t)
    {
        private int _pos, _absDepth;

        public Node Top()
        {
            var left = Expr();
            if (IsOp("="))
            {
                _pos++;
                var right = Expr();
                End();
                return new Eq(left, right);
            }
            End();
            return left;
        }

        private void End()
        {
            if (_pos >= t.Count) return;
            throw new FormatException(t[_pos].Text == "=" ? "Only one \"=\" is allowed" : $"Unexpected \"{t[_pos].Text}\"");
        }

        private Tok? Peek => _pos < t.Count ? t[_pos] : null;
        private bool IsOp(string op) => Peek is { Kind: 'o' } p && p.Text == op;
        private bool StartsOperand => Peek is { } p && (p.Kind is 'n' or 'i'
            || p.Text is "(" or "√" || (p.Text == "|" && _absDepth == 0));

        private Node Expr()
        {
            var left = Term();
            while (IsOp("+") || IsOp("-"))
            {
                char op = t[_pos++].Text[0];
                left = new Bin(op, left, Term());
            }
            return left;
        }

        private Node Term()
        {
            var left = Unary();
            while (true)
            {
                if (IsOp("*") || IsOp("/"))
                {
                    char op = t[_pos++].Text[0];
                    left = new Bin(op, left, Unary());
                }
                else if (StartsOperand) left = new Bin('*', left, Power(), Implicit: true); // 2x, 3(x+1)
                else return left;
            }
        }

        private Node Unary()
        {
            if (IsOp("-"))
            {
                _pos++;
                var u = Unary();
                if (u is Num { Exact: { } r } n)
                    return n.Literal != null ? Num.Decimal(-r, "−" + n.Literal) : Num.Of(-r);
                return new Neg(u);
            }
            if (IsOp("+")) { _pos++; return Unary(); }
            return Power();
        }

        private Node Power()
        {
            var b = Postfix();
            if (!IsOp("^")) return b;
            _pos++;
            return new Pow(b, Unary());
        }

        private Node Postfix()
        {
            var v = Primary();
            while (IsOp("²") || IsOp("³"))
                v = new Pow(v, Num.Of(t[_pos++].Text == "²" ? 2 : 3));
            return v;
        }

        private Node Primary()
        {
            var tok = Peek ?? throw new FormatException("The expression is incomplete");
            _pos++;

            if (tok.Kind == 'n')
                return tok.Text.Contains('.') && !tok.Value.IsInteger ? Num.Decimal(tok.Value, tok.Text) : Num.Of(tok.Value);

            if (tok.Kind == 'i')
            {
                switch (tok.Text)
                {
                    case "x": return new Var("x");
                    case "pi" or "π": return new Const("π", Math.PI);
                    case "e": return new Const("e", Math.E);
                }
                var arg = IsOp("(") ? Primary() : Unary(); // sin(x) or sin x
                return new Fn(tok.Text, arg);
            }

            switch (tok.Text)
            {
                case "(":
                {
                    var inner = Expr();
                    if (IsOp(")")) _pos++;
                    else if (Peek != null) throw new FormatException("Missing \")\"");
                    return inner;
                }
                case "|":
                {
                    _absDepth++;
                    var inner = Expr();
                    _absDepth--;
                    if (IsOp("|")) _pos++;
                    else if (Peek != null) throw new FormatException("Missing closing \"|\"");
                    return new Fn("abs", inner);
                }
                case "√":
                    return new Fn("sqrt", Unary());
                case ")":
                    throw new FormatException("Empty brackets – type something inside ( )");
                default:
                    throw new FormatException($"Unexpected \"{tok.Text}\"");
            }
        }
    }

    // ---------- evaluating ----------

    public static bool ContainsX(Node n) => n switch
    {
        Var { Name: "x" } => true,
        Bin b => ContainsX(b.L) || ContainsX(b.R),
        Neg g => ContainsX(g.A),
        PlusMinus p => ContainsX(p.A),
        Pow p => ContainsX(p.B) || ContainsX(p.E),
        Fn f => ContainsX(f.A),
        Eq e => ContainsX(e.L) || ContainsX(e.R),
        _ => false
    };

    public static Func<double, double> Compile(Node n)
    {
        switch (n)
        {
            case Num u: { double v = u.Value; return _ => v; }
            case Const c: { double v = c.Value; return _ => v; }
            case Var { Name: "x" }: return x => x;
            case Neg g: { var a = Compile(g.A); return x => -a(x); }
            case Pow p: { var b = Compile(p.B); var e = Compile(p.E); return x => Math.Pow(b(x), e(x)); }
            case Fn f: { var fn = Funcs[f.Name]; var a = Compile(f.A); return x => fn(a(x)); }
            case Bin b:
            {
                var l = Compile(b.L);
                var r = Compile(b.R);
                return b.Op switch
                {
                    '+' => x => l(x) + r(x),
                    '-' => x => l(x) - r(x),
                    '*' => x => l(x) * r(x),
                    '/' => x => l(x) / r(x),
                    _ => throw new FormatException("This expression can't be evaluated")
                };
            }
            default: throw new FormatException("This expression can't be evaluated");
        }
    }

    // ---------- printing ----------

    public static string IntText(BigInteger v) => v.ToString(Inv).Replace("-", "−");

    public static string FormatDouble(double v)
    {
        if (double.IsNaN(v)) return "undefined";
        if (double.IsInfinity(v)) return v > 0 ? "∞" : "−∞";
        double r = Math.Round(v);
        if (Math.Abs(v - r) < 1e-10 * Math.Max(1, Math.Abs(v))) v = r;
        if (v == 0) v = 0; // no "-0"
        return v.ToString("G10", Inv).Replace("-", "−");
    }

    public static string NumText(Num u) => u.Literal ?? (u.Exact is { } r
        ? (r.IsInteger ? IntText(r.N) : $"{IntText(r.N)}/{r.D}")
        : FormatDouble(u.Value));

    /// <summary>Plain-text form, e.g. "x^2 − 5x + 6 = 0". Also used to compare steps.</summary>
    public static string ToText(Node n)
    {
        switch (n)
        {
            case Num u: return NumText(u);
            case Var v: return v.Name;
            case Const c: return c.Name;
            case Eq e: return $"{ToText(e.L)} {e.Rel} {ToText(e.R)}";
            case Seq s: return string.Join($"  {s.Sep}  ", s.Items.Select(ToText));
            case Neg g: return "−" + Sub(g, g.A, true);
            case PlusMinus p: return "±" + Sub(p, p.A, true);
            case Pow p: return Sub(p, p.B, false) + "^" + Sub(p, p.E, true);
            case Fn { Name: "sqrt" } f: return $"√({ToText(f.A)})";
            case Fn { Name: "abs" } f: return $"|{ToText(f.A)}|";
            case Fn f: return $"{f.Name}({ToText(f.A)})";
            case Bin b:
            {
                string l = Sub(b, b.L, false), r = Sub(b, b.R, true);
                return b.Op switch
                {
                    '*' when b.Implicit => l + r,
                    '*' => $"{l} × {r}",
                    '/' => $"{l}/{r}",
                    '-' => $"{l} − {r}",
                    _ => $"{l} {b.Op} {r}"
                };
            }
            default: return "?";
        }
    }

    private static string Sub(Node parent, Node child, bool right) =>
        NeedsParens(parent, child, right, stacked: false) ? $"({ToText(child)})" : ToText(child);

    /// <summary>Precedence; <paramref name="stacked"/> means fractions are drawn stacked (no brackets needed).</summary>
    private static int Prec(Node n, bool stacked) => n switch
    {
        Eq or Seq => 0,
        Bin { Op: '+' or '-' or '±' } => 1,
        Bin { Op: '*' } => 2,
        Bin { Op: '/' } => stacked ? 5 : 2,
        Neg or PlusMinus => 3,
        Num u when u.IsNegative => 3,
        Num { Literal: null, Exact: { IsInteger: false } } => stacked ? 5 : 2,
        Pow => 4,
        _ => 5
    };

    private static bool NegLead(Node n) => n switch
    {
        Num u => u.IsNegative,
        Neg or PlusMinus => true,
        Bin { Op: '*' or '/' } b => NegLead(b.L),
        _ => false
    };

    private static bool StartsWithNumber(Node n) => n switch
    {
        Num => true,
        Bin b => StartsWithNumber(b.L),
        Pow p => StartsWithNumber(p.B),
        _ => false
    };

    public static bool NeedsParens(Node parent, Node child, bool right, bool stacked)
    {
        int pc = Prec(child, stacked);
        bool neg = NegLead(child);
        switch (parent)
        {
            case Bin { Op: '/' } when stacked: return false;
            case Bin { Op: '/' }: return right ? pc <= 2 || neg : pc < 2;
            case Bin { Op: '+' or '-' or '±' }: return right && (pc <= 1 || neg);
            case Bin { Op: '*' } b:
                return right ? pc <= 1 || neg || (b.Implicit && StartsWithNumber(child)) : pc <= 1;
            case Neg or PlusMinus: return pc <= 1 || neg;
            case Pow when !right: return pc < 5 || neg || child is Num { Exact: { IsInteger: false } };
            // (decimal bases like 0.5² also get brackets: clearer)
            case Pow: return !stacked && (pc < 5 || neg);
            default: return false;
        }
    }
}
