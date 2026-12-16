using System;
using System.Collections.Generic;
using SlicerNet.Core.Validation.Data;
using SlicerNet.Core.Validation.Parsing;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// "可能加热的命令"（X-STRUCTURE.5、X-STRUCTURE.20、X-DRYRUN.3 共用）：<c>rules.commands.preheat_bounded</c> 与 <c>temp_unknown</c> 中的宏、
/// <c>PRINT_START</c>、<c>TEMPERATURE_WAIT</c>，以及不在 <c>known</c>、也不在 <c>nonmoving</c> 中的任何命令。<c>M104/M109/M140/M190</c> 不在此列，
/// 它们以 S &gt; 0 为准；T 类命令词另计；畸形行由 X-STRUCTURE.4 处理。
/// </summary>
internal sealed class HeatingCommands
{
    private readonly HashSet<string> named = new(StringComparer.Ordinal) { "PRINT_START", "TEMPERATURE_WAIT" };
    private readonly HashSet<string> known = new(StringComparer.Ordinal);

    public HeatingCommands(ValRulesData rules)
    {
        named.UnionWith(rules.PreheatBoundedCommands);
        named.UnionWith(rules.TempUnknownCommands);
        known.UnionWith(rules.KnownCommands);
        known.UnionWith(rules.NonMovingCommands);
    }

    public bool MayHeat(GcodeLine line)
    {
        if (line.IsMalformed || line.Kind == CommandKind.None || line.CommandName.Length == 0)
        {
            return false;
        }

        if (line.Kind == CommandKind.Standard && line.Letter == 'T')
        {
            return false;
        }

        if (named.Contains(line.CommandName))
        {
            return true;
        }

        if (CommandSet.IsFirmwareIgnoredWord(line))
        {
            return false; // 固件只回 Unknown command（D-VAL-004 第 8 节）
        }

        return !known.Contains(line.CommandName);
    }
}
