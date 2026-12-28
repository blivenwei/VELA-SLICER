using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls.Arachne;

namespace SlicerNet.Core.Walls;

/// <summary>P5 的配置声明与读取（F 类键，不含 <c>filament_map</c>），全部按 Typed 读取。物理头只取 <c>RegionDescriptor.Tool</c>。不支持的值（正常由 P2 先拦下）以
/// <c>E-SUP-RUNTIME</c> 兜底。</summary>
public static partial class WallConfig
{
    public const string WallGenerator = "wall_generator";
    public const string WallLoops = "wall_loops";
    public const string OuterWallLineWidth = "outer_wall_line_width";
    public const string InnerWallLineWidth = "inner_wall_line_width";
    public const string LineWidth = "line_width";
    public const string InitialLayerLineWidth = "initial_layer_line_width";
    public const string NozzleDiameter = "nozzle_diameter";
    public const string Resolution = "resolution";
    public const string WallSequence = "wall_sequence";
    public const string WallDirection = "wall_direction";
    public const string SeamPosition = "seam_position";
    public const string SeamGapKey = "seam_gap";
    public const string OnlyOneWallTop = "only_one_wall_top";
    public const string DetectOverhangWall = "detect_overhang_wall";

    /// <summary>悬垂反向三键（文本读取；阈值的百分比基准为该环线宽，不是配置键）。</summary>
    internal static readonly string[] OverhangReverseKeys = ["overhang_reverse", "overhang_reverse_internal_only", "overhang_reverse_threshold"];

    /// <summary>墙间间隙填充读键（文本读取）；<c>gap_infill_speed</c> 按头。</summary>
    internal static readonly string[] GapFillKeys = ["gap_infill_speed", "sparse_infill_density", "filter_out_gap_fill", "enable_arc_fitting"];

    public const string CounterboreHoleBridging = "counterbore_hole_bridging";

    /// <summary>悬垂额外外墙（文本读取 0 / 1，缺键取原版缺省 0）。</summary>
    public const string ExtraPerimetersOnOverhangs = "extra_perimeters_on_overhangs";

    /// <summary>分割墙层高调整三键（文本读取；P3 <c>RegionRunPass</c> 求墙倍数时经墙视图读）。</summary>
    internal static readonly string[] SplitWallAdjustKeys = ["split_wall_adjust", "split_wall_adjust_filament", "split_wall_adjust_direction"];

    /// <summary>悬垂额外外墙的流量读键（类型化，只在开启时读）；<c>bridge_line_width</c> 按头。</summary>
    internal static readonly string[] OverhangFlowKeys = ["thick_bridges", "bridge_line_width", "bridge_flow"];

    /// <summary>悬垂额外外墙所用填充区的读键（类型化，只在开启时读）。</summary>
    internal static readonly string[] FillAreaKeys = ["infill_wall_overlap", "top_bottom_infill_wall_overlap", "sparse_infill_line_width", "internal_solid_infill_line_width"];

    /// <summary>顶面单墙的拆分读键（文本读取）：<c>min_width_top_surface</c> 为 mm 或内墙线宽的百分比（缺键取原版缺省 300%）。填充裁剪 K 的稀疏线宽取 <see cref="FillAreaKeys"/> 第 3 项。</summary>
    internal static readonly string[] TopSplitKeys = ["top_shell_layers", "min_width_top_surface"];

    /// <summary>螺旋花瓶层判定读键（文本读取；<c>bottom_shell_layers</c> 见 <see cref="WallOptionKeys"/>）。</summary>
    internal static readonly string[] SpiralKeys = ["spiral_mode", "bottom_shell_thickness"];

    /// <summary>小周长阈值（mm；外墙 / 内墙各取本头的元素，缺键取原版缺省 0）。</summary>
    internal const string SmallPerimeterThresholdKey = "small_perimeter_threshold";

    /// <summary>顶面填充替代内墙（文本读取，缺键取原版缺省 100% / 0）〔Lix `PerimeterGenerator.cpp`〕。</summary>
    internal static readonly string[] TopReplaceKeys = ["top_surface_density", "top_surface_expansion"];

    /// <summary>墙序的附加读键（文本读取）：<c>is_infill_first</c>（缺键取原版缺省 0）、<c>brim_type</c>、<c>brim_width</c>（首层外侧裙边时外墙先打）。</summary>
    internal static readonly string[] OrderKeys = ["is_infill_first", "brim_type", "brim_width"];

    /// <summary>精确外墙与首层单墙（文本读取，缺键取原版缺省）：precise_outer_wall 缺省 1，only_one_wall_first_layer 缺省 0，bottom_shell_layers 缺省 3。</summary>
    internal static readonly string[] WallOptionKeys = ["precise_outer_wall", "only_one_wall_first_layer", "bottom_shell_layers"];

    /// <summary>交替额外墙（缺键取原版缺省 0）〔v2.5.2 `PerimeterGenerator.cpp`〕：原版层号为奇数、非螺旋层、<c>sparse_infill_density</c> 截成整数后 &gt; 0 时本层墙圈数加 1。</summary>
    internal const string AlternateExtraWallKey = "alternate_extra_wall";

    /// <summary>悬空墙最后打印（文本读取，缺键取原版缺省 0）〔v2.5.2 `PrintConfig.cpp`、`PerimeterGenerator.cpp`、`GCode.cpp`〕。</summary>
    internal const string UnsupportedWallLastKey = "unsupported_wall_last";

    public const string SupportedGenerator = "classic";

    public const string ArachneGenerator = "arachne";

    /// <summary>变线宽墙读键（文本读取，缺键取原版缺省）：0 initial_layer_min_bead_width、1 min_bead_width、2 min_feature_size、3 min_length_factor、4
    /// wall_transition_length、5 wall_transition_angle、6 wall_transition_filter_deviation、7 wall_distribution_count、8
    /// wall_maximum_resolution、9 wall_maximum_deviation。</summary>
    internal static readonly string[] ArachneKeys =
    [
        "initial_layer_min_bead_width", "min_bead_width", "min_feature_size", "min_length_factor", "wall_transition_length", "wall_transition_angle",
        "wall_transition_filter_deviation", "wall_distribution_count", "wall_maximum_resolution", "wall_maximum_deviation",
    ];
    public const string StaggeredInnerSeams = "staggered_inner_seams";

    public const string DetectThinWallKey = "detect_thin_wall";

    /// <summary>外墙环接缝内侧恢复回抽，供路径排序求点（<see cref="SeamSettings.BeforeExternalLoop"/>）。</summary>
    public const string WipeBeforeExternalLoopKey = "wipe_before_external_loop";

    /// <summary>外墙环内收擦嘴，供路径排序记支撑墙线（<see cref="SeamSettings.WipeInward"/>）。</summary>
    public const string WipeInwardKey = "wipe_inward";

    /// <summary>斜接缝键（文本读取，缺键取原版缺省）：0 type、1 conditional、2 angle、3 overhang、4 speed、5 flow、6 start height、7 entire loop、8 min length、9
    /// steps、10 inner walls。</summary>
    internal static readonly string[] ScarfKeys =
    [
        "seam_slope_type", "seam_slope_conditional", "scarf_angle_threshold", "scarf_overhang_threshold", "scarf_joint_speed", "scarf_joint_flow_ratio",
        "seam_slope_start_height", "seam_slope_entire_loop", "seam_slope_min_length", "seam_slope_steps", "seam_slope_inner_walls",
    ];

    /// <summary>
    /// 绒毛皮区域键：0 fuzzy_skin、1 thickness、2 point_distance、3 first_layer、4 mode、5 noise_type、6 scale、7 octaves、8 persistence、9 ripples_per_layer、
    /// 10 ripple_offset、11 layers_between_ripple_offset。进 P5 声明后成为区域配置表项的签名键（放在本文件，保证在 Declaration 之前初始化），
    /// 但不进墙兼容键（原版 <c>Layer::is_perimeter_compatible</c> 不比较绒毛键），故仍在同一墙组内按成员面归组（<see cref="FuzzySkin.GroupRegionByFuzzify"/>）。
    /// </summary>
    internal static readonly string[] FuzzyKeys =
    [
        "fuzzy_skin", "fuzzy_skin_thickness", "fuzzy_skin_point_distance", "fuzzy_skin_first_layer", "fuzzy_skin_mode", "fuzzy_skin_noise_type",
        "fuzzy_skin_scale", "fuzzy_skin_octaves", "fuzzy_skin_persistence", "fuzzy_skin_ripples_per_layer", "fuzzy_skin_ripple_offset",
        "fuzzy_skin_layers_between_ripple_offset",
    ];

    /// <summary>P5 读取的键：F 类键（按表中次序），去掉 <c>filament_map</c>。</summary>
    public static IReadOnlyList<string> ReadKeys { get; } =
    [
        WallGenerator, WallLoops, OuterWallLineWidth, InnerWallLineWidth, LineWidth, InitialLayerLineWidth, NozzleDiameter,
        Resolution, WallSequence, WallDirection, SeamPosition, SeamGapKey, OnlyOneWallTop, DetectOverhangWall,
    ];

    /// <summary>生产声明（<see cref="ConfirmedDimensions.Production"/>，百分比基准键由确认行给出）。</summary>
    public static ConfigReadDeclaration Declaration { get; } = CreateDeclaration(ConfirmedDimensions.Production);

    /// <summary>用给定确认表构造声明；单元测试传测试专用的 <c>ConfirmedDimensions.Create</c> 结果。</summary>
    internal static ConfigReadDeclaration CreateDeclaration(ConfirmedDimensions dimensions)
    {
        var keys = new List<(string, ConfigAccess)>(ReadKeys.Count);
        foreach (string k in ReadKeys)
        {
            keys.Add((k, ConfigAccess.Typed));
        }

        // 悬臂方向模式读键（文本读取，读不出按 Unreadable）。
        foreach (string k in BridgeDirection.DirectionKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in OverhangReverseKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in GapFillKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }
        keys.Add((CounterboreHoleBridging, ConfigAccess.Text));
        foreach (string k in TopSplitKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in TopReplaceKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        keys.Add((StaggeredInnerSeams, ConfigAccess.Text));
        keys.Add((WipeBeforeExternalLoopKey, ConfigAccess.Text));
        keys.Add((WipeInwardKey, ConfigAccess.Text));
        keys.Add((DetectThinWallKey, ConfigAccess.Text));
        keys.Add((SmallPerimeterThresholdKey, ConfigAccess.Text));
        keys.Add((Infill.InfillConfig.InterfaceShellsKey, ConfigAccess.Text)); // 界面壳：顶面单墙按同区域上层
        foreach (string k in SpiralKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in ScarfKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in OrderKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in WallOptionKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in ArachneKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in FuzzyKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        keys.Add((ExtraPerimetersOnOverhangs, ConfigAccess.Text));
        keys.Add((AlternateExtraWallKey, ConfigAccess.Text));
        keys.Add((UnsupportedWallLastKey, ConfigAccess.Text));
        foreach (string k in SplitWallAdjustKeys)
        {
            keys.Add((k, ConfigAccess.Text)); // P3 按区域合层经本视图读（RegionRunPass）
        }

        foreach (string k in OverhangFlowKeys)
        {
            keys.Add((k, ConfigAccess.Typed));
        }

        foreach (string k in FillAreaKeys)
        {
            keys.Add((k, ConfigAccess.Typed));
        }

        return ConfigReadDeclaration.Create("P5 墙", keys, [TaskInput.RunMode], dimensions);
    }

    /// <summary>
    /// 读取一个区域的墙线参数。线宽按原版区域流量解析（<see cref="Config.LineWidthResolver.RegionNm"/>）：打印首层且 <c>initial_layer_line_width</c> &gt; 0 时两种线宽都取它，
    /// 角色键值为 0 时取 <c>line_width</c>，再为 0 取自动线宽；h = t − b。不支持时抛 <see cref="Pipeline.PipelineFailureException"/>（<c>E-SUP-RUNTIME</c>）。
    /// <paramref name="topmost"/>：本层没有上一层（选重叠量键用）。<paramref name="heightNm"/>：非空时代替 t − b（只合墙段高）。
    /// <paramref name="raftLayers"/>：物体的筏层数，原版层号 = 组层号 + 筏层数（交替额外墙与悬垂反向的奇偶）。
    /// </summary>
    public static WallParameters Read(ConfigView view, RegionDescriptor d, bool topmost = false, long? heightNm = null, int raftLayers = 0, double modelRotationRad = 0)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(d);
        // 按用途耗材〔Lix LayerRegion.cpp〕：外墙按外墙头、内墙按内墙头、填充区的量按稀疏 / 内部实心头取列与喷嘴；其余按喷嘴的量取外墙头。
        int head = d.ToolOf(Slicing.FilamentRole.OuterWall).Value;
        int innerHead = d.ToolOf(Slicing.FilamentRole.InnerWall).Value;
        int sparseHead = d.ToolOf(Slicing.FilamentRole.Sparse).Value;
        int solidHead = d.ToolOf(Slicing.FilamentRole.Solid).Value;
        long h = heightNm ?? (d.Layer.TopNm - d.Layer.BottomNm);
        // 物体首层（组层 0）与打印首层（组层 0 且层底为 0）：有筏时物体首层不是打印首层〔Lix PerimeterGenerator.cpp 的 layer_id == 0 与 == raft_layers〕。
        bool firstLayer = d.Layer.Index == 0 && d.Layer.BottomNm == 0;
        bool objectFirst = d.Layer.Index == 0;

        string generator = Ok(view.GetEnum(WallGenerator), d, WallGenerator);
        bool spiral = SpiralLayer(view, d);
        bool arachne = !spiral && string.Equals(generator, ArachneGenerator, StringComparison.Ordinal); // 螺旋层恒用经典墙〔Lix LayerRegion.cpp〕
        if (!arachne && !string.Equals(generator, SupportedGenerator, StringComparison.Ordinal) && !(spiral && string.Equals(generator, ArachneGenerator, StringComparison.Ordinal)))
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.WallGenerator, WallGenerator, generator, WallGenerator + " = " + generator + " is not supported (S-WAL-000 3.10)");
        }

        WallOrder order = OrderOf(view, d, firstLayer);
        string direction = Ok(view.GetEnum(WallDirection), d, WallDirection);
        bool clockwise = direction switch
        {
            "ccw" => false,
            "cw" => true,
            _ => throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.WallDirection, WallDirection, direction, WallDirection + " = " + direction + " is not supported (S-WAL-000 3.10)"),
        };
        SeamMode seam = SeamOf(view, d);

        int loops = Ok(view.GetInt(WallLoops), d, WallLoops);
        if (loops < 0 || loops > WallSpacing.MaxLoops)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.WallLoops, WallLoops, WallReasons.Dec(loops), "wall_loops must be in [0, 65536] (S-WAL-000 3.10)");
        }

        // 交替额外墙〔v2.5.2〕：奇数层、非螺旋层、稀疏密度截成整数后 > 0 时 loop_number 加 1；首层单墙、顶面单墙在其后施加。wall_loops 原值另存（悬垂额外外墙用）。
        int wallLoopsSetting = loops;
        if (TextBool(view, d, AlternateExtraWallKey) && (d.ObjectLayerIndex + raftLayers) % 2 == 1 && !spiral
            && Math.Truncate(NonNegative(view.OnlySize, d, GapFillKeys[1], 0, allowPercent: true)) > 0)
        {
            loops++;
            if (loops > WallSpacing.MaxLoops)
            {
                throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.WallLoops, WallLoops, WallReasons.Dec(wallLoopsSetting), "wall_loops must be in [0, 65536] (S-WAL-000 3.10)");
            }
        }

        // wall_loops = 0 照原版：loop_number = −1，不出墙〔Lix `PerimeterGenerator.cpp`〕；
        // 物体首层开 only_one_wall_first_layer 时原版置 loop_number = 0，与 wall_loops = 1 的首层单墙相同，这里按 1 圈读。
        bool oneWallFirstLayer = objectFirst && TextBool(view, d, WallOptionKeys[1]) && NonNegative(view, d, WallOptionKeys[2], 3, allowPercent: false) > 0;
        if (loops == 0 && oneWallFirstLayer)
        {
            loops = 1;
        }

        // 线宽按原版区域流量解析：首层线宽值 > 0 才覆盖；角色键 0 → line_width → 自动。
        long w1 = Width(view, d, Config.LineWidthRole.ExternalPerimeter, head, h, firstLayer);
        long wi = Width(view, d, Config.LineWidthRole.Perimeter, innerHead, h, firstLayer);

        long resolution = Ok(view.GetLengthNm(Resolution), d, Resolution);
        if (resolution < 0)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, Resolution, WallReasons.Dec(resolution), "negative resolution");
        }

        long g = Ok(LengthOrPercentOfNozzle(view, SeamGapKey, head), d, SeamGapKey);
        if (g < 0)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.SeamGapNegative, SeamGapKey, WallReasons.Dec(g), "negative seam_gap (S-WAL-000 3.8.5)");
        }

        bool top = Ok(view.GetBool(OnlyOneWallTop), d, OnlyOneWallTop);
        bool overhang = Ok(view.GetBool(DetectOverhangWall), d, DetectOverhangWall);

        long nozzle = Ok(view.GetLengthNm(NozzleDiameter, head), d, NozzleDiameter);
        bool reverse = TextBool(view, d, OverhangReverseKeys[0]);
        bool internalOnly = TextBool(view, d, OverhangReverseKeys[1]);
        (double? pct, long nm) = Threshold(view, d, OverhangReverseKeys[2]);
        CounterboreMode counterbore = Counterbore(view, d);
        double counterboreAngle = counterbore == CounterboreMode.None ? 0 : CounterboreAngle(view, d, modelRotationRad);
        bool extra = TextBool(view, d, ExtraPerimetersOnOverhangs) && overhang && !objectFirst && !spiral && wallLoopsSetting > 0; // 螺旋层不出悬垂额外外墙〔Lix PerimeterGenerator.cpp〕；照原版按 wall_loops 原值 > 0
        // 悬垂额外外墙用 ext_overhang_flow：内墙角色（frPerimeter）的桥流量，线宽列与喷嘴按外墙耗材的头〔Lix `LayerRegion.cpp`〕。只在 extra 时读，不校验用不到的列。
        (long overhangSpacing, long overhangWidth) = extra
            ? OverhangFlow(view, d, head, nozzle, innerHead == head ? wi : Width(view, d, Config.LineWidthRole.Perimeter, head, h, false), h)
            : (0, 0);

        // 悬垂额外外墙所用的填充区（与 P6 同一公式）；extra 时必非首层。
        long fillSparseW = 0, fillSolidW = 0, overlapOne = 0, overlapN = 0, overlapTop = 0;
        if (extra)
        {
            fillSparseW = Ok(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.Infill, sparseHead, false), d, FillAreaKeys[2]);
            fillSolidW = Ok(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.SolidInfill, solidHead, false), d, FillAreaKeys[3]);
            string key = topmost ? FillAreaKeys[1] : FillAreaKeys[0];
            long halfSolid = Infill.InfillSpacing.HalfSpacingNm(fillSolidW, h);
            overlapOne = Ok(view.GetPercentOfNmLix(key, halfSolid + Infill.InfillSpacing.HalfSpacingNm(w1, h)), d, key);
            overlapN = Ok(view.GetPercentOfNmLix(key, halfSolid + Infill.InfillSpacing.HalfSpacingNm(wi, h)), d, key);

            // 顶面填充区外扩 o_top（与 P6 同口径；最高层不拆分，取 0）。
            overlapTop = topmost ? 0 : Ok(view.GetPercentOfNmLix(FillAreaKeys[1], halfSolid + Infill.InfillSpacing.HalfSpacingNm(wi, h)), d, FillAreaKeys[1]);
        }

        // 顶面单墙：top_shell_layers 为 0 时不施加；拆分的 m 与 K 只在 N ≥ 2 时用到。
        int topShells = top ? (int)Math.Min(int.MaxValue, NonNegative(view, d, TopSplitKeys[0], 0, allowPercent: false)) : 0;
        long topMinWidth = 0, topClipSparse = 0;
        bool topReplaces = false;
        if (top && topShells > 0 && loops >= 2)
        {
            topReplaces = NonNegative(view, d, TopReplaceKeys[0], 100, allowPercent: true) > 0 && NonNegative(view, d, TopReplaceKeys[1], 0, allowPercent: false) > 0;
            (double? topPct, long topAbs) = Threshold(view, d, TopSplitKeys[1], 300);
            topMinWidth = topPct is double q ? (long)Math.Floor((q / 100.0 * wi) + 0.5) : topAbs;
            long sp = Ok(view.GetLengthOrPercentNm(FillAreaKeys[2], sparseHead), d, FillAreaKeys[2]);
            long sparseNozzle = sparseHead == head ? nozzle : Ok(view.GetLengthNm(NozzleDiameter, sparseHead), d, NozzleDiameter);
            topClipSparse = sp > 0 ? sp : (long)Math.Floor((1.125 * sparseNozzle) + 0.5); // 原版 auto_extrusion_width(frInfill) = 1.125 × 喷嘴直径
        }

        ArachneSettings? arachneSettings = null;
        if (arachne)
        {
            arachneSettings = ReadArachne(view, d, firstLayer, head, nozzle, sparseHead, solidHead, h);
        }

        return new WallParameters(loops, w1, wi, h, resolution, g, top, overhang && !objectFirst, view.RunMode)
        {
            Arachne = arachneSettings,
            Spiral = spiral,
            SpiralMode = TextBool(view, d, SpiralKeys[0]),
            InterfaceShells = Infill.InfillConfig.ReadBool(view, Infill.InfillConfig.InterfaceShellsKey, false), // 原版读法：非 0 / 1 的写法按替换规则
            NozzleNm = nozzle,
            Seam = seam,
            StaggeredInnerSeams = TextBool(view, d, StaggeredInnerSeams),
            WipeBeforeExternalLoop = TextBool(view, d, WipeBeforeExternalLoopKey),
            WipeInward = TextBool(view, d, WipeInwardKey),
            DetectThinWall = !arachne && TextBool(view, d, DetectThinWallKey),
            SmallPerimeterLengthNm = SmallPerimeterLength(view, d, head),
            SmallPerimeterInnerLengthNm = SmallPerimeterLength(view, d, innerHead),
            Scarf = ScarfOf(view, d, g, nozzle, ScarfWidth(view, OuterWallLineWidth, head, w1), ScarfWidth(view, InnerWallLineWidth, innerHead, wi)),
            Order = order,
            Clockwise = clockwise,
            PreciseOuterWall = TextBool(view, d, WallOptionKeys[0], true) && string.Equals(Ok(view.GetEnum(WallSequence), d, WallSequence), "inner wall/outer wall", StringComparison.Ordinal),
            OneWallFirstLayer = oneWallFirstLayer,
            LayerIndex = d.Layer.Index,
            RaftLayers = raftLayers,
            LayerId = d.ObjectLayerIndex + raftLayers, // 原版 layer_id：多头按区域合层时取细网格层号
            WallLoopsSetting = wallLoopsSetting,
            UnsupportedLast = TextBool(view, d, UnsupportedWallLastKey),
            PrintFirstLayer = firstLayer,
            OverhangReverse = reverse,
            ReverseInternalOnly = internalOnly,
            ReverseThresholdPercent = pct,
            ReverseThresholdNm = nm,
            GapFillEnabled = GapSpeed(view.OnlySize, d, head) > 0,
            GapExtraPass = NonNegative(view.OnlySize, d, GapFillKeys[1], 0, allowPercent: true) != 0,
            GapFilterNm = NonNegative(view, d, GapFillKeys[2], 0, allowPercent: false) * 1_000_000,
            GapSimplifyNm = (TextBool(view, d, GapFillKeys[3]) ? 0.2 : 1.0) * Math.Max(resolution, 100), // 原版 resolution 不大于 EPSILON 时取 EPSILON（0.0001 mm）
            ArcFittingKey = TextBool(view, d, GapFillKeys[3]),
            ArcFitting = TextBool(view, d, GapFillKeys[3]) && !TextBool(view, d, SpiralKeys[0]), // 原版按全局 spiral_mode 判，不按螺旋层
            Counterbore = counterbore,
            CounterboreAngleRad = counterboreAngle,
            ExtraOverhangPerimeters = extra,
            OverhangSpacingNm = overhangSpacing,
            OverhangWidthNm = overhangWidth,
            FillSparseWidthNm = fillSparseW,
            FillSolidWidthNm = fillSolidW,
            FillOverlapOneWallNm = overlapOne,
            FillOverlapNm = overlapN,
            FillTopOverlapNm = overlapTop,
            TopShellLayers = topShells,
            TopMinWidthNm = topMinWidth,
            TopClipSparseWidthNm = topClipSparse,
            TopFillReplacesInnerWalls = topReplaces,
            BrimOuterWallsFirst = arachne && firstLayer && BrimPutsOuterWallsFirst(view, d), // 2.5.2 outer_walls_first_for_brim（classic 照旧只认 outer_only）
        };
    }

    /// <summary>变线宽墙的参数：文本读取，缺键取原版缺省；填充区所用的线宽与重叠量按原版 process_arachne 读取。</summary>
    private static ArachneSettings ReadArachne(ConfigView view, RegionDescriptor d, bool firstLayer, int head, long nozzleNm, int sparseHead, int solidHead, long h)
    {
        double minNozzle = double.MaxValue;
        for (int i = 0; i < Math.Max(1, view.HeadCount); i++)
        {
            ConfigRead<long> n = view.GetLengthNm(NozzleDiameter, i);
            if (n.IsOk && n.Value > 0)
            {
                minNozzle = Math.Min(minNozzle, n.Value / 1e6);
            }
        }

        if (minNozzle == double.MaxValue)
        {
            minNozzle = nozzleNm / 1e6;
        }

        double angle = NonNegative(view, d, ArachneKeys[5], 10, allowPercent: false);
        double count = NonNegative(view, d, ArachneKeys[7], 1, allowPercent: false);
        if (angle < 1 || angle > 59 || count < 1 || count != Math.Floor(count) || count > int.MaxValue)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, ArachneKeys[5], WallReasons.Dec((long)angle),
                "wall_transition_angle must be in [1, 59] and wall_distribution_count a positive integer");
        }

        // 稀疏、内部实心线宽按各自耗材的头；首层取各头的首层线宽。原版 process_arachne 取区域流量：首层线宽值 > 0 才覆盖，角色键 0 → line_width → 自动 1.125 × 喷嘴。
        long sparse = firstLayer
            ? Width(view, d, Config.LineWidthRole.Infill, sparseHead, h, true)
            : Ok(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.Infill, sparseHead, false), d, FillAreaKeys[2]);
        long solid = firstLayer
            ? Width(view, d, Config.LineWidthRole.SolidInfill, solidHead, h, true)
            : Ok(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.SolidInfill, solidHead, false), d, FillAreaKeys[3]);
        (bool infillPct, double infill) = OverlapOf(view, d, FillAreaKeys[0], 15);
        (bool tbPct, double tb) = OverlapOf(view, d, FillAreaKeys[1], 25);
        return new ArachneSettings(
            NonNegative(view, d, ArachneKeys[firstLayer ? 0 : 1], 85, allowPercent: true),
            NonNegative(view, d, ArachneKeys[2], 25, allowPercent: true),
            NonNegative(view, d, ArachneKeys[3], 0.5, allowPercent: false),
            NonNegative(view, d, ArachneKeys[4], 100, allowPercent: true),
            angle,
            NonNegative(view, d, ArachneKeys[6], 25, allowPercent: true),
            (int)count,
            NonNegative(view, d, ArachneKeys[8], 0.5, allowPercent: false),
            NonNegative(view, d, ArachneKeys[9], 0.025, allowPercent: false),
            minNozzle,
            sparse,
            solid,
            infillPct,
            infill,
            tbPct,
            tb,
            Ok(view.GetEnum(WallSequence), d, WallSequence) switch
            {
                "outer wall/inner wall" => WallSequenceMode.OuterInner,
                "inner-outer-inner wall" => WallSequenceMode.InnerOuterInner,
                _ => WallSequenceMode.InnerOuter,
            });
    }

    /// <summary>重叠量键（mm 或百分数，原版 FloatOrPercent）：返回（是否百分数，数值）；缺键取原版缺省百分数。</summary>
    private static (bool Percent, double Value) OverlapOf(ConfigView view, RegionDescriptor d, string key, double missingPercent)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return (true, missingPercent);
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        if (!Pipeline.Stages.SupportRuleEval.TryNumber(v, out double x, out bool percent) || !double.IsFinite(x) || x < 0)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " must be a non-negative length or percentage");
        }

        return (percent, x);
    }

    /// <summary>内墙角色的桥接流（原版 <c>layerm.bridging_flow(frPerimeter, thick_bridges)</c>）的线距与线宽 nm〔Lix
    /// `LayerRegion.cpp`〕：按内墙头取喷嘴与线宽列，非厚桥时以本层内墙线宽为底。普通支撑去桥把直线悬垂墙段加厚用。</summary>
    internal static (long SpacingNm, long WidthNm) PerimeterBridgeFlow(ConfigView view, RegionDescriptor d)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(d);
        int innerHead = d.ToolOf(Slicing.FilamentRole.InnerWall).Value;
        long h = d.Layer.TopNm - d.Layer.BottomNm;
        bool firstLayer = d.Layer.Index == 0 && d.Layer.BottomNm == 0;
        long nozzle = Ok(view.GetLengthNm(NozzleDiameter, innerHead), d, NozzleDiameter);
        return OverhangFlow(view, d, innerHead, nozzle, Width(view, d, Config.LineWidthRole.Perimeter, innerHead, h, firstLayer), h);
    }

    /// <summary>
    /// 悬垂额外外墙的线距与线宽〔Lix `LayerRegion.cpp` ext_overhang_flow、`Flow.cpp`〕：厚桥时 d = <c>bridge_line_width</c>（0 时喷嘴直径）·
    /// √<c>bridge_flow</c>（流量比 ≤ 0 时不乘），线宽 d、线距 d + 0.05 mm；
    /// 否则 w = <c>bridge_line_width</c>（0 时内墙线宽），线距 = w − h·(1 − π/4)，线宽按"保持线距、截面乘流量比"重算。结果按原版 <c>scaled_spacing()</c> /
    /// <c>scaled_width()</c> 向零截断为 nm。
    /// </summary>
    private static (long SpacingNm, long WidthNm) OverhangFlow(ConfigView view, RegionDescriptor d, int head, long nozzleNm, long innerWidthNm, long h)
    {
        bool thick = Ok(view.GetBool(OverhangFlowKeys[0]), d, OverhangFlowKeys[0]);
        long bridgeW = Ok(view.GetLengthOrPercentNm(OverhangFlowKeys[1], head), d, OverhangFlowKeys[1]);
        double ratio = Ok(view.GetNumber(OverhangFlowKeys[2]), d, OverhangFlowKeys[2]).Value;
        if (!double.IsFinite(ratio))
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, OverhangFlowKeys[2], "non-finite", OverhangFlowKeys[2] + " must be a finite number");
        }

        double spacingMm;
        double widthMm;
        if (thick)
        {
            double dmr = (bridgeW > 0 ? bridgeW : nozzleNm) / 1e6;
            if (ratio > 0)
            {
                dmr *= Math.Sqrt(ratio);
            }

            widthMm = dmr;
            spacingMm = dmr + 0.05; // BRIDGE_EXTRA_SPACING
        }
        else
        {
            double w = (bridgeW > 0 ? bridgeW : innerWidthNm) / 1e6;
            double hm = h / 1e6;
            (widthMm, _, spacingMm) = Paths.BridgeFlow.WithFlowRatio(w, hm, w - (hm * (1 - (0.25 * Math.PI))), ratio); // 截面变小时线距随新线宽重求〔Lix Flow.hpp〕
        }

        if (!(spacingMm > 0) || !(widthMm > 0))
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, OverhangFlowKeys[1], "non-positive",
                "overhang perimeter flow has a non-positive spacing or width (extra_perimeters_on_overhangs)");
        }

        return ((long)(spacingMm * 1e6), (long)(widthMm * 1e6));
    }

    /// <summary><c>counterbore_hole_bridging</c>：none / partiallybridge / sacrificiallayer〔Lix `PrintConfig.cpp`〕；缺键取原版缺省 none；其余写法判不支持。</summary>
    private static CounterboreMode Counterbore(ConfigView view, RegionDescriptor d)
    {
        ConfigRead<string> t = view.GetText(CounterboreHoleBridging);
        if (t.Status == ReadStatus.Missing)
        {
            return CounterboreMode.None;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return v switch
        {
            "none" => CounterboreMode.None,
            "partiallybridge" => CounterboreMode.PartialBridge,
            "sacrificiallayer" => CounterboreMode.SacrificialLayer,
            _ => throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, CounterboreHoleBridging, v, CounterboreHoleBridging + " must be none, partiallybridge or sacrificiallayer"),
        };
    }

    /// <summary>沉孔桥检测器的给定方向〔Lix `PerimeterGenerator.cpp`〕：<c>bridge_angle</c> &gt; 0 且非相对时为该角（弧度），其余为 0 = 自动检测。固定角在
    /// <c>align_infill_direction_to_model</c> 为真时加实例旋转 <paramref name="modelRotationRad"/>（double atan2）；桥向键读不出时判不支持。</summary>
    private static double CounterboreAngle(ConfigView view, RegionDescriptor d, double modelRotationRad)
    {
        (BridgeDirectionMode mode, double angle) = BridgeDirection.ReadMode(view);
        return mode switch
        {
            BridgeDirectionMode.Fixed => angle,
            BridgeDirectionMode.FixedAligned => angle + modelRotationRad,
            BridgeDirectionMode.Auto or BridgeDirectionMode.Relative => 0,
            _ => throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, BridgeDirection.DirectionKeys[0], "unreadable",
                "counterbore hole bridging needs a readable bridge direction (bridge_angle, relative_bridge_angle, align_infill_direction_to_model)"),
        };
    }

    /// <summary><c>gap_infill_speed</c> 取本头的元素（mm/s）；缺键取原版缺省 30〔Lix `PrintConfig.cpp`〕。</summary>
    private static double GapSpeed(ConfigView view, RegionDescriptor d, int head)
    {
        string key = GapFillKeys[0];
        ConfigRead<string> t = view.GetHeadElementText(key, head);
        if (t.Status == ReadStatus.Missing)
        {
            return 30;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        if (!Pipeline.Stages.SupportRuleEval.TryPlainNumber(key, v, out double x) || !double.IsFinite(x) || x < 0) // 带 % 照原版按数读
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " must be a non-negative speed");
        }

        return x;
    }

    /// <summary>小周长墙环长度上限（nm，binary64）〔Lix `libslic3r.h` SMALL_PERIMETER_LENGTH：(L / SCALING_FACTOR) · 2 ·
    /// π，照原版运算次序〕：<c>small_perimeter_threshold</c> 取 <paramref name="head"/> 的元素（外墙环取外墙头、内墙环取内墙头），缺键 / 空槽取 0；负数与读不出判配置错。</summary>
    private static double SmallPerimeterLength(ConfigView view, RegionDescriptor d, int head)
    {
        string key = SmallPerimeterThresholdKey;
        ConfigRead<string> t = view.GetHeadElementText(key, head);
        if (t.Status == ReadStatus.Missing)
        {
            return 0;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        if (!Pipeline.Stages.SupportRuleEval.TryPlainNumber(key, v, out double x) || !double.IsFinite(x) || x < 0)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " must be a non-negative length");
        }

        return x / 1e-6 * 2 * Math.PI;
    }

    /// <summary>非负数值键（文本读取；<paramref name="allowPercent"/> 时可带 %，取百分数）；缺键取 <paramref name="missing"/>。</summary>
    private static double NonNegative(ConfigView view, RegionDescriptor d, string key, double missing, bool allowPercent)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return missing;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        bool ok = Pipeline.Stages.SupportRuleEval.TryNumber(v, out double x, out bool percent);
        if (percent && !allowPercent && Pipeline.Stages.SupportRuleEval.PercentReadsAsNumber(key))
        {
            percent = false; // 普通浮点键带 % 照原版按数读
        }

        if (!ok || (percent && !allowPercent) || !double.IsFinite(x) || x < 0)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " must be a non-negative number");
        }

        return x;
    }

    /// <summary>
    /// 斜接缝设置〔Lix `PrintConfig.cpp` 取值范围与缺省〕：<c>seam_slope_type</c> = none 时为 null，其余键不读；external / all 之外的取值、超出原版范围的数值判不支持。
    /// 线宽取外墙 / 内墙线宽 w₁ / w_i（第 0 层不启用斜坡，两者一致）。
    /// </summary>
    /// <summary>
    /// 条件斜接缝的线宽照原版读原文、不回落〔Lix `GCode.cpp` <c>get_abs_value</c>〕：角色键值为 0（含 <c>0%</c>）时为 0（悬垂判据恒假，不启用斜坡），否则即解析所得的线宽。
    /// </summary>
    private static long ScarfWidth(ConfigView view, string key, int head, long resolved) =>
        Config.LineWidthResolver.Raw(view, key, head) is { Number: 0 } ? 0 : resolved;

    private static ScarfSettings? ScarfOf(ConfigView view, RegionDescriptor d, long seamGapNm, long nozzleNm, long w1, long wi)
    {
        string type = ScarfText(view, ScarfKeys[0], "none");
        bool all;
        switch (type)
        {
            case "none":
                return null;
            case "external":
                all = false;
                break;
            case "all":
                all = true;
                break;
            default:
                throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, ScarfKeys[0], type, ScarfKeys[0] + " must be none, external or all");
        }

        bool conditional = TextBool(view, d, ScarfKeys[1]);
        (double angle, _) = ScarfNumber(view, d, ScarfKeys[2], 155, false, allowPercent: false, 0, 180);
        (double overhang, _) = ScarfNumber(view, d, ScarfKeys[3], 40, true, allowPercent: true, 0, double.MaxValue);
        (double speed, bool speedPct) = ScarfNumber(view, d, ScarfKeys[4], 100, true, allowPercent: true, 0, double.MaxValue);
        (double flow, _) = ScarfNumber(view, d, ScarfKeys[5], 1, false, allowPercent: false, 0, 2);
        (double start, bool startPct) = ScarfNumber(view, d, ScarfKeys[6], 0, false, allowPercent: true, 0, double.MaxValue);
        bool entire = TextBool(view, d, ScarfKeys[7]);
        (double minLength, _) = ScarfNumber(view, d, ScarfKeys[8], 20, false, allowPercent: false, 0, double.MaxValue);
        (double steps, _) = ScarfNumber(view, d, ScarfKeys[9], 10, false, allowPercent: false, 1, int.MaxValue);
        if (steps != Math.Floor(steps))
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, ScarfKeys[9], ScarfText(view, ScarfKeys[9], string.Empty), "seam_slope_steps must be an integer >= 1");
        }

        if (speed <= 0)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, ScarfKeys[4], ScarfText(view, ScarfKeys[4], string.Empty), "scarf_joint_speed must be positive");
        }

        bool inner = TextBool(view, d, ScarfKeys[10]);
        return new ScarfSettings(all, inner, conditional, angle, overhang, start, startPct, entire, minLength, (int)steps, seamGapNm, nozzleNm, w1, wi, speed, speedPct, flow);
    }

    private static string ScarfText(ConfigView view, string key, string missing)
    {
        ConfigRead<string> t = view.GetText(key);
        return t.Status == ReadStatus.Missing ? missing : t.IsOk ? t.Value.Trim() : string.Empty;
    }

    /// <summary>斜接缝数值键：数值或百分比（<paramref name="allowPercent"/>），落在 [lo, hi]；缺键取原版缺省 <paramref name="missing"/>（<paramref name="missingPercent"/> 为是否百分比）。</summary>
    private static (double Value, bool Percent) ScarfNumber(ConfigView view, RegionDescriptor d, string key, double missing, bool missingPercent, bool allowPercent, double lo, double hi)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return (missing, missingPercent);
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        bool ok = Pipeline.Stages.SupportRuleEval.TryNumber(v, out double x, out bool percent);
        if (percent && !allowPercent && Pipeline.Stages.SupportRuleEval.PercentReadsAsNumber(key))
        {
            percent = false; // 普通浮点键带 % 照原版按数读
        }

        if (!ok || (percent && !allowPercent) || !double.IsFinite(x) || x < lo || x > hi)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " is out of range (S-WAL-000 3.8.8)");
        }

        return (x, percent);
    }

    /// <summary>布尔键文本（0 / 1 / true / false）；缺键取 <paramref name="missing"/>（原版缺省）；其余写法判不支持。</summary>
    /// <summary>螺旋花瓶层〔Lix `LayerRegion.cpp`：spiral_mode 且 层号 ≥ bottom_shell_layers 且 print_z ≥ bottom_shell_thickness − EPS〕。</summary>
    internal static bool SpiralLayer(ConfigView view, RegionDescriptor d)
    {
        if (!TextBool(view, d, "spiral_mode"))
        {
            return false;
        }

        double bottom = NonNegative(view, d, WallOptionKeys[2], 3, allowPercent: false);
        double thicknessNm = NonNegative(view, d, SpiralKeys[1], 0, allowPercent: false) * 1_000_000;
        return d.Layer.Index >= bottom && d.Layer.TopNm >= thicknessNm - 100;
    }

    private static bool TextBool(ConfigView view, RegionDescriptor d, string key, bool missing = false)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return missing;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return v switch
        {
            "1" or "true" => true,
            "0" or "false" => false,
            _ => throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " must be 0 or 1"),
        };
    }

    /// <summary><c>overhang_reverse_threshold</c>：mm 或百分比（相对该环线宽）〔Lix `PerimeterGenerator.cpp`〕；缺键取原版缺省 50%。</summary>
    private static (double? Percent, long Nm) Threshold(ConfigView view, RegionDescriptor d, string key, double missingPercent = 50)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return (missingPercent, 0);
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        if (!Pipeline.Stages.SupportRuleEval.TryNumber(v, out double x, out bool percent) || !double.IsFinite(x) || x < 0)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " must be a non-negative length or percentage");
        }

        return percent ? (x, 0) : (null, (long)Math.Floor((x * 1_000_000) + 0.5));
    }

    /// <summary>
    /// 只读悬空岛判定要用的几何量（w₁、w_i、h），其余参数取占位值。悬空岛判定（安全拒绝）须排在本单元一切可回退判定之前，因此不能先走 <see cref="Read"/>：
    /// 那里与线宽无关的配置不支持时会先抛可回退的 <c>E-SUP-RUNTIME</c>。线宽本身读不出时仍抛。
    /// </summary>
    public static WallParameters ReadWidths(ConfigView view, RegionDescriptor d)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(d);
        int head = d.ToolOf(Slicing.FilamentRole.OuterWall).Value;
        int innerHead = d.ToolOf(Slicing.FilamentRole.InnerWall).Value;
        long h = d.Layer.TopNm - d.Layer.BottomNm;
        bool first = d.Layer.Index == 0 && d.Layer.BottomNm == 0;
        long w1 = Width(view, d, Config.LineWidthRole.ExternalPerimeter, head, h, first);
        long wi = Width(view, d, Config.LineWidthRole.Perimeter, innerHead, h, first);
        return new WallParameters(1, w1, wi, h, 0, 0, false, false, view.RunMode);
    }

    /// <summary>"长度或喷嘴直径百分比"键：基准键 <c>nozzle_diameter</c> 由确认行给出，取区域物理头的元素。</summary>
    private static ConfigRead<long> LengthOrPercentOfNozzle(ConfigView view, string key, int head) =>
        view.GetLengthOrPercentNm(key, head);

    private static long Width(ConfigView view, RegionDescriptor d, Config.LineWidthRole role, int head, long h, bool firstLayer)
    {
        string key = firstLayer && Config.LineWidthResolver.Raw(view, InitialLayerLineWidth, head) is { Number: > 0 } ? InitialLayerLineWidth : Config.LineWidthResolver.KeyOf(role);
        long w = Ok(Config.LineWidthResolver.RegionNm(view, role, head, firstLayer), d, key);
        // w < h 照原版照打（圆角矩形截面）；只有线距 w − γh ≤ 0 时原版抛负线距不出件〔Lix `Flow.cpp`〕。
        if (w <= 0 || w > WallSpacing.MaxWidthNm || Infill.InfillSpacing.LineSpacingNm(w, h) <= 0)
        {
            throw WallReasons.Fail(
                d,
                WallReasons.CategoryConfig,
                WallReasons.WallWidth,
                key,
                WallReasons.Dec(w),
                "line width must be > 0 with positive spacing at layer thickness " + WallReasons.Dec(h) + " nm (S-WAL-000 3.1.3, 3.1.4)");
        }

        return w;
    }

    /// <summary><c>seam_position</c>〔Lix `GCode/SeamPlacer.cpp`〕：nearest 在 P7 输出墙环时按当时的位置选（原版写出时 `place_seam(last_pos)`），其余照原版放置。</summary>
    private static SeamMode SeamOf(ConfigView view, RegionDescriptor d)
    {
        string v = Ok(view.GetEnum(SeamPosition), d, SeamPosition);
        return v switch
        {
            "aligned" => SeamMode.Aligned,
            "aligned_back" => SeamMode.AlignedBack,
            "back" => SeamMode.Back,
            "random" => SeamMode.Random,
            "nearest" => SeamMode.Nearest,
            _ => throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.SeamPosition, SeamPosition, v, SeamPosition + " = " + v + " is not supported (S-WAL-000 3.10)"),
        };
    }

    /// <summary>墙序与填充先后〔Lix `PerimeterGenerator.cpp`〕：<c>outer wall/inner wall</c>，或首层且 <c>brim_type</c> =
    /// <c>outer_only</c>、<c>brim_width</c> &gt; 0 时外墙先；否则 <c>inner-outer-inner wall</c> 只在首层以上生效，首层按内墙先。</summary>
    private static WallOrder OrderOf(ConfigView view, RegionDescriptor d, bool firstLayer)
    {
        string v = Ok(view.GetEnum(WallSequence), d, WallSequence);
        WallSequenceMode declared = v switch
        {
            "inner wall/outer wall" => WallSequenceMode.InnerOuter,
            "outer wall/inner wall" => WallSequenceMode.OuterInner,
            "inner-outer-inner wall" => WallSequenceMode.InnerOuterInner,
            _ => throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.WallSequence, WallSequence, v, WallSequence + " = " + v + " is not supported (S-WAL-000 3.10)"),
        };

        WallSequenceMode mode = declared;
        if (declared == WallSequenceMode.OuterInner || (firstLayer && OuterBrim(view, d)))
        {
            mode = WallSequenceMode.OuterInner;
        }
        else if (declared == WallSequenceMode.InnerOuterInner && firstLayer)
        {
            mode = WallSequenceMode.InnerOuter;
        }

        return new WallOrder(mode, TextBool(view, d, OrderKeys[0]));
    }

    /// <summary>首层外侧裙边：<c>brim_type</c> = <c>outer_only</c> 且 <c>brim_width</c> &gt; 0（缺键取原版缺省 auto_brim / 5 mm；读不出判不支持）。</summary>
    private static bool OuterBrim(ConfigView view, RegionDescriptor d)
    {
        ConfigRead<string> type = view.GetText(OrderKeys[1]);
        string t = type.Status == ReadStatus.Missing ? "auto_brim" : type.IsOk ? type.Value.Trim() : throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, OrderKeys[1], string.Empty, OrderKeys[1] + " is unreadable");
        if (!string.Equals(t, "outer_only", StringComparison.Ordinal))
        {
            return false;
        }

        return NonNegative(view, d, OrderKeys[2], 5, allowPercent: true) > 0; // 带 % 照原版按数读
    }

    /// <summary>首层外墙先打的 brim（变线宽墙用）〔OrcaSlicer 2.5.2 brim_puts_outer_walls_first：<c>brim_width</c> &gt; 0 且 <c>brim_type</c> 为
    /// outer_only、outer_and_inner 或 leading_edge_only〕；缺键取原版缺省 auto_brim / 5 mm。</summary>
    private static bool BrimPutsOuterWallsFirst(ConfigView view, RegionDescriptor d)
    {
        ConfigRead<string> type = view.GetText(OrderKeys[1]);
        string t = type.Status == ReadStatus.Missing ? "auto_brim" : type.IsOk ? type.Value.Trim() : throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, OrderKeys[1], string.Empty, OrderKeys[1] + " is unreadable");
        if (t is not ("outer_only" or "outer_and_inner" or "leading_edge_only"))
        {
            return false;
        }

        return NonNegative(view, d, OrderKeys[2], 5, allowPercent: true) > 0;
    }

    private static T Ok<T>(ConfigRead<T> r, RegionDescriptor d, string key)
    {
        if (!r.IsOk)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, r.Status.ToString(), "configuration read status " + r.Status.ToString() + " (S-CFG-001 3.6.11)");
        }

        return r.Value;
    }
}
