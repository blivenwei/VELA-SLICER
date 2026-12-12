using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 由 P8 的声明键 <see cref="ConfigView"/> 构造 <see cref="WriterSettings"/>。
/// 按头键取逻辑耗材 f 所在头 <c>filament_map[f] − 1</c> 的值；耗材覆盖键（<c>filament_*</c>）非 nil 时取代按头值。百分比键按其基准键解析；封顶在写出时按当前头。
/// 工艺槽位键读 <c>processHead</c> 那一列；各头值不同时 P8 每个已用头各建一份。值缺省、未解析或超出支持范围：以"不支持"终止。
/// K 类键（<c>use_firmware_retraction</c>、<c>retract_before_wipe</c>、<c>print_sequence</c>、<c>spiral_mode</c>）只由 P2 判定，写出器不读，按到达 P8
/// 时的固定值处理（0、0%、by layer、0）。
/// 生产表（<see cref="ConfirmedDimensions.Production"/>）中尚无这一组键量纲，确认之前 <see cref="Declaration"/> 只能用测试表构造。
/// </summary>
internal static partial class WriterSettingsBuilder
{
    private const string Owner = "P8";
    private const string ReasonCode = "E-SUP-CONFIG";

    /// <summary>
    /// 本构造器按类型读取的键及其量纲。ConfigView 的按耗材读取只有 <see cref="ConfigView.GetFilamentNumber"/>（量纲 NonLength），因此按耗材的长度键与整数键在此登记为
    /// NonLength、由本类自行换算（mm → nm、取整）；确认量纲或 ConfigView 增加按耗材的长度 / 整数读取后改回。
    /// </summary>
    public static IReadOnlyList<(string Key, KeyDimension Dimension)> Keys { get; } =
    [
        // 耗材（按耗材 / 耗材 × 变体槽位）
        ("filament_map", KeyDimension.WholeNumber),
        ("filament_diameter", KeyDimension.Length),
        ("filament_flow_ratio", KeyDimension.NonLength),
        ("enable_pressure_advance", KeyDimension.Boolean),
        ("pressure_advance", KeyDimension.NonLength),
        ("enable_change_pressure_when_wiping", KeyDimension.Boolean),
        ("ramming_pressure_advance_value", KeyDimension.NonLength),
        ("adaptive_pressure_advance", KeyDimension.Boolean),
        ("adaptive_pressure_advance_overhangs", KeyDimension.Boolean),
        ("adaptive_pressure_advance_bridges", KeyDimension.NonLength),
        ("filament_max_volumetric_speed", KeyDimension.NonLength),
        ("filament_density", KeyDimension.NonLength),
        ("filament_cost", KeyDimension.NonLength),
        ("nozzle_temperature", KeyDimension.NonLength),
        ("nozzle_temperature_initial_layer", KeyDimension.NonLength),
        ("nozzle_temperature_range_high", KeyDimension.NonLength),
        ("additional_cooling_fan_speed", KeyDimension.NonLength),
        ("slow_down_for_layer_cooling", KeyDimension.Boolean),
        ("dont_slow_down_outer_wall", KeyDimension.Boolean),
        (Config.OverhangCoolingThreshold.Key, KeyDimension.Enumeration), // 2.4.2 / Bambu coEnums（D-CFG-015 2.2）
        ("slow_down_layer_time", KeyDimension.NonLength),
        ("slow_down_min_speed", KeyDimension.NonLength),
        ("close_fan_the_first_x_layers", KeyDimension.WholeNumber),
        ("fan_min_speed", KeyDimension.NonLength),
        ("fan_max_speed", KeyDimension.NonLength),
        ("fan_cooling_layer_time", KeyDimension.NonLength),
        ("full_fan_speed_layer", KeyDimension.WholeNumber),
        ("cool_plate_temp", KeyDimension.NonLength),
        ("eng_plate_temp", KeyDimension.NonLength),
        ("graphic_effect_plate_temp", KeyDimension.NonLength),
        ("hot_plate_temp", KeyDimension.NonLength),
        ("supertack_plate_temp", KeyDimension.NonLength),
        ("textured_cool_plate_temp", KeyDimension.NonLength),
        ("textured_plate_temp", KeyDimension.NonLength),
        ("cool_plate_temp_initial_layer", KeyDimension.NonLength), // 逐件打印实例之间的首层热床
        ("eng_plate_temp_initial_layer", KeyDimension.NonLength),
        ("graphic_effect_plate_temp_initial_layer", KeyDimension.NonLength),
        ("hot_plate_temp_initial_layer", KeyDimension.NonLength),
        ("supertack_plate_temp_initial_layer", KeyDimension.NonLength),
        ("textured_cool_plate_temp_initial_layer", KeyDimension.NonLength),
        ("textured_plate_temp_initial_layer", KeyDimension.NonLength),

        ("nozzle_diameter", KeyDimension.Length),
        ("retraction_length", KeyDimension.Length),
        ("retraction_speed", KeyDimension.NonLength),
        ("deretraction_speed", KeyDimension.NonLength),
        ("retraction_minimum_travel", KeyDimension.Length),
        ("retract_when_changing_layer", KeyDimension.Boolean),
        ("retract_restart_extra", KeyDimension.Length),
        ("retract_restart_extra_toolchange", KeyDimension.Length),
        ("retract_length_toolchange", KeyDimension.Length),
        ("wipe", KeyDimension.Boolean),
        ("wipe_distance", KeyDimension.Length),
        ("retract_before_wipe", KeyDimension.NonLength),
        ("retract_after_wipe", KeyDimension.NonLength),
        ("z_hop", KeyDimension.Length),
        ("z_hop_types", KeyDimension.Enumeration),
        ("retract_lift_enforce", KeyDimension.Enumeration),
        ("travel_slope", KeyDimension.NonLength),
        ("retract_lift_above", KeyDimension.ZLength),
        ("retract_lift_below", KeyDimension.ZLength),

        // 耗材覆盖键；三个附录A 类型待核对的键按文本读、自行解析数值
        ("filament_retraction_length", KeyDimension.Length),
        ("filament_retraction_speed", KeyDimension.NonLength),
        ("filament_deretraction_speed", KeyDimension.NonLength),
        ("filament_retraction_minimum_travel", KeyDimension.Length),
        ("filament_retract_length_toolchange", KeyDimension.Length),
        ("filament_wipe_distance", KeyDimension.Length),
        ("filament_retract_before_wipe", KeyDimension.NonLength),
        ("filament_retract_after_wipe", KeyDimension.NonLength),
        ("filament_z_hop", KeyDimension.Length),

        // 布尔 / 枚举 / 文本类型的耗材覆盖槽位键：经 GetFilamentNumber 只取"该槽位是否为 nil"，值由生效值文本取得（见 Reader.SlotOverrideText）
        ("filament_retract_when_changing_layer", KeyDimension.Boolean),
        ("filament_wipe", KeyDimension.Boolean),
        ("filament_z_hop_types", KeyDimension.Enumeration),
        ("filament_retract_lift_enforce", KeyDimension.Enumeration),
        ("filament_retract_restart_extra", KeyDimension.Length),
        ("filament_retract_restart_extra_toolchange", KeyDimension.Length),
        ("filament_retract_lift_above", KeyDimension.ZLength),
        ("filament_retract_lift_below", KeyDimension.ZLength),

        ("outer_wall_speed", KeyDimension.NonLength),
        ("inner_wall_speed", KeyDimension.NonLength),
        ("sparse_infill_speed", KeyDimension.NonLength),
        ("internal_solid_infill_speed", KeyDimension.NonLength),
        ("top_surface_speed", KeyDimension.NonLength),
        ("gap_infill_speed", KeyDimension.NonLength),
        ("bridge_speed", KeyDimension.NonLength),
        ("internal_bridge_speed", KeyDimension.NonLengthOrPercent),
        ("small_perimeter_speed", KeyDimension.NonLengthOrPercent),
        ("overhang_1_4_speed", KeyDimension.NonLength),
        ("overhang_2_4_speed", KeyDimension.NonLength),
        ("overhang_3_4_speed", KeyDimension.NonLength),
        ("overhang_4_4_speed", KeyDimension.NonLength),
        (BambuOverhangKeys.TotallySpeed, KeyDimension.NonLength), // 完全悬空墙速度（Bambu 原版选项）
        ("enable_overhang_speed", KeyDimension.Boolean),
        ("slowdown_for_curled_perimeters", KeyDimension.NonLength),
        ("bridge_line_width", KeyDimension.LengthOrPercent),
        ("inner_wall_line_width", KeyDimension.LengthOrPercent), // Overhang wall 段在 bridge_line_width = 0 时的线宽
        ("outer_wall_line_width", KeyDimension.LengthOrPercent), // 变线宽外墙的悬垂分档名义线宽
        ("thick_bridges", KeyDimension.Boolean),
        ("initial_layer_line_width", KeyDimension.LengthOrPercent), // 裙边线宽
        ("line_width", KeyDimension.LengthOrPercent), // 线宽键为 0 的回落
        ("enable_overhang_bridge_fan", KeyDimension.Boolean),
        ("overhang_fan_speed", KeyDimension.NonLength),
        ("overhang_fan_threshold", KeyDimension.Enumeration), // 原版 coEnums
        ("internal_bridge_fan_speed", KeyDimension.WholeNumber),
        ("reduce_fan_stop_start_freq", KeyDimension.Boolean),
        ("initial_layer_fan_speed", KeyDimension.WholeNumber),
        ("support_material_interface_fan_speed", KeyDimension.WholeNumber),
        ("ironing_fan_speed", KeyDimension.WholeNumber),
        ("part_cooling_fan_min_pwm", KeyDimension.WholeNumber),
        ("auxiliary_fan", KeyDimension.Boolean),
        ("tool_change_temprature_wait", KeyDimension.Boolean), // 键名拼写照原版
        ("ooze_prevention", KeyDimension.Boolean),             // 第 2 层喷嘴温度切哪些头
        ("single_extruder_multi_material", KeyDimension.Boolean), // 结束段只写当前耗材的 filament_end（R1 审计 WP-4 第 112 行）
        ("fan_speedup_time", KeyDimension.NonLength),
        ("fan_kickstart", KeyDimension.NonLength),
        ("fan_speedup_overhangs", KeyDimension.Boolean),
        ("support_speed", KeyDimension.NonLength),
        ("support_interface_speed", KeyDimension.NonLength),
        ("initial_layer_speed", KeyDimension.NonLength),
        ("initial_layer_infill_speed", KeyDimension.NonLength),
        ("support_transition_speed", KeyDimension.NonLength), // 按头（原版 coFloats）
        ("skirt_speed", KeyDimension.NonLength),
        ("slow_down_layers", KeyDimension.WholeNumber),
        ("travel_speed", KeyDimension.NonLength),
        ("initial_layer_travel_speed", KeyDimension.NonLengthOrPercent),
        ("travel_speed_z", KeyDimension.NonLength),

        ("print_flow_ratio", KeyDimension.NonLength),
        ("first_layer_flow_ratio", KeyDimension.NonLength),
        ("outer_wall_flow_ratio", KeyDimension.NonLength),
        ("inner_wall_flow_ratio", KeyDimension.NonLength),
        ("sparse_infill_flow_ratio", KeyDimension.NonLength),
        ("internal_solid_infill_flow_ratio", KeyDimension.NonLength),
        ("top_solid_infill_flow_ratio", KeyDimension.NonLength),
        ("bottom_solid_infill_flow_ratio", KeyDimension.NonLength),
        ("bridge_flow", KeyDimension.NonLength),
        ("internal_bridge_flow", KeyDimension.NonLength),
        ("overhang_flow_ratio", KeyDimension.NonLength),
        ("gap_fill_flow_ratio", KeyDimension.NonLength),
        ("support_flow_ratio", KeyDimension.NonLength),
        ("support_interface_flow_ratio", KeyDimension.NonLength),
        ("support_transition_flow_ratio", KeyDimension.NonLength),
        ("brim_flow_ratio", KeyDimension.NonLength),

        ("default_acceleration", KeyDimension.NonLength),
        ("initial_layer_acceleration", KeyDimension.NonLength),
        ("initial_layer_travel_acceleration", KeyDimension.NonLengthOrPercent),
        ("travel_acceleration", KeyDimension.NonLength),
        ("outer_wall_acceleration", KeyDimension.NonLength),
        ("inner_wall_acceleration", KeyDimension.NonLength),
        ("top_surface_acceleration", KeyDimension.NonLength),
        ("sparse_infill_acceleration", KeyDimension.NonLengthOrPercent),
        ("internal_solid_infill_acceleration", KeyDimension.NonLengthOrPercent),
        ("bridge_acceleration", KeyDimension.NonLengthOrPercent),
        ("accel_to_decel_enable", KeyDimension.Boolean),
        ("gcode_comments", KeyDimension.Boolean),
        ("accel_to_decel_factor", KeyDimension.NonLength),
        ("machine_max_acceleration_extruding", KeyDimension.NonLength),
        ("machine_max_acceleration_travel", KeyDimension.NonLength),
        ("machine_max_acceleration_x", KeyDimension.NonLength),
        ("machine_max_acceleration_y", KeyDimension.NonLength),

        ("default_jerk", KeyDimension.NonLength),
        ("initial_layer_jerk", KeyDimension.NonLength),
        ("outer_wall_jerk", KeyDimension.NonLength),
        ("inner_wall_jerk", KeyDimension.NonLength),
        ("top_surface_jerk", KeyDimension.NonLength),
        ("infill_jerk", KeyDimension.NonLength),
        ("travel_jerk", KeyDimension.NonLength),
        ("initial_layer_travel_jerk", KeyDimension.NonLengthOrPercent),
        ("machine_max_jerk_x", KeyDimension.NonLength),
        ("machine_max_jerk_y", KeyDimension.NonLength),

        // 其他与判定用
        ("role_based_wipe_speed", KeyDimension.Boolean),
        ("wipe_on_loops", KeyDimension.Boolean), // 外墙环内移，区域键
        ("wall_loops", KeyDimension.WholeNumber), // 内移只在 wall_loops > 1 时做，区域键
        ("wipe_speed", KeyDimension.NonLengthOrPercent),
        ("reduce_infill_retraction", KeyDimension.Boolean),
        ("set_other_flow_ratios", KeyDimension.Boolean),
        ("exclude_object", KeyDimension.Boolean),
        ("gcode_label_objects", KeyDimension.Boolean),
        ("enable_prime_tower", KeyDimension.Boolean),
        ("enable_filament_ramming", KeyDimension.Boolean),
        ("curr_bed_type", KeyDimension.Enumeration),
        ("bed_temperature_formula", KeyDimension.Enumeration),
        ("nozzle_height", KeyDimension.Length),
        ("printable_height", KeyDimension.ZLength),
        ("printable_area", KeyDimension.PointLength),                     // 运动终点断言
        ("z_offset", KeyDimension.Length),                                // 坐标偏移
        ("extruder_offset", KeyDimension.PointLength),

        // 螺旋花瓶逐层启用：与 P7t 同一类型化读取
        ("skirt_height", KeyDimension.WholeNumber),
        ("skirt_loops", KeyDimension.WholeNumber),
        ("draft_shield", KeyDimension.Enumeration),
        ("brim_type", KeyDimension.Enumeration),
        ("brim_width", KeyDimension.Length),
    ];

    /// <summary>
    /// 按文本读取的按耗材键：布尔、文本类型的按耗材键 ConfigView 没有按元素的读取，只能取生效值文本自行拆分（<see cref="Reader"/>）。
    /// </summary>
    public static IReadOnlyList<string> TextKeys { get; } =
    [
        "filament_type",
        "wipe_inward", "wipe_inward_distance", // 外墙环内收擦嘴；区域键，coBool / coFloatOrPercent 按文本读
        "print_extruder_id", "print_extruder_variant", // 写出器按头取列、不再读，声明保留（P7t 声明并集不变）
        Pipeline.Stages.ExtruderAreas.AreaKey, Pipeline.Stages.ExtruderAreas.HeightKey, // 各头可打印范围（原版 coPointsGroups / 可空 coFloats，按文本读）
        "raft_layers", // 只作断言：首几层过渡的"无筏层"前提（P2 判 RAFT / SUPPORT）
        "ironing_speed", "filament_ironing_speed", // 熨烫速度（原版 coFloat / 可空 coFloats，按文本读）

        // 螺旋花瓶后处理与逐层启用（按文本读，缺键取原版缺省）
        "spiral_mode", "spiral_mode_smooth", "spiral_mode_max_xy_smoothing", "spiral_starting_flow_ratio", "spiral_finishing_flow_ratio",
        "resolution", "bottom_shell_layers",

        // 圆弧拟合（原版 coBool，按文本读，缺键取原版缺省 0）
        "enable_arc_fitting",

        // 自适应压力提前模型（原版 coStrings，按文本读）
        "adaptive_pressure_advance_model",

        // 压力均衡（原版 coFloat / coBool，按文本读，缺键取原版缺省 0、3、0）
        "max_volumetric_extrusion_rate_slope", "max_volumetric_extrusion_rate_slope_segment_length", "extrusion_rate_smoothing_external_perimeter_only",

        // 缩略图（不写缩略图块，配置要求时发 W-GC-007）
        "thumbnails",

        // 排气扇（原版 coBool / coBools / coInts，按文本读，缺键取原版缺省 1、0、1、1、60、80）
        "support_air_filtration", "activate_air_filtration", "activate_air_filtration_during_print", "activate_air_filtration_on_completion",
        "during_print_exhaust_fan_speed", "complete_print_exhaust_fan_speed",

        // 腔温（原版 coBools / coInts，按文本读，缺键取原版缺省 0、0）
        "activate_chamber_temp_control", "chamber_temperature",

        // 外墙共振规避（原版 coBool / coFloat，按文本读，缺键取原版缺省 0、70、120）
        "resonance_avoidance", "min_resonance_avoidance_speed", "max_resonance_avoidance_speed",

        // 手动换料（原版 coBool，按文本读，缺键取原版缺省 0）
        "manual_filament_change",

        // 多头预热预冷（原版 coBool / coFloats / coInts，可空，按文本读，缺键或 nil 取原版缺省 0、2、2、0、0）
        "enable_pre_heating", "hotend_heating_rate", "hotend_cooling_rate", "filament_pre_cooling_temperature", "filament_preheat_temperature_delta",

        // 避免跨墙空驶（原版 coBool / coFloatOrPercent，按文本读，缺键取原版缺省 0）
        GcodeSupportRules.CrossingWallKey, GcodeSupportRules.CrossingDetourKey,

        // 逐件打印的打印结束出口抬升（按文本读，缺键按 by layer）
        Pipeline.Stages.SequentialPrint.Key,

        // 换头回抽封顶试验开关（宿主开关，按文本读，缺键为 0）
        U1tcoSwitches.ShortToolchangeRetractKey,

        // 校准件参数（宿主键，按文本读，缺键或空为不是校准件）
        CalibParams.Key,

        // 小面积流量补偿（原版 coBool / coStrings / 图案枚举，按文本读，缺键取原版缺省：开关 0，图案不在补偿集合）
        SmallAreaFlowKey, SmallAreaFlowModelKey, "bottom_surface_pattern", "internal_solid_infill_pattern", "top_surface_pattern",

        // 自适应体积流量（原版 coBools（可空） / coStrings，按文本读，缺键取原版缺省：开关 0，系数空串）
        AdaptiveVolumetricKey, VolumetricCoefficientsKey,
    ];

    internal const string AdaptiveVolumetricKey = "filament_adaptive_volumetric_speed";

    internal const string VolumetricCoefficientsKey = "volumetric_speed_coefficients";

    internal const string SmallAreaFlowKey = "small_area_infill_flow_compensation";

    internal const string SmallAreaFlowModelKey = "small_area_infill_flow_compensation_model";

    /// <summary>卷边降速是否生效：任一视图开了 <c>enable_overhang_speed</c>（原版估计卷边的条件）且任一视图开了
    /// <c>slowdown_for_curled_perimeters</c>（原版写出时才用卷边线；两键各头一致，取头 0）时才在 P7 估计卷边；否则卷边线对输出无影响。</summary>
    internal static bool CurledDetectionOn(ConfigView global, IReadOnlyDictionary<int, ConfigView> objects, IReadOnlyDictionary<int, ConfigView> regions)
    {
        ArgumentNullException.ThrowIfNull(global);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(regions);
        bool speed = false, curled = false;
        void Check(ConfigView view)
        {
            ConfigRead<bool> e = view.GetBool("enable_overhang_speed", 0);
            speed |= e.IsOk && e.Value;
            ConfigRead<ConfigNumberValue> c = view.GetNumber("slowdown_for_curled_perimeters", 0);
            curled |= c.IsOk && c.Value.Value != 0;
        }

        Check(global);
        foreach (KeyValuePair<int, ConfigView> kv in objects)
        {
            Check(kv.Value); // 只求"任一"，次序无关
        }

        foreach (KeyValuePair<int, ConfigView> kv in regions)
        {
            Check(kv.Value);
        }

        return speed && curled;
    }

    /// <summary><c>reduce_crossing_wall</c> 是否打开（文本 <c>1</c>；缺键为原版缺省 0）。P7 用；写出器设置按 <see cref="CrossingWall"/> 读（其余写法判不支持）。</summary>
    internal static bool CrossingWallOn(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        ConfigRead<string> t = view.GetText(GcodeSupportRules.CrossingWallKey);
        return t.IsOk && t.Value.Trim() == "1";
    }

    private static bool CrossingWall(ConfigView view)
    {
        ConfigRead<string> t = view.GetText(GcodeSupportRules.CrossingWallKey);
        if (t.Status == ReadStatus.Missing)
        {
            return false;
        }

        string v = t.IsOk ? t.Value.Trim() : "";
        return v switch
        {
            "0" => false,
            "1" => true,
            _ => throw Unsupported(GcodeSupportRules.CrossingWallKey, t.IsOk && t.Value.Length > 0 ? t.Value : Pipeline.Stages.SupportRuleEval.MissingValue, "reduce_crossing_wall must be 0 or 1"),
        };
    }

    /// <summary><c>max_travel_detour_distance</c>（开关打开时；缺键为原版缺省 0）：不是数值或数值后跟 <c>%</c>（原版 coFloatOrPercent 读不出）判不支持。</summary>
    private static CrossingDetour Detour(ConfigView view)
    {
        ConfigRead<string> t = view.GetText(GcodeSupportRules.CrossingDetourKey);
        if (t.Status == ReadStatus.Missing)
        {
            return default;
        }

        return t.IsOk && CrossingDetour.TryParse(t.Value, out CrossingDetour d)
            ? d
            : throw Unsupported(GcodeSupportRules.CrossingDetourKey, t.IsOk && t.Value.Length > 0 ? t.Value : Pipeline.Stages.SupportRuleEval.MissingValue, "max_travel_detour_distance must be a number or a percentage");
    }

    /// <summary><c>wipe_inward_distance</c>（缺键或读不出取原版缺省 50%）：数值后跟 <c>%</c> 为百分比。</summary>
    private static (double Value, bool Percent) InwardDistance(ConfigView view)
    {
        if (view.GetText("wipe_inward_distance") is not { IsOk: true } t)
        {
            return (50, true);
        }

        string v = t.Value.Trim();
        bool percent = v.EndsWith('%');
        return double.TryParse(percent ? v[..^1] : v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? (d, percent) : (50, true);
    }

    /// <summary>P8 写出器设置的读取声明。生产中传 <see cref="ConfirmedDimensions.Production"/>。</summary>
    public static ConfigReadDeclaration Declaration(ConfirmedDimensions dimensions)
    {
        var keys = new List<(string, ConfigAccess)>(Keys.Count + TextKeys.Count);
        foreach ((string key, KeyDimension _) in Keys)
        {
            keys.Add((key, ConfigAccess.Typed));
        }

        foreach (string key in TextKeys)
        {
            keys.Add((key, ConfigAccess.Text));
        }

        return ConfigReadDeclaration.Create(Owner, keys, [], dimensions);
    }

    /// <summary>写出类物体键：只有写出器读取的物体类键，按物体生效。原版写出时把当前物体的配置叠到打印配置上〔Lix GCode.cpp〕。</summary>
    internal static readonly string[] ObjectKeys =
    [
        "bridge_acceleration", "default_acceleration", "initial_layer_acceleration", "inner_wall_acceleration", "internal_solid_infill_acceleration",
        "outer_wall_acceleration", "sparse_infill_acceleration", "top_surface_acceleration", "travel_acceleration",
        "default_jerk", "infill_jerk", "initial_layer_jerk", "inner_wall_jerk", "outer_wall_jerk", "top_surface_jerk", "travel_jerk", // 加加速度〔Lix PrintConfig.hpp〕
        "brim_flow_ratio", "support_flow_ratio", "support_interface_flow_ratio", "support_transition_flow_ratio", "support_transition_speed",

        // 流量开关；受它控制的区域键系数仍取全局原值。
        "set_other_flow_ratios",

        // 支撑两角色的速度与 thick_bridges（Overhang wall 段截面）。skirt_speed = 0 时裙边列取 support_speed，按当时生效的物体
        // （原版取当前配置，即本层第一个物体〔Lix：GCode.cpp〕）。
        "support_speed", "support_interface_speed", "thick_bridges",
    ];

    /// <summary>
    /// 物体的写出设置：在全局设置 <paramref name="global"/> 上，只把 <see cref="ObjectKeys"/> 决定的项换成 <paramref name="own"/> 中的值：全部加速度、支撑三角色与 Brim 的流量系数、
    /// 支撑三角色与裙边列（第 1 层起）的速度、<c>thick_bridges</c>。其余项（区域键、耗材键、机器键）仍取全局：零件层的区域值不经这里进入写出器。
    /// </summary>
    internal static WriterSettings ObjectVariant(WriterSettings global, WriterSettings own)
    {
        ArgumentNullException.ThrowIfNull(global);
        ArgumentNullException.ThrowIfNull(own);
        var flow = new SortedDictionary<ExtrusionRole, double>();
        foreach (KeyValuePair<ExtrusionRole, double> kv in global.RoleFlow)
        {
            flow[kv.Key] = kv.Value;
        }

        foreach (ExtrusionRole role in (ReadOnlySpan<ExtrusionRole>)[ExtrusionRole.SupportTransition, ExtrusionRole.Brim])
        {
            if (own.RoleFlow.TryGetValue(role, out double v))
            {
                flow[role] = v;
            }
        }

        // 受 set_other_flow_ratios 控制的系数按物体的开关重求：支撑与接触面的原值取物体的（物体键），其余是区域键，原值取全局。
        bool on = own.OtherFlowRatios;
        foreach (KeyValuePair<ExtrusionRole, double> kv in global.GatedFlowRatios)
        {
            double raw = kv.Key is ExtrusionRole.Support or ExtrusionRole.SupportInterface && own.GatedFlowRatios.TryGetValue(kv.Key, out double o) ? o : kv.Value;
            flow[kv.Key] = on ? raw : 1.0;
        }

        var speed = new SortedDictionary<ExtrusionRole, double>();
        foreach (KeyValuePair<ExtrusionRole, double> kv in global.RoleSpeed)
        {
            speed[kv.Key] = kv.Value;
        }

        foreach (ExtrusionRole role in (ReadOnlySpan<ExtrusionRole>)[ExtrusionRole.SupportTransition, ExtrusionRole.Support, ExtrusionRole.SupportInterface, ExtrusionRole.Skirt])
        {
            if (own.RoleSpeed.TryGetValue(role, out double v))
            {
                speed[role] = v;
            }
        }

        return global with
        {
            RoleFlow = flow,
            RoleSpeed = speed,
            RoleAccel = own.RoleAccel,
            DefaultAccel = own.DefaultAccel,
            FirstLayerAccel = own.FirstLayerAccel,
            TravelAccel = own.TravelAccel,
            TravelAccelFirstLayer = own.TravelAccelFirstLayer,
            HeaderAccelFirstLayer = own.HeaderAccelFirstLayer,
            HeaderAccelSecondLayer = own.HeaderAccelSecondLayer,
            ShortTravelOuterAccel = own.ShortTravelOuterAccel,
            ShortTravelOverhangAccel = own.ShortTravelOverhangAccel,
            Jerk = own.Jerk,
            OtherFlowRatios = on,
            FirstLayerFlowRatio = on ? global.FirstLayerFlowRatioRaw : 1.0,
            ThickBridges = own.ThickBridges,
        };
    }

    private static readonly ExtrusionRole[] RegionSpeedRoles =
    [
        ExtrusionRole.OuterWall, ExtrusionRole.InnerWall, ExtrusionRole.SparseInfill, ExtrusionRole.InternalSolidInfill, ExtrusionRole.TopSurface,
        ExtrusionRole.GapInfill, ExtrusionRole.Bridge, ExtrusionRole.InternalBridge, ExtrusionRole.OverhangWall, ExtrusionRole.Ironing,
    ];

    private static readonly ExtrusionRole[] RegionGatedFlowRoles =
    [
        ExtrusionRole.OuterWall, ExtrusionRole.InnerWall, ExtrusionRole.SparseInfill, ExtrusionRole.InternalSolidInfill, ExtrusionRole.OverhangWall, ExtrusionRole.GapInfill,
    ];

    /// <summary>
    /// 区域的写出设置〔Lix GCode.cpp：区域出线前 apply(region.config())〕：在物体的设置 <paramref name="objectSettings"/> 上，只把区域类速度（第 1 层起速度、悬垂分档表、enable_overhang_speed）
    /// 与流量、擦嘴键（print_flow_ratio、各区域角色的流量系数、顶 / 底面与内部桥系数、first_layer_flow_ratio、wipe_speed、role_based_wipe_speed）换成 <paramref name="region"/> 中的值。
    /// 首层速度（initial_layer_*）不是区域键，不换；支撑、Brim、支撑过渡的系数是物体键，不换。受 set_other_flow_ratios 控制的系数按物体的开关重求。
    /// </summary>
    internal static WriterSettings RegionVariant(WriterSettings objectSettings, WriterSettings region)
    {
        ArgumentNullException.ThrowIfNull(objectSettings);
        ArgumentNullException.ThrowIfNull(region);
        var speed = new SortedDictionary<ExtrusionRole, double>();
        foreach (KeyValuePair<ExtrusionRole, double> kv in objectSettings.RoleSpeed)
        {
            speed[kv.Key] = kv.Value;
        }

        foreach (ExtrusionRole role in RegionSpeedRoles)
        {
            if (region.RoleSpeed.TryGetValue(role, out double v))
            {
                speed[role] = v;
            }
        }

        // 区域流量（R1 审计 WP-6）：开关取物体的（物体键），原值取区域的。
        bool on = objectSettings.OtherFlowRatios;
        var flow = new SortedDictionary<ExtrusionRole, double>();
        foreach (KeyValuePair<ExtrusionRole, double> kv in objectSettings.RoleFlow)
        {
            flow[kv.Key] = kv.Value;
        }

        var gated = new SortedDictionary<ExtrusionRole, double>();
        foreach (KeyValuePair<ExtrusionRole, double> kv in objectSettings.GatedFlowRatios)
        {
            gated[kv.Key] = kv.Value;
        }

        foreach (ExtrusionRole role in RegionGatedFlowRoles)
        {
            if (region.GatedFlowRatios.TryGetValue(role, out double raw))
            {
                gated[role] = raw;
                flow[role] = on ? raw : 1.0;
            }
        }

        foreach (ExtrusionRole role in (ReadOnlySpan<ExtrusionRole>)[ExtrusionRole.TopSurface, ExtrusionRole.BottomSurface, ExtrusionRole.InternalBridge])
        {
            if (region.RoleFlow.TryGetValue(role, out double v))
            {
                flow[role] = v;
            }
        }

        return objectSettings with
        {
            RoleSpeed = speed,
            RoleFlow = flow,
            GatedFlowRatios = gated,
            PrintFlowRatio = region.PrintFlowRatio,
            FirstLayerFlowRatioRaw = region.FirstLayerFlowRatioRaw,
            FirstLayerFlowRatio = on ? region.FirstLayerFlowRatioRaw : 1.0,
            WipeSpeed = region.WipeSpeed, // 百分比相对 travel_speed（全局键，各表项同值）
            RoleBasedWipeSpeed = region.RoleBasedWipeSpeed,
            OverhangSpeeds = region.OverhangSpeeds,
            EnableOverhangSpeed = region.EnableOverhangSpeed,
            SmallPerimeterSpeed = region.SmallPerimeterSpeed,
            SmallAreaFlowGate = region.SmallAreaFlowGate, // 模型沿用物体（即全局）的一份
            WipeOnLoops = region.WipeOnLoops,
            WipeInward = region.WipeInward,
            WipeInwardDistance = region.WipeInwardDistance,
            WipeInwardDistancePercent = region.WipeInwardDistancePercent,
            WallLoops = region.WallLoops,
        };
    }

    private static SmallAreaFlowCompensator? SmallAreaFlowOf(Reader r)
    {
        if (!r.SubstitutedBool(SmallAreaFlowKey, false))
        {
            return null;
        }

        List<string> lines = r.TextElements(SmallAreaFlowModelKey); // 读入时已去引号、还原转义
        if (lines.Count == 0)
        {
            return null;
        }

        return SmallAreaFlowCompensator.Parse(lines, out string? error)
            ?? throw Unsupported(SmallAreaFlowModelKey, r.ValueText(SmallAreaFlowModelKey), error!);
    }

    /// <summary>小周长墙速度〔Lix GCode.cpp：<c>small_perimeter_speed</c> 为 0 时取 <c>outer_wall_speed</c> × 0.5〕。<paramref name="resolved"/>
    /// 为已按 <c>outer_wall_speed</c> 换算的值（0% 与 0 都得 0）。</summary>
    internal static double SmallPerimeterSpeedOf(double resolved, double outerWallSpeed) => resolved == 0 ? outerWallSpeed * 0.5 : resolved;

    /// <summary>已用集合断言：本阶段实际用到的逻辑耗材必须都在 P2 判过的集合 <paramref name="judged"/> 之内，否则冷却键等可能未经 P2 判定就被读取。违反为内部错误。</summary>
    internal static void RequireJudged(IReadOnlyList<bool> used, IReadOnlyList<int> judged, string stage)
    {
        ArgumentNullException.ThrowIfNull(used);
        ArgumentNullException.ThrowIfNull(judged);
        for (int f = 0; f < used.Count; f++)
        {
            if (used[f] && !judged.Contains(f))
            {
                throw new InvalidOperationException(stage + ": filament " + (f + 1).ToString(CultureInfo.InvariantCulture)
                    + " is used but was not in the set P2 judged (U_all); its keys were never checked");
            }
        }
    }

    /// <summary>
    /// 构造写出器设置。<paramref name="usedFilaments"/> 为本作业用到的耗材（P8：规划结果的 <c>is_extruder_used</c>；P7t：P7 路径中出现的耗材），必填：冷却键只为已用耗材读取，第 1 层起热床温度取已用耗材的最大值。
    /// 已用集合须是 P1 <c>UsedFilaments</c> 的子集。工艺槽位键读头 <paramref name="processHead"/> 那一列（同原版 <c>process_slot_of</c>〔Lix GCode.cpp〕）。
    /// <paramref name="skirtObjectView"/>：裙边线宽回落所读的第一个物体视图（P7t 裙边规划同一读法），省略时取 <paramref name="view"/>。
    /// <paramref name="smallAreaModel"/>：是否按本视图的开关建小面积流量补偿模型；物体与区域视图传 false，沿用全局的那一份。
    /// </summary>
    public static WriterSettings Build(ConfigView view, int filamentCount, IReadOnlyList<bool> usedFilaments, int processHead = 0, ConfigView? skirtObjectView = null, bool smallAreaModel = true)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(usedFilaments);
        ArgumentOutOfRangeException.ThrowIfLessThan(filamentCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(filamentCount, FilamentId.MaxCount);
        if (usedFilaments.Count != filamentCount)
        {
            throw new ArgumentException("usedFilaments must have one entry per filament", nameof(usedFilaments));
        }

        var r = new Reader(view, skirtObjectView ?? view);

        long zOffset = view.GetLengthNm("z_offset") is { Status: ReadStatus.Missing } ? 0 : r.LengthNm("z_offset", -1); // 缺键取原版缺省 0
        var heads = new int[filamentCount];
        var filaments = new FilamentSettings[filamentCount];
        for (int f = 0; f < filamentCount; f++)
        {
            // filament_map 按耗材展开（PerFilament）：头号只做越界检查，任何合法头号取到同一元素。
            int map = r.FilamentWhole("filament_map", f, 0);
            if (map < 1)
            {
                throw r.Fail("filament_map", "filament_map must name a head from 1", f);
            }

            heads[f] = map - 1;
            filaments[f] = BuildFilament(r, f, heads[f]) with { Cooling = usedFilaments[f] ? BuildCooling(r, f, heads[f]) : null, ZOffsetNm = zOffset };
        }

        // 压力提前元素号须逐耗材不同（自适应压力提前按它找耗材）：键只有一个元素（广播）时各耗材同为 0，
        // 原版读入时已把耗材键展开到每个耗材，元素号即耗材号，这里同样改用耗材号。
        var paIndices = new HashSet<int>();
        bool paShared = false;
        foreach (FilamentSettings fs in filaments)
        {
            paShared |= !paIndices.Add(fs.PressureAdvanceIndex);
        }

        if (paShared)
        {
            for (int f = 0; f < filamentCount; f++)
            {
                filaments[f] = filaments[f] with { PressureAdvanceIndex = f };
            }
        }

        // 工艺槽位键：读头 processHead 的一列。
        ArgumentOutOfRangeException.ThrowIfNegative(processHead);
        double S(string key) => r.Number(key, processHead);

        double bridgeSpeed = S("bridge_speed");
        var overhangSpeeds = new SpeedTable(S("overhang_1_4_speed"), S("overhang_2_4_speed"), S("overhang_3_4_speed"), S("overhang_4_4_speed"), bridgeSpeed,
            S("slowdown_for_curled_perimeters") != 0)
        {
            // Bambu 版悬垂降速：完全悬空速度（读原版选项 overhang_totally_speed 的处理头一列，缺键取 10）与过渡系数
            // （Bambu X1C 预设 smooth_coefficient 150 × filament_velocity_adaptation_factor 1.0）。
            Bambu = new BambuOverhangSettings(r.NumberOr(BambuOverhangKeys.TotallySpeed, processHead, BambuOverhangKeys.TotallySpeedDefault), BambuOverhangKeys.SmoothCoefficient),
        };
        bool enableOverhangSpeed = r.Bool("enable_overhang_speed", processHead);
        double travelSpeed = S("travel_speed");
        double initialSpeed = S("initial_layer_speed");
        double initialInfillSpeed = S("initial_layer_infill_speed");
        double skirtSpeed = r.Number("skirt_speed", -1);
        // 裙边行：skirt_speed > 0 时两列都取它（并且不过渡，SpeedPlanner ⑤）；= 0 时第 1 层起以 support_speed 为基准、第 0 层取 initial_layer_infill_speed。
        double skirtColumn = skirtSpeed > 0 ? skirtSpeed : S("support_speed");
        double skirtFirst = skirtSpeed > 0 ? skirtSpeed : initialInfillSpeed;
        int slowDownLayers = r.Whole("slow_down_layers", -1);
        if (slowDownLayers < 0)
        {
            throw Unsupported("slow_down_layers", r.ValueText("slow_down_layers"), "must be a non-negative whole number (S-GC-001 0.1l 3.2.1 supplement item 2)");
        }

        // 有筏时过渡按 支撑层号 − raft_layers 起算（SpeedPlanner.SpeedLayer）。
        int raftLayers = r.ValueText("raft_layers") is string raft
            && int.TryParse(raft.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int rl) ? rl : 0;
        var roleSpeed = new SortedDictionary<ExtrusionRole, double>
        {
            [ExtrusionRole.OuterWall] = S("outer_wall_speed"),
            [ExtrusionRole.InnerWall] = S("inner_wall_speed"),
            [ExtrusionRole.SparseInfill] = S("sparse_infill_speed"),
            [ExtrusionRole.InternalSolidInfill] = S("internal_solid_infill_speed"),
            [ExtrusionRole.TopSurface] = S("top_surface_speed"),
            [ExtrusionRole.BottomSurface] = initialInfillSpeed, // 任何层都取该键
            [ExtrusionRole.GapInfill] = S("gap_infill_speed"),
            [ExtrusionRole.Bridge] = bridgeSpeed,
            [ExtrusionRole.InternalBridge] = r.NonLengthOrPercent("internal_bridge_speed", processHead),
            [ExtrusionRole.Support] = S("support_speed"),
            [ExtrusionRole.SupportInterface] = S("support_interface_speed"),
            [ExtrusionRole.SupportTransition] = S("support_transition_speed"), // 原版按头向量（coFloats），与本组同读头 0
            [ExtrusionRole.OverhangWall] = bridgeSpeed,
            [ExtrusionRole.Skirt] = skirtColumn,
            [ExtrusionRole.Brim] = initialSpeed,
            [ExtrusionRole.Ironing] = r.TextNumberOr("ironing_speed", 20), // 耗材覆盖见 FilamentSettings.IroningSpeedMmS〔Lix GCode.cpp〕
        };
        var roleSpeedFirst = new SortedDictionary<ExtrusionRole, double>
        {
            [ExtrusionRole.OuterWall] = initialSpeed,
            [ExtrusionRole.InnerWall] = initialSpeed,
            [ExtrusionRole.SparseInfill] = initialInfillSpeed,
            [ExtrusionRole.InternalSolidInfill] = initialInfillSpeed,
            [ExtrusionRole.TopSurface] = initialInfillSpeed,
            [ExtrusionRole.BottomSurface] = initialInfillSpeed,
            [ExtrusionRole.GapInfill] = initialInfillSpeed,
            [ExtrusionRole.Bridge] = initialInfillSpeed, // 第 0 层除墙类与 Brim 外一律取该键
            [ExtrusionRole.InternalBridge] = initialInfillSpeed,
            [ExtrusionRole.Support] = initialInfillSpeed,
            [ExtrusionRole.SupportInterface] = initialInfillSpeed,
            [ExtrusionRole.SupportTransition] = initialInfillSpeed,
            [ExtrusionRole.OverhangWall] = initialSpeed,
            [ExtrusionRole.Skirt] = skirtFirst,
            [ExtrusionRole.Brim] = initialSpeed,
            [ExtrusionRole.Ironing] = initialInfillSpeed,
        };

        double F(string key) => r.Number(key, -1);

        // 只在 set_other_flow_ratios = 1 时生效的系数（= 0 时取 1）〔Lix：GCode.cpp〕：外墙、内墙、悬垂、稀疏、内部实心、间隙、支撑、支撑接触面与首层系数。
        bool otherFlows = r.Bool("set_other_flow_ratios");
        var gated = new SortedDictionary<ExtrusionRole, double>
        {
            [ExtrusionRole.OuterWall] = F("outer_wall_flow_ratio"),
            [ExtrusionRole.InnerWall] = F("inner_wall_flow_ratio"),
            [ExtrusionRole.SparseInfill] = F("sparse_infill_flow_ratio"),
            [ExtrusionRole.InternalSolidInfill] = F("internal_solid_infill_flow_ratio"),
            [ExtrusionRole.OverhangWall] = F("overhang_flow_ratio"),
            [ExtrusionRole.GapInfill] = F("gap_fill_flow_ratio"),
            [ExtrusionRole.Support] = F("support_flow_ratio"),
            [ExtrusionRole.SupportInterface] = F("support_interface_flow_ratio"),
        };
        double firstLayerFlow = F("first_layer_flow_ratio");
        double G(ExtrusionRole role) => otherFlows ? gated[role] : 1.0;
        var roleFlow = new SortedDictionary<ExtrusionRole, double>
        {
            [ExtrusionRole.OuterWall] = G(ExtrusionRole.OuterWall),
            [ExtrusionRole.InnerWall] = G(ExtrusionRole.InnerWall),
            [ExtrusionRole.SparseInfill] = G(ExtrusionRole.SparseInfill),
            [ExtrusionRole.InternalSolidInfill] = G(ExtrusionRole.InternalSolidInfill),
            [ExtrusionRole.TopSurface] = r.Number("top_solid_infill_flow_ratio", processHead),
            [ExtrusionRole.BottomSurface] = F("bottom_solid_infill_flow_ratio"),
            [ExtrusionRole.InternalBridge] = F("internal_bridge_flow"),
            [ExtrusionRole.OverhangWall] = G(ExtrusionRole.OverhangWall),
            [ExtrusionRole.GapInfill] = G(ExtrusionRole.GapInfill),
            [ExtrusionRole.Support] = G(ExtrusionRole.Support),
            [ExtrusionRole.SupportInterface] = G(ExtrusionRole.SupportInterface),
            [ExtrusionRole.SupportTransition] = F("support_transition_flow_ratio"), // 恒生效〔Lix：GCode.cpp，在开关之外〕
            [ExtrusionRole.Brim] = F("brim_flow_ratio"),
        };

        // 加速度：0 → default；百分比相对基准键；取整。封顶在写出时按当前头。
        double defaultAccel = S("default_acceleration");
        double A(double v) => v == 0 ? defaultAccel : v;
        double travelAccel = A(S("travel_acceleration"));
        double outerAccel = A(S("outer_wall_acceleration"));
        int I(double v, string key) => r.RoundToInt(v, key);

        var roleAccel = new SortedDictionary<ExtrusionRole, int>();
        foreach (ExtrusionRole role in Enum.GetValues<ExtrusionRole>())
        {
            roleAccel[role] = I(defaultAccel, "default_acceleration"); // 其他角色
        }

        roleAccel[ExtrusionRole.OuterWall] = I(outerAccel, "outer_wall_acceleration");
        roleAccel[ExtrusionRole.InnerWall] = I(A(S("inner_wall_acceleration")), "inner_wall_acceleration");
        roleAccel[ExtrusionRole.TopSurface] = I(A(S("top_surface_acceleration")), "top_surface_acceleration");
        roleAccel[ExtrusionRole.SparseInfill] = I(A(r.NonLengthOrPercent("sparse_infill_acceleration", processHead)), "sparse_infill_acceleration");
        roleAccel[ExtrusionRole.InternalSolidInfill] = I(A(r.NonLengthOrPercent("internal_solid_infill_acceleration", processHead)), "internal_solid_infill_acceleration");
        double bridgeRaw = r.NonLengthOrPercent("bridge_acceleration", processHead);
        int bridgeAccel = I(A(bridgeRaw), "bridge_acceleration");
        double outerRaw = S("outer_wall_acceleration");
        bool headerAccel = defaultAccel > 0 && S("initial_layer_acceleration") > 0; // 层头写加速度的条件
        roleAccel[ExtrusionRole.Bridge] = bridgeAccel;
        roleAccel[ExtrusionRole.InternalBridge] = bridgeAccel;
        // Overhang walls take the bridge acceleration too: the original picks bridge_acc for is_bridge(role), which includes
        // erOverhangPerimeter (as Snapmaker Orca 2.4.1 GCode.cpp, ExtrusionEntity.hpp is_bridge).
        roleAccel[ExtrusionRole.OverhangWall] = bridgeAccel;

        double wipeSpeed = r.NonLengthOrPercent("wipe_speed", processHead); // 百分比相对 travel_speed（同空驶速度取工艺头）〔Lix GCode.cpp get_abs_value("wipe_speed", travel_speed)〕
        double accelToDecel = r.Number("accel_to_decel_factor", -1) / 100;

        return new WriterSettings
        {
            Filaments = filaments,
            FilamentHeads = heads,
            RoleSpeed = roleSpeed,
            RoleSpeedFirstLayer = roleSpeedFirst,
            InitialLayerSpeed = initialSpeed,
            InitialLayerInfillSpeed = initialInfillSpeed,
            SkirtSpeed = skirtSpeed,
            EnableOverhangSpeed = enableOverhangSpeed,
            ThickBridges = r.Bool("thick_bridges"),
            SmallPerimeterSpeed = SmallPerimeterSpeedOf(r.NonLengthOrPercent("small_perimeter_speed", processHead), roleSpeed[ExtrusionRole.OuterWall]),
            BridgeFlowRatio = F("bridge_flow"), // 截面换算，不进 RoleFlow：原版写出器不乘〔Lix GCode.cpp〕
            PartFanMinPwmPercent = Math.Max(0, view.GetInt("part_cooling_fan_min_pwm") is { Status: ReadStatus.Missing } ? 0 : r.Whole("part_cooling_fan_min_pwm", -1)),
            AuxiliaryFan = r.Bool("auxiliary_fan"),
            ExhaustFanDuringPrint = ExhaustFan(view, heads, usedFilaments, "activate_air_filtration_during_print", "during_print_exhaust_fan_speed", 60),
            ExhaustFanOnCompletion = ExhaustFan(view, heads, usedFilaments, "activate_air_filtration_on_completion", "complete_print_exhaust_fan_speed", 80),
            ChamberTemperature = ChamberTemperature(view, heads, usedFilaments),
            ToolChangeTemperatureWait = view.GetBool("tool_change_temprature_wait") is { Status: ReadStatus.Missing } ? true : r.Bool("tool_change_temprature_wait"),
            // 缺键按原版缺省假；SEMM 时原版关掉防漏（ooze_prevention.enable = ooze_prevention && !single_extruder_multi_material〔Lix GCode.cpp〕）
            OozePrevention = (view.GetBool("ooze_prevention") is { Status: ReadStatus.Missing } ? false : r.Bool("ooze_prevention"))
                && !(view.GetBool("single_extruder_multi_material") is { Status: ReadStatus.Missing } ? false : r.Bool("single_extruder_multi_material")),
            SingleExtruderMultiMaterial = view.GetBool("single_extruder_multi_material") is { Status: ReadStatus.Missing } ? false : r.Bool("single_extruder_multi_material"),
            FanSpeedupTimeS = r.Number("fan_speedup_time", -1),
            FanKickstartS = r.Number("fan_kickstart", -1),
            FanSpeedupOverhangs = r.SubstitutedBool("fan_speedup_overhangs", true),
            OverhangSpeeds = overhangSpeeds,
            SlowDownLayers = slowDownLayers,
            RaftLayers = Math.Max(0, raftLayers),
            RoleFlow = roleFlow,
            PrintFlowRatio = r.Number("print_flow_ratio", -1), // 生产确认表：数值；照原版对全部物体路径相乘
            FirstLayerFlowRatio = otherFlows ? firstLayerFlow : 1.0,
            OtherFlowRatios = otherFlows,
            GatedFlowRatios = gated,
            FirstLayerFlowRatioRaw = firstLayerFlow,
            TravelSpeed = travelSpeed,
            TravelSpeedFirstLayer = r.NonLengthOrPercent("initial_layer_travel_speed", processHead),
            TravelSpeedZ = S("travel_speed_z"),
            RoleAccel = roleAccel,
            DefaultAccel = I(defaultAccel, "default_acceleration"),
            FirstLayerAccel = I(A(S("initial_layer_acceleration")), "initial_layer_acceleration"),
            TravelAccel = I(travelAccel, "travel_acceleration"),
            TravelAccelFirstLayer = I(A(r.NonLengthOrPercent("initial_layer_travel_acceleration", processHead)), "initial_layer_travel_acceleration"),
            HeaderAccelFirstLayer = headerAccel ? I(S("initial_layer_acceleration"), "initial_layer_acceleration") : 0,
            HeaderAccelSecondLayer = headerAccel ? I(defaultAccel, "default_acceleration") : 0,
            ShortTravelOuterAccel = outerRaw > 0 ? I(outerRaw, "outer_wall_acceleration") : 0,
            ShortTravelOverhangAccel = bridgeRaw > 0 ? bridgeAccel : 0,
            AccelCapByHead = AccelCaps(r, heads, usedFilaments),
            Jerk = Jerks(view, r, processHead),
            JerkCapByHead = JerkCaps(r, heads, usedFilaments),
            AccelToDecelEnable = r.Bool("accel_to_decel_enable"),
            GcodeComments = r.Bool("gcode_comments"),
            ThumbnailsRequested = r.TextOr("thumbnails", "").Trim().Length > 0,
            ThumbnailsText = r.TextOr("thumbnails", "").Trim(),
            AccelToDecelFactor = accelToDecel,
            RammingPressureAdvance = RammingPressureAdvance(view),
            EnableFilamentRamming = EnableFilamentRamming(view),
            RoleBasedWipeSpeed = r.Bool("role_based_wipe_speed"),
            WipeOnLoops = view.GetBool("wipe_on_loops") is { Status: ReadStatus.Missing } ? false : r.Bool("wipe_on_loops"),
            WallLoops = view.GetInt("wall_loops") is { IsOk: true } wallLoops ? wallLoops.Value : 0,
            WipeInward = view.GetText("wipe_inward") is { IsOk: true } wi && wi.Value.Trim() is "1" or "true",
            WipeInwardDistance = InwardDistance(view).Value,
            WipeInwardDistancePercent = InwardDistance(view).Percent,
            WipeSpeed = wipeSpeed,
            ReduceInfillRetraction = r.Bool("reduce_infill_retraction"),
            ReduceCrossingWall = CrossingWall(view),
            ByObjectEndLift = view.GetText(Pipeline.Stages.SequentialPrint.Key) is { IsOk: true } seq && seq.Value.Trim().Trim('"') is "by object" or "1",
            MaxTravelDetour = CrossingWall(view) ? Detour(view) : default,
            ExcludeObject = r.Bool("exclude_object"),
            LabelObjects = r.Bool("gcode_label_objects"),
            EnablePrimeTower = r.Bool("enable_prime_tower"),
            BedTemperatureOtherLayers = BedTemperature(r, heads, usedFilaments),
            BedTemperatureInitialLayer = view.GetText(Pipeline.Stages.SequentialPrint.Key) is { IsOk: true } byObject && byObject.Value.Trim().Trim('"') is "by object" or "1"
                ? BedTemperature(r, heads, usedFilaments, initialLayer: true) : 0,
            NozzleHeightNm = r.LengthNm("nozzle_height", -1),
            PrintableHeightNm = r.ZNm("printable_height", -1),
            PrintableAreaBed = RectangularArea(view),
            ExtruderAreas = Pipeline.Stages.ExtruderAreas.Read(view, Unsupported),
            Spiral = BuildSpiral(r),
            EnableArcFitting = r.SubstitutedBool("enable_arc_fitting", false),
            ManualFilamentChange = r.SubstitutedBool("manual_filament_change", false),
            PreHeating = PreHeating(r, view, heads),
            ResonanceAvoidance = r.SubstitutedBool("resonance_avoidance", false)
                ? (r.TextNumberOr("min_resonance_avoidance_speed", 70), r.TextNumberOr("max_resonance_avoidance_speed", 120))
                : null,
            SmallAreaFlow = smallAreaModel ? SmallAreaFlowOf(r) : null,
            SmallAreaFlowGate = new SmallAreaFlowGate(
                r.SubstitutedBool(SmallAreaFlowKey, false),
                SmallAreaFlowGate.Supported(r.TextOr("bottom_surface_pattern", "")),
                SmallAreaFlowGate.Supported(r.TextOr("internal_solid_infill_pattern", "")),
                SmallAreaFlowGate.Supported(r.TextOr("top_surface_pattern", ""))),

            ExtrusionRateSlope = r.TextNumberOr("max_volumetric_extrusion_rate_slope", 0),
            ExtrusionRateSlopeSegmentLength = SegmentLength(r),
            ExtrusionRateSmoothingExternalOnly = r.SubstitutedBool("extrusion_rate_smoothing_external_perimeter_only", false),
            ZOffsetNm = zOffset,
            HeadOffsets = HeadOffsets(r, view, heads),
        };
    }

    /// <summary>
    /// 每个物理头的 <c>extruder_offset</c>（nm，按头号索引，长度 = 最大头号 + 1）：只读 <c>filament_map</c> 用到的头，
    /// 缺键或缺槽取原版缺省 (0, 0)〔Lix PrintConfig.cpp〕，其余槽为 (0, 0)。
    /// </summary>
    private static Point2[] HeadOffsets(Reader r, ConfigView view, int[] heads)
    {
        int count = 0;
        foreach (int h in heads)
        {
            count = Math.Max(count, h + 1);
        }

        var offsets = new Point2[count];
        foreach (int h in heads)
        {
            ConfigRead<(long X, long Y)> read = view.GetHeadPointNm("extruder_offset", h);
            (long x, long y) = read.Status == ReadStatus.Missing ? (0, 0) : r.HeadPointNm("extruder_offset", h);
            offsets[h] = new Point2(x, y);
        }

        return offsets;
    }

    /// <summary>螺旋花瓶设置：<c>spiral_mode</c> 关时为 null。缺键取原版缺省〔Lix PrintConfig.cpp〕：平滑 0、平滑距离 200%、起止流量比 0、resolution
    /// 0.01、bottom_shell_layers 3。</summary>
    private static SpiralSettings? BuildSpiral(Reader r)
    {
        if (!r.SubstitutedBool("spiral_mode", false))
        {
            return null;
        }

        string xy = r.TextOr("spiral_mode_max_xy_smoothing", "200%");
        bool xyPercent = xy.EndsWith('%');
        double xyValue = Reader.ParseNumber("spiral_mode_max_xy_smoothing", xyPercent ? xy[..^1].Trim() : xy);
        string brimType = r.Enum("brim_type", -1);
        long brimWidth = r.LengthNm("brim_width", -1);
        return new SpiralSettings
        {
            Smooth = r.SubstitutedBool("spiral_mode_smooth", false),
            MaxXySmoothing = xyValue,
            MaxXySmoothingPercent = xyPercent,
            StartingFlowRatio = (float)UnitRatio(r, "spiral_starting_flow_ratio"),
            FinishingFlowRatio = (float)UnitRatio(r, "spiral_finishing_flow_ratio"),
            Resolution = (float)r.TextNumberOr("resolution", 0.01),
            BottomShellLayers = (int)r.TextNumberOr("bottom_shell_layers", 3),
            SkirtHeight = r.Whole("skirt_height", -1),
            InfiniteSkirt = r.Enum("draft_shield", -1) == "enabled" && r.Whole("skirt_loops", -1) > 0,
            // 〔Lix Print.hpp PrintObject::has_brim：类型非 no_brim 且宽度 > 0，或 auto_brim；筏层已由 P2 拒绝〕
            HasBrim = (brimType != "no_brim" && brimWidth > 0) || brimType == "auto_brim",
        };
    }

    /// <summary>压力均衡段长：只在开压力均衡时读；不大于 0 判不支持（原版段数按长度 ÷ 段长取整，〔Lix PrintConfig.cpp 定义 min 0.5〕）。</summary>
    private static double SegmentLength(Reader r)
    {
        if (!(r.TextNumberOr("max_volumetric_extrusion_rate_slope", 0) > 0))
        {
            return 3;
        }

        double v = r.TextNumberOr("max_volumetric_extrusion_rate_slope_segment_length", 3);
        return v > 0 ? v : throw Unsupported("max_volumetric_extrusion_rate_slope_segment_length", r.ValueText("max_volumetric_extrusion_rate_slope_segment_length"), "must be > 0 (D-GC-012)");
    }

    /// <summary>螺旋起止流量比：缺键取 0；超出原版取值范围 [0, 1]〔Lix PrintConfig.cpp 两键定义 min 0、max 1〕判不支持，不按超出的值放大流量。</summary>
    private static double UnitRatio(Reader r, string key)
    {
        double v = r.TextNumberOr(key, 0);
        return v <= 1 ? v : throw Unsupported(key, r.ValueText(key), "must be within [0, 1] (D-SPV-001)");
    }

    /// <summary>
    /// 换头回抽生效值：耗材 <c>filament_retract_length_toolchange</c> 优先，nil / 缺省时取所在头 <paramref name="h"/> 的 <c>retract_length_toolchange</c>。
    /// 读不出抛 <see cref="PipelineFailureException"/>（不支持）；头号越界由 <see cref="ConfigView"/> 抛 <see cref="ConfigAccessException"/>。
    /// 试验开关 <c>u1tco_short_toolchange_retract</c> 打开时取 min(生效值, 5 mm)：只缩短不加长，回填按同一值，各使用方同一取法。
    /// </summary>
    private static long RetractLengthToolchange(Reader r, int f, int h)
    {
        long nm = r.FilamentLengthOverride("filament_retract_length_toolchange", f, h) ?? r.LengthNm("retract_length_toolchange", h);
        return r.SubstitutedBool(U1tcoSwitches.ShortToolchangeRetractKey, false) ? Math.Min(nm, U1tcoSwitches.ShortToolchangeRetractNm) : nm;
    }

    /// <summary>同 <see cref="RetractLengthToolchange(Reader, int, int)"/>，头号按 <c>filament_map</c> 取（与 <see cref="Build"/> 同一读法；&lt; 1 不支持）。</summary>
    internal static long RetractLengthToolchangeNm(ConfigView view, int f)
    {
        var r = new Reader(view, view);
        int map = r.FilamentWhole("filament_map", f, 0);
        if (map < 1)
        {
            throw r.Fail("filament_map", "filament_map must name a head from 1", f);
        }

        return RetractLengthToolchange(r, f, map - 1);
    }

    /// <summary>
    /// 耗材 <paramref name="f"/>（0 起）配置里能解释的最大回抽（nm）：换头回抽生效值、所在头的打印机换头回抽、普通回抽生效值、所在头的打印机普通回抽，四者取大（校验器 X-RETRACT 的上限基准）。
    /// 换头回抽生效值读不出时返回 null（写出器同样拒绝）；其余三项读不出时不计入（只会让上限更紧）。配置没有 <c>filament_map</c> 时按全部头取大。
    /// </summary>
    internal static long? TryLargestConfiguredRetractNm(ConfigView view, int f, bool mapUnknown = false)
    {
        var r = new Reader(view, view);
        int[] headsOf;
        if (mapUnknown || view.GetFilamentInt("filament_map", f, 0).Status == ReadStatus.Missing)
        {
            // 配置没有 filament_map：耗材所在头未知，打印时由上传方的映射表决定；按全部头取大。
            headsOf = new int[Math.Max(1, view.HeadCount)];
            for (int i = 0; i < headsOf.Length; i++)
            {
                headsOf[i] = i;
            }
        }
        else
        {
            try
            {
                headsOf = [r.FilamentWhole("filament_map", f, 0) - 1];
            }
            catch (Exception e) when (e is PipelineFailureException or ConfigAccessException)
            {
                return null;
            }
        }

        long? best = null;
        foreach (int h in headsOf)
        {
            long eff;
            try
            {
                eff = h < 0 ? throw r.Fail("filament_map", "filament_map must name a head from 1", f) : RetractLengthToolchange(r, f, h);
            }
            catch (Exception e) when (e is PipelineFailureException or ConfigAccessException)
            {
                return null;
            }

            long one = eff;
            foreach (Func<long> candidate in new Func<long>[]
            {
                () => r.LengthNm("retract_length_toolchange", h),
                () => r.FilamentLengthOverride("filament_retraction_length", f, h) ?? r.LengthNm("retraction_length", h),
                () => r.LengthNm("retraction_length", h),
            })
            {
                try
                {
                    one = Math.Max(one, candidate());
                }
                catch (Exception e) when (e is PipelineFailureException or ConfigAccessException)
                {
                }
            }

            best = best is { } b ? Math.Max(b, one) : one;
        }

        return best;
    }

    private static FilamentSettings BuildFilament(Reader r, int f, int h)
    {
        double retractSpeed = r.FilamentNumberOverride("filament_retraction_speed", f, h) ?? r.Number("retraction_speed", h);
        double deretract = r.FilamentNumberOverride("filament_deretraction_speed", f, h) ?? r.Number("deretraction_speed", h);
        string zHopType = r.FilamentEnumOverride("filament_z_hop_types", f, h) ?? r.Enum("z_hop_types", h);
        double slope = r.NumberOr("travel_slope", h, 3) * Math.PI / 180.0; // 原版 Extruder::travel_slope：按物理头取元素，度 × PI ÷ 180
        // 擦嘴前、后回抽比例〔Lix Extruder.cpp：get_at × 0.01 夹到 [0, 1]，后者再不超过 1 − 前者〕；缺键取原版缺省 0%。
        double beforeWipe = Math.Clamp((r.FilamentNumberOverride("filament_retract_before_wipe", f, h) ?? r.NumberOr("retract_before_wipe", h, 0)) * 0.01, 0, 1);
        double afterWipe = Math.Min(Math.Clamp((r.FilamentNumberOverride("filament_retract_after_wipe", f, h) ?? r.NumberOr("retract_after_wipe", h, 0)) * 0.01, 0, 1), 1 - beforeWipe);
        return new FilamentSettings
        {
            DiameterNm = r.FilamentLength("filament_diameter", f, h),
            FlowRatio = r.FilamentNumber("filament_flow_ratio", f, h),
            IroningSpeedMmS = r.FilamentTextOverride("filament_ironing_speed", f),
            TopSurfaceFlowRatio = null, // U1 中 top_solid_infill_flow_ratio 为工艺槽位键，取全局 RoleFlow
            MaxVolumetricSpeed = r.FilamentNumber("filament_max_volumetric_speed", f, h),
            VolumetricSpeedCoefficients = VolumetricCoefficients(r, f, h),
            NozzleDiameterNm = r.LengthNm("nozzle_diameter", h),
            BridgeLineWidthNm = r.LengthOrPercentNm("bridge_line_width", h),
            InnerWallWidthNm = r.RegionWidth(LineWidthRole.Perimeter, h), // 内墙 0 → line_width → 自动
            OuterWallWidthNm = r.RegionWidth(LineWidthRole.ExternalPerimeter, h), // 外墙：变线宽墙的悬垂分档名义线宽
            SkirtWidthNm = r.Skirt(h), // 裙边：首层线宽 → line_width → 自动〔Lix Print.cpp skirt_flow〕
            RetractLengthNm = r.FilamentLengthOverride("filament_retraction_length", f, h) ?? r.LengthNm("retraction_length", h),
            RetractSpeed = retractSpeed,
            DeretractSpeed = deretract == 0 ? retractSpeed : deretract, // 0 取回抽速度
            RetractMinTravelNm = r.FilamentLengthOverride("filament_retraction_minimum_travel", f, h) ?? r.LengthNm("retraction_minimum_travel", h),
            RetractWhenChangingLayer = r.FilamentBoolOverride("filament_retract_when_changing_layer", f, h) ?? r.Bool("retract_when_changing_layer", h),
            RetractRestartExtraNm = r.FilamentLengthOverride("filament_retract_restart_extra", f, h) ?? r.LengthNm("retract_restart_extra", h),
            RetractRestartExtraToolchangeNm = r.FilamentLengthOverride("filament_retract_restart_extra_toolchange", f, h) ?? r.LengthNm("retract_restart_extra_toolchange", h),
            RetractLengthToolchangeNm = RetractLengthToolchange(r, f, h), // 与切片前判定、校验器同一取法（ToolchangeRetract）
            Wipe = r.FilamentBoolOverride("filament_wipe", f, h) ?? r.Bool("wipe", h),
            WipeDistanceNm = r.FilamentLengthOverride("filament_wipe_distance", f, h) ?? r.LengthNm("wipe_distance", h),
            RetractBeforeWipe = beforeWipe,
            RetractAfterWipe = afterWipe,
            // 负的抬升量照原版等于不抬（target_lift > 0 才抬，Lix GCodeWriter.cpp）：收回到 0，绝不让抬升把喷嘴降到层顶以下（硬件红线）。
            ZHopNm = Math.Max(0, r.FilamentLengthOverride("filament_z_hop", f, h) ?? r.LengthNm("z_hop", h)),
            ZHopType = ParseZHopType(zHopType),
            SpiralSegments = TravelPlanner.SpiralSegmentsFor(Math.Max(0, r.FilamentLengthOverride("filament_z_hop", f, h) ?? r.LengthNm("z_hop", h)), r.TextNumberOr("resolution", 0.01), slope),
            TravelSlopeRad = slope,
            LiftEnforce = ParseLiftEnforce(r.FilamentEnumOverride("filament_retract_lift_enforce", f, h) ?? r.EnumOr("retract_lift_enforce", h, "All Surfaces")),
            RetractLiftAboveNm = r.FilamentZOverride("filament_retract_lift_above", f, h) ?? r.ZNm("retract_lift_above", h),
            RetractLiftBelowNm = r.FilamentZOverride("filament_retract_lift_below", f, h) ?? r.ZNm("retract_lift_below", h),
            NozzleTemperature = r.FilamentInt("nozzle_temperature", f, h),
            NozzleTemperatureInitialLayer = r.FilamentInt("nozzle_temperature_initial_layer", f, h),
            NozzleTemperatureRangeHigh = r.FilamentInt("nozzle_temperature_range_high", f, h),
            FilamentType = r.FilamentText("filament_type", f),
            Density = r.FilamentNumber("filament_density", f, h),
            Cost = r.FilamentNumber("filament_cost", f, h),
            PressureAdvance = r.FilamentBoolOverride("enable_pressure_advance", f, h) == true ? r.FilamentNumberOverride("pressure_advance", f, h) ?? DefaultPressureAdvance : null,
            PressureAdvanceIndex = r.FilamentElementIndex("enable_pressure_advance", f, h) ?? f,
            AdaptivePressureAdvance = r.FilamentBoolOverride("enable_pressure_advance", f, h) == true && r.FilamentBoolOverride("adaptive_pressure_advance", f, h) == true
                ? new AdaptivePressureAdvanceSettings(
                    r.FilamentBoolOverride("adaptive_pressure_advance_overhangs", f, h) ?? false,
                    r.FilamentNumberOverride("adaptive_pressure_advance_bridges", f, h) ?? 0.0,
                    r.FilamentModelText("adaptive_pressure_advance_model", f, h) ?? DefaultAdaptivePressureAdvanceModel)
                : null,
        };
    }

    /// <summary>
    /// 自适应体积流量的拟合系数〔Lix GCode.cpp〕：开关为 <c>1</c> 时，系数串按空格切分、逐段转数；恰为 6 个数且不全为 0 时返回，否则返回 null。开关缺键为 0；不是 0 / 1（含 nil）判不支持。
    /// 原版逐段 std::stod：空段转不出、跳过（照办）；其余段本引擎只收完整的十进制数，别的写法（带尾巴、inf / nan、十六进制、越界）判不支持。
    /// </summary>
    private static double[]? VolumetricCoefficients(Reader r, int f, int h)
    {
        string? on = r.FilamentElementTextOrNull(AdaptiveVolumetricKey, f, h)?.Trim();
        if (on is null or "0")
        {
            return null;
        }

        if (on != "1")
        {
            throw r.Fail(AdaptiveVolumetricKey, "filament_adaptive_volumetric_speed must be 0 or 1", f);
        }

        string text = r.FilamentModelText(VolumetricCoefficientsKey, f, h) ?? string.Empty;
        var cs = new List<double>(6);
        foreach (string token in text.Split(' '))
        {
            if (token.Length == 0)
            {
                continue;
            }

            if (!PlainDecimal().IsMatch(token)
                || !double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                || !double.IsFinite(v)
                || (Math.Abs(v) < MinNormal && token.AsSpan(0, Mantissa(token)).IndexOfAnyInRange('1', '9') >= 0)) // 下溢：std::stod 抛 out_of_range
            {
                throw r.Fail(VolumetricCoefficientsKey, "volumetric_speed_coefficients token '" + token + "' is not a plain decimal number", f);
            }

            cs.Add(v);
        }

        return cs.Count == 6 && cs.Exists(c => c != 0.0) ? [.. cs] : null;
    }

    private const double MinNormal = 2.2250738585072014E-308;

    /// <summary>尾数部分的长度（<c>e</c> / <c>E</c> 之前）。</summary>
    private static int Mantissa(string token)
    {
        int e = token.AsSpan().IndexOfAny('e', 'E');
        return e < 0 ? token.Length : e;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$")]
    private static partial System.Text.RegularExpressions.Regex PlainDecimal();

    private const string DefaultAdaptivePressureAdvanceModel = "0,0,0\n0,0,0";

    private const double DefaultPressureAdvance = 0.02;

    private static bool EnableFilamentRamming(ConfigView view)
    {
        ConfigRead<bool> on = view.GetBool("enable_filament_ramming", -1);
        return on.Status == ReadStatus.Missing || (on.IsOk && on.Value);
    }

    private static double? RammingPressureAdvance(ConfigView view)
    {
        ConfigRead<bool> on = view.GetBool("enable_change_pressure_when_wiping", -1);
        bool enabled = on.Status == ReadStatus.Missing || (on.IsOk && on.Value);
        if (!enabled)
        {
            return null;
        }

        ConfigRead<ConfigNumberValue> v = view.GetNumber("ramming_pressure_advance_value", -1);
        return v.IsOk ? v.Value.Value : 0.0;
    }

    /// <summary>
    /// 已用耗材 f 的冷却设置。按耗材 / 槽位的键经 <c>GetFilament*</c> 读取。P2 已按 U_all 判 <c>COOLING_KEY_INVALID</c> /
    /// <c>FULL_FAN_SPEED_LAYER</c>，这里是第二道，违例按"不支持"终止，不写出 F0 或越界的 M106。
    /// 缺键取原版缺省（<see cref="GcodeSupportRules.CoolingDefaults"/>）。
    /// </summary>
    private static FilamentCooling BuildCooling(Reader r, int f, int h)
    {
        double minSpeed = r.FilamentNumberOr("slow_down_min_speed", f, h);
        if (!(minSpeed >= 0))
        {
            throw r.Fail("slow_down_min_speed", "must be >= 0 for a used filament (S-GC-001 9.2; 0 = proportional slow-down, 3.2.3 item 11)", f);
        }

        int fullFan = r.FilamentWholeOr("full_fan_speed_layer", f, h);
        if (fullFan < 0)
        {
            throw r.Fail("full_fan_speed_layer", "must be a non-negative integer (S-GC-001 3.6.1; D-MC-001 MC-2)", f);
        }

        int closeFan = r.FilamentWholeOr("close_fan_the_first_x_layers", f, h);
        if (closeFan < 0)
        {
            throw r.Fail("close_fan_the_first_x_layers", "must be a non-negative integer (S-GC-001 0.1h 9.2)", f);
        }

        return new FilamentCooling
        {
            SlowDownForLayerCooling = r.FilamentBoolTyped("slow_down_for_layer_cooling", f, h),
            DontSlowDownOuterWall = r.FilamentBoolOverride("dont_slow_down_outer_wall", f, h) == true,
            OverhangCoolingThresholdPercent = r.FilamentEnumPercentOr(Config.OverhangCoolingThreshold.Key, f, h, Config.OverhangCoolingThreshold.Values, Config.OverhangCoolingThreshold.Default),
            SlowDownLayerTimeS = NonNegative(r, "slow_down_layer_time", f, h),
            SlowDownMinSpeed = minSpeed,
            CloseFanFirstLayers = closeFan,
            FanMinPercent = Percent(r, "fan_min_speed", f, h),
            FanMaxPercent = Percent(r, "fan_max_speed", f, h),
            FanCoolingLayerTimeS = NonNegative(r, "fan_cooling_layer_time", f, h),
            AuxFanPercent = Percent(r, "additional_cooling_fan_speed", f, h),
            EnableOverhangBridgeFan = r.FilamentBoolTyped("enable_overhang_bridge_fan", f, h),
            OverhangFanPercent = Percent(r, "overhang_fan_speed", f, h),
            OverhangFanThresholdPercent = r.FilamentEnumPercentOr("overhang_fan_threshold", f, h, GcodeSupportRules.OverhangFanThresholds, 95), // 原版缺省 95%（Overhang_threshold_bridge）
            InternalBridgeFanPercent = r.FilamentWholeOr("internal_bridge_fan_speed", f, h),
            ReduceFanStopStartFreq = r.FilamentBoolTyped("reduce_fan_stop_start_freq", f, h),
            FullFanSpeedLayer = fullFan,
            InitialLayerFanPercent = r.FilamentWholeOr("initial_layer_fan_speed", f, h),
            SupportInterfaceFanPercent = r.FilamentWholeOr("support_material_interface_fan_speed", f, h),
            IroningFanPercent = r.FilamentWholeOr("ironing_fan_speed", f, h),
        };
    }

    private static double NonNegative(Reader r, string key, int f, int h)
    {
        double v = r.FilamentNumberOr(key, f, h);
        return v >= 0 ? v : throw r.Fail(key, "must be >= 0 for a used filament (S-GC-001 0.1h 9.2)", f);
    }

    private static int Percent(Reader r, string key, int f, int h)
    {
        double v = r.FilamentNumberOr(key, f, h);
        return v is >= 0 and <= 100 ? r.RoundToInt(v, key) : throw r.Fail(key, "must be within 0..100 for a used filament (S-GC-001 0.1h 9.2)", f);
    }

    /// <summary>床型 → 非首层床温键：读宏模块的 <see cref="Macro.BedTypeTable"/>（写出器与第 2 层 M140
    /// 引用同一张表）。表外床型判不支持。首层键组（<c>*_initial_layer</c>）由开打模板经宏模块读取，别名 <c>first_layer_bed_temperature</c> 由 <see
    /// cref="FrameInputsBuilder"/> 按同一张表读取。</summary>
    internal static string? BedTemperatureKey(string bedType) =>
        Macro.BedTypeTable.TryGetKeys(bedType, out string key, out _) ? key : null;

    /// <summary>第 1 层起热床温度：已用耗材在当前床型下非首层床温的最大值。床温公式只支持 <c>by_highest_temp</c>。</summary>
    /// <summary>
    /// 预设加速度上限 A_cfg[h]：第 h 头第 1 套的 <c>machine_max_acceleration_extruding</c>、<c>_x</c>、<c>_y</c> 各自取整后，大于 0 者的最小值；三项都为 0 时为 0（不按预设封顶）。
    /// 下标为物理头号，只求已用耗材所在的头。打印与空驶同一上限；<c>machine_max_acceleration_travel</c> 在 Klipper 方言下照读不用〔Lix GCodeWriter.cpp〕。
    /// </summary>
    private static int[] AccelCaps(Reader r, int[] heads, IReadOnlyList<bool> used)
    {
        int count = 0;
        foreach (int h in heads)
        {
            count = Math.Max(count, h + 1);
        }

        var caps = new int[count];
        var done = new bool[count];
        for (int f = 0; f < heads.Length; f++)
        {
            int h = heads[f];
            if (!used[f] || done[h])
            {
                continue;
            }

            done[h] = true;
            int cap = 0;
            foreach (string key in (ReadOnlySpan<string>)["machine_max_acceleration_extruding", "machine_max_acceleration_x", "machine_max_acceleration_y"])
            {
                int v = r.RoundToInt(r.MachineLimit(key, h), key);
                if (v > 0 && (cap == 0 || v < cap))
                {
                    cap = v;
                }
            }

            caps[h] = cap;
        }

        return caps;
    }

    private static JerkSettings Jerks(ConfigView view, Reader r, int head)
    {
        // default_jerk ≤ 0 时原版不写任何加加速度（GCode.cpp 各处先判 default_jerk > 0），其余键不读，免得未用的取值被判不支持。
        double jerk = r.NumberOr("default_jerk", head, 0);
        if (!(jerk > 0))
        {
            return JerkSettings.Off with { Default = jerk };
        }

        double travel = r.NumberOr("travel_jerk", head, 12);
        return new JerkSettings(
            jerk,
            r.NumberOr("initial_layer_jerk", head, 9),
            r.NumberOr("outer_wall_jerk", head, 9),
            r.NumberOr("inner_wall_jerk", head, 9),
            r.NumberOr("top_surface_jerk", head, 9),
            r.NumberOr("infill_jerk", head, 9),
            travel,
            InitialTravelJerk(view, r, head, travel));
    }

    /// <summary>
    /// <c>initial_layer_travel_jerk</c>：缺键取 100%（= <paramref name="travel"/>）；百分比相对同头 <c>travel_jerk</c>，后者缺键时相对其原版缺省 12（<paramref name="travel"/>）。
    /// </summary>
    private static double InitialTravelJerk(ConfigView view, Reader r, int head, double travel)
    {
        return view.GetNonLengthOrPercent("initial_layer_travel_jerk", head, travel) is { Status: ReadStatus.Missing }
            ? travel
            : r.NonLengthOrPercent("initial_layer_travel_jerk", head, travel);
    }

    private static double[] JerkCaps(Reader r, int[] heads, IReadOnlyList<bool> used)
    {
        int count = 0;
        foreach (int h in heads)
        {
            count = Math.Max(count, h + 1);
        }

        var caps = new double[count];
        for (int f = 0; f < heads.Length; f++)
        {
            int h = heads[f];
            if (!used[f] || caps[h] != 0)
            {
                continue;
            }

            double cap = 0;
            foreach (string key in (ReadOnlySpan<string>)["machine_max_jerk_x", "machine_max_jerk_y"])
            {
                double v = r.RoundToInt(r.MachineLimit(key, h), key); // 原版 std::round；限值非负，与 HalfUp 相同
                if (v > 0 && (cap == 0 || v < cap))
                {
                    cap = v;
                }
            }

            caps[h] = cap;
        }

        return caps;
    }

    private static int BedTemperature(Reader r, int[] heads, IReadOnlyList<bool> used, bool initialLayer = false)
    {
        string bedType = r.Enum("curr_bed_type", -1);
        string key = (Macro.BedTypeTable.TryGetKeys(bedType, out string other, out string first) ? (initialLayer ? first : other) : null)
            ?? throw Unsupported("curr_bed_type", r.ValueText("curr_bed_type"), "bed type not in the supported bed table (S-MACRO-001 3.4.4)");

        string formula = r.Enum("bed_temperature_formula", -1);
        if (!string.Equals(formula, Macro.BedTypeTable.SupportedFormula, StringComparison.Ordinal))
        {
            throw Unsupported("bed_temperature_formula", r.ValueText("bed_temperature_formula"), "only by_highest_temp is supported (S-MACRO-001 3.4.4)");
        }

        int max = 0;
        for (int f = 0; f < heads.Length; f++)
        {
            if (used[f])
            {
                max = Math.Max(max, r.FilamentInt(key, f, heads[f]));
            }
        }

        return max;
    }

    private static LiftEnforce ParseLiftEnforce(string text) => text switch
    {
        "Top Only" => LiftEnforce.TopOnly,
        "Bottom Only" => LiftEnforce.BottomOnly,
        "Top and Bottom" => LiftEnforce.TopAndBottom,
        _ => LiftEnforce.AllSurfaces,
    };

    private static ZHopType ParseZHopType(string text) => text switch
    {
        "Normal Lift" => ZHopType.Normal,
        "Slope Lift" => ZHopType.Slope,
        "Spiral Lift" => ZHopType.Spiral,
        "Auto Lift" => ZHopType.Auto,
        _ => throw Unsupported("z_hop_types", text.Length > 0 ? text : "<empty>", "unknown lift type"),
    };

    private static BoundingBox2 RectangularArea(ConfigView view)
    {
        const string key = "printable_area";
        var pts = new List<Point2>();
        for (int i = 0; i < 64; i++)
        {
            ConfigRead<(long X, long Y)> r = view.GetPointNm(key, i);
            if (!r.IsOk)
            {
                break;
            }

            pts.Add(new Point2(r.Value.X, r.Value.Y));
        }

        if (pts.Count != 4)
        {
            throw Unsupported(key, ValueText(view, key), "only an axis-aligned rectangle is supported");
        }

        BoundingBox2 bb = BoundingBox2.Of(pts.ToArray());
        for (int i = 0; i < 4; i++)
        {
            Point2 p = pts[i];
            bool corner = (p.X == bb.Min.X || p.X == bb.Max.X) && (p.Y == bb.Min.Y || p.Y == bb.Max.Y);
            for (int k = i + 1; k < 4; k++)
            {
                corner &= pts[k] != p;
            }

            if (!corner)
            {
                throw Unsupported(key, ValueText(view, key), "only an axis-aligned rectangle is supported");
            }
        }

        return bb;
    }

    private static int? ExhaustFan(ConfigView view, int[] heads, IReadOnlyList<bool> used, string phaseKey, string speedKey, int speedDefault)
    {
        ConfigRead<string> support = view.GetText("support_air_filtration");
        if (support.Status != ReadStatus.Missing && !FilterBool(support, "support_air_filtration", true))
        {
            return null;
        }

        int? max = null;
        for (int f = 0; f < heads.Length; f++)
        {
            if (!used[f]
                || !FilterBool(view.GetFilamentElementText("activate_air_filtration", f, heads[f]), "activate_air_filtration", false)
                || !FilterBool(view.GetFilamentElementText(phaseKey, f, heads[f]), phaseKey, true))
            {
                continue;
            }

            max = Math.Max(max ?? 0, IntElement(view.GetFilamentElementText(speedKey, f, heads[f]), speedKey, speedDefault));
        }

        return max;
    }

    private static PreHeatingSettings? PreHeating(Reader r, ConfigView view, int[] heads)
    {
        if (!r.SubstitutedBool("enable_pre_heating", false))
        {
            return null;
        }

        var heat = new double[view.HeadCount];
        var cool = new double[view.HeadCount];
        for (int h = 0; h < heat.Length; h++)
        {
            heat[h] = PreHeatNumber(view.GetHeadElementText("hotend_heating_rate", h), "hotend_heating_rate", 2);
            cool[h] = PreHeatNumber(view.GetHeadElementText("hotend_cooling_rate", h), "hotend_cooling_rate", 2);
        }

        var preCool = new int[heads.Length];
        var delta = new double[heads.Length];
        for (int f = 0; f < heads.Length; f++)
        {
            preCool[f] = (int)PreHeatNumber(view.GetFilamentElementText("filament_pre_cooling_temperature", f, heads[f]), "filament_pre_cooling_temperature", 0);
            delta[f] = PreHeatNumber(view.GetFilamentElementText("filament_preheat_temperature_delta", f, heads[f]), "filament_preheat_temperature_delta", 0);
        }

        return new PreHeatingSettings(heat, cool, preCool, delta);
    }

    /// <summary>预热键的一个元素：缺键或 <c>nil</c> 取 <paramref name="fallback"/>，不是有限数判不支持。</summary>
    private static double PreHeatNumber(ConfigRead<string> s, string key, double fallback)
    {
        if (s.Status == ReadStatus.Missing || (s.IsOk && s.Value.Trim() == "nil"))
        {
            return fallback;
        }

        return s.IsOk && double.TryParse(s.Value.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && double.IsFinite(v)
            ? v
            : throw Unsupported(key, s.IsOk && s.Value.Length > 0 ? s.Value : s.IsOk ? "\"\"" : s.Status.ToString(), "not a number");
    }

    private static int? ChamberTemperature(ConfigView view, int[] heads, IReadOnlyList<bool> used)
    {
        bool active = false;
        int max = 0;
        for (int f = 0; f < heads.Length; f++)
        {
            if (!used[f])
            {
                continue;
            }

            active |= FilterBool(view.GetFilamentElementText("activate_chamber_temp_control", f, heads[f]), "activate_chamber_temp_control", false);
            max = Math.Max(max, IntElement(view.GetFilamentElementText("chamber_temperature", f, heads[f]), "chamber_temperature", 0));
        }

        return active && max > 0 ? max : null;
    }

    /// <summary>按耗材整数键的元素：缺键取 <paramref name="fallback"/>，不是整数判不支持。</summary>
    private static int IntElement(ConfigRead<string> s, string key, int fallback)
    {
        if (s.Status == ReadStatus.Missing)
        {
            return fallback;
        }

        return s.IsOk && int.TryParse(s.Value.Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int v)
            ? v
            : throw Unsupported(key, s.IsOk ? s.Value : s.Status.ToString(), "not an integer");
    }

    /// <summary>排气扇与腔温的布尔键：缺键取 <paramref name="fallback"/>；<c>1</c> / <c>true</c> 为真，<c>0</c> / <c>false</c> 为假，其余判不支持。</summary>
    private static bool FilterBool(ConfigRead<string> read, string key, bool fallback)
    {
        if (read.Status == ReadStatus.Missing)
        {
            return fallback;
        }

        string t = read.IsOk ? read.Value.Trim() : read.Status.ToString();
        return t switch
        {
            "1" or "true" => true,
            "0" or "false" => false,
            _ => throw Unsupported(key, t, "not a boolean"),
        };
    }

    /// <summary>"不支持"终止。<paramref name="value"/> 为该键的取值文本（逐耗材键为全部元素的整串；读不到时写读取状态），不得为空。</summary>
    /// <summary>速度为 0 的段按自适应体积流量取到的上限不大于 0：原版照写非正的进给，本引擎判不支持。值写上限与段的层高、线宽（mm）。</summary>
    internal static PipelineFailureException AdaptiveVolumetricUnsupported(double limit, double heightMm, double widthMm) =>
        Unsupported(VolumetricCoefficientsKey, string.Create(CultureInfo.InvariantCulture, $"{limit:R} at height {heightMm:R} width {widthMm:R}"),
            "the fitted volumetric speed is not positive; a zero-speed feature would be written with a non-positive feed rate");

    /// <summary>校准件参数（宿主键 <c>u1tco_calib</c>）格式不对。</summary>
    internal static PipelineFailureException CalibUnsupported(string value, string message) => Unsupported(CalibParams.Key, value.Length == 0 ? "<empty>" : value, message);

    private static PipelineFailureException Unsupported(string key, string value, string message)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new InvalidOperationException("unsupported reason for " + key + " has no value text");
        }

        SupportReason reason = SupportReason.Of("config", key, value, "E-SUP-CONFIG.key", ("problem", message));
        return PipelineFailureException.Unsupported(ReasonCode, reason);
    }

    /// <summary>键的取值文本（生效值原文；逐耗材键即全部元素）。读不到时写读取状态，例如 <c>&lt;missing&gt;</c>、<c>&lt;unparsed&gt;</c>。</summary>
    private static string ValueText(ConfigView view, string key)
    {
        ConfigRead<string> t = view.GetText(key);
        return t.Status == ReadStatus.Ok
            ? (t.Value.Length > 0 ? t.Value : "<empty>")
            : t.Status == ReadStatus.Missing ? KeyMissing.MissingValue : "<" + t.Status.ToString().ToLowerInvariant() + ">"; // 缺键写 (missing)
    }

    /// <summary>读取包装：非 Ok 的必需值一律"不支持"；覆盖键 nil / 缺省返回 null。</summary>
    private sealed class Reader(ConfigView view, ConfigView firstObject)
    {
        public string ValueText(string key) => WriterSettingsBuilder.ValueText(view, key);

        /// <summary>按耗材键的违例（消息带耗材号，从 1 起）；值写整串原文。</summary>
        public PipelineFailureException Fail(string key, string message, int filament) =>
            Unsupported(key, ValueText(key), message + " (filament " + (filament + 1).ToString(CultureInfo.InvariantCulture) + ")");

        public int RoundToInt(double v, string key)
        {
            if (!double.IsFinite(v))
            {
                throw Unsupported(key, ValueText(key), "value is not finite");
            }

            ConversionResult r = LengthConversion.FromUnits(v, 1);
            if (!r.IsOk || r.Value < int.MinValue || r.Value > int.MaxValue)
            {
                throw Unsupported(key, ValueText(key), "value out of range");
            }

            return (int)r.Value;
        }

        /// <summary>按文本读取的键的元素（与读入时同一解码）；缺省为空表。</summary>
        public List<string> TextElements(string key) => Elements(key);

        public bool FilamentBoolTyped(string key, int f, int h) => Ok(view.GetFilamentBool(key, f, h), key);

        public double Number(string key, int head) => Ok(view.GetNumber(key, head), key).Value;

        /// <summary>同 <see cref="Number"/>，缺键时取 <paramref name="missing"/>（原版缺省）。</summary>
        public double NumberOr(string key, int head, double missing) =>
            view.GetNumber(key, head) is { Status: ReadStatus.Missing } ? missing : Number(key, head);

        public int Whole(string key, int head) => Ok(view.GetInt(key, head), key);

        /// <summary>不接受百分比的数值键（基准未在规格中给出，例如 <c>wipe_speed</c>）。</summary>
        public double NumberNoPercent(string key, int head)
        {
            ConfigNumberValue v = Ok(view.GetNumber(key, head), key);
            return v.IsPercent ? throw Unsupported(key, ValueText(key), "percentage without a specified base") : v.Value;
        }

        public double NonLengthOrPercent(string key, int head) => Ok(view.GetNonLengthOrPercent(key, head), key);

        /// <summary>同 <see cref="NonLengthOrPercent(string, int)"/>，基准键缺键时以 <paramref name="baseIfMissing"/> 为基准。</summary>
        public double NonLengthOrPercent(string key, int head, double baseIfMissing) => Ok(view.GetNonLengthOrPercent(key, head, baseIfMissing), key);

        public double NumberOrPercent(string key, int head, double baseValue)
        {
            ConfigNumberValue v = Ok(view.GetNumber(key, head), key);
            return v.IsPercent ? baseValue * v.Value / 100 : v.Value;
        }

        public double MachineLimit(string key, int head) => Ok(view.GetMachineLimit(key, head, 0), key).Value;

        public long LengthNm(string key, int head) => Ok(view.GetLengthNm(key, head), key);

        public (long X, long Y) HeadPointNm(string key, int head) => Ok(view.GetHeadPointNm(key, head), key);

        public long LengthOrPercentNm(string key, int head) => Ok(view.GetLengthOrPercentNm(key, head), key);

        public long RegionWidth(LineWidthRole role, int head) => Ok(LineWidthResolver.RegionNm(view, role, head, false), LineWidthResolver.KeyOf(role));

        /// <summary>裙边线宽（<see cref="LineWidthResolver.SkirtNm"/>：全局首层线宽 → 第一个物体的 <c>line_width</c> → 自动）。</summary>
        public long Skirt(int head) => Ok(LineWidthResolver.SkirtNm(view, firstObject, head), LineWidthResolver.SkirtSource(view, firstObject, head).Key);

        public long ZNm(string key, int head) => Ok(view.GetZNm(key, head), key);

        public bool Bool(string key, int head = -1) => Ok(view.GetBool(key, head), key);

        public string Enum(string key, int head) => Ok(view.GetEnum(key, head), key);

        public string EnumOr(string key, int head, string missing) =>
            view.GetEnum(key, head) is { Status: ReadStatus.Missing } ? missing : Enum(key, head);

        public double FilamentNumber(string key, int f, int h) => Ok(view.GetFilamentNumber(key, f, h), key).Value;

        public double FilamentNumberOr(string key, int f, int h)
        {
            ConfigRead<ConfigNumberValue> read = view.GetFilamentNumber(key, f, h);
            return read.Status == ReadStatus.Missing ? GcodeSupportRules.CoolingDefaults[key] : Ok(read, key).Value;
        }

        public int FilamentWholeOr(string key, int f, int h)
        {
            ConfigRead<int> read = view.GetFilamentInt(key, f, h);
            return read.Status == ReadStatus.Missing ? (int)GcodeSupportRules.CoolingDefaults[key] : Ok(read, key);
        }

        public bool SubstitutedBool(string key, bool missing)
        {
            ConfigRead<string> t = view.GetText(key);
            return t.Status == ReadStatus.Missing ? missing : GcodeSupportRules.SubstituteBool(t.IsOk ? t.Value : string.Empty);
        }

        public long FilamentLengthNm(string key, int f, int h) => MmToNm(FilamentNumber(key, f, h), key);

        /// <summary>文本读取的数值键（有限数）：缺键取 <paramref name="missing"/>，读不出判不支持。</summary>
        public double TextNumberOr(string key, double missing)
        {
            ConfigRead<string> t = view.GetText(key);
            return t.Status == ReadStatus.Missing ? missing : ParseText(key, t.IsOk ? t.Value.Trim() : string.Empty);
        }

        /// <summary>文本读取的可空按耗材数值键（逗号分隔，第 <paramref name="f"/> 个元素；只有一个元素时共用）：缺键、缺元素或 nil 为 null。</summary>
        public double? FilamentTextOverride(string key, int f)
        {
            ConfigRead<string> t = view.GetText(key);
            if (t.Status == ReadStatus.Missing || !t.IsOk)
            {
                return null;
            }

            string[] items = t.Value.Split(',');
            string item = (items.Length == 1 ? items[0] : f >= 0 && f < items.Length ? items[f] : "nil").Trim();
            return item is "nil" or "" ? null : ParseText(key, item);
        }

        /// <summary>文本值（去首尾空白）；缺键或读不出取 <paramref name="missing"/>。</summary>
        public string TextOr(string key, string missing)
        {
            ConfigRead<string> t = view.GetText(key);
            return t.Status == ReadStatus.Ok ? t.Value.Trim() : missing;
        }

        /// <summary>非负有限数的文本（同 <see cref="TextNumberOr"/> 的口径）。</summary>
        public static double ParseNumber(string key, string v) => ParseText(key, v.Trim());

        private static double ParseText(string key, string v) =>
            double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double x) && double.IsFinite(x) && x >= 0
                ? x
                : throw Unsupported(key, v, "must be a non-negative number (D-IRN-001 4)");

        public int FilamentInt(string key, int f, int h) => RoundToInt(FilamentNumber(key, f, h), key);

        /// <summary>按耗材的整数键（确认量纲"整数"，如 filament_map）。</summary>
        public int FilamentWhole(string key, int f, int h) => Ok(view.GetFilamentInt(key, f, h), key);

        public double? FilamentNumberOverride(string key, int f, int h) => Override(view.GetFilamentNumber(key, f, h), key, this) is { } v ? v.Value : null;

        /// <summary>按耗材的长度键（确认量纲"长度"，如 filament_diameter）。</summary>
        public long FilamentLength(string key, int f, int h) => Ok(view.GetFilamentLengthNm(key, f, h), key);

        /// <summary>长度量纲的耗材覆盖槽位键：nil / 缺省 → 不覆盖（null）。</summary>
        public long? FilamentLengthOverride(string key, int f, int h) => Override(view.GetFilamentLengthNm(key, f, h), key, this);

        /// <summary>按耗材（非槽位）键的元素文本：1 个元素适用于全部耗材，否则取第 f 个。</summary>
        public string FilamentText(string key, int f)
        {
            List<string> e = Elements(key);
            if (e.Count == 1)
            {
                return e[0];
            }

            return f < e.Count ? e[f] : throw Unsupported(key, ValueText(key), "no element for filament");
        }

        public bool FilamentBool(string key, int f) => ParseBool(FilamentText(key, f), key);

        public int? FilamentElementIndex(string key, int f, int h) => view.GetFilamentElementIndex(key, f, h);

        /// <summary>
        /// 字符串向量键的元素（按 <see cref="ConfigTextCodec.DecodeStringScalar"/> 去引号、还原转义）；缺键或读不出为 null。
        /// </summary>
        public string? FilamentModelText(string key, int f, int h)
        {
            ConfigRead<string> t = view.GetFilamentElementText(key, f, h);
            return t.IsOk ? ConfigTextCodec.DecodeStringScalar(t.Value) : null;
        }

        /// <summary>按耗材（槽位）取元素的原文：缺键 null；nil 写作 <c>nil</c>（由调用方判）；读不出判不支持。</summary>
        public string? FilamentElementTextOrNull(string key, int f, int h)
        {
            ConfigRead<string> t = view.GetFilamentElementText(key, f, h);
            return t.Status switch
            {
                ReadStatus.Ok => t.Value,
                ReadStatus.Missing => null,
                ReadStatus.Nil => "nil",
                _ => throw Unsupported(key, ValueText(key), "value cannot be read"),
            };
        }

        public bool? FilamentBoolOverride(string key, int f, int h) => Override(view.GetFilamentBool(key, f, h), key, this);

        public string? FilamentEnumOverride(string key, int f, int h) => Override(view.GetFilamentEnum(key, f, h), key, this);

        /// <summary>取值为百分数字面量的按耗材枚举键（如 <c>overhang_fan_threshold</c> 的 <c>50%</c>）：去掉 <c>%</c> 读整数；不是"整数%"判不支持。</summary>
        /// <summary>
        /// 同 <see cref="FilamentEnumPercent"/>，缺键或不在 <paramref name="allowed"/> 中的写法取原版缺省 <paramref name="fallback"/>
        /// （原版读配置时未知枚举值换成缺省〔Lix Config.cpp〕）。
        /// </summary>
        public int FilamentEnumPercentOr(string key, int f, int h, IReadOnlyList<string> allowed, int fallback)
        {
            ConfigRead<string> read = view.GetFilamentEnum(key, f, h);
            return read.IsOk && allowed.Contains(read.Value.Trim()) ? FilamentEnumPercent(key, f, h) : fallback;
        }

        public int FilamentEnumPercent(string key, int f, int h)
        {
            string text = Ok(view.GetFilamentEnum(key, f, h), key);
            return text.EndsWith('%') && int.TryParse(text.AsSpan(0, text.Length - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int v)
                ? v
                : throw Unsupported(key, ValueText(key), "not a whole percent");
        }

        /// <summary>Z 向长度量纲的耗材覆盖槽位键（<c>filament_retract_lift_above</c> / <c>_below</c>）：nil / 缺省 → 不覆盖（null）。同 <see
        /// cref="FilamentLengthOverride"/>，只是按绝对 Z 加视图的 Z 平移（<see cref="ZNm"/>）。原版按耗材覆盖打印机的抬升上下限。</summary>
        public long? FilamentZOverride(string key, int f, int h) => Override(view.GetFilamentZNm(key, f, h), key, this);

        /// <summary>整串 "nil,nil,…" 的覆盖键按耗材读为 Unparsed：全文全为 nil 时视为不覆盖，否则不支持。</summary>
        internal bool AllNilText(string key)
        {
            foreach (string x in Elements(key))
            {
                if (!string.Equals(x, "nil", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>生效值文本按键的分隔规则拆成元素（与读入时同一解码）；缺省为空表。</summary>
        private List<string> Elements(string key)
        {
            ConfigRead<string> text = view.GetText(key);
            if (text.Status == ReadStatus.Missing)
            {
                return new List<string>();
            }

            string line = Ok(text, key);
            var diagnostics = new ConfigDiagnostics();
            ConfigValue value = ConfigValueFactory.FromLine(key, line, "P8", diagnostics, ParseMode.Import);
            if (diagnostics.HasErrors)
            {
                throw Unsupported(key, ValueText(key), "value cannot be read");
            }

            if (value.Shape != ValueShape.Vector)
            {
                return new List<string> { value.Text };
            }

            // 文本类型向量以 ';' 分隔：U1 写的 nil,nil,… 整体成为一个元素，按 ',' 再拆一次以识别"全部 nil"。
            var list = new List<string>();
            foreach (string element in value.Elements)
            {
                if (element.Contains(',', StringComparison.Ordinal) && AllNil(element))
                {
                    list.AddRange(element.Split(','));
                }
                else
                {
                    list.Add(element);
                }
            }

            return list;
        }

        private static bool AllNil(string text)
        {
            foreach (string part in text.Split(','))
            {
                if (!string.Equals(part, "nil", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ParseBool(string text, string key) => text switch
        {
            "1" or "true" => true,
            "0" or "false" => false,
            _ => throw Unsupported(key, text, "not a boolean"),
        };

        private long MmToNm(double mm, string key)
        {
            if (!double.IsFinite(mm))
            {
                throw Unsupported(key, ValueText(key), "value is not finite");
            }

            ConversionResult r = LengthConversion.FromMm(mm);
            return r.IsOk ? r.Value : throw Unsupported(key, ValueText(key), "length out of range");
        }

        private T Ok<T>(ConfigRead<T> read, string key) => read.Status == ReadStatus.Ok
            ? read.Value
            : throw Unsupported(key, ValueText(key), "required value is " + read.Status.ToString().ToLowerInvariant());

        private static T? Override<T>(ConfigRead<T> read, string key, Reader r)
            where T : struct => read.Status switch
        {
            ReadStatus.Ok => read.Value,
            ReadStatus.Nil or ReadStatus.Missing => null,
            ReadStatus.Unparsed when r.AllNilText(key) => null,
            _ => throw Unsupported(key, r.ValueText(key), "value cannot be read"),
        };

        private static string? Override(ConfigRead<string> read, string key, Reader r) => read.Status switch
        {
            ReadStatus.Ok => read.Value,
            ReadStatus.Nil or ReadStatus.Missing => null,
            ReadStatus.Unparsed when r.AllNilText(key) => null,
            _ => throw Unsupported(key, r.ValueText(key), "value cannot be read"),
        };
    }
}
