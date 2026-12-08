using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-snapshot-restore-live</c>：把权威自己捕获的快照换回该权威（撤销 / 重做）。内联：释放留存作业 → 换入〔RC2 project_snapshot.inc〕（<c>nativeRevision</c>
/// +1，当前盘回到捕获时的盘，<c>publishedSceneRevision</c> 改记）→ 应答 <c>ProjectWorkerConfigured</c>（同 project-orient）。
/// </summary>
internal sealed class ProjectSnapshotRestoreLiveCommand : IWorkerCommand
{
    private const string Command = "project-snapshot-restore-live";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "restores a snapshot into its own live SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSnapshotRestoreLiveCommand());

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
        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.SnapshotRestoreLiveInput))
        {
            return true;
        }

        if (!ProjectCommandSupport.TryGuid(p, "workerGeneration", out Guid generation, out string? bad)
            || !ProjectCommandSupport.TryGuid(p, "sessionId", out Guid session, out bad)
            || !ProjectCommandSupport.TryGuid(p, "authorityId", out Guid authorityId, out bad)
            || !ProjectCommandSupport.TryUInt64(p, "expectedNativeRevision", out ulong native, out bad)
            || !ProjectCommandSupport.TryInt64(p, "expectedSceneRevision", 0, nullable: false, out long expected, out _, out bad)
            || !ProjectCommandSupport.TryInt64(p, "publishedSceneRevision", 0, nullable: false, out long published, out _, out bad)
            || !ProjectCommandSupport.TryGuid(p, "snapshotId", out Guid snapshotId, out bad))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        if (p.ValueKind != JsonValueKind.Object || session == Guid.Empty || authorityId == Guid.Empty || snapshotId == Guid.Empty || published <= expected)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Live restore needs an authority binding, a newer scene revision and a snapshot.");
            return true;
        }

        if (generation != context.Generation)
        {
            ProjectCommandSupport.Reply(request, context, "ProtocolMismatch", ProjectCommandSupport.GenerationChanged);
            return true;
        }

        if (ProjectAuthorities.Bind(session, authorityId, native) is not { } authority || authority.PublishedSceneRevision != expected)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Unknown authority, session, native or scene revision.");
            return true;
        }

        if (ProjectAuthorities.LiveSnapshot(authority, snapshotId) is not { } lease)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Snapshot is unknown or was captured from another project owner.");
            return true;
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            ProjectCommandSupport.Reply(request, context, "Busy", "Retained TCO job release failed (" + Command + "): " + released);
            return true;
        }

        if (!ProjectAuthorities.TryRestoreLive(authority, lease, native, expected, published, out DocumentState committed, out string code, out string? message))
        {
            ProjectCommandSupport.Reply(request, context, code, message);
            return true;
        }

        context.Reply(ProjectEditCommandSupport.Configured(request, authority, committed, published));
        return true;
    }
}
