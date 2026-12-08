using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace SlicerNet.Core.Pipeline;

/// <summary>修饰体键的分类与墙兼容键清单。区域类键 = 参照版本的区域配置键名〔Lix PrintConfig.hpp <c>PrintRegionConfig</c>，共 174 键〕：参照版本在修饰体上只应用区域配置，其余键写在修饰体上不生效。</summary>
internal static class RegionKeyClasses
{
    /// <summary>修饰体上的耗材键（不在区域配置中，单独解析）。</summary>
    internal const string ExtruderKey = "extruder";

    internal static FrozenSet<string> RegionKeys { get; } = new[]
    {
        "align_infill_direction_to_model", "alternate_extra_wall", "bottom_color_penetration_layers", "bottom_layer_direction",
        "bottom_shell_layers", "bottom_shell_thickness", "bottom_solid_infill_flow_ratio", "bottom_surface_density", "bottom_surface_filament_id",
        "bottom_surface_fill_order", "bottom_surface_pattern", "bridge_angle", "bridge_density", "bridge_flow", "bridge_line_width", "bridge_speed",
        "center_of_surface_pattern", "counterbore_hole_bridging", "detect_overhang_wall", "detect_thin_wall", "enable_overhang_speed",
        "ensure_vertical_shell_thickness", "extra_perimeters_on_overhangs", "extra_solid_infills", "filament_ironing_flow", "filament_ironing_inset",
        "filament_ironing_spacing", "filament_ironing_speed", "fill_multiline", "filter_out_gap_fill", "first_layer_flow_ratio", "fuzzy_skin",
        "fuzzy_skin_first_layer", "fuzzy_skin_layers_between_ripple_offset", "fuzzy_skin_mode", "fuzzy_skin_noise_type", "fuzzy_skin_octaves",
        "fuzzy_skin_persistence", "fuzzy_skin_point_distance", "fuzzy_skin_ripple_offset", "fuzzy_skin_ripples_per_layer", "fuzzy_skin_scale",
        "fuzzy_skin_thickness", "gap_fill_flow_ratio", "gap_infill_speed", "gyroid_optimized", "hole_to_polyhole", "hole_to_polyhole_max_edges",
        "hole_to_polyhole_threshold", "hole_to_polyhole_twisted", "infill_anchor", "infill_anchor_max", "infill_combination",
        "infill_combination_max_layer_height", "infill_direction", "infill_lock_depth", "infill_overhang_angle", "infill_shift_step",
        "infill_wall_overlap", "inner_wall_filament_id", "inner_wall_flow_ratio", "inner_wall_line_width", "inner_wall_speed",
        "internal_bridge_angle", "internal_bridge_flow", "internal_bridge_speed", "internal_solid_filament_id", "internal_solid_infill_flow_ratio",
        "internal_solid_infill_line_width", "internal_solid_infill_pattern", "internal_solid_infill_speed", "ironing_angle", "ironing_angle_fixed",
        "ironing_direction", "ironing_flow", "ironing_inset", "ironing_pattern", "ironing_spacing", "ironing_speed", "ironing_type",
        "is_infill_first", "lateral_lattice_angle_1", "lateral_lattice_angle_2", "lightning_overhang_angle", "lightning_prune_angle",
        "lightning_straightening_angle", "make_overhang_printable", "min_width_top_surface", "minimum_sparse_infill_area",
        "only_one_wall_first_layer", "only_one_wall_top", "outer_wall_filament_id", "outer_wall_flow_ratio", "outer_wall_line_width",
        "outer_wall_speed", "overhang_1_4_speed", "overhang_2_4_speed", "overhang_3_4_speed", "overhang_4_4_speed", "overhang_flow_ratio",
        "overhang_totally_speed", // Lix 没有；Bambu PrintRegionConfig 成员
        "overhang_reverse", "overhang_reverse_internal_only", "overhang_reverse_threshold", "precise_outer_wall", "print_extruder_id",
        "print_extruder_override", "print_extruder_variant", "print_flow_ratio", "relative_bridge_angle", "role_based_wipe_speed",
        "scarf_angle_threshold", "scarf_joint_flow_ratio", "scarf_joint_speed", "scarf_overhang_threshold", "seam_gap", "seam_slope_conditional",
        "seam_slope_entire_loop", "seam_slope_inner_walls", "seam_slope_min_length", "seam_slope_start_height", "seam_slope_steps",
        "seam_slope_type", "separated_infills", "skeleton_infill_density", "skeleton_infill_line_width", "skin_infill_density", "skin_infill_depth",
        "skin_infill_line_width", "slowdown_for_curled_perimeters", "small_area_infill_flow_compensation", "small_perimeter_speed",
        "small_perimeter_threshold", "small_support_perimeter_speed", "small_support_perimeter_threshold", "solid_infill_direction",
        "solid_infill_rotate_template", "sparse_infill_density", "sparse_infill_filament_id", "sparse_infill_flow_ratio", "sparse_infill_line_width",
        "sparse_infill_pattern", "sparse_infill_rotate_template", "sparse_infill_smooth_factor", "sparse_infill_speed", "symmetric_infill_y_axis",
        "top_bottom_infill_wall_overlap", "top_color_penetration_layers", "top_layer_direction", "top_shell_layers", "top_shell_thickness",
        "top_solid_infill_flow_ratio", "top_surface_density", "top_surface_expansion", "top_surface_expansion_direction",
        "top_surface_expansion_margin", "top_surface_filament_id", "top_surface_fill_order", "top_surface_line_width", "top_surface_pattern",
        "top_surface_speed", "unsupported_wall_last", "wall_direction", "wall_infill_order", "wall_loops", "wall_sequence",
        "wipe_before_external_loop", "wipe_inward", "wipe_inward_distance", "wipe_on_loops", "wipe_speed", "zaa_dont_alternate_fill_direction",
        "zaa_enabled", "zaa_min_z", "zaa_minimize_perimeter_height",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>物体类键〔Lix PrintConfig.hpp <c>PrintObjectConfig</c>，共 141 键〕：写在物体上生效，写在零件、修饰体、高度范围上不生效。</summary>
    internal static FrozenSet<string> ObjectKeys { get; } = new[]
    {
        "adaptive_layer_height", "bridge_acceleration", "bridge_no_support", "brim_ears_detection_length", "brim_ears_max_angle",
        "brim_ears_outer_only", "brim_flow_ratio", "brim_object_gap", "brim_type", "brim_use_efc_outline", "brim_width",
        "calib_flowrate_topinfill_special_order", "default_acceleration", "default_jerk", "default_junction_deviation",
        "detect_narrow_internal_solid_infill", "dont_filter_internal_bridges", "elefant_foot_compensation", "elefant_foot_compensation_layers",
        "elefant_foot_layers_density", "enable_extra_bridge_layer", "enable_support", "enforce_support_layers", "flush_into_infill",
        "flush_into_objects", "flush_into_support", "gap_fill_target", "independent_support_layer_height", "infill_jerk",
        "initial_layer_acceleration", "initial_layer_jerk", "initial_layer_min_bead_width", "inner_wall_acceleration", "inner_wall_jerk",
        "interface_shells", "interlocking_beam", "interlocking_beam_layer_count", "interlocking_beam_width", "interlocking_boundary_avoidance",
        "interlocking_depth", "interlocking_orientation", "internal_bridge_density", "internal_solid_infill_acceleration", "layer_height",
        "line_width", "make_overhang_printable_angle", "make_overhang_printable_hole_size", "max_bridge_length", "min_bead_width",
        "min_feature_size", "min_length_factor", "mmu_segmented_region_interlocking_depth", "mmu_segmented_region_max_width",
        "outer_wall_acceleration", "outer_wall_jerk", "precise_z_height", "raft_contact_distance", "raft_expansion", "raft_first_layer_density",
        "raft_first_layer_expansion", "raft_layers", "seam_position", "set_other_flow_ratios", "skirt_start_angle", "slice_closing_radius",
        "slicing_mode", "sparse_infill_acceleration", "split_wall_adjust", "split_wall_adjust_direction", "split_wall_adjust_filament",
        "staggered_inner_seams", "support_angle", "support_base_material", "support_base_pattern", "support_base_pattern_spacing",
        "support_bottom_interface_spacing", "support_bottom_z_distance", "support_critical_regions_only", "support_expansion", "support_filament",
        "support_flow_ratio", "support_interface_bottom_layers", "support_interface_filament", "support_interface_flow_ratio",
        "support_interface_loop_pattern", "support_interface_material", "support_interface_min_area", "support_interface_not_for_body",
        "support_interface_pattern", "support_interface_spacing", "support_interface_speed", "support_interface_top_layers", "support_ironing",
        "support_ironing_flow", "support_ironing_pattern", "support_ironing_spacing", "support_line_width", "support_nozzle_diameter",
        "support_object_first_layer_gap", "support_object_xy_distance", "support_on_build_plate_only", "support_remove_small_overhang",
        "support_speed", "support_style", "support_threshold_angle", "support_threshold_overlap", "support_top_z_distance",
        "support_transition_flow_ratio", "support_transition_perimeter", "support_transition_speed", "support_type", "thick_bridges",
        "thick_internal_bridges", "top_surface_acceleration", "top_surface_jerk", "travel_acceleration", "travel_jerk",
        "tree_support_adaptive_layer_height", "tree_support_angle_slow", "tree_support_auto_brim", "tree_support_branch_angle",
        "tree_support_branch_angle_organic", "tree_support_branch_diameter", "tree_support_branch_diameter_angle",
        "tree_support_branch_diameter_organic", "tree_support_branch_distance", "tree_support_branch_distance_organic", "tree_support_brim_width",
        "tree_support_tip_diameter", "tree_support_top_rate", "tree_support_transition_layers", "tree_support_wall_count", "wall_distribution_count",
        "wall_generator", "wall_maximum_deviation", "wall_maximum_resolution", "wall_transition_angle", "wall_transition_filter_deviation",
        "wall_transition_length", "xy_contour_compensation", "xy_hole_compensation",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>逐物体生效的物体类键：<see cref="ObjectKeys"/> 中只经区域视图读取的键。物体上的值不同于全局时，区域配置表按它另立表项（物体内各零件同值），不判
    /// <c>PER_PART_SETTINGS</c>。各批的读取方：第 2 批只在 P2 判定；第 3 批 P3 / P4
    /// 按物体所在表项的视图读（<see cref="RegionConfigTable.ObjectEntries"/>）。</summary>
    internal static FrozenSet<string> PerObjectKeys { get; } = new[]
    {
        "detect_narrow_internal_solid_infill", "gap_fill_target", "initial_layer_min_bead_width", "min_bead_width", "min_length_factor",
        "seam_position", "staggered_inner_seams", "thick_internal_bridges", "wall_distribution_count", "wall_generator",
        "wall_maximum_deviation", "wall_maximum_resolution", "wall_transition_angle", "wall_transition_filter_deviation", "wall_transition_length",
        "enable_extra_bridge_layer",
        "dont_filter_internal_bridges",
        "calib_flowrate_topinfill_special_order",
        "interface_shells",

        "adaptive_layer_height", "brim_use_efc_outline",
        "interlocking_beam", "interlocking_beam_layer_count", "interlocking_beam_width", "interlocking_boundary_avoidance", "interlocking_depth",
        "interlocking_orientation", "precise_z_height",

        "elefant_foot_compensation", "elefant_foot_compensation_layers", "slice_closing_radius", "slicing_mode", "xy_contour_compensation", "xy_hole_compensation",
        "make_overhang_printable_angle", "make_overhang_printable_hole_size",

        "elefant_foot_layers_density",

        // 第 5 批：物体 brim 三键与耳朵三键；PB、P6s 的 brim 区、P2 / P7t 的物体 brim 估计按物体所在表项的视图读。
        "brim_object_gap", "brim_type", "brim_width", "brim_ears_detection_length", "brim_ears_max_angle", "brim_ears_outer_only",

        // 第 6 批：写出类物体键；P8 按物体所在表项的视图另建该物体的写出设置，照原版的切换时点取用。
        "bridge_acceleration", "default_acceleration", "initial_layer_acceleration", "inner_wall_acceleration", "internal_solid_infill_acceleration",
        "outer_wall_acceleration", "sparse_infill_acceleration", "top_surface_acceleration", "travel_acceleration",
        "brim_flow_ratio", "support_flow_ratio", "support_interface_flow_ratio", "support_transition_flow_ratio", "support_transition_speed",
        "default_jerk", "infill_jerk", "initial_layer_jerk", "inner_wall_jerk", "outer_wall_jerk", "top_surface_jerk", "travel_jerk",

        "internal_bridge_density", "set_other_flow_ratios",

        // 第 8 批：换刀类。flush_into_infill、flush_into_objects 按区域视图读；skirt_start_angle 由 P7t 按物体所在表项读（合并裙边取第 0 层第一个物体的值，逐物体裙边取先打到该组的物体的值）。
        "flush_into_infill", "flush_into_objects", "skirt_start_angle",

        // 第 9 批：支撑 / 筏类。P6s 按物体所在表项的视图逐物体建支撑设置（本物体不生效即不生成），其余按物体取。
        "enable_support", "enforce_support_layers", "independent_support_layer_height", "line_width", "max_bridge_length", "min_feature_size", "raft_first_layer_density",
        "raft_first_layer_expansion", "raft_layers", "support_angle", "support_base_material", "support_base_pattern", "support_base_pattern_spacing",
        "support_bottom_interface_spacing", "support_bottom_z_distance", "support_critical_regions_only", "support_expansion", "support_filament",
        "support_interface_bottom_layers", "support_interface_filament", "support_interface_loop_pattern", "support_interface_material", "support_interface_min_area",
        "support_interface_not_for_body", "support_interface_pattern", "support_interface_spacing", "support_interface_speed", "support_interface_top_layers",
        "support_ironing", "support_ironing_flow", "support_ironing_pattern", "support_ironing_spacing",
        "support_line_width", "support_nozzle_diameter", "support_object_first_layer_gap", "support_object_xy_distance", "support_on_build_plate_only",
        "support_remove_small_overhang", "support_speed", "support_style", "support_threshold_angle", "support_threshold_overlap", "support_top_z_distance",
        "support_transition_perimeter", "support_type", "thick_bridges", "tree_support_angle_slow", "tree_support_auto_brim", "tree_support_branch_angle_organic",
        "tree_support_branch_diameter_angle", "tree_support_branch_diameter_organic", "tree_support_branch_distance_organic", "tree_support_brim_width",
        "tree_support_tip_diameter", "tree_support_top_rate", "tree_support_wall_count",

        "split_wall_adjust", "split_wall_adjust_direction", "split_wall_adjust_filament",

        "bridge_no_support", "raft_contact_distance", "raft_expansion", "tree_support_branch_angle", "tree_support_branch_diameter",
        "tree_support_branch_distance", "tree_support_transition_layers", "mmu_segmented_region_max_width", "mmu_segmented_region_interlocking_depth",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>写在物体上与写在全局同样不起作用的物体类键：不判 <c>PER_PART_SETTINGS</c>，也不进表项签名。本引擎不读，依据：<c>default_junction_deviation</c> 只在 Marlin 2 写
    /// M205 J，U1 为 Klipper；<c>flush_into_support</c> 只有单挤出机多材料时才调用，U1 不是；<c>tree_support_adaptive_layer_height</c> 2.5 已删除。</summary>
    internal static FrozenSet<string> NoEffectObjectKeys { get; } = new[]
    {
        "default_junction_deviation", "flush_into_support", "tree_support_adaptive_layer_height",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>工艺列键：写在物体、零件、修饰体、高度范围上不起作用，读入时丢掉。原版按头取列只用全局区域配置〔Print.cpp、PrintApply.cpp〕；本实现的视图按自身的列键选列（<c>ConfigExpansion</c>），保留就会换列。</summary>
    internal static FrozenSet<string> ProcessColumnKeys { get; } = new[]
    {
        "print_extruder_id", "print_extruder_override", "print_extruder_variant",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>墙兼容比较的键，照原版 <c>Layer::is_perimeter_compatible</c> 的清单〔Lix Layer.cpp〕：外墙、内墙耗材另按解析后的用途耗材比较，速度键见 <see
    /// cref="WallHeadSpeedKeys"/>。</summary>
    internal static string[] WallCompatKeys { get; } =
    [
        "wall_loops", "wall_sequence", "is_infill_first", "filter_out_gap_fill", "detect_overhang_wall", "unsupported_wall_last", "overhang_reverse",
        "overhang_reverse_threshold", "wall_direction", "inner_wall_line_width", "outer_wall_line_width", "detect_thin_wall", "infill_wall_overlap",
        "top_bottom_infill_wall_overlap", "only_one_wall_first_layer", "only_one_wall_top", "min_width_top_surface", "seam_slope_type",
        "seam_slope_conditional", "scarf_angle_threshold", "scarf_overhang_threshold", "scarf_joint_speed", "scarf_joint_flow_ratio",
        "seam_slope_start_height", "seam_slope_entire_loop", "seam_slope_min_length", "seam_slope_steps", "seam_slope_inner_walls",
    ];

    internal static string[] WallHeadSpeedKeys { get; } =
    [
        "inner_wall_speed", "outer_wall_speed", "small_perimeter_speed", "small_support_perimeter_speed", "gap_infill_speed",
    ];
}
