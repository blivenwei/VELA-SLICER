using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 一份避免跨墙空驶的边界：闭合环（外轮廓逆时针、孔顺时针，内法向指向可走区域）、各环顶点的 float 弧长参数与 1 mm 边网格
/// 〔照 Lix `GCode/AvoidCrossingPerimeters.cpp` init_boundary〕。只读。
/// </summary>
internal sealed class CrossingBoundary
{
    private const long ScaledEpsilon = 100;

    /// <summary>由闭合环（外轮廓逆时针、孔顺时针，不重复首点）建边界。</summary>
    internal CrossingBoundary(Point2[][] rings)
    {
        Rings = rings;
        Params = new float[rings.Length][];
        for (int r = 0; r < rings.Length; r++)
        {
            Params[r] = CrossingInnerOffset.Params(rings[r]);
        }

        Grid = new CrossingEdgeGrid(rings);
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2[] ring in rings)
        {
            foreach (Point2 p in ring)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        Bounds = (minX, minY, maxX, maxY);
    }

    /// <summary>没有环。</summary>
    public static CrossingBoundary Empty { get; } = new([]);

    public Point2[][] Rings { get; }

    /// <summary>各环顶点的累计弧长（float），末元素为周长。</summary>
    public float[][] Params { get; }

    public CrossingEdgeGrid Grid { get; }

    /// <summary>全部环的外包盒（空时 Min &gt; Max）。</summary>
    public (long MinX, long MinY, long MaxX, long MaxY) Bounds { get; }

    public bool IsEmpty => Rings.Length == 0;

    public static CrossingBoundary Of(PolygonSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (set.Count == 0)
        {
            return Empty;
        }

        var rings = new List<Point2[]>();
        for (int i = 0; i < set.Count; i++)
        {
            rings.AddRange(set[i].Rings());
        }

        return new CrossingBoundary([.. rings]);
    }

    private readonly record struct Intersection(int Border, int Line, Point2 Point, float Distance, bool DoNotRemove);

    private readonly record struct ClosestLine(int Border, int Line, Point2 Point);

    private readonly record struct TravelPoint(Point2 Point, int Border, bool DoNotRemove);

    /// <summary>
    /// 原版 avoid_perimeters_inner：起止线段与边界求交、补近边点、沿短的一侧绕行、再简化。返回折线（首末为实际用的起止点）
    /// 与交点数。<paramref name="perimeterSpacing"/> 为本层周长间距（float，nm）。
    /// </summary>
    public (List<Point2> Path, int Intersections) AvoidInner(Point2 startPoint, Point2 endPoint, float perimeterSpacing)
    {
        Point2 start = startPoint, end = endPoint;
        List<Intersection> xs = AllIntersections(start, end);
        double dirX = end.X - (double)start.X, dirY = end.Y - (double)start.Y;
        if (xs.Count == 0)
        {
            // 内缩使起止线段不与边界相交时，在 1.5 倍周长间距内找离起止点最近的边界点，沿新线段两端外推 SCALED_EPSILON 再求一次。
            double radius = 1.5 * perimeterSpacing;
            List<ClosestLine> toStart = ClosestLines(start, radius);
            List<ClosestLine> toEnd = ClosestLines(end, radius);
            if (!(toStart.Count == 0 && toEnd.Count == 0))
            {
                Point2 ns = toStart.Count == 0 ? start : toStart[0].Point;
                Point2 ne = toEnd.Count == 0 ? end : toEnd[0].Point;
                dirX = ne.X - (double)ns.X;
                dirY = ne.Y - (double)ns.Y;
                double len = Math.Sqrt((dirX * dirX) + (dirY * dirY));
                double ux = len == 0 ? 0 : dirX / len, uy = len == 0 ? 0 : dirY / len;
                ns = new Point2(ns.X - (long)(ux * ScaledEpsilon), ns.Y - (long)(uy * ScaledEpsilon));
                ne = new Point2(ne.X + (long)(ux * ScaledEpsilon), ne.Y + (long)(uy * ScaledEpsilon));
                xs = AllIntersections(ns, ne);
                if (xs.Count > 0)
                {
                    start = ns;
                    end = ne;
                }
            }
        }

        for (int i = 0; i < xs.Count; i++)
        {
            Intersection x = xs[i];
            xs[i] = x with { Distance = Params[x.Border][x.Line] + FloatNorm(x.Point, Rings[x.Border][x.Line]) };
        }

        // 沿线段方向排序（原版 std::sort 不稳定；等值时按边界号、边号）。
        double sx = dirX, sy = dirY;
        StableSort.Sort(xs, Comparer<Intersection>.Create((l, r) =>
        {
            double d = ((r.Point.X - (double)l.Point.X) * sx) + ((r.Point.Y - (double)l.Point.Y) * sy);
            if (d > 0)
            {
                return -1;
            }

            if (d < 0)
            {
                return 1;
            }

            int c;

            c = l.Border.CompareTo(r.Border);
            return c != 0 ? c : l.Line.CompareTo(r.Line);
        }));

        xs = ExtendForClosestLines(xs, start, end, 2.0f * perimeterSpacing);
        var result = new List<TravelPoint> { new(start, -1, false) };
        for (int f = 0; f < xs.Count; f++)
        {
            Intersection first = xs[f];
            Point2[] poly = Rings[first.Border];
            int n = poly.Length;
            int second = -1;
            for (int k = xs.Count - 1; k > f; k--)
            {
                if (xs[k].Border == first.Border)
                {
                    second = k;
                    break;
                }
            }

            result.Add(new TravelPoint(MiddlePointOffset(poly, first.Line, first.Line + 1 == n ? 0 : first.Line + 1, first.Point, ScaledEpsilon), first.Border, first.DoNotRemove));
            if (second < 0)
            {
                continue;
            }

            Intersection last = xs[second];
            if (ShortestForward(first, last, Params[first.Border][^1]))
            {
                for (int line = first.Line; line != last.Line; line = line + 1 < n ? line + 1 : 0)
                {
                    result.Add(new TravelPoint(VertexOffset(poly, line + 1 == n ? 0 : line + 1, ScaledEpsilon), first.Border, false));
                }
            }
            else
            {
                for (int line = first.Line; line != last.Line; line = line - 1 >= 0 ? line - 1 : n - 1)
                {
                    result.Add(new TravelPoint(VertexOffset(poly, line, ScaledEpsilon), first.Border, false));
                }
            }

            result.Add(new TravelPoint(MiddlePointOffset(poly, last.Line, last.Line >= n - 1 ? 0 : last.Line + 1, last.Point, ScaledEpsilon), last.Border, last.DoNotRemove));
            f = second;
        }

        result.Add(new TravelPoint(end, -1, false));
        if (xs.Count > 0)
        {
            result = Simplify(result);
        }

        var path = new List<Point2>(result.Count);
        foreach (TravelPoint t in result)
        {
            path.Add(t.Point);
        }

        return (path, xs.Count);
    }

    /// <summary>折线是否与边界任一边有公共点（原版 FirstIntersectionVisitor，逐段）。</summary>
    public bool AnySegmentTouches(Point2 a, Point2 b)
    {
        foreach (int e in Grid.EdgesAlong(a, b))
        {
            (Point2 p, Point2 q) = Grid.Segment(e);
            if (SegmentsIntersect(p, q, a, b))
            {
                return true;
            }
        }

        return false;
    }

    // 原版 AllIntersectionsVisitor：每条边至多一个交点，Line::intersection（平行或共线不算，端点含），交点为 a + t·v 向零截断。
    private List<Intersection> AllIntersections(Point2 a, Point2 b)
    {
        var result = new List<Intersection>();
        double v1x = b.X - (double)a.X, v1y = b.Y - (double)a.Y;
        foreach (int e in Grid.EdgesAlong(a, b))
        {
            (Point2 p, Point2 q) = Grid.Segment(e);
            double v2x = q.X - (double)p.X, v2y = q.Y - (double)p.Y;
            double denom = (v1x * v2y) - (v1y * v2x);
            if (Math.Abs(denom) < 1e-4)
            {
                continue;
            }

            double v12x = a.X - (double)p.X, v12y = a.Y - (double)p.Y;
            double t1 = ((v2x * v12y) - (v2y * v12x)) / denom;
            double t2 = ((v1x * v12y) - (v1y * v12x)) / denom;
            if (t1 >= 0 && t1 <= 1.0 && t2 >= 0 && t2 <= 1.0)
            {
                result.Add(new Intersection(Grid.RingOf(e), Grid.LineOf(e), new Point2((long)(a.X + (t1 * v1x)), (long)(a.Y + (t1 * v1y))), 0, false));
            }
        }

        return result;
    }

    // 原版 get_closest_lines_in_radius：半径内（float 平方）的边与边上最近点，按距离升序（等值时按边界号、边号）。
    private List<ClosestLine> ClosestLines(Point2 center, double radius)
    {
        float r = (float)radius;
        double max2 = r * r;
        long rv = (long)r;
        var result = new List<(ClosestLine Line, double D2)>();
        foreach (int e in Grid.EdgesInBox(center.X - rv, center.Y - rv, center.X + rv, center.Y + rv))
        {
            (Point2 a, Point2 b) = Grid.Segment(e);
            (double d2, Point2 foot) = DistanceSquared(a, b, center);
            if (d2 <= max2)
            {
                double fx = center.X - (double)foot.X, fy = center.Y - (double)foot.Y;
                result.Add((new ClosestLine(Grid.RingOf(e), Grid.LineOf(e), foot), (fx * fx) + (fy * fy)));
            }
        }

        StableSort.Sort(result, Comparer<(ClosestLine Line, double D2)>.Create((l, q) =>
        {
            int c = l.D2.CompareTo(q.D2);
            if (c != 0)
            {
                return c;
            }

            c = l.Line.Border.CompareTo(q.Line.Border);
            return c != 0 ? c : l.Line.Line.CompareTo(q.Line.Line);
        }));
        var lines = new List<ClosestLine>(result.Count);
        foreach ((ClosestLine l, double _) in result)
        {
            lines.Add(l);
        }

        return lines;
    }

    // 原版 line_alg::distance_to_squared：投影参数落在端点外取端点，否则取 a + t·v（向零截断）。
    private static (double D2, Point2 Foot) DistanceSquared(Point2 a, Point2 b, Point2 p)
    {
        double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
        double ax = p.X - (double)a.X, ay = p.Y - (double)a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0.0)
        {
            return ((ax * ax) + (ay * ay), a);
        }

        double t = ((ax * vx) + (ay * vy)) / l2;
        if (t <= 0.0)
        {
            return ((ax * ax) + (ay * ay), a);
        }

        if (t >= 1.0)
        {
            double bx = p.X - (double)b.X, by = p.Y - (double)b.Y;
            return ((bx * bx) + (by * by), b);
        }

        double dx = (t * vx) - ax, dy = (t * vy) - ay;
        return ((dx * dx) + (dy * dy), new Point2((long)(a.X + (t * vx)), (long)(a.Y + (t * vy))));
    }

    private float LineDistance(ClosestLine l) => Params[l.Border][l.Line] + FloatNorm(l.Point, Rings[l.Border][l.Line]);

    // 原版 extend_for_closest_lines。
    private List<Intersection> ExtendForClosestLines(List<Intersection> xs, Point2 start, Point2 end, float searchRadius)
    {
        List<ClosestLine> startLines = ClosestLines(start, searchRadius);
        List<ClosestLine> endLines = ClosestLines(end, searchRadius);
        if (startLines.Count > 0 && endLines.Count > 0)
        {
            var fromStart = new HashSet<int>();
            foreach (ClosestLine l in startLines)
            {
                fromStart.Add(l.Border);
            }

            foreach (ClosestLine le in endLines)
            {
                if (!fromStart.Contains(le.Border))
                {
                    continue;
                }

                foreach (ClosestLine ls in startLines)
                {
                    if (ls.Border == le.Border)
                    {
                        return
                        [
                            new Intersection(ls.Border, ls.Line, ls.Point, LineDistance(ls), true),
                            new Intersection(le.Border, le.Line, le.Point, LineDistance(le), true),
                        ];
                    }
                }
            }
        }

        var result = new List<Intersection>(xs);
        float r2 = searchRadius * searchRadius;
        if (result.Count > 0 && startLines.Count > 0)
        {
            int closer = Closer(startLines, result[0], start, r2);
            if (closer >= 0)
            {
                ClosestLine l = startLines[closer];
                result[0] = new Intersection(l.Border, l.Line, l.Point, LineDistance(l), true);
            }
            else
            {
                int same = SameBorder(startLines, result, reverse: true);
                ClosestLine l = same >= 0 ? startLines[same] : startLines[0];
                result.Insert(0, new Intersection(l.Border, l.Line, l.Point, LineDistance(l), true));
            }
        }

        if (result.Count > 0 && endLines.Count > 0)
        {
            int closer = Closer(endLines, result[^1], end, r2);
            if (closer >= 0)
            {
                ClosestLine l = endLines[closer];
                result[^1] = new Intersection(l.Border, l.Line, l.Point, LineDistance(l), true);
            }
            else
            {
                int same = SameBorder(endLines, result, reverse: false);
                ClosestLine l = same >= 0 ? endLines[same] : endLines[0];
                result.Add(new Intersection(l.Border, l.Line, l.Point, LineDistance(l), true));
            }
        }

        return result;
    }

    // 同一边界上比交点更近 close_to 的近边（交点本身须在半径内；距离按 float 平方比较）。
    private static int Closer(List<ClosestLine> lines, Intersection x, Point2 closeTo, float r2)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            ClosestLine l = lines[i];
            double old = FloatSquared(closeTo, x.Point);
            if (l.Border == x.Border && old <= r2 && FloatSquared(closeTo, l.Point) < old)
            {
                return i;
            }
        }

        return -1;
    }

    private static int SameBorder(List<ClosestLine> lines, List<Intersection> xs, bool reverse)
    {
        var borders = new HashSet<int>();
        foreach (ClosestLine l in lines)
        {
            borders.Add(l.Border);
        }

        for (int k = 0; k < xs.Count; k++)
        {
            Intersection x = xs[reverse ? xs.Count - 1 - k : k];
            if (borders.Contains(x.Border))
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    if (lines[i].Border == x.Border)
                    {
                        return i;
                    }
                }
            }
        }

        return -1;
    }

    // 原版 get_shortest_direction：两交点沿环两侧的长度（float），各扣去交点到所在边端点的部分，前向更短取前向。
    private bool ShortestForward(Intersection first, Intersection second, float contourLength)
    {
        Point2[] poly = Rings[first.Border];
        int n = poly.Length;
        float d1 = first.Distance, d2 = second.Distance;
        bool reversed = false;
        if (d1 > d2)
        {
            (d1, d2) = (d2, d1);
            reversed = true;
        }

        float forward = d2 - d1;
        float backward = d1 + contourLength - d2;
        if (reversed)
        {
            (forward, backward) = (backward, forward);
        }

        forward -= FloatNorm(first.Point, poly[first.Line]);
        backward -= FloatNorm(poly[(first.Line + 1) % n], first.Point);
        forward -= FloatNorm(poly[(second.Line + 1) % n], second.Point);
        backward -= FloatNorm(second.Point, poly[second.Line]);
        return forward < backward;
    }

    // 原版 simplify_travel：从当前点向后试接，接线不碰边界就跳过中间点；do_not_remove 的点不跳过也不越过。
    private List<TravelPoint> Simplify(List<TravelPoint> travel)
    {
        var simplified = new List<TravelPoint>(travel.Count) { travel[0] };
        for (int i = 1; i < travel.Count; i++)
        {
            Point2 current = travel[i - 1].Point;
            TravelPoint next = travel[i];
            if (!next.DoNotRemove)
            {
                for (int j = i + 1; j < travel.Count; j++)
                {
                    if (travel[j].DoNotRemove)
                    {
                        break;
                    }

                    if (travel[j].Point == current)
                    {
                        next = travel[j];
                        i = j;
                        continue;
                    }

                    if (!AnySegmentTouches(current, travel[j].Point))
                    {
                        next = travel[j];
                        i = j;
                    }
                }
            }

            simplified.Add(next);
        }

        return simplified;
    }

    // 原版 find_first_different_vertex：从 idx 起（前向或后向）找第一个不同于 point 的顶点。
    private static Point2 FirstDifferent(Point2[] poly, int idx, Point2 point, bool forward)
    {
        if (point != poly[idx])
        {
            return poly[idx];
        }

        int n = poly.Length;
        int line = (idx + 1) % n;
        if (forward)
        {
            while (point == poly[line] && line != idx)
            {
                line = line + 1 < n ? line + 1 : 0;
            }
        }
        else
        {
            while (point == poly[line] && line != idx)
            {
                line = line - 1 >= 0 ? line - 1 : n - 1;
            }
        }

        return poly[line];
    }

    private static (double X, double Y) InwardNormal(Point2 left, Point2 middle, Point2 right)
    {
        (double ax, double ay) = Normalized(-(middle.Y - (double)left.Y), middle.X - (double)left.X);
        (double bx, double by) = Normalized(-(right.Y - (double)middle.Y), right.X - (double)middle.X);
        return Normalized(ax + bx, ay + by);
    }

    private static (double X, double Y) Normalized(double x, double y)
    {
        double l = Math.Sqrt((x * x) + (y * y));
        return l > 0 ? (x / l, y / l) : (x, y);
    }

    private static Point2 VertexOffset(Point2[] poly, int idx, long offset)
    {
        int n = poly.Length;
        Point2 middle = poly[idx];
        Point2 left = FirstDifferent(poly, idx == 0 ? n - 1 : idx - 1, middle, forward: false);
        Point2 right = FirstDifferent(poly, idx + 1 == n ? 0 : idx + 1, middle, forward: true);
        (double nx, double ny) = InwardNormal(left, middle, right);
        return new Point2(middle.X + (long)(nx * offset), middle.Y + (long)(ny * offset));
    }

    private static Point2 MiddlePointOffset(Point2[] poly, int leftIdx, int rightIdx, Point2 middle, long offset)
    {
        Point2 left = FirstDifferent(poly, leftIdx, middle, forward: false);
        Point2 right = FirstDifferent(poly, rightIdx, middle, forward: true);
        (double nx, double ny) = InwardNormal(left, middle, right);
        return new Point2(middle.X + (long)(nx * offset), middle.Y + (long)(ny * offset));
    }

    /// <summary>
    /// 原版 Geometry::segments_intersect（精确整数谓词）：两侧定向积都 ≤ 0 且至少一侧为负即相交（交叉、端点落在另一条内部）；两侧都为 0 时只有共线重叠才算——
    /// 不共线而只在端点相接（两条各有一个端点落在对方直线上）照原版不算相交。
    /// </summary>
    internal static bool SegmentsIntersect(Point2 p1, Point2 p2, Point2 q1, Point2 q2)
    {
        int a1 = Predicates.Orient(p1, p2, q1), a2 = Predicates.Orient(p1, p2, q2);
        int b1 = Predicates.Orient(q1, q2, p1), b2 = Predicates.Orient(q1, q2, p2);
        int test1 = a1 * a2, test2 = b1 * b2;
        if (test1 > 0 || test2 > 0)
        {
            return false;
        }

        if (test1 != 0 || test2 != 0)
        {
            return true;
        }

        if (a1 != 0 || a2 != 0)
        {
            return false;
        }

        // 共线：按 p 的长轴投影看是否重叠。
        bool xAxis = Math.Abs(p2.X - p1.X) > Math.Abs(p2.Y - p1.Y);
        long pl = xAxis ? Math.Min(p1.X, p2.X) : Math.Min(p1.Y, p2.Y);
        long ph = xAxis ? Math.Max(p1.X, p2.X) : Math.Max(p1.Y, p2.Y);
        long ql = xAxis ? Math.Min(q1.X, q2.X) : Math.Min(q1.Y, q2.Y);
        long qh = xAxis ? Math.Max(q1.X, q2.X) : Math.Max(q1.Y, q2.Y);
        return ql <= ph && pl <= qh;
    }

    private static float FloatNorm(Point2 a, Point2 b)
    {
        float dx = (float)(a.X - b.X), dy = (float)(a.Y - b.Y);
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    private static float FloatSquared(Point2 a, Point2 b)
    {
        float dx = (float)(a.X - b.X), dy = (float)(a.Y - b.Y);
        return (dx * dx) + (dy * dy);
    }
}
