using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.ToolChange;

/// <summary>一个逻辑耗材在塔尺寸中用到的冲刷 / 卸料量（<see cref="ToolchangePlanner.PurgeVolumes(TowerSizingInputs, FilamentId, FilamentId)"/> 的入参）。</summary>
/// <param name="MinimalPurgeOnWipeTowerMm3"><c>filament_minimal_purge_on_wipe_tower</c>，mm³。</param>
/// <param name="MultitoolRamming"><c>filament_multitool_ramming</c>。</param>
/// <param name="MultitoolRammingVolumeMm3"><c>filament_multitool_ramming_volume</c>，mm³。</param>
/// <param name="RammingFlowPositive"><c>filament_multitool_ramming_flow</c> &gt; 0：流量 ≤ 0 时不卸料〔Lix〕。</param>
/// <param name="FilamentType"><c>filament_type</c>：按材料族取冲刷量。</param>
/// <param name="Colour"><c>filament_colour</c>：深色换浅色。</param>
internal readonly record struct TowerPurgeSettings(double MinimalPurgeOnWipeTowerMm3, bool MultitoolRamming, double MultitoolRammingVolumeMm3, bool RammingFlowPositive,
    string? FilamentType = null, string? Colour = null);

/// <summary>
/// 塔尺寸与外缘上界函数实际读取的量，只读本类型。两个来源：
/// <list type="bullet">
/// <item>P2 预查与 P7t 终值：<see cref="ToolChangeSettings.SizingInputs"/>，由既有字段组成，值与重构前逐字节相同。</item>
/// <item>回退前路径冲突预检：<c>TowerSizingPrecheck.Build</c>，只读塔几何相关的键、逐项取上界（两处共用同一个塔尺寸函数，只是入参不同）。</item>
/// </list>
/// </summary>
internal sealed record TowerSizingInputs
{
    /// <summary>每个逻辑耗材所用喷嘴直径（nm）；下标 = 逻辑耗材号。塔线宽 w = RoundHalfUp(1.25 · 喷嘴)。</summary>
    public required IReadOnlyList<long> NozzleDiameterNm { get; init; }

    /// <summary>每个逻辑耗材的冲刷 / 卸料量；与 <see cref="NozzleDiameterNm"/> 等长。</summary>
    public required IReadOnlyList<TowerPurgeSettings> Purge { get; init; }

    /// <summary><c>prime_volume</c>，mm³。</summary>
    public required double PrimeVolumeMm3 { get; init; }

    /// <summary>S3 <c>u1tco_prime_by_material</c>：冲刷量按材料族与颜色取，不读 <c>prime_volume</c>。</summary>
    public bool PrimeByMaterial { get; init; }

    /// <summary><c>ramming_line_width_ratio</c>（卸料线宽比 ρ）。</summary>
    public required double RammingLineWidthRatio { get; init; }

    /// <summary>经典带排布〔Lix <c>toolchange_depth</c>〕：不开墙缺口时为真，有卸料的带按原版"冲刷首行续写在卸料末行"规划带深。缺省假（回退前预检取缺口一支，带深不小于经典一支）。</summary>
    public bool ClassicBands { get; init; }

    /// <summary>逐逻辑耗材的 <c>filament_adhesiveness_category</c>；null 表示全部同类（不分块）。塔的换刀事件涉及 ≥ 2 个类别时普通塔分块。</summary>
    public IReadOnlyList<int>? Categories { get; init; }

    /// <summary><c>prime_tower_enable_framework</c>：分块模式下各塔层块深取首层。</summary>
    public bool TowerFramework { get; init; }

    /// <summary>耗材 <paramref name="f"/> 的类别；<see cref="Categories"/> 为 null 时为 0（单类别）。</summary>
    public int CategoryOf(FilamentId f) => Categories is { } c && f.Value < c.Count ? c[f.Value] : 0;

    /// <summary><c>u1tco_purge_exact</c>：不与卸料末行共行的冲刷带按擦够即止所需的行数规划带深（<see cref="TowerSizer.Band"/>）。</summary>
    public bool PurgeExact { get; init; }

    /// <summary>塔宽线（试验开关 <c>u1tco_tower_wide_fast_purge</c>）：塔线宽按 Bambu H3C 规则表取，卸料线宽仍按 1.25 × 喷嘴 × ρ。P2、P7t、回退前预检同值。</summary>
    public bool WideTowerLine { get; init; }

    public TowerGenerator Generator { get; init; } = TowerGeneratorSwitch.FromEnvironment;

    /// <summary>w_max 所取的喷嘴（nm）：全部已配置物理头的最大喷嘴直径〔Lix〕；w_max = max(RoundHalfUp(1.25 × 本值), 各用到耗材的塔线宽)。P2、P7t、回退前预检同值。</summary>
    public required long WMaxNozzleNm { get; init; }

    /// <summary><c>prime_tower_width</c>（nm）：肋形墙第一遍规划的原版塔宽 W₀，矩形墙的原版塔宽。</summary>
    public required long PrimeTowerWidthNm { get; init; }

    /// <summary><c>wipe_tower_extra_flow</c> ÷ 100（f）：冲刷行线宽、行距、每 mm 挤出都乘 f；P2、P7t、回退前预检同值。</summary>
    public double ExtraFlow { get; init; } = 1.0;

    /// <summary><c>wipe_tower_extra_spacing</c>，百分比原值（120 表示 120%）。</summary>
    public required double WipeTowerExtraSpacingPercent { get; init; }

    /// <summary>塔挤出流量系数 k（其余层）；行数式取 k̂ = min(1, k)，k 越小塔越大。</summary>
    public required double TowerFlowFactor { get; init; }

    /// <summary>同上，首层。</summary>
    public required double TowerFlowFactorFirstLayer { get; init; }

    public required TowerOutlineSettings Outline { get; init; }

    /// <summary><c>prime_tower_brim_width</c>，nm。</summary>
    public required long PrimeTowerBrimWidthNm { get; init; }

    /// <summary>塔位（所选盘元素，盘内坐标 mm）；不建塔时为 null。</summary>
    public required double? WipeTowerXMm { get; init; }

    /// <summary>同上，Y。</summary>
    public required double? WipeTowerYMm { get; init; }

    /// <summary><c>wipe_tower_rotation_angle</c>（度）：塔绕放置点旋转（<see cref="TowerRotation"/>）。</summary>
    public double TowerRotationDeg { get; init; }

    public ToolOrderSettings ToolOrder { get; init; } = ToolOrderSettings.None;

    /// <summary>塔位 X；未读取时为内部错误（70）。</summary>
    internal double TowerXMm => WipeTowerXMm ?? throw new InvalidOperationException("wipe tower position used but not read: no tower is built (D-CFG-001 2.9 item 6)");

    /// <summary>塔位 Y；同 <see cref="TowerXMm"/>。</summary>
    internal double TowerYMm => WipeTowerYMm ?? throw new InvalidOperationException("wipe tower position used but not read: no tower is built (D-CFG-001 2.9 item 6)");

    public long Nozzle(FilamentId f) =>
        f.Value < NozzleDiameterNm.Count ? NozzleDiameterNm[f.Value] : throw new ArgumentOutOfRangeException(nameof(f));

    public TowerPurgeSettings PurgeOf(FilamentId f) =>
        f.Value < Purge.Count ? Purge[f.Value] : throw new ArgumentOutOfRangeException(nameof(f));
}
