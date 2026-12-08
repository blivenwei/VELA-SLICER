using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Text;

/// <summary>
/// 文字修复用到的原版 ClipperUtils 运算，走 Clipper1 兼容通道（库为 Clipper 6.4.2 加自写补丁，与 Lix deps_src/clipper 同行为）。
/// 逐个照原版包装口径翻译〔Lix：ClipperUtils.cpp 的 PolyTreeToExPolygons、raw_offset、clipper_union、offset_expolygon_inner、
/// expolygons_offset_pt、offset_ex、clipper_do_polytree、_clipper_ex / diff_ex、union_ex；clipper.hpp SimplifyPolygons；clipper.cpp CleanPolygons〕。
/// </summary>
/// <remarks>
/// 已知差异（通道本身，不在本文件）：参照 Clipper 的局部极小点表与交点表用 libc++ <c>std::sort</c>（不稳定）排序，
/// 托管通道分别为后进先出链表与 <c>StableSort</c>；同高的局部极小点多到让 libc++ 走内省排序时，
/// 输出环的先后可能不同，后续修复结果随之不同。换成逐步复刻 libc++ 的排序后与参照逐字节相同。
/// </remarks>
internal static class EmbossClipper
{
    private const double DefaultMiterLimit = 3.0;

    private const double ShortestEdgeFactor = 0.005;

    /// <summary>ClipperLib::SimplifyPolygons：严格简单开，主体自并〔Lix：clipper.hpp〕。</summary>
    internal static List<List<C1.IntPoint>> SimplifyPolygons(List<List<Point2>> polygons, C1.PolyFillType fill) =>
        C1.Clipper.SimplifyPolygons(ToPaths(polygons), fill);

    internal static List<List<C1.IntPoint>> CleanPolygons(List<List<C1.IntPoint>> paths, double distance) =>
        C1.Clipper.CleanPolygons(paths, distance);

    internal static List<ExPolygon> UnionEx(List<List<Point2>> polygons, C1.PolyFillType fill) =>
        PolyTreeToExPolygons(Clipper1Ops.BooleanTree(C1.ClipType.ctUnion, ToPaths(polygons), [], false, fill));

    internal static List<ExPolygon> UnionEx(List<ExPolygon> expolygons) =>
        PolyTreeToExPolygons(Clipper1Ops.BooleanTree(C1.ClipType.ctUnion, ToPaths(expolygons), []));

    /// <summary>union_ex(ExPolygons, Polygons)：第二组作裁剪体。</summary>
    internal static List<ExPolygon> UnionEx(List<ExPolygon> subject, List<List<Point2>> subject2) =>
        PolyTreeToExPolygons(Clipper1Ops.BooleanTree(C1.ClipType.ctUnion, ToPaths(subject), ToPaths(subject2)));

    internal static List<ExPolygon> DiffEx(List<ExPolygon> subject, List<List<Point2>> clip) =>
        PolyTreeToExPolygons(Clipper1Ops.BooleanTree(C1.ClipType.ctDifference, ToPaths(subject), ToPaths(clip)));

    /// <summary>diff_ex(ExPolygons, ExPolygons, ApplySafetyOffset)：带安全偏置（clipper_do_polytree）。</summary>
    internal static List<ExPolygon> DiffEx(List<ExPolygon> subject, List<ExPolygon> clip, bool safetyOffset) =>
        PolyTreeToExPolygons(Clipper1Ops.BooleanTree(C1.ClipType.ctDifference, ToPaths(subject), ToPaths(clip), safetyOffset));

    internal static List<ExPolygon> IntersectionEx(List<ExPolygon> subject, List<ExPolygon> clip) =>
        PolyTreeToExPolygons(Clipper1Ops.BooleanTree(C1.ClipType.ctIntersection, ToPaths(subject), ToPaths(clip)));

    /// <summary>
    /// 缺省斜接、斜接限 3：offset_expolygon_inner 的路径经 ClipperPaths_to_Slic3rExPolygons（do_union 缺省 false，
    /// 即 EvenOdd 求并取孔洞树）。与 ExPolygons 重载（NonZero）不同。
    /// </summary>
    internal static List<ExPolygon> OffsetEx(ExPolygon expolygon, float delta)
    {
        var output = new List<List<C1.IntPoint>>();
        OffsetExPolygonInner(expolygon, delta, output);
        return PolyTreeToExPolygons(Clipper1Ops.UnionTree(output, C1.PolyFillType.pftEvenOdd));
    }

    /// <summary>缺省斜接、斜接限 3：逐个多边形偏置（offset_expolygon_inner）后整体求并取孔洞树。</summary>
    internal static List<ExPolygon> OffsetEx(List<ExPolygon> expolygons, float delta)
    {
        var output = new List<List<C1.IntPoint>>(expolygons.Count);
        foreach (ExPolygon expoly in expolygons)
        {
            OffsetExPolygonInner(expoly, delta, output);
        }

        return PolyTreeToExPolygons(Clipper1Ops.UnionTree(output));
    }

    /// <summary>外轮廓偏置 δ，各孔偏置 −δ；δ &lt; 0 时外轮廓结果减孔结果，δ &gt; 0 时孔结果反向接在后面。</summary>
    private static void OffsetExPolygonInner(ExPolygon expoly, float delta, List<List<C1.IntPoint>> output)
    {
        List<List<C1.IntPoint>> contours = OffsetOne(ToPath(expoly.Contour), delta);
        if (contours.Count == 0)
        {
            return;
        }

        if (expoly.Holes.Count == 0)
        {
            output.AddRange(contours);
            return;
        }

        var holes = new List<List<C1.IntPoint>>();
        foreach (List<Point2> hole in expoly.Holes)
        {
            holes.AddRange(OffsetOne(ToPath(hole), -delta));
        }

        if (holes.Count == 0)
        {
            output.AddRange(contours);
        }
        else if (delta < 0)
        {
            List<List<C1.IntPoint>> diff = Clipper1Ops.Boolean(C1.ClipType.ctDifference, contours, holes);
            if (diff.Count != 0)
            {
                output.AddRange(diff);
            }
        }
        else
        {
            output.AddRange(contours);
            foreach (List<C1.IntPoint> hole in holes)
            {
                hole.Reverse();
                output.Add(hole);
            }
        }
    }

    /// <summary>单环 ClipperOffset（斜接、斜接限 3，最短边长 |δ × 0.005|），环的方向由库自定。</summary>
    private static List<List<C1.IntPoint>> OffsetOne(List<C1.IntPoint> ring, float delta)
    {
        double shortest = Math.Abs(delta * ShortestEdgeFactor);
        if (NativeClipper1.Enabled)
        {
            return NativeClipper1.Offset([ring], C1.JoinType.jtMiter, C1.EndType.etClosedPolygon, false, delta, DefaultMiterLimit, shortest);
        }

        var co = new C1.ClipperOffset { ShortestEdgeLength = shortest, MiterLimit = DefaultMiterLimit };
        co.AddPath(ring, C1.JoinType.jtMiter, C1.EndType.etClosedPolygon);
        var result = new List<List<C1.IntPoint>>();
        co.Execute(ref result, delta);
        return result;
    }

    /// <summary>每个节点为外轮廓，直接子节点为孔，孔的子节点递归作新的外轮廓。</summary>
    internal static List<ExPolygon> PolyTreeToExPolygons(C1.PolyTree? tree)
    {
        var result = new List<ExPolygon>();
        if (tree is null)
        {
            return result;
        }

        foreach (C1.PolyNode node in tree.Childs)
        {
            AddNode(node, result);
        }

        return result;
    }

    private static void AddNode(C1.PolyNode node, List<ExPolygon> result)
    {
        var holes = new List<List<Point2>>(node.ChildCount);
        var expoly = new ExPolygon(ToPoints(node.Contour), holes);
        result.Add(expoly);
        foreach (C1.PolyNode hole in node.Childs)
        {
            holes.Add(ToPoints(hole.Contour));
            foreach (C1.PolyNode inner in hole.Childs)
            {
                AddNode(inner, result);
            }
        }
    }

    /// <summary>ExPolygonsProvider：逐个多边形先外轮廓后各孔。</summary>
    internal static List<List<C1.IntPoint>> ToPaths(List<ExPolygon> expolygons)
    {
        var paths = new List<List<C1.IntPoint>>();
        foreach (ExPolygon e in expolygons)
        {
            paths.Add(ToPath(e.Contour));
            foreach (List<Point2> h in e.Holes)
            {
                paths.Add(ToPath(h));
            }
        }

        return paths;
    }

    /// <summary>PolygonsProvider。</summary>
    internal static List<List<C1.IntPoint>> ToPaths(List<List<Point2>> polygons)
    {
        var paths = new List<List<C1.IntPoint>>(polygons.Count);
        foreach (List<Point2> p in polygons)
        {
            paths.Add(ToPath(p));
        }

        return paths;
    }

    internal static List<C1.IntPoint> ToPath(List<Point2> points)
    {
        var path = new List<C1.IntPoint>(points.Count);
        foreach (Point2 p in points)
        {
            path.Add(new C1.IntPoint(p.X, p.Y));
        }

        return path;
    }

    internal static List<Point2> ToPoints(List<C1.IntPoint> path)
    {
        var points = new List<Point2>(path.Count);
        foreach (C1.IntPoint p in path)
        {
            points.Add(new Point2(p.X, p.Y));
        }

        return points;
    }
}
