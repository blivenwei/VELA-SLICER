using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SlicerNet.Core;
using SlicerNet.Core.Config;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Cli;

/// <summary>
/// M4 的真实后端：P0/P1 由 <see cref="M4Inputs"/> 完成，其余阶段经 <see cref="SliceRunner.Run(SliceRequest, PipelineProgress?,
/// CancellationToken)"/>。只用生产确认表（<see cref="ConfirmedDimensions.Production"/>）。
/// CLI 警告排在 P0/P1 预载警告之前注入运行，<c>warnings.json</c> 只由本后端交出（0 时）。内部错误（70）与取消（130）以异常交给 CLI 顶层。
/// </summary>
internal sealed class PipelineBackend : ISliceBackend
{
    public static readonly PipelineBackend Instance = new();

    /// <summary>Worker 的 slice（其他输入）：不做命令行的塔位夹取。</summary>
    public static readonly PipelineBackend Worker = new() { WorkerSlice = true };

    /// <summary>文档会话的 slice 输入是会话自己写的 owned 3MF 时用的后端：不比床，不夹塔位。</summary>
    public static readonly PipelineBackend SessionOwned = new() { SessionOwnedInput = true, WorkerSlice = true };

    /// <summary><c>project-slice</c> 的暂存一盘 3MF：同 <see cref="SessionOwned"/>，另把报给调用方的物体序号与尺寸校准表的序号空间定为暂存输入的导入序号，Worker
    /// 按同一张映射换回工程序号。只影响序号，不影响切片。</summary>
    public static readonly PipelineBackend ProjectStaged = new() { SessionOwnedInput = true, WorkerSlice = true, ImportSpaceIndices = true };

    public bool WorkerSlice { get; private init; }

    /// <summary>输入是文档会话自己写的 owned 3MF（由 Worker 核对路径与内容）。</summary>
    public bool SessionOwnedInput { get; private init; }

    /// <summary>物体序号按输入的导入序号报（<see cref="ProjectStaged"/>）。</summary>
    public bool ImportSpaceIndices { get; private init; }

    /// <summary>Worker 要留存 TCO 作业：请求带 <see cref="SliceRequest.WantTcoJob"/>，成功的运行结果交 <see cref="RunFinished"/>。CLI 不用。</summary>
    public bool WantTcoJob { get; private init; }

    /// <summary>成功运行（0）的结果，供 Worker 取留存作业数据；null 为不取。</summary>
    public Action<SliceRunResult>? RunFinished { get; private init; }

    /// <summary>上一次切片中间结果的存取口（D-PERF-012）；null 为每次从头切、不留（CLI）。</summary>
    internal Worker.SliceMemorySlot? Memory { get; private init; }

    /// <summary>同一后端、另要留存作业数据（Worker 每个作业一个实例）。</summary>
    internal PipelineBackend WithTcoJob(Action<SliceRunResult> finished) =>
        new() { SessionOwnedInput = SessionOwnedInput, WorkerSlice = WorkerSlice, ImportSpaceIndices = ImportSpaceIndices, WantTcoJob = true, RunFinished = finished, Memory = Memory };

    /// <summary>同一后端、沿用并留下中间结果（Worker 每个作业一个实例）。</summary>
    internal PipelineBackend WithMemory(Worker.SliceMemorySlot memory) =>
        new() { SessionOwnedInput = SessionOwnedInput, WorkerSlice = WorkerSlice, ImportSpaceIndices = ImportSpaceIndices, WantTcoJob = WantTcoJob, RunFinished = RunFinished, Memory = memory };

    /// <summary>运行后端；内部错误包成 <see cref="BackendFailedException"/>。</summary>
    public BackendResult Run(SliceOptions options, byte[] model, byte[]? configFile, DateTime generatedUtc, IReadOnlyList<CliWarning> cliWarnings, byte[]? machineCalibration, CancellationToken cancellationToken) =>
        Run(options, model, configFile, generatedUtc, cliWarnings, machineCalibration, null, cancellationToken);

    public BackendResult Run(SliceOptions options, byte[] model, byte[]? configFile, DateTime generatedUtc, IReadOnlyList<CliWarning> cliWarnings, byte[]? machineCalibration, Action<byte[]>? gcodeFinalized, CancellationToken cancellationToken)
    {
        try
        {
            return RunCore(options, model, configFile, generatedUtc, cliWarnings, machineCalibration, gcodeFinalized, SessionOwnedInput, cancellationToken, WantTcoJob, RunFinished, WorkerSlice, ImportSpaceIndices, Memory);
        }
        catch (Exception e) when (e is not (OperationCanceledException or ConfigUsageException))
        {
            throw new BackendFailedException(e);
        }
    }

    /// <summary>收下的表的 materials 块（已在 P1 核对）〔照 Core Materials.cpp materials_of〕；没有块时 null。</summary>
    private static Core.Machine.CalibrationMaterials.Block? MaterialsOf(byte[] calibration)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(calibration);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object ? Core.Machine.CalibrationMaterials.Parse(doc.RootElement, null) : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or Core.Machine.CalibrationMaterialsException)
        {
            return null; // 读不成的表已在 P1 / P2 结束作业；原版同样只丢掉块
        }
    }

    private static BackendResult RunCore(SliceOptions options, byte[] model, byte[]? configFile, DateTime generatedUtc, IReadOnlyList<CliWarning> cliWarnings, byte[]? machineCalibration, Action<byte[]>? gcodeFinalized, bool sessionOwnedInput, CancellationToken cancellationToken,
        bool wantTcoJob = false, Action<SliceRunResult>? runFinished = null, bool workerSlice = false, bool importSpaceIndices = false, Worker.SliceMemorySlot? memory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(cliWarnings);

        // --config 的字节由 CLI 读一次后传入（report.json 的 sha256 与切片用同一份字节）。
        byte[]? config = options.Source == ConfigSource.ConfigFile
            ? configFile ?? throw new ArgumentException("--config bytes are required for the config-file source", nameof(configFile))
            : null;

        string full = EngineInfo.Version;
        int plus = full.IndexOf('+', StringComparison.Ordinal);
        var task = new GcodeTaskInputs(
            generatedUtc,
            options.SoftwareName ?? EngineInfo.Name,
            options.SoftwareVersion ?? (plus < 0 ? full : full[..plus]),
            plus < 0 ? string.Empty : full[(plus + 1)..],
            RunMode.Cli)
        {
            Thumbnails = options.GcodeThumbnails,
        };
        // --threads auto：并行调度入口唯一读取处理器数的地方；线程数只影响调度，不进入任何输出。
#pragma warning disable RS0030
        int threads = options.Threads ?? Environment.ProcessorCount;
#pragma warning restore RS0030
        var runOptions = new RunOptions(threads, ScheduleMode.Identity, cancellationToken);

        // --printer：资源树由 CLI 读入，组合与失败（5）在 M4Inputs；读不到资源树为 4。只给工程配置时另给 --preset-root：系统资源树交 M4Inputs 照原版读入。
        PresetRequest? presets = null;
        List<PresetSource>? projectSystemPresets = null;
        string? presetRoot = options.PresetRoot ?? (options.Source == ConfigSource.Project ? BundledPresetRoot() : null);
        if (presetRoot is not null)
        {
            List<PresetSource> sources;
            try
            {
                sources = PresetFiles.Load(presetRoot);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new(ExitCode.InputError, [RunError.Io("cannot read preset root: " + e.Message)]);
            }

            if (options.Source == ConfigSource.Presets)
            {
                presets = new PresetRequest(sources, options.Printer!, options.Process!, options.Filaments);
            }
            else
            {
                projectSystemPresets = sources;
            }
        }

        M4ConfigBase configBase = options.Source switch
        {
            ConfigSource.ConfigFile => M4ConfigBase.ConfigFile,
            ConfigSource.Presets => M4ConfigBase.Presets,
            _ => M4ConfigBase.ProjectSettings,
        };
        // 擦拭塔自动避让：第一次允许 P2 选新塔位，选出后以塔位覆盖重准备、再切一次，第二次不再避让。
        // 实际塔出可打印区：第一次运行与 P2 避让后的那次允许 P7t 选新塔位；一次运行至多挪两次。
        Core.ToolChange.TowerRelocation? relocation = null;
        SliceResumePoint? resumePoint = null; // 挪塔续切点：第一次运行以挪塔结束时交回
        // 为避免机头碰撞挪了塔、切片终判仍改打整塔（W-TC-026）时挪塔没用：回到用户原塔位、不再挪塔重切一次（D-TCO-005 0.5，负责人 2026-12-11）。
        // 原塔位切不出（例如整塔压到物体 brim，挪过去的塔位正好避开了）时仍用挪塔那次的结果。
        bool headMoveReverted = false;
        SliceRunResult? movedRun = null;
        Core.ToolChange.TowerRelocation? movedRelocation = null;
        while (true)
        {
        M4InputsResult prepared = M4Inputs.Prepare(
            model, Path.GetFileName(options.Input), configBase, config, options.Overrides, options.Plate, task, runOptions, ConfirmedDimensions.Production,
            options.MachineCalibration is null ? null : machineCalibration ?? throw new ArgumentException("--machine-calibration bytes are required when the option is given", nameof(machineCalibration)),
            presets, projectSystemPresets, options.RestrictPlate, options.ObjectConfigs, sessionOwnedInput, options.Arrange, clampTower: !workerSlice,
            avoidTower: relocation is null && !headMoveReverted, towerRelocation: relocation, dimensionCalibration: options.DimensionCalibration, importSpaceIndices: importSpaceIndices,
            fitTower: CanRelocate(relocation), appSlice: workerSlice);   // 软件发起的切片不做换床居中（S-WRK-001 9.4.2-10 第 7 条）
        BackendImport? import = ImportOf(prepared);
        BackendDimCal? dimCal = DimCalOf(options, prepared);

        if (!prepared.IsOk)
        {
            var errors = new List<RunError>();
            foreach ((string code, Core.Messages.MessageText message) in prepared.Errors)
            {
                errors.Add(RunError.Of(code, message));
            }

            // 4（输入错误）时 import 为 null；2 由 CLI 按用法错误处理，不写报告。P1 早退的 E-SAFETY-REJECT：全部命中的静态 R2 原因列入 support.reasons。
            return new(prepared.ExitCode, errors, Support: prepared.SafetyReasons.Count > 0 ? new SupportResult(prepared.SafetyReasons) : null,
                Import: prepared.ExitCode == ExitCode.InputError ? null : import, DimCal: dimCal);
        }

        // 挪塔后的第二次运行从 P6s 续切：两次只差塔位时沿用第一次的 P0 输出与 P3–P6。报告字段先取出，之后不再引用这次准备的场景。
        IReadOnlyList<int> projectObjects = prepared.ProjectObjects;
        ShrinkReport? shrinkage = prepared.Shrinkage;
        object loadOutput = prepared.Scene!;
        object configOutput = prepared.Config!;
        Core.Slicing.ObjectTable objects = prepared.Scene!.Objects;
        SliceResumePoint? resumeFrom = null;
        if (resumePoint?.Inputs(prepared.Config!) is { } resumed)
        {
            (loadOutput, objects, configOutput) = (resumed.LoadOutput, resumed.Objects, resumed.ConfigOutput);
            resumeFrom = resumePoint;
        }

        resumePoint = null;
        SliceMemory? previous = memory?.Take();
        var request = new SliceRequest(
            loadOutput, configOutput, objects, Preload(cliWarnings, prepared.Warnings), threads, ScheduleMode.Identity, wantEstimate: options.Estimate, wantPreview: options.Preview)
        {
            GcodeFinalized = gcodeFinalized,
            ProjectObjects = projectObjects,
            TimeTable = options.MachineCalibration is null || machineCalibration is null ? null : Core.Estimate.TcoTimeTable.Parse(machineCalibration), // 收下的表（不收已在 P2 回退）
            Materials = options.MachineCalibration is null || machineCalibration is null ? null : MaterialsOf(machineCalibration), // P1 已核对
            WantTcoJob = wantTcoJob,
            CheckCollision = true, // 切片内跑机头碰撞检查，碰撞出拦打印的警告并写 tco_collision.json
            KeepResumePoint = CanRelocate(relocation), // 只有还允许挪塔的运行可能以挪塔结束
            ResumeFrom = resumeFrom,
            Previous = resumeFrom is null ? previous : null, // 续切的运行沿用续切点，不看上一次切片
            MemoryLimit = memory?.Limit ?? 0,
        };
        SliceRunResult r = SliceRunner.Run(request, null, cancellationToken);
        memory?.Put(r); // 取消、失败的运行也交回：已算完的步骤对本次的输入成立
        if (CanRelocate(relocation) && r.Status == RunStatus.PreconditionFailed && r.Result.TowerRelocation is { } moved)
        {
            // P2 避让后再按实际塔移进可打印区：记下前一次，原塔位、告知与报告都从用户配置的原塔位算起。
            relocation = relocation is null ? moved : moved with { Previous = relocation };
            resumePoint = r.ResumePoint;
            continue;
        }

        if (r.Status == RunStatus.Ok && !headMoveReverted && relocation is not null && FirstReason(relocation) == Core.ToolChange.TowerRelocationReason.Head
            && r.Result.Warnings is { } finished && finished.Any(w => w.Code.Code == Core.ToolChange.TcCodes.WTc026))
        {
            headMoveReverted = true;
            (movedRun, movedRelocation) = (r, relocation);
            relocation = null;
            resumePoint = null;
            continue;
        }

        if (movedRun is not null && r.Status is not (RunStatus.Ok or RunStatus.Cancelled))
        {
            (r, relocation) = (movedRun, movedRelocation);
        }

        movedRun = null;

        if (r.Status == RunStatus.Ok)
        {
            runFinished?.Invoke(r);
        }

        switch (r.Status)
        {
            case RunStatus.Ok:
                var products = new List<KeyValuePair<string, byte[]>>
                {
                    new(OutputStaging.Gcode, r.Gcode ?? throw new InvalidOperationException("successful run without G-code")),
                    new(OutputStaging.Warnings, r.WarningsJson ?? throw new InvalidOperationException("successful run without warnings.json")),
                };
                if (options.Estimate)
                {
                    products.Add(new(OutputStaging.Estimate, r.Estimate ?? throw new InvalidOperationException("successful run without estimate.json")));
                }

                if (options.Preview)
                {
                    products.Add(new(OutputStaging.Preview, r.Preview ?? throw new InvalidOperationException("successful run without preview.orcapreview")));
                }

                if (r.TcoLane is { } lane)
                {
                    products.Add(new(OutputStaging.TcoLaneInput, System.Text.Encoding.UTF8.GetBytes(lane.Input)));
                    products.Add(new(OutputStaging.TcoLanePlan, System.Text.Encoding.UTF8.GetBytes(lane.Plan)));
                }

                if (r.CollisionJson is { } collision)
                {
                    products.Add(new(OutputStaging.TcoCollision, collision));
                }

                if (r.TcoJob is { } job)
                {
                    foreach (KeyValuePair<string, string> jobFile in job)
                    {
                        products.Add(new(jobFile.Key, System.Text.Encoding.UTF8.GetBytes(jobFile.Value)));
                    }
                }

                return new(ExitCode.Success, [], products, Support: r.Support, Validation: r.Validation, Import: import,
                    Conflict: ConflictOf(r.Result.PathConflict, projectObjects), TcoTowerJson: r.TcoTowerJson, ValidationGcode: r.ValidationGcode,
                    TowerRelocation: relocation, Shrinkage: shrinkage, DimCal: dimCal, OutputName: r.OutputName, OutputNamePattern: r.OutputNamePattern);
            case RunStatus.Cancelled:
                throw new OperationCanceledException(cancellationToken);
            case RunStatus.Unsupported:
            case RunStatus.PreconditionFailed:
                FailureRecord f = r.Failure ?? throw new InvalidOperationException("failed run without a failure record");
                string message = FailureMessage(r.Result, f);
                if (relocation is not null)
                {
                    message += FormattableString.Invariant($" (the wipe tower was already moved automatically from ({relocation.OriginX:0.###}, {relocation.OriginY:0.###}) to ({relocation.ToX:0.###}, {relocation.ToY:0.###}))"); // 从原塔位算起
                }

                return new(r.ExitCode, [new RunError(f.ReasonCode, message, f.Text)], Support: r.Support, Validation: r.Validation, Import: import, DimCal: dimCal);
            default:
                FailureRecord? g = r.Failure;
                throw new InvalidOperationException("internal error in the slicing pipeline: " + (g is null ? "no failure record" : g.ReasonCode + " " + g.Message));
        }
        }
    }

    internal static bool CanRelocate(Core.ToolChange.TowerRelocation? relocation) => relocation is null || relocation.AllowsFitFollowUp;

    /// <summary>一次运行里第一次挪塔的原因（P2 避让后又移进可打印区时取 P2 那一次）。</summary>
    private static Core.ToolChange.TowerRelocationReason FirstReason(Core.ToolChange.TowerRelocation relocation) =>
        relocation.Previous is { } previous ? FirstReason(previous) : relocation.Reason;

    /// <summary>
    /// 切片前检查（D-VAL-003）：Worker 对会话自写输入切片（<see cref="SessionOwned"/> / <see cref="ProjectStaged"/>，配置文件来源、不带覆盖与 TCO 表）时 <see cref="RunCore"/> 的同一次
    /// P0 / P1 准备（同一组参数：不夹塔位、P2 可避让塔位）与同一条挪塔重准备，只执行到 P2（<see cref="SliceRunner.PreSliceCheck"/>）。P1 失败时 <c>Check</c> 为 null；
    /// <c>Request</c> 为最后一次准备成功的切片输入（热床判定在其上求）。
    /// </summary>
    internal static (M4InputsResult Prepared, SliceRequest? Request, PreSliceCheckResult? Check) PreSliceCheck(byte[] model, string modelFileName, byte[] config, int plate, int? restrictPlate,
        bool importSpaceIndices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(config);
        string full = EngineInfo.Version;
        int plus = full.IndexOf('+', StringComparison.Ordinal);
        var task = new GcodeTaskInputs(DateTime.UnixEpoch, EngineInfo.Name, plus < 0 ? full : full[..plus], plus < 0 ? string.Empty : full[(plus + 1)..], RunMode.Cli);
#pragma warning disable RS0030 // 线程数只影响调度，不进入任何输出（同 RunCore）。
        int threads = Environment.ProcessorCount;
#pragma warning restore RS0030
        var runOptions = new RunOptions(threads, ScheduleMode.Identity, cancellationToken);
        Core.ToolChange.TowerRelocation? relocation = null;
        while (true)
        {
            M4InputsResult prepared = M4Inputs.Prepare(
                model, modelFileName, M4ConfigBase.ConfigFile, config, [], plate, task, runOptions, ConfirmedDimensions.Production,
                restrictPlate: restrictPlate, sessionOwnedInput: true, clampTower: false, avoidTower: relocation is null, towerRelocation: relocation,
                importSpaceIndices: importSpaceIndices, fitTower: CanRelocate(relocation), appSlice: true);
            if (!prepared.IsOk)
            {
                return (prepared, null, null);
            }

            var request = new SliceRequest(prepared.Scene!, prepared.Config!, prepared.Scene!.Objects, Preload([], prepared.Warnings), threads, ScheduleMode.Identity, wantEstimate: false, wantPreview: false)
            {
                ProjectObjects = prepared.ProjectObjects,
            };
            PreSliceCheckResult check = SliceRunner.PreSliceCheck(request, cancellationToken);

            // 切片时 P2 避让塔位后以新塔位重准备再切（RunCore 同一循环）；检查只到 P2，P7t 的移进可打印区不会出现。
            if (relocation is null && check.Result.Status == RunStatus.PreconditionFailed && check.Result.TowerRelocation is { } moved)
            {
                relocation = moved;
                continue;
            }

            return (prepared, request, check);
        }
    }

    /// <summary>尺寸校准的结论：兜底重切的这次按兜底写回报；带表时取 P1 的回报与能否证明表没改变作业；没带表为 null。</summary>
    private static BackendDimCal? DimCalOf(SliceOptions options, M4InputsResult prepared)
    {
        if (options.DimensionCalibrationFallback is { } fallback)
        {
            return prepared.IsOk
                ? new BackendDimCal(DimensionCalibrationReport.Fallback(fallback.Table, prepared.TableProjects, prepared.FinalProjects, fallback.Reason), false, false)
                : null;
        }

        return options.DimensionCalibration is null ? null
            : new BackendDimCal(prepared.DimensionCalibration, prepared.DimensionCalibrationProvenUnchanged, prepared.DimensionCalibrationInternalMismatch);
    }

    internal static BackendConflict? ConflictOf(PathConflictReport? c, IReadOnlyList<int> projectObjects)
    {
        if (c is null)
        {
            return null;
        }

        int? Project(int? o) => o is int k && k >= 0 && k < projectObjects.Count ? projectObjects[k] : o;
        return new BackendConflict(c.Object1, c.Object2, c.HeightNm, c.Layer, Project(c.ObjectIndex1), Project(c.ObjectIndex2));
    }

    internal static string FailureMessage(RunResult result, FailureRecord failure)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(failure);
        return failure.Message;
    }

    /// <summary>预载警告：CLI 警告在前，P0/P1 的预载警告在后；整串按次序重新编 <see cref="WarningRecord.EmitSequence"/>。</summary>
    internal static List<WarningRecord> Preload(IReadOnlyList<CliWarning> cliWarnings, IReadOnlyList<WarningRecord> prepared)
    {
        var all = new List<WarningRecord>(cliWarnings.Count + prepared.Count);
        foreach (CliWarning w in cliWarnings)
        {
            all.Add(WarningRecord.Of(w.Code, 0, all.Count, default, null, w.Message));
        }

        foreach (WarningRecord w in prepared)
        {
            all.Add(w with { EmitSequence = all.Count });
        }

        return all;
    }

    /// <summary>report.json 的 <c>import</c>：模型与配置都在时给出；物体数、三角形数与模型导入报告取自 <see cref="M4Inputs"/> 那一次导入，不再重复导入。</summary>
    private static BackendImport? ImportOf(M4InputsResult prepared)
    {
        if (prepared.ModelImport is null || prepared.ConfigImport is null)
        {
            return null;
        }

        return new BackendImport(
            prepared.ObjectCount ?? throw new InvalidOperationException("model imported without an object count"),
            prepared.TriangleCount ?? throw new InvalidOperationException("model imported without a triangle count"),
            prepared.ModelImport,
            prepared.ConfigImport);
    }

    /// <summary>发布版附带的系统资源树：只给工程配置、没有 <c>--preset-root</c> 时取程序目录下的 <c>profiles</c>（原版命令行自带系统预设〔照 Lix Snapmaker_Orca.cpp〕）；没有时为
    /// null，照旧判 PROJECT_PRESET_LOAD。</summary>
    private static string? BundledPresetRoot()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "profiles");
        return Directory.Exists(dir) ? dir : null;
    }
}
