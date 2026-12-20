using System;
using System.Threading;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 塔宽线快起步（D-TCO-038 第 8 节）：负责人 2026-12-18 定为恒开、不做开关，照 Bambu Studio 2.9.2.62 多热端机型的固定行为（来源：Bambu 固定行为）。
/// 塔线宽按 Bambu H3C 规则表（0.4 喷嘴 0.8）、补挤起步曲线 "0.5,1"、非首层补挤目标速度只受流量上限与机器最高速限制。
/// 工程里旧的 <c>u1tco_tower_wide_fast_purge</c> 只照常读入、不再决定行为（<see cref="Config.U1tcoSwitches.IsRetired"/>）。
/// </summary>
internal static class TowerWideFastPurge
{
    /// <summary>
    /// 代码里的总开关。要关掉时把它改成 <c>false</c> 重新编译：塔线宽回到 1.25 × 喷嘴、补挤回到原版逐行爬升与 90 mm/s 上限，
    /// 出件与 12-18 前开关为 0 时逐字节相同。不读环境变量、不读工程。
    /// </summary>
    internal const bool Enabled = true;

    private static readonly AsyncLocal<bool?> TestOverride = new();

    /// <summary>生效值：<see cref="Enabled"/>；只有测试经 <see cref="OverrideForTest"/> 改。</summary>
    internal static bool On => TestOverride.Value ?? Enabled;

    /// <summary>测试用：在当前异步流内把生效值当作 <paramref name="on"/>（模拟改了 <see cref="Enabled"/>），释放后恢复。</summary>
    internal static IDisposable OverrideForTest(bool on)
    {
        bool? before = TestOverride.Value;
        TestOverride.Value = on;
        return new Restore(before);
    }

    private sealed class Restore(bool? before) : IDisposable
    {
        public void Dispose() => TestOverride.Value = before;
    }
}
