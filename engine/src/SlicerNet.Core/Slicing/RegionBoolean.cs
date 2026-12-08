using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Slicing;

public enum BooleanKind
{
    Union = 0,
    Difference = 1,
    Intersection = 2,
}

public enum OffsetJoin
{
    Miter = 0,
    Round = 1,

    Miter3 = 2,
}

/// <summary>
/// 布尔接缝：签名与 GEO 的 `RegionOps.Boolean(op, subject, fs, clip, fc)` 一一对应。
/// subject、clip 各按自己的填充规则解释，结果为规范 <see cref="PolygonSet"/>。
/// </summary>
public interface IRegionBoolean
{
    public PolygonSet Combine(BooleanKind op, IReadOnlyList<Point2[]> subject, FillRule subjectFill, IReadOnlyList<Point2[]> clip, FillRule clipFill);
}

public interface IRegionOffset
{
    public PolygonSet Offset(PolygonSet input, long delta, OffsetJoin join);
}

public sealed class UnavailableRegionOffset : IRegionOffset
{
    public static UnavailableRegionOffset Instance { get; } = new();

    public PolygonSet Offset(PolygonSet input, long delta, OffsetJoin join)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (delta == 0)
        {
            return input;
        }

        throw SlicingException.Of("E-SLC-OFFSET-UNAVAILABLE.offset");
    }
}

/// <summary>
/// 无真交叉输入的精确布尔：边在外来顶点处拆分、按无向边合并并累加各组带向重数；剩余边无真交叉时，每条边两侧卷绕数由水平射线精确求得，
/// 保留两侧"在内"判定不同的边，按"实体在左"定向串成简单环，再按包含关系配成外轮廓与孔。
/// 输出边全是输入边的子段，不新增坐标，结果精确且规范形式唯一，与任何精确实现逐字节相同。有真交叉时报 <see cref="SliceErrorCode.BooleanUnavailable"/>（需要 GEO 布尔管线的吸附求交）。
/// </summary>
public sealed class NonCrossingBoolean : IRegionBoolean
{
    public static NonCrossingBoolean Instance { get; } = new();

    public PolygonSet Combine(BooleanKind op, IReadOnlyList<Point2[]> subject, FillRule subjectFill, IReadOnlyList<Point2[]> clip, FillRule clipFill)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(clip);

        // 1) 有向边，按组（0 = subject，1 = clip）。
        var directed = new List<(Point2 A, Point2 B, int Set)>();
        AddRings(directed, subject, 0);
        AddRings(directed, clip, 1);
        if (directed.Count == 0)
        {
            return PolygonSet.Empty;
        }

        // 2) 在外来顶点处拆分。
        List<(Point2 A, Point2 B, int Set)> split = SplitAtVertices(directed);

        // 3) 按无向边合并：重数 m_s = 沿 lo→hi 的次数 − 沿 hi→lo 的次数。
        var undirected = new List<UEdge>(split.Count);
        foreach ((Point2 a, Point2 b, int set) in split)
        {
            bool forward = a < b;
            int sign = forward ? 1 : -1;
            undirected.Add(new UEdge(forward ? a : b, forward ? b : a, set == 0 ? sign : 0, set == 1 ? sign : 0));
        }

        StableSort.Sort(undirected, Comparer<UEdge>.Create(static (x, y) =>
        {
            int c = x.Lo.CompareTo(y.Lo);
            return c != 0 ? c : x.Hi.CompareTo(y.Hi);
        }));

        var edges = new List<UEdge>();
        for (int i = 0; i < undirected.Count;)
        {
            int j = i;
            int m0 = 0, m1 = 0;
            while (j < undirected.Count && undirected[j].Lo == undirected[i].Lo && undirected[j].Hi == undirected[i].Hi)
            {
                m0 += undirected[j].M0;
                m1 += undirected[j].M1;
                j++;
            }

            if (m0 != 0 || m1 != 0)
            {
                edges.Add(new UEdge(undirected[i].Lo, undirected[i].Hi, m0, m1));
            }

            i = j;
        }

        if (edges.Count == 0)
        {
            return PolygonSet.Empty;
        }

        // 4) 真交叉检查（扫描线，按 Lo.X）。
        CheckNoCrossings(edges);

        // 5) 每条边两侧的卷绕数与在内判定。
        var index = new YIndex(edges);
        var boundary = new List<(Point2 From, Point2 To)>();
        for (int e = 0; e < edges.Count; e++)
        {
            UEdge ed = edges[e];
            var p = new Point2(ed.Lo.X + ed.Hi.X, ed.Lo.Y + ed.Hi.Y); // 二倍坐标中的中点
            int l0, l1, r0, r1;
            if (ed.Lo.Y == ed.Hi.Y)
            {
                // 水平边（Lo → Hi 向东）：左 = 北，按 [ymin, ymax) 规则；右 = 南，按 (ymin, ymax] 规则。
                (l0, l1) = index.Winding(p, e, upperRule: false);
                (r0, r1) = index.Winding(p, e, upperRule: true);
                if (l0 - r0 != ed.M0 || l1 - r1 != ed.M1)
                {
                    throw new SlicingException("winding consistency check failed on a horizontal edge");
                }
            }
            else
            {
                (int w0, int w1) = index.Winding(p, e, upperRule: false);
                if (ed.Lo.Y < ed.Hi.Y)
                {
                    (l0, l1, r0, r1) = (w0 + ed.M0, w1 + ed.M1, w0, w1); // 向上：左 = 西
                }
                else
                {
                    (l0, l1, r0, r1) = (w0, w1, w0 - ed.M0, w1 - ed.M1); // 向下：左 = 东
                }
            }

            bool left = Inside(op, l0, l1, subjectFill, clipFill);
            bool right = Inside(op, r0, r1, subjectFill, clipFill);
            if (left != right)
            {
                boundary.Add(left ? (ed.Lo, ed.Hi) : (ed.Hi, ed.Lo));
            }
        }

        if (boundary.Count == 0)
        {
            return PolygonSet.Empty;
        }

        // 6) 串成简单环，配成外轮廓与孔。
        List<Point2[]> loops = TraceLoops(boundary);
        return Assemble(loops);
    }

    private static bool Inside(BooleanKind op, int w0, int w1, FillRule f0, FillRule f1)
    {
        bool a = f0 == FillRule.NonZero ? w0 != 0 : (w0 & 1) != 0;
        bool b = f1 == FillRule.NonZero ? w1 != 0 : (w1 & 1) != 0;
        return op switch
        {
            BooleanKind.Union => a || b,
            BooleanKind.Difference => a && !b,
            BooleanKind.Intersection => a && b,
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
    }

    private static void AddRings(List<(Point2 A, Point2 B, int Set)> edges, IReadOnlyList<Point2[]> rings, int set)
    {
        foreach (Point2[] ring in rings)
        {
            ArgumentNullException.ThrowIfNull(ring);
            foreach (Point2 p in ring)
            {
                if (!CoordinateDomain.Contains(p))
                {
                    throw SlicingException.Of("E-SLC-INPUT.vertex_domain");
                }
            }

            for (int i = 0; i < ring.Length; i++)
            {
                Point2 a = ring[i], b = ring[i + 1 == ring.Length ? 0 : i + 1];
                if (a != b)
                {
                    edges.Add((a, b, set));
                }
            }
        }
    }

    private static List<(Point2 A, Point2 B, int Set)> SplitAtVertices(List<(Point2 A, Point2 B, int Set)> edges)
    {
        var verts = new List<Point2>(edges.Count * 2);
        foreach ((Point2 a, Point2 b, _) in edges)
        {
            verts.Add(a);
            verts.Add(b);
        }

        StableSort.Sort(verts);
        var unique = new List<Point2>(verts.Count);
        foreach (Point2 v in verts)
        {
            if (unique.Count == 0 || unique[^1] != v)
            {
                unique.Add(v);
            }
        }

        var result = new List<(Point2 A, Point2 B, int Set)>(edges.Count);
        var inserts = new List<Point2>();
        foreach ((Point2 a, Point2 b, int set) in edges)
        {
            inserts.Clear();
            long xLo = Math.Min(a.X, b.X), xHi = Math.Max(a.X, b.X);
            long yLo = Math.Min(a.Y, b.Y), yHi = Math.Max(a.Y, b.Y);
            for (int k = LowerBoundX(unique, xLo); k < unique.Count && unique[k].X <= xHi; k++)
            {
                Point2 v = unique[k];
                if (v.Y < yLo || v.Y > yHi || v == a || v == b)
                {
                    continue;
                }

                if (Predicates.Orient(a, b, v) == 0)
                {
                    inserts.Add(v);
                }
            }

            if (inserts.Count == 0)
            {
                result.Add((a, b, set));
                continue;
            }

            Point2 aa = a, bb = b;
            StableSort.Sort(inserts, Comparer<Point2>.Create((p, q) => Predicates.CompareAlongLine(aa, bb, p, q)));
            Point2 from = a;
            foreach (Point2 v in inserts)
            {
                result.Add((from, v, set));
                from = v;
            }

            result.Add((from, b, set));
        }

        return result;
    }

    private static void CheckNoCrossings(List<UEdge> edges)
    {
        // edges 已按 (Lo, Hi) 排序，Lo.X ≤ Hi.X。
        var active = new List<int>();
        for (int i = 0; i < edges.Count; i++)
        {
            UEdge e = edges[i];
            int w = 0;
            for (int k = 0; k < active.Count; k++)
            {
                if (edges[active[k]].Hi.X >= e.Lo.X)
                {
                    active[w++] = active[k];
                }
            }

            active.RemoveRange(w, active.Count - w);
            long eyLo = Math.Min(e.Lo.Y, e.Hi.Y), eyHi = Math.Max(e.Lo.Y, e.Hi.Y);
            foreach (int j in active)
            {
                UEdge f = edges[j];
                if (Math.Max(f.Lo.Y, f.Hi.Y) < eyLo || Math.Min(f.Lo.Y, f.Hi.Y) > eyHi)
                {
                    continue;
                }

                SegmentRelation rel = Predicates.ClassifySegments(e.Lo, e.Hi, f.Lo, f.Hi);
                if (rel == SegmentRelation.ProperCross)
                {
                    throw SlicingException.Of("E-SLC-BOOLEAN-UNAVAILABLE.crossing");
                }

                bool sharesEndpoint = e.Lo == f.Lo || e.Lo == f.Hi || e.Hi == f.Lo || e.Hi == f.Hi;
                if (rel == SegmentRelation.CollinearOverlap || (rel == SegmentRelation.Touch && !sharesEndpoint))
                {
                    throw new SlicingException("edge splitting left an overlap or T-junction");
                }
            }

            active.Add(i);
        }
    }

    // 在每个顶点，入边接"自入边反方向顺时针转过的第一条出边"：沿实体面边界走，得到的闭合路径在重复顶点处再拆成简单环。
    private static List<Point2[]> TraceLoops(List<(Point2 From, Point2 To)> boundary)
    {
        int n = boundary.Count;
        var order = new int[n];
        for (int i = 0; i < n; i++)
        {
            order[i] = i;
        }

        StableSort.Sort(order, Comparer<int>.Create((a, b) =>
        {
            int c = boundary[a].From.CompareTo(boundary[b].From);
            return c != 0 ? c : CompareAngle(Sub(boundary[a].To, boundary[a].From), Sub(boundary[b].To, boundary[b].From));
        }));

        var used = new bool[n];
        var loops = new List<Point2[]>();
        var walk = new List<Point2>();
        foreach (int start in order)
        {
            if (used[start])
            {
                continue;
            }

            walk.Clear();
            int cur = start;
            do
            {
                used[cur] = true;
                walk.Add(boundary[cur].From);
                cur = NextOut(boundary, order, cur);
                if (cur != start && used[cur])
                {
                    throw new SlicingException("boundary tracing revisited an edge");
                }
            }
            while (cur != start);
            SplitSimple(walk, loops);
        }

        return loops;
    }

    private static int NextOut(List<(Point2 From, Point2 To)> boundary, int[] order, int inEdge)
    {
        Point2 v = boundary[inEdge].To;
        Point2 back = Sub(boundary[inEdge].From, v);
        int lo = 0, hi = order.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (boundary[order[mid]].From < v)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        int first = lo, last = lo;
        while (last < order.Length && boundary[order[last]].From == v)
        {
            last++;
        }

        if (first == last)
        {
            throw new SlicingException("boundary vertex without outgoing edge");
        }

        // 出边按角度逆时针升序；顺时针第一条 = 角度严格小于 back 的最大者，否则（绕回）取角度最大者。
        int chosen = order[last - 1];
        for (int k = last - 1; k >= first; k--)
        {
            if (CompareAngle(Sub(boundary[order[k]].To, v), back) < 0)
            {
                chosen = order[k];
                break;
            }
        }

        return chosen;
    }

    private static void SplitSimple(List<Point2> walk, List<Point2[]> loops)
    {
        var stack = new List<Point2>(walk.Count);
        foreach (Point2 p in walk)
        {
            int at = stack.LastIndexOf(p);
            if (at >= 0)
            {
                loops.Add([.. stack.GetRange(at, stack.Count - at)]);
                stack.RemoveRange(at + 1, stack.Count - at - 1);
            }
            else
            {
                stack.Add(p);
            }
        }

        if (stack.Count >= 3)
        {
            loops.Add([.. stack]);
        }
        else if (stack.Count > 1)
        {
            throw new SlicingException("boundary walk left a degenerate loop");
        }
    }

    private static PolygonSet Assemble(List<Point2[]> loops)
    {
        var outers = new List<(Point2[] Ring, Int128 Area2, BoundingBox2 Box)>();
        var holes = new List<Point2[]>();
        foreach (Point2[] loop in loops)
        {
            Int128 area2 = Predicates.SignedArea2(loop);
            if (area2 > Int128.Zero)
            {
                outers.Add((loop, area2, BoundingBox2.Of(loop)));
            }
            else if (area2 < Int128.Zero)
            {
                holes.Add(loop);
            }
            else
            {
                throw new SlicingException("zero-area boundary loop");
            }
        }

        var holesOf = new List<Point2[]>[outers.Count];
        for (int i = 0; i < outers.Count; i++)
        {
            holesOf[i] = [];
        }

        foreach (Point2[] hole in holes)
        {
            var probe = new Point2(hole[0].X + hole[1].X, hole[0].Y + hole[1].Y); // 二倍坐标，不在任何其他环上
            int best = -1;
            for (int i = 0; i < outers.Count; i++)
            {
                BoundingBox2 b = outers[i].Box;
                if (probe.X < 2 * b.Min.X || probe.X > 2 * b.Max.X || probe.Y < 2 * b.Min.Y || probe.Y > 2 * b.Max.Y)
                {
                    continue;
                }

                if (WindingDoubled(outers[i].Ring, probe) != 0 && (best < 0 || outers[i].Area2 < outers[best].Area2))
                {
                    best = i;
                }
            }

            if (best < 0)
            {
                throw new SlicingException("hole without an enclosing outer ring");
            }

            holesOf[best].Add(hole);
        }

        var polygons = new List<(Point2[] Outer, Point2[][] Holes)>(outers.Count);
        for (int i = 0; i < outers.Count; i++)
        {
            polygons.Add((outers[i].Ring, [.. holesOf[i]]));
        }

        return PolygonSet.Create(polygons);
    }

    /// <summary>环（原坐标）对二倍坐标点 p 的卷绕数；p 不在环上。</summary>
    private static int WindingDoubled(Point2[] ring, Point2 p)
    {
        int w = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            var a = new Point2(2 * ring[i].X, 2 * ring[i].Y);
            Point2 r = ring[i + 1 == ring.Length ? 0 : i + 1];
            var b = new Point2(2 * r.X, 2 * r.Y);
            w += Crossing(a, b, p, upperRule: false);
        }

        return w;
    }

    /// <summary>
    /// 有向边 a→b 对点 p 的向右水平射线的贡献。lowerRule（upperRule = false）：a.y ≤ p.y &lt; b.y 向上 +1、b.y ≤ p.y &lt; a.y 向下 −1；
    /// upperRule：半开区间换为 (ymin, ymax]（对应 p 向下无穷小偏移）。p 不在边上。坐标可为二倍坐标（&lt; 2^34）。
    /// </summary>
    internal static int Crossing(Point2 a, Point2 b, Point2 p, bool upperRule)
    {
        bool up = upperRule ? (a.Y < p.Y && p.Y <= b.Y) : (a.Y <= p.Y && p.Y < b.Y);
        bool down = upperRule ? (b.Y < p.Y && p.Y <= a.Y) : (b.Y <= p.Y && p.Y < a.Y);
        if (!up && !down)
        {
            return 0;
        }

        Int128 cross = (((Int128)b.X - a.X) * ((Int128)p.Y - a.Y)) - (((Int128)b.Y - a.Y) * ((Int128)p.X - a.X));
        if (up)
        {
            return cross > Int128.Zero ? 1 : 0;
        }

        return cross < Int128.Zero ? -1 : 0;
    }

    private static Point2 Sub(Point2 a, Point2 b) => new(a.X - b.X, a.Y - b.Y);

    // 方向按极角逆时针排序（起点 +x 轴，含）：先比较半平面，再比较叉积。
    private static int CompareAngle(Point2 u, Point2 v)
    {
        int hu = u.Y > 0 || (u.Y == 0 && u.X > 0) ? 0 : 1;
        int hv = v.Y > 0 || (v.Y == 0 && v.X > 0) ? 0 : 1;
        if (hu != hv)
        {
            return hu.CompareTo(hv);
        }

        Int128 cross = Math.BigMul(u.X, v.Y) - Math.BigMul(u.Y, v.X);
        return cross > Int128.Zero ? -1 : cross < Int128.Zero ? 1 : 0;
    }

    private static int LowerBoundX(List<Point2> pts, long x)
    {
        int lo = 0, hi = pts.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (pts[mid].X < x)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private readonly record struct UEdge(Point2 Lo, Point2 Hi, int M0, int M1);

    /// <summary>非水平边按 y（二倍坐标）分桶，供中点处的水平射线查询。</summary>
    private sealed class YIndex
    {
        private readonly List<UEdge> edges;
        private readonly long y0;
        private readonly long bucketHeight;
        private readonly int[] start;
        private readonly int[] items;

        public YIndex(List<UEdge> edges)
        {
            this.edges = edges;
            long ymin = long.MaxValue, ymax = long.MinValue;
            int count = 0;
            foreach (UEdge e in edges)
            {
                if (e.Lo.Y == e.Hi.Y)
                {
                    continue;
                }

                ymin = Math.Min(ymin, 2 * Math.Min(e.Lo.Y, e.Hi.Y));
                ymax = Math.Max(ymax, 2 * Math.Max(e.Lo.Y, e.Hi.Y));
                count++;
            }

            if (count == 0)
            {
                y0 = 0;
                bucketHeight = 1;
                start = [0, 0];
                items = [];
                return;
            }

            int buckets = Math.Clamp(count, 1, 1 << 16);
            y0 = ymin;
            bucketHeight = ((ymax - ymin) / buckets) + 1;
            var counts = new int[buckets + 1];
            for (int i = 0; i < edges.Count; i++)
            {
                if (TryRange(edges[i], buckets, out int b0, out int b1))
                {
                    for (int b = b0; b <= b1; b++)
                    {
                        counts[b + 1]++;
                    }
                }
            }

            start = new int[buckets + 1];
            for (int b = 0; b < buckets; b++)
            {
                start[b + 1] = start[b] + counts[b + 1];
            }

            items = new int[start[buckets]];
            var fill = (int[])start.Clone();
            for (int i = 0; i < edges.Count; i++)
            {
                if (TryRange(edges[i], buckets, out int b0, out int b1))
                {
                    for (int b = b0; b <= b1; b++)
                    {
                        items[fill[b]++] = i;
                    }
                }
            }
        }

        public (int W0, int W1) Winding(Point2 p, int exclude, bool upperRule)
        {
            int buckets = start.Length - 1;
            long rel = p.Y - y0;
            if (items.Length == 0 || rel < 0 || rel / bucketHeight >= buckets)
            {
                return (0, 0);
            }

            int b = (int)(rel / bucketHeight);
            int w0 = 0, w1 = 0;
            for (int k = start[b]; k < start[b + 1]; k++)
            {
                int i = items[k];
                if (i == exclude)
                {
                    continue;
                }

                UEdge e = edges[i];
                int c = Crossing(new Point2(2 * e.Lo.X, 2 * e.Lo.Y), new Point2(2 * e.Hi.X, 2 * e.Hi.Y), p, upperRule);
                w0 += c * e.M0;
                w1 += c * e.M1;
            }

            return (w0, w1);
        }

        private bool TryRange(UEdge e, int buckets, out int b0, out int b1)
        {
            b0 = b1 = 0;
            if (e.Lo.Y == e.Hi.Y)
            {
                return false;
            }

            b0 = (int)(((2 * Math.Min(e.Lo.Y, e.Hi.Y)) - y0) / bucketHeight);
            b1 = (int)Math.Min(((2 * Math.Max(e.Lo.Y, e.Hi.Y)) - y0) / bucketHeight, buckets - 1);
            return true;
        }
    }
}
