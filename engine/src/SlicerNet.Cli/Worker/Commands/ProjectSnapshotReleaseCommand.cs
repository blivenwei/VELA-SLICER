using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-snapshot-release</c>：释放一个快照。内联，一个 result 帧〔WorkerHost.Snapshots.cs〕：按 <c>snapshotId</c>（或只给 <c>captureRequestId</c>
/// 时按捕获请求）找 lease → 删 lease（源已关闭且再无快照时随之释放）→ 进 64 项回放窗；已释放的同一请求重发回 Success。成功没有 data。
/// </summary>
internal sealed class ProjectSnapshotReleaseCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-snapshot-release", "releases a SliceCore project snapshot");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSnapshotReleaseCommand());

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
        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.SnapshotReleaseRequest))
        {
            return true;
        }

        if (!ProjectCommandSupport.TryGuid(p, "workerGeneration", out Guid generation, out string? bad)
            || !ProjectCommandSupport.TryGuid(p, "sessionId", out Guid session, out bad)
            || !ProjectCommandSupport.TryGuid(p, "authorityId", out Guid authority, out bad)
            || !ProjectCommandSupport.TryGuid(p, "snapshotId", out Guid snapshot, out bad)
            || !ProjectCommandSupport.TryGuid(p, "captureRequestId", out Guid capture, out bad))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        if (p.ValueKind != JsonValueKind.Object || generation == Guid.Empty || session == Guid.Empty || authority == Guid.Empty
            || (snapshot == Guid.Empty && capture == Guid.Empty))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", null);
            return true;
        }

        if (generation != context.Generation)
        {
            ProjectCommandSupport.Reply(request, context, "ProtocolMismatch", ProjectCommandSupport.GenerationChanged);
            return true;
        }

        (string code, string? message) = ProjectAuthorities.ReleaseSnapshot(session, authority, snapshot, capture);
        ProjectCommandSupport.Reply(request, context, code, message);
        return true;
    }
}
