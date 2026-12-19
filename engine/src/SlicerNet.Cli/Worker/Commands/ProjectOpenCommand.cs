using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-open</c>：建一个新的工程权威，旧权威与模型模式会话都不动。受理前的判定次序照应用 Worker：Busy → 载荷 → 释放留存作业 → 引擎（预设库）→ 加载进度 → 名额；然后回 accepted，后台载入，可取消。
/// 受理后：8 GiB 上限 → 副本 SHA-256 核对 → 载入（<see cref="ProjectLoad"/>）→ 读入字节的哈希核对 → 摘要、导入报告与活动盘场景检查 → 4 Mi 帧上限 → 名额复查并登记。发布前到达的取消回
/// Cancelled（无 message，同原版），发布后到达的取消忽略。
/// </summary>
internal sealed class ProjectOpenCommand : IWorkerCommand
{
    private const string InvalidOpen = "Invalid project pipeline identity, digest, revision or input path.";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-open", "opens a 3MF project into a new SliceCore authority (accepted, cancellable)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectOpenCommand());

    /// <summary>请求 payload（原版 <c>ProjectWorkerOpenInput</c>）。</summary>
    private sealed record OpenInput(ProjectIdentity Identity, string InputPath, bool ProcessFollowsNozzle, bool NozzleFilamentEnabled, long? PublishedSceneRevision,
        bool RequireLoadProgress, string? DisplayName, bool AutoGenerateGradients, string? SourceFile, string? UserPresetDirectory,
        IReadOnlyDictionary<string, string>? SwitchDefaults = null);

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context))
        {
            return true;
        }

        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.WorkerOpenInput))
        {
            return true;
        }

        OpenInput? input = Parse(request, out string? typeError);
        if (typeError is not null)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError));
            return true;
        }

        if (input is null)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", InvalidOpen);
            return true;
        }

        // 释放留存作业在载荷检查之后（与 import 相反）。
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            ProjectCommandSupport.Reply(request, context, "Busy", "Retained TCO job release failed (project-open): " + released);
            return true;
        }

        // 原版 EnsureProjectEngine（Context 起不来回其码）；本库载入工程要预设库（--resources）。
        PresetLibrary? library = PresetCommandSupport.Library(context);
        if (library is null)
        {
            ProjectCommandSupport.Reply(request, context, "ConfigurationInvalid", PresetCommandSupport.NoResources);
            return true;
        }

        // 不声明 projectLoadProgress：要进度时照原版回 Unsupported。
        if (input.RequireLoadProgress)
        {
            ProjectCommandSupport.Reply(request, context, "Unsupported", "Engine does not support project loader callbacks.");
            return true;
        }

        if (ProjectAuthorities.Full)
        {
            ProjectCommandSupport.Reply(request, context, "Unsupported", "Authority registry is full.");
            return true;
        }

        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginEdit())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        DocumentSessionHost.Track(Task.Run(() => Run(request, context, input, library, cts.Token)));
        return true;
    }

    /// <summary>读载荷（照原版 ProjectWorkerProtocol.ValidateOpen）：类型不对时 <paramref name="typeError"/> 为字段名；校验不过返回 null（调用方回 <see
    /// cref="InvalidOpen"/>）。</summary>
    private static OpenInput? Parse(WorkerRequest request, out string? typeError)
    {
        typeError = null;
        JsonElement payload = request.Payload;
        JsonElement? identity = ProjectCommandSupport.Find(payload, "identity");
        if (identity is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) })
        {
            typeError = "identity";
            return null;
        }

        Guid session = Guid.Empty, requestId = Guid.Empty;
        long sceneRevision = 0;
        string? digest = null;
        if (identity is { ValueKind: JsonValueKind.Object } id
            && (!ProjectCommandSupport.TryGuid(id, "sessionId", out session, out typeError)
                || !ProjectCommandSupport.TryGuid(id, "requestId", out requestId, out typeError)
                || !ProjectCommandSupport.TryInt64(id, "sceneRevision", 0, nullable: false, out sceneRevision, out _, out typeError)
                || !ProjectCommandSupport.TryString(id, "sourceSha256", out digest, out typeError)))
        {
            return null;
        }

        if (!ProjectCommandSupport.TryString(payload, "inputPath", out string? inputPath, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "processFollowsNozzle", true, out bool follows, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "nozzleFilamentEnabled", true, out bool nozzleFilament, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "publishedSceneRevision", 0, nullable: true, out long published, out bool hasPublished, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "requireLoadProgress", false, out bool progress, out typeError)
            || !ProjectCommandSupport.TryString(payload, "displayName", out string? displayName, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "autoGenerateGradients", false, out bool autoGenerate, out typeError)
            || !ProjectCommandSupport.TryString(payload, "sourceFile", out string? sourceText, out typeError)
            || !ProjectCommandSupport.TryString(payload, "userPresetDirectory", out string? userPresetDirectory, out typeError))
        {
            return null;
        }

        // sourceFile：用户文件的真实路径（可缺省），只写进来源记录。
        string? sourceFile = null;
        if (sourceText is not null && !SourceFileField.TryNormalize(sourceText, out sourceFile))
        {
            return null;
        }

        Guid frame = Guid.TryParse(request.RequestId, out Guid f) ? f : Guid.Empty;
        if (identity is not { ValueKind: JsonValueKind.Object } || session == Guid.Empty || requestId != frame || sceneRevision < 0
            || (hasPublished && published < 0) || !ProjectCommandSupport.ValidPath(inputPath) || !ValidDigest(digest)
            || (displayName is not null && (!ProjectCommandSupport.ValidPath(displayName) || displayName != Path.GetFileName(displayName)))
            || (userPresetDirectory is not null && !Path.IsPathFullyQualified(userPresetDirectory)))
        {
            return null;
        }

        // switchDefaults（我方扩展，可缺省）：U1-TCO 开关的本机默认，对象的值须全是字符串、键须是 13 个开关之一。
        Dictionary<string, string>? switchDefaults = null;
        if (request.Payload.TryGetProperty("switchDefaults", out JsonElement sd) && sd.ValueKind != JsonValueKind.Null)
        {
            string? bad = null;
            if (sd.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            switchDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty prop in sd.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                switchDefaults[prop.Name] = prop.Value.GetString()!;
            }

            if (!SelectPresetsCommand.SwitchDefaultsValid(switchDefaults, ref bad))
            {
                return null;
            }
        }

        return new OpenInput(new ProjectIdentity(session, requestId, sceneRevision, digest!), inputPath!, follows, nozzleFilament, hasPublished ? published : null, progress, displayName,
            autoGenerate, sourceFile, userPresetDirectory, switchDefaults);
    }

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

    private static void Run(WorkerRequest request, WorkerCommandContext context, OpenInput input, PresetLibrary library, CancellationToken cancel)
    {
        string frame;
        try
        {
            frame = Open(request, input, library, cancel);
        }
        catch (OperationCanceledException)
        {
            frame = WorkerFrames.Response(request.RequestId, "result", "Cancelled");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 托管 IO 异常回 IoError、异常文本。
            frame = WorkerFrames.Response(request.RequestId, "result", "IoError", e.Message);
        }
#pragma warning disable CA1031 // 后台载入的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            frame = WorkerFrames.Response(request.RequestId, "result", SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, SlicerNet.Core.Messages.MessageTable.Format("E-WRK-PRJ-INTERNAL")));
        }
        finally
        {
            DocumentSessionHost.EndOperation(request.Key);
            DocumentSessionHost.Session.EndOperation();
        }

        // 先释放忙碌槽、再发结果帧（同 import）。
        context.Reply(frame);
    }

    /// <summary>受理后的载入；返回终态帧。取消时抛 <see cref="OperationCanceledException"/>。</summary>
    private static string Open(WorkerRequest request, OpenInput input, PresetLibrary library, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(input.InputPath);
        // 读锁（FileShare.Read）一直持到载入结束：载入（含按盘重组预设的再次读取）期间副本不能被改写。
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        if (source.Length > 8L << 30)
        {
            return Fail(request, "Unsupported", "Project input exceeds file budget.");
        }

        string hash = Convert.ToHexStringLower(SHA256.HashData(source));

        if (!string.Equals(hash, input.Identity.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(request, "InvalidArgument", "Owned project source digest does not match pipeline identity.");
        }

        cancel.ThrowIfCancellationRequested();
        // 应用自有副本：源文件复制到 <profile>/projects/<uuid>/source.3mf，会话只读副本；登记失败时随即删去，登记后由权威登记表在最后一个引用释放时删去。显示名取载荷 displayName，空时取源文件名。
        // autoGenerateGradients：宿主开关（可缺省，缺省关），工程按打开时的取值固定。userPresetDirectory：槽的原名是本机用户耗材预设时认作它；null 时只认系统预设。
        ProjectLoadOutcome loaded = ProjectLoad.Run(path, input.ProcessFollowsNozzle, input.NozzleFilamentEnabled, library, cancel, ProjectLoad.FreshOwnedRoot(),
            string.IsNullOrEmpty(input.DisplayName) ? null : input.DisplayName, input.AutoGenerateGradients, input.SourceFile,
            input.UserPresetDirectory is { } users ? ProjectUserFilaments.FromDirectory(users) : null, input.SwitchDefaults);
        if (!loaded.Succeeded)
        {
            return Fail(request, loaded.ErrorCode, loaded.Message);
        }

        // 官方打开前的"自定义预设"检查（照 Snapmaker Orca 2.4.1 Plater.cpp、PresetBundle.cpp）：工程里不是系统预设的打印机、耗材预设名，随结果帧回应用，由应用照官方提示。
        IReadOnlyList<string> customized = ProjectCustomizedPresets.Find(path, library);
        bool registered = false;
        try
        {
            string frame = Publish(request, input, path, hash, loaded, customized, cancel, out registered);
            return frame;
        }
        finally
        {
            if (!registered)
            {
                ProjectLoad.DeleteOwned(loaded.Facts!.OwnedRoot);
            }
        }
    }

    /// <summary>载入成功后的提交、摘要与登记；<paramref name="registered"/> 为权威已登记（自有副本归登记表）。</summary>
    private static string Publish(WorkerRequest request, OpenInput input, string path, string hash, ProjectLoadOutcome loaded, IReadOnlyList<string> customized,
        CancellationToken cancel, out bool registered)
    {
        registered = false;
        cancel.ThrowIfCancellationRequested();
        var session = new DocumentSession(DocumentMode.Project) { EditStarting = DocumentSessionHost.CancelPreSliceChecks };
        if (!session.TryCommit(0, loaded.State!, out DocumentState state))
        {
            return Fail(request, "InternalError", SlicerNet.Core.Messages.MessageTable.Format("E-WRK-PRJ-INTERNAL"));
        }

        ProjectFacts facts = loaded.Facts!;

        // 载入读到的字节与读锁下核对过的副本不同。
        if (!string.Equals(facts.SourceArchiveSha256, hash, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(request, "InvalidArgument", "Native archive differs from the read-locked source.");
        }

        ulong active = state.Plates.IsEmpty ? 0 : state.Plates[0].EntityId;
        byte[] summary = ProjectSummary.Write(state, facts, active, 0);
        string? report = state.ImportReportJson;
        long published = input.PublishedSceneRevision ?? input.Identity.SceneRevision;

        // 活动盘的场景检查（取不到为 null，不让 open 失败）。
        DocumentState? derived = ProjectLoad.Derive(state, facts, active, out string code, out _, out ProjectPlatePlan? plan);
        SceneCheckResult? check = null;
        if (derived is not null && code == SessionOutcome.Success)
        {
            SceneCheckResult r = SceneValidation.Run(ProjectLoad.ValidationView(derived, plan!));
            check = r.ErrorCode == SessionOutcome.Success ? r : null;
        }

        cancel.ThrowIfCancellationRequested();

        // 结果帧超过 4 Mi 字符时回 Unsupported；先用空 ID 量出帧长（GUID 定长）。
        string Frame(Guid authorityId) => WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authorityId, input.Identity, published, state.Revision);
            w.WritePropertyName("summary");
            w.WriteRawValue(summary, skipInputValidation: true);
            w.WritePropertyName("importReport");
            if (report is null)
            {
                w.WriteNullValue();
            }
            else
            {
                w.WriteRawValue(report);
            }

            w.WritePropertyName("sceneValidation");
            if (check is null)
            {
                w.WriteNullValue();
            }
            else
            {
                SceneValidation.Write(w, check);
            }

            // 不是系统预设的打印机、耗材预设名（空表 = 官方不弹"Customized Preset"框）。
            w.WriteStartArray("customizedPresets");
            foreach (string name in customized)
            {
                w.WriteStringValue(name);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
        if (Frame(Guid.Empty).Length > PresetCommandSupport.FrameBudget)
        {
            return Fail(request, "Unsupported", "Project JSON exceeds control frame budget.");
        }

        ProjectAuthority? authority = null;
        bool full = false;
        bool? publishResult = DocumentSessionHost.TryPublish(request.Key, () =>
        {
            authority = ProjectAuthorities.TryAdd(input.Identity, published, session, facts, path, out full);
            return authority is not null;
        });
        registered = authority is not null;
        if (publishResult is null)
        {
            throw new OperationCanceledException(cancel);
        }

        return full || authority is null ? Fail(request, "Unsupported", "Authority registry is full.") : Frame(authority.Id);
    }

    private static string Fail(WorkerRequest request, string code, string? message) => WorkerFrames.Response(request.RequestId, "result", code, message);
}
