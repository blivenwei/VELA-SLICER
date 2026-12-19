using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// 工程配置编辑命令的共用件，照应用 Worker〔Orca.Worker/WorkerHost.ProjectParameters.cs、WorkerHost.PlateSettings.cs〕：
/// Busy → 载荷与形状 → 绑定 → 释放留存作业 → 编辑 → 提交 → 读回 <c>ProjectWorkerConfigured</c>。内联命令（不受理、不发进度帧）；
/// 编辑在线程池上做，期间占用长操作槽（其他会话命令回 Busy），先释放槽再回结果。
/// </summary>
internal static class ProjectConfigEditSupport
{
    /// <summary>编辑命令绑定失败的共用句（原版逐字）。</summary>
    public const string UnknownEditAuthority = "Unknown authority, session, native or scene revision.";

    /// <summary>原生编辑入口修订号不符的共用句。</summary>
    public const string RevisionConflict = "Project revision conflict, unopened project or missing revision output";

    /// <summary>编辑请求的绑定五字段（原版各 <c>…Input</c> 的前五项）。</summary>
    public sealed record EditBinding(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, long ExpectedSceneRevision, long PublishedSceneRevision);

    /// <summary>占用长操作槽、在线程池上跑 <paramref name="work"/>（返回结果帧）、释放槽后回帧。槽在用时回 Busy（message 为 null，同原版 <c>NativeBusy</c>）。意外异常回
    /// <c>InternalError</c> 与 <c>E-WRK-PRJ-INTERNAL</c>。</summary>
    public static void Run(WorkerRequest request, WorkerCommandContext context, Func<string> work)
    {
        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginEdit())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return;
        }

        DocumentSessionHost.Track(Task.Run(() =>
        {
            string frame;
            try
            {
                frame = work();
            }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
            catch (Exception e)
#pragma warning restore CA1031
            {
                frame = Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, MessageTable.Format("E-WRK-PRJ-INTERNAL")));
            }
            finally
            {
                model.EndOperation();
            }

            context.Reply(frame);
        }));
    }

    /// <summary>
    /// 读绑定五字段（字段类型不对时 <paramref name="typeError"/> 为字段名）。缺省字段取缺省值（Guid.Empty、0），同原版反序列化。
    /// </summary>
    public static EditBinding? ReadBinding(JsonElement payload, out string? typeError)
    {
        if (!ProjectCommandSupport.TryGuid(payload, "sessionId", out Guid session, out typeError)
            || !ProjectCommandSupport.TryGuid(payload, "authorityId", out Guid authority, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "expectedNativeRevision", out ulong native, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "expectedSceneRevision", 0, nullable: false, out long expected, out _, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "publishedSceneRevision", 0, nullable: false, out long published, out _, out typeError))
        {
            return null;
        }

        return new EditBinding(session, authority, native, expected, published);
    }

    /// <summary>int 字段（原版 <c>int</c>）：缺省为 <paramref name="fallback"/>；不是 int32 范围的整数时返回 false。</summary>
    public static bool TryInt32(JsonElement payload, string name, int fallback, out int value, out string? bad)
    {
        value = fallback;
        if (!ProjectCommandSupport.TryInt64(payload, name, fallback, nullable: false, out long v, out _, out bad))
        {
            return false;
        }

        if (v is < int.MinValue or > int.MaxValue)
        {
            bad = name;
            return false;
        }

        value = (int)v;
        return true;
    }

    /// <summary>JsonElement 字段：缺省时 <see cref="JsonValueKind.Undefined"/>（同原版 <c>default(JsonElement)</c>）。</summary>
    public static JsonElement Element(JsonElement payload, string name) => ProjectCommandSupport.Find(payload, name) ?? default;

    /// <summary>编辑命令的绑定：权威在登记表、会话 ID 相同、<c>nativeRevision</c> 与 <c>publishedSceneRevision</c> 都等于请求的 expected。</summary>
    public static ProjectAuthority? Bind(EditBinding b)
    {
        ProjectAuthority? authority = ProjectAuthorities.Bind(b.SessionId, b.AuthorityId, b.ExpectedNativeRevision);
        return authority is not null && authority.PublishedSceneRevision == b.ExpectedSceneRevision ? authority : null;
    }

    /// <summary>释放留存作业〔WorkerHost.ReleaseRetainedBeforeInputChange〕；失败时返回 Busy 结果帧，否则 null。独立运行不保留作业，为空操作。</summary>
    public static string? Release(WorkerRequest request, string command) =>
        DocumentSessionHost.ReleaseUpstreamJobs() is { } released ? Result(request, "Busy", "Retained TCO job release failed (" + command + "): " + released) : null;

    /// <summary>原生入口的修订号核对后跑编辑，成功时提交（<c>nativeRevision</c> +1，<c>publishedSceneRevision</c> 改记，工程事实换新），再读回。返回结果帧。</summary>
    public static string Edit(WorkerRequest request, ProjectAuthority authority, EditBinding b, Func<DocumentState, ProjectFacts, ProjectEditOutcome> edit,
        bool cloned = true)
    {
        DocumentState current = authority.Session.Current;
        if (current.Revision != b.ExpectedNativeRevision)
        {
            return Result(request, "InvalidArgument", RevisionConflict);
        }

        ProjectEditOutcome outcome = edit(current, authority.Facts);
        if (!outcome.Succeeded || outcome.State is not { } next)
        {
            return Result(request, outcome.Code, outcome.Message);
        }

        if (!ProjectAuthorities.TryCommitEdit(authority, b.ExpectedNativeRevision, b.ExpectedSceneRevision, b.PublishedSceneRevision, next, outcome.Facts,
                out DocumentState committed, cloned))
        {
            return Result(request, "InvalidArgument", RevisionConflict);
        }

        return Configured(request, authority, committed, b.PublishedSceneRevision);
    }

    /// <summary>
    /// 编辑成功后的读回（照 WorkerHost.ProjectParameters.cs ReplyConfigured）：摘要与每块盘的有效配置；某块盘读不出时回其码与文字，data 为 <c>ProjectWorkerReadbackFailed</c>（权威已在新修订号上）。
    /// 超过 4 Mi 字符回 Unsupported "Response exceeds control frame budget."。
    /// </summary>
    public static string Configured(WorkerRequest request, ProjectAuthority authority, DocumentState state, long publishedSceneRevision)
    {
        ProjectFacts facts = authority.Facts;
        (ulong active, ulong generation) = ProjectAuthorities.Selection(authority);
        byte[] summary = ProjectSummary.Write(state, facts, active, generation);
        var plates = new List<(ulong Id, byte[] Json)>(state.Plates.Length);
        foreach (DocumentPlate plate in state.Plates)
        {
            if (ProjectLoad.PlateConfiguration(state, facts, plate.EntityId, out string code, out string? message) is not { } config)
            {
                return WorkerFrames.Response(request.RequestId, "result", code, message, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("authorityId", authority.Id.ToString("D"));
                    w.WriteNumber("nativeRevision", state.Revision);
                    w.WriteNumber("publishedSceneRevision", publishedSceneRevision);
                    w.WriteBoolean("readbackFailed", true);
                    w.WriteEndObject();
                });
            }

            plates.Add((plate.EntityId, config.ToJson(serialized: true)));
        }

        string frame = WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, publishedSceneRevision, state.Revision);
            w.WritePropertyName("summary");
            w.WriteRawValue(summary, skipInputValidation: true);
            w.WriteStartArray("plates");
            foreach ((ulong id, byte[] json) in plates)
            {
                w.WriteStartObject();
                w.WriteNumber("plateEntityId", id);
                w.WritePropertyName("configuration");
                w.WriteRawValue(json, skipInputValidation: true);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
        return frame.Length > PresetCommandSupport.FrameBudget
            ? Result(request, "Unsupported", "Response exceeds control frame budget.")
            : frame;
    }

    /// <summary>冲刷实测表目录：文档会话打开时为 <see cref="SessionResources.FlushDataDir"/>，否则取 <c>--resources</c> 下的 <c>flush</c>（工程命令不要求文档会话）。</summary>
    public static string? FlushDataDir(WorkerCommandContext context) =>
        SessionResources.FlushDataDir ?? (context.ResourcesRoot is { } root ? System.IO.Path.Combine(root, "flush") : null);

    public static string Result(WorkerRequest request, string code, string? message) => WorkerFrames.Response(request.RequestId, "result", code, message);
}
