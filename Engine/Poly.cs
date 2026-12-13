using System.Numerics;

namespace Kalkolators.Engine;

/// <summary>Polynomial in x with exact rational coefficients.</summary>
public sealed class Poly
{
    private const int MaxDegree = 60;
    private readonly Dictionary<int, Rational> _c = new();

    /// <summary>How coefficients are written (the solver switches this to decimals for decimal problems).</summary>
    [ThreadStatic] public static Func<Rational, Num>? NumMaker;
    private static Num N(Rational r) => NumMaker?.Invoke(r) ?? Num.Of(r);

    public int Degree => _c.Count == 0 ? -1 : _c.Keys.Max();
    public bool IsZero => _c.Count == 0;
    public Rational this[int d] => _c.TryGetValue(d, out var v) ? v : Rational.Zero;

    public IEnumerable<(int Deg, Rational Coef)> Terms =>
        _c.OrderByDescending(k => k.Key).Select(k => (k.Key, k.Value));

    private void Add(int d, Rational v)
    {
        var s = this[d] + v;
        if (s.IsZero) _c.Remove(d); else _c[d] = s;
    }

    public static Poly Const(Rational c) => Mono(c, 0);
    public static Poly Mono(Rational c, int d) { var p = new Poly(); p.Add(d, c); return p; }

    public static Poly operator +(Poly a, Poly b)
    {
        var p = new Poly();
        foreach (var (d, c) in a.Terms) p.Add(d, c);
        foreach (var (d, c) in b.Terms) p.Add(d, c);
        return p;
    }

    public static Poly operator -(Poly a, Poly b) => a + b.Scale(-1);

    public static Poly operator *(Poly a, Poly b)
    {
        if (a.Degree + b.Degree > MaxDegree) throw new MathError("The expression is too large");
        var p = new Poly();
        foreach (var (da, ca) in a.Terms)
            foreach (var (db, cb) in b.Terms)
                p.Add(da + db, ca * cb);
        return p;
    }

    public Poly Scale(Rational k)
    {
        var p = new Poly();
        foreach (var (d, c) in Terms) p.Add(d, c * k);
        return p;
    }

    public Poly Power(int e)
    {
        var r = Const(1);
        for (int i = 0; i < e; i++) r *= this;
        return r;
    }

    public Rational Eval(Rational x)
    {
        var sum = Rational.Zero;
        foreach (var (d, c) in Terms)
            if (Rational.TryPow(x, d, out var xp)) sum += c * xp;
        return sum;
    }

    /// <summary>Converts an expression to a polynomial, or null if it isn't one (e.g. sin x, 1/x, π).</summary>
    public static Poly? From(Node n)
    {
        switch (n)
        {
            case Num { Exact: { } r }: return Const(r);
            case Var { Name: "x" }: return Mono(1, 1);
            case Neg g: return From(g.A)?.Scale(-1);
            case Bin b:
            {
                var l = From(b.L);
                if (l == null) return null;
                var r = From(b.R);
                if (r == null) return null;
                switch (b.Op)
                {
                    case '+': return l + r;
                    case '-': return l - r;
                    case '*': return l * r;
                    case '/':
                        if (r.IsZero) throw new MathError("Division by zero is undefined");
                        return r.Degree == 0 ? l.Scale(Rational.One / r[0]) : null;
                    default: return null;
                }
            }
            case Pow p:
            {
                var b = From(p.B);
                var e = From(p.E);
                if (b == null || e == null || e.Degree > 0) return null;
                var ev = e[0];
                if (!ev.IsInteger) return null;
                if (b.Degree <= 0)
                    return Rational.TryPow(b[0], ev.N, out var v) ? Const(v) : null;
                if (ev.Sign < 0 || ev.N * b.Degree > MaxDegree) return null;
                return b.Power((int)ev.N);
            }
            case Fn f:
            {
                var a = From(f.A);
                if (a == null || a.Degree > 0) return null;
                if (f.Name == "abs") return Const(a[0].Abs());
                if (f.Name == "sqrt" && a[0].TrySqrt(out var s)) return Const(s);
                return null;
            }
            default: return null;
        }
    }

    /// <summary>Normal form: terms by descending power, e.g. 2x² − x + 3.</summary>
    public Node ToNode()
    {
        if (IsZero) return Num.Of(0);
        Node? acc = null;
        foreach (var (d, c) in Terms)
            acc = acc == null ? MonoNode(c, d) : new Bin(c.Sign < 0 ? '-' : '+', acc, MonoNode(c.Abs(), d));
        return acc!;
    }

    public static Node MonoNode(Rational c, int d)
    {
        if (d == 0) return N(c);
        if (c.Sign < 0) return new Neg(MonoNode(-c, d));
        Node xp = d == 1 ? new Var("x") : new Pow(new Var("x"), Num.Of(d));
        return c.IsOne ? xp : new Bin('*', N(c), xp, Implicit: true);
    }

    public static BigInteger LcmOfDenominators(Poly p)
    {
        BigInteger l = 1;
        foreach (var (_, c) in p.Terms) l = Rational.Lcm(l, c.D);
        return l;
    }
}
