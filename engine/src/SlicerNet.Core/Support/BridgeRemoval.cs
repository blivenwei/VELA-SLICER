using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Support;

/// <summary>
/// 去桥一个区域在本层的数据：<see cref="Perimeters"/> 为全部墙线（墙环从首点断开并回到首点、开放墙线原样；间隙填充原版在 <c>thin_fills</c>，不计），
/// <see cref="BottomBridge"/> 为底桥填充面，<see cref="FlowWidthNm"/> 为内墙桥接流（<c>bridging_flow(frPerimeter, thick_bridges)</c>）max(线宽, 线距)。
/// </summary>
internal sealed record BridgeRegion(IReadOnlyList<Point2[]> Perimeters, PolygonSet BottomBridge, long FlowWidthNm);

/// <summary>去桥的公用几何（全程 Clipper1 兼容通道）：普通支撑〔Lix SupportMaterial.cpp〕与树类〔Lix PrintObject.cpp〕同一套墙段判定，只差半宽、外扩量与最长桥长。</summary>
internal static class BridgeRemoval
{
    private const double DirectionEpsilon = 1e-4;

    internal static List<List<C1.IntPoint>> PerimeterStrips(
        IReadOnlyList<Point2[]> perimeters, PolygonSet lowerSlices, float lowerGrowNm, long extendNm, float halfWidthNm, double maxLengthNm)
    {
        ArgumentNullException.ThrowIfNull(perimeters);
        ArgumentNullException.ThrowIfNull(lowerSlices);
        var bridges = new List<List<C1.IntPoint>>();
        if (perimeters.Count == 0)
        {
            return bridges;
        }

        var subject = new List<List<C1.IntPoint>>(perimeters.Count);
        foreach (Point2[] line in perimeters)
        {
            subject.Add(Clipper1Ops.ToPath(line));
        }

        List<List<C1.IntPoint>> lowerGrown = Clipper1Ops.Offset(Clipper1Ops.ToPaths(lowerSlices), lowerGrowNm, C1.JoinType.jtSquare, 0);
        var c = new C1.Clipper();
        c.AddPaths(subject, C1.PolyType.ptSubject, false);
        c.AddPaths(lowerGrown, C1.PolyType.ptClip, true);
        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctDifference, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        List<(List<C1.IntPoint> Outer, List<List<C1.IntPoint>> Holes)>? islands = null;
        foreach (List<C1.IntPoint> pl in C1.Clipper.OpenPathsFromPolyTree(tree))
        {
            if (pl.Count < 2 || !IsStraight(pl))
            {
                continue;
            }

            Extend(pl, extendNm, atEnd: false);
            Extend(pl, extendNm, atEnd: true);
            islands ??= Islands(lowerSlices);
            if (Inside(islands, pl[0]) && Inside(islands, pl[^1]) && !(Length(pl) > maxLengthNm))
            {
                bridges.AddRange(Clipper1Ops.OffsetPolylines([pl], halfWidthNm, C1.JoinType.jtSquare, 0));
            }
        }

        return bridges.Count == 0 ? bridges : Clipper1Ops.Union(bridges);
    }

    // 原版 Polyline::is_straight：每段方向（[0, π)）与首末点连线方向平行（差 < EPSILON 或与 π 差 < EPSILON）。
    private static bool IsStraight(List<C1.IntPoint> pl)
    {
        double dir = Direction(pl[0], pl[^1]);
        for (int i = 1; i < pl.Count; i++)
        {
            double diff = Math.Abs(Direction(pl[i - 1], pl[i]) - dir);
            if (!(diff < DirectionEpsilon || Math.Abs(diff - Math.PI) < DirectionEpsilon))
            {
                return false;
            }
        }

        return true;
    }

    private static double Direction(C1.IntPoint a, C1.IntPoint b)
    {
        double t = Math.Atan2(b.Y - a.Y, b.X - a.X);
        return Math.Abs(t - Math.PI) < DirectionEpsilon ? 0 : t < 0 ? t + Math.PI : t;
    }

    private static double Length(List<C1.IntPoint> pl)
    {
        double len = 0;
        for (int i = 1; i < pl.Count; i++)
        {
            double dx = pl[i].X - pl[i - 1].X, dy = pl[i].Y - pl[i - 1].Y;
            len += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return len;
    }

    private static void Extend(List<C1.IntPoint> pl, long distance, bool atEnd)
    {
        C1.IntPoint last = atEnd ? pl[^1] : pl[0];
        C1.IntPoint prev = atEnd ? pl[^2] : pl[1];
        double dx = last.X - prev.X, dy = last.Y - prev.Y, len = Math.Sqrt((dx * dx) + (dy * dy));
        if (len > 0)
        {
            dx /= len;
            dy /= len;
        }
        else
        {
            dx = dy = 0; // Eigen normalized() 对零向量原样返回
        }

        var p = new C1.IntPoint(last.X + (long)(dx * distance), last.Y + (long)(dy * distance));
        if (atEnd)
        {
            pl.Add(p);
        }
        else
        {
            pl.Insert(0, p);
        }
    }

    private static List<(List<C1.IntPoint> Outer, List<List<C1.IntPoint>> Holes)> Islands(PolygonSet slices)
    {
        var list = new List<(List<C1.IntPoint>, List<List<C1.IntPoint>>)>(slices.Count);
        for (int i = 0; i < slices.Count; i++)
        {
            Polygon p = slices[i];
            var holes = new List<List<C1.IntPoint>>(p.HoleCount);
            for (int h = 0; h < p.HoleCount; h++)
            {
                holes.Add(Clipper1Ops.ToPath(p.Hole(h)));
            }

            list.Add((Clipper1Ops.ToPath(p.Outer), holes));
        }

        return list;
    }

    // 原版 ExPolygon::contains(point, border_result = true)：在外轮廓内或其上，且不严格在任一孔内。
    private static bool Inside(List<(List<C1.IntPoint> Outer, List<List<C1.IntPoint>> Holes)> islands, C1.IntPoint pt)
    {
        foreach ((List<C1.IntPoint> outer, List<List<C1.IntPoint>> holes) in islands)
        {
            if (C1.Clipper.PointInPolygon(pt, outer) == 0)
            {
                continue;
            }

            bool inHole = false;
            foreach (List<C1.IntPoint> hole in holes)
            {
                if (C1.Clipper.PointInPolygon(pt, hole) == 1)
                {
                    inHole = true;
                    break;
                }
            }

            if (!inHole)
            {
                return true;
            }
        }

        return false;
    }
}
