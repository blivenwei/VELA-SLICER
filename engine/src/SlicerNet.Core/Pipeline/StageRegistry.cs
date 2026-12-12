using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Pipeline;

/// <summary>阶段 ID。间隔留给将来插入的阶段。</summary>
public static class StageIds
{
    public const int Load = 0;
    public const int ConfigCompose = 10;
    public const int SupportAndPreSliceChecks = 20;
    public const int Slice = 30;
    public const int Regions = 40;

    public const int Walls = 50;
    public const int PostSliceChecks = 55;
    public const int Infill = 60;

    /// <summary>P6s 支撑（全局）：墙与填充之后、PB 与 P7t 之前。</summary>
    public const int Support = 62;

    /// <summary>PB 物体 brim（全局，只处理第 0 层）。依赖 P6s（原版 brim 在支撑之后〔Lix Brim.cpp〕），故 ID 大于它（ID 须大于全部上游）。</summary>
    public const int Brim = 63;

    /// <summary>P6r 填充后报告（全局屏障）：报已记录的 R1，不读任何槽位。</summary>
    public const int PostInfillReport = 65;

    public const int PathOrder = 70;
    public const int ToolChange = 75;

    /// <summary>预留：起点修正（M4 不启用）。</summary>
    public const int SeamStartFix = 77;

    /// <summary>
    /// P7c 写出前路径冲突检查。不变量：凡在 P7t 之后产生或改动挤出几何的阶段（77 起点修正、裙边、混色 78 等）ID 都必须小于 79，
    /// 79 与 80 之间不得再插入改动路径几何的阶段。
    /// </summary>
    public const int PathConflictCheck = 79;

    public const int Gcode = 80;
    public const int Estimate = 90;
    public const int Preview = 100;
}

/// <summary>M4 阶段注册表：显式静态数据，不用反射。各阶段声明的配置键是键类别在本引擎中的事实来源；导出后与规格逐键核对。</summary>
public static class StageRegistry
{
    private static readonly StageEdge[] None = [];

    /// <summary>M4 的阶段图。</summary>
    public static StageGraph M4 { get; } = new(
    [
        new StageDescriptor(StageIds.Load, "P0 load", None, Granularity.PerPart, KeyReadScope.Declared, []),
        new StageDescriptor(StageIds.ConfigCompose, "P1 config", None, Granularity.Global, KeyReadScope.Declared, []),
        new StageDescriptor(
            StageIds.SupportAndPreSliceChecks,
            "P2 support and pre-slice checks",
            [D(StageIds.Load), D(StageIds.ConfigCompose)],
            Granularity.Global,
            KeyReadScope.AllKeys,
            []),
        new StageDescriptor(
            StageIds.Slice,
            "P3 slice",
            // P2→P3：放行开关打开时为数据边，P3 读取 P2 冻结的 GridPlanResult；关闭时保持门控边，M4 的读集、失效传播与指纹不变。
            [D(StageIds.Load), D(StageIds.ConfigCompose), Stages.SlicingSupportRules.MultiHeadIndependentLayerHeightsReleased ? D(StageIds.SupportAndPreSliceChecks) : G(StageIds.SupportAndPreSliceChecks)],
            Granularity.PerUnit,
            KeyReadScope.Declared,
            [
                // C、D 类与区域组划分读取的零件 extruder。多头独立层高的层高键不在这里：P3 只消费 P2 的结果，不读。
                "layer_height", "initial_layer_print_height", "slice_closing_radius", "slicing_mode", "extruder",
                "spiral_mode", "bottom_shell_layers", "bottom_shell_thickness",
                "resolution",
                "dithering_z_step_size", "dithering_local_z_mode", "dithering_step_painted_zones_only", "mixed_filament_gradient_mode",
                "make_overhang_printable", "make_overhang_printable_angle", "make_overhang_printable_hole_size",
                "zaa_enabled", "zaa_min_z",
                "enable_overlap_area_carving", // 2.4.2 开发者开关：同层重叠归属（D-CFG-015 2.4）
            ]),
        new StageDescriptor(
            StageIds.Regions,
            "P4 regions",
            [D(StageIds.Slice)],
            Granularity.PerUnit,
            KeyReadScope.Declared,
            [
                "xy_contour_compensation", "xy_hole_compensation", "elefant_foot_compensation",
                "elefant_foot_compensation_layers", "extruder",
                "initial_layer_line_width", "nozzle_diameter", "outer_wall_line_width", "line_width",
                "make_overhang_printable", "make_overhang_printable_angle", "make_overhang_printable_hole_size", "layer_height",
                "mmu_segmented_region_max_width", "mmu_segmented_region_interlocking_depth", "top_color_penetration_layers", "bottom_color_penetration_layers", "gap_infill_speed",
                "interlocking_beam", "interlocking_beam_layer_count", "interlocking_beam_width", "interlocking_boundary_avoidance", "interlocking_depth", "interlocking_orientation",
                "hole_to_polyhole", "hole_to_polyhole_max_edges", "hole_to_polyhole_threshold", "hole_to_polyhole_twisted",
                "wall_loops", "inner_wall_line_width",
                "interface_shells",
            ]),
        new StageDescriptor(
            StageIds.Walls,
            "P5 walls",
            [D(StageIds.Load), D(StageIds.Slice), D(StageIds.Regions)],
            Granularity.PerUnit,
            KeyReadScope.Declared,
            [
                "wall_generator", "wall_loops", "outer_wall_line_width", "inner_wall_line_width", "line_width",
                "initial_layer_line_width", "nozzle_diameter", "resolution", "wall_sequence",
                "wall_direction", "seam_position", "seam_gap", "only_one_wall_top", "detect_overhang_wall",
            ]),
        new StageDescriptor(
            StageIds.PostSliceChecks,
            "P5a post-slice checks and output layer plan",
            [D(StageIds.Load), D(StageIds.Slice), D(StageIds.Regions), D(StageIds.Walls)],
            Granularity.Global,
            KeyReadScope.Declared,
            []),
        new StageDescriptor(
            StageIds.Infill,
            "P6 infill",
            [D(StageIds.Load), D(StageIds.Slice), D(StageIds.Regions), D(StageIds.Walls), G(StageIds.PostSliceChecks)],
            Granularity.PerUnit,
            KeyReadScope.Declared,
            // P6 实际读取的键（InfillConfig.Declaration）：这些键若另由下游阶段声明，失效查询会从下游起算而漏掉 P6。
            [.. Infill.InfillConfig.Declaration.Keys]),
        new StageDescriptor(
            StageIds.Support,
            "P6s support",
            // P0 零件网格、P3 层网格、P4 区域、P5a 屏障之后。内部自查开关打开时另接 P5；普通支撑另接 P6（底桥填充面，厚桥裁剪）。有机树不读 P6，仍可在 P6 运行时提前起跑。
            [D(StageIds.Load), D(StageIds.Slice), D(StageIds.Regions), D(StageIds.Walls), D(StageIds.PostSliceChecks), D(StageIds.Infill)],
            Granularity.Global,
            KeyReadScope.Declared,
            [.. Support.SupportConfig.GenerationKeys()])
        {
            // 有机树只依赖切片结果，不依赖填充〔Lix PrintObject.cpp invalidate_step〕，可在 P6 运行时提前起跑；
            // 普通支撑读 P6，本次任务有普通支撑时不提前（StageBody.CanStartEarlyWithout）。
            MayStartEarly = true,
        },
        new StageDescriptor(
            StageIds.Brim,
            "PB object brim",
            // P0 零件网格（组高）、P3 第 0 层零件截面（宽度）、P4 第 0 层 XyCompensated（brim 区）；P6s 支撑首层
            [D(StageIds.Load), D(StageIds.Slice), D(StageIds.Regions), D(StageIds.Support)],
            Granularity.Global,
            KeyReadScope.Declared,
            [.. Brim.BrimStage.Keys]),
        new StageDescriptor(
            StageIds.PostInfillReport,
            "P6r post-infill report",
            [G(StageIds.Infill)],
            Granularity.Global,
            KeyReadScope.Declared,
            []),
        new StageDescriptor(
            StageIds.PathOrder,
            "P7 path order",
            // 内部自查开关打开时另接 P6s（支撑路径进层内顺序），关闭时阶段图不变。
            [D(StageIds.Load), D(StageIds.Slice), D(StageIds.Regions), D(StageIds.Brim), D(StageIds.Walls), D(StageIds.PostSliceChecks), D(StageIds.Infill), D(StageIds.Support), G(StageIds.PostInfillReport)], // S7 放开：P6s 边常接
            Granularity.PerOutputLayer,
            KeyReadScope.Declared,
            []),
        new StageDescriptor(
            StageIds.ToolChange,
            "P7t tool change and tower",
            [D(StageIds.Load), D(StageIds.Slice), D(StageIds.Regions), D(StageIds.Brim), D(StageIds.PostSliceChecks), D(StageIds.PathOrder)],
            Granularity.Global,
            KeyReadScope.Declared,
            []),
        new StageDescriptor(
            StageIds.PathConflictCheck,
            "P7c path conflict check",
            // 读 P0 对象表（归属名）、P5a 输出层计划（层顶）、P7t 输出（逐层路径与塔）；不读 P3 LayerPlan、不读配置键。
            [D(StageIds.Load), D(StageIds.PostSliceChecks), D(StageIds.ToolChange)],
            Granularity.PerOutputLayer,
            KeyReadScope.Declared,
            []),
        new StageDescriptor(
            StageIds.Gcode,
            "P8 gcode",
            // P7t 对单色件也发布 ToolchangePlan，P8 不读 P7 的路径。P8 → P7c 为门控边：有冲突不出 G-code。
            // P8 → P3：头块 max_z_height 取截面非空的最高层顶（原版各物体最后一层 print_z〔Lix GCode.cpp〕）。
            [D(StageIds.Load), D(StageIds.Slice), D(StageIds.Regions), D(StageIds.PostSliceChecks), D(StageIds.ToolChange), G(StageIds.PathConflictCheck)],
            Granularity.Sequential,
            KeyReadScope.AllKeysAsText,
            []),
        new StageDescriptor(
            StageIds.Estimate,
            "P9 estimate and assembly",
            [D(StageIds.Regions), D(StageIds.PostSliceChecks), D(StageIds.Infill), D(StageIds.Gcode)],
            Granularity.Global,
            KeyReadScope.Declared,
            []),
        new StageDescriptor(
            StageIds.Preview,
            "P10 preview",
            [D(StageIds.Load), D(StageIds.Regions), D(StageIds.PostSliceChecks), D(StageIds.ToolChange), D(StageIds.Estimate)],
            Granularity.Global,
            KeyReadScope.Declared,
            []),
    ])
    {
        // P10 只读 P9（PreviewStage）；它对 P0 / P4 / P5a / P7t 的数据边只承担失效传播与指纹，不读数据。
        NonReadingEdges = [(StageIds.Preview, StageIds.Load), (StageIds.Preview, StageIds.Regions), (StageIds.Preview, StageIds.PostSliceChecks), (StageIds.Preview, StageIds.ToolChange)],
    };

    /// <summary>读取 <c>PathSource</c>（P4 描述）或 <c>ObjectTable</c>（P0）的阶段。</summary>
    /// <summary>读取 P3 的 <c>LayerPlan</c>（槽位、合并序、窗口）的阶段。</summary>
    internal static readonly int[] LayerPlanReaders =
        [StageIds.Regions, StageIds.Walls, StageIds.PostSliceChecks, StageIds.Infill, StageIds.Support, StageIds.Brim, StageIds.PathOrder];

    internal static readonly int[] PathSourceReaders = [StageIds.PathOrder, StageIds.ToolChange, StageIds.Gcode, StageIds.Estimate, StageIds.Preview];

    internal static readonly int[] ObjectTableReaders =
        [StageIds.SupportAndPreSliceChecks, StageIds.PostSliceChecks, StageIds.Infill, StageIds.Support, StageIds.Brim, StageIds.PathOrder, StageIds.ToolChange, StageIds.PathConflictCheck, StageIds.Gcode, StageIds.Preview];

    private static StageEdge D(int id) => new(id, EdgeKind.Data);

    private static StageEdge G(int id) => new(id, EdgeKind.Gate);
}
