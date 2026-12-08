using System;
using System.Collections.Generic;
using System.Numerics;

namespace SlicerNet.Core.ToolChange.Type1;

// type1 擦拭塔的块间接口（0 步空实现）。字段与原版同名同义，坐标与量照原版用 float（Vector2 = 原版 Vec2f）。
// 原版：Lix 3bd21e04 GCode/WipeTower.hpp、Print.cpp。

/// <summary>塔内一段挤出的终点（原版 <c>WipeTower::Extrusion</c>）：位置、线宽（0 = 空移）、耗材。</summary>
internal readonly record struct Type1Extrusion(Vector2 Pos, float Width, int Tool);

internal sealed record Type1NozzleChangeResult
{
    public string Gcode { get; init; } = string.Empty;

    /// <summary>已旋转。</summary>
    public Vector2 StartPos { get; init; }

    public Vector2 EndPos { get; init; }

    /// <summary>未旋转。</summary>
    public Vector2 OriginStartPos { get; init; }

    public IReadOnlyList<Vector2> WipePath { get; init; } = [];

    public bool IsExtruderChange { get; init; } = true;
}

internal sealed record Type1ToolChangeResult
{
    public float PrintZ { get; init; }

    public float LayerHeight { get; init; }

    /// <summary>塔局部坐标的 G-code 文本（写出时平移、旋转、替换标记）。</summary>
    public string Gcode { get; init; } = string.Empty;

    public IReadOnlyList<Type1Extrusion> Extrusions { get; init; } = [];

    public Vector2 StartPos { get; init; }

    public Vector2 EndPos { get; init; }

    public float ElapsedTime { get; init; }

    public bool Priming { get; init; }

    public bool IsToolChange { get; init; }

    public Vector2 ToolChangeStartPos { get; init; }

    public IReadOnlyList<Vector2> WipePath { get; init; } = [];

    public float PurgeVolume { get; init; }

    public int InitialTool { get; init; }

    public int NewTool { get; init; }

    public bool IsFinishFirst { get; init; }

    public bool IsContact { get; init; }

    public Type1NozzleChangeResult NozzleChange { get; init; } = new();

    public bool CombinedAway { get; init; }

    public bool ForceTravel { get; init; }
}

/// <summary>整塔输出（原版 <c>Print::m_wipe_tower_data</c> 由 type1 一支回填的部分）。</summary>
internal sealed record Type1TowerOutput
{
    /// <summary>逐塔层的塔块，层内按写出次序。</summary>
    public IReadOnlyList<IReadOnlyList<Type1ToolChangeResult>> Layers { get; init; } = [];

    /// <summary>原版算出但 type1 不写进 G-code（只在 type2 时写），只进统计。</summary>
    public Type1ToolChangeResult? FinalPurge { get; init; }

    public float Depth { get; init; }

    public float Width { get; init; }

    public float BrimWidthReal { get; init; }

    /// <summary>塔外框（原版 <c>get_bbx()</c>），mm：MinX、MinY、MaxX、MaxY。</summary>
    public (float MinX, float MinY, float MaxX, float MaxY) Bbx { get; init; }

    public Vector2 RibOffset { get; init; }

    /// <summary>每耗材的塔内用料长度，mm。</summary>
    public IReadOnlyList<float> UsedFilament { get; init; } = [];

    public int ToolChanges { get; init; }

    /// <summary>外墙折线（原版 <c>get_outer_wall()</c>，按 z 升序的整张表，含 brim 圈），塔局部坐标，nm。</summary>
    public IReadOnlyList<(float Z, IReadOnlyList<Geo.Point2[]> Polylines)> OuterWalls { get; init; } = [];
}

/// <summary>一次 <c>plan_toolchange</c> 调用（层首一次 old = new 只登记塔层）。</summary>
internal readonly record struct Type1PlanCall(
    float PrintZ, float LayerHeight, int OldTool, int NewTool, float WipeVolumeEc, float WipeVolumeNc, float PurgeVolume, int OrderingLayerIdx);

internal sealed record Type1FilamentParameters
{
    public string Material { get; init; } = "PLA";

    public int Category { get; init; }

    public bool IsSoluble { get; init; }

    public bool IsSupport { get; init; }

    public int NozzleTemperature { get; init; }

    public int NozzleTemperatureInitialLayer { get; init; }

    public float RammingLineWidthMultiplicator { get; init; } = 1f;

    public float RammingStepMultiplicator { get; init; } = 1f;

    public float MaxESpeed { get; init; } = float.MaxValue;

    public IReadOnlyList<float> RammingSpeed { get; init; } = [];

    public float NozzleDiameter { get; init; }

    public float FilamentArea { get; init; }

    public float RetractLength { get; init; }

    public float RetractSpeed { get; init; }

    public float WipeDist { get; init; }

    /// <summary>[0] 换头、[1] 换喷嘴。</summary>
    public (float ExtruderChange, float NozzleChange) MaxERammingSpeed { get; init; }

    public (float ExtruderChange, float NozzleChange) RammingTravelTime { get; init; }

    public (IReadOnlyList<float> ExtruderChange, IReadOnlyList<float> NozzleChange) PrecoolT { get; init; } = ([], []);

    public (IReadOnlyList<float> ExtruderChange, IReadOnlyList<float> NozzleChange) PrecoolTFirstLayer { get; init; } = ([], []);

    public (int ExtruderChange, int NozzleChange) PrecoolTargetTemp { get; init; }

    public float FilamentCoolingBeforeTower { get; init; }

    public float FlatIronArea { get; init; }

    public float FilamentTowerInterfacePrintTemp { get; init; }

    public float FilamentTowerInterfacePreExtrusionDist { get; init; }

    public float FilamentTowerInterfacePreExtrusionLength { get; init; }

    public float FilamentPetgPreExtrusionOffsetDist { get; init; }

    public float MaxLayerHeight { get; init; }
}

internal sealed record Type1TowerInputs
{
    public int PlateIndex { get; init; }

    public Vector2 PlateOrigin { get; init; }

    public int FirstFilament { get; init; }

    /// <summary>末层 print_z（tool_ordering 为空时为 0）。</summary>
    public float MaxPrintZ { get; init; }

    public IReadOnlyList<int> AllFilaments { get; init; } = [];

    public IReadOnlyList<int> UsedFilamentIds { get; init; } = [];

    /// <summary><c>filament_adhesiveness_category</c>，按耗材。</summary>
    public IReadOnlyList<int> Categories { get; init; } = [];

    /// <summary>逐层耗材 → (喷嘴组, 头)（原版 <c>LayeredNozzleGroupResult</c>）；U1 每头一喷嘴，组号 = 头号。</summary>
    public Func<int, int, (int NozzleGroup, int Extruder)?> NozzleForFilament { get; init; } = static (_, _) => null;

    public IReadOnlyList<double> DefaultAcceleration { get; init; } = [];

    public IReadOnlyList<double> FirstLayerAcceleration { get; init; } = [];

    public IReadOnlyList<double> TravelAcceleration { get; init; } = [];

    public IReadOnlyList<double> FirstLayerTravelAcceleration { get; init; } = [];

    public float FirstLayerFlowRatio { get; init; } = 1f;

    public bool HasTpu { get; init; }

    /// <summary>各头共同可打印区（原版 <c>get_extruder_shared_printable_polygon()</c>），mm。</summary>
    public IReadOnlyList<IReadOnlyList<Vector2>> SharedBed { get; init; } = [];

    /// <summary>头数（原版 <c>m_config.nozzle_diameter</c> 元素数；<c>set_extruder</c> 的预冷表按它定长）。</summary>
    public int ExtruderCount { get; init; } = 1;

    /// <summary>原版 <c>LayeredNozzleGroupResult::is_support_dynamic_nozzle_map()</c>（换喷嘴时 M632 带 H）。</summary>
    public bool SupportDynamicNozzleMap { get; init; }

    /// <summary>不再由调用方填：A2 照原版 <c>set_extruder</c> 从配置自求（保留字段以免改 I-2 形状，忽略其值）。</summary>
    public IReadOnlyList<Type1FilamentParameters> PerFilament { get; init; } = [];

    /// <summary>
    /// 塔层不补填充的 ToolOrdering 层号（原版 <c>set_last_layer_extruder_fill(false)</c>，缠绕检测 / 延时摄影且该层塔分区为 0）；
    /// A2 按 <see cref="Type1PlanCall.OrderingLayerIdx"/> 对上塔层。
    /// </summary>
    public IReadOnlyList<int> LastLayerNoFill { get; init; } = [];
}

/// <summary>I-4：冲刷量（D 块实现；B 块调用）。</summary>
internal interface IType1Flush
{
    /// <summary>
    /// 从 <paramref name="fromFilament"/> 换到 <paramref name="toFilament"/> 的冲刷量，mm³：每喷嘴矩阵 × <c>flush_multiplier</c>（快速档 <c>flush_multiplier_fast</c>）。
    /// 不含冲进物体的扣减（B 块调 <c>FlushOverride</c>），不含 grab 扣减（见 <see cref="GrabPurgeVolume"/>）。
    /// </summary>
    public float Volume(int extruder, int fromFilament, int toFilament);

    /// <summary><c>grab_length</c> × 2.4（按耗材所在头）。</summary>
    public float GrabPurgeVolume(int filament);

    /// <summary>塔内擦料量：<c>filament_prime_volume</c>（换头）/ <c>filament_prime_volume_nc</c>（换喷嘴），缺项取 <c>prime_volume</c>；省料档恒 15。</summary>
    public (float Ec, float Nc) WipeVolume(int filament);
}

internal sealed record Type1LayerTools(
    float PrintZ, float WipeTowerLayerHeight, IReadOnlyList<int> Filaments, bool HasWipeTower, int WipeTowerPartitions);

/// <summary>I-5：type1 时的工具次序（B 块产出；C 块读初始耗材）。</summary>
internal interface IType1Ordering
{
    public IReadOnlyList<Type1LayerTools> Layers { get; }

    public int FirstFilament { get; }

    public IReadOnlyList<int> AllFilaments { get; }
}

internal static class Type1Tower
{
    /// <summary>塔体读的配置键（B 块须在其读取声明里声明这些键）。</summary>
    public static readonly IReadOnlyList<string> ConfigKeys =
    [
        "accel_to_decel_enable", "accel_to_decel_factor", "enable_arc_fitting", "enable_pre_heating", "enable_tower_interface_features",
        "enable_wrapping_detection", "extruder_printable_height", "filament_adhesiveness_category", "filament_change_length",
        "filament_change_length_nc", "filament_colour", "filament_cooling_before_tower", "filament_diameter", "filament_is_support", "filament_map",
        "filament_max_volumetric_speed", "filament_pre_cooling_temperature", "filament_pre_cooling_temperature_nc",
        "filament_ramming_travel_time", "filament_ramming_travel_time_nc", "filament_ramming_volumetric_speed",
        "filament_ramming_volumetric_speed_nc", "filament_soluble", "filament_tower_interface_pre_extrusion_dist",
        "filament_tower_interface_pre_extrusion_length", "filament_tower_interface_print_temp", "filament_tower_ironing_area",
        "filament_type", "gcode_flavor", "hotend_cooling_rate", "initial_layer_speed", "machine_max_acceleration_extruding",
        "max_layer_height", "nozzle_diameter", "nozzle_temperature", "nozzle_temperature_initial_layer", "nozzle_temperature_range_high",
        "physical_extruder_map", "prime_tower_brim_width", "prime_tower_enable_framework", "prime_tower_flat_ironing",
        "prime_tower_infill_gap", "prime_tower_skip_points", "prime_tower_width", "retraction_length", "retraction_speed",
        "timelapse_type", "travel_speed", "wipe_distance", "wipe_tower_extra_rib_length", "wipe_tower_filament", "wipe_tower_fillet_wall",
        "wipe_tower_max_purge_speed", "wipe_tower_no_sparse_layers", "wipe_tower_rib_width", "wipe_tower_sparse_layers_combination",
        "wipe_tower_wall_type", "wipe_tower_x", "wipe_tower_y",
    ];

    /// <summary>
    /// 照原版 <c>WipeTower</c> 构造、set_*、<c>set_extruder</c>（逐耗材）、逐次 <c>plan_toolchange</c>、<c>generate_new</c>。
    /// 收尾 <c>tool_change(-1)</c> 无挤出且 type1 不写进 G-code，不生成（<see cref="Type1TowerOutput.FinalPurge"/> 为空）。
    /// </summary>
    public static Type1TowerOutput Generate(Config.ConfigView config, Type1TowerInputs inputs, IReadOnlyList<Type1PlanCall> calls) =>
        Type1TowerBuilder.Run(config, inputs, calls);
}
