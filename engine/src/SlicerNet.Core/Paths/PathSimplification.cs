using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Arcs;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 出线之后的挤出路径简化（照原版 posSimplifyPath / posSimplifyInfill / posSimplifySupportPath）：全部墙、填充（含间隙填充）与支撑路径的每条折线按 <c>resolution</c> 做 Douglas–Peucker，端点保留。
/// 判据照原版 <c>MultiPoint::_douglas_peucker</c>：点到锚—浮点线段的距离平方 ≤ 容差平方即删，取首个最远点。只删点，不移点、不加点。
/// </summary>
internal static class PathSimplification
{
    /// <summary>开放折线：两端保留。容差 ≤ 0 或不足 3 点时原样返回。</summary>
    internal static Point2[] Open(Point2[] pts, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(pts);
        if (toleranceNm <= 0 || pts.Length < 3)
        {
            return pts;
        }

        bool[] keep = Keep(pts, toleranceNm);
        return Kept(pts, keep);
    }

    /// <summary>
    /// 闭合环：自 <paramref name="anchor"/> 起把环看作首尾同点的折线，并在 <paramref name="flags"/>（逐段标记，第 i 段为 ring[i] → ring[i + 1]）
    /// 变化处断开，各段两端保留、段内各自简化（原版按悬垂切开的各 ExtrusionPath 各自简化）。输出按原环序，不旋转。
    /// 结果不足 3 点时返回 null（调用方保留原环）。
    /// </summary>
    internal static Result? Closed(Point2[] ring, bool[]? flags, int anchor, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(ring);
        int n = ring.Length;
        if (toleranceNm <= 0 || n < 4)
        {
            return null;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(anchor);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(anchor, n);
        var breaks = new List<int>();
        for (int k = 0; k < n; k++)
        {
            int i = (anchor + k) % n;
            if (k == 0 || (flags is not null && flags[(i + n - 1) % n] != flags[i]))
            {
                breaks.Add(i);
            }
        }

        var keep = new bool[n];
        for (int b = 0; b < breaks.Count; b++)
        {
            int from = breaks[b];
            int span = b + 1 < breaks.Count ? (breaks[b + 1] - from + n) % n : (breaks[0] - from + n) % n;
            if (span == 0)
            {
                span = n; // 只有一个断点：整环
            }

            var chain = new Point2[span + 1];
            for (int v = 0; v <= span; v++)
            {
                chain[v] = ring[(from + v) % n];
            }

            bool[] k = Keep(chain, toleranceNm);
            for (int v = 0; v < span; v++)
            {
                keep[(from + v) % n] |= k[v];
            }
        }

        int count = 0;
        foreach (bool k in keep)
        {
            count += k ? 1 : 0;
        }

        if (count < 3)
        {
            return null;
        }

        if (count == n)
        {
            return new Result(ring, flags, Identity(n));
        }

        var outRing = new Point2[count];
        var map = new int[n];
        bool[]? outFlags = flags is null ? null : new bool[count];
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            if (!keep[i])
            {
                map[i] = -1;
                continue;
            }

            map[i] = j;
            outRing[j] = ring[i];
            if (outFlags is not null)
            {
                outFlags[j] = flags![i]; // 两个保留点之间的原段同属一个断点段，标记相同
            }

            j++;
        }

        return new Result(outRing, outFlags, map);
    }

    /// <summary>简化后的环、逐段标记与原下标 → 新下标（删去的为 −1）；圆弧拟合时另有圆弧链（<see cref="ClosedFit"/>）。</summary>
    internal sealed record Result(Point2[] Ring, bool[]? Flags, int[] Map)
    {
        public PathArcs? Arcs { get; init; }
    }

    /// <summary>开放折线的圆弧拟合并简化（原版 simplify_by_fitting_arc）：先拟合，再对直线段与圆弧段各自 Douglas–Peucker（圆弧段留点供擦嘴）。容差 ≤ 0 或不足 3 点时原样返回、没有圆弧。</summary>
    internal static Point2[] OpenFit(Point2[] pts, long toleranceNm, out PathArcs? arcs)
    {
        ArgumentNullException.ThrowIfNull(pts);
        arcs = null;
        if (toleranceNm <= 0 || pts.Length < 3)
        {
            return pts;
        }

        var fp = new FittedPolyline(pts);
        fp.SimplifyByFittingArc(toleranceNm);
        arcs = PathArcs.FromFitted(fp);
        return fp.Points.Count == pts.Length ? pts : [.. fp.Points];
    }

    /// <summary>
    /// 闭合环的圆弧拟合并简化：断开方式同 <see cref="Closed"/>（自锚点起、在逐段标记变化处断开），各段作为首尾保留的开放折线各自 <see cref="OpenFit"/>。
    /// 拟合只删点，各段输出为原点列的子序列。结果不足 3 点时返回 null（调用方保留原环）。
    /// </summary>
    internal static Result? ClosedFit(Point2[] ring, bool[]? flags, int anchor, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(ring);
        int n = ring.Length;
        if (toleranceNm <= 0 || n < 4)
        {
            return null;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(anchor);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(anchor, n);
        List<int> breaks = Breaks(n, flags, anchor);
        var keep = new bool[n];
        PathArcs? arcs = null;
        for (int b = 0; b < breaks.Count; b++)
        {
            int from = breaks[b];
            int span = b + 1 < breaks.Count ? (breaks[b + 1] - from + n) % n : (breaks[0] - from + n) % n;
            if (span == 0)
            {
                span = n; // 只有一个断点：整环
            }

            var chain = new Point2[span + 1];
            for (int v = 0; v <= span; v++)
            {
                chain[v] = ring[(from + v) % n];
            }

            var fp = new FittedPolyline(chain);
            fp.SimplifyByFittingArc(toleranceNm);
            int at = 0;
            foreach (Point2 q in fp.Points)
            {
                while (at <= span && chain[at] != q)
                {
                    at++;
                }

                if (at > span)
                {
                    throw new InvalidOperationException("arc fitting produced a point outside its input (D-GC-011)");
                }

                if (at < span)
                {
                    keep[(from + at) % n] = true;
                }

                at++;
            }

            arcs = PathArcs.Merge(arcs, PathArcs.FromFitted(fp));
        }

        int count = 0;
        foreach (bool k in keep)
        {
            count += k ? 1 : 0;
        }

        if (count < 3)
        {
            return null;
        }

        var outRing = new Point2[count];
        var map = new int[n];
        bool[]? outFlags = flags is null ? null : new bool[count];
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            if (!keep[i])
            {
                map[i] = -1;
                continue;
            }

            map[i] = j;
            outRing[j] = ring[i];
            if (outFlags is not null)
            {
                outFlags[j] = flags![i];
            }

            j++;
        }

        return new Result(count == n ? ring : outRing, count == n ? flags : outFlags, map) { Arcs = arcs };
    }

    private static List<int> Breaks(int n, bool[]? flags, int anchor)
    {
        var breaks = new List<int>();
        for (int k = 0; k < n; k++)
        {
            int i = (anchor + k) % n;
            if (k == 0 || (flags is not null && flags[(i + n - 1) % n] != flags[i]))
            {
                breaks.Add(i);
            }
        }

        return breaks;
    }

    private static int[] Identity(int n)
    {
        var m = new int[n];
        for (int i = 0; i < n; i++)
        {
            m[i] = i;
        }

        return m;
    }

    private static Point2[] Kept(Point2[] pts, bool[] keep)
    {
        int count = 0;
        foreach (bool k in keep)
        {
            count += k ? 1 : 0;
        }

        if (count == pts.Length)
        {
            return pts;
        }

        var result = new Point2[count];
        int j = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            if (keep[i])
            {
                result[j++] = pts[i];
            }
        }

        return result;
    }

    /// <summary>Douglas–Peucker 的保留标记（两端恒保留）。</summary>
    private static bool[] Keep(Point2[] pts, long toleranceNm)
    {
        double tol2 = (double)toleranceNm * toleranceNm;
        var keep = new bool[pts.Length];
        keep[0] = true;
        keep[^1] = true;
        var stack = new Stack<(int A, int B)>();
        stack.Push((0, pts.Length - 1));
        while (stack.Count > 0)
        {
            (int a, int b) = stack.Pop();
            double max = 0;
            int far = a;
            for (int i = a + 1; i < b; i++)
            {
                double d = SegDist2(pts[i], pts[a], pts[b]);
                if (d > max)
                {
                    max = d;
                    far = i;
                }
            }

            if (max > tol2)
            {
                keep[far] = true;
                stack.Push((far, b));
                stack.Push((a, far));
            }
        }

        return keep;
    }

    /// <summary>点到线段距离的平方〔Lix `Line::distance_to_squared`：两端重合时为点距〕。</summary>
    private static double SegDist2(Point2 p, Point2 a, Point2 b)
    {
        double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
        double px = p.X - (double)a.X, py = p.Y - (double)a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0)
        {
            return (px * px) + (py * py);
        }

        double t = ((px * vx) + (py * vy)) / l2;
        if (t <= 0)
        {
            return (px * px) + (py * py);
        }

        if (t >= 1)
        {
            double qx = p.X - (double)b.X, qy = p.Y - (double)b.Y;
            return (qx * qx) + (qy * qy);
        }

        double dx = px - (t * vx), dy = py - (t * vy);
        return (dx * dx) + (dy * dy);
    }
}
