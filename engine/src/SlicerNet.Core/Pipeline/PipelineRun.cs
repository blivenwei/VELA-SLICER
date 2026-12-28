using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

public enum RunStatus : byte
{
    Ok = 0,
    Unsupported = 1,
    PreconditionFailed = 2,
    Internal = 3,
    Cancelled = 4,
}

/// <summary>
/// 一个阶段的阶段体。按阶段 ID 绑定；阶段体只经 <see cref="PipelineRun"/> 读取已声明数据边的上游输出，只写本阶段的输出。
/// 阶段级失败以 <see cref="PipelineFailureException"/> 报告。
/// </summary>
public abstract class StageBody
{
    protected StageBody(int stageId) => StageId = stageId;

    public int StageId { get; }

    public abstract void Execute(PipelineRun run);

    /// <summary>提前起跑时本阶段是否有实际计算量：为真时前台阶段在它运行期间降低并行度让核。只影响调度；默认为真。</summary>
    internal virtual bool HeavyWhenStartedEarly => true;

    /// <summary>本次任务中本阶段不读上游 <paramref name="upstreamStageId"/> 时可不等它就提前起跑。只影响调度；默认为假。提前起跑后若仍读到它，提交时串行重跑，产物不变。</summary>
    internal virtual bool CanStartEarlyWithout(int upstreamStageId) => false;

    /// <summary>本次执行之后给续切的提示（只有 P6s 给出）；null 为不提示（续切时不先用本阶段的输出）。</summary>
    internal virtual object? ReuseHint => null;

    /// <summary>续切时是否值得先用上一次运行本阶段的输出 <paramref name="previous"/>：只决定先不先用，结果由核对保证。前台调用。默认为否。</summary>
    internal virtual bool MayReuseOutput(PipelineRun run, object previous, object hint) => false;

    /// <summary>
    /// 本阶段经不记读键的视图取用的全部值；没有这样的读取时为 null。改参数后，与上一次的相等（<see cref="object.Equals(object)"/>）才可能沿用本阶段（D-PERF-012 3.1）。
    /// 只由 P0–P2 的输出决定，前台调用；可以抛出（按不能沿用处理）。
    /// </summary>
    internal virtual object? ValueReads(PipelineRun run) => null;

    /// <summary>重算后与上一次的输出比较：相同时，只因本阶段重算而不能沿用的下游照样沿用。null 为不比较。</summary>
    internal virtual Func<object, object, bool>? SameOutput => null;
}

/// <summary>一次运行：按阶段 ID 升序逐个执行屏障阶段；收尾先看取消，再按最小单元键报告失败；成功时聚合警告。取消即整体丢弃。</summary>
public sealed class PipelineRun
{
    private readonly Dictionary<int, object> _outputs = [];

    // 阶段输出的释放：输出 → 最后读者；已释放的输出 → 释放它的最后读者。P0 / P1 由调用方提供，不释放。
    private readonly Dictionary<int, int> _lastReader;
    private readonly Dictionary<int, int> _released = [];
    private readonly List<WarningRecord> _warnings = [];
    private readonly List<RecordedR1> _recordedR1 = [];
    private readonly List<SafetyCheckNotDone> _notDone = [];

    private readonly List<SceneIssue> _sceneErrors = [];
    private readonly List<SceneIssue> _sceneWarnings = [];
    private bool _sceneValidated;
    private int _sceneValidatedIn = -1; // 最后一个登记场景校验的阶段
    private readonly List<SupportReason> _supportReasons = [];
    private bool _supportJudged;
    private int _supportReasonsBeforeStage;
    private bool _finished;
    private bool _inParallel;
    private RunProducts? _products;
    private bool _started;
    private StageWarningSink? _stageSink;
    private readonly StageGraph _graph;
    private FailureRecord? _minFailure;

    private int _currentStage = -1;
    private int _lastExecutedStage = StageIds.Load;

    public PipelineRun(StageGraph graph, RunOptions options)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(options);
        _graph = graph;
        _options = options;

        // 不读的边须是图中存在的数据边；不成立时严格模式（测试 / CI）抛内部错误，生产忽略整张清单（只按数据边求，更保守）。
        bool valid = graph.NonReadingEdgesValid();
        if (!valid && Warnings.SelfCheckWarnings.Strict)
        {
            throw new InvalidOperationException("a non-reading edge of the stage graph is not a data edge of the graph (D-PERF-004 4.2)");
        }

        _lastReader = graph.LastReaders(valid ? graph.NonReadingEdges : []);
        _lastReader.Remove(StageIds.Load);
        _lastReader.Remove(StageIds.ConfigCompose);
    }

    /// <summary>释放最后读者为 <paramref name="stageId"/> 的输出；之后经 <see cref="Upstream{T}"/> / <see cref="TryUpstream{T}"/> 读它即抛内部错误。</summary>
    private void ReleaseAfter(int stageId)
    {
        if (_minFailure is not null)
        {
            return;
        }

        foreach (KeyValuePair<int, int> kv in _lastReader)
        {
            if (kv.Value == stageId && _outputs.Remove(kv.Key))
            {
                _released[kv.Key] = stageId;
            }
        }

        if (stageId == StageIds.ToolChange)
        {
            // 续切点只在以挪塔结束时交出（P7t 判出挪塔即失败结束，不走到这里）：P7t 正常结束后不再需要。
            CapturedResume = null;
        }
    }

    /// <summary>读已释放的输出：一律内部错误，不当"没有"返回。</summary>
    private void ThrowIfReleased(int current, int upstreamStageId)
    {
        if (_early.Value is null && _released.TryGetValue(upstreamStageId, out int last))
        {
            throw new InvalidOperationException(
                "stage " + current.ToString(System.Globalization.CultureInfo.InvariantCulture) + " reads the output of stage "
                + upstreamStageId.ToString(System.Globalization.CultureInfo.InvariantCulture) + " after its last reader (stage "
                + last.ToString(System.Globalization.CultureInfo.InvariantCulture) + ") released it (D-PERF-004 4.2)");
        }
    }

    private readonly RunOptions _options;

    /// <summary>运行选项；提前起跑的阶段里取消令牌与运行令牌联动，可单独取消。</summary>
    public RunOptions Options => _early.Value?.Options ?? ForegroundOptions();

    /// <summary>有实际计算量的提前起跑阶段尚在运行时，前台阶段用较小的并行度（总数的 3/10，至少 1）；只改调度，产物不变。</summary>
    private RunOptions ForegroundOptions() =>
        _pendingEarly is { Heavy: true } e && e.Origin == _currentStage && !e.Finished ? e.ForegroundOptions : _options;

    internal static int ForegroundParallelism(int total) => (int)Math.Max(1L, ((total * 3L) + 5) / 10); // long 运算防溢出

    // 提前起跑的阶段在自己的作用域里运行；作用域经 AsyncLocal 传到它派生的并行任务，前台阶段看不到。
    private readonly System.Threading.AsyncLocal<EarlyStage?> _early = new();
    private EarlyStage? _pendingEarly;

    /// <summary>当前阶段号：在提前起跑的作用域里为该阶段，否则为前台阶段。</summary>
    private int CurrentStage => _early.Value?.Stage ?? _currentStage;

    /// <summary>
    /// 结束兜底：运行本应成功、而已记录 R1 非空时，补记一条"不支持"失败（<c>E-SUP-RUNTIME</c>，退出码 3），使任一报告点漏报都不会出件。
    /// 默认开启（fail-closed）；只有"仅测试"装配显式关闭。生产入口 <see cref="SliceRunner"/> 取工厂的 <see cref="IStageBodyFactory.FailClosedOnRecordedR1"/>。
    /// </summary>
    internal bool FailClosedOnRecordedR1 { get; init; } = true;

    /// <summary>结束兜底失败记录的原因码（与 P5 / P6 运行期兜底同口径）。</summary>
    internal const string UnreportedR1Code = "E-SUP-RUNTIME";

    private LayerPlan? _plan;
    private ObjectTable? _objects;
    private OutputLayerPlan? _layers;

    /// <summary>P3 规划后可用。阶段体读取时须有到 P3 的数据边（P3 自身除外），否则即异常（与上游访问拦截同一做法）。</summary>
    public LayerPlan? Plan
    {
        get
        {
            RequireEdge(StageIds.Slice);
            Reads?.AddUpstream(CurrentStage, StageIds.Slice);
            return _plan;
        }

        set => _plan = value;
    }

    /// <summary>P0 输出；阶段体读取时须有到 P0 的数据边。</summary>
    public ObjectTable? Objects
    {
        get
        {
            RequireEdge(StageIds.Load);
            return _objects;
        }

        set => _objects = value;
    }

    /// <summary>P5a 输出；阶段体读取时须有到 P5a 的数据边（P5a 自身除外）。</summary>
    public OutputLayerPlan? Layers
    {
        get
        {
            RequireEdge(StageIds.PostSliceChecks);
            ReadsLayers();
            return _layers;
        }

        set
        {
            _layers = value;

            // P5a 的表已含筏层（单元表为空）时同样按 ReplaceOutputLayers 的规则给键。
            _layerRanks = value is not null && _plan is LayerPlan plan ? RanksOf(plan, value) : null;
        }
    }

    // 只有支撑的输出层的键：替换后各层的合并序键；null 时取该层首单元的合并序。
    private int[]? _layerRanks;
    private bool _layersReplaced;

    /// <summary>
    /// P6s 用最终输出层表替换 P5a 的表：只允许前台的 P6s 阶段体调用一次，之后冻结；提前起跑或后台核对中的 P6s 调用时拒绝，由提交点原位重跑。
    /// 只有支撑的层的键取其上最近一个有单元的层的首单元合并序；为保持键唯一且与层号同序，全部键放大为 合并序 × K + 次序
    /// （K = 最长连续只有支撑的层数 + 1）。
    /// </summary>
    public void ReplaceOutputLayers(OutputLayerPlan final)
    {
        ArgumentNullException.ThrowIfNull(final);
        ThrowIfFinished();
        if (_early.Value is { Verification: true } verifying)
        {
            // 后台核对不得改共享的输出层表；标记不支持即否决（第一次运行替换过层表时不先用，这里是新塔位下才走到替换的情形）。
            verifying.Unsupported = true;
            throw new InvalidOperationException("the output layer plan cannot be replaced by a background verification (D-PERF-008 4.6)");
        }

        // 提前起跑的 P6s 不得改共享的输出层表：标记不支持并抛出，提交点在原位串行重跑。只判 _currentStage 的旧检查读的是前台阶段号，拦不住后台。
        ThrowIfEarly(nameof(ReplaceOutputLayers));
        if (_currentStage != StageIds.Support || _inParallel || _layersReplaced)
        {
            throw new InvalidOperationException("the output layer plan may be replaced once, by the P6s whole-stage body (ADR-048)");
        }

        LayerPlan plan = _plan ?? throw new InvalidOperationException("layer plan not available");
        _layers = final;
        _layerRanks = RanksOf(plan, final);
        _layersReplaced = true;
    }

    private static int[]? RanksOf(LayerPlan plan, OutputLayerPlan final)
    {
        int k = 1, run = 0;
        for (int j = 0; j < final.Count; j++)
        {
            run = final[j].Units.Length == 0 ? run + 1 : 0;
            k = Math.Max(k, run + 1);
        }

        var ranks = new int[final.Count];
        int next = -1, sub = 0;
        for (int j = final.Count - 1; j >= 0; j--)
        {
            if (final[j].Units.Length > 0)
            {
                Paths.UnitRef u = final[j].Units[0];
                next = plan.RankOfSlot(plan.Slot(u.Group, u.GroupLayer));
                ranks[j] = checked((next * k) + k - 1);
                sub = k - 2;
            }
            else
            {
                if (next < 0 || sub < 0)
                {
                    throw new InvalidOperationException("support-only output layer " + (j + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " has no object layer above it (ADR-048 item 5)");
                }

                ranks[j] = checked((next * k) + sub--);
            }
        }

        return k == 1 ? null : ranks;
    }

    /// <summary>记下当前阶段读了输出层表：表由 P5a 写，P6s 可能替换过，P6s 之后读到的是两者的结果。</summary>
    private void ReadsLayers()
    {
        if (Reads is { } reads)
        {
            int current = CurrentStage;
            reads.AddUpstream(current, StageIds.PostSliceChecks);
            if (current > StageIds.Support)
            {
                reads.AddUpstream(current, StageIds.Support);
            }
        }
    }

    private int OutputLayerRank(LayerPlan plan, OutputLayerPlan layers, int j)
    {
        if (_layerRanks is int[] r)
        {
            return r[j];
        }

        Paths.UnitRef u = layers[j].Units[0];
        return plan.RankOfSlot(plan.Slot(u.Group, u.GroupLayer));
    }

    private void RequireEdge(int producer)
    {
        int current = CurrentStage;
        if (current >= 0 && current != producer && !_graph[current].HasDataEdgeTo(producer))
        {
            throw new InvalidOperationException(
                "stage " + current.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " reads the output of stage " + producer.ToString(System.Globalization.CultureInfo.InvariantCulture) + " without a data edge");
        }
    }

    /// <summary>当前执行的阶段写出本阶段输出（任何类型；按单元阶段为槽位数组）。</summary>
    public void Publish(object output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (_early.Value is { } early)
        {
            early.Output = output; // 提交时才写入输出表
            return;
        }

        if (_currentStage < 0)
        {
            throw new InvalidOperationException("no stage is running");
        }

        SetOutput(_currentStage, output);
    }

    /// <summary>读取上游阶段的输出；只允许已登记为数据边的上游，所有构建生效。</summary>
    public T Upstream<T>(int upstreamStageId)
        where T : class
    {
        ThrowIfFinished();
        int current = CurrentStage;
        if (!_graph[current].HasDataEdgeTo(upstreamStageId))
        {
            throw new InvalidOperationException(
                "stage " + current.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " has no data edge to stage " + upstreamStageId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        ThrowIfReleased(current, upstreamStageId);
        Reads?.AddUpstream(current, upstreamStageId);
        IReadOnlyDictionary<int, object> outputs = _early.Value is { } early ? early.Upstream(upstreamStageId) : _outputs;

        return outputs.TryGetValue(upstreamStageId, out object? o) && o is T t
            ? t
            : throw new InvalidOperationException("upstream output missing or of unexpected type");
    }

    /// <summary>
    /// 同 <see cref="Upstream{T}"/>，但上游输出缺失或类型不符时返回 false 而不抛出（P8 在 P7t 未发布 <c>ToolchangePlan</c> 时走单耗材回退路径）。
    /// 数据边检查不放宽：没有登记的数据边照样抛出。
    /// </summary>
    public bool TryUpstream<T>(int upstreamStageId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? value)
        where T : class
    {
        ThrowIfFinished();
        int current = CurrentStage;
        if (!_graph[current].HasDataEdgeTo(upstreamStageId))
        {
            throw new InvalidOperationException(
                "stage " + current.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " has no data edge to stage " + upstreamStageId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        ThrowIfReleased(current, upstreamStageId);
        Reads?.AddUpstream(current, upstreamStageId); // 没有时也记：没有同样是读到的结果
        IReadOnlyDictionary<int, object> outputs = _early.Value is { } early ? early.Upstream(upstreamStageId) : _outputs;

        value = outputs.TryGetValue(upstreamStageId, out object? o) ? o as T : null;
        return value is not null;
    }

    /// <summary>按单元并行运行当前阶段（键按合并序），记录失败与警告，返回槽位并发布。</summary>
    /// <summary>仅供测试：<see cref="RunUnits{T}"/> 开始时交出本阶段所用的层计划，供测试独立推出预期单元，与 <see cref="StageExecutor.UnitRunProbe"/> 的完成事件比对。生产代码不设置。</summary>
    internal static readonly System.Threading.AsyncLocal<Action<int, LayerPlan>?> UnitPlanProbe = new();

    /// <param name="body">单元体。</param>
    /// <param name="byMergeOrder">按合并序逐项动态取（<see cref="StageExecutor.RunParallel{T}"/> 的 <c>slotAt</c>）；只改开工次序。</param>
    /// <param name="progressWeight">各槽位的进度权重（只用于显示）；null 时按单元数。</param>
    public UnitSlot<T>[] RunUnits<T>(Func<UnitContext, T> body, bool byMergeOrder = false, Func<int, long>? progressWeight = null)
        where T : class => RunUnits(body, null, byMergeOrder, progressWeight);

    /// <summary>同上；<paramref name="copies"/> 给出的单元不执行，取来源单元结果的平移（D-PERF-011）。</summary>
    internal UnitSlot<T>[] RunUnits<T>(Func<UnitContext, T> body, CopiedSlots<T>? copies, bool byMergeOrder = false, Func<int, long>? progressWeight = null)
        where T : class
    {
        ThrowIfEarly(nameof(RunUnits));
        LayerPlan plan = _plan ?? throw new InvalidOperationException("layer plan not available");
        Reads?.AddUpstream(_currentStage, StageIds.Slice);
        UnitPlanProbe.Value?.Invoke(_currentStage, plan);
        UnitSlot<T>[] slots;
        _inParallel = true;
        try
        {
            slots = StageExecutor.RunParallel(_currentStage, _graph[_currentStage].Name, plan.UnitCount, plan.RankOfSlot, body, Options, copies, byMergeOrder ? plan.SlotAtRank : null, progressWeight);
        }
        finally
        {
            _inParallel = false;
        }

        Collect<T>(slots);
        Publish(slots);
        return slots;
    }

    /// <summary>按输出层并行运行当前阶段（键为该层首单元的合并序）。</summary>
    public UnitSlot<T>[] RunOutputLayers<T>(Func<UnitContext, T> body)
        where T : class
    {
        ThrowIfEarly(nameof(RunOutputLayers));
        LayerPlan plan = _plan ?? throw new InvalidOperationException("layer plan not available");
        OutputLayerPlan layers = _layers ?? throw new InvalidOperationException("output layer plan not available");
        Reads?.AddUpstream(_currentStage, StageIds.Slice);
        ReadsLayers();
        UnitSlot<T>[] slots;
        _inParallel = true;
        try
        {
            slots = StageExecutor.RunParallel(
                _currentStage,
                _graph[_currentStage].Name,
                layers.Count,
                o => OutputLayerRank(plan, layers, o),
                body,
                Options);
        }
        finally
        {
            _inParallel = false;
        }

        Collect<T>(slots);
        Publish(slots);
        return slots;
    }

    /// <summary>到目前为止登记的场景警告（P7t 空层判定据此不重复发切片后校验已发过的空层警告）。</summary>
    internal IReadOnlyList<SceneIssue> SceneWarnings => _sceneWarnings;

    public void AddSceneIssues(IEnumerable<SceneIssue> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        ThrowIfEarly(nameof(AddSceneIssues));
        _sceneWarnings.AddRange(warnings);
        _sceneValidated = true;
        _sceneValidatedIn = _currentStage;
        _reusedSceneValidated |= _currentStage is >= SliceResumePoint.FirstReusedStage and < SliceResumePoint.ResumeStage;
    }

    /// <summary>第一次运行：在 P3、P6s 之前记下续切点。运行之后由 <see cref="SliceRunner"/> 在以挪塔结束时交给调用方。</summary>
    internal bool KeepResumePoint { get; init; }

    /// <summary>第二次运行：P3–P6 沿用这份状态，不执行。</summary>
    internal SliceResumePoint.State? ResumeFrom
    {
        get => _resumeFrom;
        init
        {
            _resumeFrom = value;
            _resuming = value is not null;
        }
    }

    // 续切状态在 P3 写回输出表后即放掉；跳过 P3–P6 的判断用 _resuming。
    private SliceResumePoint.State? _resumeFrom;
    private readonly bool _resuming;

    internal SliceResumePoint.State? CapturedResume { get; private set; }

    private (int Warnings, int R1, int NotDone, int SceneWarnings, int SceneErrors, int SupportReasons, int Deferred)? _resumeMarks;
    private bool _reusedSceneValidated;

    // 第一次运行进入 P6s 时的运行记录长度与标志（P6s 写的段 = 标记到进入 PB 之前）。
    private (int Warnings, int R1, int NotDone, int SceneWarnings, int SceneErrors, int SupportReasons, int Deferred, bool SceneValidated, bool SupportJudged)? _supportMarks;

    /// <summary>第二次运行：续切状态带第一次的 P6s 结果时，在 P6s 处先用、后台核对。</summary>
    internal bool SpeculateSupport { get; init; }

    // 第二次运行：可先用的 P6s 结果（P3 写回续切状态时取出；P6s 处用掉或放弃）。
    private SliceResumePoint.SupportCapture? _resumeSupport;

    // 核对完成之前保留的续切状态：否决时交给第三次运行；通过或不先用即放掉。
    private SliceResumePoint.State? _fallback;

    // 后台核对与先用的结果；核对完成即置 null。
    private EarlyStage? _verify;
    private SliceResumePoint.SupportCapture? _speculated;
    private bool _rejected;

    /// <summary>最后开始（或续切跳过）的阶段号：再跑一次时据此不重复报已报过的阶段进度。</summary>
    internal int LastExecutedStage => _lastExecutedStage;

    /// <summary>本次运行在 P6s 处先用了第一次的结果（仅测试与诊断）。</summary>
    internal bool SupportSpeculated { get; private set; }

    /// <summary>先用被核对否决时为续切状态（调用方据此不先用、再跑一次），否则 null。本次运行的结局作废。</summary>
    internal SliceResumePoint.State? SpeculationFallback { get; private set; }

    /// <summary>进入 P3 之前记下各运行记录表的长度。</summary>
    private void MarkResume() =>
        _resumeMarks = (_warnings.Count, _recordedR1.Count, _notDone.Count, _sceneWarnings.Count, _sceneErrors.Count, _supportReasons.Count, _deferred.Count);

    /// <summary>进入 P6s 之前取 P3–P6 的输出引用、层计划、输出层表与键表、运行记录段。P3–P6 写过"不支持"原因、场景错误或登记过延后校验时不留（照旧从头切）。</summary>
    private void CaptureResume()
    {
        if (_resumeMarks is not { } m || _supportReasons.Count != m.SupportReasons || _sceneErrors.Count != m.SceneErrors || _deferred.Count != m.Deferred)
        {
            return;
        }

        var outputs = new List<KeyValuePair<int, object>>();
        foreach (StageDescriptor s in _graph.Stages)
        {
            if (s.Id >= SliceResumePoint.FirstReusedStage && s.Id < SliceResumePoint.ResumeStage)
            {
                if (!_outputs.TryGetValue(s.Id, out object? o))
                {
                    return;
                }

                outputs.Add(new(s.Id, o));
            }
        }

        CapturedResume = new SliceResumePoint.State(
            outputs,
            _plan,
            _layers,
            _layerRanks,
            _warnings.GetRange(m.Warnings, _warnings.Count - m.Warnings).ToArray(),
            _recordedR1.GetRange(m.R1, _recordedR1.Count - m.R1).ToArray(),
            _notDone.GetRange(m.NotDone, _notDone.Count - m.NotDone).ToArray(),
            _sceneWarnings.GetRange(m.SceneWarnings, _sceneWarnings.Count - m.SceneWarnings).ToArray(),
            _reusedSceneValidated)
        {
            // 只带 P3–P6：沿用上一次切片时表里已有 P6s 起的记录，它们对应的是本次的塔位，不能随挪塔后的运行留下。
            Records = [.. _records.Where(static r => r.Key < SliceResumePoint.ResumeStage).Select(static r => r.Value)],
        };
    }

    private void RestoreResume(SliceResumePoint.State state)
    {
        foreach (StageRecord r in state.Records)
        {
            _records[r.Stage] = r;
        }

        foreach (KeyValuePair<int, object> kv in state.Outputs)
        {
            SetOutput(kv.Key, kv.Value);
        }

        _plan = state.Plan;
        _layers = state.Layers;
        _layerRanks = state.LayerRanks;
        _warnings.AddRange(state.Warnings);
        _recordedR1.AddRange(state.RecordedR1);
        _notDone.AddRange(state.NotDone);
        _sceneWarnings.AddRange(state.SceneWarnings);
        _sceneValidated |= state.SceneValidated;
        if (SpeculateSupport && state.Support is { } support)
        {
            _resumeSupport = support;
            _fallback = state;
        }
    }

    /// <summary>第一次运行进入 P6s 时记下运行记录长度与标志。</summary>
    private void MarkSupport() =>
        _supportMarks = (_warnings.Count, _recordedR1.Count, _notDone.Count, _sceneWarnings.Count, _sceneErrors.Count, _supportReasons.Count, _deferred.Count, _sceneValidated, _supportJudged);

    /// <summary>第一次运行进入 PB 之前记下 P6s 的输出、警告段与提示。P6s 失败、写过 R1 / "未做" / 场景项 / "不支持"原因、登记过延后校验、替换过输出层表，或阶段体不给提示时不记（后台核对做不到）。</summary>
    private void CaptureSupport(IReadOnlyDictionary<int, StageBody> bodies)
    {
        if (CapturedResume is not { } captured || _supportMarks is not { } m || _minFailure is not null || _layersReplaced
            || _recordedR1.Count != m.R1 || _notDone.Count != m.NotDone || _sceneWarnings.Count != m.SceneWarnings || _sceneErrors.Count != m.SceneErrors
            || _supportReasons.Count != m.SupportReasons || _deferred.Count != m.Deferred || _sceneValidated != m.SceneValidated || _supportJudged != m.SupportJudged
            || !_outputs.TryGetValue(StageIds.Support, out object? output)
            || !bodies.TryGetValue(StageIds.Support, out StageBody? body) || body.ReuseHint is not { } hint)
        {
            return;
        }

        CapturedResume = captured with { Support = new SliceResumePoint.SupportCapture(output, _warnings.GetRange(m.Warnings, _warnings.Count - m.Warnings).ToArray(), hint) };
    }

    /// <summary>第二次运行在 P6s 处，门槛通过时先用第一次的结果，并在后台按本次配置照常执行 P6s 以待核对；门槛不过时返回 false。</summary>
    private bool TrySpeculateSupport(StageDescriptor stage, StageBody body, SliceResumePoint.SupportCapture capture)
    {
        _resumeSupport = null;
        _started = true;
        _lastExecutedStage = stage.Id;
        _supportReasonsBeforeStage = _supportReasons.Count;
        _currentStage = stage.Id;
        _stageSink = new StageWarningSink(stage.Id, _layers);
        bool gate;
        try
        {
            gate = body.MayReuseOutput(this, capture.Output, capture.Hint);
        }
#pragma warning disable CA1031 // 门槛只决定先不先用：出错按否，阶段体在原位照常执行、照常报错。
        catch (Exception)
#pragma warning restore CA1031
        {
            gate = false;
        }

        if (!gate)
        {
            _fallback = null;
            return false;
        }

        var snapshot = new Dictionary<int, object>();
        foreach (StageEdge e in stage.Upstream)
        {
            if (e.Kind == EdgeKind.Data && _outputs.TryGetValue(e.StageId, out object? o))
            {
                snapshot[e.StageId] = o;
            }
        }

        // 核对不接进度回调（只用于显示，免得进度倒退）；取消与运行联动。
        var verify = new EarlyStage(stage.Id, stage.Id, new StageWarningSink(stage.Id, _layers), snapshot.ToFrozenDictionary(),
            new RunOptions(_options.MaxDegreeOfParallelism, _options.Schedule, _options.Cancellation, null))
        {
            Verification = true,
        };
        _verify = verify;
        _speculated = capture;
        verify.Start(() =>
        {
            _early.Value = verify;
            try
            {
                body.Execute(this);
            }
#pragma warning disable CA1031 // 核对时比较（异常即否决，D-PERF-008 4.2 第 3 条）。
            catch (Exception ex)
#pragma warning restore CA1031
            {
                verify.Error = ExceptionDispatchInfo.Capture(ex);
            }
        });

        AnnounceStage(stage.Id);
        SetOutput(stage.Id, capture.Output);
        _warnings.AddRange(capture.Warnings);
        SupportSpeculated = true;
        return true;
    }

    /// <summary>等后台核对结束并比较。不同（含后台异常、不支持）即否决：<see cref="SpeculationFallback"/> 交出续切状态，本次运行作废。</summary>
    private bool ResolveVerification()
    {
        if (_verify is not { } verify)
        {
            return !_rejected;
        }

        _verify = null;
        SliceResumePoint.SupportCapture capture = _speculated ?? throw new InvalidOperationException("speculated support missing");
        _speculated = null;
        verify.Join();
        bool same = !verify.Unsupported && verify.Error is null && !SliceResumePoint.ForceSupportMismatch.Value
            && verify.Output is { } output && Support.SupportPlanEquality.Same(output, capture.Output)
            && Warnings.WarningRecordEquality.Same(verify.Sink.Take(), capture.Warnings);
        _rejected = !same;
        if (same && TryValueReads(StageIds.Support, out object? values))
        {
            // 先用的结果经核对证明与按本次配置算出的相同：读过的键与上游取核对那次执行的（D-PERF-012 3.6）。
            Keep(new StageRecord(StageIds.Support, capture.Output, capture.Warnings, [], [], false, null, null, null, Log(StageIds.Support), values, Reads?.UpstreamsOf(StageIds.Support) ?? [], StageBytes.Of(capture.Output)));
        }

        SpeculationFallback = same ? null : _fallback;
        _fallback = null;
        return same;
    }

    /// <summary>运行异常退出或取消时：取消后台核对并等它结束，结果丢弃。</summary>
    private void DiscardVerification()
    {
        if (_verify is { } verify)
        {
            _verify = null;
            _speculated = null;
            _fallback = null;
            verify.Discard();
        }
    }

    // ------------------------------------------------------------------ 沿用上一次切片的阶段输出（D-PERF-012）

    /// <summary>读取记录；null 为本次运行既不记也不留。</summary>
    internal StageReads? Reads { get; init; }

    /// <summary>上一次切片留下的内容；进入 P3 之前用掉。</summary>
    internal SliceMemory.Content? Previous
    {
        get => _previous;
        init => _previous = value;
    }

    /// <summary>留给下一次的上限（字节，<see cref="StageBytes"/> 口径）：超出即不再留，已记下的放掉，免得本次运行的峰值随之升高。</summary>
    internal long MemoryLimit { get; init; } = long.MaxValue;

    /// <summary>仅测试与诊断：本次沿用的阶段号，升序。</summary>
    internal IReadOnlyCollection<int> ReusedStages => _reusedStages;

    /// <summary>仅测试与诊断：留有记录而没有沿用的阶段号与原因（变了的一个键，或 "P" 加要重算的上游阶段号）。</summary>
    internal IReadOnlyDictionary<int, string> ReuseMisses => _reuseMisses;

    /// <summary>仅测试与诊断：没有沿用任何阶段的原因（底子第一处不同的名字）。</summary>
    internal string? ReuseRefused { get; private set; }

    private SliceMemory.Content? _previous;
    private readonly SortedSet<int> _reusedStages = [];
    private readonly SortedDictionary<int, string> _reuseMisses = [];

    // 判定可以沿用、尚未轮到的阶段。
    private readonly SortedDictionary<int, StageRecord> _reuse = [];

    // 键与其余上游都没变，只等一个要重算、会比较输出的上游（键）的阶段；与该上游上一次的输出。
    private readonly Dictionary<int, (object Before, List<StageRecord> Waiting)> _pending = [];
    private IReadOnlyDictionary<int, StageBody>? _bodies;

    // 本次运行各阶段的记录（含沿用的与续切写回的）；全部对本次的底子成立。
    private readonly SortedDictionary<int, StageRecord> _records = [];
    private SupportCheckResult? _checks;
    private bool _overLimit;

    /// <summary>一个阶段开始前各运行记录表的长度与标志。</summary>
    private readonly record struct RunMarks(int Warnings, int R1, int NotDone, int SceneWarnings, int SceneErrors, int SupportReasons, int Deferred, bool SupportJudged, bool LayersReplaced);

    private RunMarks Marks() =>
        new(_warnings.Count, _recordedR1.Count, _notDone.Count, _sceneWarnings.Count, _sceneErrors.Count, _supportReasons.Count, _deferred.Count, _supportJudged, _layersReplaced);

    private ConfigReadLog Log(int stage) => Reads?.Config(stage) ?? new ConfigReadLog();

    /// <summary>
    /// 进入 P3 之前一次判完哪些阶段沿用（3.3）：两次的底子相同；该阶段读过的键没变；它读过的 P3–P7 上游都沿用。其余旧记录随 <see cref="_previous"/> 放掉。
    /// 判定出错按不能沿用处理。
    /// </summary>
    private void DecideReuse()
    {
        if (_previous is not { } previous)
        {
            return;
        }

        _previous = null;
        try
        {
            if (Base() is not { } now)
            {
                return;
            }

            ReuseRefused = SliceBase.Difference(previous.Base, now);
            if (ReuseRefused is not null)
            {
                return;
            }

            foreach (StageRecord r in previous.Stages.Values)
            {
                string? changed = r.ChangedRead(previous.Base.Config, now.Config) ?? (ChangedValues(r) ? "values" : null);
                List<int> upstreams = ChangedUpstreams(r);
                if (changed is null && upstreams.Count == 0)
                {
                    _reuse.Add(r.Stage, r);
                    continue;
                }

                _reuseMisses.Add(r.Stage, changed ?? "P" + upstreams[0].ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (changed is null && upstreams.Count == 1 && previous.Stages.TryGetValue(upstreams[0], out StageRecord? upstream) && BodyOf(upstreams[0])?.SameOutput is not null)
                {
                    if (!_pending.TryGetValue(upstreams[0], out (object Before, List<StageRecord> Waiting) p))
                    {
                        _pending.Add(upstreams[0], p = (upstream.Output, []));
                    }

                    p.Waiting.Add(r);
                }
            }

            // 都对本次的底子成立：本次在轮到它们之前结束（取消、失败）时照样留给下一次。
            foreach (StageRecord r in _reuse.Values)
            {
                Keep(r);
            }
        }
#pragma warning disable CA1031 // 判定只决定沿不沿用：出错即从头切（D-PERF-012 第 5 节）。
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _reuse.Clear();
            _pending.Clear();
            _records.Clear();
            ReuseRefused = ex.GetType().Name;
        }
    }

    private StageBody? BodyOf(int stage) => _bodies is { } b && b.TryGetValue(stage, out StageBody? body) ? body : null;

    /// <summary>阶段经不记读键的视图取用的值与上一次的不同。</summary>
    private bool ChangedValues(StageRecord r) => !Equals(r.Values, BodyOf(r.Stage)?.ValueReads(this));

    /// <summary>本阶段读过、本次要重算的上游阶段。</summary>
    private List<int> ChangedUpstreams(StageRecord r)
    {
        var changed = new List<int>();
        foreach (int u in r.Upstreams)
        {
            if (u >= StageReads.First && !_reuse.ContainsKey(u))
            {
                changed.Add(u);
            }
        }

        return changed;
    }

    /// <summary>
    /// 阶段 <paramref name="stage"/> 重算完：输出与上一次的相同时，只等它的下游改为沿用（3.3）。例：改外墙速度后，自动 brim 宽度照公式要重算，算出的 brim 通常不变，
    /// 路径规划不必跟着重算。比较出错按不同处理。
    /// </summary>
    private void SettlePending(int stage)
    {
        if (!_pending.Remove(stage, out (object Before, List<StageRecord> Waiting) p) || _minFailure is not null || !_records.ContainsKey(stage) || BodyOf(stage)?.SameOutput is not { } same)
        {
            return;
        }

        try
        {
            if (!same(p.Before, _outputs[stage]))
            {
                return;
            }
        }
#pragma warning disable CA1031 // 只决定沿不沿用
        catch (Exception)
#pragma warning restore CA1031
        {
            return;
        }

        foreach (StageRecord r in p.Waiting)
        {
            _reuse.Add(r.Stage, r);
            _reuseMisses.Remove(r.Stage);
            Keep(r);
        }
    }

    /// <summary>本次的底子（P0–P2 的输出）；还没有跑完 P2 时为 null。</summary>
    internal SliceBase? Base() =>
        _checks is { } checks && _outputs.TryGetValue(StageIds.Load, out object? load) && load is PreparedScene scene
        && _outputs.TryGetValue(StageIds.ConfigCompose, out object? config) && config is M4ConfigOutput c ? new SliceBase(scene, c, checks) : null;

    /// <summary>沿用：不执行，把它上次写下的东西写回同一位置；进度照常按阶段报。</summary>
    private void Restore(StageDescriptor stage, StageRecord kept)
    {
        _started = true;
        _lastExecutedStage = stage.Id;
        _currentStage = stage.Id;
        SetOutput(stage.Id, kept.Output);
        if (kept.Plan is { } plan)
        {
            _plan = plan;
        }

        if (kept.Layers is { } layers)
        {
            _layers = layers;
            _layerRanks = kept.LayerRanks;
            _layersReplaced |= stage.Id == StageIds.Support;
        }

        _warnings.AddRange(kept.Warnings);
        _notDone.AddRange(kept.NotDone);
        _sceneWarnings.AddRange(kept.SceneWarnings);
        _sceneValidated |= kept.SceneValidated;
        _reusedSceneValidated |= kept.SceneValidated && stage.Id < SliceResumePoint.ResumeStage;
        _reusedStages.Add(stage.Id);
        AnnounceStage(stage.Id);
        if (stage.Id == StageIds.Infill)
        {
            AnnouncePhase(NativeStatus.InfillToolpathPhase);
        }
    }

    /// <summary>阶段正常结束后形成它的记录。失败、写过"不支持"原因 / 已记录 R1 / 场景错误、登记过延后校验的不记：它们不只由输出表达。</summary>
    private void RecordStage(int stage, RunMarks m)
    {
        if (Reads is not { KeysRecorded: true } || !StageReads.Covers(stage) || _overLimit || _minFailure is not null || _recordedR1.Count != m.R1 || _sceneErrors.Count != m.SceneErrors
            || _supportReasons.Count != m.SupportReasons || _deferred.Count != m.Deferred || _supportJudged != m.SupportJudged
            || !_outputs.TryGetValue(stage, out object? output))
        {
            return;
        }

        if (!TryValueReads(stage, out object? values))
        {
            return;
        }

        bool layers = stage == StageIds.PostSliceChecks || _layersReplaced != m.LayersReplaced;
        Keep(new StageRecord(
            stage,
            output,
            [.. _warnings.GetRange(m.Warnings, _warnings.Count - m.Warnings)],
            [.. _notDone.GetRange(m.NotDone, _notDone.Count - m.NotDone)],
            [.. _sceneWarnings.GetRange(m.SceneWarnings, _sceneWarnings.Count - m.SceneWarnings)],
            _sceneValidatedIn == stage,
            stage == StageIds.Slice ? _plan : null,
            layers ? _layers : null,
            layers ? _layerRanks : null,
            Log(stage),
            values,
            Reads.UpstreamsOf(stage),
            StageBytes.Of(output)));
    }

    // 留不留记录不影响本次切片：读不出就不留。
    private bool TryValueReads(int stage, out object? values)
    {
        try
        {
            values = BodyOf(stage)?.ValueReads(this);
            return true;
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            values = null;
            return false;
        }
    }

    private void Keep(StageRecord record)
    {
        if (Reads is not { KeysRecorded: true } || _overLimit)
        {
            return;
        }

        _records[record.Stage] = record;
        long bytes = 0;
        foreach (StageRecord r in _records.Values)
        {
            bytes += r.Bytes;
        }

        if (bytes > MemoryLimit)
        {
            _overLimit = true;
            _records.Clear();
        }
    }

    /// <summary>
    /// 运行结束后交给下一次的内容；没有可留的为 null。没走到 <see cref="DecideReuse"/>（P2 之前结束）时原样交回上一次的：
    /// 本次的 P0–P2 输出不得与上一次的阶段记录配在一起。先用旧支撑被否决的运行作废，不交。
    /// </summary>
    internal SliceMemory? TakeMemory()
    {
        if (_previous is { } untouched)
        {
            _previous = null;
            return new SliceMemory(untouched);
        }

        if (_rejected || _records.Count == 0 || Base() is not { } @base)
        {
            return null;
        }

        // 挂在输出上、下一次用不到的东西不留：逐空驶的记忆表、P5 登记的接缝预算。
        foreach (StageRecord r in _records.Values)
        {
            if (r.Output is UnitSlot<LayerToolpaths>[] paths)
            {
                foreach (UnitSlot<LayerToolpaths> s in paths)
                {
                    s.Value?.RetractZones?.ForgetTravels();
                }
            }
            else if (r.Output is UnitSlot<Walls.WallUnitResult>[] walls)
            {
                Walls.Seams.SeamPlacer.Forget(walls);
            }
        }

        return new SliceMemory(new SliceMemory.Content(@base, _records));
    }

    public void InjectWarnings(IEnumerable<WarningRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (_started)
        {
            throw new InvalidOperationException("warnings may only be injected before the first stage starts (R-0031 I-3)");
        }

        _warnings.AddRange(records);
    }

    /// <summary>E-SUP-STATIC 的消息：固定前缀加第一条原因的消息，多于一条时注明其余条数。原因次序确定，消息与线程数无关。</summary>
    internal static Messages.MessageText StaticUnsupportedMessage(IReadOnlyList<SupportReason> reasons) =>
        Messages.MessageTable.Text("E-SUP-STATIC", ("code", reasons.Count > 0 ? reasons[0].Code : null), ("reason", reasons.Count > 0 ? reasons[0].Text.Text : null), ("more", More(reasons.Count)));

    /// <summary>"其余 N 条"的 N（只有一条或没有时为 null，消息省去该段）。</summary>
    private static string? More(int count) => count > 1 ? (count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>结束兜底的消息：首条已记录 R1 的说明，多于一条时注明其余条数。</summary>
    /// <summary>
    /// 已记录 R1 的报告：P6r 报告点与结束兜底共用。按单元键排序（同键保持写入次序）：主原因码为 <see cref="UnreportedR1Code"/>，位置取键最小一条；
    /// 消息为首条原文，多条时附 "(+N more …)"；<c>support.reasons</c> 列全部（符合 <paramref name="include"/> 的）已记录 R1。没有时 null。
    /// </summary>
    internal (string Code, Messages.MessageText Text, SupportReason[] Reasons, Warnings.WarningLocation? Location)? RecordedR1Outcome(Func<RecordedR1, bool> include)
    {
        ArgumentNullException.ThrowIfNull(include);
        RecordedR1[] sorted = SortByKey(_recordedR1, static r => r.UnitKey);
        var reasons = new List<SupportReason>(sorted.Length);
        RecordedR1? head = null;
        foreach (RecordedR1 r in sorted)
        {
            if (include(r))
            {
                head ??= r;
                reasons.Add(r.Reason);
            }
        }

        if (head is null)
        {
            return null;
        }

        return (UnreportedR1Code, UnreportedR1Message(reasons), [.. reasons], head.Location);
    }

    /// <summary>整体阶段体（P6r）报告已记录的 R1：有则以"不支持"结束（CLI 退出码 3，Worker 回退）。<paramref name="include"/> 供仅测试装配只报部分。</summary>
    internal void ReportRecordedR1(Func<RecordedR1, bool> include)
    {
        ThrowIfEarly(nameof(ReportRecordedR1));
        if (RecordedR1Outcome(include) is { } o)
        {
            throw new PipelineFailureException(GeoErrorCategory.Unsupported, o.Text, o.Location, o.Reasons);
        }
    }

    internal static Messages.MessageText UnreportedR1Message(IReadOnlyList<SupportReason> reasons) =>
        Messages.MessageTable.Text(UnreportedR1Code + ".recorded", ("code", reasons[0].Code), ("reason", reasons[0].Text.Text), ("more", More(reasons.Count)));

    /// <summary>依次执行阶段体（按阶段图顺序；缺少阶段体的阶段视为"已提供"，其输出须事先 <see cref="Provide"/>）。</summary>
    public RunResult Execute(IReadOnlyDictionary<int, StageBody> bodies) => Execute(bodies, int.MaxValue);

    /// <summary>测试用：只执行到阶段 <paramref name="lastStage"/>（含），之后的阶段不启动；用真实注册表测单个阶段体。</summary>
    internal RunResult Execute(IReadOnlyDictionary<int, StageBody> bodies, int lastStage)
    {
        if (_finished || _started)
        {
            throw new InvalidOperationException("a pipeline run can be executed only once (R-0031 L-2)");
        }

        _bodies = bodies;
        try
        {
            return ExecuteCore(bodies, lastStage);
        }
        finally
        {
            // 取消、内部异常退出时同样取消并等完未提交的提前起跑阶段，不留后台线程。
            DiscardEarly();
            DiscardVerification(); // 同样不留后台核对

            // 延后校验在运行结束前一律等完（取消与异常退出也一样；结果语义不变），不在运行之后仍占用流与路径。
            foreach (DeferredCheck c in _deferred)
            {
                c.WaitQuietly();
            }

            _finished = true;   // K-2：Execute 返回后不能再读阶段输出、写原因或产品
            _currentStage = -1;
            _stageSink = null;
        }
    }

    /// <summary>阶段开始执行前的回调（原版进度，<see cref="NativeStatus"/>）：在顺序阶段循环里按阶段次序调用，提前起跑的阶段也在其提交位置调用。</summary>
    internal Action<int, PipelineRun>? StageStarting { get; init; }

    /// <summary>阶段内的进度锚点（如 <see cref="NativeStatus.InfillToolpathPhase"/>）：经 <see cref="StageStarting"/> 报，同阶段开始。</summary>
    internal void AnnouncePhase(int phaseId) => AnnounceStage(phaseId);

    // 进度只用于显示：接收方出错不影响切片结果。
    private void AnnounceStage(int stageId)
    {
        try
        {
            StageStarting?.Invoke(stageId, this);
        }
#pragma warning disable CA1031 // 进度上报失败不转为切片失败（显示用，同 PipelineProgress）。
        catch (Exception)
#pragma warning restore CA1031
        {
            // 取消由流水线自己的取消令牌检查处理。
        }
    }

    internal List<Slicing.MultiHead.RegionRunWarning>? RegionValidateWarnings { get; init; }

    /// <summary>运行结束后至此收到的全部警告（预载与各阶段，带物体名）：失败的结果不带警告，切片前检查（<see cref="SliceRunner.PreSliceCheck"/>）照原版在报错时也给出警告时取用。</summary>
    internal IReadOnlyList<WarningRecord> CollectedWarnings => WithObjectNames(_warnings, _objects);

    private RunResult ExecuteCore(IReadOnlyDictionary<int, StageBody> bodies, int lastStage)
    {
        ArgumentNullException.ThrowIfNull(bodies);
        CancellationToken token = Options.Cancellation;
        try
        {
            foreach (StageDescriptor stage in _graph.Stages)
            {
                if (stage.Id > lastStage)
                {
                    break;
                }

                if (_minFailure is not null)
                {
                    break; // 停止规则：更小 ID 的阶段已有失败
                }

                token.ThrowIfCancellationRequested();
                if (_resuming && stage.Id >= SliceResumePoint.FirstReusedStage && stage.Id < SliceResumePoint.ResumeStage)
                {
                    // 续切：P3–P6 不执行，在 P3 处一次写回；进度照常按阶段报。
                    _started = true;
                    _lastExecutedStage = stage.Id;
                    if (stage.Id == SliceResumePoint.FirstReusedStage)
                    {
                        RestoreResume(_resumeFrom ?? throw new InvalidOperationException("resume state already restored"));
                        _resumeFrom = null;
                    }

                    AnnounceStage(stage.Id);
                    if (stage.Id == StageIds.Infill)
                    {
                        AnnouncePhase(NativeStatus.InfillToolpathPhase); // 不执行的 P6 照样报它的阶段内锚点
                    }

                    ReleaseAfter(stage.Id);
                    continue;
                }

                if (KeepResumePoint && stage.Id == SliceResumePoint.FirstReusedStage)
                {
                    MarkResume();
                }
                else if (KeepResumePoint && stage.Id == SliceResumePoint.ResumeStage)
                {
                    CaptureResume();
                    MarkSupport();
                }
                else if (KeepResumePoint && stage.Id == StageIds.Brim)
                {
                    CaptureSupport(bodies);
                }

                if (stage.Id == StageReads.First && !_resuming)
                {
                    DecideReuse();
                }

                if (_reuse.Remove(stage.Id, out StageRecord? kept))
                {
                    Restore(stage, kept);
                    ReleaseAfter(stage.Id);
                    continue;
                }

                // 续切的第二次运行在 P6s 处先用第一次的结果，后台核对。
                if (stage.Id == StageIds.Support && _resumeSupport is { } capture && _pendingEarly is null && bodies.TryGetValue(stage.Id, out StageBody? speculated)
                    && TrySpeculateSupport(stage, speculated, capture))
                {
                    ReleaseAfter(stage.Id);
                    continue;
                }

                if (!bodies.TryGetValue(stage.Id, out StageBody? body))
                {
                    if (!_outputs.ContainsKey(stage.Id))
                    {
                        throw new InvalidOperationException("stage has neither a body nor a provided output: " + stage.Name);
                    }

                    ReleaseAfter(stage.Id);
                    continue;
                }

                _started = true;
                _lastExecutedStage = stage.Id;
                _supportReasonsBeforeStage = _supportReasons.Count;
                _currentStage = stage.Id;
                _stageSink = new StageWarningSink(stage.Id, _layers);
                RunMarks marks = Marks();
                EarlyStage? committing = null;
                if (_pendingEarly is { } pending && pending.Stage == stage.Id)
                {
                    committing = pending;
                    _pendingEarly = null;
                }
                else if (_pendingEarly is null)
                {
                    TryStartEarly(bodies, stage, lastStage);
                }

                AnnounceStage(stage.Id);
                try
                {
                    if (committing is null || !Commit(committing))
                    {
                        body.Execute(this);
                    }

                    _warnings.AddRange(_stageSink.Take());
                }
                catch (DeferredStageFailureException d)
                {
                    // 延后校验（Defer）的失败：照原样记在登记它的阶段名下，与该阶段内同步校验失败时相同。
                    Record(FailureRecord.FromException(d.InnerException!, UnitKey.StageLevel(d.StageId), d.StageName, default));
                }
                catch (SceneValidationException sv)
                {
                    // 任一时点出现错误项，所在阶段以前置条件阶段级失败结束，全部项并入同一份结果。
                    _sceneErrors.AddRange(sv.Errors);
                    _sceneWarnings.AddRange(sv.Warnings);
                    _sceneValidated = true;
                    Record(SceneValidationResult.Failure(stage.Id, stage.Name, sv.Errors));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
#pragma warning disable CA1031 // 阶段级失败转为失败记录（ADR-004 P4-4.1）。
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Record(FailureRecord.FromException(ex, UnitKey.StageLevel(stage.Id), stage.Name, default));
                }

                if (_rejected)
                {
                    break; // 先用被否决，本次运行作废，不再往下执行
                }

                // 本阶段写入了"不支持"原因，就以"不支持"阶段级失败结束，不论阶段体是否抛出；与同阶段的场景校验错误同时出现时前置条件优先（退出码 5），两类原因都保留。
                // 红线：原因中有 R2（如 WIPE_TOWER_TYPE1）时记为 E-SAFETY-REJECT（拒绝、不回退），只带 R2 原因，并优先于场景校验（5）、内部错误（70）与一切可回退失败。
                if (_supportReasons.Count > _supportReasonsBeforeStage)
                {
                    SupportReason[] safety = SafetyReasons(_supportReasons, _supportReasonsBeforeStage);
                    if (safety.Length > 0)
                    {
                        // R2（WIPE_TOWER_TYPE1 等）：拒绝、不回退，原因列本阶段全部 R2。
                        Record(new FailureRecord(GeoErrorCategory.Unsupported, SafetyMessage(safety[0]), UnitKey.StageLevel(stage.Id), default, safety));
                    }
                    else
                    {
                        Record(new FailureRecord(
                            GeoErrorCategory.Unsupported,
                            StaticUnsupportedMessage(_supportReasons),
                            UnitKey.StageLevel(stage.Id),
                            default,
                            _supportReasons));
                    }
                }

                if (stage.Id == StageIds.SupportAndPreSliceChecks)
                {
                    _checks = _outputs.TryGetValue(stage.Id, out object? checks) ? checks as SupportCheckResult : null; // 释放之前取：阶段记录的底子
                }

                RecordStage(stage.Id, marks);
                SettlePending(stage.Id);
                ReleaseAfter(stage.Id);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return RunResult.Cancelled;
        }

        // 判定结局之前核对先用的 P6s（失败、未出件的结局同样依赖支撑）；否决时本次运行作废（调用方再跑一次）。
        if (_verify is not null && !token.IsCancellationRequested)
        {
            ResolveVerification();
        }

        if (_rejected && !token.IsCancellationRequested)
        {
            DiscardEarly();
            return RunResult.Cancelled; // 作废：调用方见 SpeculationFallback 后丢弃本结局
        }

        // 未提交的提前起跑阶段（停止规则、lastStage 截止）在判定结局之前取消并等完，结果丢弃；等待期间的取消照旧优先（下方检查）。
        DiscardEarly();

        // 尚未被下游取用的延后校验在此汇合（下游阶段没有运行或没有取用时），失败照原样记在登记它的阶段名下。
        foreach (DeferredCheck c in _deferred)
        {
            if (c.Failure() is { } inner)
            {
                Record(FailureRecord.FromException(inner, UnitKey.StageLevel(c.StageId), c.StageName, default));
            }
        }

        if (token.IsCancellationRequested)
        {
            return RunResult.Cancelled; // 取消优先于错误
        }

        // 兜底（K-1）：有"不支持"原因却没有任何失败记录，补记一条"不支持"失败。
        if (_supportReasons.Count > 0 && _minFailure is null)
        {
            Record(new FailureRecord(GeoErrorCategory.Unsupported, StaticUnsupportedMessage(_supportReasons), UnitKey.StageLevel(StageIds.SupportAndPreSliceChecks), default, _supportReasons));
        }

        // 结束兜底：先判后报的 R1 已记录、却没有任何报告点以"不支持"结束时，补记一条"不支持"失败。已有失败时不走这里。
        // 原因取按单元键排序后的首条，support.reasons 带全部已记录 R1；键为最后执行阶段的阶段级键。
        if (FailClosedOnRecordedR1 && _minFailure is null && RecordedR1Outcome(static _ => true) is { } outcome)
        {
            Record(new FailureRecord(GeoErrorCategory.Unsupported, outcome.Text, UnitKey.StageLevel(_lastExecutedStage), outcome.Location ?? default, outcome.Reasons));
        }

        SceneValidationResult? scene = _sceneValidated ? new SceneValidationResult(_sceneErrors, _sceneWarnings) : null;

        // support 段合并静态判定的原因与运行期兜底失败（E-SUP-RUNTIME 等"不支持"类）的原因。
        // 以 E-SAFETY-REJECT 结束时只出安全拒绝的原因（同时命中的 R1 原因不写，如 WIPE_TOWER_TYPE 之于 WIPE_TOWER_TYPE1）。
        List<SupportReason> supportReasons = _minFailure is not null && IsSafetyReject(_minFailure) ? [] : [.. _supportReasons];
        if (_minFailure is { Category: GeoErrorCategory.Unsupported } f && f.ReasonCode != "E-SUP-STATIC")
        {
            if (f.Reasons.Length > 0)
            {
                supportReasons.AddRange(f.Reasons);
            }
            else
            {
                // 运行期"不支持"（例如几何模块的 GeoException）没有原因条目时，合成一条，使 supported 与退出码 3 一致。
                supportReasons.Add(new SupportReason("dynamic", f.ReasonCode, string.Empty, f.Text));
            }
        }

        SupportResult? support = _supportJudged || supportReasons.Count > 0 ? new SupportResult(supportReasons) : null;
        if (_minFailure is not null)
        {
            // 先判后报的旁路记录按单元键排序（同键保持写入次序），与调度无关。"未做"在安全拒绝与前置条件结局下不加。
            bool marks = !IsSafetyReject(_minFailure) && _minFailure.Category != GeoErrorCategory.Precondition;
            IReadOnlyList<SafetyCheckNotDone> notDone = marks ? SortByKey(_notDone, static r => r.UnitKey) : [];
            return new RunResult(StatusOf(_minFailure.Category), _minFailure, null, scene, support)
            {
                RecordedR1 = SortByKey(_recordedR1, static r => r.UnitKey),
                SafetyChecksNotDone = notDone,
                SafetyCheckCoverage = Pipeline.SafetyCheckCoverage.For(_minFailure, IsSafetyReject(_minFailure), notDone),
                TowerRelocation = TowerRelocation,
            };
        }

        // 成功结果同样带出旁路记录（生产路径中有 R1 记录的运行不会成功；只有显式关闭 FailClosedOnRecordedR1 的仅测试装配可见）。
        IReadOnlyList<SafetyCheckNotDone> okNotDone = SortByKey(_notDone, static r => r.UnitKey);
        return new RunResult(RunStatus.Ok, null, WithObjectNames(_warnings, _objects), scene, support, _products)
        {
            RecordedR1 = SortByKey(_recordedR1, static r => r.UnitKey),
            SafetyChecksNotDone = okNotDone,
            SafetyCheckCoverage = Pipeline.SafetyCheckCoverage.For(null, false, okNotDone),
            PathConflict = PathConflict,
        };
    }

    /// <summary>整体阶段体记录一条先判后报的 R1（单元阶段用 <see cref="UnitContext.RecordR1"/>）。键为当前阶段的阶段级键。</summary>
    public void RecordR1(SupportReason reason) => RecordR1(reason, null);

    /// <summary>同 <see cref="RecordR1(SupportReason)"/>，带位置（成为主码时作为失败的位置，<see cref="RecordedR1.Location"/>）。</summary>
    public void RecordR1(SupportReason reason, Warnings.WarningLocation? location)
    {
        ArgumentNullException.ThrowIfNull(reason.Key);
        ThrowIfFinished();
        ThrowIfEarly(nameof(RecordR1));
        if (_currentStage < 0 || _inParallel)
        {
            throw new InvalidOperationException("RecordR1 on the run is for whole-stage bodies; unit bodies use UnitContext.RecordR1");
        }

        _recordedR1.Add(new RecordedR1(UnitKey.StageLevel(_currentStage), reason) { Location = location });
    }

    private static T[] SortByKey<T>(List<T> items, Func<T, long> key)
    {
        T[] a = [.. items];
        Collections.StableSort.Sort(a, Comparer<T>.Create((x, y) => key(x).CompareTo(key(y))));
        return a;
    }

    /// <summary>产品字节（G-code、估算、预览、warnings.json）由最后的阶段体写入；只在成功的结果中返回。</summary>
    public void SetProducts(RunProducts products)
    {
        ArgumentNullException.ThrowIfNull(products);
        ThrowIfFinished();
        ThrowIfEarly(nameof(SetProducts));
        if (_currentStage < 0 || _inParallel)
        {
            throw new InvalidOperationException("products may only be set from a whole-stage body");
        }

        // 产品与定稿通知是运行内唯一对外的出口，先等核对；否决时不写产品、不通知，本次运行作废。
        if (!ResolveVerification())
        {
            throw new InvalidOperationException("speculated support rejected by verification; the run is discarded (D-PERF-008 4.2)");
        }

        Options.Cancellation.ThrowIfCancellationRequested(); // 等核对期间到达的取消：不写产品、不发定稿通知

        _products = products;
        if (_announceError is { } deferred)
        {
            _announceError = null;
            if (ReferenceEquals(_announced, products.Gcode))
            {
                deferred.Throw(); // 提前通知时监听者抛出的异常：在原通知位置（设产品时）报出，不抢在出口自检等错误之前
            }
        }

        Announce(products.Gcode, products.ValidationGcode);
    }

    /// <summary>阶段体在产品之前提前通知定稿字节：<paramref name="gcode"/> 为将交出的产品 G-code，<paramref name="validationGcode"/> 为校验器读的字节。之后以同一个
    /// <paramref name="gcode"/> 数组设产品时不再通知。只在整体阶段体中调用。</summary>
    internal void AnnounceGcode(byte[] gcode, byte[]? validationGcode)
    {
        ArgumentNullException.ThrowIfNull(gcode);
        ThrowIfFinished();
        ThrowIfEarly(nameof(AnnounceGcode));
        if (_currentStage < 0 || _inParallel)
        {
            throw new InvalidOperationException("G-code may only be announced from a whole-stage body");
        }

        // 定稿通知须在先用支撑的核对通过之后：核对没结束时不提前通知、不等；已结束时就地比较；否决或已取消时不通知。
        if (_verify is { Finished: false } || !ResolveVerification() || Options.Cancellation.IsCancellationRequested)
        {
            return;
        }

        try
        {
            Announce(gcode, validationGcode);
        }
#pragma warning disable CA1031 // 监听者的异常延到原通知位置（SetProducts）报出；那之前阶段失败时照原样报那个失败。
        catch (Exception e)
#pragma warning restore CA1031
        {
            _announceError = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
        }
    }

    /// <summary>有 <see cref="GcodeFinalized"/> 监听者。</summary>
    internal bool HasGcodeListener => GcodeFinalized is not null;

    // 同一份产品 G-code 数组只通知一次（记的是产品数组）；通知的是校验器读的字节。
    private void Announce(byte[] gcode, byte[]? validationGcode)
    {
        if (GcodeFinalized is { } notify && !ReferenceEquals(_announced, gcode))
        {
            _announced = gcode;
            notify(validationGcode ?? gcode);
        }
    }

    private byte[]? _announced;

    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _announceError;

    internal Action<byte[]>? GcodeFinalized { get; init; }

    internal Estimate.TcoTimeTable? TimeTable { get; init; }

    internal Machine.CalibrationMaterials.Block? Materials { get; init; }

    /// <summary>materials 块在本作业中的生效值（按耗材的停放温度与保温阈值）；没有块时 null。</summary>
    internal Machine.CalibrationMaterials.Effects? MaterialEffects { get; init; }

    internal bool WantTcoJob { get; init; }

    /// <summary>当前阶段已发布的输出（测试与阶段体包装用）。</summary>
    internal object? CurrentOutput => _early.Value is null && _currentStage >= 0 && _outputs.TryGetValue(_currentStage, out object? o) ? o : null;

    private void ThrowIfFinished()
    {
        if (_finished)
        {
            throw new InvalidOperationException("the run has finished; stage outputs are no longer accessible (R-0031 K-2)");
        }
    }

    /// <summary>为"已提供"阶段（P0、P1 在 CLI 中完成）注入输出。</summary>
    public void Provide(int stageId, object output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!_graph.Contains(stageId))
        {
            throw new ArgumentException("unknown stage", nameof(stageId));
        }

        SetOutput(stageId, output);
    }

    /// <summary>P7c 写下的第一处路径冲突，成功结果原样带出（<see cref="RunResult.PathConflict"/>）。</summary>
    public PathConflictReport? PathConflict { get; internal set; }

    /// <summary>
    /// P6s 输出中记下的支撑 / 筏跨实例压叠（<see cref="Support.SupportPlan.CrossSupportOverlap"/>，Q-0361 选 A）：发布 P6s 输出（执行、续切恢复、先用旧结果）时一并记下，
    /// P7c 在没有更早的路径冲突时据此发路径冲突严重警告。不经阶段图的数据边，免得 P6s 的大输出为此留到 P7c 之后才释放。
    /// </summary>
    internal Support.CrossSupportOverlapAt? SupportOverlap { get; private set; }

    private void SetOutput(int stageId, object output)
    {
        _outputs[stageId] = output;
        if (stageId == StageIds.Support)
        {
            SupportOverlap = (output as Support.SupportPlan)?.CrossSupportOverlap;
        }
    }

    /// <summary>P2 选出的新塔位（擦拭塔自动避让第 1 步）；随失败结果带出，由调用方重准备。</summary>
    internal ToolChange.TowerRelocation? TowerRelocation { get; set; }

    /// <summary>整体阶段的警告接收器：单元键由接收器生成——不给输出层号时为阶段级键，给出时为该输出层首单元的合并序。P8 / P9 可给 StreamPosition。</summary>
    public IWarningSink StageWarnings => _early.Value?.Sink ?? _stageSink ?? throw new InvalidOperationException("no stage is running");

    /// <summary>整体阶段按输出层发出警告时使用的接收器（键为该层首单元的合并序）。</summary>
    public IWarningSink StageWarningsForLayer(int outputLayer)
    {
        StageWarningSink sink = _early.Value?.Sink ?? _stageSink ?? throw new InvalidOperationException("no stage is running");
        LayerPlan plan = _plan ?? throw new InvalidOperationException("layer plan not available");
        OutputLayerPlan layers = _layers ?? throw new InvalidOperationException("output layer plan not available");
        Reads?.AddUpstream(CurrentStage, StageIds.Slice);
        ReadsLayers();
        return sink.ForKey(UnitKey.Of(CurrentStage, OutputLayerRank(plan, layers, outputLayer)), outputLayer);
    }

    /// <summary>P2 写入支持范围判定的原因：与场景校验同时出现时两者都保留在结果中。</summary>
    public void SetSupportReasons(IEnumerable<SupportReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);

        // 只允许在整体阶段的阶段体中（顺序代码）调用；运行前、运行后或并行区域内调用即异常。
        ThrowIfFinished();
        ThrowIfEarly(nameof(SetSupportReasons));
        if (_currentStage < 0 || _stageSink is null || _inParallel)
        {
            throw new InvalidOperationException("support reasons may only be set from a whole-stage body (R-0031 K-1)");
        }

        _supportReasons.AddRange(reasons);
        _supportJudged = true;
    }

    private void Collect<T>(UnitSlot<T>[] slots)
        where T : class
    {
        foreach (UnitSlot<T> s in slots)
        {
            if (s.Records is { } rec)
            {
                _recordedR1.AddRange(rec.R1);
                _notDone.AddRange(rec.NotDone);
            }

            if (s.State == SlotState.Failed)
            {
                Record(s.Failure!);
            }
            else if (s.Warnings is not null)
            {
                _warnings.AddRange(s.Warnings);
            }
        }
    }

    private readonly List<DeferredCheck> _deferred = [];

    /// <summary>延后校验（流水重叠，只改调度）：把只读的出口校验交给后台，先发布输出；下游阶段在产生副作用之前调 <see cref="DeferredCheck.ThrowIfFailed"/>
    /// 汇合，失败记在本阶段名下。<paramref name="work"/> 返回校验失败的异常（成功为 null），不得抛出。</summary>
    internal DeferredCheck Defer(Func<Exception?> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        ThrowIfFinished();
        ThrowIfEarly(nameof(Defer));
        if (_currentStage < 0 || _inParallel)
        {
            throw new InvalidOperationException("deferred checks may only be registered from a whole-stage body");
        }

        string name = string.Empty;
        foreach (StageDescriptor s in _graph.Stages)
        {
            if (s.Id == _currentStage)
            {
                name = s.Name;
            }
        }

        // 委托只在执行时取出，取出即放掉持有处：校验结束后它捕获的流与路径不再被任务或 _deferred 钉住。
        var box = new System.Runtime.CompilerServices.StrongBox<Func<Exception?>?>(work);
        var check = new DeferredCheck(_currentStage, name, System.Threading.Tasks.Task.Run(() =>
        {
            Func<Exception?> w = box.Value ?? throw new InvalidOperationException("deferred check ran twice");
            box.Value = null;
            return w();
        }));
        _deferred.Add(check);
        return check;
    }

    /// <summary>前台阶段 <paramref name="origin"/> 开跑前，若下一阶段可提前起跑且全部上游已完成，就在后台起跑它。单线程不提前。</summary>
    private void TryStartEarly(IReadOnlyDictionary<int, StageBody> bodies, StageDescriptor origin, int lastStage)
    {
#pragma warning disable RS0030 // 只决定是否提前起跑（调度），产物与结局不随它变化（D-PIPE-002 5；与 U1Validator.Parallelism 同口径）。
        if (_options.MaxDegreeOfParallelism < 2 || Environment.ProcessorCount < 2)
#pragma warning restore RS0030
        {
            return;
        }

        StageDescriptor? next = null;
        bool after = false;
        foreach (StageDescriptor s in _graph.Stages)
        {
            if (after)
            {
                next = s;
                break;
            }

            after = s.Id == origin.Id;
        }

        if (next is null || !next.MayStartEarly || next.Id > lastStage || _reuse.ContainsKey(next.Id) || !bodies.TryGetValue(next.Id, out StageBody? body))
        {
            return;
        }

        var snapshot = new Dictionary<int, object>();
        foreach (StageEdge e in next.Upstream)
        {
            if (e.StageId >= origin.Id)
            {
                bool skippable;
                try
                {
                    skippable = body.CanStartEarlyWithout(e.StageId);
                }
#pragma warning disable CA1031 // 只决定是否提前起跑；判定出错时按"要等"处理，错误由阶段体在原位照常报出。
                catch (Exception)
#pragma warning restore CA1031
                {
                    skippable = false;
                }

                if (!skippable)
                {
                    return; // 有边到起跑点或其后的阶段：不提前
                }

                continue;
            }

            if (e.Kind == EdgeKind.Data && _outputs.TryGetValue(e.StageId, out object? o))
            {
                snapshot[e.StageId] = o;
            }
        }

        bool heavy;
        try
        {
            heavy = body.HeavyWhenStartedEarly;
        }
#pragma warning disable CA1031 // 只决定前台是否让核；判定出错时按有计算量处理，错误由阶段体在原位照常报出。
        catch (Exception)
#pragma warning restore CA1031
        {
            heavy = true;
        }

        var early = new EarlyStage(next.Id, origin.Id, new StageWarningSink(next.Id, _layers), snapshot.ToFrozenDictionary(), _options)
        {
            Heavy = heavy,
        };
        _pendingEarly = early;
        early.Start(() =>
        {
            _early.Value = early;
            try
            {
                body.Execute(this);
            }
#pragma warning disable CA1031 // 提交时在原位 try/catch 内重抛，照现行各分支记录（D-PIPE-002 3.4）。
            catch (Exception ex)
#pragma warning restore CA1031
            {
                early.Error = ExceptionDispatchInfo.Capture(ex);
            }
        });
    }

    /// <summary>在提前起跑阶段的原位提交：等它结束；用到不支持的接口时返回 false，由调用方串行重跑；否则照串行顺序发布输出、交出警告接收器，异常在原 try/catch 内重抛。</summary>
    private bool Commit(EarlyStage early)
    {
        early.Join();
        if (early.Unsupported)
        {
            return false;
        }

        _stageSink = early.Sink;
        if (early.Output is { } output)
        {
            SetOutput(early.Stage, output);
        }

        early.Error?.Throw();
        return true;
    }

    private void DiscardEarly()
    {
        if (_pendingEarly is { } early)
        {
            _pendingEarly = null;
            early.Discard();
        }
    }

    /// <summary>提前起跑的阶段调用有副作用的接口时，标记为不支持并抛出；提交点在原位串行重跑，异常不进结果。</summary>
    private void ThrowIfEarly(string api)
    {
        if (_early.Value is { } early)
        {
            early.Unsupported = true;
            throw new InvalidOperationException(api + " is not available to an early-started stage; the stage is rerun in place (D-PIPE-002 3.3)");
        }
    }

    private sealed class EarlyStage
    {
        private readonly int _origin;
        private readonly FrozenDictionary<int, object> _snapshot;
        private readonly CancellationTokenSource _cts;
        private Task? _task;
        private volatile bool _unsupported;

        internal EarlyStage(int stage, int origin, StageWarningSink sink, FrozenDictionary<int, object> snapshot, RunOptions run)
        {
            Stage = stage;
            _origin = origin;
            Sink = sink;
            _snapshot = snapshot;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation);
            Options = new RunOptions(run.MaxDegreeOfParallelism, run.Schedule, _cts.Token, run.Progress);
            ForegroundOptions = new RunOptions(ForegroundParallelism(run.MaxDegreeOfParallelism), run.Schedule, run.Cancellation, run.Progress);
        }

        internal int Stage { get; }

        internal int Origin => _origin;

        internal bool Heavy { get; init; }

        /// <summary>续切先用的后台核对：不提交，只在核对时比较。</summary>
        internal bool Verification { get; init; }

        /// <summary>后台阶段体已结束（成功或异常）。</summary>
        internal bool Finished => _task is { IsCompleted: true };

        internal RunOptions ForegroundOptions { get; }

        internal StageWarningSink Sink { get; }

        internal RunOptions Options { get; }

        internal object? Output { get; set; }

        internal ExceptionDispatchInfo? Error { get; set; }

        internal bool Unsupported
        {
            get => _unsupported;
            set => _unsupported = value;
        }

        /// <summary>上游快照；读起跑点及其后阶段的产物直接抛错，不靠约定。</summary>
        internal FrozenDictionary<int, object> Upstream(int producer) => producer >= _origin
            ? throw new InvalidOperationException(
                "early-started stage " + Stage.ToString(System.Globalization.CultureInfo.InvariantCulture) + " reads the output of stage "
                + producer.ToString(System.Globalization.CultureInfo.InvariantCulture) + ", which is not in its upstream snapshot (D-PIPE-002 3.2)")
            : _snapshot;

        internal void Start(Action body) => _task = Task.Run(body);

        /// <summary>等后台结束（阶段体的异常已在后台捕获，这里不抛）。</summary>
        internal void Join()
        {
            _task?.Wait();
            _cts.Dispose();
        }

        /// <summary>取消并等后台结束；结果丢弃。</summary>
        internal void Discard()
        {
            try
            {
                _cts.Cancel();
            }
            catch (AggregateException)
            {
                // 被丢弃阶段登记的取消回调抛出：结果本就丢弃，照样等完、释放。
            }
            finally
            {
                Join();
            }
        }
    }

    private void Record(FailureRecord failure)
    {
        // 红线：E-SAFETY-REJECT（拒绝、不回退）优先于一切其他失败，不论工作单元键；同为 E-SAFETY-REJECT 时仍按最小键。
        bool newSafety = IsSafetyReject(failure);
        bool oldSafety = _minFailure is not null && IsSafetyReject(_minFailure);
        if (oldSafety != newSafety)
        {
            if (newSafety)
            {
                _minFailure = failure;
            }

            return;
        }

        // 键小者优先；同键时按类别优先次序，与记录先后无关：前置条件（5）> 不支持（3）> 构造不一致 / 内部错误（70）。
        if (_minFailure is null || failure.UnitKey < _minFailure.UnitKey
            || (failure.UnitKey == _minFailure.UnitKey && Rank(failure.Category) < Rank(_minFailure.Category)))
        {
            _minFailure = failure;
        }
    }

    /// <summary>收尾时补入物体名：带物体序号而未带名称的记录，名称取对象表中该物体的名称原文。对象表缺失或序号越界时原样返回，由聚合断言报内部错误（不静默省略）。</summary>
    internal static IReadOnlyList<WarningRecord> WithObjectNames(List<WarningRecord> records, ObjectTable? objects)
    {
        if (objects is null)
        {
            return records;
        }

        var named = new WarningRecord[records.Count];
        for (int i = 0; i < named.Length; i++)
        {
            WarningRecord r = records[i];
            named[i] = r.ObjectName is null && r.Location.ObjectIndex is ObjectIndex o && o.Value >= 0 && o.Value < objects.Objects.Length
                ? r with { ObjectName = objects[o].Name }
                : r;
        }

        return named;
    }

    /// <summary>阶段 ID → 文档中的阶段名：20 → P2，55 → P5a，65 → P6r，75 → P7t，79 → P7c（子阶段的后缀按阶段表）。</summary>
    internal static string StageLabel(int stageId)
    {
        string major = "P" + (stageId / 10).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return stageId switch
        {
            StageIds.PostSliceChecks => major + "a",
            StageIds.PostInfillReport => major + "r",
            StageIds.ToolChange => major + "t",
            79 => major + "c",
            _ => major,
        };
    }

    private static SupportReason[] SafetyReasons(List<SupportReason> reasons, int from)
    {
        var list = new List<SupportReason>();
        for (int i = from; i < reasons.Count; i++)
        {
            if (reasons[i].IsSafetyReject)
            {
                list.Add(reasons[i]);
            }
        }

        return [.. list];
    }

    /// <summary>静态 R2 失败的消息：原因码 + 提示文本（报文字段确认前提示文本放进错误消息）。原因码为原因消息号中点号之前的部分。</summary>
    private static Messages.MessageText SafetyMessage(SupportReason r) =>
        Messages.MessageTable.Text(SafetyRejectCode + ".hint", ("code", r.Code), ("hint", r.Hint!.Text));

    internal const string SafetyRejectCode = "E-SAFETY-REJECT";

    private static bool IsSafetyReject(FailureRecord f) => f.ReasonCode == SafetyRejectCode;

    private static int Rank(GeoErrorCategory c) => c switch
    {
        GeoErrorCategory.Precondition => 0,
        GeoErrorCategory.Unsupported => 1,
        GeoErrorCategory.ConstructionInconsistency => 2,
        _ => 3,
    };

    private static RunStatus StatusOf(GeoErrorCategory category) => category switch
    {
        GeoErrorCategory.Unsupported => RunStatus.Unsupported,
        GeoErrorCategory.Precondition => RunStatus.PreconditionFailed,
        _ => RunStatus.Internal,
    };
}

public sealed class RunResult
{
    public RunResult(
        RunStatus status,
        FailureRecord? failure,
        IReadOnlyList<WarningRecord>? warnings,
        SceneValidationResult? validation = null,
        SupportResult? support = null,
        RunProducts? products = null)
    {
        if (products is not null && status != RunStatus.Ok)
        {
            throw new ArgumentException("product bytes exist only in successful results (R-0031 K-2)", nameof(products));
        }

        Products = products;
        Support = support;
        Status = status;
        Failure = failure;
        Warnings = warnings;
        Validation = validation;
    }

    public static RunResult Cancelled { get; } = new(RunStatus.Cancelled, null, null);

    public RunStatus Status { get; }

    public FailureRecord? Failure { get; }

    /// <summary>已记录的 R1（先判后报）：失败结果中全部单元写下的 R1，按单元键排序，含未成为主原因码者。</summary>
    public IReadOnlyList<RecordedR1> RecordedR1 { get; init; } = [];

    /// <summary>安全检查"未做"的最小载体（覆盖列表实现后由其取代）：按单元键排序；结局为 <c>E-SAFETY-REJECT</c> 或前置条件类时为空。</summary>
    public IReadOnlyList<SafetyCheckNotDone> SafetyChecksNotDone { get; init; } = [];

    /// <summary>安全检查覆盖列表：逐检查一项，按（阶段次序，检查名）排列。成功与回退类结局都给出；<c>E-SAFETY-REJECT</c>、前置条件类失败与取消的运行为 null。</summary>
    public IReadOnlyList<SafetyCheckCoverageEntry>? SafetyCheckCoverage { get; init; }

    /// <summary>P7c 找到的第一处路径冲突（E-6）；没有冲突或运行未成功时为 null。</summary>
    public PathConflictReport? PathConflict { get; init; }

    /// <summary>P2 选出的新塔位：本次以场景错误结束，调用方以此塔位覆盖重准备一次。没有时为 null。</summary>
    public ToolChange.TowerRelocation? TowerRelocation { get; init; }

    /// <summary>仅成功时非空：失败或取消的运行不输出警告列表。</summary>
    public IReadOnlyList<WarningRecord>? Warnings { get; }

    /// <summary>产品字节；只在成功（退出码 0）时非空。CLI 只在退出码 0 或 6（校验未通过）时写出文件。</summary>
    public RunProducts? Products { get; }

    public SupportResult? Support { get; }

    /// <summary>合并 P2、P5a、P7t / P8 三个时点的场景校验结果；未进行任何校验时为 null（report.json 写 null）。</summary>
    public SceneValidationResult? Validation { get; }

    /// <summary>退出码：0 / 3 / 5 / 70 / 130。</summary>
    public int ExitCode => Status switch
    {
        RunStatus.Ok => 0,
        RunStatus.Unsupported => 3,
        RunStatus.PreconditionFailed => 5,
        RunStatus.Cancelled => 130,
        _ => 70,
    };
}

public sealed class SupportResult
{
    private readonly SupportReason[] _reasons;

    public SupportResult(IReadOnlyList<SupportReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        _reasons = [.. reasons];
    }

    public bool Supported => _reasons.Length == 0;

    public IReadOnlyList<SupportReason> Reasons => _reasons;
}

/// <summary>整体阶段的警告接收器（PipelineRun.StageWarnings）。</summary>
internal sealed class StageWarningSink : IWarningSink
{
    private readonly int _stageId;
    private readonly long _key;
    private readonly int? _outputLayer;
    private readonly List<WarningRecord> _records;
    private readonly Func<WarningCode, bool> _isRegistered;

    internal StageWarningSink(int stageId, OutputLayerPlan? layers, Func<WarningCode, bool>? isRegistered = null)
        : this(stageId, UnitKey.StageLevel(stageId), null, [], isRegistered ?? WarningRegistry.IsRegistered)
    {
        _ = layers;
    }

    private StageWarningSink(int stageId, long key, int? outputLayer, List<WarningRecord> records, Func<WarningCode, bool> isRegistered)
    {
        _stageId = stageId;
        _key = key;
        _outputLayer = outputLayer;
        _records = records;
        _isRegistered = isRegistered;
    }

    internal StageWarningSink ForKey(long key, int outputLayer) => new(_stageId, key, outputLayer, _records, _isRegistered);

    public void Warn(WarningCode code, in WarningLocation location, Messages.MessageText message)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(message);
        if (!_isRegistered(code) || !code.AllowsStage(_stageId)
            || (location.StreamPosition.HasValue && _stageId is not (80 or 90)))
        {
            throw new PipelineFailureException(GeoErrorCategory.Internal, Messages.MessageTable.Text("E-WARN-UNREGISTERED.stage", ("code", code.Code)));
        }

        _records.Add(WarningRecord.Of(code, _key, _records.Count, location, _outputLayer, message));
    }

    internal WarningRecord[] Take()
    {
        WarningRecord[] all = [.. _records];
        _records.Clear();
        return all;
    }
}

/// <summary>运行的产品字节：G-code 必有；估算、预览按输出选择可为 null；warnings.json 由调用方在成功时聚合写出。</summary>
public sealed class RunProducts
{
    public RunProducts(byte[] gcode, byte[]? estimate, byte[]? preview, Warnings.LineMap? lineMap = null, bool interimAssembly = false)
    {
        ArgumentNullException.ThrowIfNull(gcode);
        Gcode = GCode.MoonrakerTail.Pad(gcode); // 产品出口再补一次：已补齐的字节原样返回同一引用，不重复通知定稿
        Estimate = estimate;
        Preview = preview;
        LineMap = lineMap;
        InterimAssembly = interimAssembly;
    }

    /// <summary>G-code 由阶段 90 的过渡装配（<c>InterimAssemblyStage</c>，非 P9）定稿。CLI 据此在 build_info.json 中写 <c>"interim_assembly":true</c>。</summary>
    public bool InterimAssembly { get; }

    public Warnings.LineMap? LineMap { get; }

    public byte[] Gcode { get; }

    public byte[]? Estimate { get; }

    public byte[]? Preview { get; }

    public byte[]? ValidationGcode { get; init; }

    public string? TcoTowerJson { get; init; }

    public (string Input, string Plan)? TcoLane { get; init; }

    public IReadOnlyList<KeyValuePair<string, string>>? TcoJob { get; init; }

    /// <summary>U1-TCO 作业数据（三份报告、分道塔作业数据与时间表）：有开关行或调用方要（<see cref="SliceRequest.WantTcoJob"/>）时产出；计时失败时为 null。</summary>
    public ToolChange.Report.TcoJobData? TcoJobData { get; init; }

    public string? OutputName { get; init; }

    public string? OutputNamePattern { get; init; }
}
