using System.Numerics;

namespace Kalkolators.Engine;

/// <summary>
/// Exact arithmetic with square roots, e.g. √13·(12 + 7√13) = 91 + 12√13, shown the way you'd
/// do it by hand: simplify the roots, multiply out the brackets, multiply the roots, combine.
/// </summary>
internal static class Surds
{
    /// <summary>A product c·√a·√b·… (roots kept separate until they're multiplied).</summary>
    private sealed record Term(Rational C, List<BigInteger> Roots);

    private const int MaxTerms = 64;

    /// <summary>True if the expression has a square root of a non-square number and nothing this can't handle exactly.</summary>
    public static bool Applies(Node n)
    {
        bool hasSurd = false;
        bool ok = Walk(n);
        return ok && hasSurd;

        bool Walk(Node m)
        {
            switch (m)
            {
                case Num u: return u.Exact != null;
                case Neg g: return Walk(g.A);
                case Bin b: return b.Op is '+' or '-' or '*' or '/' && Walk(b.L) && Walk(b.R);
                case Pow p: return Walk(p.B) && p.E is Num { Exact: { IsInteger: true } e } && e.N >= 0 && e.N <= 8;
                case Fn { Name: "sqrt" } f:
                    if (!Walk(f.A)) return false;
                    var t = Expand(f.A);
                    if (t == null || t.Count != 1 || t[0].Roots.Count > 0) return false; // only √(number)
                    if (t[0].C.N.Sign < 0) return false;
                    if (!t[0].C.TrySqrt(out _)) hasSurd = true;
                    return true;
                default: return false;
            }
        }
    }

    public static void Calculate(Solution sol, Node problem, Func<Rational, Num> make)
    {
        Node current = problem;

        // 1. Simplify each square root: √8 → 2√2, √(9) → 3.
        var simplified = MapRoots(problem, make);
        if (Ast.ToText(simplified) != Ast.ToText(current))
        {
            sol.Add(new Step("Simplify the square roots", simplified));
            current = simplified;
        }

        var terms = Expand(problem) ?? throw new MathError("Too complicated to work out exactly");

        // 2. Multiply out the brackets (only shown if the expression had products of sums, powers or divisions).
        if (NeedsExpanding(problem))
        {
            var expanded = SumNode(terms, make);
            sol.Add(DividesByRoot(problem)
                ? new Step("Remove the square root from the denominator", expanded, "a / √m = a·√m / m")
                : new Step("Multiply out the brackets", expanded));
        }

        // 3. Multiply the square roots in each term: √13·√13 = 13, √2·√3 = √6.
        var merged = terms.Select(Merge).ToList();
        if (terms.Any(t => t.Roots.Count > 1))
            sol.Add(new Step("Multiply the square roots", SumNode(merged, make), "√a · √a = a  and  √a · √b = √(ab)"));

        // 4. Combine like terms.
        var combined = merged
            .GroupBy(t => t.Roots.Count == 0 ? BigInteger.One : t.Roots[0])
            .Select(g => new Term(g.Aggregate(Rational.Zero, (s, t) => s + t.C), g.Key.IsOne ? new() : new() { g.Key }))
            .Where(t => !t.C.IsZero)
            .OrderBy(t => t.Roots.Count == 0 ? BigInteger.Zero : t.Roots[0])
            .ToList();
        var result = SumNode(combined, make);
        if (combined.Count < merged.Count)
            sol.Add(new Step("Combine like terms", result));

        double approx = combined.Sum(t => t.C.ToDouble() * (t.Roots.Count == 0 ? 1 : Math.Sqrt((double)t.Roots[0])));
        bool exactRational = combined.All(t => t.Roots.Count == 0);
        sol.Answers.Add(exactRational
            ? new Answer(result)
            : new Answer(result, "≈ " + Ast.FormatDouble(approx)));
    }

    // ---------- expanding into terms ----------

    private static List<Term>? Expand(Node n)
    {
        switch (n)
        {
            case Num { Exact: { } r }:
                return new() { new Term(r, new()) };
            case Neg g:
                return Expand(g.A)?.Select(t => t with { C = -t.C }).ToList();
            case Fn { Name: "sqrt" } f:
            {
                var a = Expand(f.A);
                if (a == null || a.Count != 1 || a[0].Roots.Count > 0 || a[0].C.N.Sign < 0) return null;
                var (k, m) = RootOf(a[0].C);
                return new() { new Term(k, m.IsOne ? new() : new() { m }) };
            }
            case Bin { Op: '+' or '-' } b:
            {
                var l = Expand(b.L); var r = Expand(b.R);
                if (l == null || r == null) return null;
                if (b.Op == '-') r = r.Select(t => t with { C = -t.C }).ToList();
                return Cap(l.Concat(r).ToList());
            }
            case Bin { Op: '*' } b:
            {
                var l = Expand(b.L); var r = Expand(b.R);
                return l == null || r == null ? null : Multiply(l, r);
            }
            case Bin { Op: '/' } b:
            {
                var l = Expand(b.L); var r = Expand(b.R);
                if (l == null || r == null) return null;
                r = r.Select(Merge).ToList();
                if (r.Count != 1 || r[0].C.IsZero) return null;
                if (r[0].C.IsZero) throw new MathError("Cannot divide by zero");
                // a / (c√m) = a·√m / (c·m)
                var d = r[0];
                var inv = d.Roots.Count == 0
                    ? new Term(Rational.One / d.C, new())
                    : new Term(Rational.One / (d.C * ((Rational)d.Roots[0])), new() { d.Roots[0] });
                return Multiply(l, new() { inv });
            }
            case Pow { E: Num { Exact: { IsInteger: true } e } } p when e.N >= 0 && e.N <= 8:
            {
                var b = Expand(p.B);
                if (b == null) return null;
                List<Term>? acc = new() { new Term(Rational.One, new()) };
                for (int i = 0; i < (int)e.N && acc != null; i++) acc = Multiply(acc, b);
                return acc;
            }
            default:
                return null;
        }
    }

    private static List<Term>? Multiply(List<Term> a, List<Term> b)
    {
        if ((long)a.Count * b.Count > MaxTerms) return null;
        var res = new List<Term>();
        foreach (var x in a)
            foreach (var y in b)
                res.Add(new Term(x.C * y.C, x.Roots.Concat(y.Roots).ToList()));
        return res;
    }

    private static List<Term>? Cap(List<Term> t) => t.Count > MaxTerms ? null : t;

    /// <summary>√q = k·√m with m square-free (k rational).</summary>
    private static (Rational k, BigInteger m) RootOf(Rational q)
    {
        // √(n/d) = √(n·d) / d
        var (k, m) = SquareFree(q.N * q.D);
        return (new Rational(k, q.D), m);
    }

    private static (BigInteger k, BigInteger m) SquareFree(BigInteger n)
    {
        BigInteger k = 1, m = 1, rest = n;
        for (BigInteger p = 2; p * p <= rest && p < 100000; p++)
        {
            int cnt = 0;
            while (rest % p == 0) { rest /= p; cnt++; }
            k *= BigInteger.Pow(p, cnt / 2);
            if (cnt % 2 == 1) m *= p;
        }
        var r = Rational.ISqrt(rest);
        if (r * r == rest) k *= r; else m *= rest;
        return (k, m);
    }

    /// <summary>Multiplies a term's roots together: 7·√13·√13 → 91.</summary>
    private static Term Merge(Term t)
    {
        Rational c = t.C;
        BigInteger m = 1;
        foreach (var r in t.Roots)
        {
            var g = BigInteger.GreatestCommonDivisor(m, r);
            c *= ((Rational)g);                 // √(g·a)·√(g·b) = g·√(a·b)
            m = (m / g) * (r / g);
        }
        return new Term(c, m.IsOne ? new() : new() { m });
    }

    private static bool NeedsExpanding(Node n) => n switch
    {
        Bin { Op: '*' } b => IsSum(b.L) || IsSum(b.R) || NeedsExpanding(b.L) || NeedsExpanding(b.R),
        Bin { Op: '/' } b => b.R is not Num || NeedsExpanding(b.L),
        Bin b => NeedsExpanding(b.L) || NeedsExpanding(b.R),
        Neg g => NeedsExpanding(g.A),
        Pow p => p.B is not Num && p.B is not Fn,
        _ => false
    };

    private static bool DividesByRoot(Node n) => n switch
    {
        Bin { Op: '/' } b => Expand(b.R) is { } r && r.Any(t => t.Roots.Count > 0) || DividesByRoot(b.L),
        Bin b => DividesByRoot(b.L) || DividesByRoot(b.R),
        Neg g => DividesByRoot(g.A),
        _ => false
    };

    private static bool IsSum(Node n) => n is Bin { Op: '+' or '-' } || n is Neg { A: Bin { Op: '+' or '-' } };

    // ---------- back to nodes ----------

    private static Node MapRoots(Node n, Func<Rational, Num> make) => n switch
    {
        Fn { Name: "sqrt", A: Num { Exact: { } q } } when q.N.Sign >= 0 => TermNode(Merge(Expand(n)![0]), make),
        Fn f => f with { A = MapRoots(f.A, make) },
        Bin b => b with { L = MapRoots(b.L, make), R = MapRoots(b.R, make) },
        Neg g => new Neg(MapRoots(g.A, make)),
        Pow p => new Pow(MapRoots(p.B, make), p.E),
        _ => n
    };

    private static Node SumNode(List<Term> terms, Func<Rational, Num> make)
    {
        if (terms.Count == 0) return make(Rational.Zero);
        Node? acc = null;
        foreach (var t in terms)
        {
            bool neg = t.C.N.Sign < 0;
            var node = TermNode(neg ? t with { C = -t.C } : t, make);
            acc = acc == null ? (neg ? new Neg(node) : node) : new Bin(neg ? '-' : '+', acc, node);
        }
        return acc!;
    }

    /// <summary>c·√a·√b as a node, with a positive or negative c.</summary>
    private static Node TermNode(Term t, Func<Rational, Num> make)
    {
        if (t.C.N.Sign < 0) return new Neg(TermNode(t with { C = -t.C }, make));
        if (t.Roots.Count == 0) return make(t.C);

        Node roots = t.Roots.Select(r => (Node)new Fn("sqrt", make(((Rational)r))))
                            .Aggregate((l, r) => new Bin('*', l, r));
        var num = ((Rational)t.C.N);
        Node top = num == Rational.One ? roots : new Bin('*', make(num), roots, Implicit: true);
        return t.C.D.IsOne ? top : new Bin('/', top, make(((Rational)t.C.D)));
    }
}
