using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls;

internal readonly record struct CurledLine(Point2 A, Point2 B, float Height);

internal sealed class CurledLineSet
{
    private readonly CurledLine[] _lines;
    private readonly LineBoxTree _tree;

    internal CurledLineSet(CurledLine[] lines)
    {
        _lines = lines;
        var ax = new double[lines.Length];
        var ay = new double[lines.Length];
        var bx = new double[lines.Length];
        var by = new double[lines.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            ax[i] = lines[i].A.X;
            ay[i] = lines[i].A.Y;
            bx[i] = lines[i].B.X;
            by[i] = lines[i].B.Y;
        }

        _tree = new LineBoxTree(ax, ay, bx, by, false);
    }

    internal int Count => _lines.Length;

    internal CurledLine this[int i] => _lines[i];

    /// <summary>距 (x, y)（nm，整数点）平方距离严格小于 <paramref name="radius"/>² 的线（升序下标）〔Lix AABBTreeLines.hpp
    /// all_lines_in_radius；原版按树遍历次序给出，次序只影响后面投影长度求和的末位舍入〕。</summary>
    internal void InRadius(double x, double y, double radius, List<int> into) => _tree.InRadius(x, y, radius * radius, into);

    internal double DistanceSquared(int i, double x, double y) => _tree.DistanceSquared(i, x, y);
}

/// <summary>
/// 线段的 AABB 树（按中心在较长轴上取中位数二分，叶 ≤ 8 条）：最近线、半径内的线、与一条线段的交点，与原版 `AABBTreeLines::LinesDistancer` 同一组查询。
/// 距离按原版 `line_alg::distance_to_squared` 的写法求（差在线段自身的数值类型里求、其后 binary64）；<paramref name="singlePrecision"/> 为真时坐标是 binary32，平方距离存回 binary32。
/// 最近线距离相同时取下标小者（原版取树遍历先到者；我方各线的次序本与原版不同，这一处无从对齐）。
/// </summary>
internal sealed class LineBoxTree
{
    private const int LeafSize = 8;

    private readonly double[] _ax;
    private readonly double[] _ay;
    private readonly double[] _bx;
    private readonly double[] _by;
    private readonly bool _single;
    private readonly int[] _order;
    private readonly List<Node> _nodes = [];

    [ThreadStatic]
    private static Stack<int>? t_stack;

    private readonly record struct Node(double MinX, double MinY, double MaxX, double MaxY, int Left, int Right, int Start, int Count);

    internal LineBoxTree(double[] ax, double[] ay, double[] bx, double[] by, bool singlePrecision)
    {
        _ax = ax;
        _ay = ay;
        _bx = bx;
        _by = by;
        _single = singlePrecision;
        _order = new int[ax.Length];
        for (int i = 0; i < _order.Length; i++)
        {
            _order[i] = i;
        }

        if (_order.Length > 0)
        {
            Build(0, _order.Length);
        }
    }

    internal int Count => _ax.Length;

    private static Stack<int> Stack()
    {
        Stack<int> s = t_stack ??= new Stack<int>();
        s.Clear();
        return s;
    }

    /// <summary>原版 <c>line_alg::distance_to_squared</c>：v = b − a、va = p − a 在线段的数值类型里求后转 binary64；单精度时结果存回 binary32。</summary>
    internal double DistanceSquared(int i, double x, double y)
    {
        double vx, vy, wx, wy;
        if (_single)
        {
            vx = (float)((float)_bx[i] - (float)_ax[i]);
            vy = (float)((float)_by[i] - (float)_ay[i]);
            wx = (float)((float)x - (float)_ax[i]);
            wy = (float)((float)y - (float)_ay[i]);
        }
        else
        {
            vx = _bx[i] - _ax[i];
            vy = _by[i] - _ay[i];
            wx = x - _ax[i];
            wy = y - _ay[i];
        }

        double l2 = (vx * vx) + (vy * vy);
        double d;
        if (l2 == 0.0)
        {
            d = (wx * wx) + (wy * wy);
        }
        else
        {
            double t = ((wx * vx) + (wy * vy)) / l2;
            if (t <= 0.0)
            {
                d = (wx * wx) + (wy * wy);
            }
            else if (t >= 1.0)
            {
                double ex = _single ? (float)((float)x - (float)_bx[i]) : x - _bx[i];
                double ey = _single ? (float)((float)y - (float)_by[i]) : y - _by[i];
                d = (ex * ex) + (ey * ey);
            }
            else
            {
                double px = (t * vx) - wx, py = (t * vy) - wy;
                d = (px * px) + (py * py);
            }
        }

        return _single ? (float)d : d;
    }

    /// <summary>最近的线与其平方距离（原版 <c>distance_from_lines_extra&lt;false&gt;</c> 的平方）；没有线时为（−1，+∞）。</summary>
    internal (int Index, double DistanceSquared) Nearest(double x, double y)
    {
        int bestIndex = -1;
        double best = double.PositiveInfinity;
        if (_ax.Length == 0)
        {
            return (bestIndex, best);
        }

        Stack<int> stack = Stack();
        stack.Push(0);
        while (stack.Count > 0)
        {
            Node n = _nodes[stack.Pop()];
            if (BoxDistanceSquared(n, x, y) > best)
            {
                continue;
            }

            if (n.Left >= 0)
            {
                stack.Push(n.Left);
                stack.Push(n.Right);
                continue;
            }

            for (int k = n.Start; k < n.Start + n.Count; k++)
            {
                int i = _order[k];
                double d = DistanceSquared(i, x, y);
                if (d < best || (d == best && i < bestIndex))
                {
                    best = d;
                    bestIndex = i;
                }
            }
        }

        return (bestIndex, best);
    }

    /// <summary>平方距离严格小于 <paramref name="limitSquared"/> 的线，升序下标。</summary>
    internal void InRadius(double x, double y, double limitSquared, List<int> into)
    {
        into.Clear();
        if (_ax.Length == 0)
        {
            return;
        }

        Stack<int> stack = Stack();
        stack.Push(0);
        while (stack.Count > 0)
        {
            Node n = _nodes[stack.Pop()];
            if (BoxDistanceSquared(n, x, y) >= limitSquared)
            {
                continue;
            }

            if (n.Left >= 0)
            {
                stack.Push(n.Left);
                stack.Push(n.Right);
                continue;
            }

            for (int k = n.Start; k < n.Start + n.Count; k++)
            {
                int i = _order[k];
                if (DistanceSquared(i, x, y) < limitSquared)
                {
                    into.Add(i);
                }
            }
        }

        StableSort.Sort(into);
    }

    /// <summary>线段 (x0, y0)→(x1, y1) 与各线的交点，按到起点的平方距离升序〔Lix line_alg::intersection：|叉积| &lt; EPSILON 不计，参数都在 [0, 1] 内为交〕。单精度时全程 binary32。</summary>
    internal List<(double X, double Y)> Intersections(double x0, double y0, double x1, double y1)
    {
        var hits = new List<(double D, double X, double Y)>();
        if (_ax.Length == 0)
        {
            return [];
        }

        double minX = Math.Min(x0, x1), maxX = Math.Max(x0, x1), minY = Math.Min(y0, y1), maxY = Math.Max(y0, y1);
        Stack<int> stack = Stack();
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

            for (int k = n.Start; k < n.Start + n.Count; k++)
            {
                int i = _order[k];
                if (_single ? IntersectSingle(i, (float)x0, (float)y0, (float)x1, (float)y1, out double px, out double py) : IntersectDouble(i, x0, y0, x1, y1, out px, out py))
                {
                    double dx = _single ? (float)((float)px - (float)x0) : px - x0;
                    double dy = _single ? (float)((float)py - (float)y0) : py - y0;
                    double d = (dx * dx) + (dy * dy);
                    hits.Add((_single ? (float)d : d, px, py));
                }
            }
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(hits), Comparer<(double D, double X, double Y)>.Create((a, b) => a.D.CompareTo(b.D)));
        var result = new List<(double X, double Y)>(hits.Count);
        foreach ((double _, double hx, double hy) in hits)
        {
            result.Add((hx, hy));
        }

        return result;
    }

    private bool IntersectSingle(int i, float ax, float ay, float bx, float by, out double px, out double py)
    {
        float v1x = bx - ax, v1y = by - ay;
        float v2x = (float)_bx[i] - (float)_ax[i], v2y = (float)_by[i] - (float)_ay[i];
        float denom = (v1x * v2y) - (v1y * v2x);
        px = py = 0;
        if (Math.Abs(denom) < 1e-4)
        {
            return false;
        }

        float v12x = ax - (float)_ax[i], v12y = ay - (float)_ay[i];
        float numeA = (v2x * v12y) - (v2y * v12x);
        float numeB = (v1x * v12y) - (v1y * v12x);
        float t1 = numeA / denom;
        float t2 = numeB / denom;
        if (t1 >= 0 && t1 <= 1.0f && t2 >= 0 && t2 <= 1.0f)
        {
            px = ax + (t1 * v1x);
            py = ay + (t1 * v1y);
            return true;
        }

        return false;
    }

    private bool IntersectDouble(int i, double ax, double ay, double bx, double by, out double px, out double py)
    {
        double v1x = bx - ax, v1y = by - ay;
        double v2x = _bx[i] - _ax[i], v2y = _by[i] - _ay[i];
        double denom = (v1x * v2y) - (v1y * v2x);
        px = py = 0;
        if (Math.Abs(denom) < 1e-4)
        {
            return false;
        }

        double v12x = ax - _ax[i], v12y = ay - _ay[i];
        double t1 = ((v2x * v12y) - (v2y * v12x)) / denom;
        double t2 = ((v1x * v12y) - (v1y * v12x)) / denom;
        if (t1 >= 0 && t1 <= 1.0 && t2 >= 0 && t2 <= 1.0)
        {
            px = ax + (t1 * v1x);
            py = ay + (t1 * v1y);
            return true;
        }

        return false;
    }

    private int Build(int start, int count)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int k = start; k < start + count; k++)
        {
            int i = _order[k];
            minX = Math.Min(minX, Math.Min(_ax[i], _bx[i]));
            maxX = Math.Max(maxX, Math.Max(_ax[i], _bx[i]));
            minY = Math.Min(minY, Math.Min(_ay[i], _by[i]));
            maxY = Math.Max(maxY, Math.Max(_ay[i], _by[i]));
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
        StableSort.Sort(span, Comparer<int>.Create((p, q) =>
        {
            double cp = byX ? _ax[p] + _bx[p] : _ay[p] + _by[p];
            double cq = byX ? _ax[q] + _bx[q] : _ay[q] + _by[q];
            int c = cp.CompareTo(cq);
            return c != 0 ? c : p.CompareTo(q);
        }));
        int half = count / 2;
        int left = Build(start, half);
        int right = Build(start + half, count - half);
        _nodes[index] = new Node(minX, minY, maxX, maxY, left, right, start, count);
        return index;
    }

    private static double BoxDistanceSquared(in Node n, double x, double y)
    {
        double dx = x < n.MinX ? n.MinX - x : x > n.MaxX ? x - n.MaxX : 0;
        double dy = y < n.MinY ? n.MinY - y : y > n.MaxY ? y - n.MaxY : 0;
        return (dx * dx) + (dy * dy);
    }
}

/// <summary>
/// 卷边估计，照原版移植〔Lix 3bd21e04 Support/SupportSpotsGenerator.cpp、GCode/ExtrusionProcessor.hpp〕：逐层取各区域的外墙，按到上一层外墙线（带卷起高度）的距离与曲率估计每段卷起高度，
/// 高于 0.1 mm 的段记为本层卷边线。原版 `Params` 的耗材类型、筏层数、brim 类型与宽度只用于支撑点稳定性检查，卷边估计不读，此处不移植。数值类型照原版：位置 binary64（mm），距离、曲率、高度 binary32。
/// </summary>
internal static class CurledExtrusions
{
    /// <summary>原版 EPSILON（libslic3r.h）。</summary>
    private const double Epsilon = 1e-4;

    /// <summary>原版 SCALING_FACTOR。</summary>
    private const double ScalingFactor = 0.000001;

    private const float BridgeDistance = 16.0f;
    private const float MalformationFactorLow = 0.2f;
    private const float MalformationFactorHigh = 1.1f;
    private const float MaxCurledHeightFactor = 10.0f;
    private const float CurledDistanceExpansion = 1.0f;
    private const float CurlingToleranceLimit = 0.1f;

    internal readonly record struct Extrusion(Point2[] Points, float FlowWidth);

    /// <summary>一层的输入：各外墙挤出（区域次序、区域内墙线次序）、层厚（mm）与下一层轮廓的距离树（首层为 null）。</summary>
    internal readonly record struct LayerInput(List<Extrusion> Extrusions, float Height, EdgeTree? Lower);

    /// <summary>上一层卷边线的估计结果（ExtrusionLine：两端 binary32 mm、卷起高度）。</summary>
    private readonly record struct ExtrusionLine(float Ax, float Ay, float Bx, float By, float CurledHeight);

    private struct ExtendedPoint
    {
        public double X;
        public double Y;
        public float Distance;
        public float Curvature;
    }

    internal static CurledLine[][] Estimate(int layerCount, Func<int, LayerInput> layer, System.Threading.CancellationToken ct)
    {
        var result = new CurledLine[layerCount][];
        LineBoxTree prevTree = new([], [], [], [], true);
        ExtrusionLine[] prevLines = [];
        var current = new List<ExtrusionLine>();
        for (int li = 0; li < layerCount; li++)
        {
            ct.ThrowIfCancellationRequested();
            LayerInput input = layer(li);
            current.Clear();
            foreach (Extrusion e in input.Extrusions)
            {
                float flowWidth = e.FlowWidth;
                List<ExtendedPoint> annotated = EstimatePointsProperties(e.Points, prevTree, flowWidth, BridgeDistance);
                for (int i = 0; i < annotated.Count; i++)
                {
                    ExtendedPoint a = i > 0 ? annotated[i - 1] : annotated[i];
                    ExtendedPoint b = annotated[i];
                    float ax = (float)a.X, ay = (float)a.Y, bx = (float)b.X, by = (float)b.Y;

                    float mx = 0.5f * (ax + bx), my = 0.5f * (ay + by);
                    (int bottomIndex, double sq) = prevTree.Nearest(mx, my);
                    float middleDistance = bottomIndex < 0 ? float.PositiveInfinity : MathF.Sqrt((float)sq);
                    float bottomHeight = prevLines.Length == 0 || bottomIndex < 0 ? 0.0f : prevLines[bottomIndex].CurledHeight;

                    double boundary = input.Lower is { } lower ? lower.SignedDistance(mx * 1e6, my * 1e6) / 1e6 : double.PositiveInfinity;
                    float sign = (boundary + (0.5f * flowWidth)) < 0.0f ? -1.0f : 1.0f;

                    float curled = EstimateCurledUpHeight(middleDistance * sign * CurledDistanceExpansion, (float)(0.5 * (a.Curvature + b.Curvature)), input.Height, flowWidth, bottomHeight);
                    current.Add(new ExtrusionLine(ax, ay, bx, by, curled));
                }
            }

            var curledLines = new List<CurledLine>();
            foreach (ExtrusionLine l in current)
            {
                if (l.CurledHeight > CurlingToleranceLimit)
                {
                    curledLines.Add(new CurledLine(NewScale(l.Ax, l.Ay), NewScale(l.Bx, l.By), l.CurledHeight));
                }
            }

            result[li] = [.. curledLines];

            prevLines = [.. current];
            var ax2 = new double[prevLines.Length];
            var ay2 = new double[prevLines.Length];
            var bx2 = new double[prevLines.Length];
            var by2 = new double[prevLines.Length];
            for (int i = 0; i < prevLines.Length; i++)
            {
                ax2[i] = prevLines[i].Ax;
                ay2[i] = prevLines[i].Ay;
                bx2[i] = prevLines[i].Bx;
                by2[i] = prevLines[i].By;
            }

            prevTree = new LineBoxTree(ax2, ay2, bx2, by2, true);
        }

        return result;
    }

    private static Point2 NewScale(float x, float y) => new((long)(x / ScalingFactor), (long)(y / ScalingFactor));

    private static float EstimateCurledUpHeight(float distance, float curvature, float layerHeight, float flowWidth, float prevLineCurledHeight)
    {
        float curledUpHeight = 0;
        if (Math.Abs(distance) < 3.0 * flowWidth)
        {
            curledUpHeight = Math.Max(prevLineCurledHeight - (layerHeight * 0.75f), 0.0f);
        }

        if (distance > MalformationFactorLow * flowWidth && distance < MalformationFactorHigh * flowWidth)
        {
            float curlingSection = distance;
            float swellingRadius = (layerHeight + curlingSection) / 2.0f;
            curledUpHeight += Math.Max(0.0f, (swellingRadius - layerHeight) / 2.0f);

            if (curvature > 0.01)
            {
                float radius = (float)(1.0 / curvature);
                float curlingT = MathF.Sqrt(radius / 100);
                float b = curlingT * flowWidth;
                float a = curlingSection;
                float c = MathF.Sqrt(Math.Max(0.0f, (a * a) - (b * b)));
                curledUpHeight += c;
            }

            curledUpHeight = Math.Min(curledUpHeight, MaxCurledHeightFactor * layerHeight);
        }

        return curledUpHeight;
    }

    private static List<ExtendedPoint> EstimatePointsProperties(Point2[] input, LineBoxTree prev, float flowWidth, float maxLineLength)
    {
        var points = new List<ExtendedPoint>(input.Length + (input.Length / 2));
        if (input.Length == 0)
        {
            return points;
        }

        bool looped = input[0] == input[^1];
        int count;
        int PrevIndex(int idx) => looped ? (idx == 0 ? count : idx) - 1 : (idx > 0 ? idx - 1 : idx);
        int NextIndex(int idx) => looped ? (idx + 1 == count ? 0 : idx + 1) : (idx + 1 < count ? idx + 1 : idx);

        double minSpacing = flowWidth * 0.25;
        float Distance(double x, double y)
        {
            (int i, double sq) = prev.Nearest((float)x, (float)y);
            return i < 0 ? float.PositiveInfinity : MathF.Sqrt((float)sq);
        }

        double x0 = input[0].X * ScalingFactor, y0 = input[0].Y * ScalingFactor;
        points.Add(new ExtendedPoint { X = x0, Y = y0, Distance = Distance(x0, y0) });
        for (int i = 1; i < input.Length; i++)
        {
            double nx = input[i].X * ScalingFactor, ny = input[i].Y * ScalingFactor;
            var next = new ExtendedPoint { X = nx, Y = ny, Distance = Distance(nx, ny) };

            ExtendedPoint last = points[^1];
            if ((last.Distance > Epsilon) != (next.Distance > Epsilon))
            {
                foreach ((double px, double py) in prev.Intersections((float)last.X, (float)last.Y, (float)nx, (float)ny))
                {
                    if (Len(px - last.X, py - last.Y) > minSpacing && Len(nx - px, ny - py) > minSpacing)
                    {
                        points.Add(new ExtendedPoint { X = px, Y = py, Distance = 0 });
                    }
                }
            }

            points.Add(next);
        }

        if (maxLineLength > 0)
        {
            var split = new List<ExtendedPoint>(points.Count * 2);
            for (int i = 0; i + 1 < points.Count; i++)
            {
                ExtendedPoint curr = points[i];
                ExtendedPoint next = points[i + 1];
                split.Add(curr);
                double dx = next.X - curr.X, dy = next.Y - curr.Y;
                double len = (dx * dx) + (dy * dy);
                double t = Math.Sqrt((maxLineLength * maxLineLength) / len);
                double inv = 1.0 / t;
                long newPointCount = inv >= 0 && inv < long.MaxValue ? (long)inv : 0;
                for (long j = 1; j < newPointCount + 1; j++)
                {
                    double px = (curr.X * (1.0 - (j * t))) + (next.X * (j * t));
                    double py = (curr.Y * (1.0 - (j * t))) + (next.Y * (j * t));
                    if (Len(px - curr.X, py - curr.Y) > minSpacing && Len(next.X - px, next.Y - py) > minSpacing)
                    {
                        split.Add(new ExtendedPoint { X = px, Y = py, Distance = Distance(px, py) });
                    }
                }
            }

            split.Add(points[^1]);
            points = split;
        }

        count = points.Count;
        float accumulated = 0;
        var distances = new float[count];
        for (int i = 0; i < count; i++)
        {
            ExtendedPoint a = points[i];
            ExtendedPoint b = points[PrevIndex(i)];
            distances[i] = (float)Len(b.X - a.X, b.Y - a.Y);
            accumulated += distances[i];
        }

        if (accumulated > Epsilon)
        {
            Span<ExtendedPoint> pts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points);
            foreach (float window in (ReadOnlySpan<float>)[3.0f, 9.0f, 16.0f])
            {
                double half = window * 0.5;
                for (int idx = 0; idx < count; idx++)
                {
                    ref ExtendedPoint current = ref pts[idx];
                    double backX = current.X, backY = current.Y;
                    {
                        int bi = idx;
                        float distBack = 0;
                        while (distBack < half && bi != PrevIndex(bi))
                        {
                            float lineDist = distances[PrevIndex(bi)];
                            if (distBack + lineDist > half)
                            {
                                (double ux, double uy) = Normalized(pts[PrevIndex(bi)].X - pts[bi].X, pts[PrevIndex(bi)].Y - pts[bi].Y);
                                double s = half - distBack;
                                backX = pts[bi].X + (s * ux);
                                backY = pts[bi].Y + (s * uy);
                                distBack = (float)(distBack + (half - distBack + Epsilon));
                            }
                            else
                            {
                                distBack += lineDist;
                                bi = PrevIndex(bi);
                            }
                        }
                    }

                    double frontX = current.X, frontY = current.Y;
                    {
                        int fi = idx;
                        float distFwd = 0;
                        while (distFwd < half && fi != NextIndex(fi))
                        {
                            float lineDist = distances[fi];
                            if (distFwd + lineDist > half)
                            {
                                (double ux, double uy) = Normalized(pts[NextIndex(fi)].X - pts[fi].X, pts[NextIndex(fi)].Y - pts[fi].Y);
                                double s = half - distFwd;
                                frontX = pts[fi].X + (s * ux);
                                frontY = pts[fi].Y + (s * uy);
                                distFwd = (float)(distFwd + (half - distFwd + Epsilon));
                            }
                            else
                            {
                                distFwd += lineDist;
                                fi = NextIndex(fi);
                            }
                        }
                    }

                    double v1x = current.X - backX, v1y = current.Y - backY;
                    double v2x = frontX - current.X, v2y = frontY - current.Y;
                    float newCurvature = (float)(Math.Atan2((v1x * v2y) - (v1y * v2x), (v1x * v2x) + (v1y * v2y)) / window);
                    if (MathF.Abs(current.Curvature) < MathF.Abs(newCurvature))
                    {
                        current.Curvature = newCurvature;
                    }
                }
            }
        }

        return points;
    }

    /// <summary>Eigen <c>normalized()</c>：零向量原样返回。</summary>
    private static (double X, double Y) Normalized(double x, double y)
    {
        double z = (x * x) + (y * y);
        if (z > 0)
        {
            double n = Math.Sqrt(z);
            return (x / n, y / n);
        }

        return (x, y);
    }

    private static double Len(double dx, double dy) => Math.Sqrt((dx * dx) + (dy * dy));

    /// <summary>
    /// 一个外墙环按原版 <c>collect_points</c> 的点列（各路径的点依次拼接，相邻路径的接点重复一次）：原版生墙时按 Overhang wall 标记切成多条路径，环从第一条非悬垂路径起。
    /// 全环悬垂时原版环的角色为 Overhang wall，不参与（返回 null）。闭合环首点补在末尾。
    /// </summary>
    internal static Point2[]? LoopPoints(ReadOnlySpan<Point2> ring, IReadOnlyList<bool>? flags, IReadOnlyList<long>? widths)
    {
        int n = ring.Length;
        if (n < 2)
        {
            return null;
        }

        int start = 0;
        if (flags is not null)
        {
            bool any = false;
            for (int i = 0; i < n && !any; i++)
            {
                any = !flags[i];
            }

            if (!any)
            {
                return null;
            }

            // 第一条非悬垂段（其前一段为悬垂）作起点；没有分界时从下标 0 起。
            for (int i = 0; i < n; i++)
            {
                if (!flags[i] && flags[(i + n - 1) % n])
                {
                    start = i;
                    break;
                }
            }
        }

        var pts = new List<Point2>(n + 8) { ring[start] };
        for (int k = 0; k < n; k++)
        {
            int seg = (start + k) % n;
            int nextSeg = (seg + 1) % n;
            Point2 end = ring[nextSeg];
            pts.Add(end);
            if (k + 1 < n && Breaks(flags, widths, seg, nextSeg))
            {
                pts.Add(end);
            }
        }

        return [.. pts];
    }

    /// <summary>一条开放外墙线按 <c>collect_points</c> 的点列；首段悬垂时原版路径首段角色为 Overhang wall，不参与（返回 null）。</summary>
    internal static Point2[]? LinePoints(ReadOnlySpan<Point2> line, IReadOnlyList<bool>? flags, ReadOnlySpan<long> widths)
    {
        int n = line.Length;
        if (n < 2 || (flags is not null && flags[0]))
        {
            return null;
        }

        long[] w = widths.ToArray();
        var pts = new List<Point2>(n + 8) { line[0] };
        for (int seg = 0; seg + 1 < n; seg++)
        {
            pts.Add(line[seg + 1]);
            if (seg + 2 < n && Breaks(flags, w, seg, seg + 1))
            {
                pts.Add(line[seg + 1]);
            }
        }

        return [.. pts];
    }

    private static bool Breaks(IReadOnlyList<bool>? flags, IReadOnlyList<long>? widths, int a, int b) =>
        (flags is not null && flags[a] != flags[b]) || (widths is not null && widths[a] != widths[b]);
}
