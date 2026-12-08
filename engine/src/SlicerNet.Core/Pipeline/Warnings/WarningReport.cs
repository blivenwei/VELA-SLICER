using System.Collections.Generic;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 聚合后的一条出现记录：原记录与经 <see cref="LineMap"/> 换算的物理行号（无行号映射或记录无命令序号时为 null）。
/// </summary>
/// <param name="Record">警告记录。</param>
/// <param name="Line">物理行号（从 1 起）；null 时写出省略 <c>line</c>。</param>
public sealed record WarningOccurrence(WarningRecord Record, long? Line);

/// <summary>同一警告码的聚合项。</summary>
/// <param name="Code">警告码。</param>
/// <param name="Count">总次数。</param>
/// <param name="Occurrences">排序后的前 <see cref="WarningAggregator.MaxOccurrences"/> 条出现记录。</param>
/// <param name="Truncated">未列出的次数：<c>max(0, Count − 20)</c>。</param>
public sealed record WarningGroup(WarningCode Code, int Count, IReadOnlyList<WarningOccurrence> Occurrences, int Truncated);

/// <summary>一次成功运行的警告全集：<see cref="Groups"/> 按代码 UTF-8 字节序排列。失败或取消的运行不产生本对象。</summary>
public sealed class WarningReport
{
    /// <summary>无警告的报告。</summary>
    public static WarningReport Empty { get; } = new([]);

    internal WarningReport(WarningGroup[] groups)
    {
        Groups = groups;
    }

    /// <summary>按代码聚合的各项。</summary>
    public IReadOnlyList<WarningGroup> Groups { get; }
}
