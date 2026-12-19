using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-orient</c>：工程权威上的自动朝向。照应用 Worker〔WorkerHost.OrientTools.cs StartOrient / HandleProjectOrient〕：Busy（受理前，message 为 null）→
/// accepted → 恰好六个字段 → 绑定与目标形状 → 登记 → 释放留存作业 →
/// 朝向（<see cref="ProjectOrient"/>，进度帧 <c>{message: "orient", data: {percent}}</c>，可取消）→ 提交（<c>nativeRevision</c>
/// +1，<c>publishedSceneRevision</c> 改记为请求值）→ 读回 <c>ProjectWorkerConfigured{authorityId, identity, publishedSceneRevision,
/// nativeRevision, summary, plates[{plateEntityId, configuration}]}</c>；
/// 读回失败时 data 为 <c>{authorityId, nativeRevision, publishedSceneRevision, readbackFailed: true}</c>。
/// </summary>
internal sealed class ProjectOrientCommand : IWorkerCommand
{
    private const string Command = "project-orient";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "targets"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "auto-orients instances of a SliceCore project authority (accepted, cancellable)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectOrientCommand());

    /// <summary>请求 payload（原版 <c>ProjectOrientInput</c>）。</summary>
    private sealed record OrientInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, long ExpectedSceneRevision, long PublishedSceneRevision,
        IReadOnlyList<(ulong ObjectId, ulong InstanceId)> Targets, int TargetBytes);

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        // Busy 在受理之前。
        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginEdit())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        DocumentSessionHost.Track(Task.Run(() => Run(request, context, cts.Token)));
        return true;
    }

    private static void Run(WorkerRequest request, WorkerCommandContext context, CancellationToken cancel)
    {
        string frame;
        try
        {
            frame = Orient(request, context, cancel);
        }
        catch (OperationCanceledException)
        {
            frame = Result(request, "Cancelled", "Orient cancelled");
        }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            frame = Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, MessageTable.Format("E-WRK-PRJ-INTERNAL")));
        }
        finally
        {
            DocumentSessionHost.EndOperation(request.Key);
            DocumentSessionHost.Session.EndOperation();
        }

        // 先释放忙碌槽、再发结果帧（同 import）。
        context.Reply(frame);
    }

    /// <summary>受理后的处理；返回终态帧。发布前已确认的取消抛 <see cref="OperationCanceledException"/>。</summary>
    private static string Orient(WorkerRequest request, WorkerCommandContext context, CancellationToken cancel)
    {
        // 字段检查在受理之后。
        if (!ProjectEditCommandSupport.ExactFields(request.Payload, Fields))
        {
            return Result(request, "InvalidArgument", "Project orient requires its authority binding and targets.");
        }

        if (ProjectContract.OrientInput.Refusal(request.Payload) is { } refused)
        {
            return Result(request, "InvalidArgument", refused);
        }

        OrientInput? input = Parse(request.Payload, out string? typeError);
        if (typeError is not null)
        {
            return Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError));
        }

        if (input is null)
        {
            return Result(request, "InvalidArgument", "Invalid orient binding or instance targets.");
        }

        ProjectAuthority? authority = ProjectAuthorities.Bind(input.SessionId, input.AuthorityId, input.ExpectedNativeRevision);
        if (authority is null || authority.PublishedSceneRevision != input.ExpectedSceneRevision)
        {
            return Result(request, "InvalidArgument", "Unknown orient authority or revision.");
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            return Result(request, "Busy", "Retained TCO job release failed (project-orient): " + released);
        }

        // 原生入口再核对修订号。
        DocumentState current = authority.Session.Current;
        if (current.Revision != input.ExpectedNativeRevision)
        {
            return Result(request, "InvalidArgument", "Project revision conflict or missing revision output");
        }

        void Progress(int percent) => context.Reply(ModelPlateOpCommand.ProgressFrame(request, "orient", percent));
        DocumentState? oriented = ProjectOrient.Run(current, authority.Facts, input.Targets, input.TargetBytes, Progress, cancel, out string code, out string? message);
        if (oriented is null)
        {
            return Result(request, code, message);
        }

        DocumentState committed = current;
        bool? published = DocumentSessionHost.TryPublish(request.Key, () =>
            ProjectAuthorities.TryCommitEdit(authority, input.ExpectedNativeRevision, input.ExpectedSceneRevision, input.PublishedSceneRevision, oriented, out committed));
        if (published is null)
        {
            throw new OperationCanceledException(cancel);
        }

        if (published == false)
        {
            return Result(request, "InvalidArgument", "Project revision conflict or missing revision output");
        }

        return ProjectEditCommandSupport.Configured(request, authority, committed, input.PublishedSceneRevision);
    }

    /// <summary>读载荷（字段名已逐字核对）：类型不对时 <paramref name="typeError"/> 为字段名（应答文本先由 ProjectContract.OrientInput 取原版 JsonException
    /// 原文）；绑定或目标不合格返回 null。</summary>
    private static OrientInput? Parse(JsonElement payload, out string? typeError)
    {
        if (!ProjectCommandSupport.TryGuid(payload, "sessionId", out Guid session, out typeError)
            || !ProjectCommandSupport.TryGuid(payload, "authorityId", out Guid authority, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "expectedNativeRevision", out ulong native, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "expectedSceneRevision", 0, nullable: false, out long expected, out _, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "publishedSceneRevision", 0, nullable: false, out long published, out _, out typeError))
        {
            return null;
        }

        if (session == Guid.Empty || authority == Guid.Empty || native == ulong.MaxValue || expected < 0 || expected == long.MaxValue || published != expected + 1)
        {
            return null;
        }

        JsonElement targets = payload.GetProperty("targets");
        if (!ProjectEditCommandSupport.ExactFields(targets, ["instances"]) || ValidInstances(targets.GetProperty("instances")) is not { } list)
        {
            return null;
        }

        return new OrientInput(session, authority, native, expected, published, list, Encoding.UTF8.GetByteCount(targets.GetRawText()));
    }

    /// <summary>照原版 OrientToolsProtocol.ValidInstances：1..4096 项，每项恰为 {objectId, instanceId} 两个正整数，组合不重复。</summary>
    private static List<(ulong, ulong)>? ValidInstances(JsonElement entries)
    {
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > ProjectOrient.MaxInstances)
        {
            return null;
        }

        var seen = new HashSet<(ulong, ulong)>();
        var list = new List<(ulong, ulong)>(entries.GetArrayLength());
        foreach (JsonElement x in entries.EnumerateArray())
        {
            if (!ProjectEditCommandSupport.ExactFields(x, ["objectId", "instanceId"])
                || x.GetProperty("objectId") is not { ValueKind: JsonValueKind.Number } a || !a.TryGetUInt64(out ulong o) || o == 0
                || x.GetProperty("instanceId") is not { ValueKind: JsonValueKind.Number } b || !b.TryGetUInt64(out ulong i) || i == 0
                || !seen.Add((o, i)))
            {
                return null;
            }

            list.Add((o, i));
        }

        return list;
    }

    private static string Result(WorkerRequest request, string code, string? message) => WorkerFrames.Response(request.RequestId, "result", code, message);
}
