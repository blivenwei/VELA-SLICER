using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-snapshot-capture</c>：把权威的当前状态留作只读快照（保留不可变 <see cref="DocumentState"/> 引用）。照应用
/// Worker〔WorkerHost.Snapshots.cs〕：受理后读当前盘、核对修订号、计费〔RC2 project_snapshot.inc〕→ 4 Mi 帧上限 → 登记。发布前到达的取消回 Cancelled（message 为 null）。
/// 应答 data <c>ProjectWorkerSnapshot{workerGeneration, snapshotId, authorityId, identity, publishedSceneRevision,
/// capturedNativeRevision, activePlateId, captureRequestId}</c>。
/// </summary>
internal sealed class ProjectSnapshotCaptureCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-snapshot-capture", "captures a read-only snapshot of a SliceCore project authority (accepted, cancellable)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSnapshotCaptureCommand());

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

        JsonElement p = request.Payload;
        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.SnapshotCaptureRequest))
        {
            return true;
        }

        if (!ProjectCommandSupport.TryGuid(p, "workerGeneration", out Guid generation, out string? bad)
            || !ProjectCommandSupport.TryGuid(p, "sessionId", out Guid session, out bad)
            || !ProjectCommandSupport.TryGuid(p, "authorityId", out Guid authorityId, out bad)
            || !ProjectCommandSupport.TryUInt64(p, "expectedNativeRevision", out ulong native, out bad)
            || !ProjectCommandSupport.TryInt64(p, "expectedSceneRevision", 0, nullable: false, out long scene, out _, out bad))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        if (p.ValueKind != JsonValueKind.Object || generation == Guid.Empty || session == Guid.Empty || authorityId == Guid.Empty || scene < 0)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", null);
            return true;
        }

        if (generation != context.Generation)
        {
            ProjectCommandSupport.Reply(request, context, "ProtocolMismatch", ProjectCommandSupport.GenerationChanged);
            return true;
        }

        Guid requestId = ProjectCommandSupport.RequestGuid(request);
        if (!ProjectAuthorities.CapturePrecheck(session, authorityId, native, scene, requestId, out ProjectAuthority? owner, out string code, out string? message))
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
        DocumentSessionHost.Track(Task.Run(() => Run(request, context, owner!, native, requestId, cts.Token)));
        return true;
    }

    private static void Run(WorkerRequest request, WorkerCommandContext context, ProjectAuthority owner, ulong native, Guid requestId, CancellationToken cancel)
    {
        string frame;
        try
        {
            frame = Capture(request, context, owner, native, requestId, cancel);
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

    private static string Capture(WorkerRequest request, WorkerCommandContext context, ProjectAuthority owner, ulong native, Guid requestId, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        ProjectSnapshotLease? pending = ProjectAuthorities.PrepareSnapshot(owner, native, requestId, out string code, out string? message);
        if (pending is null)
        {
            return WorkerFrames.Response(request.RequestId, "result", code, message);
        }

        cancel.ThrowIfCancellationRequested();
        string frame = WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
        {
            w.WriteStartObject();
            w.WriteString("workerGeneration", context.Generation.ToString("D"));
            w.WriteString("snapshotId", pending.SnapshotId.ToString("D"));
            w.WriteString("authorityId", pending.AuthorityId.ToString("D"));
            w.WritePropertyName("identity");
            ProjectCommandSupport.WriteIdentity(w, pending.Identity);
            w.WriteNumber("publishedSceneRevision", pending.PublishedSceneRevision);
            w.WriteNumber("capturedNativeRevision", pending.CapturedNativeRevision);
            w.WriteNumber("activePlateId", pending.ActivePlate);
            w.WriteString("captureRequestId", requestId.ToString("D"));
            w.WriteEndObject();
        });
        if (frame.Length > PresetCommandSupport.FrameBudget)
        {
            return WorkerFrames.Response(request.RequestId, "result", "Unsupported", "Snapshot metadata exceeds control frame budget.");
        }

        bool? published = DocumentSessionHost.TryPublish(request.Key, () => ProjectAuthorities.TryRegisterSnapshot(pending, out code, out message));
        if (published is null)
        {
            throw new OperationCanceledException(cancel);
        }

        return published == true ? frame : WorkerFrames.Response(request.RequestId, "result", code, message);
    }
}
