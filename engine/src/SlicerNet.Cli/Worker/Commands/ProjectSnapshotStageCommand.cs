using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-snapshot-stage</c>：把快照分叉成一个新权威（候选，占名额；身份 = 源身份、<c>requestId</c> 换成本请求 ID）。照应用 Worker〔WorkerHost.Candidates.cs〕：Busy →
/// 释放留存作业 → 载荷 → 代次 → 请求 ID 未用过 → 目标绑定与快照来源 → 名额 → accepted；
/// 受理后建候选〔RC2 project_snapshot.inc〕→ 候选摘要核对 → 4 Mi 帧上限 → 登记。应答 data <c>ProjectWorkerSnapshotStaged{…8 个绑定字段, candidate: ProjectWorkerOpened}</c>。
/// </summary>
internal sealed class ProjectSnapshotStageCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-snapshot-stage", "stages a SliceCore project snapshot as a new candidate authority (accepted, cancellable)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSnapshotStageCommand());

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

        // 释放留存作业在载荷之前。
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            ProjectCommandSupport.Reply(request, context, "Busy", "Retained TCO job release failed (snapshot stage): " + released);
            return true;
        }

        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.SnapshotStageRequest))
        {
            return true;
        }

        ProjectStageBinding? b = ParseBinding(request.Payload, out string? bad);
        if (bad is not null)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad));
            return true;
        }

        if (b is null || b.WorkerGeneration == Guid.Empty || b.SessionId == Guid.Empty || b.TargetAuthorityId == Guid.Empty
            || b.SnapshotAuthorityId == Guid.Empty || b.SnapshotId == Guid.Empty || b.CaptureRequestId == Guid.Empty
            || b.ExpectedSceneRevision < 0 || b.ExpectedSceneRevision == long.MaxValue)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", null);
            return true;
        }

        if (b.WorkerGeneration != context.Generation)
        {
            ProjectCommandSupport.Reply(request, context, "ProtocolMismatch", ProjectCommandSupport.GenerationChanged);
            return true;
        }

        Guid requestId = ProjectCommandSupport.RequestGuid(request);
        if (!ProjectAuthorities.StagePrecheck(requestId, b, out ProjectAuthority? target, out ProjectSnapshotLease? lease, out string code, out string? message))
        {
            ProjectCommandSupport.Reply(request, context, code, message);
            return true;
        }

        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginOperation())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        DocumentSessionHost.Track(Task.Run(() => Run(request, context, requestId, b, target!, lease!, cts.Token)));
        return true;
    }

    /// <summary>
    /// 读 stage 绑定（原版 <c>ProjectSnapshotStageRequest</c>，discard 的 <c>binding</c> 同形）：字段类型不对时 <paramref name="bad"/> 为字段名；
    /// 不是对象（含 null）时返回 null。
    /// </summary>
    internal static ProjectStageBinding? ParseBinding(JsonElement p, out string? bad)
    {
        if (!ProjectCommandSupport.TryGuid(p, "workerGeneration", out Guid generation, out bad)
            || !ProjectCommandSupport.TryGuid(p, "sessionId", out Guid session, out bad)
            || !ProjectCommandSupport.TryGuid(p, "targetAuthorityId", out Guid target, out bad)
            || !ProjectCommandSupport.TryUInt64(p, "expectedTargetNativeRevision", out ulong native, out bad)
            || !ProjectCommandSupport.TryInt64(p, "expectedSceneRevision", 0, nullable: false, out long scene, out _, out bad)
            || !ProjectCommandSupport.TryGuid(p, "snapshotAuthorityId", out Guid snapshotAuthority, out bad)
            || !ProjectCommandSupport.TryGuid(p, "snapshotId", out Guid snapshot, out bad)
            || !ProjectCommandSupport.TryGuid(p, "captureRequestId", out Guid capture, out bad))
        {
            return null;
        }

        return p.ValueKind == JsonValueKind.Object
            ? new ProjectStageBinding(generation, session, target, native, scene, snapshotAuthority, snapshot, capture)
            : null;
    }

    private static void Run(WorkerRequest request, WorkerCommandContext context, Guid requestId, ProjectStageBinding b, ProjectAuthority target,
        ProjectSnapshotLease lease, CancellationToken cancel)
    {
        string frame;
        try
        {
            frame = Stage(request, context, requestId, b, target, lease, cancel);
        }
        catch (OperationCanceledException)
        {
            frame = WorkerFrames.Response(request.RequestId, "result", "Cancelled", null);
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
            DocumentSessionHost.Session.EndOperation();
        }

        context.Reply(frame);
    }

    private static string Stage(WorkerRequest request, WorkerCommandContext context, Guid requestId, ProjectStageBinding b, ProjectAuthority target,
        ProjectSnapshotLease lease, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        ProjectAuthority? candidate = ProjectAuthorities.PrepareCandidate(requestId, b, lease, out ulong charge, out string code, out string? message);
        if (candidate is null)
        {
            return WorkerFrames.Response(request.RequestId, "result", code, message);
        }

        // 候选摘要核对。
        DocumentState state = candidate.Session.Current;
        byte[] summary = ProjectSummary.Write(state, candidate.Facts, candidate.ActivePlate, candidate.SelectionGeneration);
        if (candidate.ActivePlate != lease.ActivePlate
            || !string.Equals(candidate.Facts.SourceArchiveSha256, lease.Identity.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            return WorkerFrames.Response(request.RequestId, "result", "ProtocolMismatch", "Native candidate does not match its snapshot.");
        }

        cancel.ThrowIfCancellationRequested();
        string frame = WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
        {
            w.WriteStartObject();
            w.WriteString("workerGeneration", context.Generation.ToString("D"));
            w.WriteString("stageRequestId", requestId.ToString("D"));
            w.WriteString("targetAuthorityId", b.TargetAuthorityId.ToString("D"));
            w.WriteNumber("expectedTargetNativeRevision", b.ExpectedTargetNativeRevision);
            w.WriteNumber("expectedSceneRevision", b.ExpectedSceneRevision);
            w.WriteString("snapshotAuthorityId", b.SnapshotAuthorityId.ToString("D"));
            w.WriteString("snapshotId", b.SnapshotId.ToString("D"));
            w.WriteString("captureRequestId", b.CaptureRequestId.ToString("D"));
            w.WritePropertyName("candidate");
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, candidate.Id, candidate.Identity, candidate.PublishedSceneRevision, state.Revision);
            w.WritePropertyName("summary");
            w.WriteRawValue(summary, skipInputValidation: true);
            w.WriteNull("importReport");
            w.WriteNull("sceneValidation");
            w.WriteEndObject();
            w.WriteEndObject();
        });
        if (frame.Length > PresetCommandSupport.FrameBudget)
        {
            return WorkerFrames.Response(request.RequestId, "result", "Unsupported", "Candidate metadata exceeds control frame budget.");
        }

        bool? published = DocumentSessionHost.TryPublish(request.Key, () =>
            ProjectAuthorities.TryRegisterCandidate(requestId, b, target, lease, candidate, charge, out code, out message));
        if (published is null)
        {
            throw new OperationCanceledException(cancel);
        }

        return published == true ? frame : WorkerFrames.Response(request.RequestId, "result", code, message);
    }
}
