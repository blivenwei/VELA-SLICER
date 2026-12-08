using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Machine;

/// <summary>机型档案的兜底警告码。目前只有写出器发出的 W-MCH-001。</summary>
internal static class MachineWarnings
{
    /// <summary>
    /// 档案缺键按保守缺省处理。写出器在 <c>kinematics.max_accel</c> 缺失时发一次：加速度只按预设封顶，固件真实上限未核；
    /// 预设上限也为 0 的头不写 <c>ACCEL</c>。
    /// </summary>
    public static readonly WarningCode ProfileDefaultUsed = new("W-MCH-001", GCode.GcWarnings.WriterStageId, "S-MCH-001 4; S-GC-001 3.3.1a(4)");

    public static readonly WarningCode[] All = [ProfileDefaultUsed];
}
