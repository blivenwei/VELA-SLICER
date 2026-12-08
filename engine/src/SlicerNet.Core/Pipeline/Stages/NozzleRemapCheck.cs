using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// 喷嘴簇手动映射被改写（比原版严，红线）：<c>extruder_max_nozzle_count</c> 某元素大于 1（nil 算大于 1）且 <c>filament_map_mode</c> 为 <c>Manual</c> 时，
/// 原版把分组改成耗材 i → 头 i（号不小于喷头数的取 <c>master_extruder_id</c>）并写回映射〔Lix ToolOrdering.cpp、Print.cpp〕。
/// 改写后任一所用耗材所在的头与用户映射不同，即 <c>NOZZLE_COUNT_MANUAL_REMAP</c>（R2，<c>E-SAFETY-REJECT</c>，退出码 3，不回退）：
/// 耗材会在装着别的料的头上、按别的料的温度打，可能冷挤出、堵喷嘴。逐件打印且盘上多于一个物体时原版不改写，不判。
/// </summary>
internal static class NozzleRemapCheck
{
    public const string Code = "NOZZLE_COUNT_MANUAL_REMAP";

    /// <summary>本检查按文本读的键（并入 P2 声明）。</summary>
    public static IReadOnlyList<string> TextKeys { get; } =
        ["extruder_max_nozzle_count", "filament_map_mode", "filament_map", "print_sequence", "master_extruder_id", "nozzle_diameter"];

    public static void Check(ConfigView view, SupportInputs inputs, List<SupportReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(reasons);
        if (view.GetText("filament_map_mode") is not { IsOk: true } mode || mode.Value.Trim().Trim('"') != "Manual"
            || view.GetText("extruder_max_nozzle_count") is not { IsOk: true } counts || !MultiNozzle(counts.Value))
        {
            return;
        }

        bool byObject = view.GetText("print_sequence") is { IsOk: true } seq && seq.Value.Trim().Trim('"') == "by object";
        if (byObject && inputs.InstancePrintable.Count > 1)
        {
            return;
        }

        // 用户映射：P1 改写过时取改写之前的原文，否则生效映射就是用户映射（缺的元素照补齐层取 1）。
        IReadOnlyList<string> user = inputs.ManualMapBeforeRegroup
            ?? (view.GetText("filament_map") is { IsOk: true } map ? Elements(map.Value) : []);
        int heads = view.GetText("nozzle_diameter") is { IsOk: true } nd ? Elements(nd.Value).Length : 0;
        string master = view.GetText("master_extruder_id") is { IsOk: true } m ? m.Value.Trim() : "1";
        var moves = new List<string>();
        foreach (int f in inputs.UsedFilamentsAll)
        {
            string from = f < user.Count ? user[f].Trim() : "1";
            string to = f < heads ? (f + 1).ToString(CultureInfo.InvariantCulture) : master;
            if (Head(from) != Head(to))
            {
                moves.Add("filament " + (f + 1).ToString(CultureInfo.InvariantCulture) + ": head " + from + " → head " + to);
            }
        }

        if (moves.Count > 0)
        {
            reasons.Add(SupportReason.Of("config", Code,
                "extruder_max_nozzle_count > 1 regroups the manual filament map (filament i on head i) and would move "
                + string.Join("; ", moves), Code) with
            {
                Hint = SafetyHints.Build(SafetyHints.NozzleCountManualRemap, new Dictionary<string, string>()),
            });
        }
    }

    /// <summary>某元素为 nil 或大于 1（原版 any_of(v &gt; 1) 不跳过 nil）；与 P1 <c>M4Inputs.ManualMultiNozzleMapText</c> 同一判定。</summary>
    private static bool MultiNozzle(string text)
    {
        foreach (string e in Elements(text))
        {
            if (e == "nil" || (long.TryParse(e, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) && v > 1))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] Elements(string text) => text.Split(',', StringSplitOptions.TrimEntries);

    /// <summary>头号按整数比（"01" 与 "1" 同头）；读不出时按原文比。</summary>
    private static string Head(string text) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) ? v.ToString(CultureInfo.InvariantCulture) : text;
}
