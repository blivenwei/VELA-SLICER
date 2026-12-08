using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-summary</c>：重读工程摘要。内联：Busy → 绑定 → 摘要。data 为 <c>ProjectWorkerOpened</c> 形状：绑定字段、<c>summary</c>（<see
/// cref="ProjectSummary"/>），<c>importReport</c> / <c>sceneValidation</c> 为 null。
/// </summary>
internal sealed class ProjectSummaryCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-summary", "project summary of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSummaryCommand());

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

        DocumentState state = authority.Session.Current;
        (ulong active, ulong generation) = ProjectAuthorities.Selection(authority);
        byte[] summary = ProjectSummary.Write(state, authority.Facts, active, generation);
        ProjectCommandSupport.ReplyBounded(request, context, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, authority.PublishedSceneRevision, state.Revision);
            w.WritePropertyName("summary");
            w.WriteRawValue(summary, skipInputValidation: true);
            w.WriteNull("importReport");
            w.WriteNull("sceneValidation");
            w.WriteEndObject();
        });
        return true;
    }
}
