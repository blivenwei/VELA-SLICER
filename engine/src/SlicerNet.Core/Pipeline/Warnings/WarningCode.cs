using System.Collections.Generic;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 警告码登记项。各模块在自己的文件中以 <c>public static readonly</c> 字段声明，并汇总为该模块的 <c>All</c> 数组，由 <see cref="WarningRegistry"/> 显式拼接。
/// 发出时按引用比对登记表中的同一实例。例：<c>new("W-SLC-PART-OVERLAP", 40, "S-SLC-001 3.4.2a")</c>。
/// </summary>
/// <param name="Code">代码文本，<c>W-&lt;模块&gt;-&lt;三位数&gt;</c>；规格原文的其他写法只经白名单放行（<see cref="WarningRegistry"/>）。</param>
/// <param name="StageId">发出它的阶段 ID（阶段注册表的固定整数）。</param>
/// <param name="Clause">依据条款（规格登记表的行）。</param>
/// <param name="AlsoEmittedBy">
/// 除 <paramref name="StageId"/> 外还允许发出它的阶段，例如 <c>W-CFG-ASSUMED</c> 由读取配置的各阶段发出。null 表示没有。
/// </param>
public sealed record WarningCode(string Code, int StageId, string Clause, IReadOnlyList<int>? AlsoEmittedBy = null)
{
    /// <summary>发出方为 CLI 的码使用的 <see cref="StageId"/>：不占用阶段号。</summary>
    public const int CliEmitter = -1;

    /// <summary>是否由 CLI 发出（<c>W-CLI-*</c>）；其出现记录省略 stage 字段，排序时单元键视为最小。</summary>
    public bool IsCliEmitted => StageId == CliEmitter;

    /// <summary>阶段 <paramref name="stageId"/> 是否允许发出本码。</summary>
    public bool AllowsStage(int stageId)
    {
        if (stageId == StageId)
        {
            return true;
        }

        if (AlsoEmittedBy is not null)
        {
            foreach (int s in AlsoEmittedBy)
            {
                if (s == stageId)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
