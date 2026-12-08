using System;
using System.Diagnostics;

namespace SlicerNet.Core.Geo;

/// <summary>精确几何判断。前置条件：全部输入点在允许域内（坐标差 &lt; 2^32，两两乘积 &lt; 2^64，用 Int128 精确比较）。只返回符号或分类，不暴露行列式值。</summary>
public static class Predicates
{
    /// <summary>三点定向：(b − a) × (c − a) 的符号，返回 −1 / 0 / +1。</summary>
    public static int Orient(Point2 a, Point2 b, Point2 c)
    {
        long abx = b.X - a.X;
        long aby = b.Y - a.Y;
        long acx = c.X - a.X;
        long acy = c.Y - a.Y;
        Int128 left = Math.BigMul(abx, acy);
        Int128 right = Math.BigMul(aby, acx);
        return left.CompareTo(right) switch
        {
            > 0 => 1,
            < 0 => -1,
            _ => 0,
        };
    }

    /// <summary>两条闭线段的关系。前置条件：两条线段都非零长。结果对交换两条线段、交换任一线段的端点保持不变。</summary>
    public static SegmentRelation ClassifySegments(Point2 a0, Point2 a1, Point2 b0, Point2 b1)
    {
        Debug.Assert(a0 != a1 && b0 != b1, "segments must have non-zero length");

        int o1 = Orient(a0, a1, b0);
        int o2 = Orient(a0, a1, b1);
        int o3 = Orient(b0, b1, a0);
        int o4 = Orient(b0, b1, a1);

        if (o1 * o2 > 0 || o3 * o4 > 0)
        {
            return SegmentRelation.Disjoint;
        }

        if (o1 == 0 && o2 == 0 && o3 == 0 && o4 == 0)
        {
            // 共线：投影到主轴后比较区间（主轴投影与沿线点积给出相同顺序）。
            bool useX = Math.Abs(a1.X - a0.X) >= Math.Abs(a1.Y - a0.Y);
            long aLo = Coord(a0, useX);
            long aHi = Coord(a1, useX);
            if (aLo > aHi)
            {
                (aLo, aHi) = (aHi, aLo);
            }

            long bLo = Coord(b0, useX);
            long bHi = Coord(b1, useX);
            if (bLo > bHi)
            {
                (bLo, bHi) = (bHi, bLo);
            }

            long lo = Math.Max(aLo, bLo);
            long hi = Math.Min(aHi, bHi);
            return lo < hi ? SegmentRelation.CollinearOverlap
                : lo == hi ? SegmentRelation.Touch
                : SegmentRelation.Disjoint;
        }

        if (o1 != 0 && o2 != 0 && o3 != 0 && o4 != 0)
        {
            // 此时 o1 ≠ o2 且 o3 ≠ o4（否则前面已判为 Disjoint）。
            return SegmentRelation.ProperCross;
        }

        // 恰有部分 orient 为 0：为 0 的那个端点落在另一条直线上，检查它是否落在另一条线段的闭区间内。
        if ((o1 == 0 && OnSegmentGivenCollinear(a0, a1, b0))
            || (o2 == 0 && OnSegmentGivenCollinear(a0, a1, b1))
            || (o3 == 0 && OnSegmentGivenCollinear(b0, b1, a0))
            || (o4 == 0 && OnSegmentGivenCollinear(b0, b1, a1)))
        {
            return SegmentRelation.Touch;
        }

        return SegmentRelation.Disjoint;
    }

    /// <summary>点与环（顶点序列，首尾隐式相连）的关系；按指定填充规则。环可以含零长边与折返。</summary>
    public static Containment PointInRing(Point2 p, ReadOnlySpan<Point2> ring, FillRule rule)
    {
        if (Winding(p, ring, out int winding))
        {
            return Containment.OnBoundary;
        }

        return Classify(winding, rule);
    }

    /// <summary>点与环集合的关系：卷绕数对全部环求和；落在任一环的边上即为 OnBoundary。</summary>
    public static Containment PointInRings(Point2 p, ReadOnlySpan<Point2[]> rings, FillRule rule)
    {
        int total = 0;
        foreach (Point2[] ring in rings)
        {
            if (Winding(p, ring, out int w))
            {
                return Containment.OnBoundary;
            }

            total += w;
        }

        return Classify(total, rule);
    }

    /// <summary>同 <see cref="PointInRings"/>，另给各环的闭包围盒：点不在某环包围盒内时，该环卷绕数为 0 且点不在其边上，跳过不改结论。</summary>
    private static Containment PointInRingsBoxed(Point2 p, Point2[][] rings, (long MinX, long MinY, long MaxX, long MaxY)[] boxes, FillRule rule)
    {
        int total = 0;
        for (int i = 0; i < rings.Length; i++)
        {
            var b = boxes[i];
            if (p.X < b.MinX || p.X > b.MaxX || p.Y < b.MinY || p.Y > b.MaxY)
            {
                continue;
            }

            if (Winding(p, rings[i], out int w))
            {
                return Containment.OnBoundary;
            }

            total += w;
        }

        return Classify(total, rule);
    }

    private static (long MinX, long MinY, long MaxX, long MaxY)[] RingBoxes(Point2[][] rings)
    {
        var boxes = new (long, long, long, long)[rings.Length];
        for (int i = 0; i < rings.Length; i++)
        {
            long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
            foreach (Point2 q in rings[i])
            {
                minX = Math.Min(minX, q.X);
                minY = Math.Min(minY, q.Y);
                maxX = Math.Max(maxX, q.X);
                maxY = Math.Max(maxY, q.Y);
            }

            boxes[i] = (minX, minY, maxX, maxY);
        }

        return boxes;
    }

    /// <summary>
    /// 两区域的内部是否有公共点：只在边界上相接不算相交。精确，整数坐标上直接判定，不求交集。
    /// 只供 <see cref="RegionChecks.OverlapsBeyondTolerance"/> 内部、同层归属的施加触发与诊断使用，不直接承担安全断言。
    /// 判定规则（第 2、3 条对 (a, b) 与 (b, a) 各做一遍）：
    /// 1. 某对边 <see cref="ClassifySegments"/> = <see cref="SegmentRelation.ProperCross"/>；
    /// 2. 一方某顶点对另一方（NonZero）为 Inside；
    /// 3. 把一方的每条边在它与另一方边界的全部公共点处切开，某一小段的中点对另一方为 Inside（坐标同乘 2 后判定，中点不丢精度）；
    /// 4. 保守项：某个环的全部小段中点都 OnBoundary 于另一方，按相交处理。
    /// 输入为规范集合；任一方为空时为假。
    /// </summary>
    public static bool InteriorsIntersect(PolygonSet a, PolygonSet b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Count == 0 || b.Count == 0)
        {
            return false;
        }

        System.Collections.Generic.List<Point2[]> ra = AllRings(a);
        System.Collections.Generic.List<Point2[]> rb = AllRings(b);
        var boxA = Box(ra);
        var boxB = Box(rb);
        if (!BoxesOverlap(boxA, boxB))
        {
            return false; // 包围盒内部不相交（含只在边上相接），内部必然不相交
        }

        // 只留闭包围盒与对方整体闭包围盒相交的环：其余的环与对方没有公共点，它自己的小段中点全在对方之外（不满足第 4 条），去掉后结论不变。
        ra = Near(ra, boxB);
        rb = Near(rb, boxA);
        if (ra.Count == 0 || rb.Count == 0)
        {
            return false;
        }

        long ea = EdgeCount(ra), eb = EdgeCount(rb);
        if (ea * eb > GridThreshold)
        {
            return InteriorsIntersectIndexed(ra, rb); // 大输入：同一组判定，候选经格网缩小（结论相同）
        }

        // 1. 真相交
        foreach (Point2[] r in ra)
        {
            for (int i = 0; i < r.Length; i++)
            {
                Point2 p = r[i];
                Point2 q = r[(i + 1) % r.Length];
                if (p == q)
                {
                    continue;
                }

                foreach (Point2[] s in rb)
                {
                    for (int j = 0; j < s.Length; j++)
                    {
                        Point2 u = s[j];
                        Point2 v = s[(j + 1) % s.Length];
                        if (u != v && SegmentBoxesTouch(p, q, u, v) && ClassifySegments(p, q, u, v) == SegmentRelation.ProperCross)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        // 2. 顶点在对方内部（双向）
        if (AnyVertexInside(ra, rb) || AnyVertexInside(rb, ra))
        {
            return true;
        }

        // 3、4. 切段中点（双向）
        return MidpointsInside(ra, rb) || MidpointsInside(rb, ra);
    }

    /// <summary>两方边数之积超过此值时改用 <see cref="RingGrid"/> 缩小候选。</summary>
    private const long GridThreshold = 1L << 16;

    private static long EdgeCount(System.Collections.Generic.List<Point2[]> rings)
    {
        long n = 0;
        foreach (Point2[] r in rings)
        {
            n += r.Length;
        }

        return n;
    }

    /// <summary><see cref="InteriorsIntersect"/> 第 1～4 条的同一判定，候选边、候选顶点与点在环内经 <see cref="RingGrid"/> 查询。</summary>
    private static bool InteriorsIntersectIndexed(System.Collections.Generic.List<Point2[]> ra, System.Collections.Generic.List<Point2[]> rb)
    {
        var gb = new RingGrid(rb);
        foreach (Point2[] r in ra)
        {
            for (int i = 0; i < r.Length; i++)
            {
                Point2 p = r[i];
                Point2 q = r[(i + 1) % r.Length];
                if (p != q && gb.AnyProperCross(p, q))
                {
                    return true;
                }
            }
        }

        var ga = new RingGrid(ra);
        if (AnyVertexInsideIndexed(ra, gb) || AnyVertexInsideIndexed(rb, ga))
        {
            return true;
        }

        return MidpointsInsideIndexed(ra, gb, rb) || MidpointsInsideIndexed(rb, ga, ra);
    }

    private static bool AnyVertexInsideIndexed(System.Collections.Generic.List<Point2[]> from, RingGrid of)
    {
        foreach (Point2[] r in from)
        {
            foreach (Point2 p in r)
            {
                if (of.PointIn(p, FillRule.NonZero) == Containment.Inside)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MidpointsInsideIndexed(System.Collections.Generic.List<Point2[]> from, RingGrid ofGrid, System.Collections.Generic.List<Point2[]> of)
    {
        var doubledRings = new System.Collections.Generic.List<Point2[]>(of.Count);
        foreach (Point2[] r in of)
        {
            doubledRings.Add(Array.ConvertAll(r, p => new Point2(2 * p.X, 2 * p.Y)));
        }

        var doubled = new RingGrid(doubledRings);
        var cuts = new System.Collections.Generic.List<Point2>();
        var found = new System.Collections.Generic.List<Point2>();
        foreach (Point2[] r in from)
        {
            bool any = false;
            bool allOnBoundary = true;
            for (int i = 0; i < r.Length; i++)
            {
                Point2 p = r[i];
                Point2 q = r[(i + 1) % r.Length];
                if (p == q)
                {
                    continue;
                }

                cuts.Clear();
                cuts.Add(p);
                cuts.Add(q);
                found.Clear();
                ofGrid.VerticesInBox(Math.Min(p.X, q.X), Math.Min(p.Y, q.Y), Math.Max(p.X, q.X), Math.Max(p.Y, q.Y), found);
                foreach (Point2 v in found)
                {
                    if (v != p && v != q && Orient(p, q, v) == 0 && OnSegmentGivenCollinear(p, q, v))
                    {
                        cuts.Add(v);
                    }
                }

                Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(cuts), System.Collections.Generic.Comparer<Point2>.Create((x, y) => CompareAlongLine(p, q, x, y)));
                for (int c = 0; c + 1 < cuts.Count; c++)
                {
                    if (cuts[c] == cuts[c + 1])
                    {
                        continue;
                    }

                    var mid = new Point2(cuts[c].X + cuts[c + 1].X, cuts[c].Y + cuts[c + 1].Y);
                    Containment where = doubled.PointIn(mid, FillRule.NonZero);
                    if (where == Containment.Inside)
                    {
                        return true;
                    }

                    any = true;
                    allOnBoundary &= where == Containment.OnBoundary;
                }
            }

            if (any && allOnBoundary)
            {
                return true;
            }
        }

        return false;
    }

    private static System.Collections.Generic.List<Point2[]> Near(System.Collections.Generic.List<Point2[]> rings, (long MinX, long MinY, long MaxX, long MaxY) box)
    {
        System.Collections.Generic.List<Point2[]>? kept = null;
        for (int i = 0; i < rings.Count; i++)
        {
            long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
            foreach (Point2 p in rings[i])
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }

            bool touches = minX <= box.MaxX && box.MinX <= maxX && minY <= box.MaxY && box.MinY <= maxY;
            if (touches)
            {
                kept?.Add(rings[i]);
            }
            else if (kept is null)
            {
                kept = new System.Collections.Generic.List<Point2[]>(rings.Count);
                for (int j = 0; j < i; j++)
                {
                    kept.Add(rings[j]);
                }
            }
        }

        return kept ?? rings;
    }

    private static System.Collections.Generic.List<Point2[]> AllRings(PolygonSet set)
    {
        var rings = new System.Collections.Generic.List<Point2[]>();
        for (int i = 0; i < set.Count; i++)
        {
            rings.AddRange(set[i].Rings());
        }

        return rings;
    }

    private static bool AnyVertexInside(System.Collections.Generic.List<Point2[]> from, System.Collections.Generic.List<Point2[]> of)
    {
        Point2[][] target = [.. of];
        var boxes = RingBoxes(target);
        foreach (Point2[] r in from)
        {
            foreach (Point2 p in r)
            {
                if (PointInRingsBoxed(p, target, boxes, FillRule.NonZero) == Containment.Inside)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MidpointsInside(System.Collections.Generic.List<Point2[]> from, System.Collections.Generic.List<Point2[]> of)
    {
        // 第 1 条已排除真相交，所以边与对方边界的公共点只可能是对方的顶点，或本边的端点。
        Point2[][] doubled = new Point2[of.Count][];
        for (int k = 0; k < of.Count; k++)
        {
            doubled[k] = Array.ConvertAll(of[k], p => new Point2(2 * p.X, 2 * p.Y));
        }

        var doubledBoxes = RingBoxes(doubled);

        var cuts = new System.Collections.Generic.List<Point2>();
        foreach (Point2[] r in from)
        {
            bool any = false;
            bool allOnBoundary = true;
            for (int i = 0; i < r.Length; i++)
            {
                Point2 p = r[i];
                Point2 q = r[(i + 1) % r.Length];
                if (p == q)
                {
                    continue;
                }

                cuts.Clear();
                cuts.Add(p);
                cuts.Add(q);
                long sMinX = Math.Min(p.X, q.X), sMaxX = Math.Max(p.X, q.X), sMinY = Math.Min(p.Y, q.Y), sMaxY = Math.Max(p.Y, q.Y);
                foreach (Point2[] s in of)
                {
                    foreach (Point2 v in s)
                    {
                        // 在线段上的点必在其闭包围盒内：先用包围盒排除，结论不变。
                        if (v.X < sMinX || v.X > sMaxX || v.Y < sMinY || v.Y > sMaxY)
                        {
                            continue;
                        }

                        if (v != p && v != q && Orient(p, q, v) == 0 && OnSegmentGivenCollinear(p, q, v))
                        {
                            cuts.Add(v);
                        }
                    }
                }

                Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(cuts), System.Collections.Generic.Comparer<Point2>.Create((x, y) => CompareAlongLine(p, q, x, y)));
                for (int c = 0; c + 1 < cuts.Count; c++)
                {
                    if (cuts[c] == cuts[c + 1])
                    {
                        continue;
                    }

                    var mid = new Point2(cuts[c].X + cuts[c + 1].X, cuts[c].Y + cuts[c + 1].Y);
                    Containment where = PointInRingsBoxed(mid, doubled, doubledBoxes, FillRule.NonZero);
                    if (where == Containment.Inside)
                    {
                        return true;
                    }

                    any = true;
                    allOnBoundary &= where == Containment.OnBoundary;
                }
            }

            if (any && allOnBoundary)
            {
                return true; // 第 4 条保守项：整个环都落在对方边界上（如两区域相同）
            }
        }

        return false;
    }

    private static (long MinX, long MinY, long MaxX, long MaxY) Box(System.Collections.Generic.List<Point2[]> rings)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2[] r in rings)
        {
            foreach (Point2 p in r)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        return (minX, minY, maxX, maxY);
    }

    private static bool BoxesOverlap((long MinX, long MinY, long MaxX, long MaxY) a, (long MinX, long MinY, long MaxX, long MaxY) b) =>
        a.MinX < b.MaxX && b.MinX < a.MaxX && a.MinY < b.MaxY && b.MinY < a.MaxY;

    private static bool SegmentBoxesTouch(Point2 p, Point2 q, Point2 u, Point2 v) =>
        Math.Max(p.X, q.X) >= Math.Min(u.X, v.X) && Math.Max(u.X, v.X) >= Math.Min(p.X, q.X)
        && Math.Max(p.Y, q.Y) >= Math.Min(u.Y, v.Y) && Math.Max(u.Y, v.Y) >= Math.Min(p.Y, q.Y);

    private static Containment Classify(int winding, FillRule rule) =>
        IsFilled(winding, rule) ? Containment.Inside : Containment.Outside;

    /// <summary>卷绕数 w 在填充规则下是否为"内"（S-GEO-002 3.1.2）。未知规则抛 <see cref="ArgumentOutOfRangeException"/>。</summary>
    internal static bool IsFilled(int winding, FillRule rule) => rule switch
    {
        FillRule.NonZero => winding != 0,
        FillRule.EvenOdd => (winding & 1) != 0,
        FillRule.Positive => winding > 0,
        FillRule.Negative => winding < 0,
        _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, "unknown fill rule"),
    };

    // 返回 true 表示点落在环的某条边上（含端点）；否则给出卷绕数（半开区间 [ymin, ymax)）。
    internal static bool Winding(Point2 p, ReadOnlySpan<Point2> ring, out int winding)
    {
        winding = 0;
        int n = ring.Length;
        for (int i = 0; i < n; i++)
        {
            Point2 a = ring[i];
            Point2 b = ring[i + 1 == n ? 0 : i + 1];
            int o = Orient(a, b, p);

            if (o == 0 && WithinBox(a, b, p))
            {
                return true;
            }

            if (a.Y <= p.Y)
            {
                if (b.Y > p.Y && o > 0)
                {
                    winding++;
                }
            }
            else if (b.Y <= p.Y && o < 0)
            {
                winding--;
            }
        }

        return false;
    }

    /// <summary>
    /// 边 ab 的中点 m = (a + b) / 2 相对环 <paramref name="ring"/> 的卷绕数是否非零。
    /// 在坐标乘 2 的整数空间里计算：|2x| &lt; 2^32，差 &lt; 2^33，Orient 乘积 &lt; 2^66（Int128）。不分配、不复制环。
    /// <paramref name="onBoundary"/> 为 true 表示 m 落在环的边上（严格简单的集合中不会发生）。
    /// </summary>
    internal static bool EdgeMidpointInRing(Point2 a, Point2 b, ReadOnlySpan<Point2> ring, out bool onBoundary)
    {
        var m = new Point2(a.X + b.X, a.Y + b.Y);
        int winding = 0;
        onBoundary = false;
        int n = ring.Length;
        for (int i = 0; i < n; i++)
        {
            Point2 pa = ring[i];
            Point2 pb = ring[i + 1 == n ? 0 : i + 1];
            var u = new Point2(2 * pa.X, 2 * pa.Y);
            var w = new Point2(2 * pb.X, 2 * pb.Y);
            int o = Orient(u, w, m);
            if (o == 0 && WithinBox(u, w, m))
            {
                onBoundary = true;
                return false;
            }

            if (u.Y <= m.Y)
            {
                if (w.Y > m.Y && o > 0)
                {
                    winding++;
                }
            }
            else if (w.Y <= m.Y && o < 0)
            {
                winding--;
            }
        }

        return winding != 0;
    }

    /// <summary>环的方向：二倍带符号面积的符号（外轮廓逆时针为 +1）。</summary>
    public static int Orientation(ReadOnlySpan<Point2> ring) => SignedArea2(ring).CompareTo(Int128.Zero) switch
    {
        > 0 => 1,
        < 0 => -1,
        _ => 0,
    };

    /// <summary>二倍带符号面积（精确）。仅供 GEO 内部、测试与验收工具；上层模块使用 <see cref="Orientation"/>。</summary>
    internal static Int128 SignedArea2(ReadOnlySpan<Point2> ring)
    {
        // 快速路径：两端点坐标的绝对值都 ≤ int.MaxValue 时，单项 a.X·b.Y − b.X·a.Y 的绝对值 ≤ 2·(2^31 − 1)^2 < 2^63，在 long 内精确；
        // 逐项累加到 long，将溢出时先把已累加部分并入 Int128 再继续。结果与逐项 Int128 累加逐位相同。
        Int128 sum = Int128.Zero;
        long acc = 0;
        int n = ring.Length;
        for (int i = 0; i < n; i++)
        {
            Point2 a = ring[i];
            Point2 b = ring[i + 1 == n ? 0 : i + 1];
            if (Small(a) && Small(b))
            {
                long t = (a.X * b.Y) - (b.X * a.Y);
                long r = unchecked(acc + t);
                if (((acc ^ r) & (t ^ r)) < 0)
                {
                    sum += acc; // acc + t 溢出：已累加部分并入 Int128，本项另起
                    acc = t;
                }
                else
                {
                    acc = r;
                }
            }
            else
            {
                sum += Math.BigMul(a.X, b.Y) - Math.BigMul(b.X, a.Y);
            }
        }

        return sum + acc;

        static bool Small(Point2 p) => p.X >= -int.MaxValue && p.X <= int.MaxValue && p.Y >= -int.MaxValue && p.Y <= int.MaxValue;
    }

    /// <summary>比较直线 ab 上的两点 p、q 沿 a→b 方向的先后。前置条件：a ≠ b，p、q 在直线 ab 上。</summary>
    public static int CompareAlongLine(Point2 a, Point2 b, Point2 p, Point2 q)
    {
        Debug.Assert(a != b, "line must be defined by two distinct points");
        Debug.Assert(Orient(a, b, p) == 0 && Orient(a, b, q) == 0, "points must be on the line");

        long dx = b.X - a.X;
        long dy = b.Y - a.Y;
        bool useX = Math.Abs(dx) >= Math.Abs(dy);
        int c = Coord(p, useX).CompareTo(Coord(q, useX));
        long direction = useX ? dx : dy;
        return direction > 0 ? c : -c;
    }

    private static long Coord(Point2 p, bool useX) => useX ? p.X : p.Y;

    private static bool WithinBox(Point2 a, Point2 b, Point2 p) =>
        p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X)
        && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);

    // p 已知与 ab 共线；落在闭线段内等价于落在包围盒内。
    private static bool OnSegmentGivenCollinear(Point2 a, Point2 b, Point2 p) => WithinBox(a, b, p);
}
