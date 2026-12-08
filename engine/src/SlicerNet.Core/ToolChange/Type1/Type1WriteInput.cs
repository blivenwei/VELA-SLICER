using System.Collections.Generic;
using System.Numerics;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>
/// 写出 type1 塔段所需的全部输入（<see cref="ToolchangePlan.Type1Tower"/>）。对应原版 <c>WipeTowerIntegration</c> 的构造参数与 set_* 调用〔Lix 3bd21e04 GCode.hpp〕。
/// 塔体结果与工具次序照接口原样带入，其余是写出要用的量（B 块 / 合拢时按原版取值填写）。坐标与量照原版用 float（mm）。
/// 床坐标即盘内 G-code 坐标：原版先加盘原点、再减 <c>origin()</c>，两者相消。
/// </summary>
internal sealed record Type1WriteInput
{
    /// <summary>整塔输出：逐层塔块（<c>m_tool_changes</c>）、外框（<c>m_wipe_tower_bbx</c>）、肋墙偏移（<c>m_rib_offset</c>）等。</summary>
    public required Type1TowerOutput Tower { get; init; }

    /// <summary>工具次序：初始耗材（<c>first_extruder()</c>）与逐层 <c>has_wipe_tower</c>。null 时写出器不核对初始耗材，塔层按塔块层数顺序取。</summary>
    public IType1Ordering? Ordering { get; init; }

    /// <summary><c>m_wipe_tower_pos</c> = (<c>wipe_tower_x</c>, <c>wipe_tower_y</c>)[盘号]，mm。</summary>
    public Vector2 Position { get; init; }

    public float RotationDeg { get; init; }

    public bool SingleExtruderMultiMaterial { get; init; }

    public bool EnableTimelapsePrint { get; init; }

    /// <summary><c>enable_wrapping_detection</c> 且排除区 &gt; 2 点且只用 ≤ 1 种耗材。</summary>
    public bool EnableWrappingDetection { get; init; }

    public bool SparseLayersSkipped { get; init; }

    public bool SparseLayersCombined { get; init; }

    public float ZOffset { get; init; }

    /// <summary>
    /// <c>m_extruder_offsets</c>：按耗材的 <c>extruder_offset[filament_map[i] − 1]</c>（未映射者取主头），mm。空表时一律为 0。
    /// </summary>
    public IReadOnlyList<Vector2> ExtruderOffsets { get; init; } = [];

    public int ExtruderCount { get; init; } = 1;

    public bool PrimeTowerSkipPoints { get; init; }

    public bool EnableTowerInterfaceFeatures { get; init; }
}
