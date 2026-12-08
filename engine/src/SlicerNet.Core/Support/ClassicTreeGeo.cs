using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Support;

/// <summary>
/// 经典树的区域运算：一律走 Clipper1、照原版 ClipperUtils 的 ExPolygons 口径：
/// <c>*_ex</c> 先求路径表、非空时再求并一次取孔洞树（深度优先出块）；<c>offset_ex(ExPolygons)</c> 为逐块偏置（外轮廓 δ、孔 −δ）后整体求并取孔洞树；
/// <c>offset(ExPolygons)</c> 为逐块偏置、多块且 δ &gt; 0 时求并的路径表；偏置量为 float。
/// 与 <see cref="SupportGeo"/> 的 Clipper1 通道不同（后者为有机树对应的 Polygons 口径），两者不混用。
/// </summary>
internal static class ClassicGeo
{
    private const long ScaledEpsilon = 100;

    /// <summary><c>union_ex</c>：各组的环依次作主体。</summary>
    public static PolygonSet UnionEx(params PolygonSet[] sets)
    {
        var paths = new List<List<C1.IntPoint>>();
        foreach (PolygonSet s in sets)
        {
            paths.AddRange(Clipper1Ops.ToPaths(s));
        }

        return Tree(C1.ClipType.ctUnion, paths, []);
    }

    /// <summary><c>union_ex(Polygons)</c>。</summary>
    public static PolygonSet UnionRingsEx(List<Point2[]> rings) => Tree(C1.ClipType.ctUnion, Paths(rings), []);

    /// <summary>原版 simplify_polygons 再 union_ex：Clipper1 并、NonZero、StrictlySimple；严格简单保证输出环不自接触（共点的细刺被拆开、零宽部分消去）。</summary>
    public static PolygonSet SimplifyPolygonsUnionEx(List<Point2[]> rings)
    {
        if (rings.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var c = new C1.Clipper { StrictlySimple = true };
        c.AddPaths(Paths(rings), C1.PolyType.ptSubject, true);
        var simple = new List<List<C1.IntPoint>>();
        c.Execute(C1.ClipType.ctUnion, simple, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        return Tree(C1.ClipType.ctUnion, simple, []);
    }

    public static PolygonSet IntersectEx(PolygonSet a, PolygonSet b) => Tree(C1.ClipType.ctIntersection, Clipper1Ops.ToPaths(a), Clipper1Ops.ToPaths(b));

    public static PolygonSet IntersectEx(PolygonSet a, List<Point2[]> b) => Tree(C1.ClipType.ctIntersection, Clipper1Ops.ToPaths(a), Paths(b));

    public static PolygonSet DifferenceEx(PolygonSet a, PolygonSet b) => Tree(C1.ClipType.ctDifference, Clipper1Ops.ToPaths(a), Clipper1Ops.ToPaths(b));

    public static PolygonSet DifferenceEx(PolygonSet a, List<Point2[]> b) => Tree(C1.ClipType.ctDifference, Clipper1Ops.ToPaths(a), Paths(b));

    /// <summary><c>diff_ex(…, ApplySafetyOffset::Yes)</c>：裁剪体各环先按 ClipperSafetyOffset（10）miter 原始外扩再求差。</summary>
    public static PolygonSet DifferenceSafeEx(PolygonSet a, PolygonSet b)
    {
        List<List<C1.IntPoint>> subject = Clipper1Ops.ToPaths(a);
        if (subject.Count == 0)
        {
            return PolygonSet.Empty;
        }

        C1.PolyTree? tree = Clipper1Ops.BooleanTree(C1.ClipType.ctDifference, subject, Clipper1Ops.ToPaths(b), safety: true);
        return tree is null ? PolygonSet.Empty : Clipper1Ops.FromTree(tree.Childs);
    }

    public static PolygonSet DifferenceClippedEx(PolygonSet a, PolygonSet b) => DifferenceEx(a, a.Count == 0 ? b : SupportGeo.Trim(b, a, ScaledEpsilon));

    public static PolygonSet OffsetEx(PolygonSet a, float delta, JoinKind join = JoinKind.Miter, double limit = 3.0)
    {
        if (a.Count == 0)
        {
            return a;
        }

        (List<List<C1.IntPoint>> output, int _) = Clipper1Ops.OffsetExRaw(a, delta, join, limit, limit);
        return output.Count == 0 ? PolygonSet.Empty : Clipper1Ops.FromTree(Clipper1Ops.UnionTree(output).Childs);
    }

    public static PolygonSet OffsetPolys(PolygonSet a, float delta, JoinKind join, double limit) =>
        a.Count == 0 ? a : Clipper1Ops.OffsetEx(a, delta, join, limit, limit);

    public static PolygonSet Offset2Ex(PolygonSet a, float d1, float d2, JoinKind join = JoinKind.Miter, double limit = 3.0)
    {
        if (a.Count == 0)
        {
            return a;
        }

        (List<List<C1.IntPoint>> raw, int collected) = Clipper1Ops.OffsetExRaw(a, d1, join, limit, limit);
        List<List<C1.IntPoint>> first = collected > 1 && d1 > 0 ? Clipper1Ops.Union(raw) : raw;
        C1.JoinType jt = Clipper1Ops.Join(join);
        return d2 > 0
            ? Clipper1Ops.FromTree(Clipper1Ops.ExpandTree(first, d2, jt, limit).Childs)
            : Clipper1Ops.FromTree(Clipper1Ops.ShrinkTree(first, -d2, jt, limit));
    }

    /// <summary>
    /// 经典树的 <c>safe_offset_inc</c>〔Lix SupportCommon.hpp〕：先 <c>union_ex</c>；障碍按初始区域包围盒外扩"总量 + 100 nm"预裁一次；
    /// 分步 <c>offset_ex</c>（圆角，弧容差 0.01 mm）后 <c>diff_ex</c>，每 10 步中第 8 步按 0.015 mm <c>expolygons_simplify</c>；剩余量 &gt; 100 nm 一步外扩；
    /// 再简化一次，要最后求差则 <c>diff_ex</c>，最后 <c>union_ex</c>。（有机树的同名函数为 Polygons 口径，另见 <see cref="TreeGeometry.SafeOffsetInc"/>。）
    /// </summary>
    public static PolygonSet SafeOffsetInc(PolygonSet me, long distance, PolygonSet collision, long safeStep, long lastStepWithoutCheck, int minSteps, CancellationToken ct)
    {
        const double ArcTolerance = 0.01 / 0.000001;
        const long SimplifyNm = 15_000;
        bool finalDifference = lastStepWithoutCheck == 0;
        PolygonSet ret = UnionEx(me);
        PolygonSet? trimmed = null;
        PolygonSet Trimmed()
        {
            if (trimmed is null && collision.Count > 0)
            {
                trimmed = ret.Count == 0 ? collision : SupportGeo.Trim(collision, ret, Math.Max(0, distance) + ScaledEpsilon);
            }

            return trimmed ?? PolygonSet.Empty;
        }

        if (distance == 0 || safeStep < 0 || lastStepWithoutCheck < 0)
        {
            return finalDifference ? DifferenceEx(ret, Trimmed()) : UnionEx(ret);
        }

        long step = safeStep;
        int steps = distance > lastStepWithoutCheck ? (int)((distance - lastStepWithoutCheck) / step) : 0;
        if (distance - (steps * step) > lastStepWithoutCheck)
        {
            if ((steps + 1) * step <= distance)
            {
                steps++;
            }
            else
            {
                finalDifference = true;
            }
        }

        int extra = distance < lastStepWithoutCheck || distance % step != 0 ? 1 : 0;
        if (steps + extra < minSteps && minSteps > 1)
        {
            step = distance / minSteps;
            if (step >= safeStep)
            {
                step = safeStep;
                steps = minSteps;
            }
            else
            {
                steps = (int)(distance / step);
            }
        }

        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            ret = DifferenceEx(OffsetEx(ret, step, JoinKind.Round, ArcTolerance), Trimmed());
            if (i % 10 == 7)
            {
                ret = SimplifyEach(ret, SimplifyNm, ct);
            }
        }

        float last = distance - (steps * step);
        if (last > ScaledEpsilon)
        {
            ret = OffsetEx(ret, distance - (steps * step), JoinKind.Round, ArcTolerance);
        }

        ret = SimplifyEach(ret, SimplifyNm, ct);
        if (finalDifference)
        {
            ret = DifferenceEx(ret, Trimmed());
        }

        return UnionEx(ret);
    }

    /// <summary>
    /// <c>expolygons_simplify</c>：逐块 <c>ExPolygon::simplify</c>——外轮廓与各孔各自首点接到末尾做 Douglas–Peucker、去掉末尾重复点（起点不变），
    /// 全部环一次严格简单求并（路径表），再 <c>union_ex</c>；各块结果拼接。Douglas–Peucker 的结果随起点变。
    /// <paramref name="clipperHoleStart"/> 为真时孔环先按原版 Clipper1 输出首点（<see cref="Walls.WallGenerator.ClipperFirst"/>）重排：
    /// 原版 lslices 的孔环首点即此点，本库切片集合的孔环首点与之差一个顶点；外环本库首点已与原版相同（底边有同 y 顶点时 ClipperFirst 不适用），不动。
    /// </summary>
    public static PolygonSet SimplifyEach(PolygonSet set, double tol, CancellationToken ct, bool clipperHoleStart = false)
    {
        if (set.Count == 0)
        {
            return set;
        }

        var parts = new List<Polygon>();
        for (int i = 0; i < set.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rings = new List<List<C1.IntPoint>>();
            bool outer = true;
            foreach (Point2[] ring in set[i].Rings())
            {
                List<C1.IntPoint> closed = Clipper1Ops.ToPath(clipperHoleStart && !outer ? ClipperStartRing(ring) : ring);
                outer = false;
                closed.Add(closed[0]);
                List<C1.IntPoint> s = Clipper1Ops.DouglasPeucker(closed, tol);
                s.RemoveAt(s.Count - 1);
                rings.Add(s);
            }

            List<List<C1.IntPoint>> simple;
            if (NativeClipper1.Enabled)
            {
                simple = NativeClipper1.Execute(C1.ClipType.ctUnion, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero, true, false, rings, null);
            }
            else
            {
                var c = new C1.Clipper { StrictlySimple = true };
                c.AddPaths(rings, C1.PolyType.ptSubject, true);
                simple = [];
                c.Execute(C1.ClipType.ctUnion, simple, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
            }

            PolygonSet one = Tree(C1.ClipType.ctUnion, simple, []);
            for (int k = 0; k < one.Count; k++)
            {
                parts.Add(one[k]);
            }
        }

        return PolygonSet.Create(parts);
    }

    private static Point2[] ClipperStartRing(Point2[] ring)
    {
        int start = Walls.WallGenerator.ClipperFirst(ring);
        var r = new Point2[ring.Length];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = ring[(start + i) % ring.Length];
        }

        return r;
    }

    private static PolygonSet Tree(C1.ClipType op, List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>> clip)
    {
        if (subject.Count == 0)
        {
            return PolygonSet.Empty;
        }

        C1.PolyTree? tree = Clipper1Ops.BooleanTree(op, subject, clip);
        return tree is null ? PolygonSet.Empty : Clipper1Ops.FromTree(tree.Childs);
    }

    private static List<List<C1.IntPoint>> Paths(List<Point2[]> rings)
    {
        var r = new List<List<C1.IntPoint>>(rings.Count);
        foreach (Point2[] ring in rings)
        {
            r.Add(Clipper1Ops.ToPath(ring));
        }

        return r;
    }

    public static double RingArea(ReadOnlySpan<Point2> r)
    {
        double a = 0;
        if (r.Length >= 3)
        {
            Point2 p1 = r[^1];
            foreach (Point2 p2 in r)
            {
                a += ((double)p1.X * p2.Y) - ((double)p1.Y * p2.X);
                p1 = p2;
            }
        }

        return 0.5 * a;
    }

    public static Point2 RingCentroid(ReadOnlySpan<Point2> r)
    {
        double sum = 0, cx = 0, cy = 0;
        if (r.Length >= 3)
        {
            Point2 p1 = r[^1];
            foreach (Point2 p2 in r)
            {
                double a = ((double)p1.X * p2.Y) - ((double)p1.Y * p2.X);
                sum += a;
                cx += ((double)p1.X + p2.X) * a;
                cy += ((double)p1.Y + p2.Y) * a;
                p1 = p2;
            }
        }

        return new Point2(ClassicTreeGrowth.Round(cx / (3.0 * sum)), ClassicTreeGrowth.Round(cy / (3.0 * sum)));
    }

    public static (double X, double Y) RingSecondMoment(ReadOnlySpan<Point2> ring)
    {
        Point2[] r = ring.ToArray();
        if (!C1.Clipper.Orientation(Clipper1Ops.ToPath(r)))
        {
            Array.Reverse(r);
        }

        double sx = 0, sy = 0;
        if (r.Length >= 3)
        {
            Point2 p1 = r[^1];
            foreach (Point2 p2 in r)
            {
                double x1 = p1.X, y1 = p1.Y, x2 = p2.X, y2 = p2.Y;
                double a = (x1 * y2) - (y1 * x2);
                sx += ((y1 * y1) + (y1 * y2) + (y2 * y2)) * a / 12;
                sy += ((x1 * x1) + (x1 * x2) + (x2 * x2)) * a / 12;
                p1 = p2;
            }
        }

        return (sx, sy);
    }

    /// <summary>一块（外环与孔）对形心的二阶矩（nm⁴，原版 compSecondMoment(ExPolygon)）：外环与各孔的有向面积、形心（四舍五入）与二阶矩，孔扣除，再移到总形心。外环不足 3 点时为 (0, 0)（原版返回
    /// false、调用方的初值）。</summary>
    public static (double X, double Y) SecondMoment(Polygon p)
    {
        if (p.Outer.Length < 3)
        {
            return (0, 0);
        }

        double area = RingArea(p.Outer);
        Point2 c0 = RingCentroid(p.Outer);
        double cx = c0.X * area, cy = c0.Y * area;
        (double smx, double smy) = RingSecondMoment(p.Outer);
        for (int i = 0; i < p.HoleCount; i++)
        {
            ReadOnlySpan<Point2> h = p.Hole(i);
            double a = RingArea(h);
            area += a;
            Point2 hc = RingCentroid(h);
            cx += hc.X * a;
            cy += hc.Y * a;
            (double hx, double hy) = RingSecondMoment(h);
            smx -= hx;
            smy -= hy;
        }

        cx /= area;
        cy /= area;
        return (smx - (cy * cy * area), smy - (cx * cx * area));
    }
}
