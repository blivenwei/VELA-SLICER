using System;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 精确有理数 Num / Den（Den &gt; 0，不要求约分）。P6 中只用于线位置 λ̂ 与 Int128 整数的比较：
/// |Num| &lt; 2^123、Den &lt; 2^26、被比较的 λ̂ &lt; 2^97（位宽见 <see cref="Exact"/>），Num − v·Den 不溢出 Int128。
/// </summary>
internal readonly record struct Rational(Int128 Num, Int128 Den)
{
    public static Rational Integer(Int128 v) => new(v, Int128.One);

    public int CompareTo(Int128 v) => (Num - (v * Den)).CompareTo(Int128.Zero);
}

/// <summary>
/// P6 的精确整数工具（不用 BigInteger，宽积经 <see cref="Int256"/>）。
/// <para>位宽前提（入口检查，<see cref="CoordinateLimit"/>、<see cref="FillDirection"/>）：坐标 |x|, |y| &lt; 2^31；
/// 方向分量 |A_x|, |A_y| &lt; 2^64、λ̂ 单位比例 K = 2^−E ≤ 2^64；于是 λ̂ = A·p &lt; 2^96，边的 Δλ̂ &lt; 2^97；
/// 实心线数 n ≤ 2^24（分母 D = 2n &lt; 2^26），线位置分子 N &lt; 2^123。</para>
/// </summary>
internal static class Exact
{
    /// <summary>坐标绝对值上界（不含）2^31 nm（约 2.1 m）。</summary>
    public const long CoordinateLimit = 1L << 31;

    /// <summary>实心线数上界（位宽前提）。</summary>
    public const int MaxSolidLines = 1 << 24;

    /// <summary>有限 binary64 d = m·2^e（m 为奇数或 0，|m| &lt; 2^53；0 时 e = 0）。</summary>
    public static void Decompose(double d, out long m, out int e)
    {
        if (!double.IsFinite(d))
        {
            throw new ArgumentOutOfRangeException(nameof(d), "value must be finite");
        }

        long bits = BitConverter.DoubleToInt64Bits(d);
        bool negative = bits < 0;
        int exponent = (int)((bits >> 52) & 0x7FF);
        long mantissa = bits & 0xFFFFFFFFFFFFFL;
        if (exponent == 0)
        {
            exponent = 1;
        }
        else
        {
            mantissa |= 1L << 52;
        }

        if (mantissa == 0)
        {
            m = 0;
            e = 0;
            return;
        }

        e = exponent - 1075;
        while ((mantissa & 1) == 0)
        {
            mantissa >>= 1;
            e++;
        }

        m = negative ? -mantissa : mantissa;
    }

    /// <summary>
    /// r(p·w / divisor)，p 为 binary64（p = m·2^e），精确值一次 <see cref="Rounding.HalfUp"/>。
    /// 位宽：|m| &lt; 2^53、|w| &lt; 2^31、divisor ≤ 2^8；e ≥ 0 时要求 e ≤ 40（积 &lt; 2^124），
    /// e &lt; 0 时 −e ≥ 100 的值绝对值 &lt; 2^−8，结果为 0；否则分母 divisor·2^−e &lt; 2^108。
    /// </summary>
    public static long ScaleDouble(double p, long w, long divisor)
    {
        Decompose(p, out long m, out int e);
        Int128 num = (Int128)m * w;
        if (num == 0)
        {
            return 0;
        }

        if (e >= 0)
        {
            if (e > 40)
            {
                throw new OverflowException("percentage too large");
            }

            return checked((long)Rounding.HalfUp(num << e, divisor));
        }

        if (-e >= 100)
        {
            return 0;
        }

        return checked((long)Rounding.HalfUp(num, (Int128)divisor << -e));
    }

    /// <summary>二倍有向面积（精确；坐标 &lt; 2^62 时每项 &lt; 2^125）。</summary>
    public static Int128 Area2(ReadOnlySpan<Point2> ring)
    {
        Int128 sum = Int128.Zero;
        int n = ring.Length;
        for (int i = 0; i < n; i++)
        {
            Point2 a = ring[i];
            Point2 b = ring[i + 1 == n ? 0 : i + 1];
            sum += Math.BigMul(a.X, b.Y) - Math.BigMul(b.X, a.Y);
        }

        return sum;
    }

    /// <summary>规范集合的二倍面积（外轮廓逆时针为正、孔为负）。</summary>
    public static Int128 Area2(PolygonSet set)
    {
        Int128 sum = Int128.Zero;
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            sum += Area2(p.Outer);
            for (int h = 0; h < p.HoleCount; h++)
            {
                sum += Area2(p.Hole(h));
            }
        }

        return sum;
    }

    /// <summary>距离 D（S-GEO-005）：欧氏距离取最近整数 nm。</summary>
    public static long Distance(Point2 a, Point2 b) => (long)IntegerSqrt.RoundSqrt((UInt128)DistanceSquared(a, b));

    public static Int128 DistanceSquared(Point2 a, Point2 b)
    {
        Int128 dx = (Int128)a.X - b.X;
        Int128 dy = (Int128)a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    /// <summary>向 −∞ 的整除，den &gt; 0。</summary>
    public static Int128 FloorDiv(Int128 num, Int128 den) => Rounding.FloorDiv(num, den);

    /// <summary>向 +∞ 的整除，den &gt; 0。</summary>
    public static Int128 CeilDiv(Int128 num, Int128 den) => -Rounding.FloorDiv(-num, den);

    /// <summary>两个线位置的比较（Num·Den′ 对 Num′·Den，经 Int256）。</summary>
    public static int Compare(in Rational a, in Rational b) => Int256.CompareProducts(a.Num, b.Den, b.Num, a.Den);

    /// <summary>坐标在位宽前提内（|x|, |y| &lt; 2^31）。</summary>
    public static bool InDomain(Point2 p) =>
        p.X > -CoordinateLimit && p.X < CoordinateLimit && p.Y > -CoordinateLimit && p.Y < CoordinateLimit;
}
