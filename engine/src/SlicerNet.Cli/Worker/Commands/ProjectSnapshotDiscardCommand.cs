using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-snapshot-discard</c>：关闭一个未被采用的 stage 候选。内联，一个 result 帧〔WorkerHost.Candidates.cs〕：staged 中有且 binding 全等时关闭候选（同
/// project-close：stage 记为已释放；被快照引用时钉住）；已释放窗中有且全等回 Success。成功没有 data。
/// </summary>
internal sealed class ProjectSnapshotDiscardCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-snapshot-discard", "discards a staged SliceCore snapshot candidate");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSnapshotDiscardCommand());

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

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            ProjectCommandSupport.Reply(request, context, "Busy", "Retained TCO job release failed (snapshot discard): " + released);
            return true;
        }

        JsonElement p = request.Payload;
        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.SnapshotDiscardRequest))
        {
            return true;
        }

        if (!ProjectCommandSupport.TryGuid(p, "stageRequestId", out Guid stage, out string? bad))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        ProjectStageBinding? binding = null;
        if (ProjectCommandSupport.Find(p, "binding") is { } e && e.ValueKind != JsonValueKind.Null)
        {
            if (e.ValueKind != JsonValueKind.Object)
            {
                ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText("binding"));
                return true;
            }

            binding = ProjectSnapshotStageCommand.ParseBinding(e, out bad);
            if (bad is not null)
            {
                ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad));
                return true;
            }
        }

        if (binding is null || stage == Guid.Empty || binding.WorkerGeneration == Guid.Empty)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", null);
            return true;
        }

        if (binding.WorkerGeneration != context.Generation)
        {
            ProjectCommandSupport.Reply(request, context, "ProtocolMismatch", ProjectCommandSupport.GenerationChanged);
            return true;
        }

        (string code, string? message) = ProjectAuthorities.DiscardStage(stage, binding);
        ProjectCommandSupport.Reply(request, context, code, message);
        return true;
    }
}
