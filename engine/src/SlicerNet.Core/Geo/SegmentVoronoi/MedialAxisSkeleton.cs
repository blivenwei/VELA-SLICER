using System;
using System.Collections.Generic;
using System.Threading;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

internal sealed class ThickChain
{
    public List<Point2> Points { get; } = [];

    public List<double> Widths { get; } = [];

    public bool StartFree { get; set; }

    public bool EndFree { get; set; }

    public Point2 First => Points[0];

    public Point2 Last => Points[^1];

    public void Reverse()
    {
        Points.Reverse();
        Widths.Reverse();
        (StartFree, EndFree) = (EndFree, StartFree);
    }

    public double Length()
    {
        double sum = 0;
        for (int i = 1; i < Points.Count; i++)
        {
            sum += MedialAxisGeometry.Length(Points[i - 1], Points[i]);
        }

        return sum;
    }

    public double MaxWidth()
    {
        double m = Widths[0];
        for (int i = 1; i < Widths.Count; i++)
        {
            if (Widths[i] > m)
            {
                m = Widths[i];
            }
        }

        return m;
    }

    public ThickPolyline ToRecord() => new(Points.ToArray(), Widths.ToArray(), StartFree, EndFree);
}

/// <summary>中轴线骨架提取（行为照〔Lix Geometry/MedialAxis.cpp〕MedialAxis::build / validate_edge / process_edge_neighbors）：在线段 Voronoi
/// 上挑出位于多边形内、宽度合格的主边，再沿"恰有一条有效后继"的顶点把它们串成带宽折线。</summary>
internal sealed class MedialAxisSkeleton
{
    private readonly SegmentVoronoiDiagram _vd;
    private readonly IReadOnlyList<(Point2 A, Point2 B)> _segments;
    private readonly double _minWidth;
    private readonly double _maxWidth;

    // 按孪生对（半边号 / 2）存：是否有效（未被串走）、偶数号半边方向上的起止宽度。
    private readonly bool[] _active;
    private readonly double[] _widthStart;
    private readonly double[] _widthEnd;

    private MedialAxisSkeleton(SegmentVoronoiDiagram vd, IReadOnlyList<(Point2 A, Point2 B)> segments, double minWidth, double maxWidth)
    {
        _vd = vd;
        _segments = segments;
        _minWidth = minWidth;
        _maxWidth = maxWidth;
        int pairs = vd.EdgeCount / 2;
        _active = new bool[pairs];
        _widthStart = new double[pairs];
        _widthEnd = new double[pairs];
    }

    public static List<ThickChain> Extract(SegmentVoronoiDiagram vd, IReadOnlyList<(Point2 A, Point2 B)> segments, double minWidth, double maxWidth, CancellationToken ct)
    {
        var s = new MedialAxisSkeleton(vd, segments, minWidth, maxWidth);
        VoronoiVertexSide[] sides = VoronoiInsideOutside.Classify(vd, segments, ct);
        s.SelectEdges(sides, ct);
        return s.Chain(ct);
    }

    // 〔Lix MedialAxis.cpp〕逐孪生对取偶数号半边：主边、有限、至少一端在内、validate 通过。
    private void SelectEdges(VoronoiVertexSide[] sides, CancellationToken ct)
    {
        for (int e = 0; e < _vd.EdgeCount; e += 2)
        {
            if ((e & 0x3FF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (!_vd.IsPrimary(e) || _vd.IsInfinite(e))
            {
                continue;
            }

            if (sides[_vd.Vertex0(e)] != VoronoiVertexSide.Inside && sides[_vd.Vertex1(e)] != VoronoiVertexSide.Inside)
            {
                continue;
            }

            if (TryMeasure(e, out double wStart, out double wEnd))
            {
                int k = e >> 1;
                _active[k] = true;
                _widthStart[k] = wStart;
                _widthEnd[k] = wEnd;
            }
        }
    }

    private Point2 VertexPoint(int v)
    {
        (double x, double y) = _vd.Vertex(v);
        return MedialAxisGeometry.RoundPoint(x, y);
    }

    /// <summary>
    /// 宽度判定（〔Lix MedialAxis.cpp〕validate_edge）：两端点先取整（std::round）。起点宽按右侧单元（孪生边所在）、终点宽按左侧单元，到线段源的距离或到点源的距离的 2 倍。
    /// 两侧都是线段源时，两线段方向差离"正对"（π）超过 π/8 的，只在两端宽都 ≥ SCALED_EPSILON 且边长 &lt; 最小宽时保留；否则两端宽须都 ≥ SCALED_EPSILON。
    /// 最后两端至少一端 ≥ 最小宽、至少一端 ≤ 最大宽。
    /// </summary>
    private bool TryMeasure(int e, out double wStart, out double wEnd)
    {
        Point2 pa = VertexPoint(_vd.Vertex0(e));
        Point2 pb = VertexPoint(_vd.Vertex1(e));
        int cellLeft = _vd.Cell(e);
        int cellRight = _vd.Cell(SegmentVoronoiDiagram.Twin(e));
        (Point2 la, Point2 lb) = _segments[_vd.SourceIndex(cellLeft)];
        (Point2 ra, Point2 rb) = _segments[_vd.SourceIndex(cellRight)];

        double w0 = _vd.ContainsSegment(cellRight)
            ? MedialAxisGeometry.DistanceToSegment(ra, rb, pa) * 2
            : MedialAxisGeometry.Length(VoronoiInsideOutside.SitePoint(_vd, _segments, cellRight), pa) * 2;
        double w1 = _vd.ContainsSegment(cellLeft)
            ? MedialAxisGeometry.DistanceToSegment(la, lb, pb) * 2
            : MedialAxisGeometry.Length(VoronoiInsideOutside.SitePoint(_vd, _segments, cellLeft), pb) * 2;
        wStart = 0;
        wEnd = 0;

        bool tooThin = w0 < MedialAxisGeometry.ScaledEpsilon || w1 < MedialAxisGeometry.ScaledEpsilon;
        if (_vd.ContainsSegment(cellLeft) && _vd.ContainsSegment(cellRight))
        {
            double angle = Math.Abs(MedialAxisGeometry.Orientation(ra, rb) - MedialAxisGeometry.Orientation(la, lb));
            if (angle > Math.PI)
            {
                angle = (2.0 * Math.PI) - angle;
            }

            bool notFacing = Math.PI - angle > Math.PI / 8.0;
            if (notFacing && (tooThin || MedialAxisGeometry.Length(pa, pb) >= _minWidth))
            {
                return false;
            }
        }
        else if (tooThin)
        {
            return false;
        }

        bool reachesMin = w0 >= _minWidth || w1 >= _minWidth;
        bool underMax = w0 <= _maxWidth || w1 <= _maxWidth;
        if (!(reachesMin && underMax))
        {
            return false;
        }

        // 宽度按偶数号半边的方向存；此处 e 恒为偶数，奇数号时互换以保持该约定。
        if ((e & 1) != 0)
        {
            (w0, w1) = (w1, w0);
        }

        wStart = w0;
        wEnd = w1;
        return true;
    }

    /// <summary>串链（〔Lix MedialAxis.cpp〕）：按孪生对次序取仍有效的边作种子，向前、向后各走到底，向后段倒置接在前面。首尾重合（闭环）时两端都不算自由端。</summary>
    private List<ThickChain> Chain(CancellationToken ct)
    {
        var result = new List<ThickChain>();
        var backPoints = new List<Point2>();
        var backWidths = new List<double>();

        // 照原版：向后段的"自由端"标记跨种子沿用、只置真不复位（原版复用同一临时折线，clear() 不清 endpoints）。
        bool backFreeSticky = false;
        for (int seed = 0; seed < _vd.EdgeCount; seed += 2)
        {
            int k = seed >> 1;
            if (!_active[k])
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            _active[k] = false;
            var chain = new ThickChain();
            chain.Points.Add(VertexPoint(_vd.Vertex0(seed)));
            chain.Points.Add(VertexPoint(_vd.Vertex1(seed)));
            chain.Widths.Add(_widthStart[k]);
            chain.Widths.Add(_widthEnd[k]);
            if (Walk(seed, chain.Points, chain.Widths))
            {
                chain.EndFree = true;
            }

            backPoints.Clear();
            backWidths.Clear();
            if (Walk(SegmentVoronoiDiagram.Twin(seed), backPoints, backWidths))
            {
                backFreeSticky = true;
            }

            if (backPoints.Count > 0)
            {
                backPoints.Reverse();
                backWidths.Reverse();
                chain.Points.InsertRange(0, backPoints);
                chain.Widths.InsertRange(0, backWidths);
            }

            chain.StartFree = backFreeSticky;
            if (chain.First == chain.Last)
            {
                chain.StartFree = false;
                chain.EndFree = false;
            }

            result.Add(chain);
        }

        return result;
    }

    /// <summary>从半边 <paramref name="edge"/> 的终点向前走（〔Lix
    /// MedialAxis.cpp〕process_edge_neighbors）：绕终点数有效出边，恰一条则吞下它（追加其终点与按走向排列的两端宽）并继续；零条则此端是自由端（返回 true）；多条为分叉，停下（返回 false）。</summary>
    private bool Walk(int edge, List<Point2> points, List<double> widths)
    {
        while (true)
        {
            int twin = SegmentVoronoiDiagram.Twin(edge);
            int count = 0;
            int next = -1;
            for (int n = _vd.RotNext(twin); n != twin; n = _vd.RotNext(n))
            {
                if (_active[n >> 1])
                {
                    if (count == 0)
                    {
                        next = n;
                    }

                    count++;
                }
            }

            if (count == 0)
            {
                return true;
            }

            if (count > 1)
            {
                return false;
            }

            int k = next >> 1;
            _active[k] = false;
            points.Add(VertexPoint(_vd.Vertex1(next)));
            if ((next & 1) != 0)
            {
                widths.Add(_widthEnd[k]);
                widths.Add(_widthStart[k]);
            }
            else
            {
                widths.Add(_widthStart[k]);
                widths.Add(_widthEnd[k]);
            }

            edge = next;
        }
    }
}
