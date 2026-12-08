using System;
using System.Collections.Generic;
// Registered BigInteger exception: exact seam-gap stop point; Int256 cannot prove the 2^-59 bound.
using System.Numerics;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Walls;

/// <summary>
/// 接缝间隙的打印终点。从接缝沿走向前进 L − g，等价于从接缝沿反方向后退弧长 g。边长 ℓ_j = √n_j（n_j 为整数平方长度）。参与计算的 n_j 全为完全平方数时全部按有理数精确计算；
/// 否则所求量为无理数，不可能恰好落在比较边界或取整中点上，用 <see cref="BigInteger"/> 定点区间逐步加倍精度直到判定（64 → 4096 位）。
/// <see cref="BigInteger"/> 是登记的例外（Int256 cannot prove the 2^-59 bound）。4096 位仍未分出时以确定的内部错误 <c>E-INTERNAL</c> 结束。
/// </summary>
public static class SeamGap
{
    private const int StartBits = 64;
    private const int MaxBits = 4096;

    public static int PrintEnd(ReadOnlySpan<Point2> ring, int seamIndex, long g, out Point2 end)
    {
        int n = ring.Length;
        ArgumentOutOfRangeException.ThrowIfLessThan(n, 2, nameof(ring));
        ArgumentOutOfRangeException.ThrowIfNegative(seamIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(seamIndex, n);
        ArgumentOutOfRangeException.ThrowIfNegative(g);
        end = ring[seamIndex];
        if (g == 0)
        {
            return -1;
        }

        var all = new UInt128[n];
        for (int i = 0; i < n; i++)
        {
            all[i] = SquaredLength(ring[i], ring[i + 1 == n ? 0 : i + 1]);
        }

        if (CompareSqrtSum(all, (BigInteger)g * 2) <= 0)
        {
            return -1;
        }

        // 反方向第 j 条边 e_j = (v_{s−j}, v_{s−j+1})；找 m：Σ_{j<m} ℓ_j < g ≤ Σ_{j≤m} ℓ_j。L > 2g 保证 m < n。
        var prefix = new List<UInt128>();
        int m = 0;
        while (true)
        {
            m++;
            if (m > n)
            {
                throw Internal("seam gap walk passed the whole ring although L > 2g (S-WAL-000 3.8.5); internal defect");
            }

            Point2 a = ring[Mod(seamIndex - m, n)];
            Point2 b = ring[Mod(seamIndex - m + 1, n)];
            prefix.Add(SquaredLength(a, b));
            if (CompareSqrtSum(prefix.ToArray(), g) >= 0)
            {
                break;
            }
        }

        int endIndex = Mod(seamIndex - m, n);
        Point2 va = ring[endIndex];           // v_{s−m}
        Point2 vb = ring[Mod(seamIndex - m + 1, n)]; // v_{s−m+1}
        UInt128[] before = prefix.GetRange(0, m - 1).ToArray();
        UInt128 nm = prefix[m - 1];
        long x = Coordinate(vb.X, va.X - vb.X, before, nm, g);
        long y = Coordinate(vb.Y, va.Y - vb.Y, before, nm, g);
        end = new Point2(x, y);
        return endIndex;
    }

    private static int Mod(int a, int n)
    {
        int r = a % n;
        return r < 0 ? r + n : r;
    }

    private static UInt128 SquaredLength(Point2 a, Point2 b)
    {
        Int128 dx = (Int128)b.X - a.X;
        Int128 dy = (Int128)b.Y - a.Y;
        return (UInt128)((dx * dx) + (dy * dy));
    }

    /// <summary>sign(Σ √n_j − target)。和中含非完全平方项时结果为无理数，不会为 0。</summary>
    internal static int CompareSqrtSum(UInt128[] squares, BigInteger target)
    {
        // 双精度预筛：每项 (double)s 与 Math.Sqrt 各引入 ≤ 2^-53 的相对误差，m 次加法各 ≤ 2^-53，target 转换 ≤ 2^-53；
        // 总误差 ≤ (m + 3)·2^-52·(Σ + |target|)。差值超出放宽到 (m + 4)·2^-48 的界时符号已确定，与下面的精确判定相同。
        double sd = 0;
        foreach (UInt128 s in squares)
        {
            sd += Math.Sqrt((double)s);
        }

        double td = (double)target;
        double tol = (squares.Length + 4) * 3.552713678800501E-15 * (sd + Math.Abs(td));
        if (sd - td > tol)
        {
            return 1;
        }

        if (td - sd > tol)
        {
            return -1;
        }

        BigInteger exact = BigInteger.Zero;
        bool allSquares = true;
        foreach (UInt128 s in squares)
        {
            BigInteger r = ISqrt(s);
            if (r * r != (BigInteger)s)
            {
                allSquares = false;
                break;
            }

            exact += r;
        }

        if (allSquares)
        {
            return exact.CompareTo(target);
        }

        for (int p = StartBits; p <= MaxBits; p *= 2)
        {
            Interval sum = SumInterval(squares, p);
            BigInteger t = target << p;
            if (t <= sum.Lo)
            {
                return 1; // 真值严格大于 Lo（含无理项）
            }

            if (t >= sum.Hi)
            {
                return -1;
            }
        }

        throw Internal("seam gap comparison (sum of edge lengths vs. gap) not resolved within 4096 bits of fixed-point precision; "
            + "the sum is irrational so it cannot equal the bound, but it lies closer than 2^-4096 nm (D-WAL-001 v0.3a 2.11)");
    }

    private static long Coordinate(long b, long d, UInt128[] before, UInt128 nm, long g)
    {
        if (d == 0)
        {
            return b;
        }

        bool allSquares = IsSquare(nm, out BigInteger lm);
        BigInteger sExact = BigInteger.Zero;
        foreach (UInt128 s in before)
        {
            if (!IsSquare(s, out BigInteger r))
            {
                allSquares = false;
                break;
            }

            sExact += r;
        }

        if (allSquares)
        {
            // 有理数：b + (g − S)·d / lm，floor(x + 1/2)。
            BigInteger num = ((BigInteger)b * lm) + (((BigInteger)g - sExact) * d);
            return (long)FloorDiv((2 * num) + lm, 2 * lm);
        }

        for (int p = StartBits; p <= MaxBits; p *= 2)
        {
            Interval s = SumInterval(before, p);
            Interval l = SumInterval([nm], p);
            BigInteger gp = (BigInteger)g << p;
            BigInteger numLo = BigInteger.Max(gp - s.Hi, BigInteger.Zero); // (g − S)·2^p 的下界；真值 > 0
            BigInteger numHi = gp - s.Lo;
            BigInteger absD = BigInteger.Abs(d);

            // q = (g − S)·|d|/ℓ·2^p ∈ [numLo·|d|·2^p / l.Hi, numHi·|d|·2^p / l.Lo]
            BigInteger qLo = FloorDiv((numLo * absD) << p, l.Hi);
            BigInteger qHi = CeilDiv((numHi * absD) << p, l.Lo);
            BigInteger bp = (BigInteger)b << p;
            BigInteger xLo = d > 0 ? bp + qLo : bp - qHi;
            BigInteger xHi = d > 0 ? bp + qHi : bp - qLo;
            BigInteger half = BigInteger.One << (p - 1);
            BigInteger one = BigInteger.One << p;
            BigInteger rLo = FloorDiv(xLo + half, one);
            BigInteger rHi = FloorDiv(xHi + half, one);
            if (rLo == rHi)
            {
                return (long)rLo;
            }
        }

        throw Internal("seam gap stop-point rounding not resolved within 4096 bits of fixed-point precision; "
            + "the coordinate is irrational so it cannot be a rounding midpoint, but it lies closer than 2^-4096 nm to one (D-WAL-001 v0.3a 2.11)");
    }

    private readonly record struct Interval(BigInteger Lo, BigInteger Hi);

    /// <summary>Σ √n_j · 2^p 的区间：完全平方项精确，其余项取 [floor, floor + 1]。</summary>
    private static Interval SumInterval(UInt128[] squares, int p)
    {
        BigInteger lo = BigInteger.Zero;
        int inexact = 0;
        foreach (UInt128 s in squares)
        {
            if (IsSquare(s, out BigInteger r))
            {
                lo += r << p;
            }
            else
            {
                lo += ISqrt((BigInteger)s << (2 * p));
                inexact++;
            }
        }

        return new Interval(lo, lo + inexact);
    }

    private static bool IsSquare(UInt128 s, out BigInteger root)
    {
        UInt128 r = ISqrt128(s); // r < 2^64，r² 不溢出
        root = r;
        return r * r == s;
    }

    private static BigInteger ISqrt(UInt128 v) => ISqrt128(v);

    /// <summary>
    /// floor(√v)，v &lt; 2^128：与 <see cref="ISqrt(BigInteger)"/> 同一牛顿迭代（起点 ≥ √v，y ≥ x 时停），只是在 UInt128 内进行、不分配。
    /// 起点取双精度估计 + 2^16：双精度相对误差约 2^-52，√v &lt; 2^64，估计的绝对误差不超过约 2^12，故起点 ≥ √v；根唯一，结果与原式相同。
    /// </summary>
    private static UInt128 ISqrt128(UInt128 v)
    {
        if (v < 2)
        {
            return v;
        }

        double est = Math.Sqrt((double)v);
        UInt128 x = est >= 18446744073709551616.0 ? (UInt128)1 << 64 : (UInt128)(ulong)est + 65536;
        while (true)
        {
            UInt128 y = (x + (v / x)) >> 1;
            if (y >= x)
            {
                return x;
            }

            x = y;
        }
    }

    /// <summary>floor(√v)，v ≥ 0（牛顿迭代，精确整数）。</summary>
    internal static BigInteger ISqrt(BigInteger v)
    {
        if (v.Sign < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(v));
        }

        if (v < 2)
        {
            return v;
        }

        int bits = (int)v.GetBitLength();
        BigInteger x = BigInteger.One << ((bits + 1) / 2); // ≥ √v
        while (true)
        {
            BigInteger y = (x + (v / x)) >> 1;
            if (y >= x)
            {
                return x;
            }

            x = y;
        }
    }

    private static BigInteger FloorDiv(BigInteger num, BigInteger den)
    {
        BigInteger q = BigInteger.DivRem(num, den, out BigInteger r);
        return r.Sign != 0 && (r.Sign < 0) != (den.Sign < 0) ? q - 1 : q;
    }

    private static BigInteger CeilDiv(BigInteger num, BigInteger den) => -FloorDiv(-num, den);

    private static PipelineFailureException Internal(string message) =>
        new(message);
}
