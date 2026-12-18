using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Session;

/// <summary>
/// 大网格的顶点投影到盘面后取凸包候选点（D-PERF-010 第 4 期）：投影与八边形预筛按块并行，结果与逐点串行算的列表逐项相同
/// （各块按下标写入；极点按块次序合并、只在严格更极时替换，与串行"取首个"一致；保留的点按块次序拼接）。
/// 用于排布轮廓（<see cref="ModelArrangeEdit"/>）与场景间距检查（<see cref="SceneClearance"/>）的冷算凸包。
/// </summary>
internal static class ProjectedHull
{
    private const int Chunk = 1 << 16;

    /// <summary>投影一个网格的全部顶点（<paramref name="coords"/> 为 xyz 交错），返回凸包候选点（见 <see cref="Candidates"/>）。</summary>
    internal static List<Point2> Project(double[] coords, Func<double, double, double, Point2> project)
    {
        int n = coords.Length / 3;
        var pts = new Point2[n];
        int chunks = (n + Chunk - 1) / Chunk;
        if (chunks <= 1)
        {
            Fill(0);
        }
        else
        {
            Parallel.For(0, chunks, Fill);
        }

        return Candidates(pts);

        void Fill(int c)
        {
            for (int i = c * Chunk, end = Math.Min(n, i + Chunk); i < end; i++)
            {
                pts[i] = project(coords[3 * i], coords[(3 * i) + 1], coords[(3 * i) + 2]);
            }
        }
    }

    /// <summary>
    /// 去掉严格在极点八边形（x、y、x + y、x − y 的最小、最大点）内的点：它们不可能是凸包顶点，凸包不变。点少于 64 个或八边形退化时原样返回全部点。
    /// </summary>
    internal static List<Point2> Candidates(Point2[] pts)
    {
        if (pts.Length < 64)
        {
            return [.. pts];
        }

        int chunks = (pts.Length + Chunk - 1) / Chunk;
        var parts = new Extremes[chunks];
        if (chunks == 1)
        {
            parts[0] = Extremes.Of(pts, 0, pts.Length);
        }
        else
        {
            Parallel.For(0, chunks, c => parts[c] = Extremes.Of(pts, c * Chunk, Math.Min(pts.Length, (c + 1) * Chunk)));
        }

        Extremes e = parts[0];
        for (int c = 1; c < chunks; c++)
        {
            e.Merge(parts[c]);
        }

        Point2[] poly = SlicePreparation.ConvexHull([e.MinX, e.MaxX, e.MinY, e.MaxY, e.MinS, e.MaxS, e.MinD, e.MaxD]); // 逆时针，无共线点
        if (poly.Length < 3)
        {
            return [.. pts];
        }

        var kept = new List<Point2>[chunks];
        if (chunks == 1)
        {
            kept[0] = Outside(pts, 0, pts.Length, poly);
        }
        else
        {
            Parallel.For(0, chunks, c => kept[c] = Outside(pts, c * Chunk, Math.Min(pts.Length, (c + 1) * Chunk), poly));
        }

        if (chunks == 1)
        {
            return kept[0];
        }

        int total = 0;
        foreach (List<Point2> k in kept)
        {
            total += k.Count;
        }

        var all = new List<Point2>(total);
        foreach (List<Point2> k in kept)
        {
            all.AddRange(k);
        }

        return all;
    }

    private static List<Point2> Outside(Point2[] pts, int from, int to, Point2[] poly)
    {
        var kept = new List<Point2>(Math.Min(to - from, 4096));
        for (int k = from; k < to; k++)
        {
            Point2 p = pts[k];
            bool inside = true;
            for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
            {
                if (Predicates.Orient(poly[j], poly[i], p) <= 0)
                {
                    inside = false;
                    break;
                }
            }

            if (!inside)
            {
                kept.Add(p);
            }
        }

        return kept;
    }

    /// <summary>一段点的八个极点；同值取先出现的（与串行逐点比较相同）。</summary>
    private struct Extremes
    {
        public Point2 MinX, MaxX, MinY, MaxY, MinS, MaxS, MinD, MaxD;

        public static Extremes Of(Point2[] pts, int from, int to)
        {
            Point2 f = pts[from];
            var e = new Extremes { MinX = f, MaxX = f, MinY = f, MaxY = f, MinS = f, MaxS = f, MinD = f, MaxD = f };
            for (int k = from + 1; k < to; k++)
            {
                Point2 p = pts[k];
                e.Take(p, p, p, p, p, p, p, p);
            }

            return e;
        }

        /// <summary>并入后面一段的极点（按段次序调用）。</summary>
        public void Merge(in Extremes o) => Take(o.MinX, o.MaxX, o.MinY, o.MaxY, o.MinS, o.MaxS, o.MinD, o.MaxD);

        private void Take(Point2 minX, Point2 maxX, Point2 minY, Point2 maxY, Point2 minS, Point2 maxS, Point2 minD, Point2 maxD)
        {
            if (minX.X < MinX.X)
            {
                MinX = minX;
            }

            if (maxX.X > MaxX.X)
            {
                MaxX = maxX;
            }

            if (minY.Y < MinY.Y)
            {
                MinY = minY;
            }

            if (maxY.Y > MaxY.Y)
            {
                MaxY = maxY;
            }

            if ((Int128)minS.X + minS.Y < (Int128)MinS.X + MinS.Y)
            {
                MinS = minS;
            }

            if ((Int128)maxS.X + maxS.Y > (Int128)MaxS.X + MaxS.Y)
            {
                MaxS = maxS;
            }

            if ((Int128)minD.X - minD.Y < (Int128)MinD.X - MinD.Y)
            {
                MinD = minD;
            }

            if ((Int128)maxD.X - maxD.Y > (Int128)MaxD.X - MaxD.Y)
            {
                MaxD = maxD;
            }
        }
    }
}
