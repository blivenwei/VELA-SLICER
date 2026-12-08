using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Macro;

internal enum ProvisionClass
{
    /// <summary>Derived by this module from the configuration and the call; the writer must not inject it.</summary>
    Module,

    /// <summary>Injected by the writer (<see cref="MacroInjection"/> or <see cref="MacroStateIn"/>).</summary>
    Writer,

    /// <summary>From <see cref="MacroJobState"/> (task input).</summary>
    Job,

    NotProvided,
}

internal enum ProvisionType
{
    Int,
    Float,

    Length,
    Bool,
    String,
    IntVector,
    FloatVector,
    LengthVector,
    BoolVector,

    Unknown,
}

[Flags]
internal enum PointSet
{
    None = 0,
    MachineStart = 1 << InsertionPoint.MachineStart,
    MachineEnd = 1 << InsertionPoint.MachineEnd,
    BeforeLayerChange = 1 << InsertionPoint.BeforeLayerChange,
    LayerChange = 1 << InsertionPoint.LayerChange,
    ChangeFilament = 1 << InsertionPoint.ChangeFilament,
    FilamentStart = 1 << InsertionPoint.FilamentStart,
    FilamentEnd = 1 << InsertionPoint.FilamentEnd,
    MachinePause = 1 << InsertionPoint.MachinePause,
    TemplateCustom = 1 << InsertionPoint.TemplateCustom,
    TimeLapse = 1 << InsertionPoint.TimeLapse,
    PrintingByObject = 1 << InsertionPoint.PrintingByObject,
    ChangeExtrusionRole = 1 << InsertionPoint.ChangeExtrusionRole,
    FileStart = 1 << InsertionPoint.FileStart,
    All = (1 << 13) - 1,
}

/// <summary>One row of the provision table.</summary>
internal sealed record ProvisionEntry(string Name, ProvisionType Type, PointSet Points, ProvisionClass Class, MacroSubscriptClass Subscript, bool Writable)
{
    public bool IsAvailableAt(InsertionPoint point) =>
        (Points & (PointSet)(1 << (int)(point == InsertionPoint.FileStart ? InsertionPoint.MachineStart : point))) != 0; // FileStart 与开打模板同一组变量
}

/// <summary>The single data table of the template variable names (table 3-1): type, insertion points, provider class (M/W/J/—) and
/// subscript class. P2, <see cref="MacroInjection"/> validation and the writer's tests read it.</summary>
internal static class MacroProvision
{
    private static readonly string[] MultiNozzleGlobal =
    [
        "initial_filament_id", "initial_no_support_filament_id", "initial_nozzle_id", "initial_no_support_hotend", "first_filaments",
        "first_non_support_filaments", "first_non_support_hotend", "nozzle_diameter_at_nozzle_id", "filament_ids",
        "nozzle_volume_types", "flush_temperatures", "flush_volumetric_speeds", "has_tpu_in_first_layer", "hold_chamber_temp_for_flat_print",
        "min_vitrification_temperature", "max_additional_fan", "is_all_bbl_filament", "extruded_volume", "max_print_z",
    ];

    // Declared after the name arrays above: static fields initialise in textual order.
    private static readonly Dictionary<string, ProvisionEntry> Table = Build();

    /// <summary>Names whose same-named configuration key is ignored with a W-CFG record (<c>chamber_cooling_mode</c>).</summary>
    public static IReadOnlyList<string> ShadowsConfiguration { get; } = ["chamber_cooling_mode"];

    public static int Count => Table.Count;

    public static bool TryGet(string name, out ProvisionEntry? entry) => Table.TryGetValue(name, out entry);

    public static bool Contains(string name) => Table.ContainsKey(name);

    public static IReadOnlyList<ProvisionEntry> All()
    {
        var sorted = new SortedDictionary<string, ProvisionEntry>(StringComparer.Ordinal);
        foreach (ProvisionEntry e in Rows())
        {
            sorted.Add(e.Name, e);
        }

        return [.. sorted.Values];
    }

    private static Dictionary<string, ProvisionEntry> Build()
    {
        var table = new Dictionary<string, ProvisionEntry>(StringComparer.Ordinal);
        foreach (ProvisionEntry e in Rows())
        {
            table.Add(e.Name, e);
        }

        return table;
    }

    private const PointSet Change = PointSet.ChangeFilament;
    private const PointSet FilamentStartEnd = PointSet.FilamentStart | PointSet.FilamentEnd;

    private static IEnumerable<ProvisionEntry> Rows()
    {
        const MacroSubscriptClass PF = MacroSubscriptClass.PerFilament;
        const MacroSubscriptClass OT = MacroSubscriptClass.Other;
        const ProvisionClass M = ProvisionClass.Module;
        const ProvisionClass W = ProvisionClass.Writer;
        const ProvisionClass J = ProvisionClass.Job;
        const ProvisionClass N = ProvisionClass.NotProvided;
        const PointSet All = PointSet.All;

        static ProvisionEntry R(string name, ProvisionType type, PointSet points, ProvisionClass cls, MacroSubscriptClass sub = OT, bool writable = false) =>
            new(name, type, points, cls, sub, writable);

        // ---- global (all insertion points): 66
        yield return R("initial_extruder", ProvisionType.Int, All, W);
        yield return R("initial_tool", ProvisionType.Int, All, M);
        yield return R("current_extruder", ProvisionType.Int, All, M);
        yield return R("current_head", ProvisionType.Int, All, M);

        // 原版占位解析器的常驻变量：开打前置为首用耗材，每次换料后改为新耗材〔Lix 3bd21e04 GCode.cpp〕；换料模板按旧耗材、耗材起止模板按 filament_extruder_id 覆盖，层变化按写出器当前耗材。
        // U1 每头一个喷嘴、非多喷嘴机型：喷嘴号与热端号都等于头号。
        foreach (string name in new[] { "current_filament_id", "current_extruder_id", "current_nozzle_id", "current_hotend" })
        {
            yield return R(name, ProvisionType.Int, All, M);
        }
        yield return R("initial_no_support_extruder", ProvisionType.Int, All, N);
        yield return R("is_extruder_used", ProvisionType.BoolVector, All, W, PF);
        yield return R("num_extruders", ProvisionType.Int, All, M);
        yield return R("has_wipe_tower", ProvisionType.Bool, All, W);
        yield return R("total_layer_count", ProvisionType.Int, All, W);
        yield return R("total_toolchanges", ProvisionType.Int, All, W);
        yield return R("first_layer_print_min", ProvisionType.FloatVector, All, J);
        yield return R("first_layer_print_max", ProvisionType.FloatVector, All, J);
        yield return R("first_layer_print_size", ProvisionType.FloatVector, All, J);
        yield return R("first_layer_center_no_wipe_tower", ProvisionType.FloatVector, All, J);
        yield return R("first_layer_height", ProvisionType.Float, All, M);
        yield return R("print_bed_min", ProvisionType.FloatVector, All, M);
        yield return R("print_bed_max", ProvisionType.FloatVector, All, M);
        yield return R("print_bed_size", ProvisionType.FloatVector, All, M);
        yield return R("bed_temperature", ProvisionType.IntVector, All, M, PF);
        yield return R("bed_temperature_initial_layer", ProvisionType.IntVector, All, M, PF);
        yield return R("first_layer_bed_temperature", ProvisionType.IntVector, All, M, PF);
        yield return R("bed_temperature_initial_layer_single", ProvisionType.Int, All, M);
        yield return R("first_layer_temperature", ProvisionType.IntVector, All, M, PF);
        yield return R("temperature", ProvisionType.IntVector, All, M, PF);
        yield return R("retract_length", ProvisionType.FloatVector, All, M, PF);
        yield return R("overall_chamber_temperature", ProvisionType.Int, All, M); // 已用耗材 chamber_temperature 的最大值
        yield return R("curr_bed_type", ProvisionType.String, All, M);
        yield return R("chamber_cooling_mode", ProvisionType.Int, All, M);
        yield return R("filament_cooling_before_tower", ProvisionType.FloatVector, All, N, PF); // 原版换料时首层、塔接口层置 0，未实现
        yield return R("max_print_height", ProvisionType.Float, All, M);
        yield return R("max_layer_z", ProvisionType.Length, All, W);
        yield return R("current_object_idx", ProvisionType.Int, All, W);
        yield return R("plate_name", ProvisionType.String, All, J);
        yield return R("print_preset", ProvisionType.String, All, M);
        yield return R("printer_preset", ProvisionType.String, All, M);
        yield return R("input_filename_base", ProvisionType.String, All, J);
        yield return R("timestamp", ProvisionType.String, All, J);
        yield return R("year", ProvisionType.Int, All, J);
        yield return R("month", ProvisionType.Int, All, J);
        yield return R("day", ProvisionType.Int, All, J);
        yield return R("hour", ProvisionType.Int, All, J);
        yield return R("minute", ProvisionType.Int, All, J);
        yield return R("second", ProvisionType.Int, All, J);
        yield return R("zhop", ProvisionType.Float, All, N);
        yield return R("outer_wall_volumetric_speed", ProvisionType.Float, All, N);
        yield return R("adaptive_bed_mesh_min", ProvisionType.FloatVector, All, J);
        yield return R("adaptive_bed_mesh_max", ProvisionType.FloatVector, All, J);
        yield return R("bed_mesh_probe_count", ProvisionType.IntVector, All, J);
        yield return R("bed_mesh_algo", ProvisionType.String, All, J);
        foreach (string name in MultiNozzleGlobal)
        {
            yield return R(name, ProvisionType.Unknown, All, N);
        }

        // ---- state (all insertion points): 4 — through MacroStateIn
        yield return R("position", ProvisionType.LengthVector, All, W, OT, writable: true);
        yield return R("e_retracted", ProvisionType.LengthVector, All, W, PF, writable: true);
        yield return R("e_restart_extra", ProvisionType.LengthVector, All, W, PF, writable: true);
        yield return R("e_position", ProvisionType.LengthVector, All, W, PF);

        // ---- layer (all insertion points): 3
        yield return R("layer_num", ProvisionType.Int, All, W);
        yield return R("layer_z", ProvisionType.Length, All, W);
        yield return R("extruded_weight_total", ProvisionType.Float, All, N);

        // ---- change_filament_gcode: 43
        yield return R("previous_extruder", ProvisionType.Int, Change, W);
        yield return R("next_extruder", ProvisionType.Int, Change, W);
        yield return R("next_head", ProvisionType.Int, Change, M);
        foreach (string name in new[] { "next_filament_id", "next_nozzle_id", "next_hotend" })
        {
            yield return R(name, ProvisionType.Int, Change, M);
        }
        yield return R("toolchange_z", ProvisionType.Length, Change, W);
        yield return R("toolchange_count", ProvisionType.Int, Change, W);
        yield return R("old_retract_length", ProvisionType.Float, Change, M);
        yield return R("new_retract_length", ProvisionType.Float, Change, M);
        yield return R("old_retract_length_toolchange", ProvisionType.Float, Change, M);
        yield return R("new_retract_length_toolchange", ProvisionType.Float, Change, M);
        yield return R("old_filament_temp", ProvisionType.Int, Change, M);
        yield return R("new_filament_temp", ProvisionType.Int, Change, M);
        yield return R("old_filament_e_feedrate", ProvisionType.Int, Change, N);
        yield return R("new_filament_e_feedrate", ProvisionType.Int, Change, N);
        foreach (string name in new[] { "flush_length", "flush_length_1", "flush_length_2", "flush_length_3", "flush_length_4", "first_flush_volume", "second_flush_volume" })
        {
            yield return R(name, ProvisionType.Float, Change, N);
        }

        yield return R("x_after_toolchange", ProvisionType.Length, Change, W, OT, writable: true);
        yield return R("y_after_toolchange", ProvisionType.Length, Change, W, OT, writable: true);
        yield return R("z_after_toolchange", ProvisionType.Length, Change, W, OT, writable: true);
        yield return R("wipe_avoid_perimeter", ProvisionType.Bool, Change, N);
        yield return R("wipe_avoid_pos_x", ProvisionType.Float, Change, N);
        foreach (string name in new[] { "travel_point_1_x", "travel_point_1_y", "travel_point_2_x", "travel_point_2_y", "travel_point_3_x", "travel_point_3_y" })
        {
            yield return R(name, ProvisionType.Float, Change, N);
        }

        yield return R("relative_e_axis", ProvisionType.Bool, Change, M);
        yield return R("fan_speed", ProvisionType.Int, Change, M);
        // 原多喷嘴专用的最后 4 个照原版由写出器提供（〔Lix 3bd21e04 GCode.cpp〕）：
        // next_wipe_x/y 只在非塔换料注入，塔路径原版不定义（引用即求值失败，按不支持的变量报告）。
        yield return R("new_extruder_retracted_length", ProvisionType.Length, Change, W);
        yield return R("is_prime_tower_interface", ProvisionType.Bool, Change, W);
        yield return R("next_wipe_x", ProvisionType.Float, Change, W);
        yield return R("next_wipe_y", ProvisionType.Float, Change, W);

        // ---- filament start / end: 4
        yield return R("filament_extruder_id", ProvisionType.Int, FilamentStartEnd, W);
        yield return R("retraction_distance_when_cut", ProvisionType.Float, PointSet.FilamentStart, N);
        yield return R("long_retraction_when_cut", ProvisionType.Bool, PointSet.FilamentStart, N);
        yield return R("during_print_exhaust_fan_speed_num", ProvisionType.Int, FilamentStartEnd, N);

        // ---- time-lapse: 9
        // 传统路径由写出器注入（Lix GCode.cpp）；in_head_wrap_detect_zone 原版此处不设。
        foreach (string name in new[] { "most_used_physical_extruder_id", "curr_physical_extruder_id", "timelapse_pos_x", "timelapse_pos_y" })
        {
            yield return R(name, ProvisionType.Int, PointSet.TimeLapse, W);
        }

        foreach (string name in new[] { "has_timelapse_safe_pos", "farthest_point_timelapse_enabled", "timelapse_inline_photo", "clear_to_x0" })
        {
            yield return R(name, ProvisionType.Bool, PointSet.TimeLapse, W);
        }

        yield return R("in_head_wrap_detect_zone", ProvisionType.Bool, PointSet.TimeLapse, N);

        // ---- pause: 1; extrusion role: 2
        yield return R("color_change_extruder", ProvisionType.Int, PointSet.MachinePause, N);
        yield return R("extrusion_role", ProvisionType.String, PointSet.ChangeExtrusionRole, W);
        yield return R("last_extrusion_role", ProvisionType.String, PointSet.ChangeExtrusionRole, W);

        // ---- layer change: 3 (Lix GCode.cpp: the bed-mass Y acceleration limit and printed mass, layer_change_gcode only)
        yield return R("curr_y_acceleration_limit", ProvisionType.Float, PointSet.LayerChange, N);
        yield return R("curr_accumulated_mass", ProvisionType.Float, PointSet.LayerChange, N);
        yield return R("curr_layer_mass", ProvisionType.Float, PointSet.LayerChange, N);
    }

}
