using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>The "展开" column of a functional spec's keys-read table.</summary>
public enum ConfirmedExpansion
{
    /// <summary>标量.</summary>
    Scalar,

    /// <summary>按头: one value per physical head (read through the per-head table).</summary>
    PerHead,

    /// <summary>按耗材: one value per logical filament.</summary>
    PerFilament,

    /// <summary>逐零件: a per-part value (object/part override level).</summary>
    PerPart,

    /// <summary>不展开: a list read as a whole (e.g. an XY point list).</summary>
    NotExpanded,

    /// <summary>按盘: one element per plate, the selected plate's element is read.</summary>
    PerPlate,
}

/// <summary>
/// One row of a functional spec's "keys read" table: key, dimension, expansion, the base key of a "mm or a percentage
/// of" key (null otherwise; the base is read at the same head as the key's region), and the confirming clause.
/// </summary>
public readonly record struct ConfirmedDimensionRow(string Key, KeyDimension Dimension, ConfirmedExpansion Expansion, string? PercentBase, string Clause)
{
    /// <summary>The percentage base is itself a "mm or a percentage" key (chained): resolved to a length first. At most two levels,
    /// ending at a confirmed length key; a cycle or non-length end is a table error.</summary>
    public bool PercentBaseChained { get; init; }

    /// <summary>The table confirms the base but rules the percentage form unsupported until it is verified (`wipe_speed`): an absolute
    /// value reads normally, a percentage reads Unparsed.</summary>
    public bool PercentUnsupported { get; init; }
}

/// <summary>
/// Dimension confirmations from the functional specs' "keys read" tables, one block per table. A key may appear in several
/// tables; <see cref="ConfirmedDimensions.FromSpecRows"/> rejects any disagreement. Transcribed by hand;
/// <c>ConfirmedDimensionRowsTests</c> compares every block with its spec table.
/// </summary>
internal static class ConfirmedDimensionRows
{
    private const string Infill = "S-FIL-000 9.1; Q-0023 Q23-7";

    private const string Slicing = "S-SLC-001 3.6.2a; Q-0023 Q23-7";

    private const string Wall = "S-WAL-000 9.1; Q-0023 Q23-7";

    private const string Writer = "S-GC-001 9.2; Q-0108 Q108-1";

    private const string Tower = "S-TC-001 9.1";

    private const string EmptyLayers = "S-SLC-001 3.9.7";

    private const string MultiHead = "S-MT-001 9";

    private const string Nozzle = "nozzle_diameter";

    /// <summary>All rows; spec blocks in spec-number order.</summary>
    public static IReadOnlyList<ConfirmedDimensionRow> All { get; } =
    [
        // Rows confirmed elsewhere with the same dimension and expansion are not repeated (initial_layer_line_width, nozzle_diameter,
        // resolution, layer_height). The two overlap percentages are plain `%`: their base is a line width computed by P6, not a key.
        // infill_direction: the table says binary64 degrees while appendix A infers int; registered per the table.
        new("sparse_infill_pattern", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Infill),
        new("internal_solid_infill_pattern", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Infill),
        new("interface_shells", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Infill),           // 界面壳（P4 / P5 同读）
        new("top_surface_pattern", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Infill),
        new("bottom_surface_pattern", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Infill),
        new("sparse_infill_density", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("sparse_infill_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, Infill),
        new("internal_solid_infill_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, Infill),
        new("top_surface_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, Infill),
        new("infill_wall_overlap", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("top_bottom_infill_wall_overlap", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("top_shell_layers", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Infill),
        new("bottom_shell_layers", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Infill),
        new("top_shell_thickness", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Infill),
        new("bottom_shell_thickness", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Infill),
        new("infill_direction", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("solid_infill_direction", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        // 原版为 FloatOrPercent，百分比同 infill_anchor 取稀疏线距〔Lix Fill.cpp〕。
        new("infill_anchor_max", KeyDimension.LengthOrPercent, ConfirmedExpansion.Scalar, "sparse_infill_line_width", Infill) { PercentBaseChained = true },

        // The base (sparse_infill_line_width) is itself a percentage of nozzle_diameter, so the row is chained.
        new("infill_anchor", KeyDimension.LengthOrPercent, ConfirmedExpansion.Scalar, "sparse_infill_line_width", Infill) { PercentBaseChained = true },

        new("layer_height", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("initial_layer_print_height", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("slice_closing_radius", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("slicing_mode", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Slicing),
        new("xy_contour_compensation", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("xy_hole_compensation", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("elefant_foot_compensation", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("elefant_foot_compensation_layers", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("spiral_mode", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),             // 螺旋花瓶阈值层（D-SPV-001 第 2.2 节）
        new("dithering_z_step_size", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("dithering_local_z_mode", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),
        new("dithering_step_painted_zones_only", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),
        new("mixed_filament_gradient_mode", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),
        new("make_overhang_printable", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),
        new("make_overhang_printable_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Slicing),      // °
        new("make_overhang_printable_hole_size", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Slicing),  // mm²
        new("mmu_segmented_region_max_width", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("mmu_segmented_region_interlocking_depth", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("top_color_penetration_layers", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("bottom_color_penetration_layers", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("interlocking_beam", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),
        new("interlocking_beam_width", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("interlocking_orientation", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Slicing),           // °
        new("interlocking_beam_layer_count", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("interlocking_depth", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("interlocking_boundary_avoidance", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("hole_to_polyhole", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),
        new("hole_to_polyhole_threshold", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Slicing),         // mm 或平均半径的百分比
        new("hole_to_polyhole_twisted", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),
        new("hole_to_polyhole_max_edges", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("zaa_enabled", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),
        new("enable_overlap_area_carving", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing), // D-CFG-015 2.4（2.4.2 开发者开关）
        new("zaa_min_z", KeyDimension.ZLength, ConfirmedExpansion.Scalar, null, Slicing),
        new("gap_infill_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Slicing),                    // mm/s；外墙耗材的头 > 0 时补缝开（layer_color_stat）
        new("extruder", KeyDimension.WholeNumber, ConfirmedExpansion.PerPart, null, Slicing), // per-part logical filament number
        new("printable_area", KeyDimension.PointLength, ConfirmedExpansion.NotExpanded, null, Slicing),
        new("printable_height", KeyDimension.ZLength, ConfirmedExpansion.Scalar, null, Slicing), // "mm（绝对 Z 坐标）"
        new("nozzle_temperature_range_low", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Slicing), // °C
        new("filament_shrink", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Slicing),                   // %
        new("filament_shrinkage_compensation_z", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Slicing),
        new("raft_layers", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("raft_contact_distance", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("support_nozzle_diameter", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Slicing),
        new("support_filament", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("support_interface_filament", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Slicing),
        new("independent_support_layer_height", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Slicing),

        // Class F (P5). Class K is read by P2 through the whole-text declaration and is not confirmed.
        // Every percentage base is the region's physical head's nozzle_diameter.
        new("wall_generator", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Wall),
        new("wall_loops", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Wall),
        new("outer_wall_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, Wall),
        new("inner_wall_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, Wall),
        new("line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, Wall),
        new("initial_layer_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, Wall),
        new("nozzle_diameter", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Wall),
        new("resolution", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Wall),
        new("wall_sequence", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Wall),
        new("wall_direction", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Wall),
        new("seam_position", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Wall),
        new("seam_gap", KeyDimension.LengthOrPercent, ConfirmedExpansion.Scalar, Nozzle, Wall),
        new("only_one_wall_top", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Wall),
        new("detect_overhang_wall", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Wall),
        new("is_infill_first", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Wall),

        // 悬臂判定的方向键（P5 以文本读取）。
        new("bridge_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Wall),
        new("relative_bridge_angle", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Wall),
        new("align_infill_direction_to_model", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Wall),

        // filament_map first: the physical head comes from the region description, so P8's table is the one that confirms it.
        new("filament_map", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Writer),

        // The rest of class I (P8), in table order. "按头 / 槽位" rows read through the per-head table (PerHead), "按耗材 / 槽位" rows
        // through the per-filament view (PerFilament); plain "无量纲" takes the appendix type. The seven percentage rows are at the end.
        new("filament_diameter", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("print_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("outer_wall_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("inner_wall_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("sparse_infill_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("internal_solid_infill_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("top_solid_infill_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("bottom_solid_infill_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("bridge_flow", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("internal_bridge_flow", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("overhang_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("gap_fill_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("support_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("support_interface_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("brim_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("first_layer_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("filament_max_volumetric_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("outer_wall_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("inner_wall_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("overhang_1_4_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("overhang_2_4_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("overhang_3_4_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("overhang_4_4_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("overhang_totally_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("enable_overhang_speed", KeyDimension.Boolean, ConfirmedExpansion.PerHead, null, Writer),
        new("slowdown_for_curled_perimeters", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("bridge_density", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("internal_bridge_density", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill), // 同上
        new("internal_bridge_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("thick_bridges", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Infill),
        new("thick_internal_bridges", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Infill),
        new("fill_multiline", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Infill),    // 附录 A 误作 bool，以本行为准
        new("gyroid_optimized", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Infill),
        new("lightning_overhang_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("lightning_prune_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("lightning_straightening_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill),
        new("zaa_enabled", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Infill),                    // 与 P3 同按布尔读
        new("zaa_min_z", KeyDimension.ZLength, ConfirmedExpansion.Scalar, null, Infill),                      // P7 Z 轮廓经 P6 视图读
        new("zaa_minimize_perimeter_height", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Infill), // °
        new("bridge_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, Infill),    // Overhang wall 线宽
        new("sparse_infill_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("internal_solid_infill_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("top_surface_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("gap_infill_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("bridge_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("support_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("support_interface_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("initial_layer_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("initial_layer_infill_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("travel_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("travel_speed_z", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("support_transition_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer), // 按头（附录 A 类型据原版订正）
        new("support_transition_flow_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("skirt_speed", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("slow_down_layers", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Writer),
        new("slow_down_for_layer_cooling", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("dont_slow_down_outer_wall", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("slow_down_layer_time", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("slow_down_min_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("default_acceleration", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("initial_layer_acceleration", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("travel_acceleration", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("outer_wall_acceleration", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("inner_wall_acceleration", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("top_surface_acceleration", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("accel_to_decel_enable", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("gcode_comments", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("accel_to_decel_factor", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("machine_max_acceleration_extruding", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("machine_max_acceleration_travel", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("machine_max_acceleration_x", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("machine_max_acceleration_y", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("default_jerk", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("initial_layer_jerk", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("outer_wall_jerk", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("inner_wall_jerk", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("top_surface_jerk", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("infill_jerk", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("travel_jerk", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("machine_max_jerk_x", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("machine_max_jerk_y", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("retraction_length", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Writer),
        new("retraction_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("deretraction_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("retraction_minimum_travel", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Writer),
        new("retract_when_changing_layer", KeyDimension.Boolean, ConfirmedExpansion.PerHead, null, Writer),
        new("retract_restart_extra", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Writer),
        new("retract_restart_extra_toolchange", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Writer),
        new("retract_length_toolchange", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Writer),
        new("wipe", KeyDimension.Boolean, ConfirmedExpansion.PerHead, null, Writer),
        new("wipe_distance", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Writer),
        new("role_based_wipe_speed", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("wipe_on_loops", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("printable_height", KeyDimension.ZLength, ConfirmedExpansion.Scalar, null, Writer),
        new("retract_before_wipe", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("filament_retract_before_wipe", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("retract_after_wipe", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("filament_retract_after_wipe", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("z_hop", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Writer),
        new("z_hop_types", KeyDimension.Enumeration, ConfirmedExpansion.PerHead, null, Writer),
        new("retract_lift_enforce", KeyDimension.Enumeration, ConfirmedExpansion.PerHead, null, Writer),
        new("travel_slope", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Writer),
        new("retract_lift_above", KeyDimension.ZLength, ConfirmedExpansion.PerHead, null, Writer),
        new("retract_lift_below", KeyDimension.ZLength, ConfirmedExpansion.PerHead, null, Writer),
        new("filament_retraction_length", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retraction_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_deretraction_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retraction_minimum_travel", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retract_when_changing_layer", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("enable_pressure_advance", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("pressure_advance", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("enable_change_pressure_when_wiping", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("ramming_pressure_advance_value", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("adaptive_pressure_advance", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("adaptive_pressure_advance_overhangs", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("adaptive_pressure_advance_bridges", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retract_restart_extra", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retract_restart_extra_toolchange", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retract_length_toolchange", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_wipe", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_wipe_distance", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_z_hop", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_z_hop_types", KeyDimension.Enumeration, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retract_lift_enforce", KeyDimension.Enumeration, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retract_lift_above", KeyDimension.ZLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_retract_lift_below", KeyDimension.ZLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("close_fan_the_first_x_layers", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Writer),
        new("fan_min_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("fan_max_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("fan_cooling_layer_time", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("full_fan_speed_layer", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Writer),
        new("additional_cooling_fan_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("enable_overhang_bridge_fan", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("overhang_fan_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("skirt_height", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Writer),
        new("min_skirt_length", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Writer),
        new("skirt_start_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("wipe_tower_cone_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("overhang_fan_threshold", KeyDimension.Enumeration, ConfirmedExpansion.PerFilament, null, Writer),
        new("overhang_threshold_participating_cooling", KeyDimension.Enumeration, ConfirmedExpansion.PerFilament, null, Writer), // D-CFG-015 2.2
        new("internal_bridge_fan_speed", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Writer),
        new("reduce_fan_stop_start_freq", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Writer),
        new("initial_layer_fan_speed", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Writer),
        new("support_material_interface_fan_speed", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Writer),
        new("ironing_fan_speed", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Writer),
        new("part_cooling_fan_min_pwm", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Writer),
        new("auxiliary_fan", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("tool_change_temprature_wait", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("fan_speedup_time", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("fan_kickstart", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Writer),
        new("fan_speedup_overhangs", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("bed_temperature_formula", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Writer),
        new("curr_bed_type", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Writer),
        new("cool_plate_temp", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("eng_plate_temp", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("graphic_effect_plate_temp", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("hot_plate_temp", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("supertack_plate_temp", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("textured_cool_plate_temp", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("textured_plate_temp", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("cool_plate_temp_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),        // 逐件打印实例之间的首层热床
        new("eng_plate_temp_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("graphic_effect_plate_temp_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("hot_plate_temp_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("supertack_plate_temp_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("textured_cool_plate_temp_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("textured_plate_temp_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_density", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_cost", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("filament_map_mode", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Writer),
        new("nozzle_diameter", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Writer),
        new("exclude_object", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("gcode_label_objects", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),

        // Six keys P8 reads itself (temperatures, enable_prime_tower, nozzle_height, reduce_infill_retraction).
        new("reduce_infill_retraction", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("set_other_flow_ratios", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("nozzle_temperature", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("nozzle_temperature_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("nozzle_temperature_range_high", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Writer),
        new("enable_prime_tower", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Writer),
        new("nozzle_height", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Writer),
        new("z_offset", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Writer),
        new("extruder_offset", KeyDimension.PointLength, ConfirmedExpansion.PerHead, null, Writer),

        // Classes T and I (P7t, and P8 for the toolchange segment). Keys other tables confirm too are listed again; identical rows merge,
        // any disagreement fails the build. Volume keys are non-length binary64 in mm³; wipe_tower_x / _y are mm by this table while
        // appendix A infers non-length (the table wins), expanded "按盘" (index plater_id − 1), read only through ConfigView.GetPlateElement.
        new("enable_prime_tower", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_x", KeyDimension.Length, ConfirmedExpansion.PerPlate, null, Tower),
        new("wipe_tower_rotation_angle", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_y", KeyDimension.Length, ConfirmedExpansion.PerPlate, null, Tower),
        new("prime_volume", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        // 排序矩阵项，贪心并列（ToolOrderSettings.GreedyKeepsStart）；flush_multiplier 按头读第 0 头；
        // flush_multiplier_fast 附录 A 展开未定，按标量声明、整串读取第 0 个元素。
        new("prime_volume_mode", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Tower),
        new("flush_multiplier", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Tower),
        new("flush_multiplier_fast", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("prime_tower_width", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("filament_minimal_purge_on_wipe_tower", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_multitool_ramming", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_multitool_ramming_volume", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_multitool_ramming_flow", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("prime_tower_brim_width", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("prime_tower_brim_chamfer", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("prime_tower_brim_chamfer_max_width", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_wall_type", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_rib_width", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_extra_rib_length", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_fillet_wall", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("prime_tower_skip_points", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_wall_gap", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("ramming_line_width_ratio", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("enable_filament_ramming", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_extra_spacing", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_bridging", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_max_purge_speed", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("wipe_tower_extra_flow", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("layer_height", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("support_top_z_distance", KeyDimension.Length, ConfirmedExpansion.Scalar, null, EmptyLayers),    // P7t 空层判定
        new("support_bottom_z_distance", KeyDimension.Length, ConfirmedExpansion.Scalar, null, EmptyLayers),
        new("initial_layer_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Tower),
        new("filament_max_volumetric_speed", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("nozzle_diameter", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Tower),
        new("initial_layer_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, "nozzle_diameter", Tower),
        new("retraction_length", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Tower),
        new("retraction_speed", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Tower),
        new("retract_length_toolchange", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Tower),
        new("filament_retract_length_toolchange", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Tower),
        new("z_hop", KeyDimension.Length, ConfirmedExpansion.PerHead, null, Tower),
        new("z_hop_types", KeyDimension.Enumeration, ConfirmedExpansion.PerHead, null, Tower),
        new("nozzle_temperature", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("nozzle_temperature_initial_layer", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("nozzle_temperature_range_high", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("idle_temperature", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("standby_temperature_delta", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("ooze_prevention", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("single_extruder_multi_material", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower), // 写出器结束段
        new("preheat_time", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("preheat_steps", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Tower),
        new("delta_temperature", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("flush_into_infill", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("flush_into_objects", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("filament_soluble", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_is_support", KeyDimension.Boolean, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_tower_ironing_area", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),   // mm²
        new("enable_tower_interface_features", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("enable_tower_interface_cooldown_during_tower", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("filament_tower_interface_print_temp", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_tower_interface_purge_volume", KeyDimension.NonLength, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_tower_interface_pre_extrusion_dist", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_tower_interface_pre_extrusion_length", KeyDimension.Length, ConfirmedExpansion.PerFilament, null, Tower),
        new("wipe_tower_filament", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Tower),
        new("filament_adhesiveness_category", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Tower),
        new("prime_tower_enable_framework", KeyDimension.NonLength, ConfirmedExpansion.Scalar, null, Tower),
        new("filament_type", KeyDimension.Text, ConfirmedExpansion.PerFilament, null, Tower),
        new("filament_map", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, Tower),
        new("printable_area", KeyDimension.PointLength, ConfirmedExpansion.NotExpanded, null, Tower),
        new("printable_height", KeyDimension.ZLength, ConfirmedExpansion.Scalar, null, Tower),
        new("wait_for_temp_on_wipe_tower", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("tool_change_on_wipe_tower", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        // 分道塔：只在 u1tco_lane_tower = 1 时读取。
        new("extruder_clearance_radius", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("extruder_clearance_dist_to_rod", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("extruder_clearance_height_to_rod", KeyDimension.ZLength, ConfirmedExpansion.Scalar, null, Tower),
        new("extruder_clearance_height_to_lid", KeyDimension.ZLength, ConfirmedExpansion.Scalar, null, Tower),
        new("machine_max_speed_z", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Tower),
        new("machine_max_speed_x", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Tower),   // 塔宽线快起步
        new("machine_max_speed_y", KeyDimension.NonLength, ConfirmedExpansion.PerHead, null, Tower),
        new("initial_layer_print_height", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("single_extruder_multi_material_priming", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        new("brim_type", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Tower),
        new("brim_width", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("brim_object_gap", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("skirt_loops", KeyDimension.WholeNumber, ConfirmedExpansion.Scalar, null, Tower),
        new("skirt_distance", KeyDimension.Length, ConfirmedExpansion.Scalar, null, Tower),
        new("skirt_type", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Tower),
        new("draft_shield", KeyDimension.Enumeration, ConfirmedExpansion.Scalar, null, Tower),
        new("single_loop_draft_shield", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, Tower),
        // Speed / acceleration percentages: a percentage of an absolute key of the same unit at the same head, correctly
        // rounded binary64 (ConfigView.GetNonLengthOrPercent).
        new("internal_bridge_speed", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.PerHead, "bridge_speed", Writer),
        new("small_perimeter_speed", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.PerHead, "outer_wall_speed", Writer), // 〔Lix PrintConfig.cpp ratio_over outer_wall_speed〕
        new("initial_layer_travel_speed", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.PerHead, "travel_speed", Writer),
        new("initial_layer_travel_acceleration", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.PerHead, "travel_acceleration", Writer),
        new("sparse_infill_acceleration", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.PerHead, "default_acceleration", Writer),
        new("internal_solid_infill_acceleration", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.PerHead, "default_acceleration", Writer),
        new("bridge_acceleration", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.PerHead, "outer_wall_acceleration", Writer),
        new("initial_layer_travel_jerk", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.PerHead, "travel_jerk", Writer), // 〔Lix PrintConfig.cpp ratio_over travel_jerk〕

        // wipe_speed: base travel_speed at the current head, but the percentage form is ruled unsupported until verified.
        new("wipe_speed", KeyDimension.NonLengthOrPercent, ConfirmedExpansion.Scalar, "travel_speed", Writer),

        // 多头独立层高（P2 / P3）。量纲按功能规格，展开按附录 A；百分比线宽的基准为区域所属物理头的 nozzle_diameter。
        // 与其他表重复的行量纲、展开、基准相同（FromSpecRows 会拒绝不一致）。
        new("extruder_layer_height", KeyDimension.Length, ConfirmedExpansion.PerHead, null, MultiHead),
        new("extruder_layer_height_exact", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, MultiHead),
        new("min_layer_height", KeyDimension.Length, ConfirmedExpansion.PerHead, null, MultiHead),
        new("max_layer_height", KeyDimension.Length, ConfirmedExpansion.PerHead, null, MultiHead),
        new("nozzle_diameter", KeyDimension.Length, ConfirmedExpansion.PerHead, null, MultiHead),
        new("layer_height", KeyDimension.Length, ConfirmedExpansion.Scalar, null, MultiHead),
        new("initial_layer_print_height", KeyDimension.Length, ConfirmedExpansion.Scalar, null, MultiHead),
        new("enable_prime_tower", KeyDimension.Boolean, ConfirmedExpansion.Scalar, null, MultiHead),
        new("filament_map", KeyDimension.WholeNumber, ConfirmedExpansion.PerFilament, null, MultiHead),
        new("line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, MultiHead),
        new("outer_wall_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, MultiHead),
        new("inner_wall_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, MultiHead),
        new("sparse_infill_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, MultiHead),
        new("internal_solid_infill_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, MultiHead),
        new("top_surface_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, MultiHead),
        new("support_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.PerHead, Nozzle, MultiHead),
        new("skin_infill_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.Scalar, Nozzle, MultiHead),
        new("skeleton_infill_line_width", KeyDimension.LengthOrPercent, ConfirmedExpansion.Scalar, Nozzle, MultiHead),
    ];
}
