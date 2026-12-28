using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

/// <summary>挪塔后的续切点：第一次运行以挪塔结束时交回调用方，持有第一次的 P0 / P1 输出与 P3–P6 的输出及运行记录（只是引用，阶段输出构造后不可变）。第二次运行以
/// <see cref="SliceRequest.ResumeFrom"/> 交回，P2 照常重跑，P3–P6 沿用；输出与完整重切逐字节相同。只能用一次。</summary>
public sealed class SliceResumePoint
{
    /// <summary>沿用输出的第一个阶段（P3）。</summary>
    internal const int FirstReusedStage = StageIds.Slice;

    internal const int ResumeStage = StageIds.Support;

    private static readonly string[] TowerKeys = [ToolChange.WipeTowerPosition.XKey, ToolChange.WipeTowerPosition.YKey];

    internal static readonly System.Threading.AsyncLocal<bool> ForceFullRerun = new();

    /// <summary>仅测试：续切的运行开始时调用（断言确实续切了）。</summary>
    internal static readonly System.Threading.AsyncLocal<Action?> ResumedProbe = new();

    internal static readonly System.Threading.AsyncLocal<bool> ForceNoSupportSpeculation = new();

    internal static readonly System.Threading.AsyncLocal<bool> ForceSupportMismatch = new();

    /// <summary>仅测试：续切的运行结束时调用，参数为（先用了第一次的 P6s 结果，先用被否决）。</summary>
    internal static readonly System.Threading.AsyncLocal<Action<bool, bool>?> SupportSpeculationProbe = new();

    private Held? _held;

    private SliceResumeInputs? _issued;

    private readonly System.Threading.Lock _gate = new();

    internal SliceResumePoint(object loadOutput, ObjectTable objects, M4ConfigOutput config, State state) =>
        _held = new Held(loadOutput, objects, config, state);

    /// <summary>第二次运行的输入：<paramref name="configOutput"/> 是挪塔后重准备的 P1 输出。两次只差塔位两键、且 P3–P6 不读它们时给出沿用的 P0 输出与对象表，P1 输出换上第二次的配置；否则为
    /// null（照旧从头切）。</summary>
    public SliceResumeInputs? Inputs(object configOutput)
    {
        ArgumentNullException.ThrowIfNull(configOutput);
        Held? held;
        lock (_gate)
        {
            held = _held;
        }

        if (held is null || configOutput is not M4ConfigOutput second || second.Plate.Index != held.Config.Plate.Index)
        {
            return null;
        }

        M4ConfigOutput first = held.Config;
        var changed = new SortedSet<string>(StringComparer.Ordinal);
        if (!Differences(first.Config.Effective, second.Config.Effective, changed) || !Differences(first.ProjectConfig.Effective, second.ProjectConfig.Effective, changed))
        {
            return null;
        }

        foreach (string key in changed)
        {
            if (Array.IndexOf(TowerKeys, key) < 0 || ReusedStagesRead(first.Dimensions, key))
            {
                return null;
            }
        }

        var merged = new M4ConfigOutput
        {
            Config = second.Config,
            ProjectConfig = second.ProjectConfig,
            Support = second.Support,
            NativeStatus = second.NativeStatus,
            Filaments = first.Filaments,
            PartFilaments = first.PartFilaments,
            Dimensions = first.Dimensions,
            Task = first.Task,
            Plate = first.Plate,
            RegionConfigs = first.RegionConfigs,
            Mixed = first.Mixed,
            MixedSlots = first.MixedSlots,
            ToolChanges = first.ToolChanges,
        };
        var inputs = new SliceResumeInputs(held.LoadOutput, held.Objects, merged);
        lock (_gate)
        {
            if (!ReferenceEquals(_held, held))
            {
                return null; // 已被取走
            }

            _issued = inputs;
        }

        return inputs;
    }

    internal State Take(object loadOutput, ObjectTable objects, object configOutput)
    {
        Held? held;
        SliceResumeInputs? issued;
        lock (_gate)
        {
            (held, issued) = (_held, _issued);
            (_held, _issued) = (null, null);
        }

        if (held is null)
        {
            throw new InvalidOperationException("a resume point can be used only once");
        }

        if (issued is null || !ReferenceEquals(loadOutput, issued.LoadOutput) || !ReferenceEquals(objects, issued.Objects) || !ReferenceEquals(configOutput, issued.ConfigOutput))
        {
            throw new InvalidOperationException("the resumed run must use the inputs of its resume point (SliceResumePoint.Inputs)");
        }

        return held.State;
    }

    private sealed record Held(object LoadOutput, ObjectTable Objects, M4ConfigOutput Config, State State);

    private static bool Differences(EffectiveConfig a, EffectiveConfig b, SortedSet<string> changed)
    {
        var first = new SortedDictionary<string, EffectiveValue>(StringComparer.Ordinal);
        foreach (EffectiveValue v in a.Values)
        {
            first[v.Key] = v;
        }

        foreach (EffectiveValue v in b.Values)
        {
            if (!first.TryGetValue(v.Key, out EffectiveValue? w) || !first.Remove(v.Key) || !SameValue(v, w))
            {
                changed.Add(v.Key);
            }
        }

        foreach (string key in first.Keys)
        {
            changed.Add(key);
        }

        var unrecognized = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in a.UnrecognizedTexts)
        {
            unrecognized[kv.Key] = kv.Value;
        }

        int count = 0;
        foreach (KeyValuePair<string, string> kv in b.UnrecognizedTexts)
        {
            count++;
            if (!unrecognized.TryGetValue(kv.Key, out string? t) || !string.Equals(t, kv.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return count == unrecognized.Count;
    }

    private static bool SameValue(EffectiveValue x, EffectiveValue y)
    {
        if (x.Shape != y.Shape || x.Count != y.Count || !string.Equals(x.UnparsedReason, y.UnparsedReason, StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < x.Count; i++)
        {
            if (!string.Equals(x.Texts[i], y.Texts[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ReusedStagesRead(ConfirmedDimensions dims, string key)
    {
        M4StageBodies.ProductionDeclarations d = M4StageBodies.Declarations(dims);
        foreach (ConfigReadDeclaration decl in (ConfigReadDeclaration[])[d.Slice, d.Regions, d.Walls, d.Infill])
        {
            foreach (string k in decl.Keys)
            {
                if (string.Equals(k, key, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal sealed record State(
        IReadOnlyList<KeyValuePair<int, object>> Outputs,
        LayerPlan? Plan,
        OutputLayerPlan? Layers,
        int[]? LayerRanks,
        WarningRecord[] Warnings,
        RecordedR1[] RecordedR1,
        SafetyCheckNotDone[] NotDone,
        SceneIssue[] SceneWarnings,
        bool SceneValidated)
    {
        public SupportCapture? Support { get; init; }

        /// <summary>P3–P6 的阶段记录（D-PERF-012 3.6）：随第二次运行的记录一起留给下一次切片。</summary>
        public StageRecord[] Records { get; init; } = [];
    }

    internal sealed record SupportCapture(object Output, WarningRecord[] Warnings, object Hint);
}

public sealed record SliceResumeInputs(object LoadOutput, ObjectTable Objects, object ConfigOutput);
