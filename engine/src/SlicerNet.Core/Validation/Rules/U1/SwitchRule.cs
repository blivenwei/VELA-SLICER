using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>X-STRUCTURE.15（拦截【安全】）：开关行列出了 <c>switches_without_rules</c> 中的任一开关键（不论其值），或开关行不能按 <c>key=val;…</c> 解析。分道塔计划行由 <see
/// cref="LaneTowerRule"/> 查。</summary>
public sealed class SwitchRule : ValidationRule
{
    public override string Id => "X-STRUCTURE.15";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var reasons = new List<string>();
        long line = long.MaxValue;
        if (context.Structure.SwitchLine is { } sw)
        {
            if (!TryParse(sw.Value, out List<string> keys))
            {
                reasons.Add("the switch line cannot be parsed as key=val;…, so which switches are on cannot be confirmed");
                line = sw.Line;
            }
            else
            {
                foreach (string k in keys)
                {
                    if (Contains(context.Rules.SwitchesWithoutRules, k))
                    {
                        reasons.Add("the switch line lists " + k + " (listed counts as on)");
                        line = sw.Line;
                    }
                    else if (!Contains(context.Rules.SwitchesWithRules, k))
                    {
                        reasons.Add("the switch line lists " + k + ", which is not in the list of switches covered by existing rules");
                        line = sw.Line;
                    }
                }
            }
        }

        // 放行路径排查 B12（偏严）：开关行不止一行时哪一行生效不确定；配置块未闭合时其后的开关行无从识别。
        if (context.Structure.SwitchLineCount > 1)
        {
            reasons.Add(RuleText.Int(context.Structure.SwitchLineCount) + " switch lines, the effective one cannot be determined");
            line = Math.Min(line, context.Structure.SwitchLine?.Line ?? 0);
        }

        // 自查 Q-6（偏严）：开关写在配置块里（键 u1tco_switches）同样识别，所列开关按同一清单判定。
        if (context.Config is { } cfg && cfg.TryGet("u1tco_switches", out string inConfig))
        {
            if (!TryParse(inConfig, out List<string> cfgKeys))
            {
                reasons.Add("u1tco_switches in the configuration block cannot be parsed as key=val;…");
                line = Math.Min(line, context.Structure.ConfigBlock?.Start ?? 0);
            }
            else
            {
                foreach (string k in cfgKeys)
                {
                    if (Contains(context.Rules.SwitchesWithoutRules, k) || !Contains(context.Rules.SwitchesWithRules, k))
                    {
                        reasons.Add("u1tco_switches in the configuration block lists " + k);
                        line = Math.Min(line, context.Structure.ConfigBlock?.Start ?? 0);
                    }
                }
            }
        }

        // 自查 Q-7（偏严）：头块没有 HEADER_BLOCK_END，其后的注释都被当成头块行，开关行与结构标记无从识别。
        if (context.Structure.HeaderBlockUnclosed)
        {
            reasons.Add("the header block has no HEADER_BLOCK_END, so the switch line and markers after it cannot be recognised");
            line = Math.Min(line, context.Structure.HeaderBlock?.Start ?? 0);
        }

        if (context.Structure.ConfigBlockUnclosed)
        {
            reasons.Add("the configuration block has no CONFIG_BLOCK_END, so the switch line and markers after it cannot be recognised");
            line = Math.Min(line, context.Structure.ConfigBlock?.Start ?? 0);
        }

        if (reasons.Count > 0)
        {
            context.Report(Id, Severity.Block, line, "X-STRUCTURE.15", ("reasons", string.Join("; ", reasons)));
        }
    }

    // key=val;key=val…：按 ';' 分项（空项跳过），项内按第一个 '=' 分键值；键不能为空、项必须含 '='。
    private static bool TryParse(string value, out List<string> keys)
    {
        keys = [];
        foreach (string item in value.Split(';'))
        {
            string t = item.Trim();
            if (t.Length == 0)
            {
                continue;
            }

            int eq = t.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                return false;
            }

            keys.Add(t[..eq].Trim());
        }

        return keys.Count > 0;
    }

    private static bool Contains(IReadOnlyList<string> list, string key)
    {
        foreach (string s in list)
        {
            if (string.Equals(s, key, StringComparison.OrdinalIgnoreCase)) // 自查 Q-6：开关键不分大小写
            {
                return true;
            }
        }

        return false;
    }
}
