using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region;

namespace SlicerNet.Core.Walls.Arachne;

internal readonly record struct ArachneParams(
    float MinBeadWidthMm,
    float MinFeatureSizeMm,
    float MinLengthFactor,
    float TransitionLengthMm,
    float TransitionAngleDeg,
    float TransitionFilterDeviationMm,
    int DistributionCount,
    bool IsTopOrBottomLayer,
    long MaxResolutionNm,
    long MaxDeviationNm)
{
    public Point2 FrameOrigin { get; init; }
}

/// <summary>
/// 一个区域块的变线宽墙〔Lix 3bd21e04 `Arachne/WallToolPaths.cpp`〕：轮廓整理 → 中轴梯形分解出线 → 串接 → 去短线 → 分出内轮廓（0 宽线）→ 简化 → 去空圈。
/// </summary>
internal sealed class WallToolPaths
{
    private readonly PolygonSet outline;
    private readonly long beadWidth0;
    private readonly long beadWidthX;
    private readonly int insetCount;
    private readonly long wall0Inset;
    private readonly long layerHeightNm;
    private readonly ArachneParams prm;
    private readonly RegionOptions ro;
    private readonly CancellationToken ct;
    private List<List<ExtrusionLine>>? toolpaths;
    private PolygonSet innerContour = PolygonSet.Empty;

    public WallToolPaths(PolygonSet outline, long beadWidth0, long beadWidthX, int insetCount, long wall0Inset, long layerHeightNm, in ArachneParams prm, in RegionOptions ro)
    {
        this.outline = outline;
        this.beadWidth0 = beadWidth0;
        this.beadWidthX = beadWidthX;
        this.insetCount = insetCount;
        this.wall0Inset = wall0Inset;
        this.layerHeightNm = layerHeightNm;
        this.prm = prm;
        this.ro = ro;
        ct = ro.CancellationToken;
    }

    internal static long ScaledF(float mm) => (long)(mm / 1e-6f);

    public List<List<ExtrusionLine>> GetToolPaths() => toolpaths ??= Generate();

    public PolygonSet GetInnerContour()
    {
        if (insetCount == 0)
        {
            return outline;
        }

        GetToolPaths();
        return innerContour;
    }

    private List<List<ExtrusionLine>> Generate()
    {
        var result = new List<List<ExtrusionLine>>();
        if (insetCount < 1)
        {
            return result;
        }

        long smallestSegment = prm.MaxResolutionNm;
        long allowedDistance = prm.MaxDeviationNm;
        long epsilonOffset = (allowedDistance / 2) - 1;
        float transitionAngle = (float)Math.PI * prm.TransitionAngleDeg / 180f;
        const long DiscretizationStep = 800_000;
        var oo = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro with { AssumeCanonical = true } };
        PolygonSet opened = RegionOps.Offset(RingInput.FromSet(outline), -epsilonOffset, oo);
        opened = RegionOps.Offset(RingInput.FromSet(opened), epsilonOffset * 2, oo);
        opened = RegionOps.Offset(RingInput.FromSet(opened), -epsilonOffset, oo);
        List<Point2[]> prepared = WallGenerator.RingsOf(opened);
        SimplifyPolygons(prepared, smallestSegment, allowedDistance);
        prepared = FixSelfIntersections(epsilonOffset, prepared);
        RemoveDegenerateVerts(prepared);
        RemoveColinearEdges(prepared, 0.005);
        prepared = FixSelfIntersections(epsilonOffset, prepared);
        RemoveDegenerateVerts(prepared);
        double smallArea = beadWidth0 / 2.0;
        RemoveSmallAreas(prepared, smallArea * smallArea);
        PolygonSet unioned = RegionOps.Union(RingInput.FromRings(prepared), FillRule.NonZero, ro with { AssumeCanonical = false });
        if (unioned.Count == 0)
        {
            return result;
        }

        List<Point2[]> rings = WallGenerator.RingsOf(unioned);
        float extWidth = (float)((beadWidth0 * 1e-6f) + ((float)(layerHeightNm * 1e-6) * (1.0 - (0.25 * Math.PI))));
        float innerWidth = (float)((beadWidthX * 1e-6f) + ((float)(layerHeightNm * 1e-6) * (1.0 - (0.25 * Math.PI))));
        long minBeadWidth = ScaledF(prm.MinBeadWidthMm);
        long minFeatureSize = ScaledF(prm.MinFeatureSizeMm);
        long transitionLength = ScaledF(prm.TransitionLengthMm);
        double minBeadMm = minBeadWidth * 1e-6;
        double split = Math.Clamp((2.0 * minBeadMm / extWidth) - 1.0, 0.01, 0.99);
        double add = Math.Clamp(minBeadMm / innerWidth, 0.01, 0.99);
        long maxBeadCount = 2L * insetCount;
        BeadingStrategy strategy = BeadingStrategy.Make(beadWidth0, beadWidthX, transitionLength, (float)transitionAngle, true, minBeadWidth, minFeatureSize,
            split, add, maxBeadCount, wall0Inset, prm.DistributionCount);
        var st = new SkeletalTrapezoidation(rings, strategy, strategy.TransitioningAngle, DiscretizationStep, 100_000_000, ScaledF(prm.TransitionFilterDeviationMm), transitionLength, ct, prm.FrameOrigin);
        result = st.GenerateToolpaths();
        StitchToolPaths(result, beadWidthX);
        RemoveSmallLines(result);
        result = SeparateOutInnerContour(result);
        long resSq = prm.MaxResolutionNm * prm.MaxResolutionNm;
        long devSq = prm.MaxDeviationNm * prm.MaxDeviationNm;
        foreach (List<ExtrusionLine> lines in result)
        {
            foreach (ExtrusionLine line in lines)
            {
                line.Simplify(resSq, devSq, 2_000_000);
            }
        }

        result.RemoveAll(static l => l.Count == 0);
        return result;
    }

    private static void StitchToolPaths(List<List<ExtrusionLine>> toolpaths, long beadWidthX)
    {
        long stitchDistance = beadWidthX - 1;
        for (int w = 0; w < toolpaths.Count; w++)
        {
            List<ExtrusionLine> wallLines = toolpaths[w];
            var stitched = new List<ExtrusionLine>();
            var closed = new List<ExtrusionLine>();
            PolylineStitcher.Stitch(wallLines, stitched, closed, stitchDistance);
            wallLines = stitched;
            foreach (ExtrusionLine poly in closed)
            {
                if (poly.Count == 0)
                {
                    continue;
                }

                if (poly.Junctions[0].P != poly.Junctions[^1].P && ArachneMath.Dist(poly.Junctions[^1].P, poly.Junctions[0].P) < stitchDistance)
                {
                    poly.Junctions.Add(poly.Junctions[0]);
                }

                poly.IsClosed = true;
                wallLines.Add(poly);
            }

            toolpaths[w] = wallLines;
        }
    }

    /// <summary>从末点起按闭合折线累计长度（开放线也计入末点到首点的一段）。</summary>
    private static bool ShorterThan(ExtrusionLine line, long checkLength)
    {
        Point2 p0 = line.Junctions[^1].P;
        long length = 0;
        foreach (Junction j in line.Junctions)
        {
            length += ArachneMath.Dist(p0, j.P);
            if (length >= checkLength)
            {
                return false;
            }

            p0 = j.P;
        }

        return true;
    }

    private void RemoveSmallLines(List<List<ExtrusionLine>> toolpaths)
    {
        foreach (List<ExtrusionLine> inset in toolpaths)
        {
            for (int i = 0; i < inset.Count; i++)
            {
                ExtrusionLine line = inset[i];
                long minWidth = long.MaxValue;
                foreach (Junction j in line.Junctions)
                {
                    minWidth = Math.Min(minWidth, j.W);
                }

                long check = prm.IsTopOrBottomLayer ? minWidth / 2 : (long)(minWidth * prm.MinLengthFactor);
                if (line.IsOdd && !line.IsClosed && ShorterThan(line, check))
                {
                    inset[i] = inset[^1];
                    inset.RemoveAt(inset.Count - 1);
                    i--;
                }
            }
        }
    }

    private List<List<ExtrusionLine>> SeparateOutInnerContour(List<List<ExtrusionLine>> toolpaths)
    {
        var actual = new List<List<ExtrusionLine>>();
        var contour = new List<Point2[]>();
        foreach (List<ExtrusionLine> inset in toolpaths)
        {
            if (inset.Count == 0)
            {
                continue;
            }

            bool isContour = false;
            foreach (ExtrusionLine line in inset)
            {
                if (line.Count > 0)
                {
                    isContour = line.Junctions[0].W == 0;
                }
            }

            if (isContour)
            {
                foreach (ExtrusionLine line in inset)
                {
                    if (!line.IsOdd && line.IsClosed)
                    {
                        contour.Add(line.Points());
                    }
                }
            }
            else
            {
                actual.Add(inset);
            }
        }

        innerContour = contour.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(contour), FillRule.EvenOdd, ro with { AssumeCanonical = false });
        return actual;
    }

    // ---- 轮廓整理 ----

    internal static void SimplifyPolygons(List<Point2[]> polys, long smallest, long allowed)
    {
        long allowedSq = allowed * allowed, smallestSq = smallest * smallest;
        for (int p = 0; p < polys.Count; p++)
        {
            polys[p] = SimplifyRing(polys[p], smallestSq, allowedSq);
            if (polys[p].Length < 3)
            {
                polys.RemoveAt(p);
                p--;
            }
        }
    }

    private static Point2[] SimplifyRing(Point2[] pts, long smallestSq, long allowedSq)
    {
        int n = pts.Length;
        if (n < 3)
        {
            return [];
        }

        if (n == 3)
        {
            return pts;
        }

        const long Tol = ArachneMath.ScaledEpsilon;
        var outPts = new List<Point2>(n);
        Point2 previous = pts[^1];
        Point2 previousPrevious = pts[^2];
        Point2 current = pts[0];
        long accumulated = (previous.X * current.Y) - (previous.Y * current.X);
        for (int i = 0; i < n; i++)
        {
            current = pts[i];
            Point2 next;
            if (i + 1 < n)
            {
                next = pts[i + 1];
            }
            else if (i + 1 == n && outPts.Count > 1)
            {
                next = outPts[0];
            }
            else
            {
                next = pts[(i + 1) % n];
            }

            long removedNext = (current.X * next.Y) - (current.Y * next.X);
            long negativeClosing = (next.X * previous.Y) - (next.Y * previous.X);
            accumulated += removedNext;
            long length2 = ArachneMath.SquaredNorm(ArachneMath.Sub(current, previous));
            if (length2 < 5000L * 5000L)
            {
                continue;
            }

            long areaSoFar = accumulated + negativeClosing;
            long base2 = ArachneMath.SquaredNorm(ArachneMath.Sub(next, previous));
            if (base2 == 0)
            {
                continue;
            }

            long height2 = (long)((double)areaSoFar * areaSoFar / base2);
            if (height2 <= Tol * Tol && ArachneMath.DistanceToInfinite(current, previous, next) <= Tol)
            {
                continue;
            }

            if (length2 < smallestSq && height2 <= allowedSq)
            {
                long nextLength2 = ArachneMath.SquaredNorm(ArachneMath.Sub(current, next));
                if (nextLength2 > 4 * smallestSq)
                {
                    bool has = ArachneMath.IntersectInfinite(previousPrevious, previous, current, next, out Point2 ip);
                    if (!has
                        || ArachneMath.ProjectInfinite(previous, current, ip, out _) > allowedSq
                        || ArachneMath.SquaredNorm(ArachneMath.Sub(ip, previous)) > smallestSq
                        || ArachneMath.SquaredNorm(ArachneMath.Sub(ip, next)) > smallestSq)
                    {
                        // 保留。
                    }
                    else
                    {
                        current = ip;
                        if (outPts.Count > 0)
                        {
                            outPts.RemoveAt(outPts.Count - 1);
                            previous = previousPrevious;
                        }
                    }
                }
                else
                {
                    continue;
                }
            }

            accumulated = removedNext;
            previousPrevious = previous;
            previous = current;
            outPts.Add(current);
        }

        return [.. outPts];
    }

    /// <summary>离其他线段过近（半 ε 内）的点沿法向挪开 max(2, 半ε − 2)，再按奇偶规则自并。</summary>
    internal List<Point2[]> FixSelfIntersections(long epsilon, List<Point2[]> polys)
    {
        if (epsilon >= 1)
        {
            long halfEps = (epsilon + 1) / 2;
            const long GridSize = 2_000_000;
            var grid = new SparseLineGrid(GridSize);
            for (int p = 0; p < polys.Count; p++)
            {
                for (int i = 0; i < polys[p].Length; i++)
                {
                    grid.Insert(p, i, polys[p][i], polys[p][(i + 1) % polys[p].Length]);
                }
            }

            long moveDist = Math.Max(2L, halfEps - 2);
            long halfEpsSq = halfEps * halfEps;
            for (int p = 0; p < polys.Count; p++)
            {
                Point2[] ring = polys[p];
                int len = ring.Length;
                for (int i = 0; i < len; i++)
                {
                    foreach ((int lp, int li) in grid.GetNearby(ring[i], epsilon))
                    {
                        Point2[] lr = polys[lp];
                        int lnext = (li + 1) % lr.Length;
                        if (p == lp && (i == li || i == lnext))
                        {
                            continue;
                        }

                        Point2 sa = lr[li], sb = lr[lnext];
                        ArachneMath.ProjectSegment(sa, sb, ring[i], out Point2 closest);
                        if (halfEpsSq >= ArachneMath.SquaredNorm(ArachneMath.Sub(ring[i], closest)))
                        {
                            Point2 other = ring[(i + 1) % len];
                            Point2 vec = ArachneMath.LeftOfLine(other, sa, sb) > 0 ? ArachneMath.Sub(sb, sa) : ArachneMath.Sub(sa, sb);
                            long vlen = ArachneMath.Norm(vec);
                            ring[i] = new Point2(ring[i].X + (-vec.Y * moveDist / vlen), ring[i].Y + (vec.X * moveDist / vlen));
                        }
                    }
                }
            }
        }

        return WallGenerator.RingsOf(RegionOps.Union(RingInput.FromRings(polys), FillRule.EvenOdd, ro with { AssumeCanonical = false }));
    }

    /// <summary>去掉前后两段反向（点积 = −|a|·|b|，长度为截断整数）的点。</summary>
    internal static void RemoveDegenerateVerts(List<Point2[]> polys)
    {
        static bool Degenerate(Point2 last, Point2 now, Point2 next)
        {
            Point2 a = ArachneMath.Sub(now, last), b = ArachneMath.Sub(next, now);
            long dot = (a.X * b.X) + (a.Y * b.Y);
            return dot == -1 * ArachneMath.Norm(a) * ArachneMath.Norm(b);
        }

        for (int p = 0; p < polys.Count; p++)
        {
            Point2[] poly = polys[p];
            var result = new List<Point2>(poly.Length);
            bool changed = false;
            for (int i = 0; i < poly.Length; i++)
            {
                Point2 last = result.Count == 0 ? poly[^1] : result[^1];
                if (i + 1 == poly.Length && result.Count == 0)
                {
                    break;
                }

                Point2 next = i + 1 == poly.Length ? result[0] : poly[i + 1];
                if (Degenerate(last, poly[i], next))
                {
                    changed = true;
                    while (result.Count > 1 && Degenerate(result[^2], result[^1], next))
                    {
                        result.RemoveAt(result.Count - 1);
                    }
                }
                else
                {
                    result.Add(poly[i]);
                }
            }

            if (changed)
            {
                if (result.Count > 2)
                {
                    polys[p] = [.. result];
                }
                else
                {
                    polys.RemoveAt(p);
                    p--;
                }
            }
        }
    }

    /// <summary>反复删去与前后两段夹角在 max_deviation 以内的点（删一点后跳过下一点）。</summary>
    internal static void RemoveColinearEdges(List<Point2[]> polys, double maxDeviation)
    {
        for (int p = 0; p < polys.Count; p++)
        {
            polys[p] = RemoveColinearEdges(polys[p], maxDeviation);
            if (polys[p].Length < 3)
            {
                polys.RemoveAt(p);
                p--;
            }
        }
    }

    private static Point2[] RemoveColinearEdges(Point2[] poly, double maxDeviation)
    {
        int removedInIteration;
        do
        {
            removedInIteration = 0;
            var process = new bool[poly.Length];
            Array.Fill(process, true);
            bool go = true;
            while (go)
            {
                go = false;
                int pathlen = poly.Length;
                if (pathlen <= 3)
                {
                    return poly;
                }

                var skip = new bool[poly.Length];
                var newPath = new List<Point2>(pathlen);
                for (int i = 0; i < pathlen; ++i)
                {
                    if (!process[i])
                    {
                        newPath.Add(poly[i]);
                        continue;
                    }

                    if (i == pathlen - 1 && skip[0])
                    {
                        skip[newPath.Count] = true;
                        go = true;
                        newPath.Add(poly[i]);
                        break;
                    }

                    Point2 prev = poly[(i - 1 + pathlen) % pathlen];
                    Point2 pt = poly[i];
                    Point2 next = poly[(i + 1) % pathlen];
                    float angle = ArachneMath.AngleLeft(prev, pt, next);
                    if (angle >= (float)Math.PI)
                    {
                        angle -= (float)Math.PI;
                    }

                    if (angle > maxDeviation && angle < Math.PI - maxDeviation)
                    {
                        newPath.Add(pt);
                    }
                    else if (i != pathlen - 1)
                    {
                        skip[newPath.Count] = true;
                        go = true;
                        newPath.Add(next);
                        ++i;
                    }
                }

                poly = [.. newPath];
                removedInIteration += pathlen - poly.Length;
                process = new bool[poly.Length];
                Array.Copy(skip, process, Math.Min(skip.Length, process.Length));
            }
        }
        while (removedInIteration > 0);
        return poly;
    }

    /// <summary>小于下限的外轮廓移到末尾删掉；首点落在被删外轮廓内的小孔一并删除（remove_holes = false）。</summary>
    internal static void RemoveSmallAreas(List<Point2[]> polys, double minArea)
    {
        int newEnd = polys.Count;
        var smallHoles = new List<int>();
        for (int it = 0; it < newEnd;)
        {
            double area = ClipperArea(polys[it]);
            if (Math.Abs(area) < minArea)
            {
                if (area >= 0)
                {
                    --newEnd;
                    if (it < newEnd)
                    {
                        (polys[newEnd], polys[it]) = (polys[it], polys[newEnd]);
                        continue;
                    }

                    break;
                }

                smallHoles.Add(it);
            }

            ++it;
        }

        int removedStart = newEnd;
        for (int h = smallHoles.Count - 1; h >= 0; h--)
        {
            int hole = smallHoles[h];
            for (int o = removedStart; o < polys.Count; o++)
            {
                if (Predicates.PointInRings(polys[hole][0], [polys[o]], FillRule.NonZero) == Containment.Inside)
                {
                    // 删去这个小孔（以保留集末尾的多边形顶替）。原版把顶替写进了小孔的局部副本，结果小孔留下、保留集末尾的正常多边形被截掉，
                    // 可能丢掉整块墙；这里按原意改正（与原版的已知差异）。
                    newEnd--;
                    polys[hole] = polys[newEnd];
                    break;
                }
            }
        }

        polys.RemoveRange(newEnd, polys.Count - newEnd);
    }

    /// <summary>ClipperLib::Area（逆时针为正，双精度）。</summary>
    private static double ClipperArea(Point2[] ring)
    {
        double a = 0;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            a += ((double)ring[j].X + ring[i].X) * ((double)ring[j].Y - ring[i].Y);
        }

        return -a * 0.5;
    }

    // ---- 墙线次序约束 ----

    /// <summary>
    /// 相邻圈之间的先后约束：结点在 (w₁ + w₂)/2 × 1.9 以内的相邻圈墙线成对；奇数线排在包着它的偶数线之后，
    /// 其余按 outer_to_inner 定先后。返回 (先, 后) 下标对（去重）。
    /// </summary>
    internal static HashSet<(int Before, int After)> GetRegionOrder(IReadOnlyList<ExtrusionLine> input, bool outerToInner)
    {
        var order = new HashSet<(int, int)>();
        long maxW = 0;
        foreach (ExtrusionLine line in input)
        {
            foreach (Junction j in line.Junctions)
            {
                maxW = Math.Max(maxW, j.W);
            }
        }

        if (maxW == 0)
        {
            return order;
        }

        const float Diagonal = 1.9f;
        long radius = (long)(maxW * Diagonal);
        var grid = new SparsePointGrid<(Junction J, int Line)>(radius, static e => e.J.P);
        var all = new List<(Junction J, int Line)>();
        for (int l = 0; l < input.Count; l++)
        {
            foreach (Junction j in input[l].Junctions)
            {
                grid.Insert((j, l));
                all.Add((j, l));
            }
        }

        foreach ((Junction jh, int lh) in all)
        {
            ExtrusionLine here = input[lh];
            foreach ((Junction jn, int ln) in grid.GetNearby(jh.P, radius))
            {
                ExtrusionLine nearby = input[ln];
                if (ln == lh || nearby.InsetIdx == here.InsetIdx || nearby.InsetIdx > here.InsetIdx + 1 || here.InsetIdx > nearby.InsetIdx + 1)
                {
                    continue;
                }

                if (!ArachneMath.ShorterThen(ArachneMath.Sub(jh.P, jn.P), (long)((jh.W + jn.W) / 2 * Diagonal)))
                {
                    continue;
                }

                if (here.IsOdd || nearby.IsOdd)
                {
                    if (here.IsOdd && !nearby.IsOdd && nearby.InsetIdx < here.InsetIdx)
                    {
                        order.Add((ln, lh));
                    }

                    if (nearby.IsOdd && !here.IsOdd && here.InsetIdx < nearby.InsetIdx)
                    {
                        order.Add((lh, ln));
                    }
                }
                else if ((nearby.InsetIdx < here.InsetIdx) == outerToInner)
                {
                    order.Add((ln, lh));
                }
                else
                {
                    order.Add((lh, ln));
                }
            }
        }

        return order;
    }
}

internal sealed class SparseLineGrid(long cell)
{
    private readonly Dictionary<(long, long), List<(int Poly, int Point)>> cells = [];

    private long Coord(long c) => c / cell;

    public void Insert(int poly, int point, Point2 start, Point2 end)
    {
        if (end.X < start.X)
        {
            (start, end) = (end, start);
        }

        long scx = Coord(start.X), scy = Coord(start.Y), ecx = Coord(end.X), ecy = Coord(end.Y);
        long yDiff = end.Y - start.Y;
        long yDir = yDiff >= 0 ? 1 : -1;
        long xStart = scx;
        for (long cy = scy; cy * yDir <= ecy * yDir; cy += yDir)
        {
            long sign = cy >= 0 ? 1 : -1;
            long nearestNextY = (cy + ((sign == yDir || cy == 0) ? yDir : 0)) * cell;
            long xEnd;
            if (yDiff == 0)
            {
                xEnd = ecx;
            }
            else
            {
                long area = (end.X - start.X) * (nearestNextY - start.Y);
                long corresponding = start.X + (area / yDiff);
                xEnd = Coord(corresponding + ((corresponding < 0 && area % yDiff != 0) ? 1 : 0));
                if (xEnd < scx)
                {
                    xEnd = xStart;
                }
            }

            for (long cx = xStart; cx <= xEnd; ++cx)
            {
                Add((cx, cy), (poly, point));
                if (cx == ecx && cy == ecy)
                {
                    return;
                }
            }

            xStart = xEnd;
        }
    }

    private void Add((long, long) key, (int, int) item)
    {
        if (!cells.TryGetValue(key, out List<(int, int)>? list))
        {
            list = [];
            cells.Add(key, list);
        }

        list.Add(item);
    }

    public List<(int Poly, int Point)> GetNearby(Point2 q, long r)
    {
        var ret = new List<(int, int)>();
        long minX = Coord(q.X - r), minY = Coord(q.Y - r), maxX = Coord(q.X + r), maxY = Coord(q.Y + r);
        for (long gy = minY; gy <= maxY; gy++)
        {
            for (long gx = minX; gx <= maxX; gx++)
            {
                if (cells.TryGetValue((gx, gy), out List<(int, int)>? list))
                {
                    ret.AddRange(list);
                }
            }
        }

        return ret;
    }
}
