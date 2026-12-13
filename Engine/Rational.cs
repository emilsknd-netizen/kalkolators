using System.Globalization;
using System.Numerics;

namespace Kalkolators.Engine;

/// <summary>A math problem that has no valid answer (division by zero, √ of a negative, …).</summary>
public sealed class MathError(string message) : Exception(message);

/// <summary>Exact fraction N/D with arbitrary-size integers, always reduced, D &gt; 0.</summary>
public readonly struct Rational : IEquatable<Rational>, IComparable<Rational>
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly BigInteger _n, _d;

    public BigInteger N => _n;
    public BigInteger D => _d.IsZero ? BigInteger.One : _d;

    public Rational(BigInteger n, BigInteger d)
    {
        if (d.IsZero) throw new MathError("Division by zero is undefined");
        if (d.Sign < 0) { n = -n; d = -d; }
        var g = BigInteger.GreatestCommonDivisor(n, d);
        if (g > BigInteger.One) { n /= g; d /= g; }
        if (n.IsZero) d = BigInteger.One;
        _n = n; _d = d;
    }

    public static readonly Rational Zero = new(0, 1);
    public static readonly Rational One = new(1, 1);

    public static implicit operator Rational(int v) => new(v, 1);
    public static implicit operator Rational(long v) => new(v, 1);
    public static implicit operator Rational(BigInteger v) => new(v, 1);

    public bool IsZero => _n.IsZero;
    public bool IsOne => _n.IsOne && D.IsOne;
    public bool IsInteger => D.IsOne;
    public int Sign => _n.Sign;
    public long Bits => (long)(BigInteger.Abs(_n).GetBitLength() + D.GetBitLength());

    public static Rational operator +(Rational a, Rational b) => new(a.N * b.D + b.N * a.D, a.D * b.D);
    public static Rational operator -(Rational a, Rational b) => new(a.N * b.D - b.N * a.D, a.D * b.D);
    public static Rational operator *(Rational a, Rational b) => new(a.N * b.N, a.D * b.D);
    public static Rational operator /(Rational a, Rational b) => new(a.N * b.D, a.D * b.N);
    public static Rational operator -(Rational a) => new(-a.N, a.D);
    public static bool operator ==(Rational a, Rational b) => a.Equals(b);
    public static bool operator !=(Rational a, Rational b) => !a.Equals(b);
    public static bool operator <(Rational a, Rational b) => a.CompareTo(b) < 0;
    public static bool operator >(Rational a, Rational b) => a.CompareTo(b) > 0;

    public Rational Abs() => new(BigInteger.Abs(N), D);

    public double ToDouble()
    {
        double n = (double)N, d = (double)D;
        if (double.IsFinite(n) && double.IsFinite(d)) return n / d;
        return N.Sign * Math.Exp(BigInteger.Log(BigInteger.Abs(N)) - BigInteger.Log(D));
    }

    /// <summary>Exact integer power; false when the result would be unreasonably large.</summary>
    public static bool TryPow(Rational b, BigInteger e, out Rational r)
    {
        r = default;
        if (BigInteger.Abs(e) > 10000) return false;
        int k = (int)e;
        if (b.IsZero && k < 0) throw new MathError("Division by zero is undefined");
        if (b.Bits * Math.Abs(k) > 20000) return false;
        var n = BigInteger.Pow(b.N, Math.Abs(k));
        var d = BigInteger.Pow(b.D, Math.Abs(k));
        r = k >= 0 ? new Rational(n, d) : new Rational(d, n);
        return true;
    }

    public bool TrySqrt(out Rational r)
    {
        r = default;
        if (Sign < 0) return false;
        var a = ISqrt(N);
        var b = ISqrt(D);
        if (a * a != N || b * b != D) return false;
        r = new Rational(a, b);
        return true;
    }

    public static BigInteger ISqrt(BigInteger n)
    {
        if (n.Sign <= 0) return BigInteger.Zero;
        if (n < 4) return BigInteger.One;
        var x = BigInteger.One << (int)((n.GetBitLength() + 1) / 2);
        while (true)
        {
            var y = (x + n / x) >> 1;
            if (y >= x) return x;
            x = y;
        }
    }

    public static BigInteger Lcm(BigInteger a, BigInteger b) =>
        a.IsZero || b.IsZero ? BigInteger.Zero : BigInteger.Abs(a / BigInteger.GreatestCommonDivisor(a, b) * b);

    /// <summary>Parses "12", "0.25", ".5" exactly.</summary>
    public static Rational ParseDecimal(string s)
    {
        int dot = s.IndexOf('.');
        if (dot < 0) return new Rational(BigInteger.Parse(s, Inv), 1);
        string ip = s[..dot], fp = s[(dot + 1)..];
        if (ip.Length == 0) ip = "0";
        return new Rational(BigInteger.Parse(ip + fp, Inv), BigInteger.Pow(10, fp.Length));
    }

    /// <summary>The exact decimal form if it terminates within <paramref name="maxDigits"/> digits (e.g. 3/4 → 0.75).</summary>
    public bool TryDecimal(out string s, int maxDigits = 12)
    {
        s = "";
        var d = D;
        int twos = 0, fives = 0;
        while (d % 2 == 0) { d /= 2; twos++; }
        while (d % 5 == 0) { d /= 5; fives++; }
        if (!d.IsOne) return false;
        int k = Math.Max(twos, fives);
        if (k > maxDigits) return false;
        var scaled = BigInteger.Abs(N) * BigInteger.Pow(10, k) / D;
        string t = scaled.ToString(Inv).PadLeft(k + 1, '0');
        s = (Sign < 0 ? "−" : "") + (k == 0 ? t : t[..^k] + "." + t[^k..]);
        return true;
    }

    public bool Equals(Rational o) => N == o.N && D == o.D;
    public override bool Equals(object? obj) => obj is Rational r && Equals(r);
    public override int GetHashCode() => HashCode.Combine(N, D);
    public int CompareTo(Rational o) => (N * o.D).CompareTo(o.N * D);
    public override string ToString() => IsInteger ? N.ToString(Inv) : $"{N}/{D}";
}
