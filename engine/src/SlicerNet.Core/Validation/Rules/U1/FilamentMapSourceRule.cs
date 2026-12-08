using System;
using System.Globalization;
using SlicerNet.Core.Validation.FileStructure;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// X-STRUCTURE.19（警告，<c>full</c>）：配置来自 <c>config.ini</c>，且其 <c>filament_map</c> 与配置块的不同。换算以配置块为准，只提示来源不一致；
/// 按元素整数值比较，<c>config.ini</c> 的映射不可解析也算不同。配置块的映射不可解析时由 X-STRUCTURE.18 拦截，本条不比较。
/// </summary>
public sealed class FilamentMapSourceRule : ValidationRule
{
    public override string Id => "X-STRUCTURE.19";

    public override RuleScope Scope => RuleScope.Quality;

    public override void OnBegin(RuleContext context)
    {
        if (context.IniFilamentMap is not string ini || context.Structure.Config is null
            || !context.Structure.Config.TryGet(FilamentMapSelection.Key, out string block) || !TryInts(block, out int[] b))
        {
            return;
        }

        if (!TryInts(ini, out int[] i) || !i.AsSpan().SequenceEqual(b))
        {
            context.Report(Id, Severity.Warn, 0, "X-STRUCTURE.19", ("ini", ini.Trim()), ("block", block.Trim()));
        }
    }

    private static bool TryInts(string text, out int[] values)
    {
        string[] parts = text.Split(',');
        values = new int[parts.Length];
        for (int k = 0; k < parts.Length; k++)
        {
            if (!int.TryParse(parts[k].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out values[k]))
            {
                return false;
            }
        }

        return true;
    }
}
