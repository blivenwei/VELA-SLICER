using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker;

internal enum SliceClass
{
    /// <summary>采用：退出码 0 且校验器通过。</summary>
    R0,

    /// <summary>回退：整单交原版（3、4、2、6、70，以及 Worker 自身判出的会话核对失败）。</summary>
    R1,

    /// <summary>安全拒绝：退出码 3 且类别 <c>E-SAFETY-REJECT</c>，不回退。</summary>
    R2,

    /// <summary>交用户修正：退出码 5，不回退。</summary>
    R3,

    /// <summary>取消：130，不回退、不记录。</summary>
    R4,
}

/// <summary>一次判定的结局。R0 时 <see cref="Gcode"/> 为暂存的产品文件，R2 / R3 时 <see cref="Message"/> 为给用户的文本。</summary>
/// <param name="Data">R2 / R3 错误应答的 <c>data</c>（JSON 原文，见 <see cref="WorkerSliceJob.FailureData"/>）；R0 时为应答的 <c>conflict</c>、<c>customGcodes</c>、<c>warnings</c>
/// 三项（JSON 对象原文，见 <see cref="WorkerSliceJob.SliceExtras"/>）；没有时 null。</param>
internal sealed record SliceVerdict(SliceClass Class, int? ExitCode, IReadOnlyList<WorkerReason> Reasons, string? Message = null, string? Gcode = null, string? Preview = null, string? Fingerprint = null, string? Data = null)
{
    /// <summary>沿用了上一次切片的哪些步骤，写本地日志（<see cref="SliceMemorySlot.Summary"/>）。</summary>
    public string? Reuse { get; init; }

    public string? TcoCalibration { get; init; }

    public CapturedTcoJob? TcoJob { get; init; }

    public WorkerTcoSplit.Composed? Calibration { get; init; }

    /// <summary>R3 应答的错误码（null 为 <c>SliceFailed</c>）：Worker 自己判出的输入错误照原版回其错误码（如涂色文件不合为 InvalidArgument）。</summary>
    public string? ReplyCode { get; init; }

    public string? Collision { get; init; }
}

/// <summary>
/// <c>slice</c> 请求交新引擎判定并出件。<c>slice</c> 帧自带全部输入（<c>inputPath</c> 与
/// <c>configurationJson</c>；原版也是新建 context、按 inputPath 重新导入、再写入 configurationJson），所以本作业的状态快照就是这一帧本身：
/// 模型字节在受理时一次读入私有暂存，之后不再读 inputPath。引擎经 CLI 同一入口在进程内运行，退出码按分类处理。
/// </summary>
internal static class WorkerSliceJob
{
    public const string StateUnverified = "SESSION_STATE_UNVERIFIED";

    public const string TcoDeferred = "WORKER_TCO_DEFERRED";

    /// <summary>
    /// 请求带我方尚未支持的载荷字段（<c>paintPath</c> 绘色），或 <c>objectConfigs</c> 中有形状不合的条目：
    /// 忽略它们会丢掉逐对象耗材与绘色、喷头分配与用户所设不同（红线邻近），此类作业整单交原版。
    /// </summary>
    public const string PayloadUnsupported = "WORKER_PAYLOAD_UNSUPPORTED";

    /// <summary>不支持而必须整单转原版的载荷字段，按检查次序。</summary>
    private static readonly string[] UnsupportedFields = ["paintPath"];

    /// <param name="snapshot">已在受理时读入的模型字节（会话开时与会话换入共用同一份）；null 时在此读 <c>inputPath</c>。</param>
    /// <param name="sessionOwnedInput">输入是 Worker 自己按会话状态写的暂存 3MF（只含几何、已在当前床上；<c>project-slice</c> 的派生盘）：
    /// 用 <see cref="PipelineBackend.SessionOwned"/>，不再按路径核对。</param>
    /// <param name="project">
    /// <c>project-slice</c>：Worker 侧唯一的物体映射：带交 CLI 的尺寸校准表（已核过原文大小并改好物体号），应答的物体序号与校准回报在写出时按它换回一次；
    /// 为 null 时（<c>slice</c>）按载荷读 <c>dimensionCalibration</c>，序号不换。
    /// </param>
    /// <param name="memory">上一次切片中间结果的存取口；null 时由会话（文档会话开着）按盘号取，会话关着为不留。</param>
    public static SliceVerdict Judge(WorkerRequest request, string stage, CancellationToken cancellationToken, byte[]? snapshot = null, bool sessionOwnedInput = false,
        ProjectObjectMap? project = null, SliceMemorySlot? memory = null)
    {
        WorkerTcoSplit.Input? tcoInput = null;
        if (request.HasPayload("tco", out JsonElement tco) && tco.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            SliceVerdict? deferred = WorkerTcoSplit.Read(tco, out tcoInput);
            if (deferred is not null)
            {
                return deferred;
            }
        }

        string? paintPath = null;
        foreach (string field in UnsupportedFields)
        {
            if (request.HasPayload(field, out JsonElement value) && Carries(value))
            {
                if (DocumentSessionHost.Enabled && value.ValueKind == JsonValueKind.String)
                {
                    paintPath = value.GetString();
                    continue;
                }

                return Fallback(PayloadUnsupported, field, "slice requests with " + field + " are handed to the reference engine (not supported yet)");
            }
        }

        string? inputPath = request.PayloadString("inputPath");
        string? outputPath = request.PayloadString("outputPath");
        byte[]? config = ConfigBytes(request);
        if (inputPath is null || outputPath is null || config is null)
        {
            return Fallback(StateUnverified, inputPath is null ? "inputPath" : outputPath is null ? "outputPath" : "configurationJson", "slice payload field missing or not readable");
        }

        if (tcoInput is not null)
        {
            config = WorkerTcoSplit.Merge(config, tcoInput.Overrides);
        }

        string? missing = MissingKey(config, out int missingCount);
        if (missing is not null)
        {
            return Fallback(StateUnverified, missing, missingCount < 0 ? "configurationJson is not an object of string values" : missingCount + " configuration key(s) missing; first: " + missing);
        }

        // objectConfigs 只有 null、缺失与空数组算没带（空串、空对象等形状不合，不用 Carries）；
        // 只接形状合格的条目（耗材与工艺键）；形状不合整单交原版，由原版给出它的应答。
        byte[]? objectConfigs = null;
        if (request.HasPayload("objectConfigs", out JsonElement edits) && edits.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && !(edits.ValueKind == JsonValueKind.Array && edits.GetArrayLength() == 0))
        {
            if (WellFormed(edits) is not { } file)
            {
                return Fallback(PayloadUnsupported, "objectConfigs", "objectConfigs entries that are not well-formed object or part option patches are handed to the reference engine");
            }

            objectConfigs = file;
        }

        // 尺寸校准套用表（我方扩展字段，原版没有）：缺失或 null 为不带表。带了就原文照写成暂存文件交 --dimension-calibration，Worker 不因内容拒切或转原版，
        // 形状与数值都由 CLI 判。原文超过 4 MiB 时不转交原表，改交一张只写明"已作废"的内部表。project-slice 已在受理时做过这一步。
        byte[]? dimensionTable = project?.DimensionTable;
        if (project is null && request.HasPayload("dimensionCalibration", out JsonElement dimcal) && dimcal.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            dimensionTable = ProjectObjectMap.OriginalTable(dimcal);
        }

        int plate = 1;
        if (request.HasPayload("plateIndex", out JsonElement plateIndex) && plateIndex.ValueKind != JsonValueKind.Null)
        {
            if (plateIndex.ValueKind != JsonValueKind.Number || !plateIndex.TryGetInt32(out int p) || p < 0 || p >= 1000)
            {
                return Fallback(StateUnverified, "plateIndex", "plateIndex is not a non-negative integer");
            }

            plate = p + 1;
        }

        int? restrictPlate = null;
        if (request.HasPayload("restrictPlate", out JsonElement restrict) && restrict.ValueKind != JsonValueKind.Null)
        {
            if (restrict.ValueKind != JsonValueKind.Number || !restrict.TryGetInt32(out int k) || k < 0 || k >= 1000)
            {
                return Fallback(StateUnverified, "restrictPlate", "restrictPlate is not a non-negative integer");
            }

            restrictPlate = k;
        }

        // 生成行的软件名与版本（我方扩展字段 softwareName / softwareVersion，原版协议没有）：
        // 不给或为 null 时写库名占位；给了但不是合格字符串时整单回退，与其他载荷字段同一口径。
        var softwareArgs = new List<string>();
        foreach ((string field, string option, bool allowSpace, int max) in new[]
        {
            ("softwareName", "--software-name", true, SliceOptions.MaxSoftwareName),
            ("softwareVersion", "--software-version", false, SliceOptions.MaxSoftwareVersion),
        })
        {
            if (request.HasPayload(field, out JsonElement e) && e.ValueKind != JsonValueKind.Null)
            {
                if (e.ValueKind != JsonValueKind.String || e.GetString() is not string text || !SliceOptions.IsSoftwareText(text, allowSpace, max))
                {
                    return Fallback(StateUnverified, field, field + " is not 1-" + max.ToString(System.Globalization.CultureInfo.InvariantCulture) + " printable ASCII characters" + (allowSpace ? " without leading or trailing spaces" : " without spaces"));
                }

                softwareArgs.Add(option);
                softwareArgs.Add(text);
            }
        }

        // G-code 缩略图（我方扩展字段 gcodeThumbnails，原版协议没有）：绝对路径的 PNG 数组，
        // 交 --gcode-thumbnail；引擎按配置 thumbnails 的尺寸挑选写块。不给或为 null 时不写块；形状不合整单回退，与其他载荷字段同一口径。
        if (request.HasPayload("gcodeThumbnails", out JsonElement pictures) && pictures.ValueKind != JsonValueKind.Null)
        {
            const int MaxThumbnails = 16;
            if (pictures.ValueKind != JsonValueKind.Array || pictures.GetArrayLength() > MaxThumbnails)
            {
                return Fallback(StateUnverified, "gcodeThumbnails", "gcodeThumbnails is not an array of at most 16 absolute PNG paths");
            }

            foreach (JsonElement picture in pictures.EnumerateArray())
            {
                if (picture.ValueKind != JsonValueKind.String || picture.GetString() is not string path || !DocumentSessionHost.IsValidPath(path) || !Path.IsPathFullyQualified(path))
                {
                    return Fallback(StateUnverified, "gcodeThumbnails", "gcodeThumbnails is not an array of at most 16 absolute PNG paths");
                }

                softwareArgs.Add("--gcode-thumbnail");
                softwareArgs.Add(path);
            }
        }

        Directory.CreateDirectory(stage);
        string model = Path.Combine(stage, "model" + Path.GetExtension(inputPath));
        byte[] modelBytes;
        try
        {
            // 输入超过一个字节数组的容量（DocumentImport.MaxFileBytes，约 2 GB）时读不进来：回同 import 的"文件太大"（负责人 2026-12-18 选甲），不当作读不出交原版。
            if (snapshot is null && new FileInfo(inputPath).Length is var inputBytes && inputBytes > SlicerNet.Core.Session.DocumentImport.MaxFileBytes)
            {
                string tooLarge = SlicerNet.Core.Session.DocumentImport.FileTooLarge(inputBytes);
                return new SliceVerdict(SliceClass.R3, ExitCode.InputError, [new WorkerReason("input", "E-IO", Path.GetFileName(inputPath), tooLarge)], tooLarge) { ReplyCode = "Unsupported" };
            }

            modelBytes = snapshot ?? File.ReadAllBytes(inputPath);
            File.WriteAllBytes(model, modelBytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SliceVerdict(SliceClass.R1, ExitCode.InputError, [new WorkerReason("input", "E-IO", Path.GetFileName(inputPath), "cannot read input file")]);
        }

        // 文档会话自己写的 owned 3MF 作输入：不比床；其他输入照命令行。两者都不夹塔位。
        // project-slice 的暂存输入：序号按导入序号报，与 Worker 的唯一映射同一空间。
        PipelineBackend backend = project is not null ? PipelineBackend.ProjectStaged
            : sessionOwnedInput || (DocumentSessionHost.Enabled && DocumentSessionHost.IsOwnedFile(inputPath, modelBytes)) ? PipelineBackend.SessionOwned : PipelineBackend.Worker;
        if (paintPath is not null)
        {
            // 原版：重新导入 inputPath、写入 configurationJson 之后整模型替换涂色。我方取写出这份 owned 3MF 时的会话状态，
            // 换上涂色后按同一写法重写暂存模型；不是我方写的 owned 输入时重新导入。
            bool reimported = false;
            DocumentState? owned = backend == PipelineBackend.SessionOwned ? DocumentSessionHost.OwnedState(inputPath, modelBytes) : null;
            if (owned is null)
            {
                // 不是我方写的输入时照原版重新导入，换上涂色后按会话写法重写暂存模型；会话关闭（没有写出器）时照旧交原版。
                if (!DocumentSessionHost.Enabled)
                {
                    return Fallback(PayloadUnsupported, "paintPath", "slice requests with paintPath on an input SliceCore did not write are handed to the reference engine");
                }

                // 照原版导入的盘：不带 restrictPlate 时只导入所选盘（涂色的物体下标是该盘内的下标，导入后该盘成为唯一的第 1 盘），
                // 带 restrictPlate 时导入全部盘、再由引擎限盘。只含几何的输入按本单配置的床居中落床。
                DocumentState fresh = DocumentState.Empty(DocumentMode.Model) with { Config = RequestConfig(config) };
                SessionOutcome read = DocumentImport.Run(fresh, new ImportRequest(model, restrictPlate is null ? plate - 1 : -1), cancellationToken);
                if (!read.Succeeded)
                {
                    string message = read.Message ?? "The model could not be imported.";
                    return new SliceVerdict(SliceClass.R3, null, [new WorkerReason("input", read.ErrorCode, "inputPath", message)], message) { ReplyCode = read.ErrorCode };
                }

                owned = read.State!;
                backend = PipelineBackend.SessionOwned;
                reimported = true;
                if (restrictPlate is null)
                {
                    plate = 1;
                }

                // 暂存模型改写成会话写法的 3MF（输入可能是 STL 等，扩展名随之改为 .3mf）。
                model = Path.Combine(stage, "model-session.3mf");
            }

            if (Painted(owned, paintPath, config, model, out byte[]? painted, alwaysWrite: reimported) is { } refused)
            {
                return refused;
            }

            if (reimported && WithoutProjectSettings(model, out painted) is { } stripFailed)
            {
                return stripFailed;
            }

            modelBytes = painted ?? modelBytes;
        }

        string configFile = Path.Combine(stage, "config.json");
        File.WriteAllBytes(configFile, config);
        string fingerprint = Convert.ToHexStringLower(SHA256.HashData(modelBytes)) + ":" + Convert.ToHexStringLower(SHA256.HashData(config));
        string outDir = Path.Combine(stage, "out");
        var args = restrictPlate is int restrictIndex
            ? new List<string> { "slice", model, "--config", configFile, "--out-dir", outDir, "--restrict-plate", restrictIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            : new List<string> { "slice", model, "--config", configFile, "--out-dir", outDir, "--plate", plate.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (request.PayloadString("previewOutputPath") is null)
        {
            args.Add("--no-preview");
        }

        if (objectConfigs is not null)
        {
            // 下标与耗材号范围由引擎在选盘后判（越界为用法错误 2，照常回退）；作业指纹加上这份文件。
            string editsFile = Path.Combine(stage, "object_configs.json");
            File.WriteAllBytes(editsFile, objectConfigs);
            args.Add("--object-configs");
            args.Add(editsFile);
            fingerprint += ":" + Convert.ToHexStringLower(SHA256.HashData(objectConfigs));
        }

        if (dimensionTable is not null)
        {
            // 作业指纹加上这份文件（同 objectConfigs；指纹只进日志，不做结果复用）。
            string dimcalFile = Path.Combine(stage, "dimcal.json");
            File.WriteAllBytes(dimcalFile, dimensionTable);
            args.Add("--dimension-calibration");
            args.Add(dimcalFile);
            fingerprint += ":" + Convert.ToHexStringLower(SHA256.HashData(dimensionTable));
        }

        // 出厂表交 --machine-calibration，由引擎判接受或回退。照原版先合成（RC2 ApplyTcoCalibration：出厂表紧凑重写，
        // 带 materials 时填入各绑定耗材的指纹），materials 块由引擎按作业输入配置核对（不合为 ConfigurationInvalid）。
        WorkerTcoSplit.Composed? composed = null;
        if (tcoInput is not null && tcoInput.Calibration is not null)
        {
            composed = WorkerTcoSplit.Compose(tcoInput, config, out SliceVerdict? refused);
            if (refused is not null)
            {
                return refused;
            }

            string calibrationFile = Path.Combine(stage, "calibration.json");
            File.WriteAllText(calibrationFile, composed!.Json, new System.Text.UTF8Encoding(false));
            args.Add("--machine-calibration");
            args.Add(calibrationFile);
        }

        args.AddRange(softwareArgs);

        cancellationToken.ThrowIfCancellationRequested();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        // 出 tcoJob 时：每个作业一个后端实例，请求带 WantTcoJob，成功运行的结果在此取作业数据（原版对每个导出的作业都留存）。
        CapturedTcoJob? captured = null;
        if (TcoJobStore.Emitting)
        {
            backend = backend.WithTcoJob(r => captured = TcoJobStore.Capture(r));
        }

        memory ??= DocumentSessionHost.Enabled ? new SliceMemorySlot(new SliceMemoryStore.Key(Guid.Empty, (ulong)(restrictPlate + 1 ?? plate))) : null;
        if (memory is not null)
        {
            backend = backend.WithMemory(memory);
        }

        int code = Program.Run([.. args], stdout, stderr, backend, cancellationToken);
        return Classify(code, outDir, stderr.ToString(), ProcessorSettings(config), project) with
        {
            Fingerprint = fingerprint, Reuse = memory?.Summary, TcoCalibration = composed is null ? null : TcoCalibrationJson(composed),
            TcoJob = code == ExitCode.Success ? captured : null, Calibration = composed,
        };
    }

    private static SliceVerdict Classify(int code, string outDir, string stderr, (int FilamentCount, double ZOffset) processor, ProjectObjectMap? project = null)
    {
        (List<WorkerReason> reasons, string? firstCode, string? text, WorkerReason? firstError) = ReadReport(Path.Combine(outDir, OutputStaging.Report));
        if (reasons.Count == 0 && code != ExitCode.Success && code != ExitCode.Cancelled)
        {
            if (firstError is not null)
            {
                reasons.Add(firstError with { Value = code.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            }
            else
            {
                string why = Explanation(stderr);
                reasons.Add(new WorkerReason("engine", firstCode ?? "exit", code.ToString(System.Globalization.CultureInfo.InvariantCulture), why));
                text ??= why;
            }
        }

        switch (code)
        {
            case ExitCode.Success:
                string gcode = Path.Combine(outDir, OutputStaging.Gcode);
                string preview = Path.Combine(outDir, OutputStaging.Preview);
                string collision = Path.Combine(outDir, OutputStaging.TcoCollision);
                return new SliceVerdict(SliceClass.R0, code, reasons, Gcode: gcode, Preview: File.Exists(preview) ? preview : null, Data: SliceExtras(outDir, processor, project))
                {
                    Collision = File.Exists(collision) ? collision : null,
                };
            case ExitCode.ValidationFailed when ValidatorBlocked(outDir) is { } blockedGcode:
                // 退出码 6 照常出件：校验器的阻止项逐条作为红色警告（blocksPrint 为真）随应答转发，
                // 应用照常显示、可导出到磁盘（导出时文件尾补"不能打印"标记），上传、开打照拦（应用发送前另跑校验器，同样不通过）。
                // 校验报告读不出、或读不出阻止项时不走这里，照旧回退（R1，宁拒勿放）。不留存 tcoJob（只在退出码 0 时留存）。
                string rejectedPreview = Path.Combine(outDir, OutputStaging.Preview);
                string rejectedCollision = Path.Combine(outDir, OutputStaging.TcoCollision);
                return new SliceVerdict(SliceClass.R0, code, reasons, Gcode: blockedGcode, Preview: File.Exists(rejectedPreview) ? rejectedPreview : null,
                    Data: SliceExtras(outDir, processor, project, validatorBlocked: true))
                {
                    Collision = File.Exists(rejectedCollision) ? rejectedCollision : null,
                };
            case ExitCode.Cancelled:
                return new SliceVerdict(SliceClass.R4, code, reasons);
            case ExitCode.Precondition:
                return new SliceVerdict(SliceClass.R3, code, reasons, text, Data: FailureData(Path.Combine(outDir, OutputStaging.Report)));
            case ExitCode.InputError when string.Equals(firstCode, SlicerNet.Core.Pipeline.M4Inputs.MaterialsCode, StringComparison.Ordinal):
                // materials 块不合：原版 tco_set_machine_calibration 回 TCO_E_SCHEMA → ConfigurationInvalid "TCO_E_SCHEMA: …"。
                string schema = SlicerNet.Core.Messages.MessageTable.Text("E-TCO-SLICE.schema", ("detail", text ?? string.Empty)).Text;
                return new SliceVerdict(SliceClass.R3, code, reasons, schema) { ReplyCode = "ConfigurationInvalid" };
            case ExitCode.Unsupported when string.Equals(firstCode, "E-SAFETY-REJECT", StringComparison.Ordinal):
                return new SliceVerdict(SliceClass.R2, code, reasons, text, Data: FailureData(Path.Combine(outDir, OutputStaging.Report)));
            default:
                // 3（不支持）、4（Q-W4）、2 / 6 / 70（我方缺陷）：回退。
                return new SliceVerdict(SliceClass.R1, code, reasons);
        }
    }

    /// <summary>report.json 的 support.reasons（四字段）、errors 首条的码与给用户的文本（R2 取首条原因的 hint.text，否则取 errors 首条消息）。</summary>
    private static (List<WorkerReason> Reasons, string? FirstCode, string? Text, WorkerReason? FirstError) ReadReport(string path)
    {
        var reasons = new List<WorkerReason>();
        string? firstCode = null;
        string? text = null;
        WorkerReason? firstError = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                firstCode = Str(errors[0], "code");
                text = Str(errors[0], "message");
                if (firstCode is not null && text is not null && Str(errors[0], "message_id") is { } errorId)
                {
                    firstError = new WorkerReason("engine", firstCode, string.Empty, firstCode + ": " + text, errorId, Params(errors[0]));
                }
            }

            if (root.TryGetProperty("support", out JsonElement support) && support.ValueKind == JsonValueKind.Object
                && support.TryGetProperty("reasons", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
            {
                string? hint = null;
                foreach (JsonElement r in list.EnumerateArray())
                {
                    reasons.Add(new WorkerReason(Str(r, "category") ?? string.Empty, Str(r, "key") ?? string.Empty, Str(r, "value") ?? string.Empty, Str(r, "message") ?? string.Empty,
                        Str(r, "message_id"), Params(r)));
                    if (hint is null && r.TryGetProperty("hint", out JsonElement h) && h.ValueKind == JsonValueKind.Object)
                    {
                        hint = Str(h, "text");
                    }
                }

                text = hint ?? text;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return (reasons, firstCode, text, firstError);
    }

    /// <summary>
    /// R2 / R3 错误应答的 <c>data</c>：从 <c>report.json</c> 原样取 <c>error</c> = <c>errors[0]</c>、
    /// <c>hint</c> = 第一条带提示的原因的 <c>hint</c>、<c>reasons</c> = <c>support.reasons</c>、<c>validation.errors</c>（场景校验失败时，供 <c>E-SCENE-VALIDATION</c> 的 <c>{issue}</c> 引用），各项带 <c>message_id</c> 与 <c>params</c>，应用据此渲染；
    /// 都没有或报告读不出时 null（应答照旧只有消息文本）。
    /// </summary>
    internal static string? FailureData(string reportPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            JsonElement root = doc.RootElement;
            JsonElement? error = root.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0 ? errors[0] : null;
            JsonElement? reasons = null;
            JsonElement? hint = null;
            if (root.TryGetProperty("support", out JsonElement support) && support.ValueKind == JsonValueKind.Object
                && support.TryGetProperty("reasons", out JsonElement list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
            {
                reasons = list;
                foreach (JsonElement r in list.EnumerateArray())
                {
                    if (r.TryGetProperty("hint", out JsonElement h) && h.ValueKind == JsonValueKind.Object)
                    {
                        hint = h;
                        break;
                    }
                }
            }

            JsonElement? validationErrors = root.TryGetProperty("validation", out JsonElement validation) && validation.ValueKind == JsonValueKind.Object
                && validation.TryGetProperty("errors", out JsonElement ve) && ve.ValueKind == JsonValueKind.Array && ve.GetArrayLength() > 0 ? ve : null;
            if (error is null && reasons is null)
            {
                return null;
            }

            var buffer = new System.Buffers.ArrayBufferWriter<byte>(512);
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                if (error is { } e)
                {
                    w.WritePropertyName("error");
                    e.WriteTo(w);
                }

                if (hint is { } hh)
                {
                    w.WritePropertyName("hint");
                    hh.WriteTo(w);
                }

                if (reasons is { } rs)
                {
                    w.WritePropertyName("reasons");
                    rs.WriteTo(w);
                }

                if (validationErrors is { } vs)
                {
                    w.WritePropertyName("validation");
                    w.WriteStartObject();
                    w.WritePropertyName("errors");
                    vs.WriteTo(w);
                    w.WriteEndObject();
                }

                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 我方警告 → 原版切片应答 <c>warnings[]</c> 的条目。原版应答只带 <c>Print::validate</c> 的警告与 Print / PrintObject 各步骤的当前警告
    /// 〔照 U1-TCO <c>orca_bridge.cpp</c> <c>slice_warnings_json</c>〕，这里只列有原版对应的消息号：
    /// 来源、级别（1 = CRITICAL）、<c>messageId</c>（SlicingNotificationType）、步骤号（PrintStep / PrintObjectStep；validate 为 null）、optKey。
    /// 其余警告（配置诊断、本引擎自有的告警）原版不显示，只在 warnings.json 中。路径冲突原版只出横幅（<c>conflict</c>），不进此列表。
    /// </summary>
    /// <summary>该警告在切片应答 <c>warnings[]</c> 中的级别（1 = CRITICAL）；不在表中为 0。热床即时检查（<see cref="SessionBedTypeCheck"/>）用同一级别。</summary>
    internal static int OriginalWarningLevel(string code) => OriginalWarnings.TryGetValue(code, out var e) ? e.Level : 0;

    private static readonly Dictionary<string, (string Source, int Level, int MessageId, int? Step, string? OptKey)> OriginalWarnings = new(StringComparer.Ordinal)
    {
        ["W-SUP-001.object"] = ("validate", 0, 0, null, null),        // Print.cpp（每物体，无 optKey）
        ["W-SUP-001.global"] = ("validate", 0, 0, null, null),        // 同上；原版逐物体发，本引擎全局一条
        ["W-TC-023"] = ("validate", 0, 0, null, null),                // Print.cpp（官方 2.4.1：layered_print_cleareance_valid 的塔句，无 optKey）
        // 本库自有（原版此处拒切）："无稀疏层"时为免机头碰撞模型挪塔 / 挪不开 / 改打整塔，转发给应用出黄卡（负责人 2026-12-09，D-TCO-005 0.4）。
        ["W-TC-025"] = ("validate", 0, 0, null, "wipe_tower_no_sparse_layers"),
        ["W-TC-026"] = ("validate", 0, 0, null, "wipe_tower_no_sparse_layers"),
        ["W-TC-027"] = ("validate", 0, 0, null, "wipe_tower_no_sparse_layers"),
        ["W-SUP-003"] = ("validate", 0, 0, null, "support_nozzle_diameter"), // Print.cpp
        ["W-SLC-EMPTY-LAYERS"] = ("print", 1, 3, 2, null),            // GCode.cpp：psGCodeExport，SlicingEmptyGcodeLayers
        ["W-SLC-XY-COMP-PAINTED"] = ("object", 1, 0, 0, null),        // PrintObjectSlice.cpp：posSlice
        ["W-SLC-SHRINK-MISMATCH"] = ("validate", 0, 0, null, null),   // Print.cpp（warn 无 optKey）
        ["W-SLC-JERK-LOW.default_jerk"] = ("validate", 0, 0, null, "default_jerk"),      // Print.cpp（motion_warning，optKey 为告警键）
        ["W-SLC-JERK-LOW.outer_wall_jerk"] = ("validate", 0, 0, null, "outer_wall_jerk"),
        ["W-SLC-JERK-LOW.inner_wall_jerk"] = ("validate", 0, 0, null, "inner_wall_jerk"),
        ["W-SLC-JERK-CAPPED.default_jerk"] = ("validate", 0, 0, null, "default_jerk"),      // Print.cpp
        ["W-SLC-JERK-CAPPED.outer_wall_jerk"] = ("validate", 0, 0, null, "outer_wall_jerk"),
        ["W-SLC-JERK-CAPPED.inner_wall_jerk"] = ("validate", 0, 0, null, "inner_wall_jerk"),
        ["W-SLC-JERK-CAPPED.infill_jerk"] = ("validate", 0, 0, null, "infill_jerk"),
        ["W-SLC-JERK-CAPPED.top_surface_jerk"] = ("validate", 0, 0, null, "top_surface_jerk"),
        ["W-SLC-JERK-CAPPED.initial_layer_jerk"] = ("validate", 0, 0, null, "initial_layer_jerk"),
        ["W-SLC-JERK-CAPPED.travel_jerk"] = ("validate", 0, 0, null, "travel_jerk"),
        // 多头独立层高按区域合层的告警：原版 validate 逐物体 warn(…, "extruder_layer_height" / "split_wall_adjust", object)。
        ["W-RLH-001"] = ("validate", 0, 0, null, "extruder_layer_height"),
        ["W-RLH-002"] = ("validate", 0, 0, null, "extruder_layer_height"),
        ["W-RLH-003"] = ("validate", 0, 0, null, "extruder_layer_height"),
        ["W-RLH-004"] = ("validate", 0, 0, null, "split_wall_adjust"),
        ["W-RLH-005"] = ("validate", 0, 0, null, "extruder_layer_height"),
        ["W-RLH-006"] = ("validate", 0, 0, null, "extruder_layer_height"),
        ["W-RLH-007"] = ("validate", 0, 0, null, "extruder_layer_height"),
        ["W-RLH-008"] = ("validate", 0, 0, null, "extruder_layer_height"),
        ["W-RLH-009"] = ("validate", 0, 0, null, "extruder_layer_height"),
        // 热床与耗材提示（官方 2.4.1 Plater.cpp 13388–13430 通知；低温冷打钢板 TPU 为严重警告 22936–22941，D-BED-001）。
        ["W-BED-001"] = ("validate", 0, 0, null, "curr_bed_type"),
        ["W-BED-002"] = ("validate", 0, 0, null, "curr_bed_type"),
        ["W-BED-003"] = ("validate", 0, 0, null, "curr_bed_type"),
        ["W-BED-004"] = ("validate", 1, 0, null, "curr_bed_type"),
    };

    /// <summary>
    /// 原版没有、但须转发给应用的本库警告族：机头碰撞、引擎自检降级、设置未生效。另外凡 <c>blocks_print</c> 为真的警告一律转发。
    /// 这些条目 <c>source</c> 写 <c>engine</c>，<c>level</c> 0、<c>messageId</c> 0、<c>step</c> 与 <c>optKey</c> 为 null，排在原版各组之后。
    /// 塔悬空 <c>X-AIR.*</c> 不在此表：校验器的发现不进 warnings.json，只经 <see cref="ValidatorForwardedFamilies"/> 从 validation.json 转发一次。
    /// </summary>
    private static readonly string[] ForwardedFamilies = ["X-COLLIDE.", "E-SELFCHECK.", "W-NOTAPPLIED."]; // 族前缀带点：消息号为"码.变体"（码本身也算）

    /// <summary>
    /// 校验器降为黄色的发现中须转发的族（塔悬空 <c>X-AIR.*</c>）。校验器的发现不进 warnings.json，只在 <c>validation.json</c> 的 <c>failures</c> 中，
    /// 这里取其中 <c>severity</c> 为 <c>warn</c> 的条目；同一消息号最多 <see cref="SlicerNet.Core.Pipeline.Warnings.WarningAggregator.MaxOccurrences"/> 条（与 warnings.json 每码列出的上限相同），
    /// 其余族（如 X-FLOW.1 的高频警告）不转发。另转发塔对零件同格 <c>X-OVERLAP.*</c>（对齐原版降为严重警告，<c>level</c> 写 1 = CRITICAL，应用出严重警告卡；
    /// X-OVERLAP.2 塔对裙边、各款圆弧格判不了自 D-VAL-004 起也只警告，一并转发）。
    /// 负责人 12-15 批准（D-VAL-004 第 3、5 项：只警告，测试也不拦）从拦截降为警告的自查项同样转发，出黄卡、不悄悄丢掉：加热却从不挤出的头（V-B.7）、
    /// 回抽超过"配置 + 2 mm"（X-RETRACT.1.single / .2）、排除物体后回抽累计（X-STRUCTURE.22）、
    /// 单条流量超过上限 2 倍（X-FLOW.1.block）。X-STRUCTURE.5（缺 PRINT_END）不转发：写出器已自动补写，负责人 12-15 定不提示用户。
    /// </summary>
    private static readonly string[] ValidatorForwardedFamilies =
        ["X-AIR.", "X-OVERLAP.", "V-B.7.", "X-RETRACT.1.single.", "X-RETRACT.2.", "X-STRUCTURE.22.", "X-FLOW.1.block."];

    /// <summary>以 <c>level</c> 1（CRITICAL，原版 PrintStateBase::WarningLevel）转发的校验器族：塔对零件同格（原版切后报"G-code 路径冲突"严重警告）。</summary>
    private static readonly string[] ValidatorCriticalFamilies = ["X-OVERLAP."];

    private static readonly (string Source, int Level, int MessageId, int? Step, string? OptKey) EngineWarning = ("engine", 0, 0, null, null);

    private static readonly (string Source, int Level, int MessageId, int? Step, string? OptKey) EngineCriticalWarning = ("engine", 1, 0, null, null);

    /// <summary>
    /// R0 应答 data 的 <c>conflict</c>、<c>customGcodes</c>、<c>warnings</c>（三个键总在）。原版 Worker 用 Web 缺省 JSON 选项写出，
    /// null 照写，条目形状照原版：
    /// <list type="bullet">
    /// <item><c>conflict</c>：report.json 的 <c>conflict</c>，没有时 null。<c>height</c> 照原版取 float mm 再扩为 double；原生物体号 <c>object1Id</c> / <c>object2Id</c>
    /// 本引擎没有，写 null，应用只用序号。</item>
    /// <item><c>customGcodes</c>：出件里的暂停与自定义 G-code（<see cref="WorkerCustomGcodes"/>）。原版成功切片总给数组（没有时为空数组）。</item>
    /// <item><c>warnings</c>：<see cref="OriginalWarnings"/> 所列消息号的警告，取自 warnings.json（每条出现记录）与 report.json 的 <c>validation.warnings</c>；
    /// 次序照原版：validate 在前，其次 print（按步骤），再次 object（按物体序号、步骤），同组内按出现次序。每条另带 <c>message_id</c> 与 <c>params</c>。
    /// 另转发 <see cref="ForwardedFamilies"/> 与全部 <c>blocks_print</c> 为真的警告，排在最后；每条都带 <c>blocksPrint</c>（取 warnings.json 的 <c>blocks_print</c>，
    /// 没有该字段时按消息表）。</item>
    /// </list>
    /// 报告读不出时 <c>conflict</c> 为 null、<c>warnings</c> 为空数组（原版读不出时同样当作没有）。
    /// </summary>
    /// <summary>
    /// 退出码 6 的出件：<c>output.gcode.rejected</c> 在、<c>validation.json</c> 读得出且 <c>failures</c> 里至少有一条 <c>severity</c> 为 <c>block</c>
    /// 并带 <c>message_id</c> 与 <c>message</c> 时，返回该 G-code 的路径；否则 null（照旧回退）。
    /// </summary>
    internal static string? ValidatorBlocked(string outDir)
    {
        string gcode = Path.Combine(outDir, OutputStaging.GcodeRejected);
        if (!File.Exists(gcode))
        {
            return null;
        }

        using JsonDocument? validation = TryParse(Path.Combine(outDir, OutputStaging.Validation));
        if (validation is null || validation.RootElement.ValueKind != JsonValueKind.Object
            || !validation.RootElement.TryGetProperty("failures", out JsonElement failures) || failures.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement f in failures.EnumerateArray())
        {
            if (f.ValueKind == JsonValueKind.Object && Str(f, "severity") == "block" && Str(f, "message_id") is not null && Str(f, "message") is not null)
            {
                return gcode;
            }
        }

        return null;
    }

    /// <param name="validatorBlocked">退出码 6 的出件（<see cref="ValidatorBlocked"/>）：另转发校验器的阻止项（<c>severity</c> 为 <c>block</c>），一律 <c>blocksPrint</c> 为真，
    /// 同一消息号至多 <see cref="SlicerNet.Core.Pipeline.Warnings.WarningAggregator.MaxOccurrences"/> 条（带 <c>id_entries</c>、<c>id_count</c> 总数）；自定义 G-code 读 <c>output.gcode.rejected</c>。</param>
    internal static string SliceExtras(string outDir, (int FilamentCount, double ZOffset) processor, ProjectObjectMap? project = null, bool validatorBlocked = false)
    {
        int? Project(int? index) => project is null ? index : project.SummaryIndex(index);

        JsonDocument? report = TryParse(Path.Combine(outDir, OutputStaging.Report));
        JsonDocument? warnings = TryParse(Path.Combine(outDir, OutputStaging.Warnings));
        JsonDocument? validation = TryParse(Path.Combine(outDir, OutputStaging.Validation));
        try
        {
            var items = new List<(int Group, int Object, int Step, int Seq, string Message, string MessageId, JsonElement? Params, int? ObjectIndex, (string Source, int Level, int MessageId, int? Step, string? OptKey) Map, bool Blocks)>();
            if (Member(warnings?.RootElement, "warnings", JsonValueKind.Array) is { } groups)
            {
                foreach (JsonElement g in groups.EnumerateArray())
                {
                    if (Member(g, "occurrences", JsonValueKind.Array) is not { } occ)
                    {
                        continue;
                    }

                    foreach (JsonElement o in occ.EnumerateArray())
                    {
                        Add(o, Str(o, "detail"), Int(o, "object_index"));
                    }
                }
            }

            if (Member(Member(report?.RootElement, "validation", JsonValueKind.Object), "warnings", JsonValueKind.Array) is { } vw)
            {
                foreach (JsonElement v in vw.EnumerateArray())
                {
                    Add(v, Str(v, "message"), null);
                }
            }

            // 每个转发的校验器消息号截断前的总数：条目数与各条 count 之和（没有 count 的条目按 1 计），
            // 写进该消息号转发的每一条，应用不必依赖次序。
            var totals = new Dictionary<string, (long Entries, long Count)>(StringComparer.Ordinal);
            if (Member(validation?.RootElement, "failures", JsonValueKind.Array) is { } vf)
            {
                foreach (JsonElement v in vf.EnumerateArray())
                {
                    if (Forwarded(v) && Str(v, "message_id") is { } tid)
                    {
                        long c = Member(v, "params", JsonValueKind.Object) is { } tp && Str(tp, "count") is { } cs
                            && long.TryParse(cs, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long cv) ? cv : 1;
                        totals.TryGetValue(tid, out var acc);
                        totals[tid] = (acc.Entries + 1, acc.Count + c);
                    }
                }

                var listed = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (JsonElement v in vf.EnumerateArray())
                {
                    if (Forwarded(v) && Str(v, "message_id") is { } vid)
                    {
                        listed.TryGetValue(vid, out int n);
                        if (n < SlicerNet.Core.Pipeline.Warnings.WarningAggregator.MaxOccurrences)
                        {
                            listed[vid] = n + 1;
                            Add(v, Str(v, "message"), null, validatorFinding: true, validatorBlock: Str(v, "severity") == "block");
                        }
                    }
                }
            }

            var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WritePropertyName("conflict");
                if (Member(report?.RootElement, "conflict", JsonValueKind.Object) is { } c && Str(c, "object1") is { } name1 && Str(c, "object2") is { } name2
                    && Long(c, "height_nm") is long heightNm && Int(c, "layer") is int layer)
                {
                    w.WriteStartObject();
                    w.WriteString("object1", name1);
                    w.WriteString("object2", name2);
                    w.WriteNumber("height", (double)(float)(heightNm / 1e6));
                    w.WriteNumber("layer", layer);
                    w.WriteNull("object1Id");
                    w.WriteNull("object2Id");
                    WriteInt(w, "object1Index", Project(Int(c, "object1_index")));
                    WriteInt(w, "object2Index", Project(Int(c, "object2_index")));
                    w.WriteEndObject();
                }
                else
                {
                    w.WriteNullValue();
                }

                WorkerCustomGcodes.Write(w, Path.Combine(outDir, validatorBlocked ? OutputStaging.GcodeRejected : OutputStaging.Gcode), processor.FilamentCount, processor.ZOffset);
                w.WriteStartArray("warnings");
                foreach (var x in System.Linq.Enumerable.ThenBy(System.Linq.Enumerable.ThenBy(System.Linq.Enumerable.ThenBy(
                    System.Linq.Enumerable.OrderBy(items, i => i.Group), i => i.Object), i => i.Step), i => i.Seq))
                {
                    w.WriteStartObject();
                    w.WriteString("source", x.Map.Source);
                    w.WriteString("message", x.Message);
                    w.WriteNumber("level", x.Map.Level);
                    w.WriteNumber("messageId", x.Map.MessageId);
                    WriteInt(w, "step", x.Map.Step);
                    w.WriteNull("objectId");
                    if (x.Map.OptKey is null)
                    {
                        w.WriteNull("optKey");
                    }
                    else
                    {
                        w.WriteString("optKey", x.Map.OptKey);
                    }

                    WriteInt(w, "objectIndex", x.ObjectIndex);
                    w.WriteString("message_id", x.MessageId);
                    if (totals.TryGetValue(x.MessageId, out var total))
                    {
                        // 校验器发现：原有参数之后补 id_entries、id_count（字符串，同 params 的写法）
                        w.WriteStartObject("params");
                        if (x.Params is { } vps)
                        {
                            foreach (JsonProperty pp in vps.EnumerateObject())
                            {
                                pp.WriteTo(w);
                            }
                        }

                        w.WriteString("id_entries", total.Entries.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        w.WriteString("id_count", total.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        w.WriteEndObject();
                    }
                    else if (x.Params is { } ps)
                    {
                        w.WritePropertyName("params");
                        ps.WriteTo(w);
                    }

                    w.WriteBoolean("blocksPrint", x.Blocks);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                // 擦拭塔自动避让与移进可打印区：挪过塔位时为 { plate, fromX, fromY, x, y, reason }（plate 从 0 起，坐标 mm），否则 null。
                w.WritePropertyName("towerRelocation");
                if (Member(report?.RootElement, "tower_relocation", JsonValueKind.Object) is { } t && Int(t, "plate_index") is int plate
                    && Long(t, "from_x_nm") is long fx && Long(t, "from_y_nm") is long fy && Long(t, "x_nm") is long tx && Long(t, "y_nm") is long ty)
                {
                    w.WriteStartObject();
                    w.WriteNumber("plate", plate);
                    w.WriteNumber("fromX", fx / 1e6);
                    w.WriteNumber("fromY", fy / 1e6);
                    w.WriteNumber("x", tx / 1e6);
                    w.WriteNumber("y", ty / 1e6);
                    w.WriteString("reason", Member(t, "reason", JsonValueKind.String)?.GetString() ?? "objects");
                    w.WriteEndObject();
                }
                else
                {
                    w.WriteNullValue();
                }

                w.WritePropertyName("shrinkage");
                if (Member(report?.RootElement, "shrinkage", JsonValueKind.Object) is { } sh
                    && Factor(sh, "xy_factor") is double xy && Factor(sh, "z_factor") is double z
                    && sh.TryGetProperty("mismatch", out JsonElement mm) && mm.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    w.WriteStartObject();
                    w.WriteNumber("xyFactor", xy);
                    w.WriteNumber("zFactor", z);
                    w.WriteBoolean("mismatch", mm.GetBoolean());
                    w.WriteEndObject();
                }
                else
                {
                    w.WriteNullValue();
                }

                w.WritePropertyName("dimensionCalibration");
                if (Member(report?.RootElement, "dimension_calibration", JsonValueKind.Object) is { } dc)
                {
                    ProjectObjectMap.WriteReport(w, dc, project);
                }
                else
                {
                    w.WriteNullValue();
                }

                if (Member(report?.RootElement, "output_name", JsonValueKind.String) is { } outputName)
                {
                    w.WriteString("outputName", outputName.GetString());
                }
                else
                {
                    w.WriteNull("outputName");
                }

                if (Member(report?.RootElement, "output_name_pattern", JsonValueKind.String) is { } outputNamePattern)
                {
                    w.WriteString("outputNamePattern", outputNamePattern.GetString());
                }
                else
                {
                    w.WriteNull("outputNamePattern");
                }

                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);

            // validatorFinding：取自 validation.json、已按 ValidatorForwardedFamilies 筛过的校验器发现（不再按 ForwardedFamilies 筛）。
            // 转发的校验器发现：ValidatorForwardedFamilies 中降为黄色的条目；退出码 6 的出件另转发全部阻止项。
            bool Forwarded(JsonElement v) => Str(v, "message_id") is { } fid
                && ((Str(v, "severity") == "warn" && Array.Exists(ValidatorForwardedFamilies, f => SlicerNet.Core.Pipeline.Warnings.WarningRecord.BelongsTo(fid, f[..^1])))
                    || (validatorBlocked && Str(v, "severity") == "block"));

            void Add(JsonElement e, string? message, int? objectIndex, bool validatorFinding = false, bool validatorBlock = false)
            {
                objectIndex = Project(objectIndex);
                string? id = Str(e, "message_id");
                if (id is null || message is null)
                {
                    return;
                }

                bool blocks = validatorBlock || (e.TryGetProperty("blocks_print", out JsonElement b) && b.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? b.GetBoolean()
                    : SlicerNet.Core.Messages.MessageTable.BlocksPrint(id));
                if (!OriginalWarnings.TryGetValue(id, out var map))
                {
                    if (!blocks && !validatorFinding && !Array.Exists(ForwardedFamilies, f => SlicerNet.Core.Pipeline.Warnings.WarningRecord.BelongsTo(id, f[..^1])))
                    {
                        return;
                    }

                    map = validatorFinding && Array.Exists(ValidatorCriticalFamilies, f => SlicerNet.Core.Pipeline.Warnings.WarningRecord.BelongsTo(id, f[..^1]))
                        ? EngineCriticalWarning : EngineWarning;
                }

                int group = map.Source switch { "validate" => 0, "print" => 1, "object" => 2, _ => 3 };
                JsonElement? ps = Member(e, "params", JsonValueKind.Object);
                items.Add((group, group == 2 ? objectIndex ?? -1 : 0, map.Step ?? 0, items.Count, message, id, ps, map.Source == "print" ? null : objectIndex, map, blocks));
            }
        }
        finally
        {
            report?.Dispose();
            warnings?.Dispose();
            validation?.Dispose();
        }

        static JsonElement? Member(JsonElement? e, string name, JsonValueKind kind) =>
            e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out JsonElement v) && v.ValueKind == kind ? v : null;

        static long? Long(JsonElement e, string name) =>
            Member(e, name, JsonValueKind.Number) is { } v && v.TryGetInt64(out long x) ? x : null;

        static int? Int(JsonElement e, string name) =>
            Member(e, name, JsonValueKind.Number) is { } v && v.TryGetInt32(out int x) ? x : null;

        static double? Factor(JsonElement e, string name) =>
            Str(e, name) is string t && double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double x) ? x : null;

        static void WriteInt(Utf8JsonWriter w, string name, int? value)
        {
            if (value is int v)
            {
                w.WriteNumber(name, v);
            }
            else
            {
                w.WriteNull(name);
            }
        }
    }

    private static JsonDocument? TryParse(string path)
    {
        try
        {
            return JsonDocument.Parse(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>原因的 <c>params</c>（字符串值的对象，按报告中的次序）；没有时 null。</summary>
    private static List<KeyValuePair<string, string>>? Params(JsonElement r)
    {
        if (!r.TryGetProperty("params", out JsonElement ps) || ps.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var list = new List<KeyValuePair<string, string>>();
        foreach (JsonProperty p in ps.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.String)
            {
                list.Add(new(p.Name, p.Value.GetString()!));
            }
        }

        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// 标准错误中说明错误的一行：宏诊断的首行（<c>MACRO &lt;代码&gt;: …</c>；其前后是原版外层文案）优先，
    /// 其次是第一行 <c>error &lt;代码&gt; …</c> 连同其续行（组合消息），都没有时取末行。
    /// </summary>
    private static string Explanation(string text)
    {
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string line in lines)
        {
            if (line.StartsWith("MACRO ", StringComparison.Ordinal))
            {
                return line;
            }
        }

        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("error ", StringComparison.Ordinal))
            {
                int end = i + 1;
                while (end < lines.Length && !IsLeveled(lines[end]))
                {
                    end++;
                }

                return string.Join('\n', lines, i, end - i);
            }
        }

        return lines.Length == 0 ? string.Empty : lines[^1];
    }

    private static bool IsLeveled(string line) =>
        line.StartsWith("error ", StringComparison.Ordinal) || line.StartsWith("warning ", StringComparison.Ordinal)
        || line.StartsWith("info ", StringComparison.Ordinal) || line.StartsWith("MACRO ", StringComparison.Ordinal);

    /// <summary><c>configurationJson</c> 的字节：字符串取其内容，对象取原文；其他形状 null。</summary>
    /// <summary>
    /// G-code 处理器读配置的两项〔照 Lix <c>GCodeProcessor.cpp</c>：耗材数为 <c>filament_diameter</c> 的项数；<c>z_offset</c>〕；
    /// 读不出时耗材数 1、<c>z_offset</c> 0。
    /// </summary>
    private static (int FilamentCount, double ZOffset) ProcessorSettings(byte[] config)
    {
        int count = 1;
        double zOffset = 0;
        try
        {
            using var doc = JsonDocument.Parse(config);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("filament_diameter", out JsonElement d) && d.ValueKind == JsonValueKind.String)
                {
                    count = d.GetString()!.Split(',').Length;
                }

                if (doc.RootElement.TryGetProperty("z_offset", out JsonElement z) && z.ValueKind == JsonValueKind.String
                    && double.TryParse(z.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && double.IsFinite(v))
                {
                    zOffset = v;
                }
            }
        }
        catch (JsonException)
        {
        }

        return (count, zOffset);
    }

    internal static byte[]? ConfigBytes(WorkerRequest request)
    {
        if (!request.HasPayload("configurationJson", out JsonElement c))
        {
            return null;
        }

        return c.ValueKind switch
        {
            JsonValueKind.String => Encoding.UTF8.GetBytes(c.GetString()!),
            JsonValueKind.Object => Encoding.UTF8.GetBytes(c.GetRawText()),
            _ => null,
        };
    }

    /// <summary>
    /// 配置核对：配置必须是值全为字符串的 JSON 对象，且含我方要读取的全部键：键表中打印机 / 工艺 / 耗材类、
    /// 并且是原版 FullPrintConfig 成员的键（〔Lix〕 PrintConfig.cpp，assets/config/lix_defaults.json；原版整份配置必含这些键，
    /// 254 份 config.ini 无一缺失）。键表里其他分支才有的键不要求；<c>u1tco_machine_calibration</c> 本不在读回中，除外。
    /// 返回字节序第一个缺失的键与缺失数；形状不对时返回 "configurationJson"、数为 -1；齐全时 null。
    /// </summary>
    internal static string? MissingKey(byte[] config, out int count)
    {
        count = 0;
        HashSet<string> present;
        try
        {
            using var doc = JsonDocument.Parse(config);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                count = -1;
                return "configurationJson";
            }

            present = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String)
                {
                    count = -1;
                    return "configurationJson";
                }

                present.Add(p.Name);
            }
        }
        catch (JsonException)
        {
            count = -1;
            return "configurationJson";
        }

        string? first = null;
        foreach (KeyDefinition key in KeyRegistry.All)
        {
            if ((key.Category & (KeyCategory.Printer | KeyCategory.Process | KeyCategory.Filament)) == 0
                || string.Equals(key.Name, "u1tco_machine_calibration", StringComparison.Ordinal)
                || !LixDefaults.TryGet(key.Name, out LixDefaults.Entry? lix) || !lix.InFullPrintConfig
                || present.Contains(key.Name))
            {
                continue;
            }

            first ??= key.Name;
            count++;
        }

        return first;
    }

    /// <summary>
    /// objectConfigs 每条都形状合格时，返回交引擎的规范 JSON；否则 null（整单交原版）。形状照原版：
    /// <c>{objectIndex: int ≥ 0, volumeIndex: int ≥ −1, config: {...}}</c> 三个字段恰好各一次；补丁非空、在原版预算内，键为 <c>extruder</c> 或该层可写的工艺键，
    /// 值为字符串或 null（<c>extruder</c> 为十进制整数全串）。值的读法、耗材号范围、整体校验由引擎判（不合为用法错误 2，照常 R1）。
    /// </summary>
    private static byte[]? WellFormed(JsonElement edits) =>
        edits.ValueKind == JsonValueKind.Array && Core.Pipeline.ObjectConfigEdits.Parse(Encoding.UTF8.GetBytes(edits.GetRawText()), out _) is { } parsed
            ? Core.Pipeline.ObjectConfigEdits.Write(parsed)
            : null;

    private static bool Carries(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => false,
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().MoveNext(),
        _ => true,
    };

    /// <summary>
    /// 带涂色文件的切片：在 <paramref name="owned"/> 上整模型替换涂色（<see cref="PaintEdit.Import"/>，多色上限按本单配置的材料数），有变化时
    /// 把结果写到暂存模型 <paramref name="model"/> 并给出新字节。涂色不合时照原版回导入的错误码与消息（不回退）。
    /// </summary>
    /// <param name="alwaysWrite">重新导入的输入：涂色没有改动状态时也按会话写法写出暂存模型。</param>
    private static SliceVerdict? Painted(DocumentState owned, string paintPath, byte[] config, string model, out byte[]? painted, bool alwaysWrite = false)
    {
        painted = null;
        DocumentState next;
        try
        {
            int materials = MixedFilamentEdit.MaterialCount(MaterialConfig(config));
            using JsonDocument json = PaintEdit.Read(Path.GetFullPath(paintPath));
            next = PaintEdit.Import(owned, json.RootElement, materials);
        }
        catch (PaintException e)
        {
            return new SliceVerdict(SliceClass.R3, null, [new WorkerReason("input", e.Code, "paintPath", e.Message)], e.Message) { ReplyCode = e.Code };
        }
        catch (MixedFilamentException e)
        {
            return new SliceVerdict(SliceClass.R3, null, [new WorkerReason("input", "InternalError", "paintPath", e.Message)], e.Message) { ReplyCode = "InternalError" };
        }

        if (ReferenceEquals(next, owned) && !alwaysWrite)
        {
            return null;
        }

        if (DocumentSessionHost.WriteStaged(next, model) is { } failed)
        {
            return new SliceVerdict(SliceClass.R3, null, [new WorkerReason("internal", "IoError", "paintPath", failed)], failed) { ReplyCode = "IoError" };
        }

        try
        {
            painted = File.ReadAllBytes(model);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SliceVerdict(SliceClass.R3, null, [new WorkerReason("internal", "IoError", "paintPath", e.Message)], e.Message) { ReplyCode = "IoError" };
        }
    }

    /// <summary>
    /// 重新导入写出的暂存模型去掉工程配置条目（写出器从源包照拷）。原版在内存模型上切、不走命令行读工程时的换床平移；
    /// 去掉后管线按只含几何的会话文件处理（不比床），完整配置仍由 --config 给出。按物体编号的条目（高度范围、brim 耳朵等）保留。
    /// </summary>
    private static SliceVerdict? WithoutProjectSettings(string model, out byte[]? bytes)
    {
        bytes = null;
        try
        {
            DropProjectSettings(model);
            bytes = File.ReadAllBytes(model);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new SliceVerdict(SliceClass.R3, null, [new WorkerReason("internal", "IoError", "paintPath", e.Message)], e.Message) { ReplyCode = "IoError" };
        }
    }

    /// <summary>
    /// 去掉会话写出的暂存模型里的工程配置条目（<c>Metadata/project_settings.config</c>，写出器从源包照拷）：模型模式的会话文件只作几何，
    /// 完整配置由 <c>--config</c> 给出，管线不比床（不做命令行读工程时的换床平移）。切片（上面重新导入的一支）与切片前检查共用。
    /// </summary>
    internal static void DropProjectSettings(string model)
    {
        using var zip = System.IO.Compression.ZipFile.Open(model, System.IO.Compression.ZipArchiveMode.Update);
        foreach (System.IO.Compression.ZipArchiveEntry e in zip.Entries.ToArray())
        {
            if (string.Equals(e.FullName, "Metadata/project_settings.config", StringComparison.OrdinalIgnoreCase))
            {
                e.Delete();
            }
        }
    }

    private static SessionConfig RequestConfig(byte[] config)
    {
        var raw = new List<KeyValuePair<string, string>>();
        using JsonDocument doc = JsonDocument.Parse(config);
        foreach (JsonProperty p in doc.RootElement.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.String)
            {
                raw.Add(new(p.Name, p.Value.GetString()!));
            }
        }

        return SessionConfig.FromFileConfig(raw, [], out _);
    }

    /// <summary>本单配置中决定材料数的键（耗材槽与混色定义），叠到缺省配置上。</summary>
    private static SessionConfig MaterialConfig(byte[] config)
    {
        var raw = new List<KeyValuePair<string, string>>();
        using JsonDocument doc = JsonDocument.Parse(config);
        foreach (string key in (ReadOnlySpan<string>)["filament_map", "filament_settings_id", "filament_colour", "mixed_filament_definitions", "u1tco_auto_generate_gradients"])
        {
            if (doc.RootElement.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String)
            {
                raw.Add(new(key, v.GetString()!));
            }
        }

        return SessionConfig.FromFileConfig(raw, [], out _);
    }

    private static SliceVerdict Fallback(string code, string value, string message) =>
        new(SliceClass.R1, null, [new WorkerReason("dynamic", code, value, message)]);

    /// <summary>
    /// R0 提交：暂存产品逐个改名进入请求给出的路径；中途失败时撤回已移入的文件并核实不在，
    /// 成功撤回返回 false（调用方再回退），撤回不成功抛出（调用方以错误应答结束，不回退）。
    /// </summary>
    public static bool Commit(SliceVerdict verdict, string outputPath, string? previewPath) => Commit(verdict, outputPath, previewPath, out _);

    /// <summary>同上；<paramref name="collisionPath"/> 为本次提交的机头碰撞报告位置（应答的 <c>collisionPath</c>），没有提交报告时 null。</summary>
    public static bool Commit(SliceVerdict verdict, string outputPath, string? previewPath, out string? collisionPath)
    {
        collisionPath = null;
        // 目标先整体核对（非空、可解析为完整路径、预览产品在），不成立则一个文件也不移，直接回退。
        if (!IsUsablePath(outputPath) || (previewPath is not null && (!IsUsablePath(previewPath) || verdict.Preview is null)))
        {
            return false;
        }

        var moved = new List<string>(3);
        try
        {
            File.Move(verdict.Gcode!, outputPath, overwrite: false);
            moved.Add(outputPath);
            if (previewPath is not null)
            {
                File.Move(verdict.Preview!, previewPath, overwrite: false);
                moved.Add(previewPath);
            }

            if (verdict.Collision is not null && TryCommitReport(verdict.Collision, CollisionPath(outputPath)) is { } committed)
            {
                moved.Add(committed);
                collisionPath = committed;
            }

            return true;
        }
#pragma warning disable CA1031 // 任何移入失败都走撤回：撤回成功则回退，撤回不成功则以错误应答结束。
        catch (Exception e)
#pragma warning restore CA1031
        {
            foreach (string path in moved)
            {
                try
                {
                    File.Delete(path);
                }
#pragma warning disable CA1031
                catch (Exception)
#pragma warning restore CA1031
                {
                }

                if (File.Exists(path))
                {
                    throw new CommitRollbackException("commit rollback left " + path, e);
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 提交后机头碰撞报告的位置（应答的 <c>collisionPath</c>）：<c>&lt;outputPath&gt;.tco_collision.json</c>，与 G-code 同目录。
    /// 扩展名不是 <c>.gcode</c>，打印机不会把它列为可打印文件。
    /// </summary>
    public static string CollisionPath(string outputPath) => outputPath + "." + OutputStaging.TcoCollision;

    /// <summary>
    /// 碰撞报告照 G-code 与预览的写法提交、不覆盖：目标已有文件（不知是谁的，可能是用户文件或刚移入的预览）时不动它、不写报告，返回 null，
    /// 应答写 <c>collisionPath</c> = null。不像 G-code 那样整单撤回：报告是附属品，拦打印照常由 <c>warnings</c> 中的碰撞警告决定。
    /// 应用的输出路径来自 <c>reserve-slice-output</c>，每单一个新目录（原版与本库独立运行同此），实际不会遇到已有文件。
    /// </summary>
    private static string? TryCommitReport(string staged, string target)
    {
        if (File.Exists(target) || Directory.Exists(target))
        {
            return null;
        }

        try
        {
            File.Move(staged, target, overwrite: false);
            return target;
        }
        catch (IOException) when (File.Exists(target) || Directory.Exists(target))
        {
            return null; // 检查与移入之间别人建了它：同样不动
        }
    }

    private static bool IsUsablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return Path.IsPathFullyQualified(path) && Path.GetFileName(Path.GetFullPath(path)).Length > 0;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// R0 应答的 data：工程类字段与 identity 对普通 slice 为 null；preview 内的字段名待样本核实。
    /// preview 取 .orcapreview 的 64 字节摘要（文件头 16 字节之后）。
    /// </summary>
    /// <param name="binding">工程切片（<c>project-slice</c>）的绑定字段写出器：写 <c>authorityId</c>、<c>identity</c>、<c>nativeRevision</c>、<c>plateEntityId</c>；
    /// null 时四项照普通 slice 写 null。</param>
    /// <param name="tcoCalibration">见 <see cref="SliceVerdict.TcoCalibration"/>：有时在 <c>tcoJob</c> 之后写 <c>tcoCalibration</c>，没有时不写此键。</param>
    /// <param name="tcoJob">写 <c>tcoJob</c> 键与值（留存作业）；null 时照旧写 null。</param>
    /// <param name="collisionPath">已提交的机头碰撞报告（<see cref="CollisionPath"/>）；在 <c>towerRelocation</c> 之后写 <c>collisionPath</c>，没有时写 null。</param>
    public static void WriteResult(Utf8JsonWriter w, WorkerRequest request, string outputPath, string? previewPath, string? extras = null, Action<Utf8JsonWriter>? binding = null, string? tcoCalibration = null,
        Action<Utf8JsonWriter>? tcoJob = null, string? collisionPath = null)
    {
        w.WriteStartObject();
        w.WriteString("outputPath", outputPath);
        w.WritePropertyName("sceneRevision");
        if (request.HasPayload("sceneRevision", out JsonElement revision))
        {
            revision.WriteTo(w);
        }
        else
        {
            w.WriteNullValue();
        }

        if (previewPath is null)
        {
            w.WriteNull("previewPath");
        }
        else
        {
            w.WriteString("previewPath", previewPath);
        }

        if (binding is not null)
        {
            binding(w);
        }
        else
        {
            w.WriteNull("authorityId");
            w.WriteNull("identity");
            w.WriteNull("nativeRevision");
            w.WriteNumber("plateEntityId", 0);
        }
        w.WritePropertyName("preview");
        if (previewPath is not null && ReadSummary(previewPath) is { } s)
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", BinaryPrimitives.ReadUInt32LittleEndian(s));
            w.WriteNumber("generation", BinaryPrimitives.ReadUInt64LittleEndian(s.AsSpan(8)));
            w.WriteNumber("moveCount", BinaryPrimitives.ReadUInt64LittleEndian(s.AsSpan(16)));
            w.WriteNumber("layerCount", BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(24)));
            w.WriteNumber("filamentCount", BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(28)));
            w.WriteNumber("normalTimeSeconds", BinaryPrimitives.ReadSingleLittleEndian(s.AsSpan(32)));
            w.WriteNumber("stealthTimeSeconds", BinaryPrimitives.ReadSingleLittleEndian(s.AsSpan(36)));
            w.WriteEndObject();
        }
        else
        {
            w.WriteNullValue();
        }

        if (tcoJob is null)
        {
            w.WriteNull("tcoJob");
        }
        else
        {
            tcoJob(w);
        }

        if (tcoCalibration is not null)
        {
            w.WritePropertyName("tcoCalibration");
            w.WriteRawValue(tcoCalibration);
        }

        if (extras is not null)
        {
            using JsonDocument doc = JsonDocument.Parse(extras);
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
            {
                p.WriteTo(w);
            }
        }
        else
        {
            w.WriteNull("conflict");
            w.WriteStartArray("customGcodes");
            w.WriteEndArray();
            w.WriteStartArray("warnings");
            w.WriteEndArray();
            w.WriteNull("towerRelocation");
            w.WriteNull("shrinkage");
            w.WriteNull("dimensionCalibration");
            w.WriteNull("outputName");
            w.WriteNull("outputNamePattern");
        }

        if (collisionPath is null)
        {
            w.WriteNull("collisionPath");
        }
        else
        {
            w.WriteString("collisionPath", collisionPath);
        }

        // 出件方：只在我方 R0 应答里写；转原版的应答原样回传、不加此字段。identity 为 null。
        // 版本与提交取自程序集信息版本"版本+提交"。commit 只写完整的 40 位小写十六进制提交号；后缀缺失或不是这种形式时整个字段省略
        // （不写 null、不写短号），应用据此拦截。
        string full = SlicerNet.Core.EngineInfo.Version;
        int plus = full.IndexOf('+', StringComparison.Ordinal);
        w.WriteStartObject("producer");
        w.WriteString("engine", SlicerNet.Core.EngineInfo.Name);
        w.WriteString("version", plus >= 0 ? full[..plus] : full);
        if (plus >= 0 && IsFullCommit(full.AsSpan(plus + 1)))
        {
            w.WriteString("commit", full[(plus + 1)..]);
        }

        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>
    /// <c>tcoCalibration</c>（本库扩展）：交引擎的标定表原文 <c>calibrationJson</c>、其 SHA-256 <c>calibrationSha256</c> 与各绑定耗材的指纹
    /// <c>fingerprints</c>（<c>{filament, sha256}</c>，耗材号升序），字段同原版 <c>tcoJob</c> 的同名三项。
    /// </summary>
    private static string TcoCalibrationJson(WorkerTcoSplit.Composed c)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("calibrationSha256", c.Sha256);
            w.WriteString("calibrationJson", c.Json);
            w.WriteStartArray("fingerprints");
            foreach ((int filament, string sha) in c.Fingerprints)
            {
                w.WriteStartObject();
                w.WriteNumber("filament", filament);
                w.WriteString("sha256", sha);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>完整提交号：恰为 40 个小写十六进制字符。</summary>
    private static bool IsFullCommit(ReadOnlySpan<char> s)
    {
        if (s.Length != 40)
        {
            return false;
        }

        foreach (char c in s)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static byte[]? ReadSummary(string path)
    {
        const int SummaryOffset = 16;
        const int SummarySize = 64;
        try
        {
            using FileStream fs = File.OpenRead(path);
            byte[] s = new byte[SummarySize];
            fs.Seek(SummaryOffset, SeekOrigin.Begin);
            fs.ReadExactly(s);
            return s;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal sealed class CommitRollbackException(string message, Exception inner) : IOException(message, inner);
