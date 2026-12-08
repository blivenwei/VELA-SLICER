namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 无塔多耗材与 S6 料架起挤的闸门，分两道。
/// <list type="bullet">
/// <item><see cref="Open"/>：无塔、S6 关的原版路线。P2 对无塔多耗材判 <c>TOWERLESS_MULTI_FILAMENT</c> 的各变体；P7t 补量不足（无处补量）照原版不判；P8 写无塔换刀序列。</item>
/// <item><see cref="DockPrimeOpen"/>：S6（<c>u1tco_dock_prime</c> = 1）。读固件确认料架起挤宏只做 XY 移动与挤出，不动 Z（只有传 <c>Z_OFFSET</c> 才动 Z，S6 行不传）。P7t 求
/// S6 起挤长度并补量，P8 写 S6 行。</item>
/// </list>
/// 不设运行时开关：改值须改代码并经评审。
/// </summary>
internal static class TowerlessGate
{
    internal static bool Open => true;

    /// <summary>S6 料架起挤。换入头在宏后记 0.5 mm 回抽、第 17 步只恢复 0.5 mm，L 含 r_in。</summary>
    internal static bool DockPrimeOpen => true;
}
