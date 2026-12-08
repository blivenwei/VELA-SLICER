using System;
using System.Collections.Generic;
using System.Threading;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

internal enum VoronoiVertexSide : byte
{
    Unknown = 0,
    OnContour = 1,
    Inside = 2,
    Outside = 3,
}

/// <summary>
/// 给线段 Voronoi 图的顶点标"在轮廓上 / 内 / 外"。行为照〔Lix Geometry/VoronoiOffset.cpp annotate_inside_outside〕：
/// <list type="number">
/// <item>贴轮廓：顶点与相邻单元源的端点按 128 ULP 相等，或是次边上与点源重合的一端；</item>
/// <item>与线段源相邻的边：按终点在该线段哪一侧定内外（叉积 &gt; 0 为外），起点随之（贴轮廓者保持贴轮廓）；无穷边的起点为外（次边为贴轮廓）；</item>
/// <item>两点源之间的边：由两侧单元已知的内外类别或起点类别推得，按边序一趟。</item>
/// </list>
/// 参照实现最后还有一趟按单元的种子填充，只改边与单元的类别、不改顶点，中轴线只读顶点类别，故不做。
/// </summary>
internal sealed class VoronoiInsideOutside
{
    private enum CellSide : byte
    {
        Unknown = 0,
        Boundary = 1,
        Inside = 2,
        Outside = 3,
    }

    private enum EdgeSide : byte
    {
        Unknown = 0,
        ToContour = 1,
        Inside = 2,
        Outside = 3,
    }

    // boost::polygon voronoi_diagram_traits<double> 的顶点相等判据为 128 ULP。
    private const ulong VertexEqualityUlps = 128;

    private readonly SegmentVoronoiDiagram _vd;
    private readonly IReadOnlyList<(Point2 A, Point2 B)> _segments;
    private readonly VoronoiVertexSide[] _vertices;
    private readonly CellSide[] _cells;
    private readonly EdgeSide[] _edges;

    private VoronoiInsideOutside(SegmentVoronoiDiagram vd, IReadOnlyList<(Point2 A, Point2 B)> segments)
    {
        _vd = vd;
        _segments = segments;
        _vertices = new VoronoiVertexSide[vd.VertexCount];
        _cells = new CellSide[vd.CellCount];
        _edges = new EdgeSide[vd.EdgeCount];
    }

    /// <summary>返回逐顶点的位置类别（下标即顶点号）。</summary>
    public static VoronoiVertexSide[] Classify(SegmentVoronoiDiagram vd, IReadOnlyList<(Point2 A, Point2 B)> segments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vd);
        ArgumentNullException.ThrowIfNull(segments);
        var c = new VoronoiInsideOutside(vd, segments);
        c.MarkVerticesOnSites();
        ct.ThrowIfCancellationRequested();
        c.MarkSecondaryEdgeContacts();
        ct.ThrowIfCancellationRequested();
        c.ClassifyAgainstSegments();
        ct.ThrowIfCancellationRequested();
        c.ClassifyPointPairEdges();
        return c._vertices;
    }

    /// <summary>点源单元的源点：起点类别取线段 A，终点类别取 B。</summary>
    internal static Point2 SitePoint(SegmentVoronoiDiagram vd, IReadOnlyList<(Point2 A, Point2 B)> segments, int cell)
    {
        (Point2 a, Point2 b) = segments[vd.SourceIndex(cell)];
        return vd.SourceCategory(cell) == VoronoiSourceCategory.SegmentStartPoint ? a : b;
    }

    internal static bool UlpEqual(double x, double y)
    {
        ulong ux = MonotoneKey(x);
        ulong uy = MonotoneKey(y);
        ulong diff = ux > uy ? ux - uy : uy - ux;
        return diff <= VertexEqualityUlps;
    }

    private static ulong MonotoneKey(double v)
    {
        ulong bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(v));
        const ulong signBit = 0x8000000000000000UL;
        return bits < signBit ? signBit - bits : bits;
    }

    private bool VertexEquals(int v, Point2 p)
    {
        (double x, double y) = _vd.Vertex(v);
        return UlpEqual(x, p.X) && UlpEqual(y, p.Y);
    }

    private bool OnSite(int cell, int v)
    {
        if (_vd.ContainsPoint(cell))
        {
            return VertexEquals(v, SitePoint(_vd, _segments, cell));
        }

        (Point2 a, Point2 b) = _segments[_vd.SourceIndex(cell)];
        return VertexEquals(v, a) || VertexEquals(v, b);
    }

    // 〔Lix VoronoiOffset.cpp〕顶点与其相邻单元的源端点重合即贴轮廓。
    private void MarkVerticesOnSites()
    {
        for (int e = 0; e < _vd.EdgeCount; e++)
        {
            int v = _vd.Vertex0(e);
            if (v >= 0 && OnSite(_vd.Cell(e), v))
            {
                _vertices[v] = VoronoiVertexSide.OnContour;
            }
        }
    }

    // 〔Lix VoronoiOffset.cpp〕次边总有一端落在点源上。
    private void MarkSecondaryEdgeContacts()
    {
        for (int e = 0; e < _vd.EdgeCount; e++)
        {
            int v0 = _vd.Vertex0(e);
            if (_vd.IsPrimary(e) || v0 < 0)
            {
                continue;
            }

            int pointCell = _vd.ContainsPoint(_vd.Cell(e)) ? _vd.Cell(e) : _vd.Cell(SegmentVoronoiDiagram.Twin(e));
            Point2 p = SitePoint(_vd, _segments, pointCell);
            int v1 = _vd.Vertex1(e);
            int contact = v1 < 0 || VertexEquals(v0, p) ? v0 : v1;
            _vertices[contact] = VoronoiVertexSide.OnContour;
        }
    }

    // 〔Lix VoronoiOffset.cpp〕无穷边与至少一侧为线段源的有限边。
    private void ClassifyAgainstSegments()
    {
        for (int e = 0; e < _vd.EdgeCount; e++)
        {
            int twin = SegmentVoronoiDiagram.Twin(e);
            int v0 = _vd.Vertex0(e);
            int v1 = _vd.Vertex1(e);
            if (v1 < 0)
            {
                bool secondary = !_vd.IsPrimary(e);
                _edges[e] = EdgeSide.Outside;
                _edges[twin] = secondary ? EdgeSide.ToContour : EdgeSide.Outside;
                if (v0 >= 0)
                {
                    _vertices[v0] = secondary ? VoronoiVertexSide.OnContour : VoronoiVertexSide.Outside;
                }

                int pointCell = _vd.Cell(e);
                int otherCell = _vd.Cell(twin);
                if (_vd.ContainsSegment(pointCell))
                {
                    (pointCell, otherCell) = (otherCell, pointCell);
                }

                MarkCell(pointCell, CellSide.Outside);
                MarkCell(otherCell, _vd.ContainsPoint(otherCell) ? CellSide.Outside : CellSide.Boundary);
                continue;
            }

            if (v0 < 0)
            {
                continue;
            }

            int segCell;
            int otherSide;
            if (_vd.ContainsSegment(_vd.Cell(e)))
            {
                segCell = _vd.Cell(e);
                otherSide = _vd.Cell(twin);
            }
            else if (_vd.ContainsSegment(_vd.Cell(twin)))
            {
                segCell = _vd.Cell(twin);
                otherSide = _vd.Cell(e);
            }
            else
            {
                continue;
            }

            bool endOnContour = _vertices[v1] == VoronoiVertexSide.OnContour;
            bool touches = endOnContour || _vertices[v0] == VoronoiVertexSide.OnContour;
            if (touches && endOnContour)
            {
                _edges[e] = EdgeSide.ToContour;
                continue;
            }

            (Point2 a, Point2 b) = _segments[_vd.SourceIndex(segCell)];
            (double vx, double vy) = _vd.Vertex(v1);
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double side = ((vx - a.X) * dy) - ((vy - a.Y) * dx);
            bool outside = side > 0.0;
            VoronoiVertexSide vc = outside ? VoronoiVertexSide.Outside : VoronoiVertexSide.Inside;
            EdgeSide ec = outside ? EdgeSide.Outside : EdgeSide.Inside;
            CellSide cc = outside ? CellSide.Outside : CellSide.Inside;
            _vertices[v1] = vc;
            _edges[e] = ec;
            _vertices[v0] = touches ? VoronoiVertexSide.OnContour : vc;
            _edges[twin] = touches ? EdgeSide.ToContour : ec;
            MarkCell(segCell, touches ? CellSide.Boundary : cc);
            MarkCell(otherSide, touches && _vd.ContainsSegment(otherSide) ? CellSide.Boundary : cc);
        }
    }

    // 〔Lix VoronoiOffset.cpp〕两点源之间尚未定类的边：一趟扩展。
    private void ClassifyPointPairEdges()
    {
        for (int e = 0; e < _vd.EdgeCount; e++)
        {
            if (_edges[e] != EdgeSide.Unknown)
            {
                continue;
            }

            int twin = SegmentVoronoiDiagram.Twin(e);
            int cell = _vd.Cell(e);
            int cell2 = _vd.Cell(twin);
            CellSide cc = _cells[cell];
            CellSide cc2 = _cells[cell2];
            CellSide derived = cc != CellSide.Unknown ? cc : cc2;
            int v0 = _vd.Vertex0(e);
            int v1 = _vd.Vertex1(e);
            if (derived == CellSide.Unknown && v0 >= 0 && _vertices[v0] != VoronoiVertexSide.Unknown)
            {
                derived = _vertices[v0] == VoronoiVertexSide.Outside ? CellSide.Outside : CellSide.Inside;
            }

            if (derived == CellSide.Unknown)
            {
                continue;
            }

            bool outside = derived == CellSide.Outside;
            VoronoiVertexSide vc = outside ? VoronoiVertexSide.Outside : VoronoiVertexSide.Inside;
            if (v0 >= 0)
            {
                _vertices[v0] = vc;
            }

            if (v1 >= 0)
            {
                _vertices[v1] = vc;
            }

            EdgeSide ec = outside ? EdgeSide.Outside : EdgeSide.Inside;
            _edges[e] = ec;
            _edges[twin] = ec;
            if (cc != derived)
            {
                MarkCell(cell, derived);
            }

            if (cc2 != derived)
            {
                MarkCell(cell2, derived);
            }
        }
    }

    private void MarkCell(int cell, CellSide wanted)
    {
        CellSide cur = _cells[cell];
        if (cur == CellSide.Boundary)
        {
            return;
        }

        if ((cur == CellSide.Outside && wanted == CellSide.Inside) || (cur == CellSide.Inside && wanted == CellSide.Outside))
        {
            wanted = CellSide.Boundary;
        }

        _cells[cell] = wanted;
    }
}
