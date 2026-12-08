using SlicerNet.Core.Model;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 警告位置。不涉及的字段为 null，写出时整个省略。
/// 层号不由发出方给出，由收尾代码按单元键换算后记入 <see cref="WarningRecord.OutputLayer"/>；
/// 物理行号不由发出方给出，由聚合时经 <see cref="LineMap"/> 从 <see cref="StreamPosition"/> 换算。
/// </summary>
/// <param name="ObjectIndex">物体序号（写出时换成物体名原文，见 <see cref="WarningRecord.ObjectName"/>）。</param>
/// <param name="PartIndex">零件序号（写出时换成零件名原文，见 <see cref="WarningRecord.PartName"/>）。</param>
/// <param name="InstanceIndex">实例序号（从 0 起）。</param>
/// <param name="StreamPosition">P8 命令流中的命令序号（从 0 起，只由 G-code 生成阶段给出）。</param>
public readonly record struct WarningLocation(
    ObjectIndex? ObjectIndex = null,
    PartIndex? PartIndex = null,
    InstanceIndex? InstanceIndex = null,
    long? StreamPosition = null);
