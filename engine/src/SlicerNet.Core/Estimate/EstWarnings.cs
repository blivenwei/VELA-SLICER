using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Estimate;

/// <summary>估算阶段（P9，阶段 90）的警告码静态登记表。</summary>
internal static class EstWarnings
{
    /// <summary>有实际使用的耗材物理头未知（<c>filament_map</c> 缺失、元素不足、越界或不可解析），<c>estimate.json</c> 省略整个 <c>heads</c>；每个作业一次。</summary>
    public static readonly WarningCode HeadsUnknown = new("W-EST-001", StageIds.Estimate, "S-EST-001 3.1.9.3");

    public static readonly WarningCode[] All = [HeadsUnknown];
}
