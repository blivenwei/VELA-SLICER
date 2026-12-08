using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Slicing;

/// <summary>XY 孔 / 轮廓补偿与象脚的施加，照原版行为自写〔照 Lix PrintObjectSlice.cpp、_shrink_contour_holes；Layer::merged；ClipperUtils raw_offset〕。偏置一律
/// miter、斜接限 3。象脚函数照原版 ElephantFootCompensation。</summary>
public static partial class SlicingStages
{
    /// <summary>原版 `Layer::merged(SCALED_EPSILON)` 的外扩量（100 nm，不收回）。</summary>
    private const long MergeClosureNm = 100;

    /// <summary>一层（一个实例）全部区域补偿后的结果：<see cref="Final"/> 为 R′，<see cref="Xy"/> 为象脚之前的 R^xy。</summary>
    private readonly record struct XyOutcome(PolygonSet[] Final, PolygonSet[] Xy, int Protected, int Vanished)
    {
        /// <summary>按打印区域的补偿结果（墙组下标，成员，R′，R^xy）；只在 <c>CompensateByRegion</c> 的 perMember 模式给出。</summary>
        public (int Group, ComboRegion Member, PolygonSet Final, PolygonSet Xy)[]? Members { get; init; }

        /// <summary>多区域且有象脚时本层的原版 lslices（象脚之前的闭运算结果 <c>offset_ex(merged(eps), −eps)</c>）；其余为 null。</summary>
        public PolygonSet? Lslices { get; init; }
    }

    /// <summary>
    /// 按区域顺序给出的同一实例、同一层的区域 <paramref name="regions"/>，施加 XY 补偿（a、h）与（<paramref name="ef"/> 时）象脚 e。
    /// 一个区域：两遍补偿后象脚（原版单区域分支）。多个区域：向外按"合并外扩再与各区域求交、前面的区域优先"，向内与象脚按修剪集求交（原版多区域分支）。
    /// </summary>
    private static XyOutcome CompensateLayer(IRegionOffset offset, IRegionBoolean boolean, PolygonSet[] regions, long a, long h, bool ef, long e, double wMin, long closingNm, Point2 origin, bool[]? merge = null)
    {
        int n = regions.Length;
        var final = new PolygonSet[n];
        var xy = new PolygonSet[n];
        int vanished = 0;
        int protectedCount = 0;
        if (n == 1)
        {
            xy[0] = TwoPasses(offset, boolean, regions[0], a, h, ref vanished);
            final[0] = xy[0];
            if (ef)
            {
                (final[0], protectedCount) = ElephantFoot(xy[0], e, wMin, origin);
            }

            return new XyOutcome(final, xy, protectedCount, vanished);
        }

        // 向外（原版：max(a, h) > 0 时，合并外扩 100 nm 后做正向一遍，各区域外扩 max(a, h) 与之求交，减去前面的区域）。
        var grown = (PolygonSet[])regions.Clone();
        long gPlus = Math.Max(a, h);
        if (gPlus > 0)
        {
            int ignored = 0;
            PolygonSet mPlus = Pass(offset, boolean, Merged(offset, boolean, regions, MergeClosureNm, merge), Math.Max(0, a), Math.Max(0, h), ref ignored);
            var processed = new List<Point2[]>();
            for (int k = 0; k < n; k++)
            {
                PolygonSet r = regions[k].Count == 0 ? PolygonSet.Empty : offset.Offset(regions[k], gPlus, OffsetJoin.Miter3);
                r = r.Count == 0 || mPlus.Count == 0 ? PolygonSet.Empty : boolean.Combine(BooleanKind.Intersection, RingsOf(r), FillRule.NonZero, RingsOf(mPlus), FillRule.NonZero);
                if (k > 0 && processed.Count > 0 && r.Count > 0)
                {
                    r = boolean.Combine(BooleanKind.Difference, RingsOf(r), FillRule.NonZero, processed, FillRule.NonZero);
                }

                AddRings(processed, r);
                grown[k] = r;
            }
        }

        // 向内或象脚（原版：修剪集由 grown 合并求出；有象脚时先象脚、后负向一遍）。
        long gMinus = Math.Min(a, h);
        if (gMinus >= 0 && !ef)
        {
            return new XyOutcome(grown, grown, 0, 0);
        }

        PolygonSet merged = Merged(offset, boolean, grown, MergeClosureNm, merge);
        PolygonSet? lslices = null;
        PolygonSet? negative = gMinus < 0 ? Pass(offset, boolean, merged, Math.Min(0, a), Math.Min(0, h), ref vanished) : null;
        PolygonSet trimming;
        if (ef)
        {
            long eps = (long)Numerics.Rounding.HalfUp(3 * closingNm, 2); // 1.5 × slice_closing_radius
            PolygonSet closed = eps > 0 ? ClosingClipper1(grown, eps, merge) : Merged(offset, boolean, grown, 0, merge);
            lslices = closed; // 原版 lslices_elfoot_uncompensated：本层 lslices 取象脚之前的这一份
            (trimming, protectedCount) = ElephantFoot(closed, e, wMin, origin);
            if (gMinus < 0)
            {
                int ignored = 0;
                trimming = Pass(offset, boolean, trimming, Math.Min(0, a), Math.Min(0, h), ref ignored);
            }
        }
        else
        {
            trimming = negative!;
        }

        for (int k = 0; k < n; k++)
        {
            xy[k] = negative is null ? grown[k] : Intersect(boolean, grown[k], negative);
            final[k] = Intersect(boolean, grown[k], trimming);
        }

        return new XyOutcome(final, xy, protectedCount, vanished) { Lslices = lslices };
    }

    /// <summary>原版 <c>offset_ex(layer->merged(eps), −eps)</c>，照原版走 Clipper1：各区域按带孔多边形外扩 eps（miter 3）后拼接并求并，再逐块内缩 eps
    /// 并求并取孔洞树。偏置量为单精度，同原版 float。<paramref name="merge"/> 同 <see cref="Merged"/>。</summary>
    private static PolygonSet ClosingClipper1(PolygonSet[] regions, long eps, bool[]? merge)
    {
        float d = eps;
        var polygons = new List<List<C1.IntPoint>>();
        for (int k = 0; k < regions.Length; k++)
        {
            PolygonSet r = regions[k];
            if (r.Count == 0 || (merge is not null && !merge[k]))
            {
                continue;
            }

            (List<List<C1.IntPoint>> raw, int collected) = Clipper1Ops.OffsetExRaw(r, d, JoinKind.Miter, Clipper1Ops.DefaultMiterLimit, 0);
            polygons.AddRange(collected > 1 ? Clipper1Ops.Union(raw) : raw);
        }

        if (polygons.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet merged = Clipper1Ops.FromTree(Clipper1Ops.UnionTree(polygons).Childs);
        (List<List<C1.IntPoint>> shrunk, _) = Clipper1Ops.OffsetExRaw(merged, -d, JoinKind.Miter, Clipper1Ops.DefaultMiterLimit, 0);
        return shrunk.Count == 0 ? PolygonSet.Empty : Clipper1Ops.FromTree(Clipper1Ops.UnionTree(shrunk).Childs);
    }

    private static PolygonSet Intersect(IRegionBoolean boolean, PolygonSet a, PolygonSet b) =>
        a.Count == 0 || b.Count == 0 ? PolygonSet.Empty : boolean.Combine(BooleanKind.Intersection, RingsOf(a), FillRule.NonZero, RingsOf(b), FillRule.NonZero);

    /// <summary>原版正、负分两遍：先 (max(0, a), max(0, h))，再 (min(0, a), min(0, h))；为 0 的一遍跳过。</summary>
    private static PolygonSet TwoPasses(IRegionOffset offset, IRegionBoolean boolean, PolygonSet s, long a, long h, ref int vanished)
    {
        if (a > 0 || h > 0)
        {
            int ignored = 0;
            s = Pass(offset, boolean, s, Math.Max(0, a), Math.Max(0, h), ref ignored);
        }

        if (a < 0 || h < 0)
        {
            s = Pass(offset, boolean, s, Math.Min(0, a), Math.Min(0, h), ref vanished);
        }

        return s;
    }

    /// <summary>
    /// 原版 `_shrink_contour_holes`：逐块（外轮廓及其孔），外轮廓偏置 +<paramref name="dc"/>（为空则整块丢弃，计入 <paramref name="vanished"/>），
    /// 每个孔各自变大 <paramref name="dh"/>；块内 并(外轮廓) − 并(孔)，全部块再求并。
    /// </summary>
    private static PolygonSet Pass(IRegionOffset offset, IRegionBoolean boolean, PolygonSet s, long dc, long dh, ref int vanished)
    {
        if ((dc == 0 && dh == 0) || s.Count == 0)
        {
            return s;
        }

        var all = new List<Point2[]>();
        for (int p = 0; p < s.Count; p++)
        {
            Polygon poly = s[p];
            PolygonSet contour = Solid(poly.Outer);
            if (dc != 0)
            {
                contour = offset.Offset(contour, dc, OffsetJoin.Miter3);
                if (contour.Count == 0)
                {
                    vanished++;
                    continue;
                }
            }

            if (poly.HoleCount == 0)
            {
                AddRings(all, contour);
                continue;
            }

            var holes = new List<Point2[]>();
            for (int k = 0; k < poly.HoleCount; k++)
            {
                PolygonSet hole = Solid(poly.Hole(k));
                AddRings(holes, dh == 0 ? hole : offset.Offset(hole, dh, OffsetJoin.Miter3));
            }

            AddRings(all, holes.Count == 0 ? contour : boolean.Combine(BooleanKind.Difference, RingsOf(contour), FillRule.NonZero, holes, FillRule.NonZero));
        }

        return all.Count == 0 ? PolygonSet.Empty : boolean.Combine(BooleanKind.Union, all, FillRule.NonZero, [], FillRule.NonZero);
    }

    /// <summary>环围成的实体（孔环反向后作外轮廓）。</summary>
    private static PolygonSet Solid(ReadOnlySpan<Point2> ring)
    {
        Point2[] r = ring.ToArray();
        if (Predicates.SignedArea2(r) < 0)
        {
            Array.Reverse(r);
        }

        return PolygonSet.Create([(r, Array.Empty<Point2[]>())]);
    }

    /// <summary>
    /// 原版 `Layer::merged(d)`〔照 Lix Layer.cpp〕：各区域外扩 d（miter 3）后求并，不收回；d = 0 时原版先外扩 EPSILON 求并、再收回，整数坐标下与只求并相同，这里只求并。
    /// 原版只并入非空配置的区域（"减料体"不并入）：<paramref name="merge"/>[k] 为 false 的区域不并入（<see cref="ComboResult.EmptyVolume"/>）；为 null 时全部并入。
    /// </summary>
    private static PolygonSet Merged(IRegionOffset offset, IRegionBoolean boolean, PolygonSet[] regions, long d, bool[]? merge)
    {
        var all = new List<Point2[]>();
        for (int k = 0; k < regions.Length; k++)
        {
            PolygonSet r = regions[k];
            if (r.Count > 0 && (merge is null || merge[k]))
            {
                AddRings(all, d == 0 ? r : offset.Offset(r, d, OffsetJoin.Miter3));
            }
        }

        return all.Count == 0 ? PolygonSet.Empty : boolean.Combine(BooleanKind.Union, all, FillRule.NonZero, [], FillRule.NonZero);
    }
}
