using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Support;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Slicing;

/// <summary>表面浮雕混色区域夺取〔照 Lix PrintObjectSlice.cpp apply_surface_emboss_mixed_region_override：涂色、区域级分量偏置之后，互锁梁之前〕。</summary>
public static partial class SlicingStages
{
    /// <summary>夺取的一个区域：截面、外墙耗材（配置的，虚拟号未解析）、带 use_surface 零件时最先出现的那个零件的投影深度（mm，否则为 null）、壳厚参数。</summary>
    internal readonly record struct EmbossRegion(PolygonSet Region, FilamentId OuterWall, double? DepthMm, RegionParameters Parameters, double LayerHeightMm, bool FirstLayer);

    /// <summary>物体 <paramref name="obj"/> 进入夺取时，属于该区域（<paramref name="member"/>，按零件到区域的映射，与本层有无截面无关）的 use_surface
    /// 零件中按零件次序最先出现的那个的深度与其在浮雕零件表中的序号；没有时为 null。</summary>
    private static (double DepthMm, int Order)? EmbossDepthOf(SliceSettings s, ObjectIndex obj, Func<int, bool> member)
    {
        if (s.Mixed?.SurfaceEmboss is not { } map || !map.TryGetValue(obj.Value, out (int Part, double DepthMm)[]? emboss))
        {
            return null;
        }

        for (int k = 0; k < emboss.Length; k++)
        {
            if (member(emboss[k].Part))
            {
                return (emboss[k].DepthMm, k);
            }
        }

        return null;
    }

    private static bool EmbossObject(SliceSettings s, ObjectIndex obj) => s.Mixed?.SurfaceEmboss is { } map && map.ContainsKey(obj.Value);

    /// <summary>按区域表求夺取：<paramref name="build"/> 给出第 k 个区域（截面、外墙耗材、零件是否属于该区域、参数），浮雕区域按浮雕零件序号（再按 k）排序后交 <see
    /// cref="EmbossSteal"/>。没有夺取时为 null。</summary>
    private static PolygonSet[]? EmbossTable(SliceSettings s, ObjectIndex obj, int count, double layerHeightMm, bool firstLayer,
        Func<int, (PolygonSet Region, FilamentId OuterWall, Func<int, bool> Member, Func<RegionParameters> Parameters)> build)
    {
        var regions = new EmbossRegion[count];
        var order = new List<(int Order, int K)>();
        for (int k = 0; k < count; k++)
        {
            (PolygonSet region, FilamentId outer, Func<int, bool> member, Func<RegionParameters> parameters) = build(k);
            (double DepthMm, int Order)? depth = region.Count == 0 ? null : EmbossDepthOf(s, obj, member);
            bool emboss = depth is not null && s.Mixed!.IsVirtual(outer);
            regions[k] = new EmbossRegion(region, outer, depth?.DepthMm, emboss ? parameters() : DefaultEmbossParameters, layerHeightMm, firstLayer);
            if (emboss)
            {
                order.Add((depth!.Value.Order, k));
            }
        }

        if (order.Count == 0)
        {
            return null;
        }

        StableSort.Sort(order, Comparer<(int Order, int K)>.Create((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.K.CompareTo(b.K)));
        return EmbossSteal(s, regions, order.ConvertAll(o => o.K));
    }

    /// <summary>壳厚参数：外墙线宽按外墙耗材的头、内墙线宽按内墙耗材的头（原版 <c>PrintRegion::flow</c> 按该用途的耗材取喷嘴）；<paramref name="at"/> 给出按某头读的区域参数。</summary>
    private static RegionParameters EmbossParameters(SliceSettings s, Func<int, RegionParameters> at, FilamentId outerWall, FilamentId innerWall)
    {
        int outerHead = s.Filaments.ToolOf(s.PlanFilament(outerWall)).Value;
        int innerHead = s.Filaments.ToolOf(s.PlanFilament(innerWall)).Value;
        RegionParameters po = at(outerHead);
        if (innerHead == outerHead)
        {
            return po;
        }

        RegionParameters pi = at(innerHead);
        return po with { InnerWallWidthNm = pi.InnerWallWidthNm, FirstLayerInnerWidthNm = pi.FirstLayerInnerWidthNm };
    }

    private static readonly RegionParameters DefaultEmbossParameters = new() { ElephantFootNm = 0, ElephantFootLayers = 1, XyContourNm = 0, XyHoleNm = 0 };

    /// <summary>壳厚减深度的外扩量（nm，float）：外墙 flow 宽 / 2 + 外墙 spacing / 2 + (wall_loops − 1) × 内墙 spacing，各取整到 coord_t；深度 ≤ ε、wall_loops ≤ 0
    /// 或结果 ≤ ε 时为 0。flow 照原版用 float 宽高，spacing = 宽 − 高 × (1 − π/4)。</summary>
    internal static float EmbossShellDelta(in EmbossRegion r)
    {
        if (r.DepthMm is not double depthD)
        {
            return 0f;
        }

        float depth = Math.Max(0f, (float)depthD);
        if (depth <= MixEpsilon || r.Parameters.WallLoops <= 0)
        {
            return 0f;
        }

        float h = (float)r.LayerHeightMm;
        float extW = (float)((r.FirstLayer ? r.Parameters.FirstLayerOuterWidthNm : r.Parameters.OuterWallWidthNm) / 1e6);
        float perW = (float)((r.FirstLayer ? r.Parameters.FirstLayerInnerWidthNm : r.Parameters.InnerWallWidthNm) / 1e6);
        static float Spacing(float w, float h) => w - h * (float)(1.0 - 0.25 * Math.PI);
        static long Scaled(float mm) => (long)(mm / 1e-6);
        long shell = Scaled(extW) / 2 + Scaled(Spacing(extW, h)) / 2 + Math.Max(0, r.Parameters.WallLoops - 1) * Scaled(Spacing(perW, h));
        float shellMm = (float)(shell * 1e-6);
        float delta = Math.Max(0f, shellMm - depth);
        return delta <= MixEpsilon ? 0f : ScaledMm(delta);
    }

    /// <summary>一层的夺取：按 <paramref name="order"/> 逐个处理外墙耗材为虚拟号的浮雕区域：掩码 = 区域截面（外扩量 &gt; ε 时外扩并与本层全部区域之并相交）；外墙耗材不同的其他区域与掩码之交并入浮雕区域，余下的做
    /// 5ε 开运算；有夺取时浮雕区域多块则做 10ε 闭运算。没有任何夺取时返回 null。</summary>
    internal static PolygonSet[]? EmbossSteal(SliceSettings s, IReadOnlyList<EmbossRegion> regions, IReadOnlyList<int> order)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(order);
        if (s.Mixed is not { } mixed)
        {
            return null;
        }

        var slices = new PolygonSet[regions.Count];
        for (int k = 0; k < slices.Length; k++)
        {
            slices[k] = regions[k].Region;
        }

        PolygonSet? layerMasks = null;
        bool any = false;
        float open = ScaledMm(5 * MixEpsilon), close = ScaledMm(10 * MixEpsilon);
        foreach (int e in order)
        {
            EmbossRegion er = regions[e];
            if (!mixed.IsVirtual(er.OuterWall) || slices[e].Count == 0)
            {
                continue;
            }

            PolygonSet mask = slices[e];
            float delta = EmbossShellDelta(er with { Region = slices[e] });
            if (delta > (float)MixEpsilon)
            {
                mask = ClassicGeo.OffsetEx(mask, delta);
                if (mask.Count == 0)
                {
                    continue;
                }

                layerMasks ??= ClassicGeo.UnionEx(slices);
                if (layerMasks.Count > 0)
                {
                    mask = ClassicGeo.IntersectEx(mask, layerMasks);
                }

                if (mask.Count == 0)
                {
                    continue;
                }
            }

            var emboss = new List<Polygon>();
            Append(emboss, slices[e]);
            bool changed = false;
            for (int t = 0; t < slices.Length; t++)
            {
                if (t == e || slices[t].Count == 0 || regions[t].OuterWall == er.OuterWall)
                {
                    continue;
                }

                PolygonSet stolen = ClassicGeo.IntersectEx(slices[t], mask);
                if (stolen.Count == 0)
                {
                    continue;
                }

                Append(emboss, stolen);
                changed = true;
                PolygonSet remaining = ClassicGeo.DifferenceEx(slices[t], mask);
                slices[t] = remaining.Count == 0 ? remaining : ClassicGeo.Offset2Ex(remaining, -open, open);
            }

            if (changed)
            {
                PolygonSet merged = PolygonSet.Create(emboss);
                slices[e] = emboss.Count > 1 ? ClassicGeo.Offset2Ex(merged, close, -close) : merged;
                any = true;
            }
        }

        return any ? slices : null;
    }
}
