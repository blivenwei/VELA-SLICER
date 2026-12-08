using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-select-plate</c>：换当前盘。内联：Busy → 绑定 → 释放留存作业 → <c>plateEntityId</c>（缺失 / 类型错 / 0 回 InvalidArgument）→ 选盘。
/// 盘不属于该权威回 InvalidArgument "Invalid selection or project revision"；只有换到另一块盘才 +1 选择代次，修订号不变。
/// data 为 <c>{authorityId, identity, publishedSceneRevision, nativeRevision, plateEntityId, selectionGeneration}</c>。
/// </summary>
internal sealed class ProjectSelectPlateCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-select-plate", "selects the active plate of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSelectPlateCommand());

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

        // 原版选盘也释放留存作业；独立运行不保留作业，为空操作。
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            ProjectCommandSupport.Reply(request, context, "Busy", "Retained TCO job release failed (project-select-plate): " + released);
            return true;
        }

        if (ProjectCommandSupport.PlateId(request, context) is not { } plate)
        {
            return true;
        }

        ulong revision = authority.NativeRevision;
        switch (ProjectAuthorities.TrySelect(authority, revision, plate, out ulong generation))
        {
            case false:
                ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Invalid selection or project revision");
                return true;
            case null:
                ProjectCommandSupport.Reply(request, context, "InternalError", SlicerNet.Core.Messages.MessageTable.Format("E-WRK-PRJ-INTERNAL"));
                return true;
        }

        ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, authority.PublishedSceneRevision, revision);
            w.WriteNumber("plateEntityId", plate);
            w.WriteNumber("selectionGeneration", generation);
            w.WriteEndObject();
        });
        return true;
    }
}
