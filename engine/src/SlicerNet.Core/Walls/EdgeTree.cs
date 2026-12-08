using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls;

/// <summary>
/// 多边形边的 AABB 树：到边界的最近距离（分支定界）、点在多边形内（非零环绕，向 +X 的射线只访问包围盒跨过该 y 且在其右侧的结点）、线段与边界的交点参数。
/// 与原版悬垂估计用的 AABB 线段距离树同类〔Lix AABBTreeLines.hpp LinesDistancer〕。只减少扫描，不改结果：任一查询与逐边全扫相同。
/// 构建按边中心在较长轴上取中位数二分（稳定排序）。坐标 nm，距离 binary64。
/// </summary>
internal sealed class EdgeTree
{
    private const int LeafSize = 8;

    private readonly Point2[] _a;
    private readonly Point2[] _b;
    private readonly int[] _order;
    private readonly List<Node> _nodes = [];

    /// <summary>查询用的栈（复用，免分配；同一实例只在一个线程上查询）。</summary>
    private readonly Stack<int> _stack = new();

    private readonly record struct Node(long MinX, long MinY, long MaxX, long MaxY, int Left, int Right, int Start, int Count);

    internal EdgeTree(PolygonSet set)
        : this(RingsOf(set))
    {
    }

    /// <summary>按环构造：第 e 条边是按环次序、环内按顶点次序数下来的第 e 条（顶点 i 到 i + 1，末边回到首点）。</summary>
    internal EdgeTree(IReadOnlyList<Point2[]> rings)
    {
        ArgumentNullException.ThrowIfNull(rings);
        var a = new List<Point2>();
        var b = new List<Point2>();
        foreach (Point2[] ring in rings)
        {
            for (int i = 0; i < ring.Length; i++)
            {
                a.Add(ring[i]);
                b.Add(ring[(i + 1) % ring.Length]);
            }
        }

        _a = [.. a];
        _b = [.. b];
        _order = new int[_a.Length];
        for (int i = 0; i < _order.Length; i++)
        {
            _order[i] = i;
        }

        if (_order.Length > 0)
        {
            Build(0, _order.Length);
        }
    }

    internal bool IsEmpty => _a.Length == 0;

    private static List<Point2[]> RingsOf(PolygonSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        var rings = new List<Point2[]>();
        for (int p = 0; p < set.Count; p++)
        {
            rings.AddRange(set[p].Rings());
        }

        return rings;
    }

    /// <summary>最近的边：返回边号、该边上的参数 t ∈ [0, 1] 与距离（nm）；没有边时边号为 −1。距离相同取边号小者。</summary>
    internal (int Edge, double T, double Distance) NearestEdge(double x, double y)
    {
        int bestEdge = -1;
        double best = double.PositiveInfinity, bestT = 0;
        if (_a.Length == 0)
        {
            return (bestEdge, bestT, best);
        }

        Stack<int> stack = _stack;
        stack.Clear();
        stack.Push(0);
        while (stack.Count > 0)
        {
            Node n = _nodes[stack.Pop()];
            if (BoxDistance(n, x, y) > best)
            {
                continue;
            }

            if (n.Left >= 0)
            {
                stack.Push(n.Left);
                stack.Push(n.Right);
                continue;
            }

            for (int i = n.Start; i < n.Start + n.Count; i++)
            {
                int e = _order[i];
                (double d, double t) = PointSegmentT(x, y, _a[e], _b[e]);
                if (d < best || (d == best && e < bestEdge))
                {
                    best = d;
                    bestT = t;
                    bestEdge = e;
                }
            }
        }

        return (bestEdge, bestT, best);
    }

    /// <summary>包围盒与给定框相交的边（升序边号）。</summary>
    internal List<int> EdgesInBox(double minX, double minY, double maxX, double maxY)
    {
        var result = new List<int>();
        if (_a.Length == 0)
        {
            return result;
        }

        Stack<int> stack = _stack;
        stack.Clear();
        stack.Push(0);
        while (stack.Count > 0)
        {
            Node n = _nodes[stack.Pop()];
            if (n.MaxX < minX || n.MinX > maxX || n.MaxY < minY || n.MinY > maxY)
            {
                continue;
            }

            if (n.Left >= 0)
            {
                stack.Push(n.Left);
                stack.Push(n.Right);
                continue;
            }

            for (int i = n.Start; i < n.Start + n.Count; i++)
            {
                int e = _order[i];
                if (Math.Max(_a[e].X, _b[e].X) >= minX && Math.Min(_a[e].X, _b[e].X) <= maxX && Math.Max(_a[e].Y, _b[e].Y) >= minY && Math.Min(_a[e].Y, _b[e].Y) <= maxY)
                {
                    result.Add(e);
                }
            }
        }

        StableSort.Sort(result);
        return result;
    }

    private static (double Distance, double T) PointSegmentT(double x, double y, Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
        double len2 = (dx * dx) + (dy * dy);
        double t = len2 == 0 ? 0 : Math.Clamp((((x - a.X) * dx) + ((y - a.Y) * dy)) / len2, 0, 1);
        double px = a.X + (t * dx) - x, py = a.Y + (t * dy) - y;
        return (Math.Sqrt((px * px) + (py * py)), t);
    }

    private int Build(int start, int count)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        for (int i = start; i < start + count; i++)
        {
            int e = _order[i];
            minX = Math.Min(minX, Math.Min(_a[e].X, _b[e].X));
            maxX = Math.Max(maxX, Math.Max(_a[e].X, _b[e].X));
            minY = Math.Min(minY, Math.Min(_a[e].Y, _b[e].Y));
            maxY = Math.Max(maxY, Math.Max(_a[e].Y, _b[e].Y));
        }

        int index = _nodes.Count;
        if (count <= LeafSize)
        {
            _nodes.Add(new Node(minX, minY, maxX, maxY, -1, -1, start, count));
            return index;
        }

        _nodes.Add(default); // 占位，子结点建好后回填
        bool byX = maxX - minX >= maxY - minY;
        Span<int> span = _order.AsSpan(start, count);
        StableSort.Sort(span, Comparer<int>.Create((x, y) =>
        {
            long cx = byX ? _a[x].X + _b[x].X : _a[x].Y + _b[x].Y;
            long cy = byX ? _a[y].X + _b[y].X : _a[y].Y + _b[y].Y;
            int c = cx.CompareTo(cy);
            return c != 0 ? c : x.CompareTo(y);
        }));
        int half = count / 2;
        int left = Build(start, half);
        int right = Build(start + half, count - half);
        _nodes[index] = new Node(minX, minY, maxX, maxY, left, right, start, count);
        return index;
    }

    /// <summary>到边界的有向距离（nm）：在内为负、在外为正；没有边时为 +∞。</summary>
    internal double SignedDistance(double x, double y)
    {
        if (_a.Length == 0)
        {
            return double.PositiveInfinity;
        }

        double best = double.PositiveInfinity;
        Stack<int> stack = _stack;
        stack.Clear();
        stack.Push(0);
        while (stack.Count > 0)
        {
            Node n = _nodes[stack.Pop()];
            if (BoxDistance(n, x, y) >= best)
            {
                continue;
            }

            if (n.Left < 0)
            {
                for (int i = n.Start; i < n.Start + n.Count; i++)
                {
                    int e = _order[i];
                    best = Math.Min(best, PointSegment(x, y, _a[e], _b[e]));
                }

                continue;
            }

            // 先访问近的子结点，便于剪枝。
            Node l = _nodes[n.Left], r = _nodes[n.Right];
            if (BoxDistance(l, x, y) <= BoxDistance(r, x, y))
            {
                stack.Push(n.Right);
                stack.Push(n.Left);
            }
            else
            {
                stack.Push(n.Left);
                stack.Push(n.Right);
            }
        }

        return Contains(x, y) ? -best : best;
    }

    /// <summary>点在多边形集内（非零环绕；向 +X 的射线）。</summary>
    internal bool Contains(double x, double y)
    {
        if (_a.Length == 0)
        {
            return false;
        }

        int winding = 0;
        Stack<int> stack = _stack;
        stack.Clear();
        stack.Push(0);
        while (stack.Count > 0)
        {
            Node n = _nodes[stack.Pop()];
            if (n.MaxX < x || n.MinY > y || n.MaxY < y)
            {
                continue;
            }

            if (n.Left >= 0)
            {
                stack.Push(n.Left);
                stack.Push(n.Right);
                continue;
            }

            for (int i = n.Start; i < n.Start + n.Count; i++)
            {
                int e = _order[i];
                Point2 a = _a[e], b = _b[e];
                if (a.Y <= y)
                {
                    if (b.Y > y && Cross(a, b, x, y) > 0)
                    {
                        winding++;
                    }
                }
                else if (b.Y <= y && Cross(a, b, x, y) < 0)
                {
                    winding--;
                }
            }
        }

        return winding != 0;
    }

    /// <summary>线段 a→b 与各边相交处的参数 t ∈ (0, 1)（平行与共线不计）。</summary>
    internal List<double> Crossings(Point2 a, Point2 b)
    {
        var ts = new List<double>();
        if (_a.Length == 0)
        {
            return ts;
        }

        long minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X), minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
        Stack<int> stack = _stack;
        stack.Clear();
        stack.Push(0);
        while (stack.Count > 0)
        {
            Node n = _nodes[stack.Pop()];
            if (n.MaxX < minX || n.MinX > maxX || n.MaxY < minY || n.MinY > maxY)
            {
                continue;
            }

            if (n.Left >= 0)
            {
                stack.Push(n.Left);
                stack.Push(n.Right);
                continue;
            }

            for (int i = n.Start; i < n.Start + n.Count; i++)
            {
                int e = _order[i];
                Point2 p = _a[e], q = _b[e];
                double rx = b.X - (double)a.X, ry = b.Y - (double)a.Y;
                double sx = q.X - (double)p.X, sy = q.Y - (double)p.Y;
                double den = (rx * sy) - (ry * sx);
                if (den == 0)
                {
                    continue;
                }

                double qx = p.X - (double)a.X, qy = p.Y - (double)a.Y;
                double t = ((qx * sy) - (qy * sx)) / den;
                double u = ((qx * ry) - (qy * rx)) / den;
                if (t > 0 && t < 1 && u >= 0 && u <= 1)
                {
                    ts.Add(t);
                }
            }
        }

        return ts;
    }

    private static double BoxDistance(in Node n, double x, double y)
    {
        double dx = x < n.MinX ? n.MinX - x : x > n.MaxX ? x - n.MaxX : 0;
        double dy = y < n.MinY ? n.MinY - y : y > n.MaxY ? y - n.MaxY : 0;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static double Cross(Point2 a, Point2 b, double x, double y) =>
        ((b.X - (double)a.X) * (y - a.Y)) - ((b.Y - (double)a.Y) * (x - a.X));

    private static double PointSegment(double x, double y, Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
        double len2 = (dx * dx) + (dy * dy);
        double t = len2 == 0 ? 0 : Math.Clamp((((x - a.X) * dx) + ((y - a.Y) * dy)) / len2, 0, 1);
        double px = a.X + (t * dx) - x, py = a.Y + (t * dy) - y;
        return Math.Sqrt((px * px) + (py * py));
    }
}
