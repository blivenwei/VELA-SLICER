using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 一个正常结束的阶段写下的全部东西与它读过的键、上游（D-PERF-012 3.1）。只持有引用；阶段输出构造后不可变，不持有本次运行的配置视图与取消令牌。
/// </summary>
/// <param name="Stage">阶段号。</param>
/// <param name="Output">阶段输出。</param>
/// <param name="Warnings">本阶段的警告段。</param>
/// <param name="NotDone">本阶段的安全检查"未做"段。</param>
/// <param name="SceneWarnings">本阶段登记的场景警告段。</param>
/// <param name="SceneValidated">本阶段做过场景校验（没有警告时也要记，<c>report.json</c> 的 validation 据此不为 null）。</param>
/// <param name="Plan">P3 写下的层计划；其余阶段为 null。</param>
/// <param name="Layers">P5a、替换过输出层表的 P6s 写下的层表；其余为 null。</param>
/// <param name="LayerRanks"><paramref name="Layers"/> 的键表。</param>
/// <param name="Config">读过的键。</param>
/// <param name="Values">经不记读键的视图取用的值（<see cref="StageBody.ValueReads"/>）。</param>
/// <param name="Upstreams">读过的上游阶段号，升序。</param>
/// <param name="Bytes">输出占用的估计（<see cref="StageBytes"/>）。</param>
internal sealed record StageRecord(
    int Stage,
    object Output,
    WarningRecord[] Warnings,
    SafetyCheckNotDone[] NotDone,
    SceneIssue[] SceneWarnings,
    bool SceneValidated,
    LayerPlan? Plan,
    OutputLayerPlan? Layers,
    int[]? LayerRanks,
    ConfigReadLog Config,
    object? Values,
    SortedSet<int> Upstreams,
    long Bytes)
{
    /// <summary>
    /// 本阶段读过、在两份 P1 输出里读到的不同的一个键；都相同为 null。整份配置都读过的阶段给 "*"。
    /// 前提：两次的底子相同（<see cref="SliceBase.Difference"/>），表项一一对应、展开布局相同。
    /// </summary>
    internal string? ChangedRead(M4ConfigOutput before, M4ConfigOutput now)
    {
        foreach (KeyValuePair<int, ConfigReadLog.EntryReads> kv in Config.Entries)
        {
            ExpandedConfig a = Of(before, kv.Key), b = Of(now, kv.Key);
            if (kv.Value.All && !a.SameValues(b))
            {
                return "*";
            }

            foreach (string key in kv.Value.Keys)
            {
                if (!a.SameValue(key, b))
                {
                    return key;
                }
            }

            foreach (string key in kv.Value.SizeKeys)
            {
                if (!a.SameSize(key, b))
                {
                    return key;
                }
            }
        }

        return null;

        static ExpandedConfig Of(M4ConfigOutput c, int entry) => entry == ConfigReadLog.RunConfig || c.RegionConfigs is null ? c.Config : c.RegionConfigs.Entries[entry];
    }
}
