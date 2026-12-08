using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Paint;

/// <summary>
/// 一组二维环（外环与孔）的快速查询掩码：环一次登记进均匀网格，点在内、线段穿边界、环顶点在三角形内只查附近的边。
/// 填充规则：非零环绕，外环一律转为逆时针、孔一律转为顺时针；重叠的外环取并，孔只有不被别的外环覆盖时才空。单精度。
/// </summary>
internal sealed class PolygonMask2D
{
    // 边（已定向：外环逆时针、孔顺时针），结构数组；_vx/_vy 为环顶点。
    private readonly List<float> _ax = [], _ay = [], _bx = [], _by = [];
    private readonly List<float> _vx = [], _vy = [];
    private readonly float _minX, _minY, _maxX = -1f, _maxY = -1f;

    private int _nx = 1, _ny = 1;
    private float _invCw, _invCh;
    private uint[] _rowStart = [0, 0], _rowEdges = [];
    private uint[] _cellStart = [0, 0], _cellEdges = [];
    private uint[] _vcellStart = [0, 0], _vcellVerts = [];

    /// <summary>
    /// 由环建掩码：<paramref name="rings"/>[i] 为闭环（末点接回首点、不重复），<paramref name="isHole"/>[i] 为是否孔。少于 3 点的环跳过。
    /// </summary>
    public PolygonMask2D(IReadOnlyList<IReadOnlyList<(double X, double Y)>> rings, IReadOnlyList<bool> isHole)
    {
        ArgumentNullException.ThrowIfNull(rings);
        ArgumentNullException.ThrowIfNull(isHole);
        bool first = true;
        for (int r = 0; r < rings.Count; ++r)
        {
            IReadOnlyList<(double X, double Y)> ring = rings[r];
            int n = ring.Count;
            if (n < 3)
            {
                continue;
            }

            // 有向面积（鞋带公式）定向：外环为正、孔为负。
            double area2 = 0.0;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                area2 += (ring[j].X * ring[i].Y) - (ring[i].X * ring[j].Y);
            }

            bool hole = r < isHole.Count && isHole[r];
            bool reverse = hole ? area2 > 0.0 : area2 < 0.0;
            for (int k = 0; k < n; ++k)
            {
                int i = reverse ? n - 1 - k : k;
                int j = reverse ? (i == 0 ? n - 1 : i - 1) : (i + 1) % n;
                float ax = (float)ring[i].X, ay = (float)ring[i].Y;
                float bx = (float)ring[j].X, by = (float)ring[j].Y;
                _ax.Add(ax);
                _ay.Add(ay);
                _bx.Add(bx);
                _by.Add(by);
                _vx.Add(ax);
                _vy.Add(ay);
                if (first)
                {
                    _minX = _maxX = ax;
                    _minY = _maxY = ay;
                    first = false;
                }

                _minX = MathF.Min(_minX, ax);
                _maxX = MathF.Max(_maxX, ax);
                _minY = MathF.Min(_minY, ay);
                _maxY = MathF.Max(_maxY, ay);
            }
        }

        BuildGrid();
    }

    /// <summary>没有边。</summary>
    public bool Empty => _ax.Count == 0;

    /// <summary>边数。</summary>
    public int EdgeCount => _ax.Count;

    /// <summary>包围盒（空掩码为 min 0、max −1）。</summary>
    public (float MinX, float MinY, float MaxX, float MaxY) Bounds => (_minX, _minY, _maxX, _maxY);

    /// <summary>与包围盒相交（含边界）。</summary>
    public bool BboxOverlaps(float minX, float minY, float maxX, float maxY) =>
        !Empty && maxX >= _minX && minX <= _maxX && maxY >= _minY && minY <= _maxY;

    /// <summary>点的非零环绕数不为零。</summary>
    public bool Inside(float px, float py)
    {
        if (Empty || px < _minX || px > _maxX || py < _minY || py > _maxY)
        {
            return false;
        }

        int winding = 0;
        int row = RowOf(py);
        for (uint k = _rowStart[row]; k < _rowStart[row + 1]; ++k)
        {
            uint e = _rowEdges[k];
            float ax = _ax[(int)e], ay = _ay[(int)e], bx = _bx[(int)e], by = _by[(int)e];
            if (ay <= py)
            {
                if (by > py && Side(ax, ay, bx, by, px, py) > 0f)
                {
                    ++winding;
                }
            }
            else
            {
                if (by <= py && Side(ax, ay, bx, by, px, py) < 0f)
                {
                    --winding;
                }
            }
        }

        return winding != 0;
    }

    /// <summary>开线段 [a, b] 真穿过某条环边。</summary>
    public bool SegmentCrossesBoundary(float ax, float ay, float bx, float by)
    {
        if (!BboxOverlaps(MathF.Min(ax, bx), MathF.Min(ay, by), MathF.Max(ax, bx), MathF.Max(ay, by)))
        {
            return false;
        }

        CellRange(MathF.Min(ax, bx), MathF.Min(ay, by), MathF.Max(ax, bx), MathF.Max(ay, by), out int c0, out int r0, out int c1, out int r1);
        for (int r = r0; r <= r1; ++r)
        {
            for (int c = c0; c <= c1; ++c)
            {
                int cell = (r * _nx) + c;
                for (uint k = _cellStart[cell]; k < _cellStart[cell + 1]; ++k)
                {
                    int e = (int)_cellEdges[k];
                    if (SegmentsCross(ax, ay, bx, by, _ax[e], _ay[e], _bx[e], _by[e]))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>有环顶点落在三角形内（两种绕向都算）。</summary>
    public bool AnyVertexInTriangle(float x1, float y1, float x2, float y2, float x3, float y3)
    {
        float minX = MathF.Min(x1, MathF.Min(x2, x3)), maxX = MathF.Max(x1, MathF.Max(x2, x3));
        float minY = MathF.Min(y1, MathF.Min(y2, y3)), maxY = MathF.Max(y1, MathF.Max(y2, y3));
        if (!BboxOverlaps(minX, minY, maxX, maxY))
        {
            return false;
        }

        CellRange(minX, minY, maxX, maxY, out int c0, out int r0, out int c1, out int r1);
        for (int r = r0; r <= r1; ++r)
        {
            for (int c = c0; c <= c1; ++c)
            {
                int cell = (r * _nx) + c;
                for (uint k = _vcellStart[cell]; k < _vcellStart[cell + 1]; ++k)
                {
                    int v = (int)_vcellVerts[k];
                    if (PointInTriangle(_vx[v], _vy[v], x1, y1, x2, y2, x3, y3))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static float Side(float ax, float ay, float bx, float by, float px, float py) => ((bx - ax) * (py - ay)) - ((px - ax) * (by - ay));

    private static bool SegmentsCross(float p1x, float p1y, float p2x, float p2y, float p3x, float p3y, float p4x, float p4y)
    {
        float d1 = Side(p3x, p3y, p4x, p4y, p1x, p1y);
        float d2 = Side(p3x, p3y, p4x, p4y, p2x, p2y);
        float d3 = Side(p1x, p1y, p2x, p2y, p3x, p3y);
        float d4 = Side(p1x, p1y, p2x, p2y, p4x, p4y);
        return ((d1 > 0f && d2 < 0f) || (d1 < 0f && d2 > 0f)) && ((d3 > 0f && d4 < 0f) || (d3 < 0f && d4 > 0f));
    }

    private static bool PointInTriangle(float px, float py, float x1, float y1, float x2, float y2, float x3, float y3)
    {
        float d1 = Side(x1, y1, x2, y2, px, py);
        float d2 = Side(x2, y2, x3, y3, px, py);
        float d3 = Side(x3, y3, x1, y1, px, py);
        bool hasNeg = d1 < 0f || d2 < 0f || d3 < 0f;
        bool hasPos = d1 > 0f || d2 > 0f || d3 > 0f;
        return !(hasNeg && hasPos);
    }

    // std::clamp(int(...), 0, n − 1)：int() 向零截断（NaN 与越界按 C# 饱和转换，再夹到范围内）。
    private int ColOf(float x) => Math.Clamp((int)((x - _minX) * _invCw), 0, _nx - 1);

    private int RowOf(float y) => Math.Clamp((int)((y - _minY) * _invCh), 0, _ny - 1);

    private void CellRange(float minX, float minY, float maxX, float maxY, out int c0, out int r0, out int c1, out int r1)
    {
        c0 = ColOf(minX);
        c1 = ColOf(maxX);
        r0 = RowOf(minY);
        r1 = RowOf(maxY);
    }

    // （桶, 项）对按计数排序压成行：start[b]..start[b + 1] 为 items 中该桶的项。
    private static void Compress(int buckets, List<(int Bucket, uint Item)> pairs, out uint[] start, out uint[] items)
    {
        start = new uint[buckets + 1];
        foreach ((int b, uint _) in pairs)
        {
            ++start[b + 1];
        }

        for (int b = 0; b < buckets; ++b)
        {
            start[b + 1] += start[b];
        }

        items = new uint[pairs.Count];
        uint[] fill = start[..^1];
        foreach ((int b, uint item) in pairs)
        {
            items[fill[b]++] = item;
        }
    }

    private void BuildGrid()
    {
        int edges = _ax.Count;
        if (edges == 0)
        {
            _nx = _ny = 1;
            _invCw = _invCh = 0f;
            _rowStart = [0, 0];
            _rowEdges = [];
            _cellStart = [0, 0];
            _cellEdges = [];
            _vcellStart = [0, 0];
            _vcellVerts = [];
            return;
        }

        // 约每边一格，形状随包围盒，每轴至多 512 格。
        float w = MathF.Max(_maxX - _minX, 1e-6f);
        float h = MathF.Max(_maxY - _minY, 1e-6f);
        float cells = edges;
        _nx = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(cells * w / h)), 1, 512);
        _ny = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(cells * h / w)), 1, 512);
        _invCw = _nx / w;
        _invCh = _ny / h;

        var rowPairs = new List<(int, uint)>(edges * 2);
        var cellPairs = new List<(int, uint)>(edges * 4);
        var vertPairs = new List<(int, uint)>(edges);
        for (uint e = 0; e < (uint)edges; ++e)
        {
            int i = (int)e;
            CellRange(MathF.Min(_ax[i], _bx[i]), MathF.Min(_ay[i], _by[i]), MathF.Max(_ax[i], _bx[i]), MathF.Max(_ay[i], _by[i]), out int c0, out int r0, out int c1, out int r1);
            for (int r = r0; r <= r1; ++r)
            {
                rowPairs.Add((r, e));
                for (int c = c0; c <= c1; ++c)
                {
                    cellPairs.Add(((r * _nx) + c, e));
                }
            }

            vertPairs.Add(((RowOf(_vy[i]) * _nx) + ColOf(_vx[i]), e));
        }

        Compress(_ny, rowPairs, out _rowStart, out _rowEdges);
        Compress(_nx * _ny, cellPairs, out _cellStart, out _cellEdges);
        Compress(_nx * _ny, vertPairs, out _vcellStart, out _vcellVerts);
    }
}
