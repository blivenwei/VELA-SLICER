using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls.Arachne;

/// <summary>
/// 稀疏点格（原版 SparsePointGrid / SquareGrid）：格宽 cell，格坐标 = 坐标 ÷ cell（向零截断）；邻域查询按 y 行、x 列逐格扫描，
/// 同一格内按插入次序（原版 unordered_multimap 的同键次序由实现决定，本实现取插入次序）。
/// </summary>
internal sealed class SparsePointGrid<T>(long cell, Func<T, Point2> locate)
{
    private readonly Dictionary<(long, long), List<T>> cells = [];

    public void Insert(T item)
    {
        Point2 p = locate(item);
        (long, long) key = (p.X / cell, p.Y / cell);
        if (!cells.TryGetValue(key, out List<T>? list))
        {
            list = [];
            cells.Add(key, list);
        }

        list.Add(item);
    }

    /// <summary>逐个处理以 q 为中心、半径 r 的方框所覆盖格内的元素；处理函数返回假时停止。</summary>
    public void ProcessNearby(Point2 q, long r, Func<T, bool> process)
    {
        long minX = (q.X - r) / cell, minY = (q.Y - r) / cell, maxX = (q.X + r) / cell, maxY = (q.Y + r) / cell;
        for (long gy = minY; gy <= maxY; gy++)
        {
            for (long gx = minX; gx <= maxX; gx++)
            {
                if (!cells.TryGetValue((gx, gy), out List<T>? list))
                {
                    continue;
                }

                foreach (T item in list)
                {
                    if (!process(item))
                    {
                        return;
                    }
                }
            }
        }
    }

    public List<T> GetNearby(Point2 q, long r)
    {
        var ret = new List<T>();
        ProcessNearby(q, r, item =>
        {
            ret.Add(item);
            return true;
        });
        return ret;
    }
}

/// <summary>
/// 把墙线段串成更长的折线或闭合多边形（原版 Arachne::PolylineStitcher&lt;VariableWidthLines&gt;）：只用短于 max_stitch_distance 的连接，
/// 端点距离小于 snap_distance 视为同一点；偶数线不能反向、奇偶不同的线不能相连。
/// </summary>
internal static class PolylineStitcher
{
    private readonly record struct EndRef(int Line, int Point, Point2 P);

    public static void Stitch(List<ExtrusionLine> lines, List<ExtrusionLine> resultLines, List<ExtrusionLine> resultPolygons, long maxStitch, long snap = 10_000)
    {
        if (lines.Count == 0)
        {
            return;
        }

        var grid = new SparsePointGrid<EndRef>(maxStitch, static e => e.P);
        for (int i = 0; i < lines.Count; i++)
        {
            grid.Insert(new EndRef(i, 0, lines[i].Junctions[0].P));
            grid.Insert(new EndRef(i, lines[i].Count - 1, lines[i].Junctions[^1].P));
        }

        var processed = new bool[lines.Count];
        for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            if (processed[lineIdx])
            {
                continue;
            }

            processed[lineIdx] = true;
            ExtrusionLine line = lines[lineIdx];
            bool shouldClose = line.IsOdd;
            ExtrusionLine chain = line.Copy();
            bool closing = false;
            foreach (bool reverse in (ReadOnlySpan<bool>)[false, true])
            {
                if (reverse)
                {
                    chain.Reverse();
                }

                long chainLength = chain.Length();
                while (true)
                {
                    Point2 from = chain.Junctions[^1].P;
                    EndRef? closest = null;
                    long closestDist = long.MaxValue;
                    grid.ProcessNearby(from, maxStitch, nearby =>
                    {
                        bool isClosing = false;
                        long dist = ArachneMath.Dist(nearby.P, from);
                        if (dist > maxStitch)
                        {
                            return true;
                        }

                        if (ArachneMath.SquaredNorm(ArachneMath.Sub(nearby.P, chain.Junctions[0].P)) < snap * snap)
                        {
                            if (chainLength + dist < 3 * maxStitch || chain.Count <= 2)
                            {
                                return true;
                            }

                            isClosing = true;
                            dist += shouldClose ? -10_000 : 10_000;
                        }
                        else if (processed[nearby.Line])
                        {
                            return true;
                        }

                        bool wouldReverse = (nearby.Point != 0) != reverse;
                        if (!lines[nearby.Line].IsOdd && wouldReverse)
                        {
                            return true;
                        }

                        if (chain.IsOdd != lines[nearby.Line].IsOdd)
                        {
                            return true;
                        }

                        if (dist < closestDist)
                        {
                            closestDist = dist;
                            closest = nearby;
                            closing = isClosing;
                        }

                        return dist >= snap;
                    });

                    if (closest is not EndRef c || closing)
                    {
                        break;
                    }

                    long segmentDist = ArachneMath.Dist(chain.Junctions[^1].P, c.P);
                    int oldSize = chain.Count;
                    List<Junction> other = lines[c.Line].Junctions;
                    if (c.Point == 0)
                    {
                        for (int k = segmentDist < snap ? 1 : 0; k < other.Count; k++)
                        {
                            chain.Junctions.Add(other[k]);
                        }
                    }
                    else
                    {
                        for (int k = other.Count - 1 - (segmentDist < snap ? 1 : 0); k >= 0; k--)
                        {
                            chain.Junctions.Add(other[k]);
                        }
                    }

                    for (int k = oldSize; k < chain.Count; k++)
                    {
                        chainLength += ArachneMath.Dist(chain.Junctions[k].P, chain.Junctions[k - 1].P);
                    }

                    shouldClose = shouldClose & !lines[c.Line].IsOdd;
                    processed[c.Line] = true;
                }

                if (closing)
                {
                    if (reverse)
                    {
                        chain.Reverse();
                    }

                    break;
                }
            }

            if (closing)
            {
                resultPolygons.Add(chain);
            }
            else
            {
                if (!line.IsOdd)
                {
                    chain.Reverse();
                }

                resultLines.Add(chain);
            }
        }
    }
}
