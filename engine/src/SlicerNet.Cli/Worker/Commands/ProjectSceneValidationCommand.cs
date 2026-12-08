using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>project-scene-validation</c>：一块盘派生场景的切片前检查（按盘原点平移后判出界，<see cref="ProjectLoad.ValidationView"/>）。内联；data 为裸的 <c>{errors,
/// ok, warnings}</c>，不带绑定字段（同原版）。</summary>
internal sealed class ProjectSceneValidationCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-scene-validation", "pre-slice scene check of a plate of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSceneValidationCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context) is not { } plate
            || ProjectCommandSupport.Derive(request, context, authority, plate, out ProjectPlatePlan? plan) is not { } derived)
        {
            return true;
        }

        SceneCheckResult r = SceneValidation.Run(ProjectLoad.ValidationView(derived, plan!));
        if (r.ErrorCode != SessionOutcome.Success)
        {
            ProjectCommandSupport.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null, w => SceneValidation.Write(w, r));
        return true;
    }
}
