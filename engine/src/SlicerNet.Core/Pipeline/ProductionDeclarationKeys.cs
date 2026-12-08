using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Pipeline;

internal sealed record ProductionDeclarationKeys(IReadOnlySet<string> Region, IReadOnlySet<string> Walls, IReadOnlySet<string> RegionClassA)
{
    /// <summary>写出器按区域取的速度键〔Lix GCode.cpp〕。<c>small_perimeter_speed</c> 只在 <c>small_perimeter_threshold</c> &gt; 0 时起作用，阈值由 P2 判
    /// <c>SMALL_PERIMETER</c>，所以逐区域不同也无作用。</summary>
    internal static readonly string[] RegionSpeedKeys =
    [
        "outer_wall_speed", "inner_wall_speed", "sparse_infill_speed", "internal_solid_infill_speed", "top_surface_speed", "gap_infill_speed",
        "bridge_speed", "internal_bridge_speed", "overhang_1_4_speed", "overhang_2_4_speed", "overhang_3_4_speed", "overhang_4_4_speed",
        "overhang_totally_speed", "enable_overhang_speed", "slowdown_for_curled_perimeters", "ironing_speed", "small_perimeter_speed",
    ];

    /// <summary>写出器按区域取的流量与擦嘴键〔Lix GCode.cpp；均为 PrintRegionConfig 成员〕，由 <see cref="GCode.WriterSettingsBuilder.RegionVariant"/> 换入。</summary>
    internal static readonly string[] RegionWriterKeys =
    [
        "print_flow_ratio", "outer_wall_flow_ratio", "inner_wall_flow_ratio", "sparse_infill_flow_ratio", "internal_solid_infill_flow_ratio", "overhang_flow_ratio",
        "gap_fill_flow_ratio", "first_layer_flow_ratio", "top_solid_infill_flow_ratio", "bottom_solid_infill_flow_ratio", "internal_bridge_flow",
        "wipe_speed", "role_based_wipe_speed", "wipe_on_loops", "wipe_inward", "wipe_inward_distance",
    ];

    /// <summary>
    /// 小支撑周边两键：逐零件、逐修饰体不同照原版接受。支撑照原版取全局值〔Lix GCode.cpp〕，
    /// 区域值只有速度参加合墙比较〔Layer.cpp〕（墙兼容键已含）。
    /// </summary>
    internal static readonly string[] RegionSmallSupportKeys = ["small_support_perimeter_speed", "small_support_perimeter_threshold"];

    /// <summary>P3 / P4 按区域配置表项的视图读的区域类键：孔转多边形四键、悬垂可打印化开关、颜色渗透层数两键。原版都按区域取〔OrcaSlicer PrintObject.cpp 等〕，逐零件、逐修饰体不同照原版接受。</summary>
    internal static readonly string[] RegionSliceKeys =
    [
        "hole_to_polyhole", "hole_to_polyhole_threshold", "hole_to_polyhole_twisted", "hole_to_polyhole_max_edges",
        "make_overhang_printable", "top_color_penetration_layers", "bottom_color_penetration_layers",
    ];

    internal static ProductionDeclarationKeys Of(ConfirmedDimensions dims)
    {
        M4StageBodies.ProductionDeclarations d = M4StageBodies.Declarations(dims);
        var walls = new SortedSet<string>(d.Walls.Keys, StringComparer.Ordinal);
        var region = new SortedSet<string>(walls, StringComparer.Ordinal);
        region.UnionWith(d.Infill.Keys);
        region.UnionWith(Slicing.RoleFilaments.Keys);
        region.UnionWith(RegionSpeedKeys);
        region.UnionWith(RegionWriterKeys); // 区域流量与擦嘴键：P8 / P9 按路径所属区域取（R1 审计 WP-6），不判 PER_PART_SETTINGS
        region.UnionWith(RegionSmallSupportKeys);
        region.UnionWith(RegionSliceKeys);
        region.Add(GCode.WriterSettingsBuilder.SmallAreaFlowKey);
        var a = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string k in region)
        {
            if (RegionKeyClasses.RegionKeys.Contains(k))
            {
                a.Add(k);
            }
        }

        return new ProductionDeclarationKeys(region, walls, a);
    }
}
