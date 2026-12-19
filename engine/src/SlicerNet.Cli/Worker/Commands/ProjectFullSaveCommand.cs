using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// 工程全量保存（<c>project-full-save-prepare</c> / <c>-compare</c> / <c>-release</c>）：只在独立运行时自处理（有原版时转发）。前段照应用
/// Worker〔WorkerHost.FullSave.cs；FullSaveWorkerContracts.cs〕：
/// Busy → 载荷 → 代次 → 能力（照原版 ValidateCapability，本引擎声明同原版生产身份，恒回 Unsupported）→ 权威当前 → 草稿检查 → 受理。prepare、compare 为长操作（accepted、进度帧
/// <c>full-save</c>、result），release 内联。写出与比较见 <see cref="ProjectFullSave"/>。
/// </summary>
internal static class ProjectFullSaveSupport
{
    private static readonly string[] BindingFields =
    [
        "sessionId", "workerGeneration", "requestId", "authorityId", "nativeRevision", "sceneRevision", "contentKey", "locationGeneration", "sourceSha256",
        "bridgeSha256", "resourcesSha256", "saveSchemaVersion", "comparisonSchemaVersion", "unknownEntryPolicyVersion",
    ];

    private static readonly string[] RenderFields = ["plateId", "nativeRevision", "sceneRevision", "role", "path", "sha256", "width", "height"];

    /// <summary>载荷不合：码与文字（原版 JsonException → InvalidArgument，版本不支持 → Unsupported）。</summary>
    private sealed class Reject : Exception
    {
        public Reject(string code, string? message)
            : base(message) => Code = code;

        public Reject()
        {
            Code = "InvalidArgument";
        }

        public Reject(string message)
            : base(message) => Code = "InvalidArgument";

        public Reject(string message, Exception inner)
            : base(message, inner) => Code = "InvalidArgument";

        public string Code { get; }
    }

    public static WorkerCommandCapability Capability(string command, string note) => ProjectCommandSupport.Capability(command, note);

    /// <summary>prepare 的载荷；失败时已应答、返回 null。</summary>
    public static (FullSaveBinding Binding, string Stage, bool HasRenders)? DecodePrepare(WorkerRequest request, WorkerCommandContext context)
    {
        return Decode(request, context, p =>
        {
            Exact(p, ["binding", "stagingPath"], ["plateRenders", "fullPathSources"]);
            FullSaveBinding b = Binding(p.GetProperty("binding"));
            Guid frame = ProjectCommandSupport.RequestGuid(request);
            Require(frame != Guid.Empty && b.RequestId == frame, "Prepare frame must match binding request.");
            JsonElement s = p.GetProperty("stagingPath");
            string? stage = s.ValueKind switch
            {
                JsonValueKind.String => WorkerFrames.TryString(s),
                JsonValueKind.Null => null,
                _ => throw Type("String", s.ValueKind),
            };
            Require(ProjectCommandSupport.ValidPath(stage) && Path.IsPathFullyQualified(stage!) && Path.GetExtension(stage) == ".3mf", "Absolute .3mf stage required.");
            if (p.TryGetProperty("fullPathSources", out JsonElement full) && full.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Type("Boolean", full.ValueKind);
            }

            bool renders = false;
            if (p.TryGetProperty("plateRenders", out JsonElement list) && list.ValueKind != JsonValueKind.Null)
            {
                if (list.ValueKind != JsonValueKind.Array)
                {
                    throw Type("Array", list.ValueKind);
                }

                int count = 0;
                foreach (JsonElement r in list.EnumerateArray())
                {
                    Require(++count <= 100000, "Render receipt budget exceeded.");
                    Exact(r, RenderFields, null);
                    Require(UInt64(r, "plateId") != 0 && UInt64(r, "nativeRevision") == b.NativeRevision
                        && Int64(r, "sceneRevision") == b.SceneRevision, "Render identity mismatch.");
                    string? role = Text(r, "role");
                    string? path = Text(r, "path");
                    Require(role is "plate" or "plateSmall" or "noLight" or "top" or "pick" && ProjectCommandSupport.ValidPath(path) && Path.IsPathFullyQualified(path!)
                        && Digest(Text(r, "sha256")), "Invalid render path/role/digest.");
                    Require(UInt32(r, "width") is > 0 and <= 8192 && UInt32(r, "height") is > 0 and <= 8192,
                        "Invalid render dimensions.");
                }

                renders = count > 0;
            }

            return (b, stage!, renders);
        });
    }

    /// <summary>compare 的载荷；失败时已应答、返回 null。</summary>
    public static (FullSaveBinding Binding, Guid DraftId, string StageSha256)? DecodeCompare(WorkerRequest request, WorkerCommandContext context)
    {
        return Decode(request, context, p =>
        {
            Exact(p, ["operationRequestId", "binding", "draftId", "stageSha256"], null);
            FullSaveBinding b = Binding(p.GetProperty("binding"));
            Guid frame = ProjectCommandSupport.RequestGuid(request);
            Guid draft = Guid.Empty;
            string? sha = null;
            Require(frame != Guid.Empty && GuidOf(p, "operationRequestId") == frame && (draft = GuidOf(p, "draftId")) != Guid.Empty
                && Digest(sha = Text(p, "stageSha256")), "Compare frame/draft/digest mismatch.");
            return (b, draft, sha!);
        });
    }

    /// <summary>release 的载荷；失败时已应答、返回 null。</summary>
    public static (FullSaveBinding Binding, Guid DraftId)? DecodeRelease(WorkerRequest request, WorkerCommandContext context)
    {
        return Decode(request, context, p =>
        {
            Exact(p, ["operationRequestId", "binding", "draftId"], null);
            FullSaveBinding b = Binding(p.GetProperty("binding"));
            Guid frame = ProjectCommandSupport.RequestGuid(request);
            Guid draft = Guid.Empty;
            Require(frame != Guid.Empty && GuidOf(p, "operationRequestId") == frame && (draft = GuidOf(p, "draftId")) != Guid.Empty,
                "Release frame/draft mismatch.");
            return (b, draft);
        });
    }

    /// <summary>
    /// 本库引擎声明的能力，同原版生产引擎身份（RC2 bridge 身份要求 <c>completeSave</c> 为 false）：不声明 <c>projectFullSave</c>，<c>completeSave</c> 为 false（照原版不开全量保存）。
    /// 全量保存的实现保留未接通：日后开放只改这里的声明。
    /// </summary>
    internal static readonly IReadOnlySet<string> DeclaredCapabilities = new HashSet<string>(StringComparer.Ordinal)
    {
        "modelImport", "effectiveConfig", "sceneMeshCopy", "sliceGcode", "nativePresetComposition", "previewCopy", "projectFullLoad", "allPlateSummary",
        "derivePlateContext", "ownedProjectAssets", "projectNativeSnapshots", "projectSnapshotCandidates", "projectLoadProgress",
    };

    /// <summary>原版身份 <c>components.project.completeSave</c>。</summary>
    internal const bool DeclaredCompleteSave = false;

    /// <summary>
    /// 能力判定（照原版 ValidateCapability）：没声明 <c>projectFullSave</c> 回 Unsupported "Native full-save capability has not been accepted."，
    /// <c>completeSave</c> 为 false 回 "Engine advertises no complete-save support."。失败时已应答、返回 false。
    /// </summary>
    public static bool CapabilityAccepted(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DeclaredCapabilities.Contains("projectFullSave"))
        {
            ProjectCommandSupport.Reply(request, context, "Unsupported", "Native full-save capability has not been accepted.");
            return false;
        }

#pragma warning disable CS0162 // 声明为常量：开放时只改声明
        if (!DeclaredCompleteSave)
        {
            ProjectCommandSupport.Reply(request, context, "Unsupported", "Engine advertises no complete-save support.");
            return false;
        }

        return true;
#pragma warning restore CS0162
    }

    /// <summary>代次：不同时已回 ProtocolMismatch、返回 false。</summary>
    public static bool SameGeneration(WorkerRequest request, WorkerCommandContext context, FullSaveBinding b)
    {
        if (b.WorkerGeneration == context.Generation)
        {
            return true;
        }

        ProjectCommandSupport.Reply(request, context, "ProtocolMismatch", ProjectCommandSupport.GenerationChanged);
        return false;
    }

    /// <summary>prepare / compare 受理后的公共前提（同 project-save）：文档会话、资源。失败时已应答、返回 null。</summary>
    public static PresetLibrary? Prerequisites(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            ProjectCommandSupport.Reply(request, context, "Unsupported", MessageTable.Format("E-WRK-PRJ-SAVE-SESSION"));
            return null;
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            ProjectCommandSupport.Reply(request, context, "ConfigurationInvalid", PresetCommandSupport.NoResources);
            return null;
        }

        return library;
    }

    /// <summary>受理长操作：占用长操作槽（失败回 Busy），回 accepted，在线程池上跑 <paramref name="work"/>（返回结果帧；取消回 <c>Cancelled</c>、message null），释放槽后回帧。</summary>
    public static void Start(WorkerRequest request, WorkerCommandContext context, Func<Action<uint, int, long, long>, CancellationToken, string> work, FullSaveBinding b)
    {
        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginOperation())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        CancellationToken cancel = cts.Token;
        Guid operation = ProjectCommandSupport.RequestGuid(request);
        void Progress(uint phase, int stage, long current, long total)
        {
            cancel.ThrowIfCancellationRequested();
            context.Reply(WorkerFrames.Response(request.RequestId, "progress", "Success", "full-save", w =>
            {
                w.WriteStartObject();
                w.WritePropertyName("binding");
                WriteBinding(w, b);
                w.WriteString("operationRequestId", operation);
                w.WriteNumber("phase", phase);
                w.WriteNumber("nativeStage", stage);
                w.WriteNumber("current", current);
                w.WriteNumber("total", total);
                w.WriteEndObject();
            }));
        }

        DocumentSessionHost.Track(Task.Run(() =>
        {
            string frame;
            try
            {
                frame = work(Progress, cancel);
            }
            catch (OperationCanceledException)
            {
                frame = WorkerFrames.Response(request.RequestId, "result", "Cancelled");
            }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
            catch (Exception e)
#pragma warning restore CA1031
            {
                frame = WorkerFrames.Response(request.RequestId, "result", SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, MessageTable.Format("E-WRK-PRJ-INTERNAL")));
            }
            finally
            {
                DocumentSessionHost.EndOperation(request.Key);
                model.EndOperation();
            }

            context.Reply(frame);
        }));
    }

    /// <summary>绑定对象（14 项，camelCase；GUID 为小写 D 形式）。</summary>
    public static void WriteBinding(Utf8JsonWriter w, FullSaveBinding b)
    {
        w.WriteStartObject();
        w.WriteString("sessionId", b.SessionId);
        w.WriteString("workerGeneration", b.WorkerGeneration);
        w.WriteString("requestId", b.RequestId);
        w.WriteString("authorityId", b.AuthorityId);
        w.WriteNumber("nativeRevision", b.NativeRevision);
        w.WriteNumber("sceneRevision", b.SceneRevision);
        w.WriteString("contentKey", b.ContentKey);
        w.WriteNumber("locationGeneration", b.LocationGeneration);
        w.WriteString("sourceSha256", b.SourceSha256);
        w.WriteString("bridgeSha256", b.BridgeSha256);
        w.WriteString("resourcesSha256", b.ResourcesSha256);
        w.WriteNumber("saveSchemaVersion", b.SaveSchemaVersion);
        w.WriteNumber("comparisonSchemaVersion", b.ComparisonSchemaVersion);
        w.WriteNumber("unknownEntryPolicyVersion", b.UnknownEntryPolicyVersion);
        w.WriteEndObject();
    }

    /// <summary>带 data 的 Success 帧；超过帧预算时 <paramref name="fits"/> 为 false，返回原版的 <paramref name="tooLarge"/>（<c>Unsupported</c>）。</summary>
    public static string Bounded(WorkerRequest request, Action<Utf8JsonWriter> data, string tooLarge, out bool fits)
    {
        string frame = WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, data);
        fits = frame.Length <= PresetCommandSupport.FrameBudget;
        return fits ? frame : WorkerFrames.Response(request.RequestId, "result", "Unsupported", tooLarge);
    }

    // ---- 载荷读法（照原版 System.Text.Json）：类型不对、值收不下照回 .NET 原文 ----

    private static T? Decode<T>(WorkerRequest request, WorkerCommandContext context, Func<JsonElement, T> read)
        where T : struct
    {
        try
        {
            Unique(request.Payload);
            return read(request.Payload);
        }
        catch (Reject e)
        {
            ProjectCommandSupport.Reply(request, context, e.Code, e.Message);
            return null;
        }
    }

    private static FullSaveBinding Binding(JsonElement b)
    {
        Exact(b, BindingFields, null);
        Guid session = NonEmpty(b, "sessionId");
        Guid generation = NonEmpty(b, "workerGeneration");
        Guid requestId = NonEmpty(b, "requestId");
        Guid authority = NonEmpty(b, "authorityId");
        Guid content = NonEmpty(b, "contentKey");
        ulong native = UInt64(b, "nativeRevision");
        long scene = Int64(b, "sceneRevision");
        Require(scene >= 0, "Nonnegative generation required.");
        long location = Int64(b, "locationGeneration");
        Require(location >= 0, "Nonnegative generation required.");
        string? source = Text(b, "sourceSha256");
        Require(Digest(source), "Lowercase SHA256 binding required.");
        string? bridge = Text(b, "bridgeSha256");
        Require(Digest(bridge), "Lowercase SHA256 binding required.");
        string? resources = Text(b, "resourcesSha256");
        Require(Digest(resources), "Lowercase SHA256 binding required.");
        // 三个版本逐个读、逐个判（原版读到第一个不为 1 的即停）。
        int save = Version(b, "saveSchemaVersion");
        int comparison = Version(b, "comparisonSchemaVersion");
        int unknown = Version(b, "unknownEntryPolicyVersion");
        return new FullSaveBinding(session, generation, requestId, authority, native, scene, content, location, source!, bridge!, resources!, save, comparison, unknown);

        static int Version(JsonElement o, string name) =>
            Int32(o, name) == 1 ? 1 : throw new Reject("Unsupported", "Full-save policy version unsupported.");

        static Guid NonEmpty(JsonElement o, string name)
        {
            Guid g = GuidOf(o, name);
            Require(g != Guid.Empty, "Nonempty GUID binding required.");
            return g;
        }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok)
        {
            throw new Reject("InvalidArgument", message);
        }
    }

    // 原版逐个 GetProperty().GetX()：类型不对、值收不下时回 JsonElement 取值的 .NET 原文。
    private static Reject Type(string expected, JsonValueKind actual) => new("InvalidArgument", ProjectCommandSupport.WrongType(expected, actual));

    private static Reject Format() => new("InvalidArgument", ProjectCommandSupport.InvalidFormat);

    private static JsonElement Kind(JsonElement o, string name, JsonValueKind kind, string expected)
    {
        JsonElement e = o.GetProperty(name);
        return e.ValueKind == kind ? e : throw Type(expected, e.ValueKind);
    }

    private static Guid GuidOf(JsonElement o, string name) =>
        Kind(o, name, JsonValueKind.String, "String").TryGetGuid(out Guid g) ? g : throw Format();

    private static ulong UInt64(JsonElement o, string name) =>
        Kind(o, name, JsonValueKind.Number, "Number").TryGetUInt64(out ulong v) ? v : throw Format();

    private static long Int64(JsonElement o, string name) =>
        Kind(o, name, JsonValueKind.Number, "Number").TryGetInt64(out long v) ? v : throw Format();

    private static int Int32(JsonElement o, string name) =>
        Kind(o, name, JsonValueKind.Number, "Number").TryGetInt32(out int v) ? v : throw Format();

    private static uint UInt32(JsonElement o, string name) =>
        Kind(o, name, JsonValueKind.Number, "Number").TryGetUInt32(out uint v) ? v : throw Format();

    private static string? Text(JsonElement o, string name) => o.GetProperty(name) switch
    {
        { ValueKind: JsonValueKind.String } e => WorkerFrames.TryString(e),
        { ValueKind: JsonValueKind.Null } => null,
        { } e => throw Type("String", e.ValueKind),
    };

    private static readonly System.Buffers.SearchValues<char> LowerHex = System.Buffers.SearchValues.Create("0123456789abcdef");

    private static bool Digest(string? s) => s is { Length: 64 } && s.AsSpan().IndexOfAnyExcept(LowerHex) < 0;

    /// <summary>对象恰有必填字段、可带可选字段（名字逐字）。</summary>
    private static void Exact(JsonElement p, string[] required, string[]? optional)
    {
        bool ok = p.ValueKind == JsonValueKind.Object;
        if (ok)
        {
            var left = new HashSet<string>(required, StringComparer.Ordinal);
            foreach (JsonProperty x in p.EnumerateObject())
            {
                ok &= left.Remove(x.Name) || (optional is not null && Array.IndexOf(optional, x.Name) >= 0);
            }

            ok &= left.Count == 0;
        }

        Require(ok, "Unexpected/missing full-save fields.");
    }

    /// <summary>整棵 JSON 无重名字段。</summary>
    private static void Unique(JsonElement p)
    {
        if (p.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty x in p.EnumerateObject())
            {
                Require(names.Add(x.Name), "Duplicate full-save JSON field.");
                Unique(x.Value);
            }
        }
        else if (p.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement x in p.EnumerateArray())
            {
                Unique(x);
            }
        }
    }
}

/// <summary><c>project-full-save-prepare</c>。</summary>
internal sealed class ProjectFullSavePrepareCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectFullSaveSupport.Capability("project-full-save-prepare", "writes a full-save draft of a SliceCore project authority to the staging path");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectFullSavePrepareCommand());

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

        if (ProjectFullSaveSupport.DecodePrepare(request, context) is not { } input || !ProjectFullSaveSupport.SameGeneration(request, context, input.Binding)
            || !ProjectFullSaveSupport.CapabilityAccepted(request, context))
        {
            return true;
        }

        FullSaveBinding b = input.Binding;

        // 引擎就绪、bridge / resources 摘要不查（独立运行没有原生引擎身份）；能力照原版按声明判（上面 CapabilityAccepted）。
        if (ProjectFullSave.Current(b) is not { } source)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Save source authority/session/revision is stale.");
            return true;
        }

        if (ProjectFullSave.AdmitPrepare(b) is { } refused)
        {
            ProjectCommandSupport.Reply(request, context, refused.ErrorCode, refused.Message);
            return true;
        }

        if (Protected(input.Stage) || Protected(input.Stage + ".reserve"))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Save output cannot replace an owned input.");
            return true;
        }

        if (ProjectFullSaveSupport.Prerequisites(request, context) is not { } library)
        {
            return true;
        }

        // 本库不收外部盘图渲染（PRJ-D78）；应用不发。
        if (input.HasRenders)
        {
            ProjectCommandSupport.Reply(request, context, "Unsupported", MessageTable.Format("E-WRK-PRJ-FULLSAVE-RENDERS"));
            return true;
        }

        ProjectFullSaveSupport.Start(request, context, (progress, cancel) =>
        {
            FullSaveOutcome written = ProjectFullSave.Prepare(source, b, input.Stage, library, DocumentSessionHost.Generator, progress, cancel, out FullSaveDraft? draft);
            if (!written.Succeeded || draft is null)
            {
                return ProjectGeomEditSupport.Result(request, written.ErrorCode, written.Message);
            }

            bool kept = false;
            try
            {
                string frame = ProjectFullSaveSupport.Bounded(request, w =>
                {
                    w.WriteStartObject();
                    w.WritePropertyName("binding");
                    ProjectFullSaveSupport.WriteBinding(w, b);
                    w.WriteString("draftId", draft.Id);
                    w.WriteBoolean("writerTerminal", true);
                    w.WriteString("stageSha256", draft.StageSha256);
                    w.WriteNumber("sourceInvariantSchemaVersion", 1);
                    w.WriteString("sourceBeforeSha256", draft.SourceBeforeSha256);
                    w.WriteString("sourceAfterSha256", draft.SourceAfterSha256);
                    w.WriteEndObject();
                }, "Prepared save metadata exceeds frame budget.", out bool fits);
                if (!fits)
                {
                    return frame;
                }

                cancel.ThrowIfCancellationRequested();
                FullSaveOutcome published = ProjectFullSave.TryPublish(draft);
                kept = published.Succeeded;
                return kept ? frame : ProjectGeomEditSupport.Result(request, published.ErrorCode, published.Message);
            }
            finally
            {
                if (!kept)
                {
                    draft.Dispose();
                }
            }
        }, b);
        return true;
    }

    private static bool Protected(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return ProjectAuthorities.IsProtectedInput(full) || DocumentSessionHost.IsOwnedPath(full);
    }
}

/// <summary><c>project-full-save-compare</c>。</summary>
internal sealed class ProjectFullSaveCompareCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectFullSaveSupport.Capability("project-full-save-compare", "reopens and compares a SliceCore full-save draft");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectFullSaveCompareCommand());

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

        if (ProjectFullSaveSupport.DecodeCompare(request, context) is not { } input || !ProjectFullSaveSupport.SameGeneration(request, context, input.Binding)
            || !ProjectFullSaveSupport.CapabilityAccepted(request, context))
        {
            return true;
        }

        FullSaveBinding b = input.Binding;
        if (ProjectFullSave.Current(b) is not { } source)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Save source authority/session/revision is stale.");
            return true;
        }

        if (ProjectFullSave.FindDraft(input.DraftId, b, source) is not { } draft)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Compare draft binding is stale.");
            return true;
        }

        if (ProjectFullSaveSupport.Prerequisites(request, context) is not { } library)
        {
            return true;
        }

        ProjectFullSaveSupport.Start(request, context, (progress, cancel) =>
        {
            FullSaveOutcome compared = ProjectFullSave.Compare(draft, input.StageSha256, library, progress, cancel, out FullSaveProof? proof);
            if (!compared.Succeeded || proof is null)
            {
                return ProjectGeomEditSupport.Result(request, compared.ErrorCode, compared.Message);
            }

            string frame = ProjectFullSaveSupport.Bounded(request, w =>
            {
                w.WriteStartObject();
                w.WritePropertyName("binding");
                ProjectFullSaveSupport.WriteBinding(w, b);
                w.WriteString("draftId", draft.Id);
                w.WriteString("stageSha256", draft.StageSha256);
                w.WriteString("reopenedProofId", proof.ReopenedProofId);
                w.WriteNumber("reopenedNativeRevision", proof.ReopenedNativeRevision);
                w.WriteBoolean("fullProject", true);
                w.WriteBoolean("reopened", true);
                w.WriteBoolean("semanticsEquivalent", true);
                w.WriteStartArray("verifiedDomains");
                foreach (string d in proof.VerifiedDomains)
                {
                    w.WriteStringValue(d);
                }

                w.WriteEndArray();
                w.WriteStartArray("entries");
                foreach (FullSaveEntry e in draft.Entries)
                {
                    w.WriteStartObject();
                    w.WriteString("inputPath", e.InputPath);
                    w.WriteString("inputSha256", e.InputSha256);
                    w.WriteString("outputPath", e.OutputPath);
                    w.WriteString("outputSha256", e.OutputSha256);
                    w.WriteString("disposition", e.Disposition);
                    w.WriteString("proof", e.Proof);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }, "Compared save metadata exceeds frame budget.", out bool fits);
            cancel.ThrowIfCancellationRequested();
            if (fits && !ProjectFullSave.StillPublished(draft))
            {
                return ProjectGeomEditSupport.Result(request, "Cancelled", "Save source changed before proof publication.");
            }

            return frame;
        }, b);
        return true;
    }
}

/// <summary><c>project-full-save-release</c>：内联。</summary>
internal sealed class ProjectFullSaveReleaseCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectFullSaveSupport.Capability("project-full-save-release", "releases a SliceCore full-save draft");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectFullSaveReleaseCommand());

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

        if (ProjectFullSaveSupport.DecodeRelease(request, context) is not { } input || !ProjectFullSaveSupport.SameGeneration(request, context, input.Binding))
        {
            return true;
        }

        FullSaveOutcome released = ProjectFullSave.Release(input.DraftId, input.Binding);
        ProjectCommandSupport.Reply(request, context, released.ErrorCode, released.Message);
        return true;
    }
}
