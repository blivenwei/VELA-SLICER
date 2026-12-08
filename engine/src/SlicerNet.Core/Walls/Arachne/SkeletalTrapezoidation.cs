using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;

namespace SlicerNet.Core.Walls.Arachne;

/// <summary>
/// 中轴梯形分解：由区域轮廓的线段 Voronoi 图建中轴图，按线条分配策略定各处线条数、生成过渡，再沿中轴图连出各圈变线宽墙线。
/// 照参照实现自行实现〔Lix 3bd21e04 `Arachne/SkeletalTrapezoidation.cpp`、`SkeletalTrapezoidationGraph.cpp`；`Geometry/VoronoiUtils.cpp`〕。
/// Voronoi 图用 <see cref="SegmentVoronoiDiagram.BuildRepaired"/>（原生 boost + 原版检出与旋转修复；托管扫描回退时单元按 boost 的站点次序遍历）。
/// 与原版的已知差异：std::sort / std::priority_queue 的相等元素次序（本实现取稳定次序）；Voronoi 顶点坐标的末位双精度误差。
/// </summary>
internal sealed class SkeletalTrapezoidation
{
    private const long CentralFilterDist = 20_000;
    private const long SnapDist = 20_000;
    private const int BeadSearchMax = 1000;

    private readonly double transitioningAngle;
    private readonly long discretizationStepSize;
    private readonly long transitionFilterDist;
    private readonly long allowedFilterDeviation;
    private readonly long beadingPropagationTransitionDist;
    private readonly BeadingStrategy beading;
    private readonly StGraph graph = new();
    private readonly CancellationToken ct;
    private List<List<ExtrusionLine>> toolpaths = [];

    // 输入线段（原版 PolygonsSegmentIndex）：所属环、环内下标。
    private readonly List<Point2[]> polys;
    private readonly List<(int Poly, int Point)> segments = [];

    public SkeletalTrapezoidation(List<Point2[]> polys, BeadingStrategy beading, double transitioningAngle, long discretizationStepSize, long transitionFilterDist,
        long allowedFilterDeviation, long beadingPropagationTransitionDist, CancellationToken ct, Point2 frameOrigin = default)
    {
        this.frameOrigin = frameOrigin;
        this.polys = polys;
        this.beading = beading;
        this.transitioningAngle = transitioningAngle;
        this.discretizationStepSize = discretizationStepSize;
        this.transitionFilterDist = transitionFilterDist;
        this.allowedFilterDeviation = allowedFilterDeviation;
        this.beadingPropagationTransitionDist = beadingPropagationTransitionDist;
        this.ct = ct;
        ConstructFromPolygons();
    }

    private Point2 SegFrom(int s) => polys[segments[s].Poly][segments[s].Point];

    private Point2 SegTo(int s)
    {
        Point2[] ring = polys[segments[s].Poly];
        return ring[(segments[s].Point + 1) % ring.Length];
    }

    // ---------------------------------------------------------------- 初始化

    private readonly Point2 frameOrigin;
    private SegmentVoronoiDiagram vd = null!;
    private StEdge?[] vdEdgeToHe = [];
    private StNode?[] vdNodeToHe = [];

    private Point2 VertexPoint(int v)
    {
        (double x, double y) = vd.Vertex(v);
        return new Point2(MedialAxisGeometry.RoundHalfAway(x), MedialAxisGeometry.RoundHalfAway(y));
    }

    private void ConstructFromPolygons()
    {
        var input = new List<(Point2 A, Point2 B)>();
        for (int p = 0; p < polys.Count; p++)
        {
            for (int i = 0; i < polys[p].Length; i++)
            {
                segments.Add((p, i));
                input.Add((polys[p][i], polys[p][(i + 1) % polys[p].Length]));
            }
        }

        // 照原版 VoronoiDiagram::construct_voronoi（缺省 try_to_repair_if_needed = true）：原生 boost + 检出与旋转修复，
        // 修复失败也照原版沿用该图（原版不查 is_valid）；原生不可用时托管扫描。
        vd = SegmentVoronoiDiagram.BuildRepaired(input, frameOrigin, ct);
        vdEdgeToHe = new StEdge?[vd.EdgeCount];
        vdNodeToHe = new StNode?[vd.VertexCount];
        foreach (int cell in BoostCellOrder())
        {
            ct.ThrowIfCancellationRequested();
            if (vd.IncidentEdge(cell) < 0)
            {
                continue;
            }

            Point2 startSource, endSource;
            int startingEdge = -1, endingEdge = -1;
            if (vd.ContainsPoint(cell))
            {
                if (!PointCellRange(cell, out startSource, out startingEdge, out endingEdge))
                {
                    continue;
                }

                endSource = startSource;
            }
            else
            {
                SegmentCellRange(cell, out startSource, out endSource, out startingEdge, out endingEdge);
            }

            if (startingEdge < 0 || endingEdge < 0)
            {
                continue;
            }

            StEdge? prev = null;
            TransferEdge(startSource, VertexPoint(vd.Vertex1(startingEdge)), startingEdge, ref prev, startSource, endSource);
            vdNodeToHe[vd.Vertex0(startingEdge)]!.R = 0;
            StEdge p0 = prev!;
            graph.MakeRib(ref p0, startSource, endSource);
            prev = p0;
            for (int e = vd.Next(startingEdge); e != endingEdge; e = vd.Next(e))
            {
                TransferEdge(VertexPoint(vd.Vertex0(e)), VertexPoint(vd.Vertex1(e)), e, ref prev, startSource, endSource);
                StEdge pe = prev!;
                graph.MakeRib(ref pe, startSource, endSource);
                prev = pe;
            }

            TransferEdge(VertexPoint(vd.Vertex0(endingEdge)), endSource, endingEdge, ref prev, startSource, endSource);
            prev!.To.R = 0;
        }

        SeparatePointyQuadEndNodes();
        graph.CollapseSmallEdges();
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (e.Prev is null)
            {
                e.From.Incident = e;
            }
        }
    }

    /// <summary>boost voronoi_builder 的站点次序（init_sites_queue 排序后去重）：各单元按其站点在该次序中的位置排列；
    /// 原生 boost 的图本就按此次序存单元，直接按下标。</summary>
    private int[] BoostCellOrder()
    {
        int n = vd.CellCount;
        if (vd.IsBoostOrder)
        {
            var identity = new int[n];
            for (int i = 0; i < n; i++)
            {
                identity[i] = i;
            }

            return identity;
        }

        var keys = new (Point2 P0, Point2 P1, bool Segment)[n];
        for (int c = 0; c < n; c++)
        {
            int s = vd.SourceIndex(c);
            Point2 a = SegFrom(s), b = SegTo(s);
            keys[c] = vd.SourceCategory(c) switch
            {
                VoronoiSourceCategory.SegmentStartPoint => (a, a, false),
                VoronoiSourceCategory.SegmentEndPoint => (b, b, false),
                _ => a < b ? (a, b, true) : (b, a, true),
            };
        }

        var order = new int[n];
        for (int i = 0; i < n; i++)
        {
            order[i] = i;
        }

        StableSort.Sort(order, Comparer<int>.Create((i, j) =>
        {
            if (i == j)
            {
                return 0;
            }

            return SiteLess(keys[i], keys[j]) ? -1 : SiteLess(keys[j], keys[i]) ? 1 : 0;
        }));
        return order;
    }

    private static bool SiteLess((Point2 P0, Point2 P1, bool Segment) l, (Point2 P0, Point2 P1, bool Segment) r)
    {
        if (l.P0.X != r.P0.X)
        {
            return l.P0.X < r.P0.X;
        }

        static bool Vertical((Point2 P0, Point2 P1, bool Segment) s) => s.P0.X == s.P1.X;
        if (!l.Segment)
        {
            if (!r.Segment)
            {
                return l.P0.Y < r.P0.Y;
            }

            return Vertical(r) ? l.P0.Y <= r.P0.Y : true;
        }

        if (Vertical(r))
        {
            return Vertical(l) && l.P0.Y < r.P0.Y;
        }

        if (Vertical(l))
        {
            return true;
        }

        if (l.P0.Y != r.P0.Y)
        {
            return l.P0.Y < r.P0.Y;
        }

        // boost orientation_test::eval(l.P1, l.P0, r.P1) == LEFT
        Int128 dx1 = l.P1.X - l.P0.X, dy1 = l.P1.Y - l.P0.Y, dx2 = l.P0.X - r.P1.X, dy2 = l.P0.Y - r.P1.Y;
        return (dx1 * dy2) - (dy1 * dx2) > 0;
    }

    private bool PointCellRange(int cell, out Point2 source, out int begin, out int end)
    {
        int s = vd.SourceIndex(cell);
        bool isStart = vd.SourceCategory(cell) == VoronoiSourceCategory.SegmentStartPoint;
        source = isStart ? SegFrom(s) : SegTo(s);
        begin = end = -1;
        int edge = vd.IncidentEdge(cell);
        if (vd.IsInfinite(edge))
        {
            return false;
        }

        (int poly, int idx) = segments[s];
        Point2[] ring = polys[poly];
        int pi = isStart ? idx : (idx + 1) % ring.Length;
        Point2 prevP = ring[(pi - 1 + ring.Length) % ring.Length], nextP = ring[(pi + 1) % ring.Length];
        Point2 v0 = VertexPoint(vd.Vertex0(edge)), v1 = VertexPoint(vd.Vertex1(edge));
        Point2 query = v0 == source ? v1 : v0;
        if (!InsideCorner(prevP, source, nextP, query))
        {
            return false;
        }

        int e = vd.IncidentEdge(cell);
        do
        {
            if (vd.IsInfinite(e))
            {
                // 原版断言单元内全是有限边；遇到无限边则此单元不可用。
                return false;
            }

            if (VertexPoint(vd.Vertex1(e)) == source)
            {
                begin = vd.Next(e);
                end = e;
            }

            e = vd.Next(e);
        }
        while (e != vd.IncidentEdge(cell));
        return begin >= 0 && end >= 0;
    }

    /// <summary>起点为线段终点、终点为线段起点（照原版）。</summary>
    private void SegmentCellRange(int cell, out Point2 start, out Point2 endP, out int begin, out int end)
    {
        int s = vd.SourceIndex(cell);
        Point2 from = SegFrom(s), to = SegTo(s);
        start = to;
        endP = from;
        begin = end = -1;
        bool seenPossibleStart = false, afterStart = false, endingBeforeStart = false;
        int e = vd.IncidentEdge(cell);
        do
        {
            if (!vd.IsInfinite(e))
            {
                Point2 v0 = VertexPoint(vd.Vertex0(e)), v1 = VertexPoint(vd.Vertex1(e));
                if (v0 == to && !afterStart)
                {
                    begin = e;
                    seenPossibleStart = true;
                }
                else if (seenPossibleStart)
                {
                    afterStart = true;
                }

                if (v1 == from && (end < 0 || endingBeforeStart))
                {
                    endingBeforeStart = !afterStart;
                    end = e;
                }
            }

            e = vd.Next(e);
        }
        while (e != vd.IncidentEdge(cell));
    }

    private static bool InsideCorner(Point2 a, Point2 b, Point2 c, Point2 q)
    {
        static (double X, double Y) Unit(Point2 p, Point2 o)
        {
            double x = p.X - (double)o.X, y = p.Y - (double)o.Y;
            double l = Math.Sqrt((x * x) + (y * y));
            return l > 0 ? (x / l, y / l) : (x, y);
        }

        (double bax, double bay) = Unit(a, b);
        (double bcx, double bcy) = Unit(c, b);
        (double bqx, double bqy) = Unit(q, b);
        double nx = -bqy, ny = bqx;
        double projA = (bax * nx) + (bay * ny);
        double projC = (bcx * nx) + (bcy * ny);
        if ((projA > 0 && projC <= 0) || (projA <= 0 && projC > 0))
        {
            return projA > 0;
        }

        double projAq = (bax * bqx) + (bay * bqy);
        double projCq = (bcx * bqx) + (bcy * bqy);
        return (projA > 0 && projCq < projAq) || (projA <= 0 && projCq >= projAq);
    }

    private StNode MakeNode(int vdVertex, Point2 p)
    {
        if (vdNodeToHe[vdVertex] is StNode n)
        {
            return n;
        }

        StNode node = graph.AddNodeFront(p);
        vdNodeToHe[vdVertex] = node;
        return node;
    }

    /// <summary>孪生边已建过则倒着复制其离散链，否则离散本边。</summary>
    private void TransferEdge(Point2 from, Point2 to, int vdEdge, ref StEdge? prevEdge, Point2 startSource, Point2 endSource)
    {
        int twinIdx = SegmentVoronoiDiagram.Twin(vdEdge);
        if (vdEdgeToHe[twinIdx] is StEdge sourceTwin)
        {
            StNode endNode = vdNodeToHe[vd.Vertex1(vdEdge)]!;
            for (StEdge? twin = sourceTwin; ; twin = twin.Prev!.Twin!.Prev)
            {
                if (twin is null)
                {
                    return; // 原版此处会死循环读取；不出现。
                }

                StEdge edge = graph.AddEdgeFront();
                edge.From = twin.To;
                edge.To = twin.From;
                edge.Twin = twin;
                twin.Twin = edge;
                edge.From.Incident = edge;
                if (prevEdge is not null)
                {
                    edge.Prev = prevEdge;
                    prevEdge.Next = edge;
                }

                prevEdge = edge;
                if (prevEdge.To == endNode)
                {
                    return;
                }

                if (twin.Prev?.Twin?.Prev is null)
                {
                    return;
                }

                StEdge pe = prevEdge;
                graph.MakeRib(ref pe, startSource, endSource);
                prevEdge = pe;
            }
        }

        List<Point2> pts = Discretize(vdEdge);
        StNode v0 = prevEdge is not null ? prevEdge.To : MakeNode(vd.Vertex0(vdEdge), from);
        for (int i = 1; i < pts.Count; i++)
        {
            StNode v1 = i < pts.Count - 1 ? graph.AddNodeFront(pts[i]) : MakeNode(vd.Vertex1(vdEdge), to);
            StEdge edge = graph.AddEdgeFront();
            edge.From = v0;
            edge.To = v1;
            edge.From.Incident = edge;
            if (prevEdge is not null)
            {
                edge.Prev = prevEdge;
                prevEdge.Next = edge;
            }

            prevEdge = edge;
            v0 = v1;
            if (i < pts.Count - 1)
            {
                StEdge pe = prevEdge;
                graph.MakeRib(ref pe, startSource, endSource);
                prevEdge = pe;
            }
        }

        vdEdgeToHe[vdEdge] = prevEdge;
    }

    private Point2 SourcePoint(int cell)
    {
        int s = vd.SourceIndex(cell);
        return vd.SourceCategory(cell) == VoronoiSourceCategory.SegmentStartPoint ? SegFrom(s) : SegTo(s);
    }

    private List<Point2> Discretize(int e)
    {
        int left = vd.Cell(e), right = vd.Cell(SegmentVoronoiDiagram.Twin(e));
        Point2 start = VertexPoint(vd.Vertex0(e)), end = VertexPoint(vd.Vertex1(e));
        bool pl = vd.ContainsPoint(left), pr = vd.ContainsPoint(right);
        if ((!pl && !pr) || !vd.IsPrimary(e))
        {
            return [start, end];
        }

        if (pl != pr)
        {
            Point2 p = SourcePoint(pl ? left : right);
            int s = vd.SourceIndex(pl ? right : left);
            return DiscretizeParabola(p, SegFrom(s), SegTo(s), start, end, discretizationStepSize, (float)transitioningAngle);
        }

        Point2 lp = SourcePoint(left), rp = SourcePoint(right);
        long d = ArachneMath.Dist(rp, lp);
        var middle = new Point2((lp.X + rp.X) / 2, (lp.Y + rp.Y) / 2);
        var axis = new Point2(-(rp.Y - lp.Y), rp.X - lp.X);
        long axisLen = ArachneMath.Norm(axis);
        long Projected(Point2 q) => (((q.X - middle.X) * axis.X) + ((q.Y - middle.Y) * axis.Y)) / axisLen;
        long startX = Projected(start), endX = Projected(end);
        float bound = (float)(0.5 / Math.Tan((Math.PI - transitioningAngle) * 0.5));
        long markStartX = (long)(-d * bound), markEndX = (long)(d * bound);
        var markStart = new Point2(middle.X + (axis.X * markStartX / axisLen), middle.Y + (axis.Y * markStartX / axisLen));
        var markEnd = new Point2(middle.X + (axis.X * markEndX / axisLen), middle.Y + (axis.Y * markEndX / axisLen));
        long dir = 1;
        if (startX > endX)
        {
            dir = -1;
            (markStart, markEnd) = (markEnd, markStart);
            (markStartX, markEndX) = (markEndX, markStartX);
        }

        var ret = new List<Point2> { start };
        bool addStart = markStartX * dir > startX * dir;
        bool addEnd = markEndX * dir > startX * dir;
        Point2 ab = ArachneMath.Sub(end, start);
        long abSize = ArachneMath.Norm(ab);
        long steps = (abSize + (discretizationStepSize / 2)) / discretizationStepSize;
        if (steps % 2 == 1)
        {
            steps++;
        }

        for (long step = 1; step < steps; step++)
        {
            var here = new Point2(start.X + (ab.X * step / steps), start.Y + (ab.Y * step / steps));
            long xHere = Projected(here);
            if (addStart && markStartX * dir < xHere * dir)
            {
                ret.Add(markStart);
                addStart = false;
            }

            if (addEnd && markEndX * dir < xHere * dir)
            {
                ret.Add(markEnd);
                addEnd = false;
            }

            ret.Add(here);
        }

        if (addEnd && markEndX * dir < endX * dir)
        {
            ret.Add(markEnd);
        }

        ret.Add(end);
        return ret;
    }

    internal static List<Point2> DiscretizeParabola(Point2 source, Point2 a, Point2 b, Point2 start, Point2 end, long step, float transitioningAngle)
    {
        var ret = new List<Point2>();
        Point2 ab = ArachneMath.Sub(b, a);
        long abSize = ArachneMath.Norm(ab);
        long sx = (((start.X - a.X) * ab.X) + ((start.Y - a.Y) * ab.Y)) / abSize;
        long ex = (((end.X - a.X) * ab.X) + ((end.Y - a.Y) * ab.Y)) / abSize;
        long sxex = ex - sx;
        long px = (((source.X - a.X) * ab.X) + ((source.Y - a.Y) * ab.Y)) / abSize;
        ArachneMath.ProjectInfinite(a, b, source, out Point2 pxx);
        Point2 ppxx = ArachneMath.Sub(pxx, source);
        long d = ArachneMath.Norm(ppxx);
        double rx = -ppxx.Y, ry = ppxx.X;
        double rl = Math.Sqrt((rx * rx) + (ry * ry));
        double cos = rl > 0 ? rx / rl : rx, sin = rl > 0 ? ry / rl : ry;
        if (d == 0)
        {
            ret.Add(start);
            ret.Add(end);
            return ret;
        }

        double markingBound = Math.Atan(transitioningAngle * 0.5);
        long msx = (long)(-markingBound * d);
        long mex = (long)(markingBound * d);
        long h = (msx * msx / (2 * d)) + (d / 2);
        Point2 markStart = ArachneMath.Add(ArachneMath.Rotated(msx, h, cos, sin), pxx);
        Point2 markEnd = ArachneMath.Add(ArachneMath.Rotated(mex, h, cos, sin), pxx);
        long dir = sx > ex ? -1 : 1;
        if (dir < 0)
        {
            (markStart, markEnd) = (markEnd, markStart);
            (msx, mex) = (mex, msx);
        }

        bool addStart = msx * dir > (sx - px) * dir && msx * dir < (ex - px) * dir;
        bool addEnd = mex * dir > (sx - px) * dir && mex * dir < (ex - px) * dir;
        Point2 apex = ArachneMath.Add(ArachneMath.Rotated(0, d / 2, cos, sin), pxx);
        bool addApex = (sx - px) * dir < 0 && (ex - px) * dir > 0;
        long steps = MedialAxisGeometry.RoundHalfAway(Math.Abs(ex - sx) / (double)step);
        ret.Add(start);
        for (long i = 1; i < steps; i++)
        {
            long x = sx + (sxex * i / steps) - px;
            long y = (x * x / (2 * d)) + (d / 2);
            if (addStart && msx * dir < x * dir)
            {
                ret.Add(markStart);
                addStart = false;
            }

            if (addApex && x * dir > 0)
            {
                ret.Add(apex);
                addApex = false;
            }

            if (addEnd && mex * dir < x * dir)
            {
                ret.Add(markEnd);
                addEnd = false;
            }

            ret.Add(ArachneMath.Add(ArachneMath.Rotated(x, y, cos, sin), pxx));
        }

        if (addApex)
        {
            ret.Add(apex);
        }

        if (addEnd)
        {
            ret.Add(markEnd);
        }

        ret.Add(end);
        return ret;
    }

    private void SeparatePointyQuadEndNodes()
    {
        var visited = new HashSet<StNode>(ReferenceEqualityComparer.Instance);
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (e.Prev is not null)
            {
                continue;
            }

            if (!visited.Add(e.From))
            {
                StNode copy = graph.AddNodeBack(e.From.CloneData());
                copy.Incident = e;
                e.From = copy;
                e.Twin!.To = copy;
            }
        }
    }

    // ---------------------------------------------------------------- 过渡

    public List<List<ExtrusionLine>> GenerateToolpaths()
    {
        toolpaths = [];
        UpdateIsCentral();

        // 原版 filterCentral 的入口条件为 "isLocalMaximum() && !isLocalMaximum()"，恒假，不起作用；filter_outermost_central_edges 缺省为假。
        UpdateBeadCount();
        FilterNoncentralRegions();
        GenerateTransitioningRibs();
        GenerateExtraRibs();
        GenerateSegments();
        return toolpaths;
    }

    private void UpdateIsCentral()
    {
        long outerFilter = beading.GetTransitionThickness(0) / 2;
        float cap = (float)Math.Sin(beading.TransitioningAngle * 0.5);
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (e.Twin is null)
            {
                continue;
            }

            if (e.Twin.CentralIsSet)
            {
                e.SetCentral(e.Twin.IsCentral);
            }
            else if (e.Type == StEdgeType.ExtraVd)
            {
                e.SetCentral(false);
            }
            else if (Math.Max(e.From.R, e.To.R) < outerFilter)
            {
                e.SetCentral(false);
            }
            else
            {
                long dR = Math.Abs(e.To.R - e.From.R);
                long dD = e.Length;
                e.SetCentral(dR < dD * cap);
            }
        }
    }

    private void UpdateBeadCount()
    {
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (e.IsCentral)
            {
                e.To.BeadCount = beading.GetOptimalBeadCount(e.To.R * 2);
            }
        }

        for (StNode? n = graph.NodeHead; n is not null; n = n.ListNext)
        {
            if (!n.IsLocalMaximum())
            {
                continue;
            }

            if (n.R < 0)
            {
                n.R = long.MaxValue;
                StEdge e = n.Incident!;
                do
                {
                    n.R = Math.Min(n.R, e.To.R + e.Length);
                    e = e.Twin!.Next!;
                }
                while (e != n.Incident);
            }

            n.BeadCount = beading.GetOptimalBeadCount(n.R * 2);
        }
    }

    private static bool IsEndOfCentral(StEdge edgeTo)
    {
        if (!edgeTo.IsCentral)
        {
            return false;
        }

        if (edgeTo.Next is null)
        {
            return true;
        }

        for (StEdge? e = edgeTo.Next; e is not null && e != edgeTo.Twin; e = e.Twin!.Next)
        {
            if (e.IsCentral)
            {
                return false;
            }
        }

        return true;
    }

    private void FilterNoncentralRegions()
    {
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (!IsEndOfCentral(e))
            {
                continue;
            }

            FilterNoncentralRegions(e, e.To.BeadCount, 0, 400_000);
        }
    }

    private bool FilterNoncentralRegions(StEdge toEdge, long beadCount, long traveled, long maxDist)
    {
        long r = toEdge.To.R;
        StEdge? next = toEdge.Next;
        for (; next is not null && next != toEdge.Twin; next = next.Twin!.Next)
        {
            if (next.To.R >= r || ArachneMath.ShorterThen(ArachneMath.Sub(next.To.P, next.From.P), 10_000))
            {
                break;
            }
        }

        if (next == toEdge.Twin || next is null)
        {
            return false;
        }

        long length = next.Length;
        bool dissolve;
        if (next.To.BeadCount == beadCount)
        {
            dissolve = true;
        }
        else if (next.To.BeadCount < 0)
        {
            dissolve = FilterNoncentralRegions(next, beadCount, traveled + length, maxDist);
        }
        else
        {
            dissolve = traveled + length < maxDist && Math.Abs(next.To.BeadCount - beadCount) == 1;
        }

        if (dissolve)
        {
            next.SetCentral(true);
            next.Twin!.SetCentral(true);
            next.To.BeadCount = beading.GetOptimalBeadCount(next.To.R * 2);
            next.To.TransitionRatio = 0;
        }

        return dissolve;
    }

    private void GenerateTransitioningRibs()
    {
        GenerateTransitionMids();
        FilterTransitionMids();
        GenerateAllTransitionEnds();
        ApplyTransitions();

        // 原版的过渡表由局部 shared_ptr 持有，本步结束即失效（weak_ptr 过期）。
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            e.Transitions = null;
            e.TransitionEnds = null;
        }
    }

    private void GenerateTransitionMids()
    {
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (!e.IsCentral)
            {
                continue;
            }

            long startR = e.From.R, endR = e.To.R;
            long startCount = e.From.BeadCount, endCount = e.To.BeadCount;
            if (startR >= endR || startCount == endCount)
            {
                continue;
            }

            long edgeSize = e.Length;
            for (long lower = startCount; lower < endCount; lower++)
            {
                long midR = beading.GetTransitionThickness(lower) / 2;
                midR = Math.Max(Math.Min(midR, endR), startR);
                long midPos = edgeSize * (midR - startR) / (endR - startR);
                if (!e.HasTransitions(ignoreEmpty: true))
                {
                    e.Transitions = new LinkedList<TransitionMiddle>();
                }

                e.Transitions!.AddLast(new TransitionMiddle(midPos, (int)lower, midR));
            }
        }
    }

    private void FilterTransitionMids()
    {
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (!e.HasTransitions())
            {
                continue;
            }

            LinkedList<TransitionMiddle> transitions = e.Transitions!;
            long abSize = e.Length;
            List<(StEdge Edge, LinkedListNode<TransitionMiddle> Node)> back = DissolveNearbyTransitions(e, transitions.Last!.Value, abSize - transitions.Last.Value.Pos, transitionFilterDist, true);
            bool dissolveBack = back.Count > 0;
            foreach ((StEdge refEdge, LinkedListNode<TransitionMiddle> node) in back)
            {
                DissolveBeadCountRegion(e, transitions.Last!.Value.LowerBeadCount + 1, transitions.Last.Value.LowerBeadCount);
                if (node.List is not null)
                {
                    refEdge.Transitions!.Remove(node);
                }
            }

            if (transitions.Count == 0)
            {
                continue;
            }

            {
                long count = transitions.Last!.Value.LowerBeadCount;
                long upperHalf = (long)((1.0 - beading.GetTransitionAnchorPos(count)) * beading.GetTransitioningLength(count));
                dissolveBack |= FilterEndOfCentralTransition(e, abSize - transitions.Last.Value.Pos, upperHalf, count);
            }

            if (dissolveBack)
            {
                transitions.RemoveLast();
            }

            if (transitions.Count == 0)
            {
                continue;
            }

            List<(StEdge Edge, LinkedListNode<TransitionMiddle> Node)> front = DissolveNearbyTransitions(e.Twin!, transitions.First!.Value, transitions.First.Value.Pos, transitionFilterDist, false);
            bool dissolveFront = front.Count > 0;
            foreach ((StEdge refEdge, LinkedListNode<TransitionMiddle> node) in front)
            {
                DissolveBeadCountRegion(e.Twin!, transitions.First!.Value.LowerBeadCount, transitions.First.Value.LowerBeadCount + 1);
                if (node.List is not null)
                {
                    refEdge.Transitions!.Remove(node);
                }
            }

            {
                long count = transitions.First!.Value.LowerBeadCount;
                long lowerHalf = (long)(beading.GetTransitionAnchorPos(count) * beading.GetTransitioningLength(count));
                dissolveFront |= FilterEndOfCentralTransition(e.Twin!, transitions.First.Value.Pos, lowerHalf, count + 1);
            }

            if (dissolveFront)
            {
                transitions.RemoveFirst();
            }
        }
    }

    private List<(StEdge Edge, LinkedListNode<TransitionMiddle> Node)> DissolveNearbyTransitions(StEdge edgeToStart, TransitionMiddle origin, long traveled, long maxDist, bool goingUp)
    {
        var result = new List<(StEdge, LinkedListNode<TransitionMiddle>)>();
        if (traveled > maxDist)
        {
            return result;
        }

        bool shouldDissolve = true;
        for (StEdge? e = edgeToStart.Next; e is not null && e != edgeToStart.Twin; e = e.Twin!.Next)
        {
            if (!e.IsCentral)
            {
                continue;
            }

            long abSize = e.Length;
            bool aligned = e.IsUpward();
            StEdge alignedEdge = aligned ? e : e.Twin!;
            bool seen = false;
            long radiusHere = e.From.R;
            bool resultIsOdd = (origin.LowerBeadCount % 2 != 0) == goingUp;
            long widthDeviation = Math.Abs(origin.FeatureRadius - radiusHere) * 2;
            long lineDeviation = resultIsOdd ? widthDeviation : widthDeviation / 2;
            if (lineDeviation > allowedFilterDeviation)
            {
                shouldDissolve = false;
            }

            if (shouldDissolve && alignedEdge.HasTransitions())
            {
                for (LinkedListNode<TransitionMiddle>? t = alignedEdge.Transitions!.First; t is not null; t = t.Next)
                {
                    long pos = aligned ? t.Value.Pos : abSize - t.Value.Pos;
                    if (traveled + pos < maxDist && t.Value.LowerBeadCount == origin.LowerBeadCount)
                    {
                        result.Add((alignedEdge, t));
                        seen = true;
                    }
                }
            }

            if (shouldDissolve && !seen)
            {
                List<(StEdge, LinkedListNode<TransitionMiddle>)> here = DissolveNearbyTransitions(e, origin, traveled + abSize, maxDist, goingUp);
                if (here.Count == 0)
                {
                    result.Clear();
                    return result;
                }

                result.AddRange(here);
                shouldDissolve = shouldDissolve && result.Count > 0;
            }
        }

        if (!shouldDissolve)
        {
            result.Clear();
        }

        return result;
    }

    private static void DissolveBeadCountRegion(StEdge edgeToStart, long from, long to)
    {
        if (edgeToStart.To.BeadCount != from)
        {
            return;
        }

        edgeToStart.To.BeadCount = to;
        for (StEdge? e = edgeToStart.Next; e is not null && e != edgeToStart.Twin; e = e.Twin!.Next)
        {
            if (e.IsCentral)
            {
                DissolveBeadCountRegion(e, from, to);
            }
        }
    }

    private static bool FilterEndOfCentralTransition(StEdge edgeToStart, long traveled, long maxDist, long replacingCount)
    {
        if (traveled > maxDist)
        {
            return false;
        }

        bool isEnd = true;
        bool shouldDissolve = false;
        for (StEdge? next = edgeToStart.Next; next is not null && next != edgeToStart.Twin; next = next.Twin!.Next)
        {
            if (next.IsCentral)
            {
                shouldDissolve |= FilterEndOfCentralTransition(next, traveled + next.Length, maxDist, replacingCount);
                isEnd = false;
            }
        }

        if (isEnd && traveled < maxDist)
        {
            shouldDissolve = true;
        }

        if (shouldDissolve)
        {
            edgeToStart.To.BeadCount = replacingCount;
        }

        return shouldDissolve;
    }

    private void GenerateAllTransitionEnds()
    {
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (!e.HasTransitions())
            {
                continue;
            }

            foreach (TransitionMiddle mid in e.Transitions!)
            {
                GenerateTransitionEnds(e, mid.Pos, mid.LowerBeadCount);
            }
        }
    }

    private void GenerateTransitionEnds(StEdge edge, long midPos, long lowerCount)
    {
        long abSize = edge.Length;
        long transitionLength = beading.GetTransitioningLength(lowerCount);
        float anchor = beading.GetTransitionAnchorPos(lowerCount);
        float midRest = anchor * 1.0f;
        {
            long startPos = abSize - midPos;
            long half = (long)(anchor * (float)transitionLength);
            GenerateTransitionEnd(edge.Twin!, startPos, startPos + half, half, midRest, 0, lowerCount);
        }

        {
            long half = (long)((1.0 - anchor) * transitionLength);
            GenerateTransitionEnd(edge, midPos, midPos + half, half, midRest, 1.0f, lowerCount);
        }
    }

    private static bool GenerateTransitionEnd(StEdge edge, long startPos, long endPos, long halfLength, double startRest, double endRest, long lowerCount)
    {
        long abSize = edge.Length;
        bool goingUp = endRest > startRest;
        if (!edge.IsCentral)
        {
            return false;
        }

        if (endPos > abSize)
        {
            float rest = (float)(endRest - ((startRest - endRest) * (endPos - abSize) / (startPos - endPos)));
            long centralCount = 0;
            for (StEdge? o = edge.Next; o is not null && o != edge.Twin; o = o.Twin!.Next)
            {
                if (o.IsCentral)
                {
                    centralCount++;
                }
            }

            bool onlyDown = true;
            bool recursed = false;
            for (StEdge? o = edge.Next; o is not null && o != edge.Twin;)
            {
                StEdge? next = o.Twin!.Next;
                if (!o.IsCentral)
                {
                    o = next;
                    continue;
                }

                if (centralCount > 1 && goingUp && IsGoingDown(o, 0, endPos - abSize + halfLength, lowerCount))
                {
                    o = next;
                    continue;
                }

                bool down = GenerateTransitionEnd(o, 0, endPos - abSize, halfLength, rest, endRest, lowerCount);
                onlyDown &= down;
                o = next;
                recursed = true;
            }

            if (!goingUp || (recursed && !onlyDown))
            {
                edge.To.TransitionRatio = rest;
                edge.To.BeadCount = lowerCount;
            }

            return onlyDown;
        }

        bool isLowerEnd = endRest == 0;
        StEdge upward;
        long pos;
        if (edge.IsUpward())
        {
            upward = edge;
            pos = endPos;
        }
        else
        {
            upward = edge.Twin!;
            pos = abSize - endPos;
        }

        upward.TransitionEnds ??= [];
        List<TransitionEnd> ends = upward.TransitionEnds;
        var end = new TransitionEnd(pos, (int)lowerCount, isLowerEnd);
        if (ends.Count == 0 || pos < ends[0].Pos)
        {
            ends.Insert(0, end);
        }
        else
        {
            ends.Add(end);
        }

        return false;
    }

    private static bool IsGoingDown(StEdge outgoing, long traveled, long maxDist, long lowerCount)
    {
        if (outgoing.To.R == 0)
        {
            return true;
        }

        bool isUpward = outgoing.To.R >= outgoing.From.R;
        StEdge upward = isUpward ? outgoing : outgoing.Twin!;
        if (outgoing.To.BeadCount > lowerCount + 1)
        {
            return false;
        }

        long length = outgoing.Length;
        if (upward.HasTransitions())
        {
            TransitionMiddle mid = isUpward ? upward.Transitions!.First!.Value : upward.Transitions!.Last!.Value;
            if (mid.LowerBeadCount == lowerCount && ((isUpward && mid.Pos + traveled < maxDist) || (!isUpward && length - mid.Pos + traveled < maxDist)))
            {
                return true;
            }
        }

        if (traveled + length > maxDist)
        {
            return false;
        }

        if (outgoing.To.BeadCount <= lowerCount && !(outgoing.To.BeadCount == lowerCount && outgoing.To.TransitionRatio > 0.0))
        {
            return true;
        }

        bool onlyDown = true;
        bool recursed = false;
        for (StEdge? next = outgoing.Next; next is not null && next != outgoing.Twin; next = next.Twin!.Next)
        {
            if (!next.IsCentral)
            {
                continue;
            }

            onlyDown &= IsGoingDown(next, traveled + length, maxDist, lowerCount);
            recursed = true;
        }

        return recursed && onlyDown;
    }

    private void ApplyTransitions()
    {
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (e.Twin is null || !e.Twin.HasTransitionEnds())
            {
                continue;
            }

            long length = e.Length;
            List<TransitionEnd> twinEnds = e.Twin.TransitionEnds!;
            if (!e.HasTransitionEnds())
            {
                e.TransitionEnds = [];
            }

            foreach (TransitionEnd end in twinEnds)
            {
                e.TransitionEnds!.Add(new TransitionEnd(length - end.Pos, end.LowerBeadCount, end.IsLowerEnd));
            }

            twinEnds.Clear();
        }

        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (!e.HasTransitionEnds())
            {
                continue;
            }

            List<TransitionEnd> ends = e.TransitionEnds!;
            TransitionEnd[] sorted = [.. ends];
            StableSort.Sort(sorted, Comparer<TransitionEnd>.Create(static (x, y) => x.Pos.CompareTo(y.Pos)));
            ends.Clear();
            ends.AddRange(sorted);
            StNode from = e.From, to = e.To;
            Point2 a = from.P;
            Point2 ab = ArachneMath.Sub(to.P, from.P);
            long abSize = ArachneMath.Norm(ab);
            StEdge last = e;
            foreach (TransitionEnd end in sorted)
            {
                long newCount = end.IsLowerEnd ? end.LowerBeadCount : end.LowerBeadCount + 1;
                long endPos = end.Pos;
                StNode close = endPos < abSize / 2 ? from : to;
                if ((endPos < SnapDist || endPos > abSize - SnapDist) && close.BeadCount == newCount)
                {
                    close.TransitionRatio = 0;
                    continue;
                }

                Point2 mid = ArachneMath.Add(a, ArachneMath.Normal(ab, endPos));
                last = graph.InsertNode(last, mid, newCount);
            }
        }
    }

    private void GenerateExtraRibs()
    {
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (!e.IsCentral || ArachneMath.ShorterThen(ArachneMath.Sub(e.To.P, e.From.P), discretizationStepSize) || e.From.R >= e.To.R)
            {
                continue;
            }

            List<long> ribs = beading.GetNonlinearThicknesses(e.From.BeadCount);
            if (ribs.Count == 0)
            {
                continue;
            }

            StNode from = e.From, to = e.To;
            Point2 a = from.P;
            Point2 ab = ArachneMath.Sub(to.P, from.P);
            long abSize = ArachneMath.Norm(ab);
            long aR = from.R, bR = to.R;
            StEdge last = e;
            foreach (long rib in ribs)
            {
                if (rib / 2 <= aR)
                {
                    continue;
                }

                if (rib / 2 >= bR)
                {
                    break;
                }

                long newCount = Math.Min(e.From.BeadCount, e.To.BeadCount);
                long endPos = abSize * ((rib / 2) - aR) / (bR - aR);
                StNode close = endPos < abSize / 2 ? from : to;
                if ((endPos < SnapDist || endPos > abSize - SnapDist) && close.BeadCount == newCount)
                {
                    close.TransitionRatio = 0;
                    continue;
                }

                Point2 mid = ArachneMath.Add(a, ArachneMath.Normal(ab, endPos));
                last = graph.InsertNode(last, mid, newCount);
            }
        }
    }

    // ---------------------------------------------------------------- 出线

    private void GenerateSegments()
    {
        var upward = new List<StEdge>();
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (e.Prev is not null && e.Next is not null && e.IsUpward())
            {
                upward.Add(e);
            }
        }

        StEdge[] mids = [.. upward];
        StableSort.Sort(mids, Comparer<StEdge>.Create((x, y) => UpwardLess(x, y) ? -1 : UpwardLess(y, x) ? 1 : 0));
        for (StNode? n = graph.NodeHead; n is not null; n = n.ListNext)
        {
            if (n.BeadCount <= 0)
            {
                continue;
            }

            if (n.TransitionRatio == 0)
            {
                n.Beading = new BeadingPropagation(beading.Compute(n.R * 2, n.BeadCount));
            }
            else
            {
                Beading low = beading.Compute(n.R * 2, n.BeadCount);
                Beading high = beading.Compute(n.R * 2, n.BeadCount + 1);
                n.Beading = new BeadingPropagation(Interpolate(low, 1.0 - n.TransitionRatio, high));
            }
        }

        PropagateBeadingsUpward(mids);
        PropagateBeadingsDownward(mids);
        GenerateJunctions();
        ConnectJunctions();
        GenerateLocalMaximaSingleBeads();
    }

    private static bool UpwardLess(StEdge a, StEdge b)
    {
        if (a.To.R == b.To.R)
        {
            bool aFlat = a.From.R == a.To.R, bFlat = b.From.R == b.To.R;
            if (aFlat && bFlat)
            {
                const long Max = long.MaxValue;
                long ad = Math.Min(a.DistToGoUp() ?? Max, a.Twin!.DistToGoUp() ?? Max) - a.Length;
                long bd = Math.Min(b.DistToGoUp() ?? Max, b.Twin!.DistToGoUp() ?? Max) - b.Length;
                return ad < bd;
            }

            if (aFlat)
            {
                return true;
            }

            if (bFlat)
            {
                return false;
            }
        }

        return a.To.R > b.To.R;
    }

    private static void PropagateBeadingsUpward(StEdge[] mids)
    {
        for (int i = mids.Length - 1; i >= 0; i--)
        {
            StEdge up = mids[i];
            if (up.To.BeadCount >= 0 || up.From.Beading is null || up.To.Beading is not null)
            {
                continue;
            }

            BeadingPropagation upper = up.From.Beading.Copy();
            upper.DistToBottomSource += up.Length;
            upper.IsUpwardPropagatedOnly = true;
            up.To.Beading = upper;
        }
    }

    private void PropagateBeadingsDownward(StEdge[] mids)
    {
        foreach (StEdge mid in mids)
        {
            if (mid.IsCentral)
            {
                continue;
            }

            if (mid.From.R == mid.To.R && mid.From.Beading is not null && mid.To.Beading is null)
            {
                PropagateBeadingsDownward(mid.Twin!);
            }
            else
            {
                PropagateBeadingsDownward(mid);
            }
        }
    }

    private void PropagateBeadingsDownward(StEdge toPeak)
    {
        long length = toPeak.Length;
        BeadingPropagation top = GetOrCreateBeading(toPeak.To);
        if (toPeak.From.Beading is null)
        {
            BeadingPropagation propagated = top.Copy();
            propagated.DistFromTopSource += length;
            toPeak.From.Beading = propagated;
            return;
        }

        BeadingPropagation bottom = toPeak.From.Beading;
        long total = top.DistFromTopSource + length + bottom.DistToBottomSource;
        double ratioOfTop = (float)bottom.DistToBottomSource / Math.Min(total, beadingPropagationTransitionDist);
        ratioOfTop = Math.Max(0.0, ratioOfTop);
        if (ratioOfTop >= 1.0)
        {
            bottom.AssignFrom(top);
            bottom.DistFromTopSource += length;
        }
        else
        {
            Beading merged = Interpolate(top.Beading, ratioOfTop, bottom.Beading, toPeak.From.R);
            bottom.AssignFrom(new BeadingPropagation(merged));
        }
    }

    private static Beading Interpolate(Beading left, double ratioLeft, Beading right, long switchingRadius)
    {
        Beading ret = Interpolate(left, ratioLeft, right);
        int next;
        for (next = left.ToolpathLocations.Count - 1; next >= 0; next--)
        {
            if (switchingRadius > left.ToolpathLocations[next])
            {
                break;
            }
        }

        if (next < 0 || next + 1 == left.ToolpathLocations.Count || next >= ret.ToolpathLocations.Count || next >= right.ToolpathLocations.Count)
        {
            return ret;
        }

        if (ret.ToolpathLocations[next] > switchingRadius)
        {
            float newRatio = (float)(switchingRadius - right.ToolpathLocations[next]) / (float)(left.ToolpathLocations[next] - right.ToolpathLocations[next]);
            newRatio = (float)Math.Min(1.0, newRatio + 0.1);
            return Interpolate(left, newRatio, right);
        }

        return ret;
    }

    private static Beading Interpolate(Beading left, double ratioLeft, Beading right)
    {
        float ratioRight = (float)(1.0 - ratioLeft);
        Beading ret = (left.TotalThickness > right.TotalThickness ? left : right).Clone();
        int n = Math.Min(left.BeadWidths.Count, right.BeadWidths.Count);
        for (int i = 0; i < n; i++)
        {
            ret.BeadWidths[i] = left.BeadWidths[i] == 0 || right.BeadWidths[i] == 0 ? 0 : (long)((ratioLeft * left.BeadWidths[i]) + (ratioRight * right.BeadWidths[i]));
            ret.ToolpathLocations[i] = (long)((ratioLeft * left.ToolpathLocations[i]) + (ratioRight * right.ToolpathLocations[i]));
        }

        return ret;
    }

    private void GenerateJunctions()
    {
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (e.From.R > e.To.R)
            {
                continue;
            }

            long startR = e.To.R, endR = e.From.R;
            if ((e.From.BeadCount == e.To.BeadCount && e.From.BeadCount >= 0) || endR >= startR)
            {
                continue;
            }

            Beading b = GetOrCreateBeading(e.To).Beading;
            var ret = new List<Junction>();
            e.Junctions = ret;
            Point2 a = e.To.P;
            Point2 ab = ArachneMath.Sub(e.From.P, e.To.P);
            int count = b.ToolpathLocations.Count;
            long idx;
            for (idx = (Math.Max(1, count) - 1) / 2; idx >= 0 && idx < count; idx--)
            {
                if (b.ToolpathLocations[(int)idx] <= startR + 1)
                {
                    break;
                }
            }

            // 原版 size_t 下标：循环走过 0 后回绕为最大值，"下标 + 1 &lt; 个数" 此时为 0 &lt; 个数。
            if (idx + 1 < count && b.ToolpathLocations[(int)(idx + 1)] <= startR + 5000 && b.TotalThickness < startR + 5000)
            {
                idx++;
            }

            for (; idx >= 0 && idx < count; idx--)
            {
                long beadR = b.ToolpathLocations[(int)idx];
                if (beadR < endR)
                {
                    break;
                }

                var junction = new Point2(a.X + (ab.X * (beadR - startR) / (endR - startR)), a.Y + (ab.Y * (beadR - startR) / (endR - startR)));
                if (beadR > startR - 5000)
                {
                    junction = a;
                }

                ret.Add(new Junction(junction, b.BeadWidths[(int)idx], (int)idx));
            }
        }
    }

    private BeadingPropagation GetOrCreateBeading(StNode node)
    {
        if (node.Beading is null)
        {
            if (node.BeadCount == -1)
            {
                BeadingPropagation? nearest = GetNearestBeading(node, 100_000);
                if (nearest is not null)
                {
                    return nearest;
                }

                long dist = long.MaxValue;
                bool first = true;
                for (StEdge? e = node.Incident; e is not null && (first || e != node.Incident); e = e.Twin!.Next)
                {
                    dist = Math.Min(dist, e.To.R + e.Length);
                    first = false;
                }

                node.BeadCount = beading.GetOptimalBeadCount(dist * 2);
            }

            node.Beading = new BeadingPropagation(beading.Compute(node.R * 2, node.BeadCount));
        }

        return node.Beading;
    }

    private static BeadingPropagation? GetNearestBeading(StNode node, long maxDist)
    {
        var heap = new List<(StEdge Edge, long Dist)>();
        void Push(StEdge e, long d)
        {
            heap.Add((e, d));
            int i = heap.Count - 1;
            while (i > 0)
            {
                int p = (i - 1) / 2;
                if (heap[p].Dist <= heap[i].Dist)
                {
                    break;
                }

                (heap[p], heap[i]) = (heap[i], heap[p]);
                i = p;
            }
        }

        (StEdge Edge, long Dist) Pop()
        {
            (StEdge, long) top = heap[0];
            heap[0] = heap[^1];
            heap.RemoveAt(heap.Count - 1);
            int i = 0;
            while (true)
            {
                int l = (2 * i) + 1, r = l + 1, m = i;
                if (l < heap.Count && heap[l].Dist < heap[m].Dist)
                {
                    m = l;
                }

                if (r < heap.Count && heap[r].Dist < heap[m].Dist)
                {
                    m = r;
                }

                if (m == i)
                {
                    break;
                }

                (heap[m], heap[i]) = (heap[i], heap[m]);
                i = m;
            }

            return top;
        }

        bool first = true;
        for (StEdge? o = node.Incident; o is not null && (first || o != node.Incident); o = o.Twin!.Next)
        {
            Push(o, o.Length);
            first = false;
        }

        for (int counter = 0; counter < BeadSearchMax; counter++)
        {
            if (heap.Count == 0)
            {
                return null;
            }

            (StEdge edge, long dist) = Pop();
            if (dist > maxDist)
            {
                return null;
            }

            if (edge.To.Beading is not null)
            {
                return edge.To.Beading;
            }

            for (StEdge? f = edge.Next; f is not null && f != edge.Twin; f = f.Twin!.Next)
            {
                Push(f, dist + f.Length);
            }
        }

        return null;
    }

    private void AddToolpathSegment(Junction from, Junction to, bool isOdd, bool forceNew, bool fromIs3Way, bool toIs3Way)
    {
        if (from == to)
        {
            return;
        }

        int inset = from.Perimeter;
        while (toolpaths.Count <= inset)
        {
            toolpaths.Add([]);
        }

        List<ExtrusionLine> lines = toolpaths[inset];
        if (lines.Count == 0 || lines[^1].IsOdd != isOdd || lines[^1].Junctions[^1].Perimeter != inset)
        {
            forceNew = true;
        }

        if (!forceNew && ArachneMath.ShorterThen(ArachneMath.Sub(lines[^1].Junctions[^1].P, from.P), 10_000) && Math.Abs(lines[^1].Junctions[^1].W - from.W) < 10_000 && !fromIs3Way)
        {
            lines[^1].Junctions.Add(to);
        }
        else if (!forceNew && ArachneMath.ShorterThen(ArachneMath.Sub(lines[^1].Junctions[^1].P, to.P), 10_000) && Math.Abs(lines[^1].Junctions[^1].W - to.W) < 10_000 && !toIs3Way)
        {
            lines[^1].Junctions.Add(from);
        }
        else
        {
            var line = new ExtrusionLine(inset, isOdd);
            line.Junctions.Add(from);
            line.Junctions.Add(to);
            lines.Add(line);
        }
    }

    private void ConnectJunctions()
    {
        // 原版 ankerl::unordered_dense::set：按插入次序存放，删除时以末元素顶替；begin() 为首元素。
        var unprocessed = new List<StEdge>();
        var position = new Dictionary<StEdge, int>(ReferenceEqualityComparer.Instance);
        for (StEdge? e = graph.EdgeHead; e is not null; e = e.ListNext)
        {
            if (e.Prev is null && position.TryAdd(e, unprocessed.Count))
            {
                unprocessed.Add(e);
            }
        }

        void Erase(StEdge e)
        {
            if (!position.Remove(e, out int at))
            {
                return;
            }

            StEdge last = unprocessed[^1];
            unprocessed.RemoveAt(unprocessed.Count - 1);
            if (at < unprocessed.Count)
            {
                unprocessed[at] = last;
                position[last] = at;
            }
        }

        var passedOdd = new HashSet<StEdge>(ReferenceEqualityComparer.Instance);
        while (unprocessed.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            StEdge domainStart = unprocessed[0];
            StEdge? quadStart = domainStart;
            bool newDomainStart = true;
            do
            {
                StEdge quadEnd = quadStart!;
                while (quadEnd.Next is not null)
                {
                    quadEnd = quadEnd.Next;
                }

                StEdge toPeak = GetQuadMaxRedgeTo(quadStart!);
                StEdge fromPeak = toPeak.Next!;
                Erase(quadStart!);
                if (!toPeak.HasJunctions())
                {
                    toPeak.Junctions = [];
                }

                List<Junction> fromJ = [.. toPeak.Junctions!];
                if (!fromPeak.Twin!.HasJunctions())
                {
                    fromPeak.Twin.Junctions = [];
                }

                List<Junction> toJ = [.. fromPeak.Twin.Junctions!];
                if (toPeak.Prev is not null)
                {
                    List<Junction> fromPrev = toPeak.Prev.Junctions ?? [];
                    while (fromJ.Count > 0 && fromPrev.Count > 0 && fromJ[^1].Perimeter <= fromPrev[0].Perimeter)
                    {
                        fromJ.RemoveAt(fromJ.Count - 1);
                    }

                    fromJ.AddRange(fromPrev);
                }

                if (fromPeak.Next is not null)
                {
                    List<Junction> toNext = fromPeak.Next.Twin!.Junctions ?? [];
                    while (toJ.Count > 0 && toNext.Count > 0 && toJ[^1].Perimeter <= toNext[0].Perimeter)
                    {
                        toJ.RemoveAt(toJ.Count - 1);
                    }

                    toJ.AddRange(toNext);
                }

                int segmentCount = Math.Min(fromJ.Count, toJ.Count);
                for (int r = 0; r < segmentCount; r++)
                {
                    Junction from = fromJ[fromJ.Count - 1 - r];
                    Junction to = toJ[toJ.Count - 1 - r];
                    bool fromIsOdd = quadStart!.To.BeadCount > 0 && quadStart.To.BeadCount % 2 == 1 && quadStart.To.TransitionRatio == 0
                        && r == segmentCount - 1 && ArachneMath.ShorterThen(ArachneMath.Sub(from.P, quadStart.To.P), 5000);
                    bool toIsOdd = quadEnd.From.BeadCount > 0 && quadEnd.From.BeadCount % 2 == 1 && quadEnd.From.TransitionRatio == 0
                        && r == segmentCount - 1 && ArachneMath.ShorterThen(ArachneMath.Sub(to.P, quadEnd.From.P), 5000);
                    bool isOddSegment = fromIsOdd && toIsOdd;
                    if (isOddSegment && passedOdd.Contains(quadStart.Next!.Twin!))
                    {
                        continue;
                    }

                    bool from3 = fromIsOdd && quadStart.To.IsMultiIntersection();
                    bool to3 = toIsOdd && quadEnd.From.IsMultiIntersection();
                    passedOdd.Add(quadStart.Next!);
                    AddToolpathSegment(from, to, isOddSegment, newDomainStart, from3, to3);
                }

                newDomainStart = false;
                quadStart = quadStart!.GetNextUnconnected();
            }
            while (quadStart != domainStart && quadStart is not null);
        }
    }

    private static StEdge GetQuadMaxRedgeTo(StEdge quadStart)
    {
        long maxR = -1;
        StEdge? ret = null;
        for (StEdge? e = quadStart; e is not null; e = e.Next)
        {
            long r = e.To.R;
            if (r > maxR)
            {
                maxR = r;
                ret = e;
            }
        }

        if (ret!.Next is null && ret.To.R - 5000 < ret.From.R)
        {
            ret = ret.Prev!;
        }

        return ret;
    }

    private void GenerateLocalMaximaSingleBeads()
    {
        for (StNode? node = graph.NodeHead; node is not null; node = node.ListNext)
        {
            if (node.Beading is null)
            {
                continue;
            }

            Beading b = node.Beading.Beading;
            if (b.BeadWidths.Count % 2 == 1 && node.IsLocalMaximum(true) && !node.IsCentral())
            {
                int inset = b.BeadWidths.Count / 2;
                while (toolpaths.Count <= inset)
                {
                    toolpaths.Add([]);
                }

                var line = new ExtrusionLine(inset, true);
                long width = b.BeadWidths[inset];
                long r = width / 8;
                for (int s = 0; s < 6; s++)
                {
                    float angle = (float)(2.0 * Math.PI / 6 * s);
                    line.Junctions.Add(new Junction(ArachneMath.Add(node.P, MedialAxisGeometry.RoundPoint(r * Math.Cos(angle), r * Math.Sin(angle))), width, inset));
                }

                toolpaths[inset].Add(line);
            }
        }
    }
}
