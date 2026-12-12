using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.GCode;

/// <summary>z_hop 的抬升方式（<c>z_hop_types</c> 的取值）。</summary>
internal enum ZHopType
{
    Normal,
    Slope,
    Spiral,
    Auto,
}

/// <summary><c>retract_lift_enforce</c>（"On surfaces"）：回抽时在哪些表面上允许抬升〔Lix PrintConfig.cpp、GCode.cpp〕。</summary>
internal enum LiftEnforce
{
    AllSurfaces,
    TopOnly,
    BottomOnly,
    TopAndBottom,
}

/// <summary>
/// 一个逻辑耗材在写出时用到的生效配置（耗材覆盖键已合并到按头值上）。
/// 全部长度为内核 nm；速度 mm/s；温度 °C；百分比已换算为比例。由 <c>WriterSettingsBuilder</c> 从 P8 的声明键 ConfigView 构造，
/// 计算代码只读本类型，便于测试。
/// </summary>
internal sealed record FilamentSettings
{
    public required long DiameterNm { get; init; }

    /// <summary><c>filament_flow_ratio</c>（k_fil）。</summary>
    public required double FlowRatio { get; init; }

    public double? TopSurfaceFlowRatio { get; init; }

    public double? IroningSpeedMmS { get; init; }

    /// <summary><c>filament_max_volumetric_speed</c>，mm³/s。</summary>
    public required double MaxVolumetricSpeed { get; init; }

    /// <summary>自适应体积流量拟合的 6 个系数（<c>filament_adaptive_volumetric_speed</c> 开且 <c>volumetric_speed_coefficients</c> 恰为 6 个不全为 0
    /// 的数）；null 时不拟合。只用于速度为 0 时取体积流量上限。</summary>
    public double[]? VolumetricSpeedCoefficients { get; init; }

    public required long NozzleDiameterNm { get; init; }

    public long SkirtWidthNm { get; init; }

    public long BridgeLineWidthNm { get; init; }

    public long InnerWallWidthNm { get; init; }

    /// <summary><c>outer_wall_line_width</c> 按本耗材所在头换算（nm，0 → line_width → 自动）：变线宽外墙段按 Bambu 悬垂程度分档时用的名义线宽（Bambu 两档偏置按
    /// <c>ext_perimeter_flow.width()</c>，不按逐段线宽）；0 表示未读。</summary>
    public long OuterWallWidthNm { get; init; }

    public required long RetractLengthNm { get; init; }

    public required double RetractSpeed { get; init; }

    public required double DeretractSpeed { get; init; }

    public required long RetractMinTravelNm { get; init; }

    public required bool RetractWhenChangingLayer { get; init; }

    public required long RetractRestartExtraNm { get; init; }

    public required long RetractRestartExtraToolchangeNm { get; init; }

    public required long RetractLengthToolchangeNm { get; init; }

    public required bool Wipe { get; init; }

    public required long WipeDistanceNm { get; init; }

    public double RetractBeforeWipe { get; init; }

    public double RetractAfterWipe { get; init; }

    public required long ZHopNm { get; init; }

    public required ZHopType ZHopType { get; init; }

    public int SpiralSegments { get; init; } = TravelPlanner.SpiralSegments;

    public double TravelSlopeRad { get; init; } = TravelPlanner.DefaultSlopeRad;

    public LiftEnforce LiftEnforce { get; init; } = LiftEnforce.AllSurfaces;

    public required long RetractLiftAboveNm { get; init; }

    public required long RetractLiftBelowNm { get; init; }

    public long ZOffsetNm { get; init; }

    public required int NozzleTemperature { get; init; }

    public required int NozzleTemperatureInitialLayer { get; init; }

    public required int NozzleTemperatureRangeHigh { get; init; }

    public required string FilamentType { get; init; }

    public required double Density { get; init; }

    public required double Cost { get; init; }

    public FilamentCooling? Cooling { get; init; }

    /// <summary>本耗材的压力提前：<c>enable_pressure_advance</c> 开时为 <c>pressure_advance</c>（按耗材所在头的变体列），关时为 null；负值不写〔Lix GCodeWriter.cpp〕。</summary>
    public double? PressureAdvance { get; init; }

    public int PressureAdvanceIndex { get; init; }

    public AdaptivePressureAdvanceSettings? AdaptivePressureAdvance { get; init; }

    public FilamentCooling CoolingOrThrow() =>
        Cooling ?? throw new InvalidOperationException("cooling settings requested for a filament this job does not use");
}

/// <summary>一个已用逻辑耗材的冷却设置。百分比已 HalfUp 取整为 0–100 的整数，时间单位 s，速度 mm/s。悬垂 / 桥接风扇（C 组）未实现，不预留字段。</summary>
internal sealed record FilamentCooling
{
    /// <summary>`slow_down_for_layer_cooling`。</summary>
    public required bool SlowDownForLayerCooling { get; init; }

    public bool DontSlowDownOuterWall { get; init; }

    /// <summary>`overhang_threshold_participating_cooling` 的百分数（0、10、25、50、75、95 / 100；缺键 95 桥接档），见 <see cref="Config.OverhangCoolingThreshold"/>。</summary>
    public int OverhangCoolingThresholdPercent { get; init; } = Config.OverhangCoolingThreshold.Default;

    /// <summary>`slow_down_layer_time`（s）：降速阈值候选，也是风扇插值下端 a。</summary>
    public required double SlowDownLayerTimeS { get; init; }

    public required double SlowDownMinSpeed { get; init; }

    /// <summary>`close_fan_the_first_x_layers`：层号小于它时两路风扇都为 0。</summary>
    public required int CloseFanFirstLayers { get; init; }

    /// <summary>`fan_min_speed`（%）。</summary>
    public required int FanMinPercent { get; init; }

    /// <summary>`fan_max_speed`（%）。</summary>
    public required int FanMaxPercent { get; init; }

    /// <summary>`fan_cooling_layer_time`（s）：风扇插值上端 b。</summary>
    public required double FanCoolingLayerTimeS { get; init; }

    public required int AuxFanPercent { get; init; }

    public bool EnableOverhangBridgeFan { get; init; }

    /// <summary>`overhang_fan_speed`（%）。</summary>
    public int OverhangFanPercent { get; init; }

    /// <summary>`overhang_fan_threshold`（%，0 / 10 / 25 / 50 / 75 / 95）。</summary>
    public int OverhangFanThresholdPercent { get; init; }

    public int InternalBridgeFanPercent { get; init; } = -1;

    public bool ReduceFanStopStartFreq { get; init; } = true;

    public int FullFanSpeedLayer { get; init; }

    /// <summary>`initial_layer_fan_speed`（%；−1 关闭；MC-2 第 3 款）。</summary>
    public int InitialLayerFanPercent { get; init; } = -1;

    public int SupportInterfaceFanPercent { get; init; } = -1;

    /// <summary>`ironing_fan_speed`（%；−1 不切换；MC-2 第 5 款）。</summary>
    public int IroningFanPercent { get; init; } = -1;
}

/// <summary>写出器的全局生效配置。速度 mm/s，加速度 mm/s²。</summary>
/// <summary>螺旋花瓶的写出设置（原版按 float 计算，这里照存 float）。</summary>
internal sealed record SpiralSettings
{
    /// <summary><c>spiral_mode_smooth</c>：XY 向上一层插值。</summary>
    public required bool Smooth { get; init; }

    /// <summary><c>spiral_mode_max_xy_smoothing</c> 的数值；<see cref="MaxXySmoothingPercent"/> 为真时是当前头喷嘴直径的百分比。</summary>
    public required double MaxXySmoothing { get; init; }

    public required bool MaxXySmoothingPercent { get; init; }

    public required float StartingFlowRatio { get; init; }

    public required float FinishingFlowRatio { get; init; }

    /// <summary><c>resolution</c>（mm）：最小段长 max(EPSILON, 2·resolution)。</summary>
    public required float Resolution { get; init; }

    public required int BottomShellLayers { get; init; }

    public required int SkirtHeight { get; init; }

    public required bool InfiniteSkirt { get; init; }

    public required bool HasBrim { get; init; }
}

internal sealed record WriterSettings
{
    public required IReadOnlyList<FilamentSettings> Filaments { get; init; }

    /// <summary>按角色的基准速度（第 1 层起）；缺项表示该角色 M4 不出现。</summary>
    public required IReadOnlyDictionary<ExtrusionRole, double> RoleSpeed { get; init; }

    public required IReadOnlyDictionary<ExtrusionRole, double> RoleSpeedFirstLayer { get; init; }

    /// <summary>首几层过渡墙类的起点 v₀：<c>initial_layer_speed</c> 的原始值。</summary>
    public required double InitialLayerSpeed { get; init; }

    /// <summary>首几层过渡其余角色（含 Brim）的起点 v₀：<c>initial_layer_infill_speed</c> 的原始值。</summary>
    public required double InitialLayerInfillSpeed { get; init; }

    public required double SkirtSpeed { get; init; }

    public bool EnableOverhangSpeed { get; init; }

    /// <summary>小周长墙速度（mm/s）〔Lix GCode.cpp〕：<c>small_perimeter_speed</c>（百分比相对 <c>outer_wall_speed</c>），为 0 时取其 50%。只用于 P7 标了 <see
    /// cref="Paths.ExtrusionPath.SmallPerimeter"/> 的墙路径的外墙、内墙段。</summary>
    public double SmallPerimeterSpeed { get; init; }

    /// <summary>小面积流量补偿的模型：全局开关 <c>small_area_infill_flow_compensation</c> 为 1 且模型非空时才有〔Lix GCode.cpp〕，物体与区域的写出设置沿用全局的这一份。</summary>
    public SmallAreaFlowCompensator? SmallAreaFlow { get; init; }

    public SmallAreaFlowGate SmallAreaFlowGate { get; init; }

    public bool ThickBridges { get; init; }

    /// <summary><c>bridge_flow</c>（区域键，取全局值）：Overhang wall 段的截面按它换算（厚桥线径 × √r，否则保持线距截面 × r），不作流量系数。</summary>
    public double BridgeFlowRatio { get; init; } = 1;

    public int PartFanMinPwmPercent { get; init; }

    /// <summary>`auxiliary_fan`：为假时不写第二路风扇（MC-2 第 7 款）。</summary>
    public bool AuxiliaryFan { get; init; } = true;

    /// <summary>打印中排气扇速度（%）：<c>support_air_filtration</c> 开且某个用到的耗材 <c>activate_air_filtration</c> 与
    /// <c>activate_air_filtration_during_print</c> 都开时取这些耗材 <c>during_print_exhaust_fan_speed</c> 的最大值，否则 null〔Lix
    /// GCode.cpp〕。</summary>
    public int? ExhaustFanDuringPrint { get; init; }

    public int? ExhaustFanOnCompletion { get; init; }

    /// <summary>腔温（°C）：用到的耗材中有 <c>activate_chamber_temp_control</c> 开、且 <c>chamber_temperature</c> 的最大值大于 0 时取该最大值，否则 null〔Lix GCode.cpp〕。</summary>
    public int? ChamberTemperature { get; init; }

    public bool SingleExtruderMultiMaterial { get; init; }

    /// <summary>多头预热预冷：<c>enable_pre_heating</c> 开时为各头升降温速率与各耗材预冷温度、预热温差，否则 null〔Lix GCode.cpp、GCodeProcessor.cpp〕。</summary>
    public PreHeatingSettings? PreHeating { get; init; }

    /// <summary>外墙共振规避：<c>resonance_avoidance</c> 开时为 (min, max)（mm/s），否则 null〔Lix GCode.cpp〕。</summary>
    public (double Min, double Max)? ResonanceAvoidance { get; init; }

    /// <summary><c>manual_filament_change</c>：引擎写的换刀行改为注释 <c>; MANUAL_TOOL_CHANGE T{n}</c>，模板里的 <c>T</c> 不算引擎换刀，初始换刀不求值换刀模板〔Lix
    /// GCodeWriter.cpp、GCode.cpp〕。</summary>
    public bool ManualFilamentChange { get; init; }

    public bool OozePrevention { get; init; }

    public bool ToolChangeTemperatureWait { get; init; }

    public double FanSpeedupTimeS { get; init; }

    /// <summary>`fan_kickstart`（s；≤ 0 不起转脉冲）（MC-6）。</summary>
    public double FanKickstartS { get; init; }

    /// <summary>`fan_speedup_overhangs`：只提前悬垂段的升风扇（MC-6）。</summary>
    public bool FanSpeedupOverhangs { get; init; }

    public SpeedTable? OverhangSpeeds { get; init; }

    public required int SlowDownLayers { get; init; }

    public int RaftLayers { get; init; }

    /// <summary>按角色的流量系数 k_role（缺项为 1）。</summary>
    public required IReadOnlyDictionary<ExtrusionRole, double> RoleFlow { get; init; }

    public required double PrintFlowRatio { get; init; }

    public required double FirstLayerFlowRatio { get; init; }

    public bool OtherFlowRatios { get; init; }

    public IReadOnlyDictionary<ExtrusionRole, double> GatedFlowRatios { get; init; } = new Dictionary<ExtrusionRole, double>();

    /// <summary><c>first_layer_flow_ratio</c> 的原值（开关为假时 <see cref="FirstLayerFlowRatio"/> 取 1）。</summary>
    public double FirstLayerFlowRatioRaw { get; init; } = 1.0;

    public required double TravelSpeed { get; init; }

    public required double TravelSpeedFirstLayer { get; init; }

    public required double TravelSpeedZ { get; init; }

    /// <summary>按角色的加速度（第 1 层起，已解析百分比与 0 → default，整数 mm/s²）。</summary>
    public required IReadOnlyDictionary<ExtrusionRole, int> RoleAccel { get; init; }

    public required int DefaultAccel { get; init; }

    public required int FirstLayerAccel { get; init; }

    public required int TravelAccel { get; init; }

    public required int TravelAccelFirstLayer { get; init; }

    public IReadOnlyList<int> AccelCapByHead { get; init; } = [];

    public int? FirmwareMaxAccel { get; init; }

    public int HeaderAccelFirstLayer { get; init; }

    public int HeaderAccelSecondLayer { get; init; }

    public int ShortTravelOuterAccel { get; init; }

    public int ShortTravelOverhangAccel { get; init; }

    /// <summary>加加速度〔Lix GCode.cpp〕：各键的原值（未封顶）；<c>default_jerk</c> ≤ 0 时整项不写。缺键取原版缺省。物体类键，逐物体生效。</summary>
    public JerkSettings Jerk { get; init; } = JerkSettings.Off;

    public IReadOnlyList<double> JerkCapByHead { get; init; } = [];

    public required bool AccelToDecelEnable { get; init; }

    public bool GcodeComments { get; init; }

    public bool ThumbnailsRequested { get; init; }

    /// <summary><c>thumbnails</c> 的原文（W-GC-007 消息用）。</summary>
    public string ThumbnailsText { get; init; } = "";

    public required double AccelToDecelFactor { get; init; }

    public double? RammingPressureAdvance { get; init; }

    /// <summary><c>enable_filament_ramming</c>（缺键取原版缺省开）：开时每次塔卸料在卸料后的线宽行之后写 <c>; Ramming start</c> / <c>; Ramming end</c> 两行注释〔Lix
    /// WipeTower2.cpp〕。冷却管回抽、冷却、停放三段只在单头多料时起作用，不实现。</summary>
    public bool EnableFilamentRamming { get; init; }

    public required bool RoleBasedWipeSpeed { get; init; }

    public bool WipeOnLoops { get; init; }

    public bool WipeInward { get; init; }

    /// <summary><c>wipe_inward_distance</c> 的数值（区域键，缺键取原版缺省 50%）：<see cref="WipeInwardDistancePercent"/> 时为外墙线宽的百分数，否则 mm。</summary>
    public double WipeInwardDistance { get; init; } = 50;

    /// <summary><c>wipe_inward_distance</c> 为百分比。</summary>
    public bool WipeInwardDistancePercent { get; init; } = true;

    public int WallLoops { get; init; }

    public required double WipeSpeed { get; init; }

    public required bool ReduceInfillRetraction { get; init; }

    public bool ReduceCrossingWall { get; init; }

    public bool ByObjectEndLift { get; init; }

    public CrossingDetour MaxTravelDetour { get; init; }

    public required bool ExcludeObject { get; init; }

    public required bool LabelObjects { get; init; }

    public bool ObjectSegments => ExcludeObject || LabelObjects;

    public required bool EnablePrimeTower { get; init; }

    public required int BedTemperatureOtherLayers { get; init; }

    public int BedTemperatureInitialLayer { get; init; }

    public required long NozzleHeightNm { get; init; }

    public required long PrintableHeightNm { get; init; }

    public required SlicerNet.Core.Geo.BoundingBox2 PrintableAreaBed { get; init; }

    /// <summary>各头可打印范围：螺旋抬升按当前头的区域判、进塔绕行用各头区域的交、写完后按头查挤出范围与限高。未配置时为 <see cref="Pipeline.Stages.ExtruderAreas.None"/>，一切照 <see
    /// cref="PrintableAreaBed"/>。</summary>
    public Pipeline.Stages.ExtruderAreas ExtruderAreas { get; init; } = Pipeline.Stages.ExtruderAreas.None;

    public SlicerNet.Core.Geo.BoundingBox2 SharedAreaBed => ExtruderAreas.Shared(PrintableAreaBed);

    public SpiralSettings? Spiral { get; init; }

    public bool EnableArcFitting { get; init; }

    public bool ArcsOn => EnableArcFitting && Spiral is null;

    public double ExtrusionRateSlope { get; init; }

    public double ExtrusionRateSlopeSegmentLength { get; init; } = 3;

    public bool ExtrusionRateSmoothingExternalOnly { get; init; }

    /// <summary>逻辑耗材 → 物理头（0 起，来自 <c>filament_map</c>）；为空时按恒等映射（测试设置）。</summary>
    public IReadOnlyList<int> FilamentHeads { get; init; } = [];

    /// <summary>逻辑耗材 <paramref name="f"/> 所在的物理头（0 起）。</summary>
    public int Head(FilamentId f) => f.Value < FilamentHeads.Count ? FilamentHeads[f.Value] : f.Value;

    public long ZOffsetNm { get; init; }

    public IReadOnlyList<SlicerNet.Core.Geo.Point2> HeadOffsets { get; init; } = [];

    public SlicerNet.Core.Geo.Point2 HeadOffset(FilamentId f)
    {
        int h = Head(f);
        return h >= 0 && h < HeadOffsets.Count ? HeadOffsets[h] : default;
    }

    public FilamentSettings Filament(FilamentId f)
    {
        FilamentSettings fil = f.Value >= 0 && f.Value < Filaments.Count ? Filaments[f.Value] : throw new ArgumentOutOfRangeException(nameof(f));
        return Calib?.RetractLengthNm is long r && r != fil.RetractLengthNm ? fil with { RetractLengthNm = r } : fil;
    }

    public CalibState? Calib { get; init; }
}

internal sealed record AdaptivePressureAdvanceSettings(bool Overhangs, double Bridges, string Model);

public sealed record JerkSettings(double Default, double InitialLayer, double OuterWall, double InnerWall, double TopSurface, double Infill, double Travel, double InitialLayerTravel)
{
    public static readonly JerkSettings Off = new(0, 9, 9, 9, 9, 9, 12, 12);

    /// <summary>挤出路径的加加速度〔Lix GCode.cpp〕：<c>default_jerk</c> ≤ 0 时为 0（不写）；首层且 <c>initial_layer_jerk</c> &gt; 0 取它；否则依次为外墙、内墙、顶面、填充（原版
    /// <c>is_infill</c>），各键 &gt; 0 时取用；都不中取 <c>default_jerk</c>。</summary>
    public double Extrusion(Model.ExtrusionRole role, bool firstLayer)
    {
        if (!(Default > 0))
        {
            return 0;
        }

        if (firstLayer && InitialLayer > 0)
        {
            return InitialLayer;
        }

        if (OuterWall > 0 && role == Model.ExtrusionRole.OuterWall)
        {
            return OuterWall;
        }

        if (InnerWall > 0 && role == Model.ExtrusionRole.InnerWall)
        {
            return InnerWall;
        }

        if (TopSurface > 0 && role == Model.ExtrusionRole.TopSurface)
        {
            return TopSurface;
        }

        if (Infill > 0 && role is Model.ExtrusionRole.Bridge or Model.ExtrusionRole.InternalBridge or Model.ExtrusionRole.SparseInfill
            or Model.ExtrusionRole.InternalSolidInfill or Model.ExtrusionRole.TopSurface or Model.ExtrusionRole.BottomSurface or Model.ExtrusionRole.Ironing)
        {
            return Infill;
        }

        return Default;
    }

    /// <summary>空驶的加加速度〔Lix GCode.cpp〕：<c>default_jerk</c> ≤ 0 时为 0。首层取 <c>initial_layer_travel_jerk</c>（&gt; 0
    /// 时）；其他层到外墙或悬垂外墙的短空驶（<paramref name="shortToOuter"/>）取 <c>outer_wall_jerk</c>，否则取 <c>travel_jerk</c>；不取用时为 0（不写）。</summary>
    public double TravelTo(bool firstLayer, bool shortToOuter)
    {
        if (!(Default > 0))
        {
            return 0;
        }

        if (firstLayer)
        {
            return InitialLayerTravel > 0 ? InitialLayerTravel : 0;
        }

        if (shortToOuter)
        {
            return OuterWall > 0 ? OuterWall : 0;
        }

        return Travel > 0 ? Travel : 0;
    }

    public double HeaderFirstLayer => Default > 0 && InitialLayer > 0 ? InitialLayer : 0;

    public double HeaderSecondLayer => Default > 0 && InitialLayer > 0 ? Default : 0;
}
