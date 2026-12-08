using System;
using System.Numerics;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

/// <summary>
/// 圆事件计算用的实数抽象：同一段泛型代码先以双精度（<see cref="VDouble"/>）求，
/// 判定落在误差带内时再以双双精度（<see cref="VDoubleDouble"/>，约 106 位尾数）重算。
/// </summary>
internal interface IVoronoiReal<T>
    where T : struct, IVoronoiReal<T>
{
    /// <summary>单位舍入误差（相对误差界的基本单位）。</summary>
    public static abstract double UnitError { get; }

    public static abstract T FromLong(long value);

    public static abstract T FromDouble(double value);

    public static abstract T operator +(T a, T b);

    public static abstract T operator -(T a, T b);

    public static abstract T operator *(T a, T b);

    public static abstract T operator /(T a, T b);

    public static abstract T operator -(T a);

    public static abstract T Sqrt(T a);

    /// <summary>最接近的双精度值。</summary>
    public static abstract double Hi(T a);

    /// <summary>余项（双精度实现恒为 0）。</summary>
    public static abstract double Lo(T a);
}

/// <summary>双精度包装。</summary>
internal readonly struct VDouble : IVoronoiReal<VDouble>
{
    private readonly double v;

    private VDouble(double value) => v = value;

    public static double UnitError => 1.1102230246251565e-16;

    public static VDouble FromLong(long value) => new(value);

    public static VDouble FromDouble(double value) => new(value);

    public static VDouble operator +(VDouble a, VDouble b) => new(a.v + b.v);

    public static VDouble operator -(VDouble a, VDouble b) => new(a.v - b.v);

    public static VDouble operator *(VDouble a, VDouble b) => new(a.v * b.v);

    public static VDouble operator /(VDouble a, VDouble b) => new(a.v / b.v);

    public static VDouble operator -(VDouble a) => new(-a.v);

    public static VDouble Sqrt(VDouble a) => new(a.v > 0 ? Math.Sqrt(a.v) : 0.0);

    public static double Hi(VDouble a) => a.v;

    public static double Lo(VDouble a) => 0.0;
}

/// <summary>双双精度（hi + lo，非重叠），四则运算与开方误差约 2^-104 相对。</summary>
internal readonly struct VDoubleDouble : IVoronoiReal<VDoubleDouble>
{
    private readonly double hi;
    private readonly double lo;

    private VDoubleDouble(double h, double l)
    {
        hi = h;
        lo = l;
    }

    public static double UnitError => 4.0e-31;

    public static VDoubleDouble FromLong(long value)
    {
        double h = value;
        double l = (double)(value - (long)h);
        return Normalize(h, l);
    }

    public static VDoubleDouble FromDouble(double value) => new(value, 0.0);

    public static VDoubleDouble operator +(VDoubleDouble a, VDoubleDouble b)
    {
        double s = TwoSum(a.hi, b.hi, out double e);
        double t = TwoSum(a.lo, b.lo, out double f);
        e += t;
        s = QuickTwoSum(s, e, out e);
        e += f;
        s = QuickTwoSum(s, e, out e);
        return new VDoubleDouble(s, e);
    }

    public static VDoubleDouble operator -(VDoubleDouble a) => new(-a.hi, -a.lo);

    public static VDoubleDouble operator -(VDoubleDouble a, VDoubleDouble b) => a + (-b);

    public static VDoubleDouble operator *(VDoubleDouble a, VDoubleDouble b)
    {
        double p = a.hi * b.hi;
        double e = Math.FusedMultiplyAdd(a.hi, b.hi, -p);
        e += (a.hi * b.lo) + (a.lo * b.hi);
        p = QuickTwoSum(p, e, out e);
        return new VDoubleDouble(p, e);
    }

    public static VDoubleDouble operator /(VDoubleDouble a, VDoubleDouble b)
    {
        double q1 = a.hi / b.hi;
        VDoubleDouble r = a - (b * FromDouble(q1));
        double q2 = r.hi / b.hi;
        r -= b * FromDouble(q2);
        double q3 = r.hi / b.hi;
        double s = QuickTwoSum(q1, q2, out double e);
        return new VDoubleDouble(s, e) + FromDouble(q3);
    }

    public static VDoubleDouble Sqrt(VDoubleDouble a)
    {
        if (a.hi <= 0)
        {
            return default;
        }

        double s = Math.Sqrt(a.hi);
        VDoubleDouble sd = FromDouble(s);
        VDoubleDouble r = a - (sd * sd);
        double corr = r.hi / (2.0 * s);
        double h = QuickTwoSum(s, corr, out double l);
        return new VDoubleDouble(h, l);
    }

    public static double Hi(VDoubleDouble a) => a.hi;

    public static double Lo(VDoubleDouble a) => a.lo;

    private static VDoubleDouble Normalize(double h, double l)
    {
        double s = QuickTwoSum(h, l, out double e);
        return new VDoubleDouble(s, e);
    }

    private static double TwoSum(double a, double b, out double err)
    {
        double s = a + b;
        double bb = s - a;
        err = (a - (s - bb)) + (b - bb);
        return s;
    }

    private static double QuickTwoSum(double a, double b, out double err)
    {
        double s = a + b;
        err = b - (s - a);
        return s;
    }
}

/// <summary>
/// 精确符号判定：Σ cᵢ·√sᵢ（cᵢ、sᵢ 为整数，sᵢ ≥ 0，项数 ≤ 4）的符号。
/// 先以双精度加误差界过滤，不确定时用 BigInteger 反复平方精确判定。
/// </summary>
internal static class VoronoiExact
{
    private const double U = 1.1102230246251565e-16;

    /// <summary>双精度过滤：值超出误差界返回 ±1，否则返回 0（不确定）。<paramref name="magnitude"/> 为各项绝对值之和。</summary>
    public static int Filter(double value, double magnitude, double factor = 32.0)
    {
        double err = magnitude * factor * U;
        if (value > err)
        {
            return 1;
        }

        return value < -err ? -1 : 0;
    }

    /// <summary>sign(c0·√s0 + c1·√s1)。</summary>
    public static int Sign2(BigInteger c0, BigInteger s0, BigInteger c1, BigInteger s1)
    {
        double t0 = (double)c0 * Math.Sqrt((double)s0);
        double t1 = (double)c1 * Math.Sqrt((double)s1);
        int f = Filter(t0 + t1, Math.Abs(t0) + Math.Abs(t1));
        if (f != 0)
        {
            return f;
        }

        return Exact([c0, c1], [s0, s1]);
    }

    /// <summary>sign(Σ cᵢ·√sᵢ)，带双精度过滤。</summary>
    public static int SignSum(BigInteger[] c, BigInteger[] s)
    {
        double sum = 0;
        double mag = 0;
        for (int i = 0; i < c.Length; i++)
        {
            double t = (double)c[i] * Math.Sqrt((double)s[i]);
            sum += t;
            mag += Math.Abs(t);
        }

        int f = Filter(sum, mag, 64.0);
        return f != 0 ? f : Exact(c, s);
    }

    /// <summary>精确符号（不经过滤）。</summary>
    public static int Exact(BigInteger[] cIn, BigInteger[] sIn)
    {
        int n = 0;
        var c = new BigInteger[cIn.Length];
        var s = new BigInteger[cIn.Length];
        for (int i = 0; i < cIn.Length; i++)
        {
            if (cIn[i].IsZero || sIn[i].IsZero)
            {
                continue;
            }

            if (sIn[i].Sign < 0)
            {
                throw new InvalidOperationException("negative radicand");
            }

            c[n] = cIn[i];
            s[n] = sIn[i];
            n++;
        }

        if (n == 0)
        {
            return 0;
        }

        if (n == 1)
        {
            return c[0].Sign;
        }

        if (n == 2)
        {
            int a = c[0].Sign;
            int b = c[1].Sign;
            if (a == b)
            {
                return a;
            }

            BigInteger d = (c[0] * c[0] * s[0]) - (c[1] * c[1] * s[1]);
            return a * d.Sign;
        }

        int k = n / 2;
        int sp = Exact(c[..k], s[..k]);
        int sq = Exact(c[k..n], s[k..n]);
        if (sp == 0)
        {
            return sq;
        }

        if (sq == 0 || sp == sq)
        {
            return sp;
        }

        // sign(P + Q) = sign(P)·sign(P² − Q²)。
        var tc = new System.Collections.Generic.List<BigInteger>();
        var ts = new System.Collections.Generic.List<BigInteger>();
        BigInteger constant = BigInteger.Zero;
        for (int i = 0; i < n; i++)
        {
            BigInteger sq2 = c[i] * c[i] * s[i];
            constant += i < k ? sq2 : -sq2;
        }

        tc.Add(constant);
        ts.Add(BigInteger.One);
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                bool inP = j < k;
                bool inQ = i >= k;
                if (!inP && !inQ)
                {
                    continue;
                }

                BigInteger coef = 2 * c[i] * c[j];
                tc.Add(inP ? coef : -coef);
                ts.Add(s[i] * s[j]);
            }
        }

        return sp * Exact([.. tc], [.. ts]);
    }
}
