using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Serialization;

namespace SlicerNet.Core.Pipeline;

/// <summary>一次切片的输入。带指纹的输入（模型、配置、盘、RunMode、语言）由调用方在 P0/P1 后以"已提供"阶段输出给出；调度参数只影响调度；易变数据与输出选择由各阶段体自己的构造参数携带。</summary>
public sealed class SliceRequest
{
    public SliceRequest(
        object loadOutput,
        object configOutput,
        Slicing.ObjectTable objects,
        IReadOnlyList<WarningRecord> preloadWarnings,
        int maxDegreeOfParallelism,
        ScheduleMode schedule,
        bool wantEstimate,
        bool wantPreview)
    {
        ArgumentNullException.ThrowIfNull(loadOutput);
        ArgumentNullException.ThrowIfNull(configOutput);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(preloadWarnings);
        LoadOutput = loadOutput;
        ConfigOutput = configOutput;
        Objects = objects;
        PreloadWarnings = preloadWarnings;
        MaxDegreeOfParallelism = maxDegreeOfParallelism;
        Schedule = schedule;
        WantEstimate = wantEstimate;
        WantPreview = wantPreview;
    }

    /// <summary>P0 输出（CLI 导入后的放置网格等，dev-4f 的类型）。</summary>
    public object LoadOutput { get; }

    /// <summary>P1 输出（组合后的配置与映射，dev-2 的类型）。</summary>
    public object ConfigOutput { get; }

    public Slicing.ObjectTable Objects { get; }

    /// <summary>CLI 中 P0 / P1 / CLI 自身发出的警告，在第一个阶段前注入。</summary>
    public IReadOnlyList<WarningRecord> PreloadWarnings { get; }

    public int MaxDegreeOfParallelism { get; }

    public ScheduleMode Schedule { get; }

    /// <summary>只决定 estimate.json 是否返回；G-code 不变。</summary>
    public bool WantEstimate { get; }

    /// <summary>只决定预览字节是否返回。</summary>
    public bool WantPreview { get; }

    /// <summary>G-code 定稿通知（流水重叠，只影响调度）：阶段 90 写出定稿字节时以该字节调用一次。调用方可据此提前开始只读这份字节的工作（如 CLI 的 U1 校验与 P10
    /// 并行）；运行之后仍可能失败或取消，须以运行结果为准并核对最终产品字节与通知的相同。回调在阶段体线程上同步调用，应立即返回；抛出的异常按该阶段的内部错误处理。</summary>
    public Action<byte[]>? GcodeFinalized { get; init; }

    /// <summary>成功运行后对定稿 G-code 做机头碰撞检查（<see cref="CollisionCheck"/>）：碰撞出 <c>X-COLLIDE.*</c> 警告（拦打印）并入 warnings.json。CLI 的 slice 打开；缺省关。</summary>
    public bool CheckCollision { get; init; }

    /// <summary>本次运行 ObjectIndex k → 报给调用方的物体序号（<see cref="M4InputsResult.ProjectObjects"/>：照原版场景摘要，不限盘为所选盘内去物体之前的序号，限盘为整个场景的序号）。为
    /// null 时取 ObjectIndex 本身。</summary>
    public IReadOnlyList<int>? ProjectObjects { get; init; }

    /// <summary>收下的 <c>--machine-calibration</c> 表的时间模型参数：只在 <c>u1tco_time_model</c> 打开时用于 <c>M73</c> 与预计时间；null 为内置 v0。</summary>
    public Estimate.TcoTimeTable? TimeTable { get; init; }

    public Machine.CalibrationMaterials.Block? Materials { get; init; }

    /// <summary>要 U1-TCO 作业数据：为 true 时不论开关都产出 <see cref="SliceRunResult.TcoJobData"/>，多一次 TCO 时间模型计时；G-code
    /// 与其余产品不变，<see cref="SliceRunResult.TcoJob"/> 文件仍只在有开关行时给出。</summary>
    public bool WantTcoJob { get; init; }

    /// <summary>挪塔续切：本次运行若以挪塔结束，把续切点放进 <see cref="SliceRunResult.ResumePoint"/>。只在本次允许挪塔的第一次运行打开。</summary>
    public bool KeepResumePoint { get; init; }

    public SliceResumePoint? ResumeFrom { get; init; }

    /// <summary>上一次切片留下的中间结果（<see cref="SliceRunResult.Memory"/>）：没有受本次改动影响的阶段沿用它，不重算，产物与从头切逐字节相同（D-PERF-012）。
    /// 只能用一次。续切（<see cref="ResumeFrom"/>）时不用，只放掉。</summary>
    public SliceMemory? Previous { get; init; }

    /// <summary>把中间结果留给下一次切片（<see cref="SliceRunResult.Memory"/>）的上限，字节；0 为不留。</summary>
    public long MemoryLimit { get; init; }
}

/// <summary>阶段体工厂：内部类型，由 SliceRunner 在内部调用，CLI 不构造阶段体。</summary>
internal interface IStageBodyFactory
{
    /// <summary>为一次运行构造全部阶段体（P0、P1 为"已提供"，不在其中）。</summary>
    public IReadOnlyDictionary<int, StageBody> Create(SliceRequest request);

    /// <summary>同上，并把 P3–P7 各阶段读过的键记进 <paramref name="reads"/>；不接读键记录的工厂（测试）照旧，其运行不留中间结果。</summary>
    public IReadOnlyDictionary<int, StageBody> Create(SliceRequest request, StageReads? reads) => Create(request);

    public bool FailClosedOnRecordedR1 => true;
}

public static class SliceRunner
{
    public static SliceRunResult Run(SliceRequest request, PipelineProgress? progress, CancellationToken cancellation) =>
        Run(request, M4StageBodies.Instance, progress, cancellation);

    /// <summary>场景校验取原版 Print::validate 逐区域的多头层高告警〔Lix Print.cpp〕：执行到 P3（含），收集按区域合层的 validate 告警（同类全作业一条）。没有到 P3 或失败时为空：告警只是提示。</summary>
    public static IReadOnlyList<RegionValidateWarning> RegionValidateWarnings(SliceRequest request, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(request);
        var collected = new List<Slicing.MultiHead.RegionRunWarning>();
        var run = new PipelineRun(StageRegistry.M4, new RunOptions(request.MaxDegreeOfParallelism, request.Schedule, cancellation, null))
        {
            Objects = request.Objects,
            FailClosedOnRecordedR1 = M4StageBodies.Instance.FailClosedOnRecordedR1,
            RegionValidateWarnings = collected,
        };
        run.InjectWarnings(request.PreloadWarnings);
        run.Provide(StageIds.Load, request.LoadOutput);
        run.Provide(StageIds.ConfigCompose, request.ConfigOutput);
        IReadOnlyDictionary<int, StageBody> stageBodies = M4StageBodies.Instance.Create(request);
        if (run.Execute(stageBodies, StageIds.Slice).Status != RunStatus.Ok)
        {
            return [];
        }

        var result = new List<RegionValidateWarning>(collected.Count);
        foreach (Slicing.MultiHead.RegionRunWarning w in collected)
        {
            int project = request.ProjectObjects is { } map && w.ObjectIndex >= 0 && w.ObjectIndex < map.Count ? map[w.ObjectIndex] : w.ObjectIndex;
            result.Add(new RegionValidateWarning(project, w.Code, w.Text.Text));
        }

        return result;
    }

    /// <summary>
    /// 切片前检查（D-VAL-003，照官方 2.4.1 每次改动后的 <c>BackgroundSlicingProcess::validate</c>，Plater.cpp 13594–13640）：与切片同一份输入、同一张阶段表，只执行到 P2（含）——
    /// P0 / P1 已由调用方准备好（与切片同一函数），P2 的场景校验错误、R1 / R2 原因与警告即切片时的同一批判定；不切片、不出件。
    /// 警告取运行结束时收到的全部（失败的运行也带，同官方报错时仍给出 validate 的警告），按切片的 warnings.json 写法聚合（物体序号按 <see cref="SliceRequest.ProjectObjects"/>）。
    /// </summary>
    public static PreSliceCheckResult PreSliceCheck(SliceRequest request, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = new PipelineRun(StageRegistry.M4, new RunOptions(request.MaxDegreeOfParallelism, request.Schedule, cancellation, null))
        {
            Objects = request.Objects,
            FailClosedOnRecordedR1 = M4StageBodies.Instance.FailClosedOnRecordedR1,
        };
        run.InjectWarnings(request.PreloadWarnings);
        run.Provide(StageIds.Load, request.LoadOutput);
        run.Provide(StageIds.ConfigCompose, request.ConfigOutput);
        IReadOnlyDictionary<int, StageBody> stageBodies = M4StageBodies.Instance.Create(request);
        RunResult result = run.Execute(stageBodies, StageIds.SupportAndPreSliceChecks);
        IReadOnlyList<WarningRecord> warnings = result.Warnings ?? run.CollectedWarnings;
        WarningReport report = WarningAggregator.Build(warnings, null);
        using var ms = new System.IO.MemoryStream();
        WarningReportWriter.Write(ms, report, request.ProjectObjects);
        return new PreSliceCheckResult(result, ms.ToArray());
    }

    /// <summary>
    /// 热床与耗材的切片前判定（D-BED-001），不执行任何阶段：在 P1 产出上用 P2 的同一声明、同一函数（<c>GcodeSupportRules.BedTypeCheck</c>）求出低温冷打钢板拦切
    /// （<c>BED_TYPE_FILAMENT_REFUSED</c>）与四条提示（<c>W-BED-001</c>–<c>004</c>）。应用改设置时即时显示、灰掉切片按钮用（官方 2.4.1 Plater.cpp 22905–22970、13388–13430）；
    /// 切片时 P2 照样判，拦切仍以切片失败兜底。
    /// </summary>
    public static BedTypeCheckResult BedTypeCheck(SliceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        M4ConfigOutput c = request.ConfigOutput as M4ConfigOutput
            ?? throw new InvalidOperationException("P1 output must be an M4ConfigOutput");
        var view = new Config.ConfigView(c.Config, Stages.SupportAndPreSliceStage.CreateDeclaration(Stages.SupportRuleModules.M4), new Config.TaskInputs(c.Task.RunMode),
            request.Objects.Translation.OffsetZNm, c.Plate);
        (Messages.MessageText? refusal, IReadOnlyList<(Warnings.WarningCode Code, Messages.MessageText Message)> notes) = GCode.GcodeSupportRules.BedTypeCheck(view, c.Support);
        return new BedTypeCheckResult(refusal, [.. notes.Select(n => n.Message)]);
    }

    /// <summary>测试用：注入阶段体工厂。</summary>
    internal static SliceRunResult Run(SliceRequest request, IStageBodyFactory bodies, PipelineProgress? progress, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(bodies);
        EarlyCollision? earlyCollision = request.CheckCollision ? new EarlyCollision(cancellation) : null;
        try
        {
            return RunCore(request, bodies, progress, earlyCollision, cancellation);
        }
        finally
        {
            earlyCollision?.Dispose(); // 没取用（运行不成功、字节不同）时停下并等后台结束，不留后台任务
        }
    }

    private static SliceRunResult RunCore(SliceRequest request, IStageBodyFactory bodies, PipelineProgress? progress, EarlyCollision? earlyCollision, CancellationToken cancellation)
    {
        // 碰撞模拟随定稿通知在后台起跑，再转给调用方的监听者（CLI 的 U1 校验）。
        Action<byte[]>? finalized = earlyCollision is null ? request.GcodeFinalized : earlyCollision.Chain(request.GcodeFinalized);
        SliceMemory.Content? previous = request.Previous?.Take();
        PipelineRun Create(SliceResumePoint.State? resume, bool speculate, int announcedThrough)
        {
            Action<int, PipelineRun>? announce = request.ConfigOutput is M4ConfigOutput { NativeStatus: { } status } ? status.Announce : null;
            var created = new PipelineRun(StageRegistry.M4, new RunOptions(request.MaxDegreeOfParallelism, request.Schedule, cancellation, progress))
            {
                Objects = request.Objects,
                FailClosedOnRecordedR1 = bodies.FailClosedOnRecordedR1,
                KeepResumePoint = request.KeepResumePoint && request.ResumeFrom is null && !SliceResumePoint.ForceFullRerun.Value,
                ResumeFrom = resume,
                SpeculateSupport = speculate && !SliceResumePoint.ForceNoSupportSpeculation.Value,
                Reads = request.MemoryLimit > 0 ? new StageReads() : null,
                MemoryLimit = request.MemoryLimit,
                Previous = resume is null ? previous : null,
                GcodeFinalized = finalized,
                TimeTable = request.TimeTable,
                Materials = request.Materials,
                // 生效值按作业配置（Print::apply 之后）求一次〔Materials.cpp〕，各阶段共用。
                MaterialEffects = request.Materials is { } materials && request.ConfigOutput is M4ConfigOutput composed
                    ? Machine.CalibrationMaterials.EffectsOf(materials, Machine.CalibrationMaterials.PrintElements(composed.Config))
                    : null,
                WantTcoJob = request.WantTcoJob,
                // 再跑一次时已报过的阶段不再报（进度只用于显示）。
                StageStarting = announce is null ? null : announcedThrough < 0 ? announce : (id, r) =>
                {
                    if (id > announcedThrough)
                    {
                        announce(id, r);
                    }
                },
            };
            created.InjectWarnings(request.PreloadWarnings);
            created.Provide(StageIds.Load, request.LoadOutput);
            created.Provide(StageIds.ConfigCompose, request.ConfigOutput);
            return created;
        }

        // 取走即释放续切点（续切状态交给运行，P3 写回后运行即放掉；先用 P6s 时保留到核对结束）。
        PipelineRun run = Create(request.ResumeFrom?.Take(request.LoadOutput, request.Objects, request.ConfigOutput), speculate: true, announcedThrough: -1);
        previous = null; // 交给运行：不能沿用的部分在进入 P3 之前放掉
        bool resumed = run.ResumeFrom is not null;
        if (resumed)
        {
            SliceResumePoint.ResumedProbe.Value?.Invoke();
        }

        IReadOnlyDictionary<int, StageBody> stageBodies;
        try
        {
            stageBodies = bodies.Create(request, run.Reads);
        }
#pragma warning disable CA1031 // 工厂失败转为内部错误结果，不向 CLI 抛出（D-PIPE-001 2.12）。
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var failure = FailureRecord.FromException(ex, UnitKey.StageLevel(StageIds.Load), "stage factory", default);
            return new SliceRunResult(new RunResult(RunStatus.Internal, failure, null), null, null, null, null);
        }

        RunResult result = run.Execute(stageBodies);
        if (run.SpeculationFallback is { } fallback && !cancellation.IsCancellationRequested)
        {
            // 先用被核对否决，本次结局作废；用同一份续切状态不再先用、在 P6s 处重算，再跑一次。
            SliceResumePoint.SupportSpeculationProbe.Value?.Invoke(true, true);
            run = Create(fallback, speculate: false, announcedThrough: run.LastExecutedStage);
            fallback = null;
            stageBodies = bodies.Create(request, run.Reads);
            result = run.Execute(stageBodies);
        }
        else if (resumed)
        {
            SliceResumePoint.SupportSpeculationProbe.Value?.Invoke(run.SupportSpeculated, false);
        }

        // 以挪塔结束时交出续切点；其余结局不交，沿用的输出随运行释放。
        SliceResumePoint? resumePoint = result.Status == RunStatus.PreconditionFailed && result.TowerRelocation is not null
            && run.CapturedResume is { } captured && request.ConfigOutput is M4ConfigOutput composedConfig
            ? new SliceResumePoint(request.LoadOutput, request.Objects, composedConfig, captured)
            : null;

        // 失败、取消也交：已正常结束的阶段下次照样能用。内部错误不交。
        SliceMemory? memory = result.Status == RunStatus.Internal ? null : run.TakeMemory();
        byte[]? warningsJson = null;
        CollisionCheck.Result? collision = null;
        if (result.Status == RunStatus.Ok && result.Warnings is not null)
        {
            IReadOnlyList<WarningRecord> records = result.Warnings;
            if (request.CheckCollision && result.Products is { } done)
            {
                // 定稿之后检查，读校验器读的字节（带配置块，行号与产品相同）；碰撞警告并入同一份 warnings.json。
                // 取消照流水线的取消结局（130），不报成功。
                try
                {
                    byte[] checkedBytes = done.ValidationGcode ?? done.Gcode;
                    collision = earlyCollision?.Take(checkedBytes) ?? CollisionCheck.Run(checkedBytes, cancellation);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    return new SliceRunResult(RunResult.Cancelled, null, null, null, null) { Memory = memory };
                }

                if (cancellation.IsCancellationRequested)
                {
                    return new SliceRunResult(RunResult.Cancelled, null, null, null, null) { Memory = memory };
                }

                if (collision.Warnings.Count > 0)
                {
                    records = [.. records, .. collision.Warnings];
                }
            }

            WarningReport report = WarningAggregator.Build(records, result.Products?.LineMap);
            using var ms = new System.IO.MemoryStream();
            WarningReportWriter.Write(ms, report, request.ProjectObjects);
            warningsJson = ms.ToArray();
        }

        RunProducts? products = result.Products;
        return new SliceRunResult(
            result,
            products?.Gcode,
            request.WantEstimate ? products?.Estimate : null,
            request.WantPreview ? products?.Preview : null,
            warningsJson) { TcoTowerJson = products?.TcoTowerJson, TcoLane = products?.TcoLane, TcoJob = products?.TcoJob, TcoJobData = products?.TcoJobData, ValidationGcode = products?.ValidationGcode, OutputName = products?.OutputName, OutputNamePattern = products?.OutputNamePattern,
            CollisionJson = collision?.ReportJson, ResumePoint = resumePoint, Memory = memory, ReusedStages = run.ReusedStages, ReuseMisses = run.ReuseMisses, ReuseRefused = run.ReuseRefused };
    }
}

internal sealed class EarlyCollision : IDisposable
{
    private readonly CancellationToken _outer;
    private CancellationTokenSource? _local;
    private byte[]? _gcode;
    private System.Threading.Tasks.Task<CollisionCheck.Result>? _task;

    public EarlyCollision(CancellationToken outer)
    {
        _outer = outer;
    }

    /// <summary>接在调用方监听者之前：先起跑碰撞模拟，再转给 <paramref name="next"/>。</summary>
    public Action<byte[]> Chain(Action<byte[]>? next) => bytes =>
    {
        Start(bytes);
        next?.Invoke(bytes);
    };

    /// <summary>在后台起跑；已有前一份时先丢弃（同一次运行只取最后一份）。</summary>
    public void Start(byte[] gcode)
    {
        ArgumentNullException.ThrowIfNull(gcode);
        Discard();
        var local = CancellationTokenSource.CreateLinkedTokenSource(_outer);
        CancellationToken token = local.Token;
        _local = local;
        _gcode = gcode;
        _task = System.Threading.Tasks.Task.Run(() => CollisionCheck.Run(gcode, token));
    }

    public CollisionCheck.Result? Take(byte[] gcode)
    {
        if (_task is { } task && ReferenceEquals(_gcode, gcode))
        {
            return task.GetAwaiter().GetResult();
        }

        Discard();
        return null;
    }

    /// <summary>取消本地令牌、等后台结束，结果与异常丢弃；没有起跑或已结束时只释放。</summary>
    public void Discard()
    {
        if (_task is { } task)
        {
            if (!task.IsCompleted)
            {
                _local!.Cancel();
            }

            try
            {
                task.Wait();
            }
            catch (AggregateException)
            {
                // 丢弃（取消或检查自身的异常；取用路径不经这里）。
            }
        }

        _task = null;
        _gcode = null;
        _local?.Dispose();
        _local = null;
    }

    public void Dispose() => Discard();
}

public readonly record struct RegionValidateWarning(int ProjectObject, string Code, string Message);

/// <summary>运行结果：状态、退出码、最小键失败、支持判定、场景校验；字节只在成功时非空。</summary>
public sealed class SliceRunResult
{
    internal SliceRunResult(RunResult result, byte[]? gcode, byte[]? estimate, byte[]? preview, byte[]? warningsJson)
    {
        Result = result;
        Gcode = gcode;
        Estimate = estimate;
        Preview = preview;
        WarningsJson = warningsJson;
    }

    public RunResult Result { get; }

    public RunStatus Status => Result.Status;

    public int ExitCode => Result.ExitCode;

    public FailureRecord? Failure => Result.Failure;

    public SupportResult? Support => Result.Support;

    public SceneValidationResult? Validation => Result.Validation;

    public byte[]? Gcode { get; }

    public byte[]? Estimate { get; }

    public byte[]? Preview { get; }

    public byte[]? ValidationGcode { get; init; }

    /// <summary>TCO 头 final 文档的 <c>tower</c> 值；G-code 没有开关行时为 null。</summary>
    public string? TcoTowerJson { get; init; }

    /// <summary>分道塔作业数据：<c>tco_lane_input.json</c>、<c>tco_lane_plan.json</c> 的内容；分道塔开关关着时为 null。调用方要的数据见
    /// <see cref="ToolChange.Report.TcoJobData.Lane"/>。</summary>
    public (string Input, string Plan)? TcoLane { get; init; }

    /// <summary>U1-TCO 作业报告：三份 <c>tco_*.json</c> 的文件名与内容；没有开关时为 null。</summary>
    public IReadOnlyList<KeyValuePair<string, string>>? TcoJob { get; init; }

    public ToolChange.Report.TcoJobData? TcoJobData { get; init; }

    /// <summary>warnings.json 字节；仅成功时非空。</summary>
    public byte[]? WarningsJson { get; }

    /// <summary>照 <c>filename_format</c> 求出的输出文件名（report.json <c>output_name</c>）；没有时 null。</summary>
    public string? OutputName { get; init; }

    /// <summary>同一文件名，物体名处留字面 <c>{input_filename_base}</c>（report.json <c>output_name_pattern</c>）：应用填工程名。</summary>
    public string? OutputNamePattern { get; init; }

    /// <summary><c>tco_collision.json</c> 字节（<see cref="SliceRequest.CheckCollision"/>）；没有检查或读不出 G-code 时 null。</summary>
    public byte[]? CollisionJson { get; init; }

    /// <summary>挪塔续切点：<see cref="SliceRequest.KeepResumePoint"/> 打开且本次以挪塔结束时非空，否则 null。</summary>
    public SliceResumePoint? ResumePoint { get; init; }

    /// <summary>留给下一次切片的中间结果：<see cref="SliceRequest.MemoryLimit"/> 大于 0 且有可留的时非空（成功、失败、取消都可能有）。</summary>
    public SliceMemory? Memory { get; init; }

    /// <summary>沿用了上一次输出的阶段号，升序；只供日志与测试。</summary>
    public IReadOnlyCollection<int> ReusedStages { get; init; } = [];

    /// <summary>仅测试与诊断：留有记录而没有沿用的阶段号与原因（<see cref="PipelineRun.ReuseMisses"/>）。</summary>
    internal IReadOnlyDictionary<int, string> ReuseMisses { get; init; } = new Dictionary<int, string>();

    /// <summary>仅测试与诊断：给了上一次的中间结果而两次的底子不同时，第一处不同的名字。</summary>
    internal string? ReuseRefused { get; init; }
}

/// <summary><see cref="SliceRunner.PreSliceCheck"/> 的结果：执行到 P2 的运行结局（状态、失败、场景校验、支持判定、挪塔），与切片的 warnings.json 同形的警告字节。</summary>
public sealed record PreSliceCheckResult(RunResult Result, byte[] WarningsJson);

/// <summary><see cref="SliceRunner.BedTypeCheck"/> 的结果：拦切消息（无则 null）与照切提示（按 P2 发出的次序）。</summary>
public sealed record BedTypeCheckResult(Messages.MessageText? Refusal, IReadOnlyList<Messages.MessageText> Notes);
