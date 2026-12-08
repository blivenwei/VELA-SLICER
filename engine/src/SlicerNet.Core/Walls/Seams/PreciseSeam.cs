using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Walls.Seams;

/// <summary>
/// 精确接缝强辅助体〔Lix 3bd21e04 `GCode/PreciseSeam.cpp`；`GCode/SeamPlacer.cpp`〕：
/// 外墙环（逆时针）与本层辅助体截面求交，在交集多边形中找落在外墙环上的连续一段（公共段），按辅助体类型取该段弧长中点（投影回外墙环）、
/// 左端或右端，插入外墙环（1 µm 内有顶点则用该顶点），再在其前后各 1 µm 处各插一点。第一个插入成功的辅助体截面即为本环的结果。
/// 全部坐标为 nm 整数，与原版的缩放坐标同一单位。
/// </summary>
internal static class PreciseSeam
{
    private const double OnPerimeterSq = 2.5;   // 交点落在外墙环上的容差（nm²）
    private const long ToleranceNm = 1000;      // 1 µm
    private const long ToleranceSq = ToleranceNm * ToleranceNm;

    private const double OversampleNm = (double)0.2f / 1e-6; // 增强段加密步长 0.2 mm，原版为单精度常量经 scale_ 换算

    /// <summary>一层上的一个强辅助体截面：类型与截面（逐零件切片）。</summary>
    internal readonly record struct Strong(ScenePartKind Kind, PolygonSet Slice);

    /// <summary>一层上的一个弱辅助体截面：类型（+1 增强、0 中性、−1 阻断）与截面。</summary>
    internal readonly record struct Weak(sbyte Rank, PolygonSet Slice);

    /// <summary>弱辅助体与外墙环的一段：类型与左右边界点（插点后的坐标）。</summary>
    internal readonly record struct WeakSegment(sbyte Rank, Point2 Left, Point2 Right);

    /// <summary>
    /// 按辅助体次序处理，返回插入（或复用）的接缝点；没有可用的公共段时返回 null，环不变。
    /// 截面带孔的辅助体整体跳过（原版"多连通截面"）。
    /// </summary>
    internal static Point2? InsertStrong(List<Point2> ring, IReadOnlyList<Strong> strong)
    {
        if (strong.Count == 0 || ring.Count == 0)
        {
            return null;
        }

        (long minX, long minY, long maxX, long maxY) box = Box(ring);
        foreach (Strong s in strong)
        {
            bool holes = false;
            for (int i = 0; i < s.Slice.Count; i++)
            {
                holes |= s.Slice[i].HoleCount > 0;
            }

            if (holes)
            {
                continue;
            }

            for (int i = 0; i < s.Slice.Count; i++)
            {
                Point2[] outer = s.Slice[i].Outer.ToArray();
                if (!Overlap(box, Box(outer)))
                {
                    continue;
                }

                PolygonSet isect = RegionOps.Intersection(RingInput.FromRings([ring.ToArray()]), FillRule.NonZero, RingInput.FromRings([outer]), FillRule.NonZero, default);
                for (int k = 0; k < isect.Count; k++)
                {
                    Point2[] poly = isect[k].Outer.ToArray();
                    if (Predicates.Orientation(poly) < 0)
                    {
                        Array.Reverse(poly);
                    }

                    if (Segment(poly, ring) is not { } seg)
                    {
                        continue;
                    }

                    (Point2 Pt, int Edge)? target = s.Kind switch
                    {
                        ScenePartKind.PreciseSeamCenter => Center(seg, ring),
                        ScenePartKind.PreciseSeamLeft => (seg[0].Pt, seg[0].Edge),
                        ScenePartKind.PreciseSeamRight => (seg[^1].Pt, seg[^1].Edge),
                        _ => null,
                    };
                    if (target is not { } t || Insert(ring, t.Pt, t.Edge) is not { } at)
                    {
                        continue;
                    }

                    // 先后、再前：先插后一点不改变 at 的下标。
                    Refine(ring, at.Index, +1);
                    Refine(ring, at.Index, -1);
                    return at.Pt;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 弱辅助体：按给定次序（低优先在前）逐个辅助体、逐截面多边形与外墙环求交，每个交集多边形的公共段记为一段（左端、右端）；
    /// 收集完后按弧长从远到近把各段边界点插入外墙环（插不进的段丢弃），再在每个右边界点之后、左边界点之前各加 1 µm 点；
    /// 最后按段的先后给各边定类型（左边界点到右边界点，含右边界点起的那条边），增强边按不超过 0.2 mm 等分加点。
    /// </summary>
    internal static List<WeakSegment> CollectWeak(List<Point2> ring, IReadOnlyList<Weak> weak)
    {
        var segs = new List<(sbyte Rank, Point2 Left, int LeftEdge, Point2 Right, int RightEdge)>();
        if (weak.Count == 0 || ring.Count == 0)
        {
            return [];
        }

        (long minX, long minY, long maxX, long maxY) box = Box(ring);
        Point2[] ringArr = ring.ToArray();
        foreach (Weak w in weak)
        {
            bool holes = false;
            for (int i = 0; i < w.Slice.Count; i++)
            {
                holes |= w.Slice[i].HoleCount > 0;
            }

            if (holes)
            {
                continue;
            }

            for (int i = 0; i < w.Slice.Count; i++)
            {
                Point2[] outer = w.Slice[i].Outer.ToArray();
                if (!Overlap(box, Box(outer)))
                {
                    continue;
                }

                PolygonSet isect = RegionOps.Intersection(RingInput.FromRings([ringArr]), FillRule.NonZero, RingInput.FromRings([outer]), FillRule.NonZero, default);
                for (int k = 0; k < isect.Count; k++)
                {
                    Point2[] poly = isect[k].Outer.ToArray();
                    if (Predicates.Orientation(poly) < 0)
                    {
                        Array.Reverse(poly);
                    }

                    if (Segment(poly, ring) is { } seg)
                    {
                        segs.Add((w.Rank, seg[0].Pt, seg[0].Edge, seg[^1].Pt, seg[^1].Edge));
                    }
                }
            }
        }

        if (segs.Count == 0)
        {
            return [];
        }

        // 边界点按弧长从远到近插入，先插的不移动后插的边号。
        int n = ring.Count;
        var cum = new double[n + 1];
        for (int i = 0; i < n; i++)
        {
            cum[i + 1] = cum[i] + Math.Sqrt(Dist2(ring[(i + 1) % n], ring[i]));
        }

        var order = new List<(int Seg, bool Left, double Arc)>(segs.Count * 2);
        for (int j = 0; j < segs.Count; j++)
        {
            order.Add((j, true, cum[segs[j].LeftEdge] + Math.Sqrt(Dist2(segs[j].Left, ring[segs[j].LeftEdge]))));
            order.Add((j, false, cum[segs[j].RightEdge] + Math.Sqrt(Dist2(segs[j].Right, ring[segs[j].RightEdge]))));
        }

        Collections.StableSort.SortBy(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(order), e => -e.Arc);
        var left = new Point2[segs.Count];
        var right = new Point2[segs.Count];
        var valid = new bool[segs.Count];
        Array.Fill(valid, true);
        foreach ((int j, bool isLeft, double _) in order)
        {
            (Point2 pt, int edge) = isLeft ? (segs[j].Left, segs[j].LeftEdge) : (segs[j].Right, segs[j].RightEdge);
            if (Insert(ring, pt, edge) is { } at)
            {
                if (isLeft)
                {
                    left[j] = at.Pt;
                }
                else
                {
                    right[j] = at.Pt;
                }
            }
            else
            {
                valid[j] = false;
            }
        }

        var result = new List<WeakSegment>(segs.Count);
        for (int j = 0; j < segs.Count; j++)
        {
            if (valid[j])
            {
                result.Add(new WeakSegment(segs[j].Rank, left[j], right[j]));
            }
        }

        // 边界点两侧加点：从后往前扫原有顶点，先加后一点再加前一点，不移动待扫的下标。
        for (int v = ring.Count - 1; v >= 0; v--)
        {
            bool before = false, after = false;
            foreach (WeakSegment g in result)
            {
                before |= ring[v] == g.Left;
                after |= ring[v] == g.Right;
            }

            if (after)
            {
                Refine(ring, v, +1);
            }

            if (before)
            {
                Refine(ring, v, -1);
            }
        }

        // 各边类型按段的先后覆盖；增强边等分加点（份数 ⌈L / 0.2 mm⌉，逐步累加、向零截断）。
        var edgeRank = new sbyte[ring.Count];
        foreach (WeakSegment g in result)
        {
            int li = ring.IndexOf(g.Left), ri = ring.IndexOf(g.Right);
            if (li < 0 || ri < 0)
            {
                continue;
            }

            for (int idx = li; ; idx = (idx + 1) % ring.Count)
            {
                edgeRank[idx] = g.Rank;
                if (idx == ri)
                {
                    break;
                }
            }
        }

        var dense = new List<Point2>(ring.Count * 2);
        for (int i = 0; i < ring.Count; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % ring.Count];
            dense.Add(a);
            if (edgeRank[i] <= 0)
            {
                continue;
            }

            double vx = b.X - a.X, vy = b.Y - a.Y;
            double len = Math.Sqrt((vx * vx) + (vy * vy));
            if (len <= OversampleNm)
            {
                continue;
            }

            int parts = (int)Math.Ceiling(len / OversampleNm);
            double step = len / parts, sx = vx / len * step, sy = vy / len * step;
            double cx = a.X, cy = a.Y;
            for (int j = 1; j < parts; j++)
            {
                cx += sx;
                cy += sy;
                dense.Add(new Point2((long)cx, (long)cy));
            }
        }

        ring.Clear();
        ring.AddRange(dense);
        return result;
    }

    // ---------- 公共段 ----------

    /// <summary>
    /// 公共段：先找交集多边形中第一个与外墙环顶点完全重合的点，从它沿两个方向逐点延伸（先比预期的下一顶点，
    /// 不重合再按投影距离判）；找不到重合点、或全部点都在外墙环上时，改用逐点投影的完整算法。每点带它在外墙环上的边号。
    /// </summary>
    private static List<(Point2 Pt, int Edge)>? Segment(Point2[] isect, List<Point2> ring)
    {
        int ni = isect.Length, np = ring.Count;
        if (ni < 2 || np == 0)
        {
            return null;
        }

        int fi = -1, fp = -1;
        for (int i = 0; i < ni && fi < 0; i++)
        {
            int at = ring.IndexOf(isect[i]);
            if (at >= 0)
            {
                fi = i;
                fp = at;
            }
        }

        if (fi < 0)
        {
            return SegmentFull(isect, ring);
        }

        var fwd = new List<(int I, int Edge)> { (fi, fp) };
        int expect = (fp + 1) % np;
        for (int off = 1; off < ni; off++)
        {
            int i = (fi + off) % ni;
            if (!Follow(isect[i], ring, ref expect, +1, out int edge))
            {
                break;
            }

            fwd.Add((i, edge));
        }

        var back = new List<(int I, int Edge)>();
        expect = (fp + np - 1) % np;
        for (int off = 1; off <= ni - fwd.Count; off++)
        {
            int i = (fi + ni - off) % ni;
            if (!Follow(isect[i], ring, ref expect, -1, out int edge))
            {
                break;
            }

            back.Add((i, edge));
        }

        if (fwd.Count + back.Count == ni)
        {
            return SegmentFull(isect, ring);
        }

        if (fwd.Count + back.Count < 2)
        {
            return null;
        }

        var seg = new List<(Point2 Pt, int Edge)>(fwd.Count + back.Count);
        for (int j = back.Count - 1; j >= 0; j--)
        {
            seg.Add((isect[back[j].I], back[j].Edge));
        }

        foreach ((int i, int edge) in fwd)
        {
            seg.Add((isect[i], edge));
        }

        return seg;
    }

    /// <summary>延伸一步：与预期顶点重合则取该顶点，否则投影距离在容差内取投影所在边；预期顶点随之移到下一个（dir 方向）。</summary>
    private static bool Follow(Point2 pt, List<Point2> ring, ref int expect, int dir, out int edge)
    {
        int np = ring.Count;
        if (pt == ring[expect])
        {
            edge = expect;
            expect = (expect + np + dir) % np;
            return true;
        }

        Point2 proj = Project(ring, pt, out edge);
        if (edge < 0 || Dist2(pt, proj) > OnPerimeterSq)
        {
            return false;
        }

        expect = (edge + np + dir) % np;
        return true;
    }

    /// <summary>
    /// 完整算法：逐点投影，按容差判是否在外墙环上，取点数最多的连续一段（首点可向前绕回）；
    /// 全部点都在外墙环上时按"边中点不在外墙环上"的边把环切开，取最长一段，没有这样的边（辅助体包住外墙环）则无结果。
    /// </summary>
    private static List<(Point2 Pt, int Edge)>? SegmentFull(Point2[] isect, List<Point2> ring)
    {
        int ni = isect.Length;
        var edge = new int[ni];
        var on = new bool[ni];
        for (int i = 0; i < ni; i++)
        {
            Point2 proj = Project(ring, isect[i], out edge[i]);
            on[i] = edge[i] >= 0 && Dist2(isect[i], proj) <= OnPerimeterSq;
        }

        var done = new bool[ni];
        List<int>? longest = null;
        for (int s = 0; s < ni; s++)
        {
            if (done[s] || !on[s])
            {
                continue;
            }

            var run = new List<int>();
            done[s] = true;
            if (s == 0)
            {
                for (int off = 1; off < ni; off++)
                {
                    int i = (ni - off) % ni;
                    if (done[i] || !on[i])
                    {
                        break;
                    }

                    run.Insert(0, i);
                    done[i] = true;
                }
            }

            run.Add(s);
            for (int off = 1; off < ni; off++)
            {
                int i = (s + off) % ni;
                if (done[i] || !on[i])
                {
                    break;
                }

                run.Add(i);
                done[i] = true;
            }

            if (longest is null || run.Count > longest.Count)
            {
                longest = run;
            }
        }

        if (longest is null || longest.Count < 2)
        {
            return null;
        }

        if (longest.Count < ni)
        {
            var seg = new List<(Point2 Pt, int Edge)>(longest.Count);
            foreach (int i in longest)
            {
                seg.Add((isect[i], edge[i]));
            }

            return seg;
        }

        // 边中点按整数除法取（向零截断），容差多 0.5。
        var cuts = new List<int>();
        for (int i = 0; i < ni; i++)
        {
            Point2 a = isect[i], b = isect[(i + 1) % ni];
            var mid = new Point2((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            if (Dist2(mid, Project(ring, mid, out _)) > OnPerimeterSq + 0.5)
            {
                cuts.Add(i);
            }
        }

        if (cuts.Count == 0)
        {
            return null;
        }

        int bestStart = 0, bestLen = 0;
        for (int c = 0; c < cuts.Count; c++)
        {
            int cur = cuts[c], next = cuts[(c + 1) % cuts.Count];
            int len = ((next - cur - 1 + ni) % ni) + 1;
            if (len > bestLen)
            {
                bestLen = len;
                bestStart = (cur + 1) % ni;
            }
        }

        if (bestLen < 2)
        {
            return null;
        }

        var best = new List<(Point2 Pt, int Edge)>(bestLen);
        for (int j = 0; j < bestLen; j++)
        {
            int i = (bestStart + j) % ni;
            best.Add((isect[i], edge[i]));
        }

        return best;
    }

    // ---------- 取点、插点 ----------

    /// <summary>
    /// 公共段弧长中点：在累计弧长恰跨过一半的那条边上线性插值（增量向零截断取整），再投影回外墙环取其边号
    /// （Clipper 可能把几条共线的外墙边并成交集的一条边）。
    /// </summary>
    private static (Point2 Pt, int Edge)? Center(List<(Point2 Pt, int Edge)> seg, List<Point2> ring)
    {
        int n = seg.Count;
        var len = new double[n];
        for (int i = 1; i < n; i++)
        {
            len[i] = len[i - 1] + Math.Sqrt(Dist2(seg[i].Pt, seg[i - 1].Pt));
        }

        double half = len[n - 1] * 0.5;
        int mid = n / 2;
        int a = -1, b = -1;
        if (len[mid] == half)
        {
            a = mid;
            b = (mid + 1) % n;
        }
        else
        {
            for (int i = 0; i < n - 1; i++)
            {
                if (len[i] <= half && half < len[i + 1])
                {
                    a = i;
                    b = i + 1;
                    break;
                }
            }
        }

        if (a < 0)
        {
            return null;
        }

        Point2 p1 = seg[a].Pt, p2 = seg[b].Pt;
        double edgeLen = len[b] - len[a];
        Point2 m = p1;
        if (edgeLen > 0)
        {
            double k = (half - len[a]) / edgeLen;
            m = new Point2(p1.X + (long)(k * (p2.X - p1.X)), p1.Y + (long)(k * (p2.Y - p1.Y)));
        }

        Point2 proj = Project(ring, m, out int edge);
        return edge < 0 ? null : (proj, edge);
    }

    /// <summary>把点插到边 edge（起点下标）上：距边两端 1 µm 内取端点；否则插在边终点之前，末边则追加到表尾（不移动已有下标）。</summary>
    private static (Point2 Pt, int Index)? Insert(List<Point2> ring, Point2 pt, int edge)
    {
        int n = ring.Count;
        if (n < 3)
        {
            return null;
        }

        int end = (edge + 1) % n;
        if (Sq(pt.X - ring[edge].X) + Sq(pt.Y - ring[edge].Y) < ToleranceSq)
        {
            return (ring[edge], edge);
        }

        if (Sq(pt.X - ring[end].X) + Sq(pt.Y - ring[end].Y) < ToleranceSq)
        {
            return (ring[end], end);
        }

        int at = edge == n - 1 ? n : end;
        ring.Insert(at, pt);
        return (pt, at);
    }

    /// <summary>在顶点 index 之后（dir = +1）或之前（−1）1 µm 处插一点：边长不足 2 µm 不插；偏移按单位向量 × 1 µm 向零截断。</summary>
    private static void Refine(List<Point2> ring, int index, int dir)
    {
        int n = ring.Count;
        if (n < 3)
        {
            return;
        }

        int s = dir == 1 ? index : (index + n - 1) % n;
        int e = dir == 1 ? (index + 1) % n : index;
        double vx = ring[e].X - ring[s].X, vy = ring[e].Y - ring[s].Y;
        double l = Math.Sqrt((vx * vx) + (vy * vy));
        if (l < 2.0 * ToleranceNm)
        {
            return;
        }

        long ox = (long)(ToleranceNm * (vx / l)), oy = (long)(ToleranceNm * (vy / l));
        Point2 q = dir == 1 ? new Point2(ring[s].X + ox, ring[s].Y + oy) : new Point2(ring[e].X - ox, ring[e].Y - oy);
        ring.Insert(s == n - 1 ? n : e, q);
    }

    // ---------- 工具 ----------

    /// <summary>
    /// 点到闭合环的最近点与边号〔Lix `Polygon.cpp` point_projection〕：逐边依次比较起点、终点与垂足（垂足四舍五入到整数），
    /// 严格更近才替换；落在顶点上时边号为该顶点下标，落在边内为边起点下标。
    /// </summary>
    private static Point2 Project(List<Point2> ring, Point2 pt, out int edge)
    {
        edge = -1;
        Point2 proj = pt;
        double dmin = double.MaxValue;
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            Point2 p0 = ring[i], p1 = ring[i + 1 == n ? 0 : i + 1];
            double d = Math.Sqrt(Dist2(pt, p0));
            if (d < dmin)
            {
                dmin = d;
                proj = p0;
                edge = i;
            }

            d = Math.Sqrt(Dist2(pt, p1));
            if (d < dmin)
            {
                dmin = d;
                proj = p1;
                edge = (i + 1) % n;
            }

            double vx = p1.X - p0.X, vy = p1.Y - p0.Y;
            double div = (vx * vx) + (vy * vy);
            if (div > 0)
            {
                double t = ((vx * (pt.X - p0.X)) + (vy * (pt.Y - p0.Y))) / div;
                if (t > 0 && t < 1)
                {
                    var foot = new Point2((long)Math.Floor(p0.X + (t * vx) + 0.5), (long)Math.Floor(p0.Y + (t * vy) + 0.5));
                    d = Math.Sqrt(Dist2(pt, foot));
                    if (d < dmin)
                    {
                        dmin = d;
                        proj = foot;
                        edge = i;
                    }
                }
            }
        }

        return proj;
    }

    private static double Dist2(Point2 a, Point2 b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    private static long Sq(long v) => v * v;

    private static (long, long, long, long) Box(IReadOnlyList<Point2> pts)
    {
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        foreach (Point2 p in pts)
        {
            x0 = Math.Min(x0, p.X);
            y0 = Math.Min(y0, p.Y);
            x1 = Math.Max(x1, p.X);
            y1 = Math.Max(y1, p.Y);
        }

        return (x0, y0, x1, y1);
    }

    /// <summary>包围盒相交（相接也算）。</summary>
    private static bool Overlap((long X0, long Y0, long X1, long Y1) a, (long X0, long Y0, long X1, long Y1) b) =>
        a.X0 <= b.X1 && b.X0 <= a.X1 && a.Y0 <= b.Y1 && b.Y0 <= a.Y1;
}
