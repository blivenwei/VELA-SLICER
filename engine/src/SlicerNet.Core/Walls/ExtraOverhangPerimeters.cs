using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls;

/// <summary>
/// 悬垂额外外墙，照原版行为自写〔Lix PerimeterGenerator.cpp：generate_extra_perimeters_over_overhangs 等〕。对一个岛的填充区：悬空部分（填充区 − 下一层界线 L）若不能靠两侧锚固架桥，
/// 就从锚固区起逐圈内缩出开放折线，窄处以中轴线补线；返回各悬空块的折线（按原版次序）与被这些线占去、要从填充区扣掉的区域。纯函数；坐标 nm。
/// </summary>
internal static class ExtraOverhangPerimeters
{
    /// <summary>原版 EXTERNAL_INFILL_MARGIN = 3 mm。</summary>
    private const long ExternalInfillMarginNm = 3_000_000;

    /// <summary>原版 SCALED_EPSILON = scale_(1e-4)。</summary>
    private const long ScaledEpsilonNm = 100;

    /// <summary>逐圈内缩的保险上限（原版没有；每圈至少缩一个线距，正常几何远到不了，只防止退化输入下不收敛）。</summary>
    private const int MaxLoops = 4096;

    internal readonly record struct Result(List<Point2[]> Paths, PolygonSet Filled);

    /// <param name="infillArea">本岛填充区（原版 infill_exp）。</param>
    /// <param name="lower">下一层界线 L = U⁻ ⊕ n/2（原版 lower_slices_polygons()）。</param>
    /// <param name="lowerTree">L 的边树（有向距离：内负外正）。</param>
    /// <param name="perimeterCount">`wall_loops`。</param>
    /// <param name="s">悬垂流量线距（nm）。</param>
    /// <param name="w">悬垂流量线宽（nm）。</param>
    public static Result Generate(PolygonSet infillArea, PolygonSet lower, EdgeTree lowerTree, int perimeterCount, long s, long w, in RegionOptions ro, CancellationToken ct, Point2 frameOrigin = default)
    {
        ArgumentNullException.ThrowIfNull(infillArea);
        ArgumentNullException.ThrowIfNull(lower);
        ArgumentNullException.ThrowIfNull(lowerTree);
        var paths = new List<Point2[]>();
        if (infillArea.Count == 0)
        {
            return new Result(paths, PolygonSet.Empty);
        }

        var miter = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
        var square = new OffsetOptions { Join = JoinKind.Square, Region = ro }; // EXTRA_PERIMETER_OFFSET_PARAMETERS（只用于 inset_anchors）

        long anchorsSize = Math.Min(ExternalInfillMarginNm, s * (perimeterCount + 1L));
        PolygonSet overhangs = Diff(infillArea, lower, ro);
        if (overhangs.Count == 0)
        {
            return new Result(paths, PolygonSet.Empty);
        }

        PolygonSet anchors = Inter(infillArea, lower, ro);
        PolygonSet insetAnchors = Diff(anchors, Off(overhangs, anchorsSize + (0.1 * w), square), ro);
        PolygonSet insetOverhangArea = Diff(infillArea, insetAnchors, ro);

        var leftUnfilled = new List<Point2[]>();
        for (int piece = 0; piece < insetOverhangArea.Count; piece++)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet toCover = PolygonSet.Create([insetOverhangArea[piece]]);
            PolygonSet expandedToCover = Off(toCover, 1.1 * s, miter);
            PolygonSet shrinkedToCover = Off(toCover, -0.1 * s, miter);

            PolygonSet realOverhang = Inter(toCover, overhangs, ro);
            if (realOverhang.Count == 0)
            {
                AddRings(leftUnfilled, toCover);
                continue;
            }

            var region = new List<Point2[]>();
            PolygonSet anchoring = Inter(expandedToCover, insetAnchors, ro);
            PolygonSet perimeterPolygon = Off(Union([Off(toCover, 0.1 * s, miter), anchoring], ro), -0.6 * s, miter);

            PolygonSet hull = ConvexHullOf(anchoring);
            double unbridgeableArea = Area(hull.Count == 0 ? realOverhang : Diff(realOverhang, hull, ro));
            double unsupportedDist = UnsupportedDistance(realOverhang, anchors, miter, ro);

            if (unbridgeableArea < 0.2 * Area(realOverhang) && unsupportedDist < TotalLength(realOverhang) * 0.2)
            {
                AddRings(leftUnfilled, toCover);
                continue;
            }

            // 逐圈出线。
            int continuationLoops = 2;
            for (int guard = 0; continuationLoops >= 0 && guard < MaxLoops; guard++)
            {
                ct.ThrowIfCancellationRequested();
                PolygonSet prev = perimeterPolygon;
                List<Point2[]> perimeter = Clip(ClosedRings(perimeterPolygon), shrinkedToCover, ClipKeep.Inside, ro);

                // 先看内缩后是否为空：为空说明这一圈已放不下整圈，先补单线宽间隙。
                perimeterPolygon = Union([perimeterPolygon, anchoring], ro);
                perimeterPolygon = Inter(Off(perimeterPolygon, -s, miter), expandedToCover, ro);

                if (perimeterPolygon.Count == 0)
                {
                    PolygonSet shrinked = Inter(Off(prev, -0.3 * s, miter), expandedToCover, ro);
                    if (shrinked.Count > 0)
                    {
                        Append(region, Reconnect(perimeter, s));
                    }

                    PolygonSet gap = shrinked.Count == 0 ? Off(prev, 0.5 * s, miter) : shrinked;
                    var fills = new List<Point2[]>();
                    foreach (Geo.SegmentVoronoi.ThickPolyline t in Infill.GapFill.Medial(gap, 0.75 * w, 3.0 * s, 0, ro, ct, frameOrigin))
                    {
                        fills.Add(t.Points);
                    }

                    if (fills.Count > 0)
                    {
                        fills = Clip(fills, shrinkedToCover, ClipKeep.Inside, ro);
                        Append(region, Reconnect(fills, s));
                    }

                    break;
                }

                Append(region, Reconnect(perimeter, s));

                if (Inter(perimeterPolygon, realOverhang, ro).Count == 0)
                {
                    continuationLoops--;
                }

                if (Same(prev, perimeterPolygon))
                {
                    break;
                }
            }

            perimeterPolygon = Off(perimeterPolygon, 0.5 * s, miter);
            perimeterPolygon = Union([perimeterPolygon, anchoring], ro);
            AddRings(leftUnfilled, perimeterPolygon);

            if (region.Count > 0)
            {
                region = OrderRegion(region, lower, lowerTree, s, ro);
            }

            paths.AddRange(region);
        }

        PolygonSet left = leftUnfilled.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(leftUnfilled), FillRule.NonZero, ro);
        return new Result(paths, Diff(insetOverhangArea, left, ro));
    }

    /// <summary>一块的收尾：首条若首尾重合（闭合）且与 L 相交，按原版的比较写法旋转，否则整块倒序；锚定（首点或末点在 L 内）的在前稳定划分；再按原版排序。</summary>
    private static List<Point2[]> OrderRegion(List<Point2[]> region, PolygonSet lower, EdgeTree lowerTree, long s, in RegionOptions ro)
    {
        Point2[] front = region[0];
        bool closedAnchored = front[0] == front[^1] && Clip([front], lower, ClipKeep.Inside, ro).Count > 0;
        if (!closedAnchored)
        {
            region.Reverse();
        }
        else
        {
            // 原版 `if (double d = dist < min_dist)`：d 取比较结果（0 / 1），结果是最后一个有向距离 < 1 的点（无则 0）。
            int minIdx = 0;
            double minDist = double.MaxValue;
            for (int i = 0; i < front.Length; i++)
            {
                double dist = lowerTree.SignedDistance(front[i].X, front[i].Y);
                if (dist < minDist)
                {
                    minDist = 1.0;
                    minIdx = i;
                }
            }

            if (minIdx > 0)
            {
                var rotated = new Point2[front.Length];
                Array.Copy(front, minIdx, rotated, 0, front.Length - minIdx);
                Array.Copy(front, 0, rotated, front.Length - minIdx, minIdx);
                region[0] = rotated;
            }
        }

        var anchored = new List<Point2[]>(region.Count);
        var floating = new List<Point2[]>();
        foreach (Point2[] p in region)
        {
            bool a = lowerTree.SignedDistance(p[0].X, p[0].Y) <= 0 || lowerTree.SignedDistance(p[^1].X, p[^1].Y) <= 0;
            (a ? anchored : floating).Add(p);
        }

        int firstUnanchored = anchored.Count;
        anchored.AddRange(floating);
        return Sort(anchored, firstUnanchored, s);
    }

    /// <summary>
    /// 原版 `sort_extra_perimeters`：两路径相距 &lt; 1.5·s 即有依赖（后者依赖前者）；锚定的视为已处理，未锚定的若有已处理依赖则把未处理依赖反挂；
    /// 从首条首点起按最近端点贪心（只取依赖已清的，严格小于、先首点后末点）；首尾距 &lt; 2·s 的相邻路径首尾相接合并；删去长度 ≤ 3·s 的。
    /// </summary>
    internal static List<Point2[]> Sort(List<Point2[]> paths, int firstUnanchored, long s)
    {
        int n = paths.Count;
        if (n == 0)
        {
            return [];
        }

        var deps = new HashSet<int>[n];
        for (int i = 0; i < n; i++)
        {
            deps[i] = [];
            for (int j = 0; j < i; j++)
            {
                if (Touch(paths[i], paths[j], s * 1.5))
                {
                    deps[i].Add(j);
                }
            }
        }

        var processed = new bool[n];
        for (int i = 0; i < firstUnanchored; i++)
        {
            processed[i] = true;
        }

        for (int round = firstUnanchored; round < n; round++)
        {
            bool change = false;
            for (int i = firstUnanchored; i < n; i++)
            {
                if (processed[i])
                {
                    continue;
                }

                bool anyProcessed = false;
                foreach (int dep in deps[i])
                {
                    anyProcessed |= processed[dep];
                }

                if (!anyProcessed)
                {
                    continue;
                }

                var unprocessed = new List<int>();
                foreach (int dep in deps[i])
                {
                    if (!processed[dep])
                    {
                        unprocessed.Add(dep);
                    }
                }

                foreach (int dep in unprocessed)
                {
                    deps[dep].Add(i);
                    deps[i].Remove(dep);
                }

                processed[i] = true;
                change = true;
            }

            if (!change)
            {
                break;
            }
        }

        var used = new bool[n];
        var sorted = new List<Point2[]>(n);
        Point2 cur = paths[0][0];
        while (true)
        {
            int next = -1;
            bool reverse = false;
            double best = double.MaxValue;
            for (int i = 0; i < n; i++)
            {
                if (used[i] || deps[i].Count != 0)
                {
                    continue;
                }

                double da = Sq(paths[i][0], cur);
                if (da < best)
                {
                    best = da;
                    next = i;
                    reverse = false;
                }

                double db = Sq(paths[i][^1], cur);
                if (db < best)
                {
                    best = db;
                    next = i;
                    reverse = true;
                }
            }

            if (next < 0)
            {
                break;
            }

            Point2[] path = (Point2[])paths[next].Clone();
            if (reverse)
            {
                Array.Reverse(path);
            }

            sorted.Add(path);
            used[next] = true;
            cur = path[^1];
            for (int i = 0; i < n; i++)
            {
                deps[i].Remove(next);
            }
        }

        var reconnected = new List<List<Point2>>(sorted.Count);
        double limit2 = (double)s * s * 4.0;
        foreach (Point2[] path in sorted)
        {
            if (reconnected.Count > 0 && Sq(reconnected[^1][^1], path[0]) < limit2)
            {
                reconnected[^1].AddRange(path);
            }
            else
            {
                reconnected.Add([.. path]);
            }
        }

        var filtered = new List<Point2[]>(reconnected.Count);
        foreach (List<Point2> p in reconnected)
        {
            if (Length(p) > 3.0 * s)
            {
                filtered.Add([.. p]);
            }
        }

        return filtered;
    }

    internal static List<Point2[]> Reconnect(List<Point2[]> polylines, long limit)
    {
        int n = polylines.Count;
        var slots = new List<Point2>?[n];
        for (int i = 0; i < n; i++)
        {
            slots[i] = polylines[i].Length == 0 ? null : [.. polylines[i]];
        }

        double l2 = (double)limit * limit;
        for (int a = 0; a < n; a++)
        {
            if (slots[a] is not { } b0)
            {
                continue;
            }

            List<Point2> baseLine = b0;
            for (int b = a + 1; b < n; b++)
            {
                if (slots[b] is not { } next)
                {
                    continue;
                }

                if (Sq(baseLine[^1], next[0]) < l2)
                {
                    AppendPolyline(baseLine, next);
                    slots[b] = null;
                }
                else if (Sq(baseLine[^1], next[^1]) < l2)
                {
                    for (int k = next.Count - 1; k >= 0; k--)
                    {
                        baseLine.Add(next[k]);
                    }

                    slots[b] = null;
                }
                else if (Sq(baseLine[0], next[^1]) < l2)
                {
                    AppendPolyline(next, baseLine);
                    baseLine = next;
                    baseLine.Reverse();
                    slots[a] = baseLine;
                    slots[b] = null;
                }
                else if (Sq(baseLine[0], next[0]) < l2)
                {
                    baseLine.Reverse();
                    AppendPolyline(baseLine, next);
                    baseLine.Reverse();
                    slots[b] = null;
                }
            }
        }

        var result = new List<Point2[]>();
        foreach (List<Point2>? p in slots)
        {
            if (p is not null)
            {
                result.Add([.. p]);
            }
        }

        return result;
    }

    /// <summary>原版 `Polyline::append(Polyline)`：源不足 2 点不接；目标为空时取源；否则源首点与目标末点相同则略去后接上。</summary>
    private static void AppendPolyline(List<Point2> dst, List<Point2> src)
    {
        if (src.Count < 2)
        {
            return;
        }

        if (dst.Count == 0)
        {
            dst.AddRange(src);
            return;
        }

        if (dst[^1] != src[0])
        {
            dst.Add(src[0]);
        }

        for (int k = 1; k < src.Count; k++)
        {
            dst.Add(src[k]);
        }
    }

    /// <summary>
    /// 原版 `detect_bridging_direction(to_cover, anchors)` 的第二个返回值（未支撑端距离）：悬空区 = to_cover − anchors，浮边 = 其边界在 anchors ⊕ 100 nm 之外的部分；
    /// 没有浮边为 0；否则对各浮边法向（按 ⌈atan2·1000⌉ 去重，先到者留）求 Σ|浮边向量 · 法向|，取最小。
    /// </summary>
    private static double UnsupportedDistance(PolygonSet toCover, PolygonSet anchorsArea, in OffsetOptions miter, in RegionOptions ro)
    {
        PolygonSet overhangArea = Diff(toCover, anchorsArea, ro);
        List<Point2[]> floating = Clip(ClosedRings(overhangArea), Off(anchorsArea, ScaledEpsilonNm, miter), ClipKeep.Outside, ro);
        var lines = new List<(double X, double Y)>();
        var keys = new HashSet<double>();
        var dirs = new List<(double X, double Y)>();
        foreach (Point2[] pl in floating)
        {
            for (int i = 1; i < pl.Length; i++)
            {
                double dx = (double)pl[i].X - pl[i - 1].X;
                double dy = (double)pl[i].Y - pl[i - 1].Y;
                lines.Add((dx, dy));
                double nx = dy;
                double ny = -dx;
                double len = Math.Sqrt((nx * nx) + (ny * ny));
                if (len > 0)
                {
                    nx /= len;
                    ny /= len;
                }

                if (keys.Add(Math.Ceiling(Math.Atan2(ny, nx) * 1000.0)))
                {
                    dirs.Add((nx, ny));
                }
            }
        }

        if (lines.Count == 0)
        {
            return 0;
        }

        double minCost = double.MaxValue;
        foreach ((double x, double y) in dirs)
        {
            double cost = 0;
            foreach ((double lx, double ly) in lines)
            {
                cost += Math.Abs((lx * x) + (ly * y));
            }

            minCost = Math.Min(minCost, cost);
        }

        return minCost;
    }

    /// <summary>原版 `paths_touch`：一条的任一点到另一条的距离 &lt; limit（双向）。</summary>
    private static bool Touch(Point2[] a, Point2[] b, double limit) => AnyPointNear(a, b, limit) || AnyPointNear(b, a, limit);

    private static bool AnyPointNear(Point2[] pts, Point2[] line, double limit)
    {
        if (line.Length < 2)
        {
            return false;
        }

        foreach (Point2 p in pts)
        {
            for (int i = 1; i < line.Length; i++)
            {
                if (PointSegment(p, line[i - 1], line[i]) < limit)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static double PointSegment(Point2 p, Point2 a, Point2 b)
    {
        double vx = (double)b.X - a.X;
        double vy = (double)b.Y - a.Y;
        double wx = (double)p.X - a.X;
        double wy = (double)p.Y - a.Y;
        double l2 = (vx * vx) + (vy * vy);
        double t = l2 > 0 ? Math.Clamp(((wx * vx) + (wy * vy)) / l2, 0, 1) : 0;
        double ex = wx - (t * vx);
        double ey = wy - (t * vy);
        return Math.Sqrt((ex * ex) + (ey * ey));
    }

    private static double Sq(Point2 a, Point2 b)
    {
        double dx = (double)a.X - b.X;
        double dy = (double)a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    private static double Length(List<Point2> p)
    {
        double len = 0;
        for (int i = 1; i < p.Count; i++)
        {
            len += Math.Sqrt(Sq(p[i - 1], p[i]));
        }

        return len;
    }

    /// <summary>只收 ≥ 2 点的折线（原版 extrusion_paths_append 只收 is_valid）。</summary>
    private static void Append(List<Point2[]> region, List<Point2[]> polylines)
    {
        foreach (Point2[] p in polylines)
        {
            if (p.Length >= 2)
            {
                region.Add(p);
            }
        }
    }

    /// <summary>多边形集各环（外环在前、孔随后）作首尾重合的折线（原版 to_polylines(Polygons)）。</summary>
    private static List<Point2[]> ClosedRings(PolygonSet set)
    {
        var result = new List<Point2[]>();
        for (int i = 0; i < set.Count; i++)
        {
            foreach (Point2[] ring in set[i].Rings())
            {
                var closed = new Point2[ring.Length + 1];
                Array.Copy(ring, closed, ring.Length);
                closed[^1] = ring[0];
                result.Add(closed);
            }
        }

        return result;
    }

    private static void AddRings(List<Point2[]> into, PolygonSet set)
    {
        for (int i = 0; i < set.Count; i++)
        {
            into.AddRange(set[i].Rings());
        }
    }

    private static List<Point2[]> Clip(List<Point2[]> lines, PolygonSet clip, ClipKeep keep, in RegionOptions ro)
    {
        var result = new List<Point2[]>();
        if (lines.Count == 0)
        {
            return result;
        }

        if (clip.Count == 0)
        {
            if (keep == ClipKeep.Outside)
            {
                result.AddRange(lines);
            }

            return result;
        }

        PolylineSet r = RegionOps.ClipPolylines(PolylineInput.FromLines(lines), RingInput.FromSet(clip), FillRule.NonZero, keep, ro);
        for (int i = 0; i < r.Count; i++)
        {
            result.Add(r[i].ToArray());
        }

        return result;
    }

    private static PolygonSet ConvexHullOf(PolygonSet set)
    {
        var pts = new List<Point2>();
        for (int i = 0; i < set.Count; i++)
        {
            foreach (Point2[] ring in set[i].Rings())
            {
                pts.AddRange(ring);
            }
        }

        if (pts.Count < 3)
        {
            return PolygonSet.Empty;
        }

        Point2[] hull = Slicing.SlicePreparation.ConvexHull(pts);
        return hull.Length < 3 ? PolygonSet.Empty : PolygonSet.Create([(hull, Array.Empty<Point2[]>())]);
    }

    private static double Area(PolygonSet set) => (double)set.Area2() / 2.0;

    private static double TotalLength(PolygonSet set)
    {
        double len = 0;
        foreach (Point2[] ring in ClosedRings(set))
        {
            for (int i = 1; i < ring.Length; i++)
            {
                len += Math.Sqrt(Sq(ring[i - 1], ring[i]));
            }
        }

        return len;
    }

    private static bool Same(PolygonSet a, PolygonSet b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (Polygon.Compare(a[i], b[i]) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static PolygonSet Off(PolygonSet s, double delta, in OffsetOptions oo)
    {
        if (s.Count == 0)
        {
            return s;
        }

        long d = (long)Math.Floor(delta + 0.5);
        return d == 0 ? s : RegionOps.Offset(RingInput.FromSet(s), d, oo);
    }

    private static PolygonSet Inter(PolygonSet a, PolygonSet b, in RegionOptions ro) =>
        a.Count == 0 || b.Count == 0 ? PolygonSet.Empty : RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, ro);

    private static PolygonSet Diff(PolygonSet a, PolygonSet b, in RegionOptions ro) =>
        a.Count == 0 || b.Count == 0 ? a : RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, ro);

    private static PolygonSet Union(PolygonSet[] sets, in RegionOptions ro)
    {
        var rings = new List<Point2[]>();
        foreach (PolygonSet s in sets)
        {
            AddRings(rings, s);
        }

        return rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, ro);
    }
}
