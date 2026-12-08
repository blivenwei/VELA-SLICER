using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary><c>top_surface_expansion_direction</c> 的取值〔照 Lix PrintConfig.hpp〕。</summary>
public enum TopExpansionDirection : byte
{
    /// <summary>向内（孔与缺口）和向外都扩。</summary>
    InwardAndOutward = 0,

    /// <summary>只扩进顶面自身外轮廓以内（孔与缺口）。</summary>
    Inward = 1,

    /// <summary>只扩出顶面外轮廓。</summary>
    Outward = 2,
}

/// <summary>
/// 顶面扩展〔照 Lix PrintObject.cpp detect_surfaces_type 末段〕：
/// 本区域本层的顶面 T 逐岛向外扩 d，限在"岛 ⊖ 墙带 ⊖ margin"以内，与 T 合并后减去本区域底面。只增加顶面面积，不跨岛。
/// 原版只读理解，代码按我方结构自写。
/// </summary>
internal static class TopSurfaceExpansion
{
    /// <summary>原版扩张用 Clipper2 <c>ClipperOffset</c> 的缺省斜接限 2〔照 Lix Clipper2Utils.cpp〕。</summary>
    private const double ExpandMiterLimit = 2.0;

    /// <summary>本区域扩展生效（扩展量 &gt; 0、有顶壳层、顶面密度 &gt; 0）。</summary>
    public static bool Enabled(in InfillParameters p) => p.TopExpansionNm > 0 && p.TopShellLayers > 0 && p.TopDensityPercent > 0;

    /// <summary>
    /// 扩展后的顶面：<paramref name="xy"/> 为本区域本层的截面（R^xy），<paramref name="top"/>、<paramref name="bottom"/> 为本区域本层的顶面与底面（未外扩 0.05·s）。
    /// 不生效或没有顶面时原样返回 <paramref name="top"/>。
    /// </summary>
    public static PolygonSet Apply(InfillGeometry geo, PolygonSet xy, PolygonSet top, PolygonSet bottom, in InfillParameters p)
    {
        if (!Enabled(p) || top.Count == 0 || xy.Count == 0)
        {
            return top;
        }

        // 墙带 = w_ext + s_in·(N − 1)；顶面单墙时 N 取 min(N, 1)。原版按墙数配置算，不看实际出了几圈。
        int loops = p.OnlyOneWallTop ? Math.Min(p.WallLoops, 1) : p.WallLoops;
        long band = loops <= 0 ? 0 : p.OuterWallWidthNm + (InfillSpacing.LineSpacingNm(p.InnerWallWidthNm, p.LayerHeightNm) * (loops - 1));
        long minTop = p.TopWidthNm;
        var expandOptions = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = ExpandMiterLimit, Region = geo.Options };
        var grown = new List<PolygonSet>();
        for (int q = 0; q < xy.Count; q++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            PolygonSet island = InfillGeometry.Island(xy, q);
            PolygonSet infillRegion = band > 0 ? geo.OffsetMiter(island, -band) : island;
            PolygonSet islandTop = geo.Inter(top, infillRegion);
            if (islandTop.Count == 0 || geo.OffsetMiter(geo.OffsetMiter(islandTop, -minTop), minTop).Count == 0)
            {
                continue; // 本岛没有实际的顶面填充：不向它扩
            }

            // 扩张量超过岛的包围盒对角线时与取对角线等价（结果都限在岛内），按对角线取，免得坐标越出允许域。
            BoundingBox2 box = InfillGeometry.Box(island);
            long diag = (long)Math.Ceiling(Math.Sqrt(((double)(box.Max.X - box.Min.X) * (box.Max.X - box.Min.X)) + ((double)(box.Max.Y - box.Min.Y) * (box.Max.Y - box.Min.Y)))) + 1;
            long d = Math.Min(p.TopExpansionNm, diag);
            PolygonSet expanded = RegionOps.Offset(RingInput.FromSet(islandTop), d, expandOptions);
            if (p.TopExpansionDirection != TopExpansionDirection.InwardAndOutward)
            {
                // 顶面自身的外轮廓（孔填上）：向内 = 扩张 ∩ 外轮廓；向外 = 扩张 − (外轮廓 − 顶面)。
                var contours = new List<Point2[]>(islandTop.Count);
                for (int j = 0; j < islandTop.Count; j++)
                {
                    contours.Add(islandTop[j].Outer.ToArray());
                }

                PolygonSet outline = geo.UnionRings(contours);
                expanded = p.TopExpansionDirection == TopExpansionDirection.Inward
                    ? geo.Inter(expanded, outline)
                    : geo.Diff(expanded, geo.Diff(outline, islandTop));
            }

            PolygonSet allowed = p.TopExpansionMarginNm > 0 ? geo.OffsetMiter(infillRegion, -p.TopExpansionMarginNm) : infillRegion;
            grown.Add(geo.Inter(expanded, allowed));
        }

        if (grown.Count == 0)
        {
            return top;
        }

        grown.Add(top);
        return geo.Diff(geo.Union(grown), bottom);
    }
}
