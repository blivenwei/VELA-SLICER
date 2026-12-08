using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 全引擎警告码登记表：各模块 <c>All</c> 数组的显式拼接，静态数据，不用反射。
/// 静态构造时校验：代码唯一、格式为 <c>W-&lt;模块&gt;-&lt;三位数&gt;</c> 或规格原文白名单、依据条款非空；违例在首次访问时以
/// <see cref="TypeInitializationException"/> 暴露（任何构建、任何测试都会触发）。
/// </summary>
public static class WarningRegistry
{
    private static readonly Dictionary<string, WarningCode> ByCode;

    /// <summary>全部警告码（按模块拼接顺序，模块内按登记顺序）。</summary>
    public static IReadOnlyList<WarningCode> All { get; }

#pragma warning disable CA1810 // 显式静态构造：拼接与校验必须在同一处、按固定顺序完成。
    static WarningRegistry()
#pragma warning restore CA1810
    {
        WarningCode[] all = Concatenate(
        [
            PipelineWarnings.All,
            GCode.GcWarnings.All,
            SlicerNet.Core.ToolChange.TcWarnings.All,
            SlicerNet.Core.Estimate.EstWarnings.All,
            SlicerNet.Core.Preview.PrvWarnings.All,
            // 新模块在此加一行（一行一个模块）。
            Config.ConfigWarnings.All,
            CliWarnings.All,
            Brim.BrimWarnings.All,
            Support.SupportWarnings.All,
            Machine.MachineWarnings.All,
            PathConflict.PathConflictStage.Warnings,
            Slicing.SlicingWarnings.All,
            CollisionCheck.Warnings,  // X-COLLIDE（切片内机头碰撞检查）
            SelfCheckWarnings.All,
            // WallWarnings.All,     // W-WAL-*（Walls/WallWarnings.cs）
        ]);
        foreach (WarningCode code in all)
        {
            // 阶段号必须在 M4 阶段注册表中存在（CLI 码不占阶段号）。
            if (!code.IsCliEmitted && !StageRegistry.M4.Contains(code.StageId))
            {
                throw new InvalidOperationException("warning code names an unregistered stage: " + code.Code);
            }

            if (code.AlsoEmittedBy is not null)
            {
                foreach (int s in code.AlsoEmittedBy)
                {
                    if (!StageRegistry.M4.Contains(s))
                    {
                        throw new InvalidOperationException("warning code names an unregistered stage: " + code.Code);
                    }
                }
            }
        }

        All = all;
        ByCode = new Dictionary<string, WarningCode>(all.Length, StringComparer.Ordinal);
        foreach (WarningCode code in all)
        {
            ByCode.Add(code.Code, code);
        }
    }

    /// <summary><paramref name="code"/> 是否为登记表中的同一实例（先按代码文本查找，再按引用比对）。文本相同但不是同一实例（例如另行 new 出的同值记录）返回 false。</summary>
    public static bool IsRegistered(WarningCode code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return ByCode.TryGetValue(code.Code, out WarningCode? registered) && ReferenceEquals(registered, code);
    }

    /// <summary>拼接各模块数组并校验（供静态构造与测试使用）。违例抛出 <see cref="InvalidOperationException"/>，消息含违例代码。</summary>
    internal static WarningCode[] Concatenate(ReadOnlySpan<WarningCode[]> modules)
    {
        var all = new List<WarningCode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (WarningCode[] module in modules)
        {
            if (module is null)
            {
                throw new InvalidOperationException("warning module array is null");
            }

            foreach (WarningCode code in module)
            {
                if (code is null)
                {
                    throw new InvalidOperationException("warning code entry is null");
                }

                if (!IsWellFormed(code.Code))
                {
                    throw new InvalidOperationException("malformed warning code: " + code.Code);
                }

                if (code.IsCliEmitted != code.Code.StartsWith("W-CLI-", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("only W-CLI-* codes are emitted by the CLI, and they must be: " + code.Code);
                }

                if (code.StageId < 0 && !code.IsCliEmitted)
                {
                    throw new InvalidOperationException("warning code has negative stage id: " + code.Code);
                }

                if (string.IsNullOrWhiteSpace(code.Clause))
                {
                    throw new InvalidOperationException("warning code has no clause: " + code.Code);
                }

                if (!seen.Add(code.Code))
                {
                    throw new InvalidOperationException("duplicate warning code: " + code.Code);
                }

                all.Add(code);
            }
        }

        return [.. all];
    }

    /// <summary>规格原文给出、不符合 <c>W-&lt;模块&gt;-&lt;三位数&gt;</c> 的代码白名单。逐个列出出处，不放宽通用格式。</summary>
    private static readonly string[] SpecOriginalCodes =
    [
        "W-CFG-ASSUMED",
        "W-CFG-UNPARSED",
        "W-SLC-PART-OVERLAP",
        "W-SLC-XY-COMP-PAINTED", // 原版告警文本
        "W-SLC-SHRINK-MISMATCH", // 原版告警文本
        "W-SLC-JERK-LOW",       // 原版告警文本
        "W-SLC-JERK-CAPPED",    // 原版告警文本
        "W-STL-MERGE-INEXACT",
        "W-BRIM-CLIPPED",
        "W-SUP-OVERHANG-UNSUPPORTED",
        "X-COLLIDE",            // 机头碰撞，拦打印的消息号族
        "W-NOTAPPLIED",         // 设置未生效的消息号族
        "E-SELFCHECK",          // 引擎自检，消息号族
    ];

    /// <summary>格式检查（不用正则）：<c>W-&lt;模块&gt;-&lt;三位数&gt;</c>（模块为一段非空 A–Z / 0–9），或 <see cref="SpecOriginalCodes"/> 白名单中的规格原文代码。</summary>
    internal static bool IsWellFormed(string? code)
    {
        if (code is null)
        {
            return false;
        }

        foreach (string allowed in SpecOriginalCodes)
        {
            if (string.Equals(code, allowed, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // W- + 模块（≥ 1 个 A–Z/0–9）+ "-" + 3 位数字
        if (code.Length < 2 + 1 + 1 + 3 || code[0] != 'W' || code[1] != '-')
        {
            return false;
        }

        int dash = code.Length - 4;
        if (code[dash] != '-')
        {
            return false;
        }

        for (int i = 2; i < dash; i++)
        {
            if (code[i] is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9')))
            {
                return false;
            }
        }

        for (int i = dash + 1; i < code.Length; i++)
        {
            if (code[i] is not (>= '0' and <= '9'))
            {
                return false;
            }
        }

        return true;
    }
}
