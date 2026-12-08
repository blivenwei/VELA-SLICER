using System;
using System.Collections.Generic;
using System.Diagnostics;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Geo.Region.Clipper;

/// <summary>
/// Clipper1 兼容通道的包装层：按原版 <c>ClipperUtils</c> 的包装口径自写〔Lix：ClipperUtils.cpp / ClipperUtils.hpp、Polygon.cpp〕，库为 Clipper 6.4.2
/// 加自写补丁（<c>Clipper1/Clipper1.g.cs</c>）。
/// 每次运算新建库对象，不跨线程共享。结果不平坦化、不过滤面积；路径表输出按包含关系归孔，外轮廓与孔各保持库输出的先后。
/// </summary>
internal static class Clipper1Ops
{
    /// <summary>原版安全外扩量 10 nm〔Lix：ClipperUtils.hpp〕。</summary>
    private const float SafetyOffset = 10f;

    /// <summary>原版缺省斜接限 3〔Lix：ClipperUtils.hpp〕。</summary>
    internal const double DefaultMiterLimit = 3.0;

    /// <summary>偏置前抽点的系数：最短边长 = |偏置量| × 0.005〔Lix：ClipperUtils.hpp〕。</summary>
    private const double ShortestEdgeFactor = 0.005;

    /// <summary>区域集合的偏置（原版 <c>offset(Polygons, δ, join, limit)</c>）：圆角时 <paramref name="arcTolerance"/> 作弧容差，否则 <paramref name="miterLimit"/> 作斜接限。</summary>
    internal static PolygonSet Offset(PolygonSet a, float delta, JoinKind join, double miterLimit, double arcTolerance) =>
        FromPaths(Offset(ToPaths(a), delta, Join(join), join == JoinKind.Round ? arcTolerance : miterLimit));

    /// <summary>
    /// 带孔多边形逐个偏置（原版 <c>offset(ExPolygons, δ, join, limit)</c>〔Lix：ClipperUtils.cpp〕）：每个多边形的外轮廓单独偏置 δ，
    /// 各孔单独偏置 −δ（库按单环自定方向，孔因此按外轮廓处理）。外轮廓偏置为空则该多边形无输出；孔全部消失时只留外轮廓；
    /// δ &lt; 0 时外轮廓结果减去孔结果（NonZero），差为空则该多边形无输出；δ &gt; 0 时孔结果反向后接在外轮廓结果之后。
    /// 有输出的多边形多于一个且 δ &gt; 0 时整体再求并一次，否则直接拼接。圆角时 <paramref name="arcTolerance"/> 作弧容差，否则 <paramref name="miterLimit"/> 作斜接限。
    /// </summary>
    internal static PolygonSet OffsetEx(PolygonSet a, float delta, JoinKind join, double miterLimit, double arcTolerance)
    {
        (List<List<C1.IntPoint>> output, int collected) = OffsetExRaw(a, delta, join, miterLimit, arcTolerance);
        return FromPaths(collected > 1 && delta > 0 ? Union(output) : output);
    }

    /// <summary><see cref="OffsetEx"/> 求并之前的路径表与有输出的多边形数（原版 <c>expolygons_offset_raw</c>）；<c>offset_ex(ExPolygons)</c>
    /// 把它整体求并取孔洞树，<c>offset(ExPolygons)</c> 在多块且 δ &gt; 0 时求并。</summary>
    internal static (List<List<C1.IntPoint>> Output, int Collected) OffsetExRaw(PolygonSet a, float delta, JoinKind join, double miterLimit, double arcTolerance)
    {
        float d = delta;
        C1.JoinType jt = Join(join);
        double limit = join == JoinKind.Round ? arcTolerance : miterLimit;
        var output = new List<List<C1.IntPoint>>();
        int collected = 0;
        for (int i = 0; i < a.Count; i++)
        {
            Polygon poly = a[i];
            var holes = new List<List<C1.IntPoint>>(poly.HoleCount);
            for (int h = 0; h < poly.HoleCount; h++)
            {
                holes.Add(ToPath(poly.Hole(h)));
            }

            if (OffsetOneEx(ToPath(poly.Outer), holes, d, jt, limit, output))
            {
                collected++;
            }
        }

        return (output, collected);
    }

    /// <summary>一个带孔多边形的偏置（原版 <c>offset_expolygon_inner</c>），路径照原版次序追加到 <paramref name="output"/>；有输出时返回真。坐标与环的走向、起点由调用方给出（不经本引擎的规范化）。</summary>
    internal static bool OffsetOneEx(List<C1.IntPoint> outer, IReadOnlyList<List<C1.IntPoint>> holePaths, float d, C1.JoinType jt, double limit, List<List<C1.IntPoint>> output)
    {
        List<List<C1.IntPoint>> contours = OffsetOne(outer, d, jt, limit);
        if (contours.Count == 0)
        {
            return false;
        }

        var holes = new List<List<C1.IntPoint>>();
        foreach (List<C1.IntPoint> hole in holePaths)
        {
            holes.AddRange(OffsetOne(hole, -d, jt, limit));
        }

        if (holes.Count == 0)
        {
            output.AddRange(contours);
        }
        else if (d < 0)
        {
            List<List<C1.IntPoint>> diff = Boolean(C1.ClipType.ctDifference, contours, holes);
            if (diff.Count == 0)
            {
                return false;
            }

            output.AddRange(diff);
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

        return true;
    }

    /// <summary>原版 <c>offset_ex(ExPolygons, δ, join, limit)</c>〔Lix 3bd21e04：ClipperUtils.cpp
    /// <c>expolygons_offset_pt</c>〕：逐个带孔多边形偏置（<see cref="OffsetExRaw"/>）后总求并取孔洞树。与 <see cref="OffsetEx"/>
    /// 的区别：不论块数与偏置方向都求并一次。</summary>
    internal static PolygonSet OffsetExUnited(PolygonSet a, float delta, JoinKind join, double miterLimit, double arcTolerance)
    {
        List<List<C1.IntPoint>> raw = OffsetExRaw(a, delta, join, miterLimit, arcTolerance).Output;
        if (raw.Count == 0)
        {
            return PolygonSet.Empty;
        }

        return NativeClipper1.Enabled ? NativeClipper1.ExecuteToPolygons(C1.ClipType.ctUnion, C1.PolyFillType.pftNonZero, raw) : FromTree(UnionTree(raw).Childs);
    }

    internal static PolygonSet OffsetUnionEx(PolygonSet a, float delta, JoinKind join, double miterLimit, double arcTolerance) =>
        OffsetEx(UnionEx(a), delta, join, miterLimit, arcTolerance);

    internal static PolygonSet UnionEx(PolygonSet a) =>
        NativeClipper1.Enabled ? NativeClipper1.ExecuteToPolygons(C1.ClipType.ctUnion, C1.PolyFillType.pftNonZero, ToPaths(a)) : FromTree(UnionTree(ToPaths(a)).Childs);

    /// <summary>单环按库的方向约定偏置（不做本包装层的方向处理）；最短边长 = |偏置量 × 0.005|。</summary>
    private static List<List<C1.IntPoint>> OffsetOne(List<C1.IntPoint> ring, float delta, C1.JoinType join, double limit)
    {
        if (NativeClipper1.Enabled)
        {
            return NativeClipper1.Offset([ring], join, C1.EndType.etClosedPolygon, false, delta, limit, Math.Abs(delta * ShortestEdgeFactor));
        }

        var co = new C1.ClipperOffset { ShortestEdgeLength = Math.Abs(delta * ShortestEdgeFactor) };
        if (join == C1.JoinType.jtRound)
        {
            co.ArcTolerance = limit;
        }
        else
        {
            co.MiterLimit = limit;
        }

        co.AddPath(ring, join, C1.EndType.etClosedPolygon);
        var result = new List<List<C1.IntPoint>>();
        co.Execute(ref result, delta);
        return result;
    }

    /// <summary>把各环当开折线（首点接到末尾，原版 <c>to_polylines</c>）做平头偏置再求并（原版 <c>offset(Polylines, δ, join, limit)</c>）。</summary>
    internal static PolygonSet OffsetRingsAsPolylines(PolygonSet a, long delta, JoinKind join, double limit)
    {
        List<List<C1.IntPoint>> paths = ToPaths(a);
        foreach (List<C1.IntPoint> p in paths)
        {
            p.Add(p[0]);
        }

        return FromPaths(OffsetPolylines(paths, delta, Join(join), limit));
    }

    internal static PolygonSet Union(IReadOnlyList<PolygonSet> sets)
    {
        var paths = new List<List<C1.IntPoint>>();
        foreach (PolygonSet s in sets)
        {
            paths.AddRange(ToPaths(s));
        }

        return paths.Count == 0 ? PolygonSet.Empty : FromPaths(Union(paths));
    }

    internal static PolygonSet UnionRings(List<Point2[]> rings)
    {
        var paths = new List<List<C1.IntPoint>>(rings.Count);
        foreach (Point2[] r in rings)
        {
            paths.Add(ToPath(r));
        }

        return paths.Count == 0 ? PolygonSet.Empty : FromPaths(Union(paths));
    }

    /// <summary>交、差（原版 <c>intersection</c> / <c>diff</c>，NonZero，路径表输出）；裁剪体为空的差照原版仍过库。</summary>
    internal static PolygonSet Boolean(bool difference, PolygonSet a, PolygonSet b, bool safety = false) =>
        FromPaths(Boolean(difference ? C1.ClipType.ctDifference : C1.ClipType.ctIntersection, ToPaths(a), ToPaths(b), safety));

    /// <summary>区域集合的简化（原版 <c>polygons_simplify</c>）；有机树一律传"不严格简单"〔Lix：TreeSupportCommon.hpp <c>polygons_strictly_simple = false</c>〕。</summary>
    internal static PolygonSet Simplify(PolygonSet a, double tolerance, bool strictlySimple) => FromPaths(Simplify(ToPaths(a), tolerance, strictlySimple));

    internal static C1.JoinType Join(JoinKind join) => join switch
    {
        JoinKind.Round => C1.JoinType.jtRound,
        JoinKind.Square => C1.JoinType.jtSquare,
        _ => C1.JoinType.jtMiter,
    };

    /// <summary>区域集合的各环（每个多边形先外轮廓、后各孔）按次序转为路径表。</summary>
    internal static List<List<C1.IntPoint>> ToPaths(PolygonSet set)
    {
        var paths = new List<List<C1.IntPoint>>();
        for (int i = 0; i < set.Count; i++)
        {
            foreach (Point2[] ring in set[i].Rings())
            {
                paths.Add(ToPath(ring));
            }
        }

        return paths;
    }

    internal static List<C1.IntPoint> ToPath(ReadOnlySpan<Point2> ring)
    {
        var path = new List<C1.IntPoint>(ring.Length);
        foreach (Point2 p in ring)
        {
            path.Add(new C1.IntPoint(p.X, p.Y));
        }

        return path;
    }

    /// <summary>单条偏置（原版 raw_offset）：每条路径各建一个偏置对象，不求并。闭合多边形按本条方向：逆时针用原偏置量；顺时针用相反偏置量，结果各环再反向。偏置量为单精度；最短边长 = |偏置量 × 0.005|（双精度相乘）。圆角时
    /// <paramref name="limit"/> 作弧容差，否则作斜接限。</summary>
    internal static List<List<C1.IntPoint>> RawOffset(List<List<C1.IntPoint>> paths, float delta, C1.JoinType join, double limit, C1.EndType end = C1.EndType.etClosedPolygon)
    {
        if (NativeClipper1.Enabled)
        {
            return NativeClipper1.Offset(paths, join, end, true, delta, limit, Math.Abs(delta * ShortestEdgeFactor));
        }

        var result = new List<List<C1.IntPoint>>(paths.Count);
        var piece = new List<List<C1.IntPoint>>();
        foreach (List<C1.IntPoint> path in paths)
        {
            var co = new C1.ClipperOffset { ShortestEdgeLength = Math.Abs(delta * ShortestEdgeFactor) };
            if (join == C1.JoinType.jtRound)
            {
                co.ArcTolerance = limit;
            }
            else
            {
                co.MiterLimit = limit;
            }

            co.AddPath(path, join, end);
            bool ccw = end != C1.EndType.etClosedPolygon || C1.Clipper.Orientation(path);
            piece.Clear();
            co.Execute(ref piece, ccw ? delta : -delta);
            foreach (List<C1.IntPoint> p in piece)
            {
                if (!ccw)
                {
                    p.Reverse();
                }

                result.Add(p);
            }
        }

        return result;
    }

    /// <summary>一条路径直接建一个缺省设置的 <c>ClipperOffset</c> 偏置（原版直接调库、不经 <c>ClipperUtils</c> 包装的写法，如 SVG 描边〔Lix：Format/svg.cpp〕）：斜接限 2、弧容差
    /// 0.25、最短边 0（库缺省），不按方向改号、不反向、不求并。原生开时走 Clipper1 原生通道，否则托管。</summary>
    internal static List<List<C1.IntPoint>> ClipperOffsetDefault(List<C1.IntPoint> path, double delta, C1.JoinType join, C1.EndType end)
    {
        const double LibraryMiterLimit = 2.0;
        const double LibraryArcTolerance = 0.25;
        if (NativeClipper1.Enabled)
        {
            return NativeClipper1.Offset([path], join, end, false, delta, join == C1.JoinType.jtRound ? LibraryArcTolerance : LibraryMiterLimit, 0);
        }

        var co = new C1.ClipperOffset();
        co.AddPath(path, join, end);
        var result = new List<List<C1.IntPoint>>();
        co.Execute(ref result, delta);
        return result;
    }

    internal static List<List<C1.IntPoint>> Union(List<List<C1.IntPoint>> subject, C1.PolyFillType fill = C1.PolyFillType.pftNonZero)
    {
        if (NativeClipper1.Enabled)
        {
            return NativeClipper1.Execute(C1.ClipType.ctUnion, fill, fill, false, false, subject, null);
        }

        var c = new C1.Clipper();
        c.AddPaths(subject, C1.PolyType.ptSubject, true);
        var solution = new List<List<C1.IntPoint>>();
        c.Execute(C1.ClipType.ctUnion, solution, fill, fill);
        return solution;
    }

    /// <summary>求并，输出孔洞树。</summary>
    internal static C1.PolyTree UnionTree(List<List<C1.IntPoint>> subject, C1.PolyFillType fill = C1.PolyFillType.pftNonZero)
    {
        var c = new C1.Clipper();
        c.AddPaths(subject, C1.PolyType.ptSubject, true);
        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctUnion, tree, fill, fill);
        return tree;
    }

    internal static List<List<C1.IntPoint>> Expand(List<List<C1.IntPoint>> paths, float delta, C1.JoinType join, double limit) =>
        Union(RawOffset(paths, delta, join, limit));

    /// <summary>外扩，输出孔洞树。</summary>
    internal static C1.PolyTree ExpandTree(List<List<C1.IntPoint>> paths, float delta, C1.JoinType join, double limit) =>
        UnionTree(RawOffset(paths, delta, join, limit));

    /// <summary>内缩（原版 shrink_paths）：按 |<paramref name="delta"/>| 做负向单条偏置；非空时加一个各边外放 10 的外框，以"负数"规则求并、反转输出方向，再删去最外层（外框）。</summary>
    internal static List<List<C1.IntPoint>> Shrink(List<List<C1.IntPoint>> paths, float delta, C1.JoinType join, double limit)
    {
        if (NativeClipper1.Enabled)
        {
            List<List<C1.IntPoint>> raw = RawOffset(paths, -delta, join, limit);
            if (raw.Count == 0)
            {
                return [];
            }

            raw.Add(Frame(raw));
            List<List<C1.IntPoint>> sol = NativeClipper1.Execute(C1.ClipType.ctUnion, C1.PolyFillType.pftNegative, C1.PolyFillType.pftNegative, false, true, raw, null);
            if (sol.Count > 0)
            {
                sol.RemoveAt(0);
            }

            return sol;
        }

        C1.Clipper? c = ShrinkClipper(paths, delta, join, limit);
        var solution = new List<List<C1.IntPoint>>();
        if (c is not null)
        {
            c.Execute(C1.ClipType.ctUnion, solution, C1.PolyFillType.pftNegative, C1.PolyFillType.pftNegative);
            if (solution.Count > 0)
            {
                solution.RemoveAt(0);
            }
        }

        return solution;
    }

    /// <summary>内缩，输出孔洞树；删外框时，外框有子节点则其子节点升为顶层，否则结果为空〔Lix：clipper.cpp 的行为〕。</summary>
    internal static List<C1.PolyNode> ShrinkTree(List<List<C1.IntPoint>> paths, float delta, C1.JoinType join, double limit)
    {
        C1.Clipper? c = ShrinkClipper(paths, delta, join, limit);
        if (c is null)
        {
            return [];
        }

        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctUnion, tree, C1.PolyFillType.pftNegative, C1.PolyFillType.pftNegative);
        return tree.ChildCount == 1 && tree.Childs[0].ChildCount > 0 ? tree.Childs[0].Childs : [];
    }

    private static C1.Clipper? ShrinkClipper(List<List<C1.IntPoint>> paths, float delta, C1.JoinType join, double limit)
    {
        List<List<C1.IntPoint>> raw = RawOffset(paths, -delta, join, limit);
        if (raw.Count == 0)
        {
            return null;
        }

        var c = new C1.Clipper();
        c.AddPaths(raw, C1.PolyType.ptSubject, true);
        c.AddPath(Frame(raw), C1.PolyType.ptSubject, true);
        c.ReverseSolution = true;
        return c;
    }

    /// <summary>内缩用的外框：把各路径的包围盒各边外放 10。</summary>
    private static List<C1.IntPoint> Frame(List<List<C1.IntPoint>> raw)
    {
        C1.IntRect r = C1.Clipper.GetBounds(raw);
        return [new C1.IntPoint(r.left - 10, r.bottom + 10), new C1.IntPoint(r.right + 10, r.bottom + 10), new C1.IntPoint(r.right + 10, r.top - 10), new C1.IntPoint(r.left - 10, r.top - 10)];
    }

    internal static List<List<C1.IntPoint>> Offset(List<List<C1.IntPoint>> paths, float delta, C1.JoinType join, double limit) =>
        delta > 0 ? Expand(paths, delta, join, limit) : Shrink(paths, -delta, join, limit);

    internal static List<List<C1.IntPoint>> OffsetPolylines(List<List<C1.IntPoint>> lines, float delta, C1.JoinType join, double limit, C1.EndType end = C1.EndType.etOpenButt) =>
        Union(RawOffset(lines, delta, join, limit, end));

    /// <summary>布尔（原版 clipper_do）：主体与裁剪体同一填充规则，输出路径表；<paramref name="safety"/> 时裁剪体先逐条外扩 10 nm（斜接、斜接限 3）。</summary>
    internal static List<List<C1.IntPoint>> Boolean(C1.ClipType op, List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>> clip, bool safety = false, C1.PolyFillType fill = C1.PolyFillType.pftNonZero)
    {
        List<List<C1.IntPoint>> clipPaths = safety ? RawOffset(clip, SafetyOffset, C1.JoinType.jtMiter, DefaultMiterLimit) : clip;
        if (NativeClipper1.Enabled)
        {
            return NativeClipper1.Execute(op, fill, fill, false, false, subject, clipPaths);
        }

        var c = new C1.Clipper();
        c.AddPaths(subject, C1.PolyType.ptSubject, true);
        c.AddPaths(clipPaths, C1.PolyType.ptClip, true);
        var solution = new List<List<C1.IntPoint>>();
        c.Execute(op, solution, fill, fill);
        return solution;
    }

    internal static C1.PolyTree? BooleanTree(C1.ClipType op, List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>> clip, bool safety = false, C1.PolyFillType fill = C1.PolyFillType.pftNonZero)
    {
        List<List<C1.IntPoint>> paths = Boolean(op, subject, clip, safety, fill);
        return paths.Count == 0 ? null : UnionTree(paths, fill); // 第二次求并照原版沿用同一填充规则
    }

    /// <summary>简化（原版 polygons_simplify）：逐环把首点接到末尾做 Douglas–Peucker，去掉末尾重复点，再单独求并（NonZero；<paramref name="strictlySimple"/>
    /// 决定库的"严格简单"）；简化后的环面积为负时把输出各环反向。各环结果按次序拼接。</summary>
    internal static List<List<C1.IntPoint>> Simplify(List<List<C1.IntPoint>> paths, double tolerance, bool strictlySimple)
    {
        var result = new List<List<C1.IntPoint>>(paths.Count);
        var one = new List<List<C1.IntPoint>>(1);
        foreach (List<C1.IntPoint> path in paths)
        {
            if (path.Count == 0)
            {
                continue;
            }

            var closed = new List<C1.IntPoint>(path.Count + 1);
            closed.AddRange(path);
            closed.Add(path[0]);
            List<C1.IntPoint> s = DouglasPeucker(closed, tolerance);
            s.RemoveAt(s.Count - 1);
            bool ccw = C1.Clipper.Area(s) > 0; // 照原版取简化后的面积定向（简化可能翻转方向；原版同样如此，不改）
            one.Clear();
            one.Add(s);
            List<List<C1.IntPoint>> simple;
            if (NativeClipper1.Enabled)
            {
                simple = NativeClipper1.Execute(C1.ClipType.ctUnion, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero, strictlySimple, false, one, null);
            }
            else
            {
                var c = new C1.Clipper { StrictlySimple = strictlySimple };
                c.AddPaths(one, C1.PolyType.ptSubject, true);
                simple = [];
                c.Execute(C1.ClipType.ctUnion, simple, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
            }
            foreach (List<C1.IntPoint> p in simple)
            {
                if (!ccw)
                {
                    p.Reverse();
                }

                result.Add(p);
            }
        }

        return result;
    }

    /// <summary>Douglas–Peucker（原版 MultiPoint::_douglas_peucker 的行为）：栈式迭代，首点为锚、末点为浮点；取到线段（锚、浮点）平方距离最大的点（严格大于才更新，先到者胜），最大平方距离 ≤ 容差²
    /// 时收浮点为新锚，否则以最远点为新浮点入栈。</summary>
    internal static List<C1.IntPoint> DouglasPeucker(List<C1.IntPoint> pts, double tolerance)
    {
        var result = new List<C1.IntPoint>(pts.Count);
        if (pts.Count == 0)
        {
            return result;
        }

        double tolSq = tolerance * tolerance;
        int anchor = 0, floater = pts.Count - 1;
        result.Add(pts[anchor]);
        if (anchor == floater)
        {
            return result;
        }

        var stack = new List<int>(pts.Count) { floater };
        while (true)
        {
            double maxSq = 0;
            int furthest = anchor;
            for (int i = anchor + 1; i < floater; i++)
            {
                double d = SegmentDistanceSquared(pts[i], pts[anchor], pts[floater]);
                if (d > maxSq)
                {
                    maxSq = d;
                    furthest = i;
                }
            }

            if (maxSq <= tolSq)
            {
                result.Add(pts[floater]);
                anchor = floater;
                stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0)
                {
                    break;
                }

                floater = stack[^1];
            }
            else
            {
                floater = furthest;
                stack.Add(floater);
            }
        }

        return result;
    }

    /// <summary>点到线段的平方距离（双精度；线段两端重合时为到端点的距离；投影参数夹到 [0, 1]）〔Lix：Line.hpp 的行为〕。</summary>
    private static double SegmentDistanceSquared(C1.IntPoint p, C1.IntPoint a, C1.IntPoint b)
    {
        double vx = (double)(b.X - a.X), vy = (double)(b.Y - a.Y);
        double ax = (double)(p.X - a.X), ay = (double)(p.Y - a.Y);
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0.0)
        {
            return (ax * ax) + (ay * ay);
        }

        double t = ((ax * vx) + (ay * vy)) / l2;
        if (t <= 0)
        {
            return (ax * ax) + (ay * ay);
        }

        if (t >= 1)
        {
            double bx = (double)(p.X - b.X), by = (double)(p.Y - b.Y);
            return (bx * bx) + (by * by);
        }

        double nx = (ax - (t * vx)), ny = (ay - (t * vy));
        return (nx * nx) + (ny * ny);
    }

    /// <summary>路径表转区域集合：面积为正的环是外轮廓，按库输出先后；面积为负的环挂到包含它的最内层外轮廓下，同一外轮廓下保持库输出先后。不足 3 点或面积为 0 的环丢弃（原版保留但对 NonZero 运算不起作用）。</summary>
    internal static PolygonSet FromPaths(List<List<C1.IntPoint>> paths)
    {
        var outers = new List<(Point2[] Ring, double Area, BoundingBox2 Box)>();
        var holes = new List<(Point2[] Ring, BoundingBox2 Box, List<C1.IntPoint> Path)>();
        foreach (List<C1.IntPoint> p in paths)
        {
            if (p.Count < 3)
            {
                continue;
            }

            double area = C1.Clipper.Area(p);
            Point2[] ring = ToRing(p);
            if (area > 0)
            {
                outers.Add((ring, area, BoundingBox2.Of(ring)));
            }
            else if (area < 0)
            {
                holes.Add((ring, BoundingBox2.Of(ring), p));
            }
        }

        if (outers.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var owned = new List<Point2[]>[outers.Count];
        var outerPaths = new List<C1.IntPoint>[outers.Count];
        foreach ((Point2[] ring, BoundingBox2 box, List<C1.IntPoint> path) in holes)
        {
            int best = -1;
            for (int o = 0; o < outers.Count; o++)
            {
                if (!Contains(outers[o].Box, box) || (best >= 0 && outers[o].Area >= outers[best].Area))
                {
                    continue;
                }

                outerPaths[o] ??= ToPath(outers[o].Ring);
                if (Inside(path, outerPaths[o]))
                {
                    best = o;
                }
            }

            // 孔贴着外轮廓边（库输出里孔与外轮廓共点或共边是常态）时，外轮廓那条边的端点若是本次运算新算出的交点，取整会让边整体偏转零点几纳米，
            // 原本落在边上的孔顶点就落到边外不足 1 nm，上面的严格判定把孔判成无主而丢掉（桥接扩张曾见 0.08 nm）。
            // 只在严格判定无主时，按"离外轮廓边界不足 1 nm 的顶点算在边上"再判一次；严格判定能归属的孔一律不走这里，结果不变。
            if (best < 0)
            {
                best = OwnerWithinRounding(outers, outerPaths, box, path);
            }

            Debug.Assert(best >= 0, "a hole from a NonZero result lies inside some outer contour");
            if (best >= 0)
            {
                (owned[best] ??= []).Add(ring);
            }
        }

        var polygons = new Polygon[outers.Count];
        for (int o = 0; o < outers.Count; o++)
        {
            polygons[o] = Polygon.CreateTrusted(outers[o].Ring, owned[o] is { } h ? [.. h] : []);
        }

        return PolygonSet.CreateTrusted(polygons, null);
    }

    /// <summary>孔洞树转区域集合（原版 PolyTreeToExPolygons）：每个节点为外轮廓，其直接子节点为孔，孔的子节点递归作新的外轮廓（深度优先，接在后面）。</summary>
    internal static PolygonSet FromTree(IReadOnlyList<C1.PolyNode> top)
    {
        var polygons = new List<Polygon>();
        foreach (C1.PolyNode n in top)
        {
            AddNode(n, polygons);
        }

        return polygons.Count == 0 ? PolygonSet.Empty : PolygonSet.CreateTrusted([.. polygons], null);
    }

    private static void AddNode(C1.PolyNode node, List<Polygon> polygons)
    {
        int at = polygons.Count;
        polygons.Add(null!);
        var holes = new Point2[node.ChildCount][];
        for (int i = 0; i < node.ChildCount; i++)
        {
            C1.PolyNode hole = node.Childs[i];
            holes[i] = ToRing(hole.Contour);
            foreach (C1.PolyNode inner in hole.Childs)
            {
                AddNode(inner, polygons);
            }
        }

        polygons[at] = Polygon.CreateTrusted(ToRing(node.Contour), holes);
    }

    private static Point2[] ToRing(List<C1.IntPoint> path)
    {
        var ring = new Point2[path.Count];
        for (int i = 0; i < ring.Length; i++)
        {
            ring[i] = new Point2(path[i].X, path[i].Y);
        }

        return ring;
    }

    private const double RoundingSlack = 1.0;

    private static int OwnerWithinRounding(
        List<(Point2[] Ring, double Area, BoundingBox2 Box)> outers, List<C1.IntPoint>?[] outerPaths, BoundingBox2 box, List<C1.IntPoint> hole)
    {
        int best = -1;
        for (int o = 0; o < outers.Count; o++)
        {
            BoundingBox2 ob = outers[o].Box;
            if (ob.Min.X - RoundingSlack > box.Min.X || ob.Min.Y - RoundingSlack > box.Min.Y || ob.Max.X + RoundingSlack < box.Max.X || ob.Max.Y + RoundingSlack < box.Max.Y
                || (best >= 0 && outers[o].Area >= outers[best].Area))
            {
                continue;
            }

            List<C1.IntPoint> outer = outerPaths[o] ??= ToPath(outers[o].Ring);
            bool inside = true;
            foreach (C1.IntPoint p in hole)
            {
                int r = C1.Clipper.PointInPolygon(p, outer);
                if (r == -1 || NearBoundary(p, outer))
                {
                    continue;
                }

                inside = r == 1;
                break;
            }

            if (inside)
            {
                best = o;
            }
        }

        return best;
    }

    private static bool NearBoundary(C1.IntPoint p, List<C1.IntPoint> ring)
    {
        double limit = RoundingSlack * RoundingSlack;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            if (SegmentDistanceSquared(p, ring[j], ring[i]) <= limit)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Contains(BoundingBox2 outer, BoundingBox2 inner) =>
        outer.Min.X <= inner.Min.X && outer.Min.Y <= inner.Min.Y && outer.Max.X >= inner.Max.X && outer.Max.Y >= inner.Max.Y;

    /// <summary>孔在外轮廓内：取孔上第一个不在外轮廓边界上的顶点判定；全部在边界上时视为在内。</summary>
    private static bool Inside(List<C1.IntPoint> hole, List<C1.IntPoint> outer)
    {
        foreach (C1.IntPoint p in hole)
        {
            int r = C1.Clipper.PointInPolygon(p, outer);
            if (r != -1)
            {
                return r == 1;
            }
        }

        return true;
    }
}
