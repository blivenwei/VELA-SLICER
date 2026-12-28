using System;
using System.Threading;

namespace SlicerNet.Core.Support;

/// <summary>
/// 有机树照 Bambu Studio 2.9.2.62 生成（D-SUP-005）：负责人 2026-12-28 定为恒开、不做开关。
/// 工程里旧的 <c>u1tco_bambu_tree_support</c> 只照常读入、不再决定行为（<see cref="Config.U1tcoSwitches.IsRetired"/>）。
/// Orca 版的生成代码留作对照（与 Lix 基准比对的测试经 <see cref="OverrideForTest"/> 走它）。
/// </summary>
internal static class BambuOrganicTree
{
    /// <summary>代码里的总开关。改成 <c>false</c> 重新编译即回到 Orca 版，出件与 12-28 前开关为 0 时逐字节相同。不读环境变量、不读工程。</summary>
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
