using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Infill;

/// <summary>
/// P6 的配置读取适配：声明与经 <see cref="ConfigView"/> 类型化 API 的读取都只在此处（不含 <c>filament_map</c>：物理头取 <see cref="RegionDescriptor.Tool"/>）。
/// 重叠量 o = r(p·w_ρ/100) 经 <see cref="ConfigView.GetPercentOfNm"/> 按各角色线宽求出（<see cref="Overlap"/> 一处）。
/// <c>infill_anchor</c> 的百分比乘的是线距 s_f 而不是线宽，在 <c>AnchorNm</c> 一处换算（<c>infill_anchor_max</c> 同）。
/// </summary>
public static class InfillConfig
{
    /// <summary>声明的键（全部 Typed）。</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        "sparse_infill_pattern", "internal_solid_infill_pattern", "top_surface_pattern", "bottom_surface_pattern",
        "sparse_infill_density", "sparse_infill_line_width", "internal_solid_infill_line_width", "top_surface_line_width",
        "initial_layer_line_width", "nozzle_diameter", "infill_wall_overlap", "top_bottom_infill_wall_overlap",
        "top_shell_layers", "bottom_shell_layers", "top_shell_thickness", "bottom_shell_thickness", "layer_height",
        "infill_direction", "solid_infill_direction", "resolution", "seam_gap", // seam_gap：窄区同心的环尾剪短
        "bridge_line_width", "bridge_angle", "wall_loops", "outer_wall_line_width", "inner_wall_line_width",
        "thick_bridges", "thick_internal_bridges",
        "internal_bridge_angle", "relative_bridge_angle",
        "fill_multiline", "gyroid_optimized",
        "bridge_density", "internal_bridge_density",
        "bridge_flow",
        "lightning_overhang_angle", "lightning_prune_angle", "lightning_straightening_angle", "line_width",
        "skin_infill_line_width", "skeleton_infill_line_width", // lockedzag 皮层 / 骨架线宽（只在稀疏图案为 lockedzag 时读）
    ];

    /// <summary>生产确认表有行时类型化、否则以文本声明的键。</summary>
    public static IReadOnlyList<string> TextKeys { get; } = ["infill_anchor", "infill_anchor_max"];

    public static IReadOnlyList<string> GapFillKeys { get; } = ["gap_fill_target", "filter_out_gap_fill"];

    /// <summary>窄内部实心拆分（0 / 1，缺省 1）。</summary>
    public const string DetectNarrowKey = "detect_narrow_internal_solid_infill";

    /// <summary>平面路径图案的中心（缺省 each_surface）。</summary>
    public const string CenterOfSurfaceKey = "center_of_surface_pattern";

    /// <summary>小稀疏转实心阈值（mm²，缺省 15）。</summary>
    public const string MinSparseAreaKey = "minimum_sparse_infill_area";

    /// <summary>额外实心层（层号模式，缺省空串）。</summary>
    public const string ExtraSolidKey = "extra_solid_infills";

    /// <summary>顶 / 底面密度与固定方向（缺省 100% / −1）。</summary>
    public static IReadOnlyList<string> SurfaceKeys { get; } = ["top_surface_density", "bottom_surface_density", "top_layer_direction", "bottom_layer_direction"];

    /// <summary>象脚层实心密度（缺省 100%）。</summary>
    public const string ElefantDensityKey = "elefant_foot_layers_density";

    /// <summary>顶面扩展（缺省 0 / 0 / inward_and_outward）与顶面单墙开关。</summary>
    public static IReadOnlyList<string> ExpansionKeys { get; } = ["top_surface_expansion", "top_surface_expansion_margin", "top_surface_expansion_direction", "only_one_wall_top"];

    /// <summary>保证竖直壳厚（缺省 ensure_all）。</summary>
    public const string VerticalShellKey = "ensure_vertical_shell_thickness";

    /// <summary>额外桥接层（缺省 disabled）。</summary>
    public const string ExtraBridgeKey = "enable_extra_bridge_layer";

    public const string InterfaceShellsKey = "interface_shells";

    /// <summary>内部桥候选过滤（缺省 disabled）。物体类键，按区域视图读。</summary>
    public const string InternalBridgeFilterKey = "dont_filter_internal_bridges";

    /// <summary>分离填充（0 / 1，缺省 0）。区域类键。</summary>
    public const string SeparatedInfillsKey = "separated_infills";
    /// <summary>流量校准的顶面特殊顺序（0 / 1，缺省 0）。物体类键，按区域视图读。</summary>
    public const string CalibTopSpecialOrderKey = "calib_flowrate_topinfill_special_order";

    /// <summary>多层合并稀疏填充（缺省 0 / 100%）。</summary>
    public static IReadOnlyList<string> CombineKeys { get; } = ["infill_combination", "infill_combination_max_layer_height"];

    /// <summary>
    /// 熨烫（文本读取，缺键取原版缺省〔Lix `PrintConfig.cpp`〕）：类型、图案、流量、线距、内缩、速度、角度、固定角，
    /// 及四个按耗材覆盖键（nil 为不覆盖），另声明旧键 <c>ironing_direction</c>。缺键的约定：工艺键取原版缺省，
    /// 覆盖键与旧键为 (absent)；旧键在读入层已改名为 <c>ironing_angle</c>〔Lix `PrintConfig.cpp`〕，本阶段只见新键。
    /// </summary>
    public static IReadOnlyList<string> IroningKeys { get; } =
    [
        "ironing_type", "ironing_pattern", "ironing_flow", "ironing_spacing", "ironing_inset", "ironing_speed", "ironing_angle", "ironing_angle_fixed",
        "filament_ironing_flow", "filament_ironing_spacing", "filament_ironing_inset", "filament_ironing_speed", "ironing_direction",
    ];

    /// <summary>
    /// 底面完全支撑的判定键（文本读取，缺键取原版缺省）
    /// 〔Lix 3bd21e04 `PrintObject.cpp`；`Print.hpp` has_support〕。
    /// </summary>
    public static IReadOnlyList<string> FullySupportedKeys { get; } =
    [
        "enable_support", "enforce_support_layers", "support_top_z_distance", "support_type", "bridge_no_support", "support_interface_top_layers",
        "max_bridge_length", "support_critical_regions_only",
    ];

    /// <summary>之字族附加键：只在稀疏图案为 zigzag / crosszag / lockedzag 时读。</summary>
    public static IReadOnlyList<string> ZagKeys { get; } =
        ["symmetric_infill_y_axis", "infill_shift_step", "skin_infill_depth", "infill_lock_depth", "skin_infill_density", "skeleton_infill_density"];

    /// <summary>侧向图案附加键（缺省 −45 / 45 / 60）：只在稀疏图案为 lateral-lattice / lateral-honeycomb 时读。</summary>
    public static IReadOnlyList<string> LateralKeys { get; } = ["lateral_lattice_angle_1", "lateral_lattice_angle_2", "infill_overhang_angle"];

    /// <summary>稀疏圆角系数（百分数 0～100，缺省 0%）：只在稀疏图案可圆角时读。</summary>
    public const string SmoothFactorKey = "sparse_infill_smooth_factor";

    /// <summary>顶 / 底面填充顺序（default / outward / inward，缺键或其余写法取 default）。区域类键，按区域视图读。</summary>
    public static IReadOnlyList<string> FillOrderKeys { get; } = ["top_surface_fill_order", "bottom_surface_fill_order"];

    /// <summary>稀疏 / 实心逐层角度模板（原文不去空白，缺键为空串）。区域类键，按区域视图读。</summary>
    public static IReadOnlyList<string> RotateTemplateKeys { get; } = ["sparse_infill_rotate_template", "solid_infill_rotate_template"];

    /// <summary>按模型对齐填充方向（0 / 1，缺省 0）。区域类键，按区域视图读。</summary>
    public const string AlignKey = "align_infill_direction_to_model";

    /// <summary>对生产确认表构造的声明。</summary>
    public static ConfigReadDeclaration Declaration { get; } = CreateDeclaration(ConfirmedDimensions.Production);

    public static ConfigReadDeclaration CreateDeclaration(ConfirmedDimensions dimensions)
    {
        var keys = new List<(string, ConfigAccess)>();
        foreach (string k in Keys)
        {
            keys.Add((k, ConfigAccess.Typed));
        }

        foreach (string k in TextKeys)
        {
            keys.Add((k, dimensions.TryGet(k, out _) ? ConfigAccess.Typed : ConfigAccess.Text));
        }

        foreach (string k in GapFillKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        keys.Add((DetectNarrowKey, ConfigAccess.Text));
        keys.Add(("spiral_mode", ConfigAccess.Text)); // 螺旋花瓶表面分类
        keys.Add((InterfaceShellsKey, ConfigAccess.Text)); // 界面壳按区域判顶底壳
        keys.Add(("enable_arc_fitting", ConfigAccess.Text)); // 出线后的拟合并简化
        keys.Add(("zaa_enabled", ConfigAccess.Typed)); // Z 抗锯齿不交替填充方向；与 P3 同按布尔读
        keys.Add(("zaa_dont_alternate_fill_direction", ConfigAccess.Text));
        keys.Add(("zaa_min_z", ConfigAccess.Typed)); // Z 轮廓，P7 经本视图读
        keys.Add(("zaa_minimize_perimeter_height", ConfigAccess.Typed));
        keys.Add((CenterOfSurfaceKey, ConfigAccess.Text));
        keys.Add((MinSparseAreaKey, ConfigAccess.Text));
        keys.Add((ExtraSolidKey, ConfigAccess.Text));
        keys.Add((VerticalShellKey, ConfigAccess.Text));
        keys.Add((ExtraBridgeKey, ConfigAccess.Text));
        keys.Add((InternalBridgeFilterKey, ConfigAccess.Text));
        keys.Add((ElefantDensityKey, ConfigAccess.Text)); // 象脚层实心密度及其层数、筏层数（原版层号含筏层）
        keys.Add(("elefant_foot_compensation_layers", ConfigAccess.Typed));
        keys.Add(("raft_layers", ConfigAccess.Typed));
        keys.Add((SeparatedInfillsKey, ConfigAccess.Text));
        keys.Add((CalibTopSpecialOrderKey, ConfigAccess.Text));
        keys.Add((TopInfillReorder.Key, ConfigAccess.Text)); // 顶面填充线重排（我方宿主开关）
        foreach (string k in SurfaceKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in ExpansionKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in CombineKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in IroningKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in FullySupportedKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in ZagKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in LateralKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        keys.Add((SmoothFactorKey, ConfigAccess.Text));
        foreach (string k in FillOrderKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        foreach (string k in RotateTemplateKeys)
        {
            keys.Add((k, ConfigAccess.Text));
        }

        keys.Add((AlignKey, ConfigAccess.Text));

        return ConfigReadDeclaration.Create("P6 填充", keys, [TaskInput.RunMode], dimensions);
    }

    /// <summary>按区域描述（物理头、层）读出 <see cref="InfillParameters"/>。<paramref name="layers"/> 为 null 只供直接构造的测试，按物体层高折算。</summary>
    public static InfillParameters Read(ConfigView view, RegionDescriptor descriptor, int groupLayerCount, long firstLayerThicknessNm, LayerSet? layers = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(descriptor);
        return Read(view, descriptor, descriptor.Roles?.Tools ?? Slicing.RoleTools.Uniform(descriptor.Tool), groupLayerCount, firstLayerThicknessNm, layers);
    }

    /// <summary>
    /// 同上，各角色按 <paramref name="tools"/> 中该用途的头取线宽列与喷嘴〔Lix LayerRegion.cpp；Fill.cpp〕：底面与外部桥按底面头（底面取内部实心线宽列），内部桥按内部实心头，重叠量按墙头与内部实心头。
    /// 熨烫的耗材覆盖与分组身份按顶面逻辑耗材 <paramref name="topFilament"/>（原版 <c>top_surface_filament_id</c>）；null 取 <paramref name="descriptor"/> 的顶面用途耗材。
    /// </summary>
    public static InfillParameters Read(
        ConfigView view, RegionDescriptor descriptor, Slicing.RoleTools tools, int groupLayerCount, long firstLayerThicknessNm, LayerSet? layers = null, FilamentId? topFilament = null) =>
        Read(view, descriptor, tools, groupLayerCount, firstLayerThicknessNm, layers, topFilament, angles: null);

    /// <summary>同上，<paramref name="angles"/> 为本实例的角度模板表与本层层号；null 时现求（只供直接构造的测试与支撑借用，生产由 P6 给出）。</summary>
    internal static InfillParameters Read(
        ConfigView view, RegionDescriptor descriptor, Slicing.RoleTools tools, int groupLayerCount, long firstLayerThicknessNm, LayerSet? layers, FilamentId? topFilament, FillAngleContext? angles)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(descriptor);
        int head = tools.Sparse.Value;
        int solidHead = tools.Solid.Value;
        int topHead = tools.Top.Value;
        int bottomHead = tools.Bottom.Value;
        int outerHead = tools.OuterWall.Value;
        int innerHead = tools.InnerWall.Value;
        int k = descriptor.Layer.Index;
        long h = descriptor.Layer.ThicknessNm;
        bool first = k == 0 && descriptor.Layer.BottomNm == 0; // 打印首层（原版 layer id 0；有筏时物体首层不是）
        // 线宽按原版区域流量解析〔Lix LayerRegion.cpp〕：首层线宽值 > 0 才覆盖首层，角色键 0 → line_width → 自动。
        long Region(LineWidthRole role, int at, bool firstLayer) => Ok(LineWidthResolver.RegionNm(view, role, at, firstLayer), LineWidthResolver.KeyOf(role));
        long sparseW = Region(LineWidthRole.Infill, head, first);
        long SolidAt(int at) => Region(LineWidthRole.SolidInfill, at, first);
        long solidW = SolidAt(solidHead);
        long bottomW = bottomHead == solidHead ? solidW : SolidAt(bottomHead);
        long topW = Region(LineWidthRole.TopSolidInfill, topHead, first);
        long NozzleAt(int at) => Ok(view.GetLengthNm("nozzle_diameter", at), "nozzle_diameter");
        long nozzle = NozzleAt(head);
        long layerH = groupLayerCount <= 1 ? firstLayerThicknessNm : Ok(view.GetLengthNm("layer_height"), "layer_height");
        int topLayers = Ok(view.GetInt("top_shell_layers"), "top_shell_layers");
        int bottomLayers = Ok(view.GetInt("bottom_shell_layers"), "bottom_shell_layers");
        long topT = Ok(view.GetLengthNm("top_shell_thickness"), "top_shell_thickness");
        long bottomT = Ok(view.GetLengthNm("bottom_shell_thickness"), "bottom_shell_thickness");
        long objectH = Ok(view.GetLengthNm("layer_height"), "layer_height");
        int topShells = layers is not null ? InfillSpacing.ShellCountByZ(topLayers, topT, layers, k, top: true) : InfillSpacing.ShellCount(topLayers, topT, layerH);
        int bottomShells = layers is not null ? InfillSpacing.ShellCountByZ(bottomLayers, bottomT, layers, k, top: false) : InfillSpacing.ShellCount(bottomLayers, bottomT, layerH);
        long sparseKeyW = first ? Region(LineWidthRole.Infill, head, false) : sparseW;

        // 稀疏线距与锚固百分比的基数按物体层高与常规稀疏线宽〔Lix Fill.cpp〕，不随本层层厚（首层、合层的粗层）。
        long sparseFlowSpacing = InfillSpacing.LineSpacingNm(sparseKeyW, objectH);

        // 桥流量〔Lix LayerRegion.cpp bridging_flow〕：b = bridge_line_width（0 为未设）；
        // 厚桥线径 d_b = (b > 0 ? b : 喷嘴直径)·√r（r = bridge_flow）；非厚桥线宽 = b > 0 ? b : 内部实心线宽（普通流量的角色为内部实心），
        // 截面按 r 换算（BridgeFlow.FlatNm）。内部桥按内部实心头、外部桥按底面头（原版外部桥由底面耗材打印）。
        bool thickExternal = Ok(view.GetBool("thick_bridges"), "thick_bridges");
        bool thickInternal = Ok(view.GetBool("thick_internal_bridges"), "thick_internal_bridges");
        double bridgeFlow = PositiveRatio(view, "bridge_flow"); // 原版判 ≤ 0 为无效值〔Lix PrintConfig.cpp〕
        long bridgeKeyW = Ok(view.GetLengthOrPercentNm("bridge_line_width", solidHead), "bridge_line_width");
        long thickW = Paths.BridgeFlow.ThickDiameterNm(bridgeKeyW > 0 ? bridgeKeyW : NozzleAt(solidHead), bridgeFlow);
        // 非厚桥截面变小的常规一支，原版线距随新线宽重求（with_width〔Lix Flow.hpp〕）：直接以新线宽排线；其余两支保持线距，出线时换截面（Assemble）。
        // 是否已换算按基准线宽一次判定，出线时只对未换算的一支再换（不可按换算后的线宽重判，否则重复缩小）。
        (long W, double OutRatio) Flat(long w) => Paths.BridgeFlow.FlatNm(w, h, bridgeFlow) is { Respaced: true } f ? (f.WidthNm, 1) : (w, bridgeFlow);
        (long flatW, double flatRatio) = Flat(bridgeKeyW > 0 ? bridgeKeyW : solidW);
        long internalBridgeW = thickInternal ? thickW : flatW;
        long bottomBridgeKeyW = bottomHead == solidHead ? bridgeKeyW : Ok(view.GetLengthOrPercentNm("bridge_line_width", bottomHead), "bridge_line_width");
        long externalThickW = bottomHead == solidHead ? thickW : Paths.BridgeFlow.ThickDiameterNm(bottomBridgeKeyW > 0 ? bottomBridgeKeyW : NozzleAt(bottomHead), bridgeFlow);
        (long externalFlatW, double externalFlatRatio) = Flat(bottomBridgeKeyW > 0 ? bottomBridgeKeyW : bottomW);

        // 重叠量〔Lix PerimeterGenerator.cpp〕：o = p × (i₀ + s_sol/2)，同层各角色共用；
        // 第 0 层与本物体最高层（没有上层）取 top_bottom_infill_wall_overlap，其余层取 infill_wall_overlap。
        long outerWallW = Region(LineWidthRole.ExternalPerimeter, outerHead, first);
        long innerWallW = Region(LineWidthRole.Perimeter, innerHead, first);
        string overlapKey = first || k == groupLayerCount - 1 ? "top_bottom_infill_wall_overlap" : "infill_wall_overlap";
        // 只合墙段内墙按段高生成，填充区的重叠量随之按段高（PerimeterGenerator 的 solid_infill_flow 与墙流量同取段高〔Lix 3bd21e04 `LayerRegion.cpp`〕）。
        long wallH = descriptor.WallRun?.HeightNm ?? h;
        long halfSolid = InfillSpacing.HalfSpacingNm(solidW, wallH);

        // 逐层角度模板〔OrcaSlicer 2.5.2 `Fill/Fill.cpp`〕：模板非空时本层角取模板值且不逐层交替，空时取 infill_direction / solid_infill_direction。
        string sparseTemplate = ReadTemplate(view, RotateTemplateKeys[0]);
        string solidTemplate = ReadTemplate(view, RotateTemplateKeys[1]);
        double sparseDeg = TemplateAngle(view, RotateTemplateKeys[0], sparseTemplate, Angle(view, "infill_direction"), angles, layers, descriptor, objectH, out Func<PipelineFailureException>? sparseFailure);
        double solidDeg = TemplateAngle(view, RotateTemplateKeys[1], solidTemplate, Angle(view, "solid_infill_direction"), angles, layers, descriptor, objectH, out Func<PipelineFailureException>? solidFailure);

        // 按模型对齐〔OrcaSlicer 2.5.2 `Fill/Fill.cpp`〕：填充角加实例旋转（float atan2）；熨烫、桥的固定角另按 double atan2 加（AlignOffsetDegExact）。
        bool align = ReadBool(view, AlignKey, false);
        double alignDeg = align && angles is { } ac ? (double)ac.ModelRotationRadF * 180.0 / Math.PI : 0;
        double alignDegExact = align && angles is { } ae ? ae.ModelRotationRad * 180.0 / Math.PI : 0;
        sparseDeg += alignDeg;
        solidDeg += alignDeg;
        InfillParameters result = new InfillParameters(
            h,
            k,
            sparseW,
            solidW,
            topW,
            internalBridgeW,
            Overlap(view, overlapKey, halfSolid + InfillSpacing.HalfSpacingNm(outerWallW, wallH)),
            Overlap(view, overlapKey, halfSolid + InfillSpacing.HalfSpacingNm(innerWallW, wallH)),
            Ok(view.GetNumber("sparse_infill_density"), "sparse_infill_density").Value,
            Pattern(view, "sparse_infill_pattern"),
            Pattern(view, "internal_solid_infill_pattern"),
            Pattern(view, "top_surface_pattern"),
            Pattern(view, "bottom_surface_pattern"),
            sparseDeg,
            solidDeg,
            AnchorNm(view, "infill_anchor_max", head, sparseKeyW, objectH),
            AnchorNm(view, "infill_anchor", head, sparseKeyW, objectH),
            Ok(view.GetLengthNm("resolution"), "resolution"),
            topShells,
            bottomShells,
            view.RunMode)
        {
            SparseFlowSpacingNm = sparseFlowSpacing,
            SparseFlowSpacingMm = InfillParameters.LixSpacingMm(sparseKeyW, objectH),
            ExternalBridgeWidthNm = thickExternal ? externalThickW : externalFlatW,
            ThickBridges = thickExternal,
            ThickInternalBridges = thickInternal,
            ThickBridgeWidthNm = thickW,
            BottomWidthNm = bottomW,
            MinNozzleNm = MinNozzle(view, NozzleAt(solidHead)),
            LoopClippingNm = Ok(view.GetLengthOrPercentNm("seam_gap", solidHead), "seam_gap"),
            TopLoopClippingNm = Ok(view.GetLengthOrPercentNm("seam_gap", topHead), "seam_gap"),
            BottomLoopClippingNm = Ok(view.GetLengthOrPercentNm("seam_gap", bottomHead), "seam_gap"),
            SparseLoopClippingNm = Ok(view.GetLengthOrPercentNm("seam_gap", head), "seam_gap"),
            SparseOpening = tools.Sparse != tools.OuterWall && tools.Sparse != tools.InnerWall,
            LayerTopNm = descriptor.Layer.TopNm,
            WallLayerHeightNm = descriptor.WallRun?.HeightNm ?? 0,
            FineLayerHeightNm = descriptor.FineHeightNm ?? 0,
            BridgeAngleDeg = Ok(view.GetNumber("bridge_angle"), "bridge_angle").Value,
            InternalBridgeAngleDeg = Ok(view.GetNumber("internal_bridge_angle"), "internal_bridge_angle").Value,
            RelativeBridgeAngle = Ok(view.GetBool("relative_bridge_angle"), "relative_bridge_angle"),
            BridgeDensityPercent = Density(view, "bridge_density"),
            BridgeFlowRatio = bridgeFlow,
            InternalBridgeFlatRatio = thickInternal ? 1 : flatRatio,
            ExternalBridgeFlatRatio = externalFlatRatio,
            InternalBridgeDensityPercent = Density(view, "internal_bridge_density"),
            WallLoops = Ok(view.GetInt("wall_loops"), "wall_loops"),
            OuterWallWidthNm = outerWallW,
            TopShellLayers = topLayers,
            TopFillOverlapNm = first || k == groupLayerCount - 1 ? 0 : Overlap(view, "top_bottom_infill_wall_overlap", halfSolid + InfillSpacing.HalfSpacingNm(innerWallW, wallH)),
            BottomShellLayers = bottomLayers,
            Spiral = view.GetText("spiral_mode") is { IsOk: true } sm && sm.Value.Trim() is "1" or "true",
            InterfaceShells = ReadBool(view, InterfaceShellsKey, false),
            DontAlternateFill = view.GetBool("zaa_enabled") is { IsOk: true, Value: true } // 与 P3 同读法：缺键按关
                && view.GetText("zaa_dont_alternate_fill_direction") is { IsOk: true } zd && zd.Value.Trim() is "1" or "true",
            ArcFitting = view.GetText("enable_arc_fitting") is { IsOk: true } af && af.Value.Trim() is "1" or "true"
                && !(view.GetText("spiral_mode") is { IsOk: true } sm2 && sm2.Value.Trim() is "1" or "true"),
            TopShellThicknessNm = topT,
            BottomShellThicknessNm = bottomT,
            InnerWallWidthNm = innerWallW,
            Multiline = ReadMultiline(view, Pattern(view, "sparse_infill_pattern")),
            GyroidOptimized = Ok(view.GetBool("gyroid_optimized"), "gyroid_optimized"),
            GapFillTarget = ReadGapFillTarget(view),
            DetectNarrowSolid = ReadDetectNarrow(view),
            SurfaceCenter = ReadCenterOfSurface(view),
            GapFilterNm = ReadGapFilterMm(view) * 1_000_000,
            MinSparseAreaTwiceNm2 = ReadMinSparseArea(view),
            ExtraSolidPattern = ReadExtraSolid(view),
            TopDensityPercent = ReadSurfaceNumber(view, SurfaceKeys[0], 100, 0, 100),
            BottomDensityPercent = ReadSurfaceNumber(view, SurfaceKeys[1], 100, 10, 100), // 原版下限 10%
            SolidDensity = ElefantSolidDensity(view, k),
            TopLayerDirectionDeg = ReadDirection(view, SurfaceKeys[2]),
            BottomLayerDirectionDeg = ReadDirection(view, SurfaceKeys[3]),
            TopExpansionNm = ReadLengthMm(view, ExpansionKeys[0], decimal.MaxValue),
            TopExpansionMarginNm = ReadLengthMm(view, ExpansionKeys[1], 10m), // 原版元数据上限 10 mm
            TopExpansionDirection = ReadExpansionDirection(view),
            OnlyOneWallTop = ReadOnlyOneWallTop(view),
            VerticalShell = ReadVerticalShell(view),
            ExtraBridgeLayer = ReadExtraBridge(view),
            InternalBridgeFilter = ReadInternalBridgeFilter(view),
            SeparatedInfills = ReadBool(view, SeparatedInfillsKey, false),
            CalibTopSpecialOrder = ReadBool01(view, CalibTopSpecialOrderKey),
            TopFillOrder = ReadFillOrder(view, FillOrderKeys[0]),
            BottomFillOrder = ReadFillOrder(view, FillOrderKeys[1]),
            TopInfillReorder = ReadBool01(view, TopInfillReorder.Key),
            CombineInfill = ReadBool01(view, CombineKeys[0]),
            CombineMaxHeightNm = ReadCombineCap(view, nozzle),
            Ironing = ReadIroning(view, (topFilament ?? descriptor.FilamentOf(Slicing.FilamentRole.Top)).Value, NozzleAt(topHead), objectH),
            BottomFullySupported = ReadBottomFullySupported(view),
            Zag = ReadZag(view, Pattern(view, "sparse_infill_pattern"), head, nozzle),
            Lateral = ReadLateral(view, Pattern(view, "sparse_infill_pattern")),
            SparseFixedAngle = sparseTemplate.Length > 0,
            SolidFixedAngle = solidTemplate.Length > 0,
            SparseAngleFailure = sparseFailure,
            SolidAngleFailure = solidFailure,
            AlignOffsetDeg = alignDeg,
            AlignOffsetDegExact = alignDegExact,
        };
        result = result with { SmoothFactor = ReadSmoothFactor(view, result.Sparse, result.Multiline) };

        return result;
    }

    /// <summary>
    /// 之字族附加键〔Lix `Fill/Fill.cpp`〕：zigzag 只读 <c>symmetric_infill_y_axis</c>；crosszag 另读 <c>infill_shift_step</c>；lockedzag 再读皮层 /
    /// 锁定深度（原版 scale_ 后存 float）、皮层 / 骨架密度与线宽。
    /// 线宽照原版 Flow::new_from_config_width：0（非百分数）取 1.125 × 稀疏头喷嘴直径，百分数按该喷嘴换算。数值范围照原版元数据，范围外判不支持。
    /// </summary>
    private static ZagSettings ReadZag(ConfigView view, InfillPattern sparse, int head, long nozzleNm)
    {
        if (sparse is not (InfillPattern.ZigZag or InfillPattern.CrossZag or InfillPattern.LockedZag))
        {
            return default;
        }

        bool symmetric = ReadBool(view, ZagKeys[0], false);
        if (sparse == InfillPattern.ZigZag)
        {
            return new ZagSettings(symmetric, 0, 0, 0, 0, 0, 0, 0);
        }

        double step = ReadSurfaceNumber(view, ZagKeys[1], 0.4, 0, 10);
        if (sparse == InfillPattern.CrossZag)
        {
            return new ZagSettings(symmetric, step, 0, 0, 0, 0, 0, 0);
        }

        // 原版 params.skin_infill_depth / infill_lock_depth = scale_(值)，存 float〔Lix Fill.cpp〕。
        static long Depth(double mm) => (long)Math.Floor((double)(float)(mm / 0.000001) + 0.5);
        long ZagWidth(string key)
        {
            long w = Ok(view.GetLengthOrPercentNm(key, head), key);
            return w > 0 ? w : (long)Math.Floor(((double)(1.125f * (float)(nozzleNm / 1e6)) * 1e6) + 0.5);
        }

        return new ZagSettings(
            symmetric,
            step,
            Depth(ReadSurfaceNumber(view, ZagKeys[2], 2, 0, 100)),
            Depth(ReadSurfaceNumber(view, ZagKeys[3], 1, 0, 100)),
            ReadSurfaceNumber(view, ZagKeys[4], 25, 0, 100),
            ReadSurfaceNumber(view, ZagKeys[5], 25, 0, 100),
            ZagWidth("skin_infill_line_width"),
            ZagWidth("skeleton_infill_line_width"));
    }

    /// <summary>
    /// 原版 is_smoothable_infill_pattern〔Lix 3bd21e04
    /// `PrintConfig.hpp`〕：hilbertcurve、octagramspiral、lightning、honeycomb、3dhoneycomb、concentric、crosshatch 恒可圆角；
    /// grid、triangles、tri-hexagon、cubic 只在多线时可圆角。
    /// </summary>
    internal static bool IsSmoothable(InfillPattern pattern, int multiline) => pattern switch
    {
        InfillPattern.HilbertCurve or InfillPattern.OctagramSpiral or InfillPattern.Lightning or InfillPattern.Honeycomb or InfillPattern.Honeycomb3D
            or InfillPattern.Concentric or InfillPattern.CrossHatch => true,
        InfillPattern.Grid or InfillPattern.Triangles or InfillPattern.Stars or InfillPattern.Cubic => multiline > 1,
        _ => false,
    };

    /// <summary>填充分组签名中的圆角系数（原版 SurfaceFillParams::smooth_factor）：同 <see cref="ReadSmoothFactor"/> 的生效值，图案不可圆角时为 0。读不出时返回 null。</summary>
    internal static string? SmoothSignature(ConfigView view)
    {
        try
        {
            int n = view.GetInt("fill_multiline") is { IsOk: true } m ? m.Value : 1;
            return BitConverter.DoubleToInt64Bits(ReadSmoothFactor(view, Pattern(view, "sparse_infill_pattern"), n)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>稀疏圆角系数〔Lix 3bd21e04 `Fill/Fill.cpp`〕：稀疏图案可圆角时 params.smooth_factor = 0.01 × <c>sparse_infill_smooth_factor</c>，否则为
    /// 0（此时不读键）。范围 0～100%，越出判不支持。</summary>
    private static double ReadSmoothFactor(ConfigView view, InfillPattern sparse, int multiline) =>
        IsSmoothable(sparse, multiline) ? 0.01 * ReadSurfaceNumber(view, SmoothFactorKey, 0, 0, 100) : 0;

    /// <summary>侧向图案附加键〔Lix `Fill/Fill.cpp`〕：两个格栅角存 float 后以 double 用，悬垂角存 float。范围照原版元数据，范围外判不支持。</summary>
    private static LateralSettings ReadLateral(ConfigView view, InfillPattern sparse)
    {
        if (sparse is not (InfillPattern.LateralLattice or InfillPattern.LateralHoneycomb))
        {
            return new LateralSettings(-45, 45, 60);
        }

        return new LateralSettings(
            (float)ReadSurfaceNumber(view, LateralKeys[0], -45, -75, 75),
            (float)ReadSurfaceNumber(view, LateralKeys[1], 45, -75, 75),
            (float)ReadSurfaceNumber(view, LateralKeys[2], 60, 15, 75));
    }

    /// <summary>
    /// 熨烫参数〔Lix `Fill/Fill.cpp` `make_ironing`〕：耗材 = 顶面逻辑耗材（喷嘴按其头），线距、内缩、流量、速度先取该耗材的 <c>filament_ironing_*</c>（非 nil），否则取工艺键；角度读入时负值按 0（原版读配置时的替换）。
    /// </summary>
    private static IroningSettings ReadIroning(ConfigView view, int filament, long nozzleNm, long objectLayerNm)
    {
        IroningType type = ReadText(view, "ironing_type", "no ironing") switch
        {
            "no ironing" => IroningType.None,
            "top" => IroningType.Top,
            "topmost" => IroningType.Topmost,
            "solid" => IroningType.Solid,
            string v => throw Unsupported("INFILL_OPTION", "ironing_type", v),
        };
        if (type == IroningType.None)
        {
            return default;
        }

        bool concentric = ReadText(view, "ironing_pattern", "rectilinear") switch
        {
            "rectilinear" or "zig-zag" => false, // zig-zag 为旧名〔Lix `PrintConfig.cpp`〕
            "concentric" => true, // 同心熨烫〔Lix Fill.cpp：按 ironing_pattern 换 FillConcentric〕
            string v => throw Unsupported("INFILL_OPTION", "ironing_pattern", v),
        };
        double angle = IroningNumber(view, "ironing_angle", 0);
        return new IroningSettings(
            type,
            concentric,
            MmToNm(FilamentOverride(view, "filament_ironing_spacing", filament) ?? IroningNumber(view, "ironing_spacing", 0.1), "ironing_spacing"),
            MmToNm(FilamentOverride(view, "filament_ironing_inset", filament) ?? IroningNumber(view, "ironing_inset", 0), "ironing_inset"),
            FilamentOverride(view, "filament_ironing_flow", filament) ?? IroningNumber(view, "ironing_flow", 10),
            FilamentOverride(view, "filament_ironing_speed", filament) ?? IroningNumber(view, "ironing_speed", 20),
            angle < 0 ? 0 : angle,
            ReadBool(view, "ironing_angle_fixed", false),
            nozzleNm,
            filament,
            objectLayerNm);
    }

    private static string ReadText(ConfigView view, string key, string missing)
    {
        ConfigRead<string> t = view.GetText(key);
        return t.Status == ReadStatus.Missing ? missing : t.IsOk ? t.Value.Trim() : throw Unsupported("INFILL_CONFIG", key, t.Status.ToString());
    }

    /// <summary>
    /// 底面完全支撑〔Lix 3bd21e04 `PrintObject.cpp` bottom_is_fully_supported〕：开支撑（<c>enable_support</c> 或强制支撑层数 &gt; 0）、
    /// <c>support_top_z_distance</c> = 0 且为自动支撑；normal(auto) 另要 <c>bridge_no_support</c> = 0，tree(auto) 另要接触面层数 &gt; 0、
    /// <c>max_bridge_length</c> = 0 且 <c>support_critical_regions_only</c> = 0。缺键取原版缺省（判为否）。
    /// </summary>
    private static bool ReadBottomFullySupported(ConfigView view)
    {
        bool hasSupport = ReadBool(view, "enable_support", false) || IroningNumber(view, "enforce_support_layers", 0) > 0;
        string type = ReadText(view, "support_type", "normal(auto)");
        if (!hasSupport || IroningNumber(view, "support_top_z_distance", 0.2) != 0 || type is not ("normal(auto)" or "tree(auto)"))
        {
            return false;
        }

        return type == "normal(auto)"
            ? !ReadBool(view, "bridge_no_support", false)
            : IroningNumber(view, "support_interface_top_layers", 3) > 0 && IroningNumber(view, "max_bridge_length", 10) == 0
                && !ReadBool(view, "support_critical_regions_only", false);
    }

    /// <summary>熨烫数值键（有限数，百分数去掉 %）：缺键取 <paramref name="missing"/>，读不出判不支持；底面完全支撑的数值键同此读。</summary>
    private static double IroningNumber(ConfigView view, string key, double missing)
    {
        ConfigRead<string> t = view.GetText(key);
        return t.Status == ReadStatus.Missing ? missing : ParseIroning(key, t.IsOk ? t.Value.Trim() : string.Empty);
    }

    private static double ParseIroning(string key, string v)
    {
        string number = v.EndsWith('%') ? v[..^1].Trim() : v;
        return double.TryParse(number, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double x) && double.IsFinite(x)
            ? x
            : throw Unsupported("INFILL_CONFIG", key, v);
    }

    /// <summary>按耗材覆盖键（逗号分隔，第 <paramref name="filament"/> 个元素；只有一个元素时各耗材共用）：缺键、缺元素或 nil 为 null。</summary>
    private static double? FilamentOverride(ConfigView view, string key, int filament)
    {
        string v = ReadText(view, key, string.Empty);
        if (v.Length == 0)
        {
            return null;
        }

        string[] items = v.Split(',');
        string item = (items.Length == 1 ? items[0] : filament >= 0 && filament < items.Length ? items[filament] : "nil").Trim();
        return item is "nil" or "" ? null : ParseIroning(key, item);
    }

    private static long MmToNm(double mm, string key) =>
        mm >= 0 && mm < 1e6 ? (long)Math.Floor((mm * 1_000_000) + 0.5) : throw Unsupported("INFILL_CONFIG", key, "out of range");

    /// <summary>布尔键（文本 0 / 1）：缺键取 0。</summary>
    private static bool ReadBool01(ConfigView view, string key) => ReadBool(view, key, false);

    /// <summary>全机 nozzle_diameter 最小值（nm）；读不出时取 <paramref name="fallback"/>（同 WallConfig.ReadArachne）。</summary>
    private static long MinNozzle(ConfigView view, long fallback)
    {
        long min = long.MaxValue;
        for (int i = 0; i < Math.Max(1, view.HeadCount); i++)
        {
            ConfigRead<long> n = view.GetLengthNm("nozzle_diameter", i);
            if (n.IsOk && n.Value > 0)
            {
                min = Math.Min(min, n.Value);
            }
        }

        return min == long.MaxValue ? fallback : min;
    }

    /// <summary>
    /// 布尔键（文本 0 / 1）：缺键取 <paramref name="missing"/>。其余写法照原版读配置时的替换规则：不分大小写为 <c>enabled</c> / <c>on</c> 时真，
    /// 否则假〔Lix Config.cpp set_deserialize_raw → ConfigHelpers::enum_looks_like_true_value〕。<c>true</c> / <c>false</c> 沿用本项目原有读法。
    /// </summary>
    internal static bool ReadBool(ConfigView view, string key, bool missing)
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
            _ => v.Equals("enabled", StringComparison.OrdinalIgnoreCase) || v.Equals("on", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// 合并组高上限（nm）〔Lix `PrintObject.cpp`〕：本区域头的喷嘴直径 d（区域各用途同一头，按用途耗材由 P2 判定），
    /// <c>infill_combination_max_layer_height</c> 取绝对值（百分数按 d 换算）后 &gt; 0 时取 min(d, 该值)，否则（含负值，原版同）取 d。缺键取 100%；读不出判不支持。
    /// </summary>
    private static long ReadCombineCap(ConfigView view, long nozzleNm)
    {
        string key = CombineKeys[1];
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return nozzleNm;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        bool percent = v.EndsWith('%');
        string number = percent ? v[..^1].Trim() : v;
        if (!decimal.TryParse(number, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal x))
        {
            throw Unsupported("INFILL_CONFIG", key, v);
        }

        if (x <= 0)
        {
            return nozzleNm;
        }

        decimal capped = Math.Min(x, 1_000_000m); // 大于任何喷嘴直径，结果都取 d
        long abs = (long)decimal.Floor((percent ? nozzleNm * capped / 100m : capped * 1_000_000m) + 0.5m);
        return abs > 0 ? Math.Min(nozzleNm, abs) : nozzleNm;
    }

    /// <summary>
    /// 顶 / 底面密度（% 写法带不带 % 都按百分数）与固定方向（度）：有限数且在 [<paramref name="min"/>, <paramref name="max"/>] 内；缺键取
    /// <paramref name="missing"/>；其余判不支持。
    /// </summary>
    private static double ReadSurfaceNumber(ConfigView view, string key, double missing, double min, double max)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return missing;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return Pipeline.Stages.SupportRuleEval.TryNumber(v, out double x, out bool _) && double.IsFinite(x) && x >= min && x <= max
            ? x
            : throw Unsupported("INFILL_CONFIG", key, v);
    }

    /// <summary>
    /// 顶 / 底面固定方向（度，−1～360）。离坐标轴不到 0.06° 又不在轴上的角由 <see cref="FillDirection.Of"/> 收回到轴上（原版任意角度照转）。
    /// </summary>
    private static double ReadDirection(ConfigView view, string key) => ReadSurfaceNumber(view, key, -1, -1, 360);

    /// <summary>
    /// 物体层 <paramref name="objectLayer"/> 的内部实心密度〔Lix 3bd21e04 `Fill/Fill.cpp`，逐字照译〕：d = float(<c>elefant_foot_layers_density</c> /
    /// 100)（50～100%，越出判不支持）；
    /// d 与 1 相差不到 float(1e-4) 时恒为 1；否则 id = <c>raft_layers</c> + 物体层号（原版 <c>Layer::id()</c> 含筏层），N = <c>elefant_foot_compensation_layers</c>
    /// 按 size_t（无符号运算），0 &lt; id ≤ N 时取 1 − (1 − d)·(N − (id − 1)) / N（float），其余层为 1。
    /// </summary>
    private static float ElefantSolidDensity(ConfigView view, int objectLayer)
    {
        float d = (float)(1.0 * ReadSurfaceNumber(view, ElefantDensityKey, 100, 50, 100) / 100); // get_abs_value(1.0)
        if (Math.Abs((double)d - 1.0) < (double)(float)1e-4) // is_approx(elefant_density, 1.0f)
        {
            return 1f;
        }

        // 缺键取原版缺省（层数 1、无筏）；读不出已由 P2 判 ELEPHANT_FOOT_LAYERS / CONFIG_UNREADABLE。
        int n = view.GetInt("elefant_foot_compensation_layers") is { IsOk: true } nr ? nr.Value : 1;
        int raft = view.GetInt("raft_layers") is { IsOk: true } rr ? Math.Max(0, rr.Value) : 0;
        ulong elefantLayers = unchecked((ulong)(long)n); // size_t elefant_layers = …value
        ulong layerId = (ulong)raft + (ulong)Math.Max(0, objectLayer);
        if (layerId > 0 && layerId <= elefantLayers)
        {
            return 1.0f - ((1.0f - d) * (float)(elefantLayers - (layerId - 1)) / (float)elefantLayers);
        }

        return 1f;
    }

    private static string ReadExtraSolid(ConfigView view)
    {
        ConfigRead<string> t = view.GetText(ExtraSolidKey);
        return t.Status == ReadStatus.Missing ? string.Empty
            : t.IsOk ? t.Value : throw Unsupported("INFILL_CONFIG", ExtraSolidKey, t.Status.ToString());
    }

    /// <summary>
    /// <c>minimum_sparse_infill_area</c>（mm²）→ 2·A_min（nm²，向下取整；十进制精确换算）。有限十进制数；缺键取 15；负值按 0（原版"面积 &lt; A_min"永不成立，同 0）；读不出判不支持。
    /// 超过 10¹² mm² 的值按 10¹² mm² 计（大于任何打印面积）。
    /// </summary>
    private static Int128 ReadMinSparseArea(ConfigView view)
    {
        ConfigRead<string> t = view.GetText(MinSparseAreaKey);
        if (t.Status == ReadStatus.Missing)
        {
            return (Int128)15 * 2_000_000_000_000;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        if (!decimal.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal mm2))
        {
            throw Unsupported("INFILL_CONFIG", MinSparseAreaKey, v);
        }

        decimal capped = Math.Clamp(mm2, 0m, 1_000_000_000_000m);
        return (Int128)decimal.Floor(capped * 2_000_000_000_000m);
    }

    /// <summary><c>gap_fill_target</c>：everywhere / topbottom / nowhere；缺键与其余写法取原版缺省 nowhere。</summary>
    private static GapFillTarget ReadGapFillTarget(ConfigView view)
    {
        string key = GapFillKeys[0];
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return GapFillTarget.Nowhere;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return v switch
        {
            "everywhere" => GapFillTarget.Everywhere,
            "topbottom" => GapFillTarget.TopBottom,
            _ => GapFillTarget.Nowhere,
        };
    }

    /// <summary>
    /// 非负长度（文本，mm，coFloat）→ nm（十进制精确换算，四舍五入到 nm）；缺键取 0；超过 <paramref name="max"/> mm、负值或读不出判不支持。
    /// 超过 10⁶ mm 的值按 10⁶ mm 计（大于任何打印尺寸；扩张量在 <see cref="TopSurfaceExpansion"/> 中另按岛的大小截断）。
    /// </summary>
    private static long ReadLengthMm(ConfigView view, string key, decimal max)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return 0;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        if (!decimal.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal mm) || mm < 0 || mm > max)
        {
            throw Unsupported("INFILL_CONFIG", key, v);
        }

        return (long)decimal.Floor((Math.Min(mm, 1_000_000m) * 1_000_000m) + 0.5m); // 非负，向上半入
    }

    /// <summary><c>top_surface_expansion_direction</c>：inward_and_outward / inward / outward；缺键与其余写法取缺省 inward_and_outward。</summary>
    private static TopExpansionDirection ReadExpansionDirection(ConfigView view)
    {
        string key = ExpansionKeys[2];
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return TopExpansionDirection.InwardAndOutward;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return v switch
        {
            "inward_and_outward" => TopExpansionDirection.InwardAndOutward,
            "inward" => TopExpansionDirection.Inward,
            "outward" => TopExpansionDirection.Outward,
            _ => TopExpansionDirection.InwardAndOutward,
        };
    }

    /// <summary>
    /// <c>ensure_vertical_shell_thickness</c>：ensure_all / ensure_moderate / ensure_critical_only / none；旧写法 1 → ensure_all、0 → ensure_moderate；
    /// 缺键与其余写法取 ensure_all。
    /// </summary>
    private static VerticalShellMode ReadVerticalShell(ConfigView view)
    {
        ConfigRead<string> t = view.GetText(VerticalShellKey);
        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return v switch
        {
            "ensure_moderate" or "0" => VerticalShellMode.Moderate,
            "ensure_critical_only" => VerticalShellMode.CriticalOnly,
            "none" => VerticalShellMode.None,
            _ => VerticalShellMode.All,
        };
    }

    /// <summary><c>enable_extra_bridge_layer</c>：disabled / external_bridge_only / internal_bridge_only / apply_to_all；缺键与其余写法取 disabled。</summary>
    private static ExtraBridgeLayer ReadExtraBridge(ConfigView view)
    {
        ConfigRead<string> t = view.GetText(ExtraBridgeKey);
        return (t.IsOk ? t.Value.Trim() : string.Empty) switch
        {
            "external_bridge_only" => ExtraBridgeLayer.External,
            "internal_bridge_only" => ExtraBridgeLayer.Internal,
            "apply_to_all" => ExtraBridgeLayer.All,
            _ => ExtraBridgeLayer.None,
        };
    }

    /// <summary><c>dont_filter_internal_bridges</c>：disabled / limited / nofilter；缺键与其余写法取 disabled。</summary>
    private static InternalBridgeFilter ReadInternalBridgeFilter(ConfigView view)
    {
        ConfigRead<string> t = view.GetText(InternalBridgeFilterKey);
        return (t.IsOk ? t.Value.Trim() : string.Empty) switch
        {
            "limited" => InternalBridgeFilter.Limited,
            "nofilter" => InternalBridgeFilter.NoFilter,
            _ => InternalBridgeFilter.Disabled,
        };
    }

    private static bool ReadOnlyOneWallTop(ConfigView view) => ReadBool(view, ExpansionKeys[3], false);

    /// <summary>each_surface、each_model、each_assembly；缺键与其余写法取原版缺省 each_surface。</summary>
    private static CenterOfSurfacePattern ReadCenterOfSurface(ConfigView view)
    {
        ConfigRead<string> t = view.GetText(CenterOfSurfaceKey);
        if (t.Status == ReadStatus.Missing)
        {
            return CenterOfSurfacePattern.EachSurface;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return v switch
        {
            "each_model" => CenterOfSurfacePattern.EachModel,
            "each_assembly" => CenterOfSurfacePattern.EachAssembly,
            _ => CenterOfSurfacePattern.EachSurface,
        };
    }

    private static string ReadTemplate(ConfigView view, string key)
    {
        ConfigRead<string> t = view.GetText(key);
        return t.Status == ReadStatus.Missing ? string.Empty : t.IsOk ? t.Value : throw Unsupported("INFILL_CONFIG", key, t.Status.ToString());
    }

    /// <summary>
    /// 本层的模板角（度）：模板空时为 <paramref name="fixedDeg"/>；否则查本实例的模板表（<paramref name="angles"/>），没有时按 <paramref name="layers"/> 现求。
    /// 本层在原版出坏件或崩溃时不在此拒切，由 <paramref name="failure"/> 交给出线处：只有真正用到这套模板的用途才拒切。
    /// </summary>
    private static double TemplateAngle(
        ConfigView view, string key, string template, double fixedDeg, FillAngleContext? angles, LayerSet? layers, RegionDescriptor d, long objectLayerHeightNm, out Func<PipelineFailureException>? failure)
    {
        failure = null;
        if (template.Length == 0)
        {
            return fixedDeg;
        }

        RotationTemplate.Table table;
        int index;
        if (angles is { } a)
        {
            table = a.Source.Table(template, fixedDeg);
            index = a.LayerIndex;
        }
        else
        {
            int bottom = view.GetInt("bottom_shell_layers") is { IsOk: true } b ? b.Value : 0;
            int top = view.GetInt("top_shell_layers") is { IsOk: true } tt ? tt.Value : 0;
            RotationTemplate.ObjectLayers obj;
            if (layers is not null)
            {
                obj = FillAngleSource.FromLayerSet(layers, 0, objectLayerHeightNm / 1e6, bottom, top);
            }
            else
            {
                // 没有层集合：按本层厚度把本层以下补成等厚层。
                long h = d.Layer.ThicknessNm;
                long b0 = d.Layer.BottomNm - (d.Layer.Index * h);
                var tops = new long[d.Layer.Index + 1];
                for (int i = 0; i < tops.Length; i++)
                {
                    tops[i] = b0 + ((i + 1) * h);
                }

                obj = FillAngleSource.FromFineTops(tops, b0, 0, objectLayerHeightNm / 1e6, bottom, top);
            }

            table = RotationTemplate.Evaluate(template, fixedDeg, obj);
            index = d.Layer.Index;
        }

        index = Math.Clamp(index, 0, table.Degrees.Length - 1);
        if (table.FailureAt(index) is (string error, string token))
        {
            // 本层不可用：先记下，用到这套模板出线时才判（原版只在生成对应用途时求值）；角度先取固定角占位（分组键用）。
            failure = () => TemplateRefused(key, error, token);
            return fixedDeg;
        }

        return table.Degrees[index];
    }

    /// <summary>模板在原版出坏件或崩溃时的拒切，提示写明键、记号与原因。</summary>
    private static PipelineFailureException TemplateRefused(string key, string error, string token)
    {
        SupportReason reason = error == RotationTemplate.ErrorLayers
            ? SupportReason.Of("runtime", "INFILL_CONFIG", token, "INFILL_CONFIG.rotate_template_layers", ("setting", key))
            : SupportReason.Of("runtime", "INFILL_CONFIG", token, "INFILL_CONFIG.rotate_template_angle", ("setting", key));
        return PipelineFailureException.Unsupported("E-SUP-RUNTIME", reason);
    }

    /// <summary>填充顺序键：取值名精确匹配，其余（含缺键）取 default。</summary>
    private static SurfaceFillOrder ReadFillOrder(ConfigView view, string key)
    {
        ConfigRead<string> t = view.GetText(key);
        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return v switch
        {
            "outward" => SurfaceFillOrder.Outward,
            "inward" => SurfaceFillOrder.Inward,
            _ => SurfaceFillOrder.Default,
        };
    }

    private static bool ReadDetectNarrow(ConfigView view) => ReadBool(view, DetectNarrowKey, true);

    /// <summary><c>filter_out_gap_fill</c>（文本，mm，coFloat）：有限数，负值按 0（原版"长度 &lt; 阈值"永不成立，同 0）；缺键取原版缺省 0。</summary>
    private static double ReadGapFilterMm(ConfigView view)
    {
        string key = GapFillKeys[1];
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return 0;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return Pipeline.Stages.SupportRuleEval.TryPlainNumber(key, v, out double x) && double.IsFinite(x) // 带 % 照原版按数读
            ? Math.Max(0, x)
            : throw Unsupported("INFILL_CONFIG", key, v);
    }

    /// <summary>
    /// <c>fill_multiline</c>：整数 1～10〔Lix `PrintConfig.cpp`〕，范围外按不支持结束。稀疏 grid 且 n &gt; 1 时照原版改走
    /// 梯形不交叉格（<see cref="TrapezoidGrid"/>）。
    /// </summary>
    private static int ReadMultiline(ConfigView view, InfillPattern sparse)
    {
        int n = Ok(view.GetInt("fill_multiline"), "fill_multiline");
        if (n < 1 || n > MultilineFill.MaxLines)
        {
            throw Unsupported("INFILL_CONFIG", "fill_multiline", "out of range");
        }

        // triangles / tri-hexagon / cubic 多线时原版改走梯形变体，adaptivecubic / supportcubic 多线时原版改走 multiline_paths，均未实现，判不支持。
        // quartercubic 原版没有梯形变体，多线走 fill_surface_by_multilines 加偏移复制，已实现。
        if (n > 1 && sparse is InfillPattern.Triangles or InfillPattern.Stars or InfillPattern.Cubic or InfillPattern.AdaptiveCubic or InfillPattern.SupportCubic)
        {
            throw Unsupported("INFILL_PATTERN", "fill_multiline", n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // 闪电修剪角 > 45° 时每层悬空伸出超过层高（空中挤出），判不支持（红线）。
        if (sparse == InfillPattern.Lightning)
        {
            CheckLightningPrune(view);
        }

        // zigzag、crosszag、lockedzag 原版不走多线（总用 fill_surface_by_lines）、line 的 FillLine 不读多线参数：n 都不起作用。
        return sparse is InfillPattern.ZigZag or InfillPattern.CrossZag or InfillPattern.LockedZag or InfillPattern.Line ? 1 : n;
    }

    /// <summary>
    /// <c>lightning_prune_angle</c> 与 <c>lightning_straightening_angle</c> 都须 ≤ 45°：大于时每层悬空伸出（修剪）或节点横移（拉直，
    /// 每层至多 h·tan(角)〔Lix 3bd21e04 Fill/Lightning/Generator.cpp、Lightning/TreeNode.cpp〕）超过层高，属空中挤出，
    /// 按 <c>INFILL_PATTERN</c> 判不支持。闪电树的参数取物体首个区域（原版 all_regions.front()），P6 建树时对该区域再查一次。
    /// </summary>
    internal static void CheckLightningPrune(ConfigView view)
    {
        foreach (string key in (ReadOnlySpan<string>)["lightning_prune_angle", "lightning_straightening_angle"])
        {
            double angle = Angle(view, key);
            if (!(angle <= 45))
            {
                throw Unsupported("INFILL_PATTERN", key, "greater than 45 degrees");
            }
        }
    }

    /// <summary>桥密度（%，写法带不带 % 都按百分数；须为正有限值）。</summary>
    private static double Density(ConfigView view, string key)
    {
        double v = Ok(view.GetNumber(key), key).Value;
        return double.IsFinite(v) && v > 0 ? v : throw Unsupported("INFILL_CONFIG", key, "density must be positive");
    }

    /// <summary>正比值（binary64，非百分比）；读不出、非有限或 ≤ 0 判不支持。</summary>
    private static double PositiveRatio(ConfigView view, string key)
    {
        ConfigRead<ConfigNumberValue> r = view.GetNumber(key);
        return r.IsOk && !r.Value.IsPercent && double.IsFinite(r.Value.Value) && r.Value.Value > 0
            ? r.Value.Value
            : throw Unsupported("INFILL_CONFIG", key, "must be a positive number");
    }

    /// <summary>角度（度，binary64）。视图按确认量纲（非长度 binary64）解析，22.5 不取整。</summary>
    private static double Angle(ConfigView view, string key)
    {
        ConfigRead<ConfigNumberValue> r = view.GetNumber(key);
        return r.IsOk && !r.Value.IsPercent && double.IsFinite(r.Value.Value)
            ? r.Value.Value
            : throw Unsupported("INFILL_CONFIG", key, r.Status.ToString());
    }

    /// <summary>o = r(p·w/100)：百分比基准为该角色线宽（经视图的同一取整核心）。</summary>
    private static long Overlap(ConfigView view, string key, long widthNm) => Ok(view.GetPercentOfNmLix(key, widthNm), key);

    /// <summary>
    /// <c>infill_anchor</c> a₀ / <c>infill_anchor_max</c> 的换算值〔Lix Fill/Fill.cpp〕：写成 mm 时为该长度；写成百分比 p 时
    /// r(p·s_f / 100)，s_f = s(w_f) = r(w_f − γh) 为 <c>sparse_infill_line_width</c> 换算的线距，h 为物体层高（不随本层层厚）。a = min(a₀, a_max) 由连接方求出。
    /// 负值照原版传下去（a ≤ ε 不做单侧锚固，a_max &lt; 0.05 mm 不连接）。读不出、百分比非有限仍判不支持。
    /// </summary>
    private static long AnchorNm(ConfigView view, string key, int head, long sparseKeyWidthNm, long layerHeightNm)
    {
        LengthOrPercentValue a = Ok(view.GetLengthOrPercent(key, head), key);
        if (!a.IsPercent)
        {
            return a.Nm;
        }

        return double.IsFinite(a.Percent)
            ? Exact.ScaleDouble(a.Percent, InfillSpacing.LineSpacingNm(sparseKeyWidthNm, layerHeightNm), 100)
            : throw Unsupported("INFILL_CONFIG", key, "percent");
    }

    private static InfillPattern Pattern(ConfigView view, string key)
    {
        string v = Ok(view.GetEnum(key), key);
        return v switch
        {
            "rectilinear" => InfillPattern.Rectilinear,
            "alignedrectilinear" => InfillPattern.AlignedRectilinear,
            "line" => InfillPattern.Line,
            "archimedeanchords" => InfillPattern.ArchimedeanChords, // 平面路径族（PlanePathPattern）
            "hilbertcurve" => InfillPattern.HilbertCurve,
            "octagramspiral" => InfillPattern.OctagramSpiral,
            "zigzag" => InfillPattern.ZigZag,
            "crosszag" => InfillPattern.CrossZag,
            "lockedzag" => InfillPattern.LockedZag,
            "grid" => InfillPattern.Grid,
            "monotonic" => InfillPattern.Monotonic,
            "monotonicline" => InfillPattern.MonotonicLine,
            "gyroid" => InfillPattern.Gyroid,
            "triangles" => InfillPattern.Triangles,
            "tri-hexagon" => InfillPattern.Stars,
            "cubic" => InfillPattern.Cubic,
            "quartercubic" => InfillPattern.QuarterCubic,
            "lateral-honeycomb" => InfillPattern.LateralHoneycomb,
            "lateral-lattice" => InfillPattern.LateralLattice,
            "crosshatch" => InfillPattern.CrossHatch,
            "adaptivecubic" => InfillPattern.AdaptiveCubic,
            "supportcubic" => InfillPattern.SupportCubic,
            "lightning" => InfillPattern.Lightning,
            "honeycomb" => InfillPattern.Honeycomb,
            "3dhoneycomb" => InfillPattern.Honeycomb3D,
            "tpmsd" => InfillPattern.TpmsD,
            "tpmsfk" => InfillPattern.TpmsFK,
            "spiralinset" => InfillPattern.SpiralInset,
            "concentric" => InfillPattern.Concentric,
            _ => throw Unsupported("INFILL_PATTERN", key, v),
        };
    }

    private static T Ok<T>(ConfigRead<T> r, string key) =>
        r.IsOk ? r.Value : throw Unsupported("INFILL_CONFIG", key, r.Status.ToString());

    internal static PipelineFailureException Unsupported(string code, string key, string value)
    {
        SupportReason reason = SupportReason.Of("runtime", code, value, code + ".p6", ("setting", key));
        return PipelineFailureException.Unsupported("E-SUP-RUNTIME", reason);
    }
}
