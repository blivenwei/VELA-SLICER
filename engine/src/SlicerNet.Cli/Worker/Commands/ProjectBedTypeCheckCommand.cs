using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>project-bed-type-check</c>：工程的热床与耗材即时检查（<see cref="SessionBedTypeCheck"/>，D-BED-001 §5）：<c>plateEntityId</c> 为当前盘；
/// 应答 <c>{refusal, notes, blockedPlateIds}</c>（拦切逐盘判）。只读。</summary>
internal sealed class ProjectBedTypeCheckCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-bed-type-check", "plate type vs filament check of a SliceCore project authority without slicing");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectBedTypeCheckCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context) is not { } plate)
        {
            return true;
        }

        SessionBedTypeCheck.Outcome outcome = SessionBedTypeCheck.Project(authority.Session.Current, authority.Facts, plate);
        ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null, w => SessionBedTypeCheck.Write(w, outcome, project: true));
        return true;
    }
}
