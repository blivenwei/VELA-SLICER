using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-close</c>：释放一个权威。内联，只有一个 result 帧：Busy → 绑定（修订号不符照原版拒绝）→ 释放留存作业 → 删登记项；成功没有 data。
/// 本库没有工程快照，删登记项即释放会话（原版有快照引用时原生 owner 留到最后一个快照释放）。
/// </summary>
internal sealed class ProjectCloseCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-close", "releases a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectCloseCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority)
        {
            return true;
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            ProjectCommandSupport.Reply(request, context, "Busy", "Retained TCO job release failed (project-close): " + released);
            return true;
        }

        ProjectAuthorities.Remove(authority);
        SliceMemoryStore.Shared.Drop(authority.Id);
        ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null);
        return true;
    }
}
