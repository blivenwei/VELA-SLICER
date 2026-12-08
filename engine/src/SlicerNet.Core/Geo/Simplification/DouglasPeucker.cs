using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo.Simplification;

/// <summary>
/// 逐元素 Douglas–Peucker 简化〔照原版 libslic3r `MultiPoint::douglas_peucker`、`Polygon::simplify`：
/// 闭合环把首点接到末尾当折线简化、首点必留；距离按点到线段；不保拓扑、不看相邻元素〕。
/// 输出与输入按位置一一对应；先去掉相邻重复点；受保护顶点（Pinned）一律保留。
/// </summary>
internal static class DouglasPeucker
{
    public static SimplifyResult Simplify(IReadOnlyList<SimplifyElement> elements, long tolerance)
    {
        var outputs = new Point2[elements.Count][];
        var status = new SimplifyStatus[elements.Count];
        var stack = new Stack<(int A, int B)>();
        var work = new List<Point2>();
        for (int e = 0; e < outputs.Length; e++)
        {
            SimplifyElement el = elements[e];
            outputs[e] = Run(el.Vertices, el.IsClosed, el.Pinned.Span, tolerance, stack, work);
        }

        return new SimplifyResult(outputs, status, 1, 0);
    }

    private static Point2[] Run(Point2[] v, bool closed, ReadOnlySpan<int> pinned, long tolerance, Stack<(int A, int B)> stack, List<Point2> work)
    {
        // 去相邻重复（闭合时含首尾），同时记下保留标记。
        work.Clear();
        var keepIdx = new List<int>(v.Length + 1);
        for (int i = 0; i < v.Length; i++)
        {
            if (work.Count == 0 || work[^1] != v[i])
            {
                work.Add(v[i]);
                keepIdx.Add(i);
            }
        }

        while (closed && work.Count > 1 && work[^1] == work[0])
        {
            work.RemoveAt(work.Count - 1);
            keepIdx.RemoveAt(keepIdx.Count - 1);
        }

        int n = work.Count;
        if (tolerance <= 0 || n < 3)
        {
            return [.. work];
        }

        if (closed)
        {
            work.Add(work[0]); // 首点接到末尾
        }

        int m = work.Count;
        var keep = new bool[m];
        keep[0] = true;
        keep[m - 1] = true;
        foreach (int p in pinned)
        {
            // 受保护顶点若是相邻重复而被去掉，保护转给它前面保留的同坐标点；末尾与首点重合而去掉的，转给首点。
            int at = keepIdx.BinarySearch(p);
            if (at < 0)
            {
                at = ~at - 1;
            }

            if (at < 0 || at >= n || (at == n - 1 && p > keepIdx[n - 1] && closed && v[p] == work[0]))
            {
                at = 0;
            }

            keep[at] = true;
        }

        double tol2 = (double)tolerance * tolerance;
        stack.Clear();
        stack.Push((0, m - 1));
        while (stack.Count > 0)
        {
            (int a, int b) = stack.Pop();
            if (b - a < 2)
            {
                continue;
            }

            int far = -1;
            double best = -1;
            for (int i = a + 1; i < b; i++)
            {
                double d = SegmentDistance2(work[i], work[a], work[b]);
                if (d > best)
                {
                    best = d;
                    far = i;
                }
            }

            bool pinnedInside = false;
            for (int i = a + 1; i < b && !pinnedInside; i++)
            {
                pinnedInside = keep[i];
            }

            if (best > tol2 || pinnedInside)
            {
                int split = far;
                if (best <= tol2)
                {
                    for (int i = a + 1; i < b; i++)
                    {
                        if (keep[i])
                        {
                            split = i;
                            break;
                        }
                    }
                }

                keep[split] = true;
                stack.Push((split, b));
                stack.Push((a, split));
            }
        }

        var result = new List<Point2>(m);
        int last = closed ? m - 1 : m; // 闭合时去掉接上的末点
        for (int i = 0; i < last; i++)
        {
            if (keep[i])
            {
                result.Add(work[i]);
            }
        }

        return [.. result];
    }

    private static double SegmentDistance2(Point2 p, Point2 a, Point2 b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double px = p.X - a.X, py = p.Y - a.Y;
        double len2 = (dx * dx) + (dy * dy);
        if (len2 == 0)
        {
            return (px * px) + (py * py);
        }

        double t = ((px * dx) + (py * dy)) / len2;
        if (t <= 0)
        {
            return (px * px) + (py * py);
        }

        if (t >= 1)
        {
            double qx = p.X - b.X, qy = p.Y - b.Y;
            return (qx * qx) + (qy * qy);
        }

        double cx = px - (t * dx), cy = py - (t * dy);
        return (cx * cx) + (cy * cy);
    }
}
