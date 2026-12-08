using System;
using SlicerNet.Core.Config;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Infill;

/// <summary>P6 一个区域的生效参数。线宽、重叠量 o、锚固长度均为已换算的整数 nm（首层线宽由读取方改为
/// <c>initial_layer_line_width</c>）；密度与角度为键原值（binary64）。重叠量 o = p × (i₀ + s_sol/2)，同层全部
/// 填充角色共用；<see cref="OverlapOneWallNm"/> 为 N = 1（i₀ = s_ext/2）、<see cref="OverlapNm"/> 为 N ≥ 2（i₀ = s_in/2）的值，由配置适配层经
/// <c>ConfigView.GetPercentOfNm</c> 求出〔照 Lix PerimeterGenerator.cpp〕。</summary>
public readonly record struct InfillParameters(
    long LayerHeightNm,
    int LayerIndex,
    long SparseWidthNm,
    long SolidWidthNm,
    long TopWidthNm,
    long BridgeWidthNm,
    long OverlapOneWallNm,
    long OverlapNm,
    double DensityPercent,
    InfillPattern Sparse,
    InfillPattern Solid,
    InfillPattern Top,
    InfillPattern Bottom,
    double SparseAngleDeg,
    double SolidAngleDeg,
    long AnchorMaxNm,
    long SparseAnchorNm,
    long ResolutionNm,
    int TopShells,
    int BottomShells,
    RunMode Mode)
{
    /// <summary>外部桥接线宽：<see cref="ThickBridges"/> 时为厚桥线径 d_b（圆截面），否则为
    /// <c>bridge_line_width</c>（0 时内部实心线宽）；0 表示未读，回落到 <see cref="BridgeWidthNm"/>。</summary>
    public long ExternalBridgeWidthNm { get; init; }

    /// <summary>全机 <c>nozzle_diameter</c> 最小值（nm）：窄区 Arachne 同心的参数基数（原版 FillConcentricInternal 取全机最小）。0 为未读。</summary>
    public long MinNozzleNm { get; init; }

    /// <summary>环尾剪短量 loop_clipping = <c>seam_gap</c> 按内部实心头喷嘴直径取绝对值（nm；〔照 Lix Fill.cpp〕）。</summary>
    public long LoopClippingNm { get; init; }

    /// <summary>顶面同心的环尾剪短（<c>seam_gap</c> 按顶面头喷嘴换算；原版按面流量的喷嘴）。</summary>
    public long TopLoopClippingNm { get; init; }

    /// <summary>底面同心的环尾剪短（<c>seam_gap</c> 按底面头喷嘴换算）。</summary>
    public long BottomLoopClippingNm { get; init; }

    /// <summary>稀疏同心的环尾剪短（<c>seam_gap</c> 按稀疏头喷嘴换算；原版按稀疏流量的喷嘴〔照 Lix Fill.cpp〕）。</summary>
    public long SparseLoopClippingNm { get; init; }

    /// <summary>底面线宽（底面耗材所在头的内部实心线宽列）；0 为未读，取 <see cref="SolidWidthNm"/>。</summary>
    public long BottomWidthNm { get; init; }

    /// <summary>稀疏填充由与本区域外墙、内墙都不同的头打印〔照 Lix Fill.cpp〕：稀疏面先做开运算（半径 0.5 × 稀疏线距，miter、斜接限 3），
    /// 去掉窄于一条线距的岛与支叉。同头多耗材判不支持，所以头不同即耗材不同。</summary>
    public bool SparseOpening { get; init; }

    /// <summary><c>thick_bridges</c>：外部桥接为圆截面、线距 d_b + 0.05 mm。</summary>
    public bool ThickBridges { get; init; }

    /// <summary>厚桥线径 d_b（<c>bridge_line_width</c>，0 时喷嘴直径）：内部桥判定的几何量一律按它。</summary>
    public long ThickBridgeWidthNm { get; init; }

    /// <summary><c>bridge_density</c>（%）：外部桥接线距 = 流量线距 ÷ 密度；≥ 99.9% 两端锚固，否则对格栅。</summary>
    public double BridgeDensityPercent { get; init; } = 100;

    /// <summary><c>bridge_flow</c>（比值 r）〔照 Lix LayerRegion.cpp〕：厚桥线径已乘 √r（<see cref="ThickBridgeWidthNm"/>、<see cref="ExternalBridgeWidthNm"/>、
    /// 厚内部桥的 <see cref="BridgeWidthNm"/>）；非厚桥的线宽与线距按未换算的线宽求，出线时截面按 r 换算（保持线距）。内部桥同样适用（原版内部桥也走 bridging_flow）。</summary>
    public double BridgeFlowRatio { get; init; } = 1;

    /// <summary>非厚内部桥出线时还要施加的截面比值：截面变小的常规一支已在 <see cref="BridgeWidthNm"/> 中换算（线距随之），取 1；
    /// 其余两支保持线距、出线时换截面，取 <see cref="BridgeFlowRatio"/>。厚内部桥为 1。</summary>
    public double InternalBridgeFlatRatio { get; init; } = 1;

    /// <summary>非厚外部桥出线时还要施加的截面比值，口径同 <see cref="InternalBridgeFlatRatio"/>（按外部桥的基准线宽判定）。</summary>
    public double ExternalBridgeFlatRatio { get; init; } = 1;

    /// <summary><c>internal_bridge_density</c>（%）：内部桥线距 = 流量线距 ÷ 密度。</summary>
    public double InternalBridgeDensityPercent { get; init; } = 100;

    /// <summary>本层内部实心（stInternalSolid）的填充密度（比值，float）：象脚层按 <c>elefant_foot_layers_density</c> 线性递增，其余层为 1
    /// 〔照 Lix Fill.cpp〕。&lt; 1 时按非满密度写法出线，不做面内间隙。</summary>
    public float SolidDensity { get; init; } = 1f;

    /// <summary><c>thick_internal_bridges</c>（U1 默认真）：内部桥为圆截面；为假时 <see cref="BridgeWidthNm"/> 为普通流量线宽、圆角矩形。</summary>
    public bool ThickInternalBridges { get; init; } = true;

    /// <summary>稀疏填充的流量线距 s_f（nm）：常规 <c>sparse_infill_line_width</c> 在物体 <c>layer_height</c> 下的线距，不随本层层厚与首层线宽变，
    /// 稀疏图案因此在各层对齐；合层（多头独立层高）的粗层也按它〔照 Lix Fill.cpp：<c>layerm.flow(frInfill, object layer_height)</c>〕。
    /// 0 表示未读，回落到 <see cref="SparseWidthNm"/> 在 <see cref="LayerHeightNm"/> 下的线距。</summary>
    public long SparseFlowSpacingNm { get; init; }

    /// <summary>同一线距的原版单精度值（mm）：float(w) − float(h)·float(1 − π/4)〔照 Lix Flow.cpp rounded_rectangle_extrusion_spacing〕，w、h 同 <see
    /// cref="SparseFlowSpacingNm"/>。
    /// honeycomb / 3dhoneycomb 按原版 scale_(spacing) 取格。0 表示未读，回落到 <see cref="SparseWidthNm"/> 在 <see cref="LayerHeightNm"/> 下求。</summary>
    public double SparseFlowSpacingMm { get; init; }

    public static double LixSpacingMm(long widthNm, long heightNm)
    {
        float w = (float)(widthNm / 1e6), h = (float)(heightNm / 1e6);
        float k = (float)(1.0 - (0.25 * Math.PI));
        float s = w - (h * k);
        return s;
    }

    /// <summary>层顶高度（nm）：gyroid 的 Z。</summary>
    public long LayerTopNm { get; init; }

    /// <summary>只合墙段高：墙按它生成，填充区内缩随之按它求；0 为本层层厚。</summary>
    public long WallLayerHeightNm { get; init; }

    /// <summary>本层细层层厚〔照 Lix Fill.cpp params.layer_height = layerm->layer()->height〕：区域合层单元与按用途合并的厚面按合并厚度求流量，
    /// 但 Arachne 填充（窄区同心、满密度同心、螺旋内收）的 WallToolPaths 层高取所在细层层厚；0 为同 <see cref="LayerHeightNm"/>。</summary>
    public long FineLayerHeightNm { get; init; }

    /// <summary>Arachne 填充的 WallToolPaths 层高：<see cref="FineLayerHeightNm"/>，未设时为 <see cref="LayerHeightNm"/>。</summary>
    public long ArachneLayerHeightNm => FineLayerHeightNm > 0 ? FineLayerHeightNm : LayerHeightNm;

    /// <summary><c>bridge_angle</c>（度）：&gt; 0 且非相对为固定桥角；&gt; 0 且相对为自动方向加该角；否则自动。</summary>
    public double BridgeAngleDeg { get; init; }

    /// <summary><c>internal_bridge_angle</c>（度）：内部桥同上。</summary>
    public double InternalBridgeAngleDeg { get; init; }

    /// <summary><c>relative_bridge_angle</c>：桥角键（外部、内部）加到自动方向上，而不是取代它。</summary>
    public bool RelativeBridgeAngle { get; init; }

    public bool FixedBridgeAngle => BridgeAngleDeg > 0 && !RelativeBridgeAngle;

    /// <summary>N = <c>wall_loops</c>（外部桥扩张的壳宽）。</summary>
    public int WallLoops { get; init; }

    /// <summary>外墙线宽（nm）。</summary>
    public long OuterWallWidthNm { get; init; }

    /// <summary><c>top_shell_layers</c> 原值：竖直壳的投影层数 J（0 时上方整段跳过）。</summary>
    public int TopShellLayers { get; init; }

    /// <summary>顶面单墙拆分的顶面填充区外扩 o_top = <c>top_bottom_infill_wall_overlap</c> × (s_in/2 + s_sol/2)。
    /// 首层与本物体最高层为 0〔照 Lix PerimeterGenerator.cpp：top_infill_peri_overlap 只在非首层、有上层时取值〕。</summary>
    public long TopFillOverlapNm { get; init; }

    /// <summary><c>bottom_shell_layers</c> 原值：竖直壳的投影层数 J_b（同上）。</summary>
    public int BottomShellLayers { get; init; }

    /// <summary><c>spiral_mode</c>：表面分类只对前 min(<see cref="BottomShellLayers"/>, 层数) 层照常，第 num − 1 层整层顶面，以上全部内部。</summary>
    public bool Spiral { get; init; }

    /// <summary><c>interface_shells</c>（物体类键）：竖直壳与水平壳按同一打印区域取邻层顶 / 底面，不并单头假定填充区（不看螺旋）。</summary>
    public bool InterfaceShells { get; init; }

    /// <summary>界面壳的表面分类开关〔照 OrcaSlicer 2.5.2 PrintObject.cpp：<c>!spiral_mode &amp;&amp; interface_shells</c>〕。</summary>
    public bool ClassifyByRegion => InterfaceShells && !Spiral;

    /// <summary>圆弧拟合：<c>enable_arc_fitting</c> 开且 <c>spiral_mode</c> 关时出线后的简化改为拟合并简化〔照 Lix LayerRegion.cpp〕。</summary>
    public bool ArcFitting { get; init; }

    /// <summary>底面完全支撑（零间隙的自动支撑）：首层以上的悬空底面记底面、做底面扩张，不出外部桥〔照 Lix PrintObject.cpp〕。</summary>
    public bool BottomFullySupported { get; init; }

    /// <summary><c>top_shell_thickness</c>（nm）：投影层数的厚度条件。</summary>
    public long TopShellThicknessNm { get; init; }

    /// <summary><c>bottom_shell_thickness</c>（nm）：同上。</summary>
    public long BottomShellThicknessNm { get; init; }

    /// <summary>内墙线宽（nm）。</summary>
    public long InnerWallWidthNm { get; init; }

    /// <summary><c>fill_multiline</c>（n，1～10）：只作用于稀疏填充〔照 Lix Fill.cpp〕。rectilinear 与 gyroid 的
    /// 线距放大 n 倍并偏移复制；grid 且 n &gt; 1 由 P2 判不支持（原版改走梯形不交叉格，未实现）。</summary>
    public int Multiline { get; init; } = 1;

    /// <summary><c>gyroid_optimized</c>：只在稀疏图案为 gyroid 时生效。</summary>
    public bool GyroidOptimized { get; init; }

    /// <summary>稀疏圆角系数（比值）：<c>sparse_infill_smooth_factor</c> × 0.01，只在稀疏图案可圆角时取值，否则为 0
    /// 〔照 Lix Fill.cpp、PrintConfig.hpp is_smoothable_infill_pattern〕。实心、顶 / 底面恒为 0。</summary>
    public double SmoothFactor { get; init; }

    /// <summary>本实例的自适应立方 / 支撑立方八叉树；稀疏图案不是两者之一时为 null。由 P6 挂上，(B) 段建树后填入。</summary>
    internal AdaptiveSource? Adaptive { get; init; }

    /// <summary>本实例的闪电树；稀疏图案不是闪电时为 null。由 P6 挂上，(B) 段建树后填入。</summary>
    internal Lightning.LightningSource? Lightning { get; init; }

    /// <summary>按区域合层物体墙组成员自己的壳窗口（原版每个成员是单独的打印区域，倍数与计入的细层各自不同）：P6 挂上；null 时用单元的窗口。</summary>
    internal VerticalShellWindow? MemberShells { get; init; }

    /// <summary><c>gap_fill_target</c>：面内间隙填充的适用面〔照 Lix FillBase.cpp〕。缺省 <see cref="GapFillTarget.Nowhere"/>（原版缺省）。</summary>
    public GapFillTarget GapFillTarget { get; init; } = GapFillTarget.Nowhere;

    /// <summary><c>detect_narrow_internal_solid_infill</c>：内部实心按窄区拆分，窄区打内部同心。</summary>
    public bool DetectNarrowSolid { get; init; }

    /// <summary><c>center_of_surface_pattern</c>（缺键 each_surface）：只作用于顶 / 底面的平面路径族（archimedeanchords / hilbertcurve / octagramspiral）。</summary>
    internal CenterOfSurfacePattern SurfaceCenter { get; init; }

    /// <summary><c>filter_out_gap_fill</c>（nm）：更短的面内间隙线不出；0 不滤。</summary>
    public double GapFilterNm { get; init; }

    /// <summary>2·A_min（nm²，向下取整）：<c>minimum_sparse_infill_area</c>（mm²）精确换算；稀疏连通块的二倍面积 ≤ 此值即转内部实心。
    /// 负值表示不施加（直接构造的参数）。</summary>
    public Int128 MinSparseAreaTwiceNm2 { get; init; } = -1;

    /// <summary><c>extra_solid_infills</c> 原文（层号模式）：命中的层本区域稀疏整层改为内部实心；空或 null 不施加。</summary>
    public string? ExtraSolidPattern { get; init; }

    /// <summary><c>top_surface_density</c>（%）：外部顶面的线距 = 流量线距 ÷ 密度；0 时顶面不出线。</summary>
    public double TopDensityPercent { get; init; } = 100;

    /// <summary><c>bottom_surface_density</c>（%）：非桥底面同上。</summary>
    public double BottomDensityPercent { get; init; } = 100;

    /// <summary><c>top_layer_direction</c>（度）：≥ 0 时顶面取该角、不交替；−1 逐层交替。</summary>
    public double TopLayerDirectionDeg { get; init; } = -1;

    /// <summary><c>bottom_layer_direction</c>（度）：非桥底面同上。</summary>
    public double BottomLayerDirectionDeg { get; init; } = -1;

    /// <summary><c>top_surface_expansion</c>（nm）：&gt; 0 时顶面逐岛外扩（<see cref="TopSurfaceExpansion"/>）；0 不扩。</summary>
    public long TopExpansionNm { get; init; }

    /// <summary><c>top_surface_expansion_margin</c>（nm）：扩展区离墙带内缘的距离。</summary>
    public long TopExpansionMarginNm { get; init; }

    /// <summary><c>top_surface_expansion_direction</c>。</summary>
    public TopExpansionDirection TopExpansionDirection { get; init; }

    /// <summary><c>ensure_vertical_shell_thickness</c>：<see cref="VerticalShellMode.All"/> 走竖直壳，其余走水平壳。</summary>
    public VerticalShellMode VerticalShell { get; init; }

    /// <summary><c>enable_extra_bridge_layer</c>：外部 / 内部桥各自多出第二层。</summary>
    public ExtraBridgeLayer ExtraBridgeLayer { get; init; }

    /// <summary><c>dont_filter_internal_bridges</c>：内部桥候选的过滤方式〔照 Lix PrintObject.cpp〕。</summary>
    public InternalBridgeFilter InternalBridgeFilter { get; init; }

    /// <summary><c>separated_infills</c>：非顶 / 底面的可分块图案按所在连通体重定填充原点〔照 Lix Fill.cpp〕。</summary>
    public bool SeparatedInfills { get; init; }

    /// <summary>本层的连通体原点：<see cref="SeparatedInfills"/> 为真或 <see cref="SurfaceCenter"/> 为 each_model、且物体可能多于一块时由 P6 挂上
    /// （同单元各区域共用一份；原版两者任一开启即求 lslices_separated_component_bboxes〔照 Lix PrintObject.cpp〕），否则为 null（填充原点照旧取 P_I）。</summary>
    internal SeparatedOrigin? Separated { get; init; }

    /// <summary><c>calib_flowrate_topinfill_special_order</c>：顶面集合不排序、不反向，阿基米德弦顶面的中心螺线由内向外、最后打印〔照 Lix FillBase.cpp、FillPlanePath.cpp〕。</summary>
    public bool CalibTopSpecialOrder { get; init; }

    /// <summary><c>top_surface_fill_order</c>〔照 OrcaSlicer 2.5.2 Fill.cpp〕：只对外部顶面、图案为同心 / 螺旋内收 / 阿基米德弦 / 八角星时生效，见 <see
    /// cref="FillOrderOf"/>。</summary>
    public SurfaceFillOrder TopFillOrder { get; init; }

    public SurfaceFillOrder BottomFillOrder { get; init; }

    /// <summary>本用途、本图案的生效填充顺序（原版 <c>SurfaceFillParams::fill_order</c>）：图案为 concentric、spiralinset、archimedeanchords、
    /// octagramspiral 之一且用途为外部顶面时取 <see cref="TopFillOrder"/>，外部底面时取 <see cref="BottomFillOrder"/>，其余恒为 <see
    /// cref="SurfaceFillOrder.Default"/>。</summary>
    public SurfaceFillOrder FillOrderOf(ExtrusionRole role, InfillPattern pattern)
    {
        if (pattern is not (InfillPattern.Concentric or InfillPattern.SpiralInset or InfillPattern.ArchimedeanChords or InfillPattern.OctagramSpiral))
        {
            return SurfaceFillOrder.Default;
        }

        return role switch
        {
            ExtrusionRole.TopSurface => TopFillOrder,
            ExtrusionRole.BottomSurface => BottomFillOrder,
            _ => SurfaceFillOrder.Default,
        };
    }

    /// <summary>顶面填充线重排〔照 Snapmaker Orca v2.4.2-alpha FillBase.cpp〕：我方自加的宿主开关 <c>u1tco_top_infill_reorder</c>（缺省 0；原版恒开）。
    /// 开时外部顶面与"上一层同区域有顶面"的内部实心按原版重排折线次序。</summary>
    public bool TopInfillReorder { get; init; }

    /// <summary>上一层同区域有顶面（原版 <c>Fill::solid_under_top</c>：上一层同一打印区域的 fill_surfaces 有任一 stTop）。
    /// 只在 <see cref="TopInfillReorder"/> 开时由 P6 第三段求，其余恒假。</summary>
    public bool SolidUnderTop { get; init; }

    /// <summary><c>only_one_wall_top</c>：顶面扩展的墙带按一圈墙计。</summary>
    public bool OnlyOneWallTop { get; init; }

    /// <summary><c>infill_combination</c>：多层合并稀疏填充。</summary>
    public bool CombineInfill { get; init; }

    /// <summary>合并组高上限（nm）：min(喷嘴直径, <c>infill_combination_max_layer_height</c> 绝对值 &gt; 0 时)。</summary>
    public long CombineMaxHeightNm { get; init; }

    public IroningSettings Ironing { get; init; }

    /// <summary>之字族参数（zigzag / crosszag / lockedzag）；其余稀疏图案为缺省值（不读这些键）。</summary>
    public ZagSettings Zag { get; init; }

    /// <summary>侧向图案参数（lateral-lattice / lateral-honeycomb）；其余稀疏图案为原版缺省值（不读这些键）。</summary>
    public LateralSettings Lateral { get; init; }

    /// <summary>多层合并时 <see cref="LayerIndex"/> 换成组号（方向按组交替），这里留物理层号给之字平移与 grid、lateral-lattice、lateral-honeycomb 的奇数层反向用（原版取
    /// f->layer_id）；null 即同 <see cref="LayerIndex"/>。</summary>
    public int? ShiftLayerIndex { get; init; }

    /// <summary>Z 抗锯齿的"不交替填充方向"（<c>zaa_enabled</c> 与 <c>zaa_dont_alternate_fill_direction</c> 同为真〔照 Lix Fill.cpp〕）：
    /// 原版 <c>_infill_direction</c> 不加逐层角 <c>_layer_angle</c>，各图案的方向同首层。直接按 <c>layer_id</c> 的奇偶反向、平移不受影响。</summary>
    public bool DontAlternateFill { get; init; }

    /// <summary>物体层号（原版 <c>layer_id</c>）：多头独立层高的实例为物体细网格的层号（本层层顶所在细层），与组内层号 <see cref="LayerIndex"/> 不同；null 即同 <see cref="LayerIndex"/>
    /// 〔照 Lix PrintObject.cpp、FillBase.cpp〕。</summary>
    public int? ObjectLayer { get; init; }

    /// <summary>本层的面所跨的物体层数（原版 <c>Surface::thickness_layers</c>）；<see cref="ObjectLayer"/> 为 null 时不用。</summary>
    public int ObjectLayerSpan { get; init; } = 1;

    /// <summary>稀疏模板非空（原版 <c>SurfaceFillParams::fixed_angle</c>）〔照 OrcaSlicer 2.5.2 Fill.cpp、FillBase.cpp〕：
    /// <see cref="SparseAngleDeg"/> 已是本层模板角，基类逐层 90° 交替不加（覆写了 <c>_layer_angle</c> 的 honeycomb 等不受影响）。</summary>
    public bool SparseFixedAngle { get; init; }

    /// <summary>实心模板非空：内部实心与未设固定方向的顶 / 底面同上；熨烫的固定条件也含它。</summary>
    public bool SolidFixedAngle { get; init; }

    /// <summary>按模型对齐的填充角偏置（度）〔照 OrcaSlicer 2.5.2 Fill.cpp：params.angle += atan2f((float)m10, (float)m00)〕：
    /// <c>align_infill_direction_to_model</c> 为真时为实例旋转（float atan2 换算为度），否则 0。<see cref="SparseAngleDeg"/>、<see cref="SolidAngleDeg"/> 已含此项；
    /// 顶 / 底面固定方向（<see cref="TopLayerDirectionDeg"/>、<see cref="BottomLayerDirectionDeg"/>）是原值，用时另加（<see cref="TopDirectionDeg"/>、<see
    /// cref="BottomDirectionDeg"/>）。</summary>
    public double AlignOffsetDeg { get; init; }

    /// <summary>同上，按 double atan2：熨烫、外部桥固定角、内部桥绝对角的口径（照原版）。</summary>
    public double AlignOffsetDegExact { get; init; }

    /// <summary>顶面固定方向（度）：<see cref="TopLayerDirectionDeg"/> + <see cref="AlignOffsetDeg"/>；只在 <see cref="TopLayerDirectionDeg"/> ≥ 0 时用。</summary>
    public double TopDirectionDeg => TopLayerDirectionDeg + AlignOffsetDeg;

    /// <summary>底面固定方向（度）：<see cref="BottomLayerDirectionDeg"/> + <see cref="AlignOffsetDeg"/>；只在 <see cref="BottomLayerDirectionDeg"/> ≥ 0 时用。</summary>
    public double BottomDirectionDeg => BottomLayerDirectionDeg + AlignOffsetDeg;

    /// <summary>本层稀疏模板在原版出坏件或崩溃：非 null 时 <see cref="SparseAngleDeg"/> 只是占位，生成稀疏（含内部桥锚固用的稀疏线）前由
    /// <see cref="RequireSparseAngle"/> 拒切。原版只在生成对应用途时求值，没有稀疏的层不拒切。</summary>
    internal Func<Pipeline.PipelineFailureException>? SparseAngleFailure { get; init; }

    /// <summary>同上，实心模板：内部实心、未设固定方向的顶 / 底面、内部桥、未设底面方向的外部桥与熨烫（未设顶面方向时）用到。</summary>
    internal Func<Pipeline.PipelineFailureException>? SolidAngleFailure { get; init; }

    /// <summary>用到本层稀疏模板角之前调用：模板在原版出坏件或崩溃时拒切（INFILL_CONFIG）。</summary>
    internal void RequireSparseAngle()
    {
        if (SparseAngleFailure is { } f)
        {
            throw f();
        }
    }

    /// <summary>用到本层实心模板角之前调用（同上）。</summary>
    internal void RequireSolidAngle()
    {
        if (SolidAngleFailure is { } f)
        {
            throw f();
        }
    }

    /// <summary>稀疏基类逐层角的层号：模板非空时为 0（原版 fixed_angle），否则同 <see cref="AngleLayer"/>。</summary>
    public int SparseAngleLayer => SparseFixedAngle ? 0 : AngleLayer;

    public int AngleLayer => DontAlternateFill ? 0 : AlternateLayer;

    /// <summary>交替用的层号（不看不交替）：<see cref="LayerIndex"/>，有物体层号时为 layer_id / thickness_layers；窄实心拆分也用它。</summary>
    public int AlternateLayer => ObjectLayer is int f ? f / Math.Max(1, ObjectLayerSpan) : LayerIndex;

    /// <summary>外表面（顶面、底面）的逐层角层号：原版外表面合层时也按 layer_id 交替。</summary>
    public int ExternalAngleLayer => DontAlternateFill ? 0 : ObjectLayer ?? LayerIndex;

    public int ShiftLayer => ObjectLayer ?? ShiftLayerIndex ?? LayerIndex;
}

/// <summary>之字族的附加键〔照 Lix Fill.cpp〕：<c>symmetric_infill_y_axis</c>（三者）、
/// <c>infill_shift_step</c>（crosszag、lockedzag 皮层）、皮层深度 / 锁定深度 / 皮层与骨架的密度、线宽（lockedzag）。长度为 nm，密度为百分数原值。</summary>
public readonly record struct ZagSettings(
    bool SymmetricYAxis,
    double ShiftStepMm,
    long SkinDepthNm,
    long LockDepthNm,
    double SkinDensityPercent,
    double SkeletonDensityPercent,
    long SkinWidthNm,
    long SkeletonWidthNm);

/// <summary>侧向图案的附加键〔照 Lix Fill.cpp〕：<c>lateral_lattice_angle_1</c> / <c>_2</c>（度，原版存 float）与 <c>infill_overhang_angle</c>（度，float）。</summary>
public readonly record struct LateralSettings(float Angle1Deg, float Angle2Deg, float OverhangAngleDeg);

/// <summary><c>gap_fill_target</c> 的取值：everywhere / topbottom / nowhere（照 Lix）。</summary>
/// <summary>原版 <c>SurfaceFillOrder</c>：取值名 default / outward / inward。</summary>
public enum SurfaceFillOrder : byte
{
    /// <summary>default：不约束（出线后照常排序）。</summary>
    Default,

    /// <summary>outward：由内向外。</summary>
    Outward,

    /// <summary>inward：由外向内。</summary>
    Inward,
}

public enum GapFillTarget : byte
{
    /// <summary>顶、底与内部实心面都做。</summary>
    Everywhere = 0,

    TopBottom = 1,

    /// <summary>都不做。</summary>
    Nowhere = 2,
}

/// <summary>线距、重叠量、稀疏线距与层数的整数计算。</summary>
public static class InfillSpacing
{
    /// <summary>γ = P·2^−55，位模式 0x3FCB7812AEEF4B9F（与 WallSpacing 同一常量）。</summary>
    public const long GammaMantissa = 7731846010850207;

    public const int GammaShift = 55;

    /// <summary>厚桥线距 s_b = w_b + 0.05 mm（保守默认；〔照 Lix Flow.hpp BRIDGE_EXTRA_SPACING〕）。</summary>
    public const long BridgeSpacingExtraNm = 50_000;

    /// <summary>s(w) = r(w − γh)。</summary>
    public static long LineSpacingNm(long widthNm, long heightNm)
    {
        Int128 num = ((Int128)widthNm << GammaShift) - ((Int128)GammaMantissa * heightNm);
        return (long)Numerics.Rounding.HalfUp(num, Int128.One << GammaShift);
    }

    /// <summary>墙内缘 i₀ 与实心半线距 s_sol/2：照原版取 coord_t 线距的整数半值 ⌊s/2⌋，s = <see cref="Walls.WallSpacing.LixSpacingNm"/>（float 线距向零截断）
    /// 〔照 Lix PerimeterGenerator.cpp：inset = perimeter_spacing / 2，solid_infill_spacing / 2〕。</summary>
    public static long HalfSpacingNm(long widthNm, long heightNm) => Walls.WallSpacing.LixSpacingNm(widthNm, heightNm) / 2;

    /// <summary>o = r(p·w/100)，p 为 binary64 百分数，取精确乘积一次取整。</summary>
    public static long OverlapNm(double percent, long widthNm)
    {
        return Exact.ScaleDouble(percent, widthNm, 100);
    }

    /// <summary>稀疏同方向线距 S：rectilinear S = s_f / d，grid S = 2·s_f / d，d = p/100，精确值一次取整。p 必须 &gt; 0。</summary>
    public static long SparseSpacingNm(long sparseLineSpacingNm, double densityPercent, bool grid) =>
        SparseSpacingNm(sparseLineSpacingNm, densityPercent, grid ? 2 : 1);

    /// <summary>稀疏同方向线距照原版〔照 Lix FillRectilinear.cpp：fill_surface_by_lines 的 <c>coord_t(scale_(spacing) / density)</c>；
    /// fill_surface_by_multilines 的 <c>density /= 族数</c>（float）、<c>coord_t(scale_(spacing) × multiline / density)</c>；Fill.cpp：
    /// density = float(0.01 × float(百分数))〕：<paramref name="spacingMm"/> 为原版 float 线距的值，double 中除以 SCALING_FACTOR、乘线数、除以 float 密度后一次向零截断。
    /// 单族单线时两式逐位相同（乘 1 精确）。</summary>
    public static long LixSparseSpacingNm(double spacingMm, double densityPercent, int families, int multiline)
    {
        if (!(densityPercent > 0) || families < 1 || multiline < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(densityPercent), "density, families and multiline must be positive");
        }

        float d = (float)(0.01 * (float)densityPercent);
        if (families > 1)
        {
            d = (float)(d / (double)families);
        }

        double v = spacingMm / 0.000001 * multiline / d;
        if (!(v >= 1) || v >= 1e15)
        {
            throw new ArgumentOutOfRangeException(nameof(densityPercent), "sparse line spacing out of range");
        }

        return (long)v;
    }

    /// <summary>多族稀疏的同方向线距 S = n·s_f / d（n 为线族数；原版 fill_surface_by_multilines 把密度按族数均分）。</summary>
    public static long SparseSpacingNm(long sparseLineSpacingNm, double densityPercent, int families)
    {
        if (!(densityPercent > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(densityPercent), "density must be positive");
        }

        // p = m·2^e（m > 0 奇数，m < 2^53）。分子 c·s_f·100 < 2^40；e < 0 时左移 −e ≤ 80 位（< 2^120），
        // e ≥ 0 时分母 m·2^e，e ≤ 60（< 2^113）。超出即密度不在有意义的范围（< 2^−27 % 或 > 2^60 %）。
        Exact.Decompose(densityPercent, out long m, out int e);
        Int128 num = (Int128)families * sparseLineSpacingNm * 100;
        Int128 den = m;
        if (e < 0)
        {
            if (-e > 80)
            {
                throw new ArgumentOutOfRangeException(nameof(densityPercent), "density too small");
            }

            num <<= -e;
        }
        else
        {
            if (e > 60)
            {
                throw new ArgumentOutOfRangeException(nameof(densityPercent), "density too large");
            }

            den <<= e;
        }

        return checked((long)Numerics.Rounding.HalfUp(num, den));
    }

    /// <summary>按实际层 Z 的壳层数〔照 Lix PrintObject.cpp〕：第 k 层的顶面窗口
    /// n = max(L, 1 + max{d ≥ 0 : z_top(k + d) − z_top(k) &lt; T − ε})，底面窗口用层底向下求 z_bot(k) − z_bot(k − d)；d 越出层集合即停，
    /// T − ε ≤ 0 时只按 L；L = 0 时该侧整段跳过（n = 0，厚度键不生效）。ε = 100 nm（原版 EPSILON）。</summary>
    public static int ShellCountByZ(int layers, long thicknessNm, Slicing.LayerSet set, int k, bool top)
    {
        ArgumentNullException.ThrowIfNull(set);
        int n = Math.Max(layers, 0);
        long limit = thicknessNm - Slicing.ObjectLayering.EpsilonNm;
        if (n == 0 || limit <= 0)
        {
            return n;
        }

        int best = 0;
        for (int d = 1; ; d++)
        {
            int j = top ? k + d : k - d;
            if (j < 0 || j >= set.Count || (top ? set[j].TopNm - set[k].TopNm : set[k].BottomNm - set[j].BottomNm) >= limit)
            {
                break;
            }

            best = d;
        }

        return Math.Max(n, best + 1);
    }

    /// <summary>n = max(L, ⌈T/H⌉)，T = 0 时后项为 0。</summary>
    public static int ShellCount(int layers, long thicknessNm, long hNm)
    {
        long byThickness = 0;
        if (thicknessNm > 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hNm);
            byThickness = (thicknessNm + hNm - 1) / hNm;
        }

        return (int)Math.Max(Math.Max(layers, 0), Math.Min(byThickness, int.MaxValue));
    }

    /// <summary>填充区的内缩量〔照 Lix PerimeterGenerator.cpp〕：N 为岛的墙圈数，w_N 为第 N 圈线宽。
    /// <c>Inset</c> = i₀ − o（加墙带保护），<c>Overlap</c> = o，<c>HalfOpening</c> = m/2，m = coord_t(s_sol·(1 − 0.4))，照原版保留半 nm
    /// （原版 offset2_ex 两步量 float(−inset − m/2.)、float(m/2.)，见 <see cref="FillArea"/>）。线距照原版 coord_t 截断（<see
    /// cref="Walls.WallSpacing.LixSpacingNm"/>）。</summary>
    public static (long Inset, long Overlap, double HalfOpening) FillInset(in InfillParameters p, int loops, long innerWidthNm) =>
        FillInset(loops, innerWidthNm, p.OuterWallWidthNm, p.InnerWallWidthNm, p.SparseWidthNm, p.SolidWidthNm, p.WallLayerHeightNm > 0 ? p.WallLayerHeightNm : p.LayerHeightNm, p.OverlapOneWallNm, p.OverlapNm);

    /// <summary>同上，各量直接给出（P5 悬垂额外外墙用同一填充区）；外墙 / 内墙线宽为 0 时按 w_N。</summary>
    public static (long Inset, long Overlap, double HalfOpening) FillInset(
        int loops, long innerWidthNm, long outerWallWidthNm, long innerWallWidthNm, long sparseWidthNm, long solidWidthNm, long heightNm, long overlapOneWallNm, long overlapNm)
    {
        long sSol = Walls.WallSpacing.LixSpacingNm(solidWidthNm, heightNm);
        double halfOpening = (long)(sSol * (1 - 0.4)) / 2.0;
        if (loops <= 0)
        {
            return (0, 0, halfOpening);
        }

        long i0 = HalfSpacingNm(innerWidthNm, heightNm);
        long o = loops == 1 ? overlapOneWallNm : overlapNm;
        long inset = i0 - o;

        // 墙带保护：W = w_ext + (N − 1)·s_in − o < max(w_f, w_sol)/2 时把差值加到内缩上。
        long outerW = outerWallWidthNm > 0 ? outerWallWidthNm : innerWidthNm;
        long innerW = innerWallWidthNm > 0 ? innerWallWidthNm : innerWidthNm;
        Int128 band = outerW + ((Int128)(loops - 1) * Walls.WallSpacing.LixSpacingNm(innerW, heightNm)) - o;
        long halfBead = Math.Max(sparseWidthNm, solidWidthNm) / 2;
        if (band < halfBead)
        {
            inset += (long)(halfBead - band);
        }

        return (inset, o, halfOpening);
    }

    /// <summary>填充区 offset2_ex(F_N, float(−inset − m/2.), float(m/2.))（Clipper1，miter 限 3）〔照 Lix PerimeterGenerator.cpp〕（整数量两步偏置会与原版差 1–3 nm，
    /// 方形件填充连接的弧长并列次序因此翻转，空驶不同）。</summary>
    public static Geo.PolygonSet FillArea(Geo.PolygonSet boundary, long inset, double halfOpening) =>
        Support.ClassicGeo.Offset2Ex(boundary, (float)(-inset - halfOpening), (float)halfOpening);

    /// <summary>无重叠填充区〔照 Lix PerimeterGenerator.cpp〕：m/2（整数）&gt; o 时 offset2_ex(F_N, float(−inset − m/2.), float(m/2 − o))，否则
    /// offset_ex(F_N, −inset − o)。</summary>
    public static Geo.PolygonSet NoOverlapArea(Geo.PolygonSet boundary, long inset, long overlap, double halfOpening)
    {
        long minSpacing = (long)(halfOpening * 2);
        return minSpacing / 2 > overlap
            ? Support.ClassicGeo.Offset2Ex(boundary, (float)(-inset - halfOpening), (float)((minSpacing / 2) - overlap))
            : Support.ClassicGeo.OffsetEx(boundary, (float)(double)(-inset - overlap));
    }

}
