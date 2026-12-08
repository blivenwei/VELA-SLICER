using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 外部桥接之后的顶面扩张与小稀疏转实心〔照 Lix LayerRegion.cpp process_external_surfaces：桥之后顶面经 expand_merge_surfaces 扩入内部实心与稀疏；
/// 再把面积不超过 <c>minimum_sparse_infill_area</c> 的稀疏连通块并入内部实心〕。
/// 底面的同一步只在"底面完全支撑"时做（<see cref="ExpandBottom"/>）：其余情形原版在首层以上没有 stBottom（悬空底面全为桥），
/// 首层整层为底面、没有可扩入的区。
/// </summary>
internal static class SurfaceExpansion
{
    /// <summary>对本区域按 <paramref name="fillArea"/> 求出的角色（已扣除外部桥接面）做顶面扩张与小稀疏转实心，返回改后的角色。</summary>
    internal static RolePartition Apply(InfillGeometry geo, RolePartition roles, PolygonSet fillArea, in InfillParameters p)
    {
        if (fillArea.Count == 0)
        {
            return roles;
        }

        roles = ExpandTop(geo, roles, fillArea, p);
        return SmallSparse(geo, roles, fillArea, p);
    }

    /// <summary>
    /// 额外实心层〔照 Lix PrintObject.cpp discover_horizontal_shells 开头，在外部面处理之前〕：
    /// 本层命中 <c>extra_solid_infills</c> 时，本区域稀疏整层并入内部实心。
    /// </summary>
    internal static RolePartition ExtraSolid(InfillGeometry geo, RolePartition roles, PolygonSet fillArea, in InfillParameters p)
    {
        if (!ExtraSolidLayers.Matches(p.ExtraSolidPattern, p.LayerIndex))
        {
            return roles;
        }

        PolygonSet moved = geo.Inter(roles.Sparse, fillArea);
        return moved.Count == 0 ? roles : roles with { Solid = geo.Union([roles.Solid, moved]), Sparse = geo.Diff(roles.Sparse, moved) };
    }

    /// <summary>
    /// 顶面扩张〔expand_merge_surfaces(stTop)〕：各顶面块对内部实心（上限 √2·W_sh）、稀疏（上限 s_in）两个扩张区的每个连通块做波前扩张，
    /// 与顶面合并后做闭运算；两个扩张区与底面、外部桥接面扣除扩张结果（原版只扣除有扩张的区）。
    /// </summary>
    private static RolePartition ExpandTop(InfillGeometry geo, RolePartition roles, PolygonSet fillArea, in InfillParameters p)
    {
        PolygonSet top = geo.Inter(roles.Top, fillArea);
        return top.Count == 0 ? roles : Expand(geo, roles, top, fillArea, p, bottom: false);
    }

    /// <summary>
    /// 底面扩张〔照 Lix LayerRegion.cpp expand_merge_surfaces(stBottom)，在桥之后、顶面之前〕：
    /// 底面完全支撑时首层以上的悬空底面 <paramref name="bottoms"/>（已做开运算）记底面不记桥，同顶面一样扩入内部实心与稀疏两个扩张区、闭运算后并入底面。
    /// </summary>
    internal static RolePartition ExpandBottom(InfillGeometry geo, RolePartition roles, PolygonSet bottoms, PolygonSet fillArea, in InfillParameters p) =>
        Expand(geo, roles, bottoms, fillArea, p, bottom: true);

    private static RolePartition Expand(InfillGeometry geo, RolePartition roles, PolygonSet sources, PolygonSet fillArea, in InfillParameters p, bool bottom)
    {

        (long eSolid, long eMin, long closing) = ExternalBridge.Expansions(p);
        var zones = new (PolygonSet Area, long Expansion)[]
        {
            (geo.Inter(geo.Union([roles.Solid, roles.Bridge]), fillArea), eSolid),
            (geo.Inter(roles.Sparse, fillArea), eMin),
        };

        var acc = new List<PolygonSet> { sources };
        foreach ((PolygonSet zone, long expansion) in zones)
        {
            for (int c = 0; c < zone.Count; c++)
            {
                PolygonSet comp = PolygonSet.Create([zone[c]]);
                for (int t = 0; t < sources.Count; t++)
                {
                    if (ExternalBridge.Wave(geo, PolygonSet.Create([sources[t]]), comp, expansion) is { Count: > 0 } wave)
                    {
                        acc.Add(wave);
                    }
                }
            }
        }

        // 没有波前也照样闭运算：原版 expand_merge_surfaces 对非空的源恒做 closing_ex，缺省 miter、斜接限 3。
        PolygonSet merged = geo.Union(acc);
        PolygonSet expanded = closing > 0 ? geo.OffsetMiter(geo.OffsetMiter(merged, closing), -closing) : merged;
        var keep = new List<PolygonSet> { bottom ? roles.Top : roles.Bottom };
        foreach (ExternalBridge.Surface s in roles.ExternalBridges)
        {
            keep.Add(s.Area);
        }

        // 闭运算可能伸进底面（底面扩张时为顶面）或桥接面：从扩张结果中扣除，保持角色两两不相交。
        PolygonSet kept = geo.Union(keep);
        expanded = geo.Diff(expanded, kept);

        // 新的顶面（底面扩张时为底面）就是这个闭运算结果，不再按填充区裁、也不与原面并〔照 Lix LayerRegion.cpp closing_ex(expanded, closing_radius)〕：
        // 源面已裁到填充区、含在结果里；闭运算补进填充区之外的部分（如两块填充区之间的窄缝）照原版留作本面。出线时直接用（见 RolePartition.TopClosed）。
        roles = roles with
        {
            Bridge = geo.Diff(roles.Bridge, expanded),
            Solid = geo.Diff(roles.Solid, expanded),
            Sparse = geo.Diff(roles.Sparse, expanded),
        };
        return bottom ? roles with { Bottom = expanded, BottomClosed = true } : roles with { Top = expanded, TopClosed = true };
    }

    /// <summary>
    /// 小稀疏转实心〔照 Lix LayerRegion.cpp〕：0 &lt; 稀疏密度时，本区域稀疏的每个连通块（带孔）面积 ≤ A_min 即并入内部实心。
    /// 螺旋花瓶模式在 P2 拒绝，不到这里。
    /// </summary>
    private static RolePartition SmallSparse(InfillGeometry geo, RolePartition roles, PolygonSet fillArea, in InfillParameters p)
    {
        if (!(p.DensityPercent > 0) || p.MinSparseAreaTwiceNm2 < 0)
        {
            return roles;
        }

        PolygonSet sparse = geo.Inter(roles.Sparse, fillArea);
        var small = new List<PolygonSet>();
        for (int c = 0; c < sparse.Count; c++)
        {
            PolygonSet comp = PolygonSet.Create([sparse[c]]);
            if (Exact.Area2(comp) <= p.MinSparseAreaTwiceNm2)
            {
                small.Add(comp);
            }
        }

        if (small.Count == 0)
        {
            return roles;
        }

        PolygonSet moved = geo.Union(small);
        return roles with
        {
            Solid = geo.Union([roles.Solid, moved]),
            Sparse = geo.Diff(roles.Sparse, moved),
            SmallSparseComponents = roles.SmallSparseComponents + small.Count,
        };
    }
}
