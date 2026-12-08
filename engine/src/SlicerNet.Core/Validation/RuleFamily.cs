using System;
using System.Collections.Generic;
using SlicerNet.Core.Validation.Rules;

namespace SlicerNet.Core.Validation;

/// <summary>
/// 对外报告的规则名照 U1TCO Core 合同：<c>tco.validation/1</c> 的 <c>failures[].rule</c> 与 TCO 头 <c>failed_rules</c> 是冻结字段，只取 13 个大类（Core
/// <c>tco.validation.schema.json</c>）。
/// Core 的校验器直接按大类报，没有子项，因此也没有子项到大类的表；本库子项号都以大类为前缀（<c>V-A.1</c>、<c>V-A.S4.1</c>、<c>X-OVERLAP.3</c>、<c>V-A4.drop</c>），
/// 大类即第一个 <c>.</c> 之前的部分。子项细节仍在 <c>message_id</c> 里。X-S6.* 在 Core 无对应，归 X-RETRACT：S6 起挤的长度与参数是挤出 / 回抽账，Core 只有 X-RETRACT 单回退 <c>u1tco_dock_prime</c>。
/// 每个大类最多列 20 项（Core <c>max_reports_per_rule</c> 20，拦截与警告共用计数），计数照全部。
/// </summary>
public static class RuleFamily
{
    /// <summary>每个大类列出的上限（照 Core）。</summary>
    public const int MaxListedPerRule = 20;

    /// <summary>Core 的开关回退表 <c>fallback_switches</c>。</summary>
    private static readonly Dictionary<string, string[]> Fallbacks = new(StringComparer.Ordinal)
    {
        ["V-A"] = ["u1tco_tower_change_layers_only", "u1tco_hidden_prime"],
        ["V-B"] = ["u1tco_heater_planner"],
        ["V-C"] = ["u1tco_adaptive_mesh"],
        ["X-BOUNDS"] = ["u1tco_adaptive_mesh", "u1tco_dock_prime"],
        ["X-FLOW"] = ["u1tco_prime_flow", "u1tco_hidden_prime"],
        ["X-RETRACT"] = ["u1tco_dock_prime"],
        ["X-STRUCTURE"] = ["u1tco_progress_markers"],
        ["V-A3"] = ["u1tco_lane_tower"],
        ["V-A4"] = ["u1tco_lane_tower"],
        ["X-STRUCT-L"] = ["u1tco_lane_tower"],
    };

    /// <summary>子项号所属的大类。</summary>
    public static string Of(string rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.StartsWith("X-S6", StringComparison.Ordinal))
        {
            return "X-RETRACT";
        }

        int dot = rule.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? rule : rule[..dot];
    }

    /// <summary>大类的开关回退列表（无则空）。</summary>
    public static IReadOnlyList<string> FallbackSwitches(string family) =>
        Fallbacks.TryGetValue(family, out string[]? s) ? s : [];

    /// <summary>按报告次序判每条是否列出（每个大类前 20 条，拦截与警告共用计数）。</summary>
    public static bool[] Listed(IReadOnlyList<Finding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var listed = new bool[findings.Count];
        for (int i = 0; i < findings.Count; i++)
        {
            string family = Of(findings[i].Rule);
            seen.TryGetValue(family, out int n);
            seen[family] = n + 1;
            listed[i] = n < MaxListedPerRule;
        }

        return listed;
    }

    /// <summary>每个大类的全部条数（含超出 20 条未列的），键按字节序（照 Core <c>rule_counts</c>）。</summary>
    public static SortedDictionary<string, int> Counts(IReadOnlyList<Finding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (Finding f in findings)
        {
            string family = Of(f.Rule);
            counts.TryGetValue(family, out int n);
            counts[family] = n + 1;
        }

        return counts;
    }
}
