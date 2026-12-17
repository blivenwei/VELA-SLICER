using System;
using System.Collections.Generic;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 一个逻辑耗材的塔 / 换刀专用生效配置（<see cref="FilamentSettings"/> 未覆盖的键）。
/// 体积 mm³、流量 mm³/s 保留配置的 binary64 值，使用时取精确有理值。
/// </summary>
internal sealed record TowerFilamentSettings
{
    /// <summary><c>filament_minimal_purge_on_wipe_tower</c>，mm³。</summary>
    public required double MinimalPurgeOnWipeTowerMm3 { get; init; }

    /// <summary><c>filament_multitool_ramming</c>。</summary>
    public required bool MultitoolRamming { get; init; }

    /// <summary><c>filament_multitool_ramming_volume</c>，mm³。</summary>
    public required double MultitoolRammingVolumeMm3 { get; init; }

    /// <summary><c>filament_multitool_ramming_flow</c>，mm³/s。</summary>
    public required double MultitoolRammingFlowMm3S { get; init; }

    /// <summary><c>idle_temperature</c>，°C；0 表示按 <c>standby_temperature_delta</c>。</summary>
    public required int IdleTemperatureC { get; init; }

    /// <summary>
    /// 标定表 materials 块给本耗材的停放温度（°C，标定生效时）：换出降温行取它，先于 <see cref="IdleTemperatureC"/> 与
    /// <c>standby_temperature_delta</c>〔Core GCode.cpp OozePrevention::pre_toolchange〕；null 为没有。
    /// </summary>
    public double? MaterialParkedC { get; init; }

    /// <summary><c>filament_soluble</c>：下一塔层有涉及可溶耗材的换刀时，本层稀疏区改实心〔Lix：WipeTower2.cpp layer_has_soluble_toolchange〕。</summary>
    public bool Soluble { get; init; }

    /// <summary><c>filament_is_support</c>：收尾段排在第一次换入"墙耗材"（非可溶、非支撑）的换刀之后〔Lix：WipeTower2.cpp〕。</summary>
    public bool IsSupport { get; init; }

    /// <summary><c>filament_tower_ironing_area</c>，mm²：起擦方形螺旋的面积〔Lix：WipeTower2.cpp spiral_flat_ironing〕；缺键取原版缺省 4。</summary>
    public double TowerIroningAreaMm2 { get; init; } = 4.0;

    /// <summary>
    /// 稀疏层合并的层上限：耗材所在头（<c>filament_map</c>）的 <c>max_layer_height</c>，0 取 0.75 × 该头喷嘴，nm〔Lix 3bd21e04：WipeTower2.cpp〕。
    /// 只在合并开启时读，否则为 0。
    /// </summary>
    public long MaxLayerHeightNm { get; init; }

    /// <summary><c>filament_adhesiveness_category</c>：普通塔按类别分块；缺键取原版缺省 100。</summary>
    public int AdhesivenessCategory { get; init; } = 100;

    /// <summary><c>filament_colour</c>（'#RRGGBB'）：深色换浅色用；只在该功能打开时读取，否则 null。</summary>
    public string? Colour { get; init; }
}

/// <summary>
/// 塔接口层设置（<c>enable_tower_interface_features</c> = 1 时读）：按耗材的接口温度（<c>filament_tower_interface_print_temp</c>，
/// −1 取 <c>nozzle_temperature_range_high</c>〔Lix：WipeTower2.cpp〕；≤ 0 为不改温度）、冲刷加长（<c>filament_tower_interface_purge_volume</c>，mm 线材）、
/// 预挤出距离与长度（<c>filament_tower_interface_pre_extrusion_dist</c> / <c>_length</c>，nm），以及 <c>enable_tower_interface_cooldown_during_tower</c>。
/// </summary>
internal sealed record TowerInterfaceSettings(int[] TempC, double[] PurgeLengthMm, long[] PreDistNm, long[] PreLengthNm, bool Cooldown);

/// <summary>一个物体的物体 brim 设置：<c>brim_type</c> ≠ <c>no_brim</c>、是否 <c>auto_brim</c>、<c>brim_width</c>、<c>brim_object_gap</c>（nm）。</summary>
internal readonly record struct ObjectBrimSettings(bool Enabled, bool Auto, long WidthNm, long GapNm);

/// <summary>
/// P7t 的生效配置。由阶段包装从声明键 ConfigView 构造；计算代码只读本类型。长度 nm，速度 mm/s，温度 °C，百分比保留原值（例 120 表示 120%）。
/// </summary>
internal sealed record ToolChangeSettings
{
    /// <summary>写出器的按耗材设置（挤出换算、喷嘴直径、回抽、温度、耗材类型）；下标 = 逻辑耗材号。</summary>
    public required IReadOnlyList<FilamentSettings> Filaments { get; init; }

    /// <summary>塔专用按耗材设置；与 <see cref="Filaments"/> 等长。</summary>
    public required IReadOnlyList<TowerFilamentSettings> TowerFilaments { get; init; }

    public required bool EnablePrimeTower { get; init; }

    /// <summary>
    /// <c>wipe_tower_x</c>、<c>wipe_tower_y</c>（所选盘的元素，盘内坐标 mm，与物体同一坐标系）：首层墙外形包围盒最小点。
    /// 只在用到擦拭塔时读取（<see cref="WipeTowerPosition.TowerBuilt"/>）；不建塔时为 null，用到即内部错误（<see cref="TowerXMm"/>）。
    /// </summary>
    public required double? WipeTowerXMm { get; init; }

    public required double? WipeTowerYMm { get; init; }

    /// <summary><c>wipe_tower_rotation_angle</c>（度）：塔绕放置点旋转（<see cref="TowerRotation"/>）。</summary>
    public double TowerRotationDeg { get; init; }

    public ToolOrderSettings ToolOrder { get; init; } = ToolOrderSettings.None;

    /// <summary>塔位 X；未读取（不建塔）时为内部错误（70）。</summary>
    internal double TowerXMm => WipeTowerXMm ?? throw new InvalidOperationException("wipe tower position used but not read: no tower is built (D-CFG-001 2.9 item 6)");

    /// <summary>塔位 Y；同 <see cref="TowerXMm"/>。</summary>
    internal double TowerYMm => WipeTowerYMm ?? throw new InvalidOperationException("wipe tower position used but not read: no tower is built (D-CFG-001 2.9 item 6)");

    /// <summary><c>prime_volume</c>，mm³。</summary>
    public required double PrimeVolumeMm3 { get; init; }

    /// <summary>
    /// <c>prime_tower_brim_width</c>（nm）。<see cref="PrimeTowerBrimAuto"/> 为真时为自动宽度的上界 8 mm，P7t 定塔高后按实际值换（<see cref="TowerFootprint.BrimWidthNm"/>）。
    /// </summary>
    public required long PrimeTowerBrimWidthNm { get; init; }

    /// <summary><c>prime_tower_brim_width</c> &lt; 0：塔 brim 宽度按塔高自动求〔Lix：WipeTower2.cpp〕。</summary>
    public bool PrimeTowerBrimAuto { get; init; }

    /// <summary><c>prime_tower_width</c>（nm，W₀）。</summary>
    public required long PrimeTowerWidthNm { get; init; }

    /// <summary>全部已配置物理头的最大喷嘴直径（nm）：w_max 的来源。</summary>
    public required long ConfiguredNozzleMaxNm { get; init; }

    /// <summary>墙缺口：<c>prime_tower_skip_points</c> 与 <c>wipe_tower_wall_gap</c> 都为真。默认关（测试工厂不设时墙闭合）。</summary>
    public bool WallGap { get; init; }

    /// <summary><c>enable_arc_fitting</c>：塔墙按原版 generate_path 做圆弧拟合〔Lix WipeTower2.cpp〕。默认关。</summary>
    public bool ArcFitting { get; init; }

    public required bool BrimChamfer { get; init; }

    public required long BrimChamferMaxWidthNm { get; init; }

    public required TowerOutlineSettings Outline { get; init; }

    /// <summary><c>ramming_line_width_ratio</c>（ρ）。</summary>
    public required double RammingLineWidthRatio { get; init; }

    /// <summary><c>wipe_tower_extra_spacing</c>，百分比。</summary>
    public required double WipeTowerExtraSpacingPercent { get; init; }

    public required long WipeTowerBridgingNm { get; init; }

    public required double WipeTowerMaxPurgeSpeed { get; init; }

    /// <summary><c>wipe_tower_extra_flow</c>，百分比；只用于 W-TC-008（塔挤出一律不乘）。</summary>
    public required double WipeTowerExtraFlowPercent { get; init; }

    public required double InitialLayerSpeed { get; init; }

    /// <summary><c>sparse_infill_speed</c>（mm/s，写出器同一份，第 0 头）：冲刷目标速度 T 的上限之一。≤ 0 时按 80 取〔Lix WipeTower2.cpp〕。</summary>
    public required double SparseInfillSpeed { get; init; }

    public required double TravelSpeed { get; init; }

    /// <summary><c>inner_wall_speed</c>（mm/s，写出器同一份，第 0 头）：收尾段墙速度的上限之一（非首层）。≤ 0 时按 80 取〔Lix WipeTower2.cpp〕。</summary>
    public double InnerWallSpeed { get; init; }

    /// <summary>
    /// 按耗材的塔速度：各耗材所在头的 <c>initial_layer_speed</c>、<c>sparse_infill_speed</c>、<c>travel_speed</c>、<c>inner_wall_speed</c>〔Lix：WipeTower2.cpp 按耗材所在头取〕。
    /// 为空或耗材越界时取上面四项（头 0）。
    /// </summary>
    public IReadOnlyList<TowerHeadSpeeds> HeadSpeeds { get; init; } = [];

    /// <summary>耗材 <paramref name="f"/> 的首层速度；为 0 时按 30〔Lix WipeTower2.cpp〕。</summary>
    public double InitialLayerSpeedOf(FilamentId f) => (f.Value < HeadSpeeds.Count ? HeadSpeeds[f.Value].InitialLayer : InitialLayerSpeed) is var v && v == 0 ? 30 : v;

    /// <summary>耗材 <paramref name="f"/> 的内墙速度（收尾段墙；≤ 0 由调用方按 80）。</summary>
    public double InnerWallSpeedOf(FilamentId f) => f.Value < HeadSpeeds.Count ? HeadSpeeds[f.Value].InnerWall : InnerWallSpeed;

    /// <summary>耗材 <paramref name="f"/> 的稀疏填充速度。</summary>
    public double SparseInfillSpeedOf(FilamentId f) => f.Value < HeadSpeeds.Count ? HeadSpeeds[f.Value].SparseInfill : SparseInfillSpeed;

    /// <summary>耗材 <paramref name="f"/> 的空移速度。</summary>
    public double TravelSpeedOf(FilamentId f) => f.Value < HeadSpeeds.Count ? HeadSpeeds[f.Value].Travel : TravelSpeed;

    /// <summary><c>layer_height</c>（末层 CP 块的假想塔层）。</summary>
    public required long LayerHeightNm { get; init; }

    public required int StandbyTemperatureDelta { get; init; }

    /// <summary><c>delta_temperature</c>：预热温度 = T_p + δ，钳在 [0, <c>nozzle_temperature_range_high</c>]。</summary>
    public int DeltaTemperature { get; init; }

    public required bool OozePrevention { get; init; }

    /// <summary><c>wait_for_temp_on_wipe_tower</c>：塔换刀延后到塔旁停靠等温；缺键取原版缺省 0。</summary>
    public bool WaitForTempOnWipeTower { get; init; }

    /// <summary>
    /// <c>tool_change_on_wipe_tower</c>：原版取 1 时换刀前一律抬升空移进塔再发换刀〔Lix GCode.cpp〕。本引擎本来一律进塔，取值不改变输出；
    /// 照读，缺键取原版缺省 0，读不出判不支持。
    /// </summary>
    public bool ToolChangeOnWipeTower { get; init; }

    /// <summary>
    /// 塔接口层（<c>enable_tower_interface_features</c> = 1）：有换刀的塔层为接口层，照原版改冲刷、温度与下一层稀疏区速度〔Lix 3bd21e04：WipeTower2.cpp〕；
    /// 开关关闭时为 null，不读各子键。
    /// </summary>
    public TowerInterfaceSettings? TowerInterface { get; init; }

    /// <summary>料架起挤（<c>u1tco_dock_prime</c> = 1）：只在无塔时生效（有塔时忽略）。闸门（<see cref="TowerlessGate.DockPrimeOpen"/>）关闭时恒为假。</summary>
    public bool DockPrime { get; init; }

    /// <summary>
    /// 按头层高下的塔片稀疏化：不换刀的物体网格层，上下塔片能在 <see cref="TowerThinning.BridgeNm"/> 内接上时不出塔片〔Lix 3bd21e04：ToolOrdering.cpp〕。
    /// null 时不做（没有按头层高、平滑延时摄影、单挤出机多材料或缠绕检测）。
    /// </summary>
    public TowerThinning? TowerThin { get; init; }

    /// <summary>分道塔（<c>u1tco_lane_tower</c> = 1）的参数；开关关闭时为 null。计划可用时分道塔代替经典塔，否则照原版退回经典塔。</summary>
    public Lane.LaneSettings? Lane { get; init; }

    /// <summary>
    /// 塔跳过稀疏层：<c>wipe_tower_no_sparse_layers</c> 开、不是平滑延时摄影、不开缠绕检测〔Lix 3bd21e04：WipeTower.cpp wipe_tower_sparse_layers_skipped〕。
    /// 为真时只打首层与有换刀的塔层，塔层 Z 逐层压缩。
    /// </summary>
    public bool SparseLayersSkipped { get; init; }

    /// <summary>
    /// 塔合并稀疏层：<c>wipe_tower_sparse_layers_combination</c> 开、不跳稀疏层、不是平滑延时摄影、不开缠绕检测〔Lix 3bd21e04：WipeTower.cpp wipe_tower_sparse_layers_combined〕。
    /// 为真时每段连续的无换刀塔层只在末层打一次，片厚为段内片厚之和（受层上限约束）。
    /// </summary>
    public bool SparseLayersCombined { get; init; }

    /// <summary>
    /// 缠绕检测强制的塔层数〔Lix 3bd21e04：ToolOrdering.cpp〕：<c>enable_wrapping_detection</c> 开时为
    /// <c>wrapping_detection_layers</c>（自下而上前若干个不可免塔片的层出塔片），否则 0。只在本作业出塔时起作用。
    /// </summary>
    public int WrappingTowerLayers { get; init; }

    /// <summary>
    /// 缠绕检测单独出塔〔Lix 3bd21e04：Print.cpp has_wipe_tower〕：<c>enable_prime_tower</c> 开、
    /// <c>enable_wrapping_detection</c> 开且 <c>wrapping_exclude_area</c> 多于 2 点时，没有换刀也出塔。
    /// </summary>
    public bool WrappingForcesTower { get; init; }

    /// <summary>
    /// 筏层一律有塔片〔Lix 3bd21e04：ToolOrdering.cpp〕：有物体带筏、<c>enable_prime_tower</c> 经关塔归一后仍开（打印耗材多于 1 个）时为真。
    /// 原版此时没有换刀也出塔：筏层是塔片层，没有换刀的塔片层不出料，只打首层（塔深为 0 的墙与塔 brim）。
    /// </summary>
    public bool RaftForcesTower { get; init; }

    /// <summary>压缩塔净空设置（E-TC-007）；不跳稀疏层时为 null。</summary>
    public CompactedTowerClearanceSettings? CompactedClearance { get; init; }

    /// <summary>
    /// 塔只在换刀层（<c>u1tco_tower_change_layers_only</c> = 1 且 <c>wipe_tower_no_sparse_layers</c> = 0）的切片前决定；未请求时为 null。
    /// 请求时 <see cref="SparseLayersSkipped"/> 照原版同样为真〔Core：WipeTower.cpp〕，E-TC-007 不判，改为保留层与整塔回退。
    /// </summary>
    public S4Settings? S4 { get; init; }

    /// <summary>
    /// <c>single_extruder_multi_material_priming</c>：出塔时起打前在床前沿逐头预挤〔Lix 3bd21e04：GCode.cpp、WipeTower2.cpp〕。缺键取原版缺省 0。
    /// </summary>
    public bool Priming { get; init; }

    /// <summary>type1 塔（<c>wipe_tower_type</c> = type1）：规划照常出塔层、塔步骤与冲刷去向，但不生成 type2 塔体（<see cref="ToolchangePlan.Towers"/> 为空），塔体由
    /// type1 一支生成。</summary>
    public bool Type1 { get; init; }

    /// <summary><c>u1tco_prime_by_material</c>：冲刷量按材料族与颜色取（<see cref="TowerPrime.Volume"/>）。</summary>
    public bool PrimeByMaterial { get; init; }

    /// <summary><c>u1tco_purge_exact</c>：擦够即止——带深按所需行数规划；非必满层冲刷到量即停、卸料带不补满。</summary>
    public bool PurgeExact { get; init; }

    /// <summary>
    /// 试验开关 <c>u1tco_skip_tower_ironing</c>：换上头后冲刷首行不做起擦（慢挤、回抽、退回 / 前进、方形螺旋、回填整段不写），
    /// 首行从换入点直接挤到行端；照 Bambu H3C <c>prime_tower_line_ironing = 0</c>。三个塔生成器同此。
    /// </summary>
    public bool SkipTowerIroning { get; init; }

    /// <summary>
    /// 试验开关 <c>u1tco_tower_wide_fast_purge</c>（照 Bambu Studio H3C）：塔线宽按 H3C 规则表（<see cref="TowerSizer.LineWidth(long, bool)"/>）、
    /// 冲刷起步曲线 "0.5,1"、非首层冲刷目标速度只受流量上限与 <see cref="MachineMaxSpeedMmS"/> 限制。Lix 与官方 2.4.1 两种写法同此；分道塔不接。
    /// </summary>
    public bool WideFastPurge { get; init; }

    /// <summary>
    /// 机器 XY 最高速（mm/s）= min(<c>machine_max_speed_x</c>[0], <c>machine_max_speed_y</c>[0])，缺键或不为正取 500〔Bambu WipeTower.cpp〕；
    /// 只在 <see cref="WideFastPurge"/> 时用作冲刷目标速度上限。
    /// </summary>
    public double MachineMaxSpeedMmS { get; init; } = 500;

    /// <summary>
    /// 试验开关 <c>u1tco_tower_unified_wall_filament</c>（D-TCO-041 B，照 Bambu 2.9.2.62）：官方 2.4.1 写法下，未指定 <c>wipe_tower_filament</c> 时
    /// 塔墙耗材按全塔统一选（<see cref="GlobalWallFilament"/>），逐层优先用它、其次同类别耗材。Lix 写法不接。
    /// </summary>
    public bool UnifiedWallFilament { get; init; }

    /// <summary>全塔墙耗材（<c>get_wall_filament_for_all_layer</c>）：只在 <see cref="UnifiedWallFilament"/> 时由塔规划前求出；否则 null。</summary>
    public FilamentId? GlobalWallFilament { get; init; }

    /// <summary>
    /// 试验开关 <c>u1tco_tower_first_layer_fill</c>（D-TCO-041 D，照 Bambu 2.9.2.62 <c>finish_layer_new</c> 首层一支）：官方 2.4.1 写法下，首层墙内除补挤区外的空隙
    /// 用同心圈填满。Lix 写法不接。
    /// </summary>
    public bool FirstLayerFill { get; init; }

    /// <summary>
    /// 普通塔生成器（内部开关）：缺省按进程环境变量 <c>SLICERNET_TOWER_GENERATOR</c>（<c>241</c> 为官方 2.4.1），未设为 Lix。
    /// 不是配置键，只供测试与基准工具。
    /// </summary>
    public TowerGenerator TowerGenerator { get; init; } = TowerGeneratorSwitch.FromEnvironment;

    /// <summary><c>prime_tower_enable_framework</c>：分块模式下各塔层的块深取首层〔2.4.1：WipeTower2.cpp〕。</summary>
    public bool TowerFramework { get; init; }

    /// <summary><c>u1tco_prime_flow</c>（mm³/s）：&gt; 0 时冲刷行按冲刷体积流量（<see cref="TowerPrime.Speeds"/>）。</summary>
    public double PrimeFlowMm3S { get; init; }

    /// <summary><c>u1tco_prime_first_speed</c>（mm/s）：冲刷第 0 行速度。</summary>
    public double PrimeFirstSpeed { get; init; } = 40;

    /// <summary><c>u1tco_unload_flow_cap</c>：卸料线速度 ≤ 0.7 × 耗材体积流量上限（<see cref="TowerPrime.UnloadCap"/>）。</summary>
    public bool UnloadFlowCap { get; init; }

    /// <summary>塔只在换刀层请求且跳过稀疏层生效（P2 起即知）：E-TC-007 预查与终判都不判〔Core：Print.cpp〕；<see cref="S4"/> 由 P7t 求出。</summary>
    public bool S4Requested { get; init; }

    /// <summary><c>preheat_time</c>，整数 µs。</summary>
    public required long PreheatTimeUs { get; init; }

    /// <summary><c>preheat_steps</c>：回扫预热的分段数（≥ 1）。</summary>
    public int PreheatSteps { get; init; } = 1;

    /// <summary>
    /// <c>printable_area</c> 的包围矩形（热床坐标 nm）。只支持矩形可打印区（U1）；非矩形时此处取包围盒会偏宽松，
    /// 由阶段包装在构造时拒绝非矩形。
    /// </summary>
    public required BoundingBox2 PrintableAreaBed { get; init; }

    /// <summary>
    /// 各头都够得到的区域（热床坐标 nm）〔Lix Print.cpp get_extruder_shared_printable_polygon〕：塔的终值越界检查（E-TC-002）与进塔绕行用它。
    /// 单头或未配置 <c>extruder_printable_area</c> 时等于 <see cref="PrintableAreaBed"/>。null 视同 <see cref="PrintableAreaBed"/>。
    /// </summary>
    public BoundingBox2? SharedAreaBed { get; init; }

    public BoundingBox2 TowerAreaBed => SharedAreaBed ?? PrintableAreaBed;

    /// <summary><c>printable_height</c>（打印坐标 Z，nm）：E-TC-004 的 P7t 复查。</summary>
    public required long PrintableHeightNm { get; init; }

    /// <summary>
    /// 换刀安全高度 Δ_safe（nm）= max(1.5 mm, 2.5 mm（机型 <c>nozzle_height_mm</c>）, <c>nozzle_height</c>)，与写出器同一取值，
    /// 使"P7t 复查通过 ⇒ P8 写出不因顶部换刀高度失败"。
    /// </summary>
    public required long ToolchangeSafeDeltaNm { get; init; }

    /// <summary>固件待机 Y，W-TC-004 阈值。</summary>
    public long YIdleNm { get; init; } = 250_000_000;

    /// <summary><c>brim_type</c> ≠ <c>no_brim</c>。</summary>
    public required bool ObjectBrimEnabled { get; init; }

    /// <summary>
    /// <c>brim_type</c> = <c>auto_brim</c>：对象 brim 估计宽度取 max(<c>brim_width</c>, b_auto(H_i))。
    /// 必填：漏设时按非 auto 处理会估小，偏危险。
    /// </summary>
    public required bool BrimAuto { get; init; }

    public required long BrimWidthNm { get; init; }

    public required long BrimObjectGapNm { get; init; }

    /// <summary>
    /// 逐物体的物体 brim 设置（键为物体序号）：物体所在区域配置表项不是表项 0 时按该表项读。
    /// 不在表中的物体取 <see cref="ObjectBrimEnabled"/>、<see cref="BrimAuto"/>、<see cref="BrimWidthNm"/>、<see cref="BrimObjectGapNm"/>。
    /// </summary>
    public IReadOnlyDictionary<int, ObjectBrimSettings> ObjectBrims { get; init; } = new Dictionary<int, ObjectBrimSettings>();

    internal ObjectBrimSettings BrimOf(ObjectIndex obj) =>
        ObjectBrims.TryGetValue(obj.Value, out ObjectBrimSettings b) ? b : new ObjectBrimSettings(ObjectBrimEnabled, BrimAuto, BrimWidthNm, BrimObjectGapNm);

    public required int SkirtLoops { get; init; }

    public required long SkirtDistanceNm { get; init; }

    /// <summary><c>initial_layer_line_width</c> 的生效值（百分比已按首层喷嘴换算）。</summary>
    public required long InitialLayerLineWidthNm { get; init; }

    /// <summary>
    /// 塔挤出的流量系数 k，必填、无默认值：须由 P8 的同一函数
    /// <c>ExtrusionMath.FlowFactor(PrimeTower, firstLayer: false, fil, writerSettings)</c> 求得（塔不乘 k_fil），见 <see cref="ToolchangePlanStage"/>。
    /// 计划 E 与 P8 的写出 E 必须同口径；只影响 E，不影响几何。
    /// </summary>
    public required double TowerFlowFactor { get; init; }

    /// <summary>同上，首层（<c>firstLayer: true</c>）；塔不乘 k_L0，与其余层相同（type2 塔〔Lix：WipeTower2.cpp〕）。</summary>
    public required double TowerFlowFactorFirstLayer { get; init; }

    /// <summary>塔运动族的 E 分辨率 u_t：由行族表 <c>move.tower</c> 的 E 小数位推导，不写字面量。</summary>
    public long TowerEUnitNm { get; init; } = TowerEUnit.FromLineFamilies(LineFamilyTable.Default);

    public FilamentSettings Filament(FilamentId f) =>
        f.Value < Filaments.Count ? Filaments[f.Value] : throw new ArgumentOutOfRangeException(nameof(f));

    /// <summary>
    /// 塔尺寸与外缘上界函数的入参：由本类型的既有字段组成，值不变（P2 预查与 P7t 终值的结果与重构前逐字节相同）。
    /// 每次调用新建（本类型是记录，不缓存派生字段，以免进入相等比较）。
    /// </summary>
    internal TowerSizingInputs SizingInputs
    {
        get
        {
            var nozzles = new long[Filaments.Count];
            var purge = new TowerPurgeSettings[TowerFilaments.Count];
            for (int f = 0; f < nozzles.Length; f++)
            {
                nozzles[f] = Filaments[f].NozzleDiameterNm;
            }

            for (int f = 0; f < purge.Length; f++)
            {
                TowerFilamentSettings t = TowerFilaments[f];
                purge[f] = new TowerPurgeSettings(t.MinimalPurgeOnWipeTowerMm3, t.MultitoolRamming, t.MultitoolRammingVolumeMm3, t.MultitoolRammingFlowMm3S > 0,
                    f < Filaments.Count ? Filaments[f].FilamentType : null, t.Colour);
            }

            return new TowerSizingInputs
            {
                NozzleDiameterNm = nozzles,
                Purge = purge,
                PrimeVolumeMm3 = PrimeVolumeMm3,
                PrimeByMaterial = PrimeByMaterial,
                RammingLineWidthRatio = RammingLineWidthRatio,
                WipeTowerExtraSpacingPercent = WipeTowerExtraSpacingPercent,
                ExtraFlow = WipeTowerExtraFlowPercent / 100.0, // 本引擎出件同样按原版乘 f
                TowerFlowFactor = TowerFlowFactor,
                TowerFlowFactorFirstLayer = TowerFlowFactorFirstLayer,
                Outline = Outline,
                PrimeTowerBrimWidthNm = PrimeTowerBrimWidthNm,
                WMaxNozzleNm = ConfiguredNozzleMaxNm,
                PrimeTowerWidthNm = PrimeTowerWidthNm,
                WipeTowerXMm = WipeTowerXMm,
                WipeTowerYMm = WipeTowerYMm,
                TowerRotationDeg = TowerRotationDeg,
                ToolOrder = ToolOrder,
                ClassicBands = !WallGap,
                PurgeExact = PurgeExact,
                WideTowerLine = WideFastPurge,
                Generator = TowerGenerator,
                Categories = CategoriesOf(TowerFilaments),
                TowerFramework = TowerFramework,
            };
        }
    }

    /// <summary>逐耗材类别表；全部相同时 null（单类别，分块不生效）。</summary>
    private static int[]? CategoriesOf(IReadOnlyList<TowerFilamentSettings> t)
    {
        var c = new int[t.Count];
        bool differ = false;
        for (int f = 0; f < c.Length; f++)
        {
            c[f] = t[f].AdhesivenessCategory;
            differ |= c[f] != c[0];
        }

        return differ ? c : null;
    }

    public TowerFilamentSettings Tower(FilamentId f) =>
        f.Value < TowerFilaments.Count ? TowerFilaments[f.Value] : throw new ArgumentOutOfRangeException(nameof(f));
}

/// <summary>塔运动族 E 的分辨率 u_t。</summary>
internal static class TowerEUnit
{
    /// <summary>u_t = 10^(6 − d) nm，d = 行族表 <c>move.tower</c> 参数 E 的小数位（<c>e4/f4</c> → 100 nm）。</summary>
    public static long FromLineFamilies(LineFamilyTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        GcArgSpec e = table["move.tower"].Parameters["E"];
        if (e.Format is not (GcArgFormat.ScaledF or GcArgFormat.ScaledS) || e.Decimals < 0 || e.Decimals > 6)
        {
            throw new InvalidOperationException("move.tower E must be a scaled E with 0..6 decimals");
        }

        long u = 1;
        for (int i = e.Decimals; i < 6; i++)
        {
            u *= 10;
        }

        return u;
    }
}

/// <summary>
/// 塔片稀疏化的输入。<paramref name="BridgeNm"/>：塔片可跨的高度（原版 calc_max_layer_height：所用头 <c>max_layer_height</c> 取小，0 取 0.75 × 喷嘴，再与各物体层高取大）；
/// <paramref name="EmptyTopsNm"/>：多头合层跳过的细层层顶（P3 <c>SlicePlan.HeaderOnlyTopsNm</c>，升序），原版这些层仍是物体网格层、也是候选。
/// </summary>
internal sealed record TowerThinning(long BridgeNm, IReadOnlyList<long> EmptyTopsNm);

/// <summary>一种耗材所在头的塔速度（mm/s）。</summary>
public readonly record struct TowerHeadSpeeds(double InitialLayer, double SparseInfill, double Travel, double InnerWall);
