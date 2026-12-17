namespace Vela.Desktop;

// Sidebar process pages, transcribed from Lix TabPrint::build in Lix order. Not transcribed: the per-head selector lines, the legacy
// support filament toggle, enable_mixed_color_sublayer and Color Mixing. Keys the U1 schema lacks are skipped when the page is built.
internal sealed record ParameterLine(string? Label, string[] Keys)
{
    /// <summary>A single-option line (append_single_option_line).</summary>
    public static implicit operator ParameterLine(string key) => new(null, [key]);
}
internal sealed record ParameterGroup(string Title, string Icon, int LixLine, ParameterLine[] Lines);
internal sealed record ParameterPage(string Title, ParameterGroup[] Groups);

public sealed partial class MainWindow
{
    internal const string TemperaturePage = "Temperature";
    internal static readonly ParameterPage[] ParameterPages =
    [
        new("Quality", [
            new("Layer height", "param_layer_height", 3166, ["layer_height", "initial_layer_print_height"]),
            new("Line width", "param_line_width", 3173, ["line_width", "initial_layer_line_width", "outer_wall_line_width", "inner_wall_line_width",
                "top_surface_line_width", "sparse_infill_line_width", "internal_solid_infill_line_width", "support_line_width", "bridge_line_width"]),
            new("Seam", "param_seam", 3184, ["seam_position", "staggered_inner_seams", "seam_gap", "seam_slope_type", "seam_slope_conditional",
                "scarf_angle_threshold", "scarf_overhang_threshold", "scarf_joint_speed", "seam_slope_start_height", "seam_slope_entire_loop",
                "seam_slope_min_length", "seam_slope_steps", "scarf_joint_flow_ratio", "seam_slope_inner_walls", "role_based_wipe_speed",
                "wipe_speed", "wipe_on_loops", "wipe_inward", "wipe_inward_distance", "wipe_before_external_loop"]),
            new("Precision", "param_precision", 3207, ["slice_closing_radius", "resolution", "enable_arc_fitting", "xy_hole_compensation",
                "xy_contour_compensation", "elefant_foot_compensation", "elefant_foot_layers_density", "elefant_foot_compensation_layers",
                "precise_outer_wall", "precise_z_height", "hole_to_polyhole", "hole_to_polyhole_threshold", "hole_to_polyhole_twisted",
                "hole_to_polyhole_max_edges"]),
            new("Ironing", "param_ironing", 3223, ["ironing_type", "ironing_pattern", "ironing_flow", "ironing_spacing", "ironing_inset",
                "ironing_angle", "ironing_angle_fixed"]),
            new("Z contouring", "param_z_contouring", 3232, ["zaa_enabled", "zaa_minimize_perimeter_height", "zaa_min_z",
                "zaa_dont_alternate_fill_direction"]),
            new("Wall generator", "param_wall_generator", 3240, ["wall_generator", "wall_transition_angle", "wall_transition_filter_deviation",
                "wall_transition_length", "wall_distribution_count", "initial_layer_min_bead_width", "min_bead_width", "min_feature_size",
                "min_length_factor", "wall_maximum_resolution", "wall_maximum_deviation"]),
            new("Walls and surfaces", "param_wall_surface", 3253, ["wall_sequence", "is_infill_first", "wall_direction", "print_flow_ratio",
                "top_solid_infill_flow_ratio", "bottom_solid_infill_flow_ratio", "set_other_flow_ratios", "first_layer_flow_ratio",
                "outer_wall_flow_ratio", "inner_wall_flow_ratio", "overhang_flow_ratio", "sparse_infill_flow_ratio",
                "internal_solid_infill_flow_ratio", "gap_fill_flow_ratio", "support_flow_ratio", "support_interface_flow_ratio",
                "only_one_wall_first_layer", "only_one_wall_top", "min_width_top_surface", "reduce_crossing_wall", "max_travel_detour_distance",
                "small_area_infill_flow_compensation", "small_area_infill_flow_compensation_model"]),
            new("Bridging", "param_bridge", 3283, ["bridge_flow", "internal_bridge_flow", "bridge_density", "internal_bridge_density",
                "thick_bridges", "thick_internal_bridges", "enable_extra_bridge_layer", "dont_filter_internal_bridges", "counterbore_hole_bridging"]),
            new("Overhangs", "param_overhang", 3294, ["detect_overhang_wall", "unsupported_wall_last", "make_overhang_printable",
                "make_overhang_printable_angle", "make_overhang_printable_hole_size", "extra_perimeters_on_overhangs", "overhang_reverse",
                "overhang_reverse_internal_only", "overhang_reverse_threshold"]),
        ]),
        new("Strength", [
            new("Walls", "param_wall", 3306, ["wall_loops", "alternate_extra_wall", "detect_thin_wall"]),
            new("Top/bottom shells", "param_shell", 3311, ["top_shell_layers", "top_shell_thickness", "top_color_penetration_layers",
                "top_surface_density", "top_surface_pattern", "top_surface_fill_order", "top_layer_direction", "top_surface_expansion",
                "top_surface_expansion_margin", "top_surface_expansion_direction", "bottom_shell_layers", "bottom_shell_thickness",
                "bottom_color_penetration_layers", "bottom_surface_density", "bottom_surface_pattern", "bottom_surface_fill_order",
                "bottom_layer_direction", "center_of_surface_pattern", "top_bottom_infill_wall_overlap"]),
            new("Infill", "param_infill", 3333, ["sparse_infill_density", "fill_multiline", "sparse_infill_pattern", "gyroid_optimized",
                "sparse_infill_smooth_factor", "infill_direction", "sparse_infill_rotate_template", "skin_infill_density", "skeleton_infill_density",
                "infill_lock_depth", "skin_infill_depth", "skin_infill_line_width", "skeleton_infill_line_width", "symmetric_infill_y_axis",
                "infill_shift_step", "lateral_lattice_angle_1", "lateral_lattice_angle_2", "infill_overhang_angle", "lightning_overhang_angle",
                "lightning_prune_angle", "lightning_straightening_angle", "infill_anchor_max", "infill_anchor", "internal_solid_infill_pattern",
                "solid_infill_direction", "solid_infill_rotate_template", "gap_fill_target", "filter_out_gap_fill", "separated_infills",
                "infill_wall_overlap"]),
            new("Advanced", "param_advanced", 3365, ["align_infill_direction_to_model", "extra_solid_infills", "bridge_angle",
                "internal_bridge_angle", "relative_bridge_angle", "minimum_sparse_infill_area", "infill_combination",
                "infill_combination_max_layer_height", "detect_narrow_internal_solid_infill", "ensure_vertical_shell_thickness"]),
        ]),
        new("Speed", [
            new("First layer speed", "param_speed_first", 3387, ["initial_layer_speed", "initial_layer_infill_speed", "initial_layer_travel_speed",
                "slow_down_layers"]),
            new("Other layers speed", "param_speed", 3392, ["outer_wall_speed", "inner_wall_speed", "small_perimeter_speed",
                "small_perimeter_threshold", "sparse_infill_speed", "internal_solid_infill_speed", "top_surface_speed", "gap_infill_speed",
                "ironing_speed", "support_speed", "support_interface_speed", "small_support_perimeter_speed", "small_support_perimeter_threshold"]),
            new("Overhang speed", "param_overhang_speed", 3409, ["enable_overhang_speed", "slowdown_for_curled_perimeters",
                // overhang_totally_speed (100%) after the 75% box as Bambu Studio
                new("Overhang speed", ["overhang_1_4_speed", "overhang_2_4_speed", "overhang_3_4_speed", "overhang_4_4_speed", "overhang_totally_speed"]),
                new("Bridge", ["bridge_speed", "internal_bridge_speed"])]),
            new("Travel speed", "param_travel_speed", 3426, ["travel_speed"]),
            new("Acceleration", "param_acceleration", 3429, ["default_acceleration", "outer_wall_acceleration", "inner_wall_acceleration",
                "bridge_acceleration", "sparse_infill_acceleration", "internal_solid_infill_acceleration", "initial_layer_acceleration",
                "initial_layer_travel_acceleration", "top_surface_acceleration", "travel_acceleration", "accel_to_decel_enable",
                "accel_to_decel_factor"]),
            new("Junction Deviation", "param_junction_deviation", 3443, ["default_junction_deviation"]),
            new("Jerk(XY)", "param_jerk", 3446, ["default_jerk", "outer_wall_jerk", "inner_wall_jerk", "infill_jerk", "top_surface_jerk",
                "initial_layer_jerk", "initial_layer_travel_jerk", "travel_jerk"]),
            new("Advanced", "param_advanced", 3456, ["max_volumetric_extrusion_rate_slope", "max_volumetric_extrusion_rate_slope_segment_length",
                "extrusion_rate_smoothing_external_perimeter_only"]),
        ]),
        new("Support", [
            new("Support", "param_support", 3462, ["enable_support", "support_type", "support_style", "support_threshold_angle",
                "support_threshold_overlap", "raft_first_layer_density", "raft_first_layer_expansion", "support_on_build_plate_only",
                "support_critical_regions_only", "support_remove_small_overhang"]),
            new("Raft", "param_raft", 3475, ["raft_layers", "raft_contact_distance"]),
            new("Filament for Supports", "param_support_filament", 3479, ["support_nozzle_diameter",
                // Lix's support_base_material / support_interface_material rows dropped: pick the nozzle directly, as the official app.
                "support_filament", "support_interface_filament", "support_interface_not_for_body"]),
            new("Support ironing", "param_ironing", 3516, ["support_ironing", "support_ironing_pattern", "support_ironing_flow",
                "support_ironing_spacing"]),
            new("Advanced", "param_advanced", 3525, ["support_top_z_distance", "support_bottom_z_distance", "tree_support_wall_count",
                "support_base_pattern", "support_base_pattern_spacing", "support_angle", "support_interface_top_layers",
                "support_interface_bottom_layers", "support_interface_pattern", "support_interface_spacing", "support_interface_min_area",
                "support_bottom_interface_spacing", "support_expansion", "support_object_xy_distance", "support_object_first_layer_gap",
                "bridge_no_support", "max_bridge_length", "independent_support_layer_height", "support_layer_height_step"]),
            // The U1 switch that swaps the organic tree generator heads the tree support group.
            new("Tree supports", "param_support_tree", 3548, [SwitchRow("u1tco_bambu_tree_support"), "tree_support_tip_diameter", "tree_support_branch_distance",
                "tree_support_branch_distance_organic", "tree_support_top_rate", "tree_support_branch_diameter",
                "tree_support_branch_diameter_organic", "tree_support_branch_diameter_angle", "tree_support_branch_angle",
                "tree_support_branch_angle_organic", "tree_support_angle_slow", "tree_support_auto_brim", "tree_support_brim_width"]),
        ]),
        // Not a TabPrint page: the per-filament temperature table (TemperatureTable), under Lix TabFilament's "Print temperature" group.
        new(TemperaturePage, [
            new("Print temperature", "param_extruder_temp", 6155, ["nozzle_temperature", "nozzle_temperature_initial_layer", BedTemperatureKey, BedInitialLayerKey]),
        ]),
        new("Multimaterial", [
            // The U1 switches sit by the original options they change (tower moves after enabling the tower, purge amount and the trial
            // switches after prime_volume, tower-only-on-change-layers after no_sparse_layers).
            new("Prime tower", "param_tower", 3563, ["enable_prime_tower", SwitchRow("u1tco_tower_official_241"), "prime_tower_skip_points",
                "enable_tower_interface_features", "enable_tower_interface_cooldown_during_tower", "prime_tower_enable_framework", "prime_tower_width",
                "prime_volume", SwitchRow("u1tco_prime_by_material"), SwitchRow("u1tco_purge_exact"), SwitchRow("u1tco_skip_tower_ironing"),
                SwitchRow("u1tco_short_toolchange_retract"), SwitchRow("u1tco_tower_wide_fast_purge"),
                SwitchRow("u1tco_tower_unified_wall_filament"), SwitchRow("u1tco_tower_first_layer_fill"), "prime_tower_brim_width", "prime_tower_brim_chamfer", "prime_tower_brim_chamfer_max_width", "prime_tower_infill_gap",
                "wipe_tower_rotation_angle", "wipe_tower_bridging", "wipe_tower_extra_spacing", "wipe_tower_extra_flow",
                "wipe_tower_max_purge_speed", "wipe_tower_wall_type", "wipe_tower_cone_angle", "wipe_tower_extra_rib_length", "wipe_tower_rib_width",
                "wipe_tower_fillet_wall", "wipe_tower_no_sparse_layers", "wipe_tower_sparse_layers_combination",
                "wipe_tower_wall_gap",
                "single_extruder_multi_material_priming"]),
                // The lane tower row (LaneTowerRowKey) is off every page while the lane tower is paused (owner 2026-12-11).
            new("Filament for Features", "param_filament_for_features", 3590, ["outer_wall_filament_id", "inner_wall_filament_id",
                "split_wall_adjust", "split_wall_adjust_filament", "split_wall_adjust_direction", "sparse_infill_filament_id",
                "internal_solid_filament_id", "top_surface_filament_id", "bottom_surface_filament_id", "wipe_tower_filament"]),
            new("Ooze prevention", "param_ooze_prevention", 3603, ["ooze_prevention", "standby_temperature_delta", "preheat_time", "preheat_steps",
                "delta_temperature"]),
            new("Flush options", "param_flush", 3610, ["flush_into_infill", "flush_into_objects", "flush_into_support"]),
            new("Advanced", "advanced", 3614, ["interlocking_beam", "toolchange_ordering", "toolchange_cyclic_order",
                "toolchange_cyclic_first_layer", "interface_shells", "mmu_segmented_region_max_width", "mmu_segmented_region_interlocking_depth",
                "interlocking_beam_width", "interlocking_orientation", "interlocking_beam_layer_count", "interlocking_depth",
                "interlocking_boundary_avoidance"]),
        ]),
        new("Others", [
            new("Skirt", "param_skirt", 3634, ["skirt_loops", "skirt_type", "min_skirt_length", "skirt_distance", "skirt_start_angle", "skirt_speed",
                "skirt_height", "draft_shield", "single_loop_draft_shield"]),
            new("Brim", "param_adhension", 3645, ["brim_type", "brim_width", "brim_object_gap", "brim_flow_ratio", "brim_use_efc_outline",
                "combine_brims", "brim_ears_max_angle", "brim_ears_detection_length", "brim_ears_outer_only"]),
            new("Special mode", "param_special", 3656, ["slicing_mode", "print_sequence", "print_order", "spiral_mode", "spiral_mode_smooth",
                "spiral_mode_max_xy_smoothing", "spiral_starting_flow_ratio", "spiral_finishing_flow_ratio", "timelapse_type",
                "enable_wrapping_detection"]),
            new("Fuzzy skin", "fuzzy_skin", 3669, ["fuzzy_skin", "fuzzy_skin_mode", "fuzzy_skin_noise_type", "fuzzy_skin_point_distance",
                "fuzzy_skin_thickness", "fuzzy_skin_scale", "fuzzy_skin_octaves", "fuzzy_skin_persistence", "fuzzy_skin_ripples_per_layer",
                "fuzzy_skin_ripple_offset", "fuzzy_skin_layers_between_ripple_offset", "fuzzy_skin_first_layer"]),
            // OrcaSlicer 2.5 keeps "Adaptive bed mesh" on the printer page; the sidebar has no printer page and the U1 switch is a project
            // parameter, so its group sits here with the original's title and icon.
            new("Adaptive bed mesh", "param_adaptive_mesh", 5642, [SwitchRow("u1tco_adaptive_mesh")]),
            new("G-code output", "param_gcode", 3683, ["reduce_infill_retraction", "gcode_add_line_number", "gcode_comments", "gcode_label_objects",
                "exclude_object", "filename_format"]),
            new("Change extrusion role G-code", "param_gcode", 3696, ["process_change_extrusion_role_gcode"]),
            new("Post-processing Scripts", "param_gcode", 3707, ["post_process"]),
            // "Slicing Pipeline Plugin" and "Plugin Configuration" are hidden: the engine runs no slicing plugin; the keys stay catalogued
            // as not applied.
            new("Notes", "note", 3725, ["notes"]),
        ]),
    ];
}
