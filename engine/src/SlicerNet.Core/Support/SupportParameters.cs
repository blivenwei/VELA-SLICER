using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline.Stages;

namespace SlicerNet.Core.Support;

/// <summary>解析后的支撑样式。首期只有 <see cref="Organic"/> 由本引擎生成，其余由 P2 判不支持。</summary>
public enum SupportStyle
{
    Organic = 0,
    Hybrid = 1,
    Grid = 2,
    Snug = 3,
    TreeSlim = 4,
    TreeStrong = 5,

    /// <summary><c>support_type</c> 或 <c>support_style</c> 为未知值（fail-closed：P6s 组装时判 <c>SUPPORT_STYLE.p6s</c>，P2 先行一次同判）。</summary>
    Unknown = 6,
}

/// <summary>支撑的填充写法。</summary>
public enum SupportFillPattern
{
    SupportBase = 0,
    Rectilinear = 1,
    Concentric = 2,
    Grid = 3,
    Honeycomb = 4,
    SpiralInset = 5,
}

/// <summary>支撑参数推导的输入。长度为 nm 整数，角度为度，百分数为数值本身（50% → 50）。线宽按头分两类：悬垂检测照原版取 0 号头（<see cref="DetectLineWidthNm"/>），
/// 出线线宽按实际打支撑的头（<see cref="SupportLineWidthNm"/>）。</summary>
public sealed record SupportParameterInputs
{
    public required string SupportType { get; init; }

    public required string SupportStyleText { get; init; }

    /// <summary>物体有自定义分层（层高曲线、高度范围改层高、逐物体层高不同）。</summary>
    public required bool ObjectHasCustomLayering { get; init; }

    /// <summary>物体层高 h（nm）。</summary>
    public required long LayerHeightNm { get; init; }

    /// <summary>各头 <c>min_layer_height</c> 的最小值（nm）。</summary>
    public required long MinLayerHeightNm { get; init; }

    /// <summary>悬垂检测的线宽 ew：0 号头 <c>line_width</c> 的换算值（照原版〔Lix：TreeSupport.cpp〕）。</summary>
    public required long DetectLineWidthNm { get; init; }

    public required double ThresholdAngleDeg { get; init; }

    public required bool RemoveSmallOverhang { get; init; }

    public required bool CriticalRegionsOnly { get; init; }

    public required bool OnBuildPlateOnly { get; init; }

    /// <summary><c>max_bridge_length</c>（nm）。0 时不去桥接（U1 预设为 0）。</summary>
    public required long MaxBridgeLengthNm { get; init; }

    public required long TopZDistanceNm { get; init; }

    public required long BottomZDistanceNm { get; init; }

    public required long XyDistanceNm { get; init; }

    public required long FirstLayerGapNm { get; init; }

    public required int InterfaceTopLayers { get; init; }

    /// <summary>负值表示"同顶部"。</summary>
    public required int InterfaceBottomLayers { get; init; }

    public required string InterfacePattern { get; init; }

    public required long InterfaceSpacingNm { get; init; }

    /// <summary><c>support_ironing</c>：熨烫支撑顶部接触时顶部界面与筏界面不计 <c>support_interface_spacing</c>（实心）〔Lix 3bd21e04：SupportParameters.hpp〕。
    /// 经典树原版另按自己的界面密度出线、不熨烫，只有接触写法随之改变。</summary>
    public bool Ironing { get; init; }

    public required long BottomInterfaceSpacingNm { get; init; }

    /// <summary><c>support_interface_min_area</c>（mm²）。</summary>
    public required double InterfaceMinAreaMm2 { get; init; }

    public required string BasePattern { get; init; }

    public required long BaseSpacingNm { get; init; }

    public required double SupportAngleDeg { get; init; }

    /// <summary>基体 / 界面逻辑耗材（1 起；0 = 跟随当前）。</summary>
    public required int SupportFilament { get; init; }

    public required int InterfaceFilament { get; init; }

    /// <summary>打基体的头（0 起）：显式耗材的头；为 0 而支撑限定生效时取限定解析出的耗材的头；否则 0 号头〔Lix 3bd21e04：Flow.cpp support_head〕。</summary>
    public int BaseHead { get; init; }

    /// <summary>打界面的头（0 起），取法同 <see cref="BaseHead"/>。</summary>
    public int InterfaceHead { get; init; }

    /// <summary>界面耗材为可溶材料（<see cref="InterfaceFilament"/> &gt; 0 时有意义）。</summary>
    public required bool InterfaceSoluble { get; init; }

    /// <summary>基体耗材为可溶材料（<see cref="SupportFilament"/> &gt; 0 时有意义）。</summary>
    public required bool BaseSoluble { get; init; }

    /// <summary>支撑线宽 l：打支撑的头上 <c>support_line_width</c> 的换算值，为 0 时回落到该头的 <c>line_width</c>。</summary>
    public required long SupportLineWidthNm { get; init; }

    /// <summary>界面支撑线宽：打界面的头上的支撑线宽，取法同 <see cref="SupportLineWidthNm"/>；0 为同基体〔Lix：Flow.cpp〕。</summary>
    public long InterfaceLineWidthNm { get; init; }

    /// <summary>首层支撑线宽（该头的 <c>initial_layer_line_width</c> 换算值）。</summary>
    public required long FirstLayerLineWidthNm { get; init; }

    /// <summary>各区域外墙线宽的最大值（xy_min 的口径）。</summary>
    public required long MaxOuterWallLineWidthNm { get; init; }

    /// <summary><c>raft_first_layer_expansion</c>（nm；负值为自动 2 mm）。</summary>
    public required long FirstLayerExpansionNm { get; init; }

    public required double FirstLayerDensityPercent { get; init; }

    public required double BranchAngleDeg { get; init; }

    public required double AngleSlowDeg { get; init; }

    public required double BranchDiameterAngleDeg { get; init; }

    public required long BranchDiameterNm { get; init; }

    public required long BranchDistanceNm { get; init; }

    public required long TipDiameterNm { get; init; }

    public required double TopRatePercent { get; init; }

    public required int TreeWallCount { get; init; }

    /// <summary>有机树照 Bambu（宿主开关 <c>u1tco_bambu_tree_support</c>）：尖端直径下限取支撑线宽、
    /// 尖端外扩恒加半线宽〔Bambu TreeSupportCommon.hpp、TreeSupport3D.cpp〕。读哪套分枝键、慢角与顶部比例由调用方换好。</summary>
    public bool BambuTree { get; init; }

    /// <summary><c>min_feature_size</c>，配置值为喷嘴直径的百分数；有机树照原版把这个数直接当 mm 用。</summary>
    public required double MinFeatureSizePercent { get; init; }

    /// <summary>打支撑的头的喷嘴直径（nm）。</summary>
    public required long NozzleNm { get; init; }

    public required long ResolutionNm { get; init; }
}

/// <summary>公用参数〔Lix：SupportParameters.hpp〕。</summary>
public sealed record CommonSupportParameters(
    SupportStyle Style,
    int TopInterfaceLayers,
    int BottomInterfaceLayers,
    int TopTransitionLayers,
    int BottomTransitionLayers,
    bool TopZeroGap,
    bool BottomZeroGap,
    long TopGapNm,
    long BottomGapNm,
    int TopGapLayers,
    int BottomGapLayers,
    double ThresholdAngleDeg,
    long DetectLineWidthNm,
    long XyDistanceNm,
    long FirstLayerGapNm,
    bool RemoveBridges,
    long MaxBridgeLengthNm,
    double BaseAngleDeg,
    double InterfaceAngleDeg,
    long LineWidthNm,
    long FlowSpacingNm,
    long TopInterfaceSpacingNm,
    double TopInterfaceDensity,
    long BottomInterfaceSpacingNm,
    double BottomInterfaceDensity,
    long BaseSpacingNm,
    double BaseDensity,
    SupportFillPattern BasePattern,
    SupportFillPattern InterfacePattern,
    SupportFillPattern ContactPattern,
    bool CanMergeBaseAndInterface,
    long MinSupportLayerHeightNm,
    long FirstLayerExpansionNm,
    long FirstLayerLineWidthNm,
    double DoubleWallAreaMm2)
{
    /// <summary>界面流线宽：界面头的支撑线宽〔Lix 3bd21e04：Flow.cpp〕；顶部、底部界面层数都为 0 时同基体流（SupportParameters.hpp）。</summary>
    public long InterfaceLineWidthNm { get; init; }

    /// <summary>界面流线距（<see cref="InterfaceLineWidthNm"/> 按层高换算，与 <see cref="FlowSpacingNm"/> 同一换算）。</summary>
    public long InterfaceFlowSpacingNm { get; init; }

    /// <summary>原版流线距 <c>Flow::spacing()</c>（mm，float 求得〔Lix Flow.cpp〕；支撑基体写法用）：基体流、界面流、筏界面流。</summary>
    public double FlowSpacingMm { get; init; }

    public double InterfaceFlowSpacingMm { get; init; }

    public double RaftInterfaceFlowSpacingMm { get; init; }

    /// <summary>筏界面流线宽：取界面流被并回基体流之前的值〔Lix：SupportParameters.hpp raft_interface_flow〕。</summary>
    public long RaftInterfaceLineWidthNm { get; init; }

    /// <summary>筏界面流线距。</summary>
    public long RaftInterfaceFlowSpacingNm { get; init; }
}

/// <summary>有机树参数〔Lix：TreeSupportCommon.hpp〕。长度为 nm。</summary>
public sealed record OrganicTreeParameters(
    long LayerHeightNm,
    long LineWidthNm,
    long BranchRadiusNm,
    long TipRadiusNm,
    long MoveFastNm,
    long MoveSlowNm,
    long TipLayers,
    double RadiusIncreasePerLayerNm,
    long MaxToModelRadiusIncreaseNm,
    long MinLayersToModel,
    bool RestsOnModel,
    long XyNm,
    long XyMinNm,
    long XyDeltaNm,
    long BuildPlateRadiusNm,
    double BuildPlateRadiusIncreasePerLayerNm,
    long BuildPlateStartLayer,
    int TopGapLayers,
    int BottomGapLayers,
    double MinRoofAreaMm2,
    long MinFeatureSizeNm,
    long TipSpacingNm,
    long TipLineDistanceNm,
    long TipExpansionLimitNm,
    long TipExpansionNm,
    bool TipForcedToRoof,
    long ResolutionNm,
    int WallCount)
{
    /// <summary>半径函数 r(dtt, ef)：dtt ≤ N_tip 时整数插值，否则线性增粗；再加扩底增量；结果截断为整数 nm〔Lix：TreeSupportCommon.hpp〕。</summary>
    public long Radius(long distanceToTop, double elephantFootIncreases = 0)
    {
        double r = distanceToTop <= TipLayers
            ? TipRadiusNm + ((BranchRadiusNm - TipRadiusNm) * distanceToTop / TipLayers)
            : BranchRadiusNm + ((distanceToTop - TipLayers) * RadiusIncreasePerLayerNm);
        r += elephantFootIncreases * Math.Max(BuildPlateRadiusIncreasePerLayerNm - RadiusIncreasePerLayerNm, 0.0);
        return (long)r;
    }

    /// <summary>推荐最小半径 r_min(L)：L &lt; L_bp 时 R_b + (L_bp − L)·Δr_bp，否则 0〔Lix：TreeSupportCommon.hpp〕。</summary>
    public long RecommendedMinRadius(long layer)
    {
        double widened = BuildPlateStartLayer - layer;
        return widened > 0 ? (long)(BranchRadiusNm + (widened * BuildPlateRadiusIncreasePerLayerNm)) : 0;
    }
}

/// <summary>支撑参数推导：纯函数，按原版阶段级行为自写，不读配置、不分配几何。读键声明 <see cref="Keys"/> 并入 P6s 声明会改变读集（KEY_MISSING 与 W-CFG-ASSUMED）。</summary>
public static class SupportParameters
{
    public static IReadOnlyList<string> Keys { get; } =
    [
        "enable_support", "support_type", "support_style", "support_threshold_angle", "support_threshold_overlap",
        "support_remove_small_overhang", "support_critical_regions_only", "support_on_build_plate_only", "max_bridge_length",
        "support_top_z_distance", "support_bottom_z_distance", "independent_support_layer_height", "support_layer_height_step",
        "support_interface_top_layers", "support_interface_bottom_layers", "support_interface_pattern", "support_interface_spacing",
        "support_bottom_interface_spacing", "support_interface_loop_pattern", "support_transition_perimeter",
        "support_base_pattern", "support_base_pattern_spacing", "support_angle", "support_expansion", "raft_first_layer_expansion",
        "support_object_first_layer_gap", "support_object_xy_distance", "support_filament", "support_interface_filament",
        "support_nozzle_diameter", "support_base_material", "support_interface_material", "support_interface_not_for_body",
        "support_line_width", "raft_layers", "support_ironing", "support_ironing_flow", "support_ironing_pattern", "support_ironing_spacing", "tree_support_auto_brim", "tree_support_brim_width",
        "tree_support_branch_angle_organic", "tree_support_angle_slow", "tree_support_branch_diameter_angle",
        "tree_support_branch_diameter_organic", "tree_support_branch_distance_organic", "tree_support_tip_diameter",
        "tree_support_top_rate", "max_layer_height", "min_layer_height", "nozzle_diameter", "tree_support_wall_count",
        "raft_first_layer_density", "min_feature_size", "resolution", "thick_bridges", "filament_soluble",
        "bridge_flow", // 自由层高 + 厚桥的底部接触层厚
        "bridge_no_support", // 普通支撑去桥（NormalContacts）
    ];

    private const double AngleEpsilon = 1e-4;

    /// <summary>落模型的最大合并增粗 0.5 mm、最少高度 1.0 mm、床面扩底直径 7.5 mm（固定值，无配置键）。</summary>
    private const long MaxToModelIncreaseNm = 500_000;
    private const long MinHeightToModelNm = 1_000_000;
    private const long BuildPlateRadiusNm = 3_750_000;

    private const long AutoFirstLayerExpansionNm = 2_000_000;

    /// <summary>零顶距时 xy_min 的下限 0.1 mm。</summary>
    private const long ZeroGapXyMinNm = 100_000;

    /// <summary>支撑类型是否为树（<c>tree(auto)</c> / <c>tree(manual)</c>）。</summary>
    public static bool IsTree(string supportType) => supportType is "tree(auto)" or "tree(manual)";

    /// <summary>样式解析〔Lix：SupportParameters.hpp〕：与类型不配的显式样式先退回 default；default 时树类在"有自定义分层，或顶 Z 距为 0 且顶部界面层数 &gt; 0"时为 hybrid，否则为有机树；
    /// 普通类为 grid。</summary>
    public static SupportStyle ResolveStyle(string supportType, string supportStyle, long topZDistanceNm, int interfaceTopLayers, bool customLayering)
    {
        bool tree = IsTree(supportType);
        if (!tree && supportType is not ("normal(auto)" or "normal(manual)"))
        {
            return SupportStyle.Unknown;
        }

        string style = supportStyle;
        if ((style is "snug" or "grid" && tree) || (style is "tree_slim" or "tree_strong" or "tree_hybrid" or "organic" && !tree))
        {
            style = "default";
        }

        return style switch
        {
            "default" => tree
                ? (customLayering || (topZDistanceNm == 0 && interfaceTopLayers > 0) ? SupportStyle.Hybrid : SupportStyle.Organic)
                : SupportStyle.Grid,
            "grid" => SupportStyle.Grid,
            "snug" => SupportStyle.Snug,
            "tree_slim" => SupportStyle.TreeSlim,
            "tree_strong" => SupportStyle.TreeStrong,
            "tree_hybrid" => SupportStyle.Hybrid,
            "organic" => SupportStyle.Organic,
            _ => SupportStyle.Unknown,
        };
    }

    public static CommonSupportParameters DeriveCommon(SupportParameterInputs i)
    {
        ArgumentNullException.ThrowIfNull(i);
        long h = Positive(i.LayerHeightNm, nameof(i.LayerHeightNm));
        long l = Positive(i.SupportLineWidthNm, nameof(i.SupportLineWidthNm));
        SupportStyle style = ResolveStyle(i.SupportType, i.SupportStyleText, i.TopZDistanceNm, i.InterfaceTopLayers, i.ObjectHasCustomLayering);

        // 层数：顶部 max(0, n)；底部为负时取顶部。
        int nTop = Math.Max(0, i.InterfaceTopLayers);
        int nBot = Math.Max(0, i.InterfaceBottomLayers < 0 ? nTop : i.InterfaceBottomLayers);

        bool zeroTop = nTop > 0 && i.TopZDistanceNm == 0;
        bool zeroBot = nBot > 0 && (i.BottomZDistanceNm == 0 || i.TopZDistanceNm == 0);

        // 过渡层（树类）〔Lix：SupportParameters.hpp〕：可溶界面 + 非可溶基体且零间距时 min(n/2, 2)；界面耗材与基体不同且层数 > 1 时 1；否则 0。
        bool solubleOverBase = i.InterfaceFilament > 0 && i.InterfaceSoluble && (i.SupportFilament == 0 || !i.BaseSoluble);
        bool differentInterface = i.InterfaceFilament != 0 && i.InterfaceFilament != i.SupportFilament;
        int TransitionLayers(bool zeroGap, int n) => zeroGap && solubleOverBase ? Math.Min(n / 2, 2) : differentInterface && n > 1 ? 1 : 0;
        int trTop = IsTree(i.SupportType)
            ? TransitionLayers(zeroTop, nTop)
            : nTop == 0 ? 0 : (zeroTop && solubleOverBase) || differentInterface ? 2 : 1;
        int trBot = TransitionLayers(zeroBot, nBot);

        // 间距与层数：零间距为 0；有机树落在物体网格上，按 round(g / h) 层计（非负）。
        long gTop = zeroTop ? 0 : Math.Max(0, i.TopZDistanceNm);
        long gBot = zeroBot ? 0 : Math.Max(0, i.BottomZDistanceNm);
        int zt = (int)Rounding.HalfUp(gTop, h);
        int zb = (int)Rounding.HalfUp(gBot, h);

        double theta = Math.Min(i.ThresholdAngleDeg > 0 ? i.ThresholdAngleDeg + 1 : 30, 89);

        // 线距与密度：流线距 = 线宽按层高换算的线距；基体线距 = 间距 + 流线距。界面线距与密度按界面流〔Lix：SupportParameters.hpp〕；
        // 顶部、底部界面层数都为 0 时界面流同基体流，筏界面流取并回之前的值。
        long spacing = InfillSpacing.LineSpacingNm(l, h);
        long raftLi = i.InterfaceLineWidthNm > 0 ? i.InterfaceLineWidthNm : l;
        long li = nTop == 0 && nBot == 0 ? l : raftLi;
        long iSpacing = InfillSpacing.LineSpacingNm(li, h);
        long baseSpacing = i.BaseSpacingNm + spacing;
        double baseDensity = Math.Min(1.0, (double)spacing / baseSpacing);
        long topSpacing = (i.Ironing ? 0 : i.InterfaceSpacingNm) + iSpacing; // 熨烫时顶部界面实心〔Lix 3bd21e04：SupportParameters.hpp〕
        double topDensity = Math.Min(1.0, (double)iSpacing / topSpacing);
        long botSpacing = i.BottomInterfaceSpacingNm + iSpacing;
        double botDensity = Math.Min(1.0, (double)iSpacing / botSpacing);
        if (nTop == 0)
        {
            topSpacing = baseSpacing;
            topDensity = baseDensity;
        }

        // 写法〔Lix：SupportParameters.hpp〕：基体蜂窝照写；密度 > 0.95 或带护套（tree_support_wall_count > 0）为直线；否则支撑基体。
        SupportFillPattern basePattern = i.BasePattern == "honeycomb" ? SupportFillPattern.Honeycomb
            : baseDensity > 0.95 || i.TreeWallCount > 0 ? SupportFillPattern.Rectilinear : SupportFillPattern.SupportBase;
        SupportFillPattern interfacePattern = topDensity > 0.95 ? SupportFillPattern.Rectilinear : SupportFillPattern.SupportBase;
        double contactDensity = nTop > 0 ? topDensity : botDensity;
        SupportFillPattern contactPattern = i.InterfacePattern switch
        {
            "grid" => SupportFillPattern.Grid,
            "rectilinear_interlaced" => SupportFillPattern.Rectilinear,
            "spiralinset" => SupportFillPattern.SpiralInset, // 原版拼写〔Lix PrintConfig.cpp〕
            "concentric" => SupportFillPattern.Concentric,
            "auto" when i.InterfaceFilament > 0 && i.InterfaceSoluble => SupportFillPattern.Concentric,
            _ => contactDensity > 0.95 ? SupportFillPattern.Rectilinear : SupportFillPattern.SupportBase,
        };

        long minLayer = Math.Max(10_000, Math.Min(i.MinLayerHeightNm, h));

        // 双圈面积门限（mm²）：0 → 0.25·π·25；1 → 永不；≥ 2 → 全部。
        double doubleWall = i.TreeWallCount > 1 ? 0.0 : i.TreeWallCount == 0 ? 0.25 * 25.0 * Math.PI : double.PositiveInfinity;

        return new CommonSupportParameters(
            style, nTop, nBot, trTop, trBot, zeroTop, zeroBot, gTop, gBot, zt, zb, theta, i.DetectLineWidthNm, i.XyDistanceNm, i.FirstLayerGapNm,
            RemoveBridges: i.MaxBridgeLengthNm > 0,
            i.MaxBridgeLengthNm, i.SupportAngleDeg, i.SupportAngleDeg + 90, l, spacing, topSpacing, topDensity, botSpacing, botDensity,
            baseSpacing, baseDensity, basePattern, interfacePattern, contactPattern,
            CanMergeBaseAndInterface: i.SupportFilament == i.InterfaceFilament,
            minLayer,
            i.FirstLayerExpansionNm < 0 ? AutoFirstLayerExpansionNm : i.FirstLayerExpansionNm,
            i.FirstLayerLineWidthNm,
            doubleWall)
        {
            InterfaceLineWidthNm = li,
            InterfaceFlowSpacingNm = iSpacing,
            FlowSpacingMm = Walls.WallSpacing.LixSpacingF(l, h),
            InterfaceFlowSpacingMm = Walls.WallSpacing.LixSpacingF(li, h),
            RaftInterfaceFlowSpacingMm = Walls.WallSpacing.LixSpacingF(raftLi, h),
            RaftInterfaceLineWidthNm = raftLi,
            RaftInterfaceFlowSpacingNm = InfillSpacing.LineSpacingNm(raftLi, h),
        };
    }

    /// <summary>有机树参数。<paramref name="common"/> 为同一输入的 <see cref="DeriveCommon"/> 结果。截断与整数除法照原版；<c>min_feature_size</c> 照原版把百分数值直接按
    /// mm 缩放（25% → 25 mm），不按喷嘴换算〔Lix 3bd21e04 Support/TreeSupportCommon.hpp〕。</summary>
    public static OrganicTreeParameters DeriveOrganic(SupportParameterInputs i, CommonSupportParameters common)
    {
        ArgumentNullException.ThrowIfNull(i);
        ArgumentNullException.ThrowIfNull(common);
        long h = Positive(i.LayerHeightNm, nameof(i.LayerHeightNm));
        long l = common.LineWidthNm;
        long rb = Math.Max(0, i.BranchDiameterNm) / 2;
        long r0 = i.BambuTree
            ? Math.Clamp(i.TipDiameterNm, l, Math.Max(l, i.BranchDiameterNm)) / 2 // Bambu：不细于一条线、不粗于分枝
            : Math.Clamp(i.TipDiameterNm, 0, Math.Max(0, i.BranchDiameterNm)) / 2;

        // 角度截到 < 90°；慢角截到小于枝角〔Lix：TreeSupportCommon.hpp〕。移动上限截断为整数 nm。
        double branch = Math.Clamp(Rad(i.BranchAngleDeg), 0, (0.5 * Math.PI) - AngleEpsilon);
        double slow = Math.Clamp(Rad(i.AngleSlowDeg), 0, Math.Max(0, branch - AngleEpsilon));
        double diameterAngle = Math.Clamp(Rad(i.BranchDiameterAngleDeg), 0, (0.5 * Math.PI) - AngleEpsilon);
        long mf = (long)(Math.Tan(branch) * h);
        long ms = (long)(Math.Tan(slow) * h);

        long third = Math.Max(1, l / 3);
        long tipLayers = Math.Max(1, Math.Max((rb - r0) / third, rb / h));
        double dr = Math.Tan(diameterAngle) * h;

        // xy_min = min(xy, 0.5·最大外墙线宽)；零顶距时 xy_min ≥ 0.1 mm、xy ≥ xy_min（本物体）。
        long xy = i.XyDistanceNm;
        long xyMin = Math.Min(xy, i.MaxOuterWallLineWidthNm / 2);
        if (common.TopZeroGap)
        {
            xyMin = Math.Max(xyMin, ZeroGapXyMinNm);
            xy = Math.Max(xy, xyMin);
        }

        double drBp = Math.Min(Math.Tan(0.7) * h, 0.5 * l);
        long lBp = drBp > 0 ? (long)((BuildPlateRadiusNm - rb) / drBp) : 0;

        if (!(i.TopRatePercent > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(i), "tree_support_top_rate must be positive (S-SUP-002 3.1)");
        }

        long lc = (long)((l * 100.0 / i.TopRatePercent) + Math.Max((2 * r0) - l, 0));
        long dl = l + i.BranchDistanceNm;
        bool minXyMode = xy > xyMin;
        long ox = Math.Max(0, r0 - (l / 2)) + (minXyMode || i.BambuTree ? l / 2 : 0);
        long ex = TipExpansion(r0, l, ox);

        // 最小顶盖面积 1 mm²（SupportConfig.MinimumRoofAreaMm2，对齐 2.5.2 / Bambu）：尖端圆 π·r0² 不大于它，斜面不逐层强制成顶。
        double minRoof = i.InterfaceMinAreaMm2;
        bool forcedRoof = common.TopInterfaceLayers > 0 && (common.TopZeroGap || (Math.PI * r0 * r0 / 1e12) > minRoof);
        long feature = (long)(i.MinFeatureSizePercent / Walls.WallSpacing.ScalingFactor); // 原版 scaled<coord_t>(min_feature_size.value)，百分数当 mm

        return new OrganicTreeParameters(
            h, l, rb, r0, mf, ms, tipLayers, dr, MaxToModelIncreaseNm, CeilDiv(MinHeightToModelNm, h), !i.OnBuildPlateOnly,
            xy, xyMin, xy - xyMin, BuildPlateRadiusNm, drBp, lBp, common.TopGapLayers, common.BottomGapLayers, minRoof, feature,
            lc, dl, ox, ex, forcedRoof, i.ResolutionNm, Math.Max(1, i.TreeWallCount));
    }

    /// <summary>Bambu 版双圈门限（mm²）〔Bambu SupportParameters.hpp；SupportCommon.cpp 判 "门限 &gt; 0 且面积 &gt; 门限"〕：墙层数 &gt; 1 处处两圈（0）；= 1
    /// 永不（+∞）；−1（Bambu 的自动）与 0（Orca / U1 预设的自动）取直径 <paramref name="impactStrengthZ"/> 的圆面积，直径不大于 0 时永不。</summary>
    public static double BambuDoubleWallAreaMm2(int wallCount, double impactStrengthZ) =>
        wallCount > 1 ? 0.0
        : wallCount == 1 ? double.PositiveInfinity
        : impactStrengthZ > 0 ? 0.25 * impactStrengthZ * impactStrengthZ * Math.PI : double.PositiveInfinity;

    /// <summary>尖端区外扩量 e_x：从 0 起累加步长 s，循环条件"累计 + l/8 &lt; o_x"；s = min(累计 + 2l &gt; R_0 ? l/8 : c, o_x − 累计)，c = (R_0 &lt; l ? R_0/2
    /// : √(R_0² − (R_0 − l/2)²))。</summary>
    internal static long TipExpansion(long r0, long l, long ox)
    {
        long eighth = l / 8;
        if (eighth <= 0)
        {
            return 0;
        }

        long c = r0 < l ? r0 / 2 : (long)Math.Sqrt(((double)r0 * r0) - ((double)(r0 - (l / 2)) * (r0 - (l / 2))));
        long done = 0;
        while (done + eighth < ox)
        {
            long step = Math.Min(done + (2 * l) > r0 ? eighth : c, ox - done);
            if (step <= 0)
            {
                break;
            }

            done += step;
        }

        return done;
    }

    private static double Rad(double deg) => deg * Math.PI / 180.0;

    private static long CeilDiv(long a, long b) => (a + b - 1) / b;

    private static long Positive(long v, string name) =>
        v > 0 ? v : throw new ArgumentOutOfRangeException(name, "must be positive (D-SUP-001 1.1)");
}
