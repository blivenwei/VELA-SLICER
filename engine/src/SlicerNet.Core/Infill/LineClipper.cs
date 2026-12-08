using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Infill;

/// <summary>端点在裁剪区域边界上的来源：环序号、边序号与边参数 τ = TauNum / TauDen ∈ [0, 1)（τ = 1 归入下一条边的 0）。TauDen &gt; 0；|TauNum|, TauDen &lt; 2^124（见 <see
/// cref="LineClipper"/>）。</summary>
internal readonly record struct RingPos(int Ring, int Edge, Int128 TauNum, Int128 TauDen)
{
    public static int Compare(in RingPos a, in RingPos b)
    {
        int c = a.Ring.CompareTo(b.Ring);
        if (c != 0)
        {
            return c;
        }

        c = a.Edge.CompareTo(b.Edge);
        return c != 0 ? c : Int256.CompareProducts(a.TauNum, b.TauDen, b.TauNum, a.TauDen);
    }

    /// <summary>同一位置（τ 按值比较，不要求约分）。</summary>
    public bool SameAs(in RingPos other) => Compare(this, other) == 0;
}

/// <summary>一条线的位置（λ̂ 单位下的精确有理数）与线序号。</summary>
internal readonly record struct LineLevel(Rational Value, int Index);

/// <summary>
/// 交点所在边的数据，用于同一条线上交点沿线坐标 μ 的精确比较（<see cref="LineClipper.CompareAlong"/>）：
/// Cross = a × b（&lt; 2^63），DLambda = λ̂(b) − λ̂(a)（≠ 0，&lt; 2^97），D = b − a（分量 &lt; 2^32）。
/// </summary>
internal readonly record struct HitEdge(Int128 Cross, Int128 DLambda, long Dx, long Dy);

internal sealed record ClippedSegment(int Family, int Line, Point2 A, Point2 B, RingPos FromA, RingPos FromB, HitEdge EdgeA, Rational Level)
{
    /// <summary>同一条线上两段按 A 端的 μ 比较。</summary>
    public static int CompareStart(ClippedSegment x, ClippedSegment y) => LineClipper.CompareAlong(x.EdgeA, y.EdgeA, x.Level);
}

/// <summary>
/// 自有精确直线裁剪：一族平行线 × 一组闭合环（规范形式），返回线与区域内部之交的闭包中长度 &gt; 0 的部分，
/// 端点为精确交点逐分量一次取整，并带来源。与边界重合的段、只交于一点的线不出线。
/// <para>位宽（前提见 <see cref="Exact"/>）：线位置 L = N/D，|N| &lt; 2^123、D &lt; 2^26。
/// 比较 L 与顶点 λ̂：N − λ̂·D &lt; 2^123。τ = (N − λ̂a·D) / (Δλ̂·D)：分子 &lt; 2^124、分母 &lt; 2^123。
/// 交点 x = (a.x·td + Δx·tn) / td：分子 &lt; 2^157，经 <see cref="Int256"/>，<see cref="Int256.HalfUp"/> 一次取整。
/// 沿线比较见 <see cref="CompareAlong"/>。</para>
/// </summary>
internal static class LineClipper
{
    private const int CancelEveryLines = 1024;

    private readonly record struct Edge(int Ring, int Index, Int128 Min, Int128 Max);

    private readonly record struct Hit(HitEdge Edge, RingPos Pos, Point2 Point);

    /// <summary>
    /// 同一条线 L = N/D 上两交点沿线坐标的比较：sign(μ₁ − μ₂) = sign(Δλ̂₁)·sign(Δλ̂₂)·sign(Q)，
    /// Q = D·(c₁·Δλ̂₂ − c₂·Δλ̂₁) + N·(Δ₁ × Δ₂)，c = a × b。推导：交点 x = (A_y·c + Δx·L)/Δλ̂，
    /// μ̂ = (|A|²·c + L·Δμ̂)/Δλ̂，Δμ̂₁Δλ̂₂ − Δμ̂₂Δλ̂₁ = |A|²·(Δ₁ × Δ₂)，故 μ₁ − μ₂ ∝ |A|²·Q/(D·Δλ̂₁·Δλ̂₂)。
    /// 位宽：c·Δλ̂ &lt; 2^160，×D &lt; 2^187；N·(Δ×Δ) &lt; 2^123·2^65 = 2^188；Q &lt; 2^189，在 Int256 内。
    /// </summary>
    public static int CompareAlong(in HitEdge e1, in HitEdge e2, in Rational level)
    {
        Int256 t = Int256.Multiply(e1.Cross, e2.DLambda) - Int256.Multiply(e2.Cross, e1.DLambda);
        Int128 cross = ((Int128)e1.Dx * e2.Dy) - ((Int128)e1.Dy * e2.Dx);
        Int256 q = Int256.Multiply(t, level.Den) + Int256.Multiply(level.Num, cross);
        int s = q.Sign * e1.DLambda.CompareTo(Int128.Zero) * e2.DLambda.CompareTo(Int128.Zero);
        return s;
    }

    public static List<ClippedSegment> Clip(
        IReadOnlyList<Point2[]> rings,
        in FillDirection dir,
        int family,
        IReadOnlyList<LineLevel> levels,
        long minWidthNm,
        CancellationToken ct)
    {
        var result = new List<ClippedSegment>();
        if (levels.Count == 0 || rings.Count == 0)
        {
            return result;
        }

        var lam = new Int128[rings.Count][];
        var edges = new List<Edge>();
        for (int r = 0; r < rings.Count; r++)
        {
            Point2[] ring = rings[r];
            lam[r] = new Int128[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                if (!Exact.InDomain(ring[i]))
                {
                    throw new ArgumentOutOfRangeException(nameof(rings), "coordinate outside the P6 exact-arithmetic domain (|x|, |y| < 2^31)");
                }

                lam[r][i] = dir.Lambda(ring[i]);
            }

            for (int i = 0; i < ring.Length; i++)
            {
                Int128 a = lam[r][i];
                Int128 b = lam[r][i + 1 == ring.Length ? 0 : i + 1];
                if (a != b)
                {
                    edges.Add(a < b ? new Edge(r, i, a, b) : new Edge(r, i, b, a));
                }
            }
        }

        Edge[] sorted = [.. edges];
        StableSort.Sort(sorted, Comparer<Edge>.Create(static (x, y) => x.Min.CompareTo(y.Min)));

        var active = new List<Edge>();
        int next = 0;
        int counter = 0;
        var upper = new List<Hit>();
        var lower = new List<Hit>();
        Int128 minWidth2 = (Int128)minWidthNm * minWidthNm;
        foreach (LineLevel level in levels)
        {
            if (++counter >= CancelEveryLines)
            {
                counter = 0;
                ct.ThrowIfCancellationRequested();
            }

            Rational v = level.Value;
            while (next < sorted.Length && v.CompareTo(sorted[next].Min) >= 0)
            {
                active.Add(sorted[next++]);
            }

            active.RemoveAll(e => v.CompareTo(e.Max) > 0);
            upper.Clear();
            lower.Clear();
            foreach (Edge e in active)
            {
                int cMin = v.CompareTo(e.Min); // ≥ 0
                int cMax = v.CompareTo(e.Max); // ≤ 0
                bool inUpper = cMin >= 0 && cMax < 0;
                bool inLower = cMin > 0 && cMax <= 0;
                if (!inUpper && !inLower)
                {
                    continue;
                }

                Hit h = Intersect(rings[e.Ring], lam[e.Ring], e.Ring, e.Index, v);
                if (inUpper)
                {
                    upper.Add(h);
                }

                if (inLower)
                {
                    lower.Add(h);
                }
            }

            if (upper.Count < 2 || lower.Count < 2)
            {
                continue;
            }

            Hit[] up = SortHits(upper, v);
            Hit[] lo = SortHits(lower, v);
            int i = 0;
            int j = 0;
            while (i + 1 < up.Length && j + 1 < lo.Length)
            {
                Hit s1 = up[i];
                Hit e1 = up[i + 1];
                Hit s2 = lo[j];
                Hit e2 = lo[j + 1];
                Hit s = Later(s1, s2, v);
                Hit e = Earlier(e1, e2, v);
                if (Compare(s, e, v) < 0 && s.Point != e.Point && 4 * Exact.DistanceSquared(s.Point, e.Point) >= minWidth2)
                {
                    result.Add(new ClippedSegment(family, level.Index, s.Point, e.Point, s.Pos, e.Pos, s.Edge, v));
                }

                if (Compare(e1, e2, v) <= 0)
                {
                    i += 2;
                }
                else
                {
                    j += 2;
                }
            }
        }

        return result;
    }

    private static int Compare(in Hit a, in Hit b, in Rational v)
    {
        // 同一条边的两个交点（上、下两组共用）μ 相同；CompareAlong 对同一条边给出 0。
        return CompareAlong(a.Edge, b.Edge, v);
    }

    private static Hit Later(in Hit a, in Hit b, in Rational v)
    {
        int c = Compare(a, b, v);
        if (c != 0)
        {
            return c > 0 ? a : b;
        }

        return RingPos.Compare(a.Pos, b.Pos) <= 0 ? a : b;
    }

    private static Hit Earlier(in Hit a, in Hit b, in Rational v)
    {
        int c = Compare(a, b, v);
        if (c != 0)
        {
            return c < 0 ? a : b;
        }

        return RingPos.Compare(a.Pos, b.Pos) <= 0 ? a : b;
    }

    private static Hit[] SortHits(List<Hit> hits, Rational v)
    {
        Hit[] arr = [.. hits];
        StableSort.Sort(arr, Comparer<Hit>.Create((x, y) =>
        {
            int c = Compare(x, y, v);
            return c != 0 ? c : RingPos.Compare(x.Pos, y.Pos);
        }));
        return arr;
    }

    /// <summary>
    /// 交点坐标的一次取整。交点在边 ab 上，商的绝对值 &lt; 2^31，远离 Int128.MinValue（占位 Int256 的缺陷只在商为 Int128.MinValue 附近触发）；
    /// 分母 td &gt; 0。两者在所有构建中检查。
    /// </summary>
    private static long RoundCoordinate(Int256 num, Int128 td)
    {
        if (td <= 0)
        {
            throw new InvalidOperationException("intersection denominator must be positive");
        }

        Int128 q = Int256.HalfUp(num, td);
        if (q <= -Exact.CoordinateLimit || q >= Exact.CoordinateLimit)
        {
            throw new InvalidOperationException("intersection outside the coordinate domain");
        }

        return (long)q;
    }

    private static Hit Intersect(Point2[] ring, Int128[] lam, int r, int i, in Rational v)
    {
        int n = ring.Length;
        int k = i + 1 == n ? 0 : i + 1;
        Point2 a = ring[i];
        Point2 b = ring[k];

        // τ = (L − λ̂a) / (λ̂b − λ̂a)，L = N/D：tn = N − λ̂a·D（< 2^124），td = Δλ̂·D（< 2^123）。
        Int128 dl = lam[k] - lam[i];
        Int128 tn = v.Num - (lam[i] * v.Den);
        Int128 td = dl * v.Den;
        if (td < 0)
        {
            tn = -tn;
            td = -td;
        }

        long dx = b.X - a.X;
        long dy = b.Y - a.Y;
        long x = RoundCoordinate(Int256.Multiply(a.X, td) + Int256.Multiply(dx, tn), td);
        long y = RoundCoordinate(Int256.Multiply(a.Y, td) + Int256.Multiply(dy, tn), td);
        Int128 cross = ((Int128)a.X * b.Y) - ((Int128)a.Y * b.X);
        RingPos pos = tn == td
            ? new RingPos(r, k, Int128.Zero, Int128.One)
            : new RingPos(r, i, tn, td);
        return new Hit(new HitEdge(cross, dl, dx, dy), pos, new Point2(x, y));
    }
}
