using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Validation;
using SlicerNet.Core.Validation.Data;
using SlicerNet.Core.Validation.Rules;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>sdk-tco-file-validate</c>：上传门对一份已切好的 G-code 的文件校验。照应用
/// Worker〔WorkerHost.SdkFileValidation.cs；SdkTcoFileValidationModule.cs〕：Busy（受理前，message 为 null）→ 十个绑定字段 → accepted → 模块身份（本库可执行文件的
/// SHA-256）→ 文件字节（长度与 SHA-256）→ 标定表字节 →
/// 校验（本库 U1 校验器 full 模式，标定表只收紧，同 CLI <c>validate</c>）→ 应答 <c>{binding, nativeStatus, module, finalGcodeSha256, finalGcodeLength,
/// calibrationSha256, report}</c>。有原版时转发；只在独立运行时自处理。上传门：校验器不比原版宽，任何不确定都不回 Success。
/// </summary>
internal sealed class SdkTcoFileValidateCommand : IWorkerCommand
{
    private const string Command = "sdk-tco-file-validate";

    /// <summary>受理前的绑定不全（原版逐字）。</summary>
    private const string Incomplete = "Incomplete SDK file-validation binding.";

    /// <summary>原版标定表字节上限（SdkTcoFileValidationModule MaximumCalibrationBytes）。</summary>
    private const int MaximumCalibrationBytes = 256 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public WorkerCommandCapability Capability { get; } =
        new(Command, CommandHandling.Forwarded, "forwarded to the reference worker",
            (CommandHandling.Self, "U1 file validation of an owned G-code by the SliceCore validator (S-VAL-001; accepted, cancellable)"));

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new SdkTcoFileValidateCommand());

    /// <summary>请求 payload（原版 <c>SdkTcoFileValidationInput</c>）。</summary>
    private sealed record Input(Guid WorkerGeneration, Guid SessionId, Guid SourceSliceJobId, long SceneRevision, string? OwnedGcodePath, string? GcodeSha256,
        long FinalGcodeLength, string? ExpectedBridgeSha256, string? CalibrationJson, string? CalibrationSha256);

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        // Busy 在一切之前：切片作业或会话长操作在用。
        if (context.SliceJobActive?.Invoke() == true || !DocumentSessionHost.Session.TryBeginOperation())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return true;
        }

        Input? input = Parse(request.Payload, out string? typeError);
        if (typeError is not null || input is null || !Complete(input, context.Generation))
        {
            DocumentSessionHost.Session.EndOperation();
            ProjectCommandSupport.Reply(request, context, "InvalidArgument",
                typeError is not null ? MessageTable.Format("E-TCO-FILE-VALIDATE.payload", ("field", typeError)) : Incomplete);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        DocumentSessionHost.Track(Task.Run(() => Run(request, context, input, cts.Token)));
        return true;
    }

    private static Input? Parse(JsonElement payload, out string? typeError)
    {
        typeError = null;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!ProjectCommandSupport.TryGuid(payload, "workerGeneration", out Guid generation, out typeError)
            || !ProjectCommandSupport.TryGuid(payload, "sessionId", out Guid session, out typeError)
            || !ProjectCommandSupport.TryGuid(payload, "sourceSliceJobId", out Guid job, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "sceneRevision", 0, false, out long scene, out _, out typeError)
            || !TryText(payload, "ownedGcodePath", out string? path, ref typeError)
            || !TryText(payload, "gcodeSha256", out string? sha, ref typeError)
            || !ProjectCommandSupport.TryInt64(payload, "finalGcodeLength", 0, false, out long length, out _, out typeError)
            || !TryText(payload, "expectedBridgeSha256", out string? bridge, ref typeError)
            || !TryText(payload, "calibrationJson", out string? calibration, ref typeError)
            || !TryText(payload, "calibrationSha256", out string? calibrationSha, ref typeError))
        {
            return null;
        }

        return new Input(generation, session, job, scene, path, sha, length, bridge, calibration, calibrationSha);
    }

    /// <summary>字符串字段：缺省或 null 为 null；不是字符串或含孤立代理项时为类型错误。</summary>
    private static bool TryText(JsonElement payload, string name, out string? value, ref string? typeError)
    {
        value = null;
        if (ProjectCommandSupport.Find(payload, name) is not { } e || e.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        value = WorkerFrames.TryString(e);
        if (value is null)
        {
            typeError = name;
            return false;
        }

        return true;
    }

    /// <summary>受理前的绑定检查。</summary>
    private static bool Complete(Input v, Guid generation) =>
        v.WorkerGeneration == generation && v.SessionId != Guid.Empty && v.SourceSliceJobId != Guid.Empty && v.SceneRevision >= 0 && v.FinalGcodeLength > 0
        && ProjectCommandSupport.ValidPath(v.OwnedGcodePath) && Path.IsPathFullyQualified(v.OwnedGcodePath!)
        && ValidDigest(v.GcodeSha256) && ValidDigest(v.ExpectedBridgeSha256)
        && (v.CalibrationJson is null ? v.CalibrationSha256 is null : ValidDigest(v.CalibrationSha256));

    /// <summary>原版 <c>ProjectWorkerProtocol.ValidDigest</c>：64 个十六进制字符（大小写都收；比对时按原文比，大写不会对上）。</summary>
    private static bool ValidDigest(string? value)
    {
        if (value is not { Length: 64 })
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static void Run(WorkerRequest request, WorkerCommandContext context, Input input, CancellationToken cancel)
    {
        string frame;
        try
        {
            frame = Validate(request, context, input, cancel);
        }
        catch (OperationCanceledException)
        {
            frame = Result(request, "Cancelled", null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 原版同：IoError，消息为 .NET 文本。
            frame = Result(request, "IoError", e.Message);
        }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）；上传门不放行
        catch (Exception e)
#pragma warning restore CA1031
        {
            frame = Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, MessageTable.Format("E-TCO-FILE-VALIDATE.internal")));
        }
        finally
        {
            DocumentSessionHost.EndOperation(request.Key);
            DocumentSessionHost.Session.EndOperation();
        }

        context.Reply(frame);
    }

    /// <summary>受理后的处理（照 WorkerHost.SdkFileValidation.cs、SdkTcoFileValidationModule.cs）；返回终态帧。</summary>
    private static string Validate(WorkerRequest request, WorkerCommandContext context, Input v, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();

        // 1. 模块身份：独立运行时应用以本库可执行文件的 SHA-256 代替桥摘要，此处对上。
        string? modulePath = Environment.ProcessPath;
        string? moduleSha = modulePath is not null && Path.IsPathFullyQualified(modulePath) ? Sha256OfFile(modulePath) : null;
        if (moduleSha is null || !string.Equals(moduleSha, v.ExpectedBridgeSha256, StringComparison.Ordinal))
        {
            return Result(request, "ProtocolMismatch", "Current bridge identity differs.");
        }

        // 2. 文件字节：读一次进内存，校验的就是核对过的这份字节（原版另拷一份再校验）。
        byte[]? gcode = ReadOwned(v.OwnedGcodePath!, v.FinalGcodeLength, out string? budget);
        if (budget is not null)
        {
            return Result(request, "Unsupported", budget);
        }

        string gcodeSha = Convert.ToHexStringLower(SHA256.HashData(gcode!));
        if (gcode!.LongLength != v.FinalGcodeLength || !string.Equals(gcodeSha, v.GcodeSha256, StringComparison.Ordinal))
        {
            return Result(request, "ProtocolMismatch", "Current owned file bytes differ.");
        }

        // 3. 标定表字节。
        byte[]? calibration = null;
        string? calibrationSha = null;
        if (v.CalibrationJson is { } text)
        {
            try
            {
                calibration = StrictUtf8.GetBytes(text);
            }
            catch (EncoderFallbackException)
            {
                return Result(request, "ProtocolMismatch", "Calibration bytes differ.");
            }

            calibrationSha = Convert.ToHexStringLower(SHA256.HashData(calibration));
            if (!string.Equals(calibrationSha, v.CalibrationSha256, StringComparison.Ordinal))
            {
                return Result(request, "ProtocolMismatch", "Calibration bytes differ.");
            }

            if (calibration.Length > MaximumCalibrationBytes || Array.IndexOf(calibration, (byte)0) >= 0)
            {
                return Result(request, "InvalidArgument", "Calibration byte budget/NUL.");
            }
        }

        cancel.ThrowIfCancellationRequested();

        // 4. 校验：内置 U1 规则数据，标定表作覆盖层只收紧（同 CLI validate --machine-calibration）；full 模式。
        ValRulesData rules = ValRulesData.LoadEmbedded();
        if (calibration is not null && !ValidatorCalibration.TryApply(calibration, rules, out rules, out _, out string? calibrationError))
        {
            // 原版 TCO_E_SCHEMA → ConfigurationInvalid。
            return Result(request, "ConfigurationInvalid", StatusText(4, calibrationError ?? string.Empty));
        }

        ValidationReport report;
        try
        {
            using var g = new MemoryStream(gcode, writable: false);
            report = U1Validator.Validate(g, ValidationMode.Full, rules);
        }
        catch (ValidationInputException e)
        {
            // 原版 TCO_E_ARG（文件不是本切片器写的等）→ InvalidArgument。
            return Result(request, "InvalidArgument", StatusText(1, e.Message));
        }

        cancel.ThrowIfCancellationRequested();

        string commit = EngineCommit();
        Guid generation = context.Generation;
        string frame = WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("binding");
            w.WriteString("workerGeneration", v.WorkerGeneration.ToString("D"));
            w.WriteString("sessionId", v.SessionId.ToString("D"));
            w.WriteString("sourceSliceJobId", v.SourceSliceJobId.ToString("D"));
            w.WriteNumber("sceneRevision", v.SceneRevision);
            w.WriteString("ownedGcodePath", v.OwnedGcodePath);
            w.WriteString("gcodeSha256", v.GcodeSha256);
            w.WriteNumber("finalGcodeLength", v.FinalGcodeLength);
            w.WriteString("expectedBridgeSha256", v.ExpectedBridgeSha256);
            WriteNullable(w, "calibrationJson", v.CalibrationJson);
            WriteNullable(w, "calibrationSha256", v.CalibrationSha256);
            w.WriteEndObject();
            w.WriteNumber("nativeStatus", 0);
            w.WriteStartObject("module");
            w.WriteString("coreManifestSha256", moduleSha);
            w.WriteString("bridgeSha256", moduleSha);
            w.WriteNumber("abiVersion", 1);
            w.WriteString("actualModulePath", modulePath);
            w.WriteString("moduleGeneration", generation.ToString("D"));
            w.WriteString("coreCommit", commit);
            w.WriteEndObject();
            w.WriteString("finalGcodeSha256", gcodeSha);
            w.WriteNumber("finalGcodeLength", gcode.LongLength);
            WriteNullable(w, "calibrationSha256", calibrationSha);
            w.WritePropertyName("report");
            ValidationReportWriter.WriteSplit(report, w);
            w.WriteEndObject();
        });
        if (frame.Length > PresetCommandSupport.FrameBudget)
        {
            frame = Result(request, "Unsupported", "Response exceeds control frame budget.");
        }

        // 发布与 cancel 互斥（锁内复查取消后 jobCommitted）。
        if (DocumentSessionHost.TryPublish(request.Key, static () => true) is null)
        {
            throw new OperationCanceledException(cancel);
        }

        return frame;
    }

    /// <summary>原版失败消息的框架（"TCO status {n} during validation sizing. " + last error），原因为本库文本。</summary>
    private static string StatusText(int status, string reason) =>
        MessageTable.Format("E-TCO-FILE-VALIDATE.status", ("status", status.ToString(CultureInfo.InvariantCulture)), ("reason", reason));

    /// <summary>
    /// 读入属主文件；长度与请求不同时照读（由调用方报字节不符）。超过本库内存读法的上限（单个数组）时 <paramref name="budget"/> 为原版的 "File byte budget."
    /// （原版上限 8 GiB；本库更严，只会多拒）。
    /// </summary>
    private static byte[]? ReadOwned(string path, long expected, out string? budget)
    {
        budget = null;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = fs.Length;
        if (length != expected)
        {
            return [];
        }

        if (length > Array.MaxLength)
        {
            budget = "File byte budget.";
            return null;
        }

        byte[] bytes = new byte[length];
        fs.ReadExactly(bytes);
        if (fs.ReadByte() >= 0)
        {
            return [];
        }

        return bytes;
    }

    private static string? Sha256OfFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexStringLower(SHA256.HashData(fs));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>本库构建的 40 位提交号（程序集信息版本 "+" 之后）；没有时为空串（应用按元数据不全拒收）。</summary>
    private static string EngineCommit()
    {
        string full = SlicerNet.Core.EngineInfo.Version;
        int plus = full.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 && full.Length - plus - 1 == 40 ? full[(plus + 1)..] : string.Empty;
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, value);
        }
    }

    private static string Result(WorkerRequest request, string errorCode, string? message) =>
        WorkerFrames.Response(request.RequestId, "result", errorCode, message);
}
