using System.Numerics;

namespace Kalkolators.Engine;

public sealed record Step(string Title, Node? Math, string? Note = null);
public sealed record Answer(Node Math, string? Detail = null, string? Prefix = null);

public sealed class Solution
{
    public required string Kind { get; init; }
    public required Node Problem { get; init; }
    public List<Answer> Answers { get; } = new();
    public List<Step> Steps { get; } = new();
    public string? Note { get; set; }
    /// <summary>Expressions to graph as y = node.</summary>
    public List<Node> Curves { get; } = new();
    public List<double> Roots { get; } = new();

    /// <summary>Adds a step unless it would show the same thing as the line before it.</summary>
    public void Add(Step step)
    {
        if (step.Math != null)
        {
            var prev = Steps.LastOrDefault(s => s.Math != null)?.Math ?? Problem;
            if (Ast.ToText(prev) == Ast.ToText(step.Math)) return;
        }
        Steps.Add(step);
    }
}

/// <summary>Solves a typed problem and explains it step by step.</summary>
public static class Solver
{
    private static readonly Var X = new("x");
    private static readonly Num Zero = Num.Of(0);

    // When the problem is written with decimals, answers are shown as decimals too.
    [ThreadStatic] private static bool _decimals;

    private static bool HasDecimal(Node n) => n switch
    {
        Num u => u.Literal != null,
        Bin b => HasDecimal(b.L) || HasDecimal(b.R),
        Neg g => HasDecimal(g.A),
        Pow p => HasDecimal(p.B) || HasDecimal(p.E),
        Fn f => HasDecimal(f.A),
        Eq e => HasDecimal(e.L) || HasDecimal(e.R),
        _ => false
    };

    /// <summary>An exact number, written as a decimal when the problem uses decimals.</summary>
    private static Num Make(Rational r) =>
        _decimals && !r.IsInteger && r.TryDecimal(out var s) ? Num.Decimal(r, s) : Num.Of(r);

    public static Solution Solve(string text)
    {
        var node = Ast.Parse(text);
        _decimals = HasDecimal(node);
        Poly.NumMaker = _decimals ? Make : null;
        if (node is Eq eq) return SolveEquation(eq);
        return Ast.ContainsX(node) ? Simplify(node) : Calculate(node);
    }

    // ================= arithmetic =================

    private static Solution Calculate(Node node)
    {
        var sol = new Solution { Kind = "Calculate", Problem = node };
        if (!_decimals && Surds.Applies(node))
        {
            // Keep square roots exact: √13·(12 + 7√13) = 91 + 12√13
            Surds.Calculate(sol, node, Make);
            return sol;
        }
        var (steps, result) = Arithmetic(node);
        sol.Steps.AddRange(steps);
        sol.Answers.Add(ValueAnswer(result));
        return sol;
    }

    /// <summary>Evaluates in the usual order of operations, recording each kind of operation as a step.</summary>
    private static (List<Step>, Num) Arithmetic(Node n)
    {
        n = FoldNegatives(n);
        var steps = new List<Step>();
        string prev = Ast.ToText(n);
        for (int guard = 0; guard < 500 && n is not Num; guard++)
        {
            string desc = "";
            var next = Reduce(n, ref desc);
            if (next == null)
            {
                next = Num.Approx(Ast.Compile(n)(0));
                desc = "Approximate the value";
            }
            n = next;
            string text = Ast.ToText(n);
            if (text == prev) continue;
            prev = text;
            if (desc.Length == 0) desc = "Simplify";
            if (steps.Count > 0 && steps[^1].Title == desc) steps[^1] = steps[^1] with { Math = n };
            else steps.Add(new Step(desc, n));
        }
        var res = (Num)n;
        if (!double.IsFinite(res.Value)) throw new MathError("The result is undefined");
        return (steps, res);
    }

    private static Node FoldNegatives(Node n) => n switch
    {
        Neg { A: Num { Exact: { } r } } => Make(-r),
        Neg g => new Neg(FoldNegatives(g.A)),
        Bin b => b with { L = FoldNegatives(b.L), R = FoldNegatives(b.R) },
        Pow p => new Pow(FoldNegatives(p.B), FoldNegatives(p.E)),
        Fn f => f with { A = FoldNegatives(f.A) },
        _ => n
    };

    // A "held" fraction (Bin '/' marked Implicit) is a fraction written over a common
    // denominator on purpose (9/12), so it must not be reduced back before it is used.
    private static bool IsHeld(Node n) => n is Bin { Op: '/', Implicit: true, L: Num, R: Num };
    private static Bin Held(Rational r, BigInteger den) =>
        new('/', Num.Of(r.N * (den / r.D)), Num.Of(den), Implicit: true);

    private static bool IsVal(Node n) => n is Num or Const || IsHeld(n);
    private static Num Val(Node n) => n switch
    {
        Num u => u,
        Bin { L: Num l, R: Num r } => Num.Of(l.Exact!.Value / r.Exact!.Value),
        _ => Num.Approx(((Const)n).Value)
    };

    /// <summary>Fraction arithmetic the way it's taught: common denominators, reciprocals, then simplify.</summary>
    private static Node? FractionStep(Bin b, Rational x, Rational y, ref string desc)
    {
        if (_decimals || (x.IsInteger && y.IsInteger)) return null;
        switch (b.Op)
        {
            case '+' or '-' when b.L is Num && b.R is Num:
            {
                if (!x.IsInteger && !y.IsInteger && x.D == y.D)
                {
                    desc = b.Op == '+' ? "Add the numerators" : "Subtract the numerators";
                    return new Bin('/', Num.Of(b.Op == '+' ? x.N + y.N : x.N - y.N), Num.Of(x.D));
                }
                var den = Rational.Lcm(x.D, y.D);
                desc = "Write the fractions with a common denominator";
                return new Bin(b.Op, Held(x, den), Held(y, den));
            }
            case '+' or '-' when IsHeld(b.L) && IsHeld(b.R):
            {
                // Both are written over the same denominator: combine the numerators.
                var l = (Bin)b.L;
                var r = (Bin)b.R;
                var den = ((Num)l.R).Exact!.Value.N;
                var n1 = ((Num)l.L).Exact!.Value.N;
                var n2 = ((Num)r.L).Exact!.Value.N;
                desc = b.Op == '+' ? "Add the numerators" : "Subtract the numerators";
                return new Bin('/', Num.Of(b.Op == '+' ? n1 + n2 : n1 - n2), Num.Of(den)); // reduced next if possible
            }
            case '*' when !x.IsInteger && !y.IsInteger:
                desc = "Multiply the numerators and the denominators";
                return new Bin('/', Num.Of(x.N * y.N), Num.Of(x.D * y.D));
            case '/' when !y.IsInteger || !x.IsInteger:
                if (y.IsZero) throw new MathError("Division by zero is undefined");
                desc = "Multiply by the reciprocal";
                return new Bin('*', Num.Of(x), Num.Of(Rational.One / y));
        }
        return null;
    }

    /// <summary>Performs the first operation whose operands are already numbers.</summary>
    private static Node? Reduce(Node n, ref string desc)
    {
        switch (n)
        {
            case Bin h when IsHeld(h):
                return null;
            case Bin b:
            {
                var l = Reduce(b.L, ref desc);
                if (l != null) return b with { L = l };
                var r = Reduce(b.R, ref desc);
                if (r != null) return b with { R = r };
                return IsVal(b.L) && IsVal(b.R) ? EvalBin(b, ref desc) : null;
            }
            case Neg g:
            {
                var a = Reduce(g.A, ref desc);
                if (a != null) return new Neg(a);
                if (!IsVal(g.A)) return null;
                var v = Val(g.A);
                return v.Exact is { } x ? Make(-x) : Num.Approx(-v.Value);
            }
            case Pow p:
            {
                var b = Reduce(p.B, ref desc);
                if (b != null) return p with { B = b };
                var e = Reduce(p.E, ref desc);
                if (e != null) return p with { E = e };
                return IsVal(p.B) && IsVal(p.E) ? EvalPow(Val(p.B), Val(p.E), ref desc) : null;
            }
            case Fn f:
            {
                var a = Reduce(f.A, ref desc);
                if (a != null) return f with { A = a };
                return IsVal(f.A) ? EvalFn(f.Name, Val(f.A), ref desc) : null;
            }
            default: return null;
        }
    }

    private static Node EvalBin(Bin b, ref string desc)
    {
        Num a = Val(b.L), c = Val(b.R);
        if (a.Exact is { } fx && c.Exact is { } fy && FractionStep(b, fx, fy, ref desc) is { } step)
            return step;
        bool frac = a.Exact is { IsInteger: false } || c.Exact is { IsInteger: false };
        string kind = frac ? "fractions" : "numbers";
        if (a.Exact is { } x && c.Exact is { } y)
        {
            Rational r;
            switch (b.Op)
            {
                case '+': r = x + y; desc = $"Add the {kind}"; break;
                case '-': r = x - y; desc = $"Subtract the {kind}"; break;
                case '*': r = x * y; desc = $"Multiply the {kind}"; break;
                default:
                    r = x / y;
                    desc = frac ? "Divide the fractions" : r.IsInteger || _decimals ? "Divide the numbers" : "Simplify the fraction";
                    break;
            }
            if (_decimals) desc = desc.Replace("fractions", "numbers");
            return Make(r);
        }
        if (b.Op == '/' && c.Value == 0) throw new MathError("Division by zero is undefined");
        desc = b.Op switch { '+' => "Add the numbers", '-' => "Subtract the numbers", '*' => "Multiply the numbers", _ => "Divide the numbers" };
        return Num.Approx(b.Op switch
        {
            '+' => a.Value + c.Value,
            '-' => a.Value - c.Value,
            '*' => a.Value * c.Value,
            _ => a.Value / c.Value
        });
    }

    private static Num EvalPow(Num b, Num e, ref string desc)
    {
        desc = "Calculate the power";
        if (b.Exact is { } x && e.Exact is { IsInteger: true } y && Rational.TryPow(x, y.N, out var r))
            return Make(r);
        double v = Math.Pow(b.Value, e.Value);
        if (double.IsNaN(v)) throw new MathError("The result is not a real number");
        return Num.Approx(v);
    }

    private static Num EvalFn(string name, Num a, ref string desc)
    {
        switch (name)
        {
            case "sqrt":
                desc = "Calculate the square root";
                if (a.IsNegative) throw new MathError("The square root of a negative number is not a real number");
                if (a.Exact is { } x && x.TrySqrt(out var s)) return Make(s);
                return Num.Approx(Math.Sqrt(a.Value));
            case "abs":
                desc = "Calculate the absolute value";
                return a.Exact is { } y ? Make(y.Abs()) : Num.Approx(Math.Abs(a.Value));
            default:
                desc = $"Calculate {name}";
                double v = Ast.Funcs[name](a.Value);
                if (!double.IsFinite(v)) throw new MathError($"{name} is undefined for this value");
                return Num.Approx(v);
        }
    }

    private static Answer ValueAnswer(Num r, Func<Node, Node>? wrap = null)
    {
        wrap ??= n => n;
        if (r.Exact is { } q)
        {
            if (q.IsInteger) return new Answer(wrap(Make(q)));
            if (_decimals && q.TryDecimal(out var dec))
                return new Answer(wrap(Num.Decimal(q, dec)), "= " + Ast.NumText(Num.Of(q)));
            string detail = q.TryDecimal(out var d) ? "= " + d : "≈ " + Ast.FormatDouble(q.ToDouble());
            return new Answer(wrap(Make(q)), detail);
        }
        if (!double.IsFinite(r.Value)) throw new MathError("The result is undefined");
        return new Answer(wrap(Num.Approx(r.Value)), null, "≈");
    }

    // ================= expressions with x =================

    private static Solution Simplify(Node node)
    {
        var p = Poly.From(node);
        Solution sol;
        if (p != null)
        {
            sol = new Solution { Kind = "Simplify", Problem = node };
            var s = p.ToNode();
            if (Ast.ToText(s) != Ast.ToText(node))
                sol.Add(new Step(p.Degree >= 2 ? "Expand and combine like terms" : "Combine like terms", s));
            else sol.Note = "This expression is already as simple as it gets.";
            sol.Answers.Add(new Answer(s));
        }
        else
        {
            sol = new Solution { Kind = "Graph", Problem = node };
            sol.Answers.Add(new Answer(new Eq(new Var("y"), node)));
            sol.Note = "This expression can't be simplified further — here is its graph.";
        }
        sol.Curves.Add(node);
        return sol;
    }

    // ================= equations =================

    private static Solution SolveEquation(Eq eq)
    {
        if (!Ast.ContainsX(eq.L) && !Ast.ContainsX(eq.R)) return Check(eq);

        var sol = new Solution { Kind = "Solve for x", Problem = eq };
        var lp = Poly.From(eq.L);
        var rp = Poly.From(eq.R);
        if (lp != null && rp != null)
        {
            int degree = (lp - rp).Degree;
            if (degree <= 0) Identity(sol, eq, lp, rp);
            else if (degree == 1) Linear(sol, eq, lp, rp);
            else if (degree == 2) Quadratic(sol, eq, lp, rp);
            else Numeric(sol, eq, lp, rp);
        }
        else Numeric(sol, eq, null, null);

        sol.Curves.Add(eq.L);
        sol.Curves.Add(eq.R);
        return sol;
    }

    private static Solution Check(Eq eq)
    {
        var sol = new Solution { Kind = "Check", Problem = eq };
        var (ls, lv) = Arithmetic(eq.L);
        var (rs, rv) = Arithmetic(eq.R);
        foreach (var s in ls) sol.Steps.Add(s with { Title = "Left side: " + s.Title.ToLowerInvariant() });
        foreach (var s in rs) sol.Steps.Add(s with { Title = "Right side: " + s.Title.ToLowerInvariant() });
        bool equal = lv.Exact is { } a && rv.Exact is { } b ? a == b : Math.Abs(lv.Value - rv.Value) < 1e-9;
        sol.Answers.Add(new Answer(new Eq(lv, rv, equal ? "=" : "≠")));
        sol.Note = equal ? "The statement is true." : "The statement is false.";
        return sol;
    }

    private static void SimplifyStep(Solution sol, Eq eq, Poly lp, Poly rp)
    {
        var n = new Eq(lp.ToNode(), rp.ToNode());
        if (Ast.ToText(n) != Ast.ToText(eq)) sol.Add(new Step("Simplify both sides", n));
    }

    private static void Identity(Solution sol, Eq eq, Poly lp, Poly rp)
    {
        SimplifyStep(sol, eq, lp, rp);
        var c = (lp - rp)[0];
        sol.Add(new Step("Move all terms to the left side", new Eq(Make(c), Zero),
            "The x terms cancel out."));
        if (c.IsZero)
        {
            sol.Answers.Add(new Answer(new Var("x ∈ ℝ")));
            sol.Note = "The equation is true for every real number x.";
        }
        else
        {
            sol.Answers.Add(new Answer(new Var("No solution")));
            sol.Note = "The two sides can never be equal.";
        }
    }

    private static void Linear(Solution sol, Eq eq, Poly lp, Poly rp)
    {
        SimplifyStep(sol, eq, lp, rp);
        if (lp[1].IsZero)
        {
            (lp, rp) = (rp, lp);
            sol.Add(new Step("Swap the sides", new Eq(lp.ToNode(), rp.ToNode())));
        }
        Rational l1 = lp[1], l0 = lp[0], r1 = rp[1], r0 = rp[0];
        Rational a = l1 - r1, b = r0 - l0;

        if (!r1.IsZero || !l0.IsZero)
        {
            Node left = Poly.MonoNode(l1, 1);
            if (!r1.IsZero) left = new Bin(r1.Sign > 0 ? '-' : '+', left, Poly.MonoNode(r1.Abs(), 1));
            Node right = Make(r0);
            if (!l0.IsZero)
                right = r0.IsZero ? Make(-l0) : new Bin(l0.Sign > 0 ? '-' : '+', Make(r0), Make(l0.Abs()));
            string what = !r1.IsZero && !l0.IsZero ? "Move the x terms to the left and the numbers to the right"
                        : !r1.IsZero ? "Move the x terms to the left side"
                        : "Move the number to the right side";
            var moved = new Eq(left, right);
            sol.Add(new Step(what, moved, "A term changes its sign when it moves to the other side."));
            var combined = new Eq(Poly.MonoNode(a, 1), Make(b));
            if (Ast.ToText(combined) != Ast.ToText(moved)) sol.Add(new Step("Combine like terms", combined));
        }

        var x = b / a;
        if (!a.IsOne)
        {
            if ((-a).IsOne)
                sol.Add(new Step("Multiply both sides by −1", new Eq(X, Make(x))));
            else if (!a.IsInteger)
                sol.Add(new Step($"Multiply both sides by {Ast.NumText(Make(Rational.One / a))}",
                    new Eq(X, Make(x)), "Multiplying by the reciprocal undoes the fraction in front of x."));
            else
            {
                var divided = new Eq(X, new Bin('/', Make(b), Make(a)));
                sol.Add(new Step($"Divide both sides by {Ast.NumText(Make(a))}", divided));
                var simple = new Eq(X, Make(x));
                if (Ast.ToText(simple) != Ast.ToText(divided))
                    sol.Add(new Step(x.IsInteger ? "Calculate the quotient" : "Simplify the fraction", simple));
            }
        }
        sol.Answers.Add(ValueAnswer(Make(x), n => new Eq(X, n)));
        sol.Roots.Add(x.ToDouble());
    }

    private static void Quadratic(Solution sol, Eq eq, Poly lp, Poly rp)
    {
        SimplifyStep(sol, eq, lp, rp);
        var p = lp - rp;
        bool pureSquare = p[1].IsZero && !p[0].IsZero; // ax² + c = 0 is solved with a square root instead
        if (!rp.IsZero && !pureSquare) sol.Add(new Step("Move all terms to the left side", new Eq(p.ToNode(), Zero)));

        var l = Poly.LcmOfDenominators(p);
        if (!l.IsOne)
        {
            p = p.Scale(l);
            sol.Add(new Step($"Multiply both sides by {l} to remove the fractions", new Eq(p.ToNode(), Zero)));
        }
        if (p[2].Sign < 0)
        {
            p = p.Scale(-1);
            sol.Add(new Step("Multiply both sides by −1", new Eq(p.ToNode(), Zero)));
        }
        BigInteger g = 0;
        foreach (var (_, c) in p.Terms) g = BigInteger.GreatestCommonDivisor(g, c.N);
        if (g > 1)
        {
            p = p.Scale(new Rational(1, g));
            sol.Add(new Step($"Divide both sides by {g}", new Eq(p.ToNode(), Zero)));
        }

        BigInteger A = p[2].N, B = p[1].N, C = p[0].N;
        if (C.IsZero) FactorOutX(sol, A, B);
        else if (B.IsZero) SquareRootMethod(sol, A, C);
        else QuadraticFormula(sol, A, B, C);
    }

    private static void FactorOutX(Solution sol, BigInteger a, BigInteger b)
    {
        var inner = Poly.Mono(a, 1) + Poly.Const(b);
        sol.Add(new Step("Factor out x", new Eq(new Bin('*', X, inner.ToNode(), Implicit: true), Zero)));
        sol.Add(new Step("Set each factor equal to zero",
            new Seq(new Node[] { new Eq(X, Zero), new Eq(inner.ToNode(), Zero) }, "or"),
            "A product is zero when one of its factors is zero."));
        var r = new Rational(-b, a);
        sol.Add(new Step("Solve both equations", new Seq(new Node[] { new Eq(X, Zero), new Eq(X, Make(r)) }, "or")));
        AddTwo(sol, Make(0), Make(r), 0, r.ToDouble());
    }

    private static void SquareRootMethod(Solution sol, BigInteger a, BigInteger c)
    {
        var q = new Rational(-c, a);
        sol.Add(new Step("Move the constant to the right side", new Eq(Poly.MonoNode(a, 2), Make(-c))));
        if (!a.IsOne)
            sol.Add(new Step($"Divide both sides by {a}", new Eq(Poly.MonoNode(1, 2), Make(q))));

        if (q.Sign < 0)
        {
            sol.Add(new Step("A square can't be negative, so there are no real solutions", null));
            sol.Answers.Add(new Answer(new Eq(X, new PlusMinus(SqrtOf(-q, imaginary: true))), "Complex solutions"));
            sol.Note = "No real solutions.";
            return;
        }
        var raw = new Eq(X, new PlusMinus(new Fn("sqrt", Make(q))));
        sol.Add(new Step("Take the square root of both sides", raw,
            "Remember both the positive and the negative root."));
        var s = SqrtOf(q);
        var simple = new Eq(X, new PlusMinus(s));
        if (Ast.ToText(simple) != Ast.ToText(raw)) sol.Add(new Step("Simplify the square root", simple));
        double v = Math.Sqrt(q.ToDouble());
        AddTwo(sol, Negate(s), s, -v, v);
    }

    private static void QuadraticFormula(Solution sol, BigInteger a, BigInteger b, BigInteger c)
    {
        Node Formula(Node A, Node B, Node C, bool numbers) => new Bin('/',
            new Bin('±', new Neg(B), new Fn("sqrt", new Bin('-', new Pow(B, Make(2)),
                new Bin('*', new Bin('*', Make(4), A, !numbers), C, !numbers)))),
            new Bin('*', Make(2), A, !numbers));

        sol.Add(new Step("Use the quadratic formula",
            new Eq(X, Formula(new Var("a"), new Var("b"), new Var("c"), false)),
            $"For ax² + bx + c = 0 here a = {Ast.IntText(a)}, b = {Ast.IntText(b)}, c = {Ast.IntText(c)}"));
        sol.Add(new Step("Substitute the values", new Eq(X, Formula(Make(a), Make(b), Make(c), true))));

        var D = b * b - 4 * a * c;
        sol.Add(new Step("Calculate the discriminant b² − 4ac",
            new Eq(new Bin('-', new Pow(Make(b), Make(2)), new Bin('*', new Bin('*', Make(4), Make(a)), Make(c))), Make(D))));

        var twoA = 2 * a;
        if (D.Sign < 0)
        {
            sol.Add(new Step("The discriminant is negative, so there are no real solutions", null,
                "The parabola never crosses the x-axis."));
            var (ki, mi) = SimplifySqrt(-D);
            sol.Answers.Add(new Answer(new Eq(X, QuadNode(-b, ki, mi, twoA, true, '±')), "Complex solutions"));
            sol.Note = "No real solutions.";
            return;
        }
        if (D.IsZero)
        {
            var r = new Rational(-b, twoA);
            sol.Add(new Step("The discriminant is 0, so there is exactly one solution",
                new Eq(X, new Bin('/', Make(-b), Make(twoA)))));
            sol.Answers.Add(ValueAnswer(Make(r), n => new Eq(X, n)));
            sol.Roots.Add(r.ToDouble());
            return;
        }

        sol.Add(new Step("Put the discriminant into the formula",
            new Eq(X, new Bin('/', new Bin('±', Make(-b), new Fn("sqrt", Make(D))), Make(twoA)))));
        var (k, m) = SimplifySqrt(D);
        double sq = Math.Sqrt((double)D);
        double x1 = (-(double)b - sq) / (double)twoA, x2 = (-(double)b + sq) / (double)twoA;

        if (m.IsOne)
        {
            sol.Add(new Step("Calculate the square root",
                new Eq(X, new Bin('/', new Bin('±', Make(-b), Make(k)), Make(twoA)))));
            Rational r1 = new(-b - k, twoA), r2 = new(-b + k, twoA);
            sol.Add(new Step("Split into two solutions", new Seq(new Node[]
            {
                new Eq(X, new Bin('/', new Bin('-', Make(-b), Make(k)), Make(twoA))),
                new Eq(X, new Bin('/', new Bin('+', Make(-b), Make(k)), Make(twoA))),
            }, "or")));
            AddTwo(sol, Make(r1), Make(r2), x1, x2);
            return;
        }
        if (!k.IsOne)
            sol.Add(new Step("Simplify the square root",
                new Eq(X, new Bin('/', new Bin('±', Make(-b), Surd(k, m)), Make(twoA)))));
        var reduced = new Eq(X, QuadNode(-b, k, m, twoA, false, '±'));
        if (Ast.ToText(reduced) != Ast.ToText(sol.Steps[^1].Math!))
            sol.Add(new Step("Reduce the fraction", reduced));
        AddTwo(sol, QuadNode(-b, k, m, twoA, false, '-'), QuadNode(-b, k, m, twoA, false, '+'), x1, x2);
    }

    private static void AddTwo(Solution sol, Node v1, Node v2, double d1, double d2)
    {
        if (d1 > d2) { (v1, v2) = (v2, v1); (d1, d2) = (d2, d1); }
        sol.Answers.Add(RootAnswer("x₁", v1, d1));
        sol.Answers.Add(RootAnswer("x₂", v2, d2));
        sol.Roots.Add(d1);
        sol.Roots.Add(d2);
    }

    private static Answer RootAnswer(string name, Node v, double approx)
    {
        if (v is Num num) return ValueAnswer(num, n => new Eq(new Var(name), n));
        return new Answer(new Eq(new Var(name), v), "≈ " + Ast.FormatDouble(approx));
    }

    // ---------- radicals ----------

    /// <summary>n = k²·m with m square-free (as far as trial division goes).</summary>
    private static (BigInteger k, BigInteger m) SimplifySqrt(BigInteger n)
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

    /// <summary>k·√m (optionally times i) as a node: 3, √5, 2√3, i√2 …</summary>
    private static Node Surd(BigInteger k, BigInteger m, bool imaginary = false)
    {
        var parts = new List<Node>();
        if (!k.IsOne || (m.IsOne && !imaginary)) parts.Add(Make(k));
        if (imaginary) parts.Add(new Var("i"));
        if (!m.IsOne) parts.Add(new Fn("sqrt", Make(m)));
        return parts.Aggregate((l, r) => new Bin('*', l, r, Implicit: true));
    }

    /// <summary>√q for a rational q ≥ 0, simplified: √(n/d) = √(n·d)/d.</summary>
    private static Node SqrtOf(Rational q, bool imaginary = false)
    {
        var (k, m) = SimplifySqrt(q.N * q.D);
        var d = q.D;
        var g = BigInteger.GreatestCommonDivisor(k, d);
        k /= g; d /= g;
        if (m.IsOne && !imaginary) return Make(new Rational(k, d));
        var s = Surd(k, m, imaginary);
        return d.IsOne ? s : new Bin('/', s, Make(d));
    }

    /// <summary>(p ± k√m) / q with common factors cancelled.</summary>
    private static Node QuadNode(BigInteger p, BigInteger k, BigInteger m, BigInteger q, bool imaginary, char sign)
    {
        var g = BigInteger.GreatestCommonDivisor(BigInteger.GreatestCommonDivisor(p, k), q);
        if (g > 1) { p /= g; k /= g; q /= g; }
        Node r = Surd(k, m, imaginary);
        Node num = p.IsZero
            ? sign switch { '±' => new PlusMinus(r), '-' => Negate(r), _ => r }
            : new Bin(sign, Make(p), r);
        return q.IsOne ? num : new Bin('/', num, Make(q));
    }

    private static Node Negate(Node n) => n is Num { Exact: { } r } ? Make(-r) : new Neg(n);

    // ---------- numeric ----------

    private static void Numeric(Solution sol, Eq eq, Poly? lp, Poly? rp)
    {
        Poly? p = null;
        if (lp != null && rp != null)
        {
            SimplifyStep(sol, eq, lp, rp);
            p = lp - rp;
            if (!rp.IsZero) sol.Add(new Step("Move all terms to the left side", new Eq(p.ToNode(), Zero)));
            sol.Add(new Step($"There is no simple formula for degree {p.Degree}, so the solutions are found numerically", null,
                "We look for the x values where the graph crosses zero."));
        }
        else
        {
            sol.Add(new Step("Solve numerically", null,
                "This kind of equation has no simple algebraic steps, so we find where the graphs of both sides intersect."));
        }

        var f = Ast.Compile(eq.L);
        var g = Ast.Compile(eq.R);
        var roots = FindRoots(x => f(x) - g(x), -100, 100);
        if (roots.Count == 0)
        {
            sol.Answers.Add(new Answer(new Var("No real solution")));
            sol.Note = "No solutions were found between −100 and 100.";
            return;
        }

        var shown = roots.OrderBy(Math.Abs).Take(6).OrderBy(v => v).ToList();
        if (roots.Count > shown.Count)
            sol.Note = $"{roots.Count} solutions between −100 and 100 — showing the {shown.Count} closest to 0.";
        int i = 1;
        foreach (var r in shown)
        {
            var name = new Var(shown.Count == 1 ? "x" : "x" + Subscript(i++));
            if (p != null && TryExact(p, r, out var q)) sol.Answers.Add(ValueAnswer(Make(q), n => new Eq(name, n)));
            else sol.Answers.Add(new Answer(new Eq(name, Num.Approx(r), "≈")));
            sol.Roots.Add(r);
        }
    }

    private static string Subscript(int i) => string.Concat(i.ToString().Select(c => "₀₁₂₃₄₅₆₇₈₉"[c - '0']));

    private static double SafeEval(Func<double, double> h, double x)
    {
        try { return h(x); } catch { return double.NaN; }
    }

    private static List<double> FindRoots(Func<double, double> h, double lo, double hi)
    {
        const int n = 40000;
        var roots = new List<double>();
        void Add(double r)
        {
            if (Math.Abs(r - Math.Round(r)) < 1e-9) r = Math.Round(r);
            if (roots.Count == 0 || Math.Abs(roots[^1] - r) > 1e-7) roots.Add(r);
        }

        double step = (hi - lo) / n;
        double px = lo, py = SafeEval(h, px);
        for (int i = 1; i <= n; i++)
        {
            double x = lo + i * step, y = SafeEval(h, x);
            if (double.IsFinite(py) && double.IsFinite(y))
            {
                if (py == 0) Add(px);
                else if (y != 0 && Math.Sign(py) != Math.Sign(y))
                {
                    double a = px, b = x, fa = py;
                    for (int k = 0; k < 100; k++)
                    {
                        double m = (a + b) / 2, fm = SafeEval(h, m);
                        if (!double.IsFinite(fm)) break;
                        if (Math.Sign(fm) == Math.Sign(fa)) { a = m; fa = fm; } else b = m;
                    }
                    double root = (a + b) / 2;
                    // Ignore sign changes caused by asymptotes (e.g. tan x).
                    if (Math.Abs(SafeEval(h, root)) < 1e-6) Add(root);
                }
                else if (Math.Abs(y) < 1e-12) Add(x);
            }
            px = x; py = y;
        }
        return roots;
    }

    /// <summary>Tries small fractions near <paramref name="r"/> to see if one is an exact root.</summary>
    private static bool TryExact(Poly p, double r, out Rational q)
    {
        q = default;
        double x = r;
        BigInteger h0 = 0, h1 = 1, k0 = 1, k1 = 0;
        for (int i = 0; i < 20; i++)
        {
            double a = Math.Floor(x);
            var ai = new BigInteger(a);
            var h2 = ai * h1 + h0;
            var k2 = ai * k1 + k0;
            if (k2 > 10000) break;
            var cand = new Rational(h2, k2);
            if (p.Eval(cand).IsZero) { q = cand; return true; }
            (h0, h1, k0, k1) = (h1, h2, k1, k2);
            double frac = x - a;
            if (frac < 1e-12) break;
            x = 1 / frac;
        }
        return false;
    }
}
