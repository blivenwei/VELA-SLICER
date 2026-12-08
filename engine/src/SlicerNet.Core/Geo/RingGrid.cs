using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo;

/// <summary>
/// 环集合的均匀格网（<see cref="Predicates.InteriorsIntersect"/> 的大输入加速，只缩小候选，判定仍用同一组精确谓词）。
/// 边按闭包围盒登记在覆盖的格里，顶点登记在所在格里。列号、行号对坐标单调（越界夹到边上的格），所以两包围盒相交时其格范围必相交，不会漏。
/// 登记数过多（极端几何）时不建格网，各查询退回全扫。
/// </summary>
internal sealed class RingGrid
{
    private const int MaxCells = 1 << 18;

    private readonly Point2[][] _rings;
    private readonly Point2[] _a;
    private readonly Point2[] _b;
    private readonly long _x0, _y0, _cell = 1;
    private readonly int _nx = 1, _ny = 1;
    private readonly int[] _edgeStart = [0, 0];
    private readonly int[] _edgeIds = [];
    private readonly int[] _vertStart = [0, 0];
    private readonly Point2[] _verts = [];
    private readonly bool _scan;

    internal RingGrid(IReadOnlyList<Point2[]> rings)
    {
        _rings = [.. rings];
        var a = new List<Point2>();
        var b = new List<Point2>();
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2[] r in _rings)
        {
            for (int k = 0; k < r.Length; k++)
            {
                Point2 c = r[k], d = r[(k + 1) % r.Length];
                a.Add(c);
                b.Add(d);
                minX = Math.Min(minX, c.X);
                minY = Math.Min(minY, c.Y);
                maxX = Math.Max(maxX, c.X);
                maxY = Math.Max(maxY, c.Y);
            }
        }

        _a = [.. a];
        _b = [.. b];
        if (_a.Length == 0)
        {
            return;
        }

        double w = Math.Max(1.0, (double)maxX - minX), h = Math.Max(1.0, (double)maxY - minY);
        int target = Math.Clamp(_a.Length / 2, 1, MaxCells);
        _cell = (long)Math.Max(1.0, Math.Ceiling(Math.Sqrt(w * h / target)));
        _x0 = minX;
        _y0 = minY;
        _nx = (int)Math.Min(MaxCells, ((maxX - minX) / _cell) + 1);
        _ny = Math.Max(1, (int)Math.Min(MaxCells / _nx, ((maxY - minY) / _cell) + 1));

        long total = 0;
        for (int e = 0; e < _a.Length; e++)
        {
            Range(_a[e], _b[e], out int i0, out int j0, out int i1, out int j1);
            total += (long)(i1 - i0 + 1) * (j1 - j0 + 1);
        }

        if (total > (8L * _a.Length) + (1L << 22) || total > (1L << 28))
        {
            _scan = true;
            return;
        }

        int cells = _nx * _ny;
        var ec = new int[cells + 1];
        var vc = new int[cells + 1];
        for (int e = 0; e < _a.Length; e++)
        {
            Range(_a[e], _b[e], out int i0, out int j0, out int i1, out int j1);
            for (int j = j0; j <= j1; j++)
            {
                for (int i = i0; i <= i1; i++)
                {
                    ec[(j * _nx) + i + 1]++;
                }
            }

            vc[(Row(_a[e].Y) * _nx) + Col(_a[e].X) + 1]++; // 每条边的起点即环的一个顶点
        }

        for (int c = 1; c <= cells; c++)
        {
            ec[c] += ec[c - 1];
            vc[c] += vc[c - 1];
        }

        _edgeStart = (int[])ec.Clone();
        _vertStart = (int[])vc.Clone();
        _edgeIds = new int[ec[cells]];
        _verts = new Point2[vc[cells]];
        for (int e = 0; e < _a.Length; e++)
        {
            Range(_a[e], _b[e], out int i0, out int j0, out int i1, out int j1);
            for (int j = j0; j <= j1; j++)
            {
                for (int i = i0; i <= i1; i++)
                {
                    _edgeIds[ec[(j * _nx) + i]++] = e;
                }
            }

            _verts[vc[(Row(_a[e].Y) * _nx) + Col(_a[e].X)]++] = _a[e];
        }
    }

    private int Col(long x) => (int)Math.Clamp((x - _x0) / _cell, 0, _nx - 1);

    private int Row(long y) => (int)Math.Clamp((y - _y0) / _cell, 0, _ny - 1);

    private void Range(Point2 p, Point2 q, out int i0, out int j0, out int i1, out int j1)
    {
        i0 = Col(Math.Min(p.X, q.X));
        i1 = Col(Math.Max(p.X, q.X));
        j0 = Row(Math.Min(p.Y, q.Y));
        j1 = Row(Math.Max(p.Y, q.Y));
    }

    private static bool BoxesTouch(Point2 p, Point2 q, Point2 u, Point2 v) =>
        Math.Max(p.X, q.X) >= Math.Min(u.X, v.X) && Math.Max(u.X, v.X) >= Math.Min(p.X, q.X)
        && Math.Max(p.Y, q.Y) >= Math.Min(u.Y, v.Y) && Math.Max(u.Y, v.Y) >= Math.Min(p.Y, q.Y);

    internal bool AnyProperCross(Point2 p, Point2 q)
    {
        if (_scan)
        {
            for (int e = 0; e < _a.Length; e++)
            {
                if (_a[e] != _b[e] && BoxesTouch(p, q, _a[e], _b[e]) && Predicates.ClassifySegments(p, q, _a[e], _b[e]) == SegmentRelation.ProperCross)
                {
                    return true;
                }
            }

            return false;
        }

        if (_a.Length == 0)
        {
            return false;
        }

        Range(p, q, out int i0, out int j0, out int i1, out int j1);
        for (int j = j0; j <= j1; j++)
        {
            for (int i = i0; i <= i1; i++)
            {
                int c = (j * _nx) + i;
                for (int t = _edgeStart[c]; t < _edgeStart[c + 1]; t++)
                {
                    int e = _edgeIds[t];
                    Point2 u = _a[e], v = _b[e];
                    if (u != v && BoxesTouch(p, q, u, v) && Predicates.ClassifySegments(p, q, u, v) == SegmentRelation.ProperCross)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 同 <see cref="Predicates.PointInRings"/>。只有包围盒跨过点所在水平线、右端不在点左侧的边可能贡献卷绕数或含点，
    /// 它们都在点所在行、点所在列及其右侧的格里；每条边只在它与查询范围的第一个公共格计一次。
    /// </summary>
    internal Containment PointIn(Point2 p, FillRule rule)
    {
        if (_scan)
        {
            return Predicates.PointInRings(p, _rings, rule);
        }

        if (_a.Length == 0)
        {
            return Predicates.IsFilled(0, rule) ? Containment.Inside : Containment.Outside;
        }

        int row = Row(p.Y);
        int c0 = Col(p.X);
        int total = 0;
        for (int i = c0; i < _nx; i++)
        {
            int c = (row * _nx) + i;
            for (int t = _edgeStart[c]; t < _edgeStart[c + 1]; t++)
            {
                int e = _edgeIds[t];
                Point2 a = _a[e], b = _b[e];
                if (Math.Max(a.X, b.X) < p.X || Math.Min(a.Y, b.Y) > p.Y || Math.Max(a.Y, b.Y) < p.Y)
                {
                    continue;
                }

                if (Math.Max(Col(Math.Min(a.X, b.X)), c0) != i)
                {
                    continue;
                }

                int o = Predicates.Orient(a, b, p);
                if (o == 0 && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X))
                {
                    return Containment.OnBoundary;
                }

                if (a.Y <= p.Y)
                {
                    if (b.Y > p.Y && o > 0)
                    {
                        total++;
                    }
                }
                else if (b.Y <= p.Y && o < 0)
                {
                    total--;
                }
            }
        }

        return Predicates.IsFilled(total, rule) ? Containment.Inside : Containment.Outside;
    }

    /// <summary>落在闭盒 [min, max] 内的全部顶点（含重复出现的同一坐标；次序不定）。</summary>
    internal void VerticesInBox(long minX, long minY, long maxX, long maxY, List<Point2> sink)
    {
        if (_scan)
        {
            foreach (Point2[] r in _rings)
            {
                foreach (Point2 v in r)
                {
                    if (v.X >= minX && v.X <= maxX && v.Y >= minY && v.Y <= maxY)
                    {
                        sink.Add(v);
                    }
                }
            }

            return;
        }

        if (_a.Length == 0)
        {
            return;
        }

        int i0 = Col(minX), i1 = Col(maxX), j0 = Row(minY), j1 = Row(maxY);
        for (int j = j0; j <= j1; j++)
        {
            for (int i = i0; i <= i1; i++)
            {
                int c = (j * _nx) + i;
                for (int t = _vertStart[c]; t < _vertStart[c + 1]; t++)
                {
                    Point2 v = _verts[t];
                    if (v.X >= minX && v.X <= maxX && v.Y >= minY && v.Y <= maxY)
                    {
                        sink.Add(v);
                    }
                }
            }
        }
    }
}
