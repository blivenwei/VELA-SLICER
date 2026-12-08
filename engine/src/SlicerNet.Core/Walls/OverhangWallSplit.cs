using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Walls;

/// <summary>
/// Overhang wall 的切分〔Lix 3bd21e04 PerimeterGenerator.cpp：墙环按"下一层轮廓外扩半个喷嘴直径"（generate_lower_polygons_series 的末项，miter）裁成区内与区外两类折线，区外为 Overhang wall〕。
/// 本实现不切成多条路径，而是在墙环与界线 ∂L 的交点处插点，并逐段标记区外：L = U⁻_{k−1} ⊕ (n/2)。几何只加点、不移点，墙环次序不变。纯函数；坐标 nm。
/// </summary>
internal static class OverhangWallSplit
{
    /// <summary>
    /// 对闭合墙环 <paramref name="ring"/> 按界线 <paramref name="limit"/> 切分。没有任何区外段时返回 (原环, null)；否则返回插点后的环与逐段标记
    /// （第 i 段为点 i 到 i + 1，末段回到首点），以及原顶点在新环中的下标。
    /// </summary>
    internal static (Point2[] Ring, bool[]? Overhang, int[] Map) Split(Point2[] ring, EdgeTree limit)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(limit);
        int n = ring.Length;
        var map = new int[n];
        var pts = new List<Point2>(n + 8);
        for (int i = 0; i < n; i++)
        {
            map[i] = pts.Count;
            Point2 a = ring[i], b = ring[(i + 1) % n];
            pts.Add(a);
            List<double> ts = limit.Crossings(a, b);
            if (ts.Count == 0)
            {
                continue;
            }

            StableSort.Sort(ts);
            foreach (double t in ts)
            {
                var p = new Point2(Round(a.X + (t * (b.X - a.X))), Round(a.Y + (t * (b.Y - a.Y))));
                if (p != pts[^1] && p != b)
                {
                    pts.Add(p);
                }
            }
        }

        var flags = new bool[pts.Count];
        bool any = false;
        for (int i = 0; i < pts.Count; i++)
        {
            Point2 a = pts[i], b = pts[(i + 1) % pts.Count];
            double mx = (a.X + (double)b.X) / 2, my = (a.Y + (double)b.Y) / 2;
            flags[i] = !limit.Contains(mx, my);
            any |= flags[i];
        }

        if (!any)
        {
            var identity = new int[n];
            for (int i = 0; i < n; i++)
            {
                identity[i] = i;
            }

            return (ring, null, identity);
        }

        return ([.. pts], flags, map);
    }

    /// <summary>
    /// 原版按悬垂切开后挤出环的首点〔Lix 3bd21e04 PerimeterGenerator.cpp；ClipperUtils.cpp〕：环 <paramref name="polygon"/>（自原版首点起）首点补到末尾作开放路径，
    /// 界线按环包围盒外扩 100 nm（SCALED_EPSILON）逐环预裁，Clipper1 开放路径求交（非零），输出按库序、首尾相接者重组（<c>_clipper_pl_recombine</c>）；
    /// 有区内段取第一段的首点，否则取求差第一段的首点（<c>chain_and_reorder_extrusion_paths</c> 以首段首点为起点，首段不动）。没有输出时为 null。
    /// </summary>
    internal static Point2? OriginalStart(ReadOnlySpan<Point2> polygon, PolygonSet limit)
    {
        int n = polygon.Length;
        if (n < 2)
        {
            return null;
        }

        BoundingBox2 box = BoundingBox2.Empty;
        var path = new List<C1.IntPoint>(n + 1);
        foreach (Point2 p in polygon)
        {
            box = box.Include(p);
            path.Add(new C1.IntPoint(p.X, p.Y));
        }

        path.Add(path[0]);
        const long ScaledEpsilon = 100;
        box = new BoundingBox2(new Point2(box.Min.X - ScaledEpsilon, box.Min.Y - ScaledEpsilon), new Point2(box.Max.X + ScaledEpsilon, box.Max.Y + ScaledEpsilon));
        var clip = new List<List<C1.IntPoint>>();
        var buf = new List<Point2>();
        for (int i = 0; i < limit.Count; i++)
        {
            foreach (Point2[] ring in limit[i].Rings())
            {
                if (Support.SupportGeo.TrimRing(ring, box, buf) is { } kept)
                {
                    var q = new List<C1.IntPoint>(kept.Length);
                    foreach (Point2 p in kept)
                    {
                        q.Add(new C1.IntPoint(p.X, p.Y));
                    }

                    clip.Add(q);
                }
            }
        }

        foreach (C1.ClipType op in (ReadOnlySpan<C1.ClipType>)[C1.ClipType.ctIntersection, C1.ClipType.ctDifference])
        {
            var c = new C1.Clipper();
            c.AddPath(path, C1.PolyType.ptSubject, false);
            c.AddPaths(clip, C1.PolyType.ptClip, true);
            var tree = new C1.PolyTree();
            c.Execute(op, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
            List<List<C1.IntPoint>> lines = C1.Clipper.OpenPathsFromPolyTree(tree);
            Recombine(lines);
            foreach (List<C1.IntPoint> line in lines)
            {
                if (line.Count >= 2)
                {
                    return new Point2(line[0].X, line[0].Y);
                }
            }
        }

        return null;
    }

    /// <summary>原版 <c>_clipper_pl_recombine</c>〔Lix ClipperUtils.cpp〕：首尾相接（或同首、同尾，后者先倒序）的折线并入前者。</summary>
    private static void Recombine(List<List<C1.IntPoint>> pl)
    {
        for (int i = 0; i < pl.Count; i++)
        {
            for (int j = i + 1; j < pl.Count; j++)
            {
                if (pl[i][^1] == pl[j][0])
                {
                    pl[i].AddRange(pl[j].GetRange(1, pl[j].Count - 1));
                }
                else if (pl[i][0] == pl[j][^1])
                {
                    pl[i].InsertRange(0, pl[j].GetRange(0, pl[j].Count - 1));
                }
                else if (pl[i][0] == pl[j][0])
                {
                    pl[j].Reverse();
                    pl[i].InsertRange(0, pl[j].GetRange(0, pl[j].Count - 1));
                }
                else if (pl[i][^1] == pl[j][^1])
                {
                    pl[j].Reverse();
                    pl[i].AddRange(pl[j].GetRange(1, pl[j].Count - 1));
                }
                else
                {
                    continue;
                }

                pl.RemoveAt(j);
                j--;
            }
        }
    }

    private static long Round(double v) => (long)Math.Floor(v + 0.5);
}
