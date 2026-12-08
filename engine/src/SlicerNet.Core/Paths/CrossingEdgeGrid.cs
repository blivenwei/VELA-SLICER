using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 避免跨墙空驶用的边网格：一组闭合环的各条边按经过的格登记，格宽 1 mm。
/// 查询只决定"候选边的集合"（各边只给一次）。格的覆盖是保守的（按列求线段在列内的 Y 范围再外扩 1 nm），候选集合是原版逐格遍历所得集合的超集；
/// 交点、首交、最近边等判定都在候选边上逐条精确地做，结果只取决于几何，与格的位置和遍历次序无关。只读、可并发查询。
/// </summary>
internal sealed class CrossingEdgeGrid
{
    /// <summary>格宽（nm）。</summary>
    public const long CellNm = 1_000_000;

    private readonly Point2[][] _rings;
    private readonly int[] _edgeRing;
    private readonly int[] _edgeLine;
    private readonly long _minX;
    private readonly long _minY;
    private readonly int _cols;
    private readonly int _rows;
    private readonly int[] _cellStart; // CSR：格 c 的边为 _cellEdges[_cellStart[c] .. _cellStart[c + 1])
    private readonly int[] _cellEdges;

    /// <summary>由闭合环（不重复首点）建网格；空集合时一切查询为空。</summary>
    public CrossingEdgeGrid(Point2[][] rings)
    {
        ArgumentNullException.ThrowIfNull(rings);
        _rings = rings;
        int edges = 0;
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2[] r in rings)
        {
            edges += r.Length;
            foreach (Point2 p in r)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        _edgeRing = new int[edges];
        _edgeLine = new int[edges];
        if (edges == 0)
        {
            _cols = _rows = 0;
            _cellStart = [0];
            _cellEdges = [];
            return;
        }

        _minX = minX - 1;
        _minY = minY - 1;
        _cols = (int)(((maxX + 1 - _minX) / CellNm) + 1);
        _rows = (int)(((maxY + 1 - _minY) / CellNm) + 1);
        var counts = new int[(_cols * _rows) + 1];
        int e = 0;
        for (int r = 0; r < rings.Length; r++)
        {
            for (int i = 0; i < rings[r].Length; i++)
            {
                _edgeRing[e] = r;
                _edgeLine[e] = i;
                (Point2 a, Point2 b) = Segment(e);
                VisitCells(a, b, c => counts[c + 1]++);
                e++;
            }
        }

        for (int c = 0; c < _cols * _rows; c++)
        {
            counts[c + 1] += counts[c];
        }

        _cellStart = (int[])counts.Clone();
        _cellEdges = new int[counts[^1]];
        var fill = (int[])counts.Clone();
        for (e = 0; e < edges; e++)
        {
            (Point2 a, Point2 b) = Segment(e);
            int edge = e;
            VisitCells(a, b, c => _cellEdges[fill[c]++] = edge);
        }
    }

    /// <summary>环。</summary>
    public Point2[][] Rings => _rings;

    /// <summary>边数。</summary>
    public int EdgeCount => _edgeRing.Length;

    /// <summary>边所在的环。</summary>
    public int RingOf(int edge) => _edgeRing[edge];

    /// <summary>边在环上的下标（起点顶点）。</summary>
    public int LineOf(int edge) => _edgeLine[edge];

    /// <summary>边的两端（环上第 i 点到第 i + 1 点）。</summary>
    public (Point2 A, Point2 B) Segment(int edge)
    {
        Point2[] r = _rings[_edgeRing[edge]];
        int i = _edgeLine[edge];
        return (r[i], r[i + 1 == r.Length ? 0 : i + 1]);
    }

    /// <summary>线段 a–b 经过的格内的候选边（各一次，按格的次序；调用方按几何键排序）。</summary>
    public List<int> EdgesAlong(Point2 a, Point2 b)
    {
        var seen = new HashSet<int>();
        var result = new List<int>();
        if (_cols == 0)
        {
            return result;
        }

        VisitCells(a, b, c =>
        {
            for (int k = _cellStart[c]; k < _cellStart[c + 1]; k++)
            {
                if (seen.Add(_cellEdges[k]))
                {
                    result.Add(_cellEdges[k]);
                }
            }
        });
        return result;
    }

    /// <summary>与外包盒 [lo, hi] 相交的格内的候选边（各一次，按格的次序；调用方按几何键排序）。</summary>
    public List<int> EdgesInBox(long loX, long loY, long hiX, long hiY)
    {
        var seen = new HashSet<int>();
        var result = new List<int>();
        if (_cols == 0)
        {
            return result;
        }

        int c0 = Col(loX), c1 = Col(hiX), r0 = Row(loY), r1 = Row(hiY);
        if (c1 < 0 || r1 < 0 || c0 >= _cols || r0 >= _rows)
        {
            return result;
        }

        for (int r = Math.Max(r0, 0); r <= Math.Min(r1, _rows - 1); r++)
        {
            for (int c = Math.Max(c0, 0); c <= Math.Min(c1, _cols - 1); c++)
            {
                int cell = (r * _cols) + c;
                for (int k = _cellStart[cell]; k < _cellStart[cell + 1]; k++)
                {
                    if (seen.Add(_cellEdges[k]))
                    {
                        result.Add(_cellEdges[k]);
                    }
                }
            }
        }

        return result;
    }

    private int Col(long x) => (int)Math.Clamp(Math.Floor((x - (double)_minX) / CellNm), -1, _cols);

    private int Row(long y) => (int)Math.Clamp(Math.Floor((y - (double)_minY) / CellNm), -1, _rows);

    // 保守覆盖：按列求线段在该列 X 范围内的 Y 范围（外扩 1 nm），列与行都裁到网格内。
    private void VisitCells(Point2 a, Point2 b, Action<int> visit)
    {
        long x0 = Math.Min(a.X, b.X) - 1, x1 = Math.Max(a.X, b.X) + 1;
        int c0 = Math.Max(Col(x0), 0), c1 = Math.Min(Col(x1), _cols - 1);
        double dx = b.X - (double)a.X;
        double dy = b.Y - (double)a.Y;
        for (int c = c0; c <= c1; c++)
        {
            double lo = Math.Max(_minX + ((double)c * CellNm), x0);
            double hi = Math.Min(_minX + ((double)(c + 1) * CellNm), x1);
            double ya, yb;
            if (dx == 0)
            {
                ya = a.Y;
                yb = b.Y;
            }
            else
            {
                double t0 = Math.Clamp((lo - a.X) / dx, 0, 1);
                double t1 = Math.Clamp((hi - a.X) / dx, 0, 1);
                ya = a.Y + (dy * t0);
                yb = a.Y + (dy * t1);
            }

            int r0 = Math.Max(Row((long)Math.Floor(Math.Min(ya, yb)) - 1), 0);
            int r1 = Math.Min(Row((long)Math.Ceiling(Math.Max(ya, yb)) + 1), _rows - 1);
            for (int r = r0; r <= r1; r++)
            {
                visit((r * _cols) + c);
            }
        }
    }
}
