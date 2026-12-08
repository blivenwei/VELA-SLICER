using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-local-stretch</c>（本库新增命令）：模型模式局部拉伸，写 owned 3MF 后换入；应答 <c>{sceneValidation, changed}</c>。次序同
/// <c>model-convert-units</c>（<see cref="LocalStretchEdit"/>）。
/// </summary>
internal sealed class ModelLocalStretchCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(LocalStretchEdit.Command, CommandHandling.Self, "document session: stretches a section of an object between two planes along an object axis");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelLocalStretchCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        if (LocalStretchEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = LocalStretchEdit.Apply(cur, req);
        return ModelEditCommit.Finish(request, context, session, cur, r, req.OwnedPath);
    }
}

/// <summary>
/// <c>project-local-stretch</c>（本库新增命令）：工程权威上的局部拉伸，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 + <c>objectId</c>、<c>stretch</c>；写法同
/// <c>project-convert-units</c>（内联）。
/// </summary>
internal sealed class ProjectLocalStretchCommand : IWorkerCommand
{
    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "objectId", "stretch"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(LocalStretchEdit.ProjectCommand, "stretches a section of an object of a SliceCore project authority along an object axis");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectLocalStretchCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Inline(request, context, () => Handle(request));
        return true;
    }

    private static string Handle(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", LocalStretchEdit.ProjectShapeMessage);
        }

        if (ProjectContract.LocalStretchInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryUInt64(payload, "objectId", out ulong objectId, out typeError))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid || objectId == 0)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", LocalStretchEdit.ProjectShapeMessage);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        JsonElement stretch = ProjectGeomEditSupport.Element(payload, "stretch");
        return ProjectGeomEditSupport.Release(request, LocalStretchEdit.ProjectCommand)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => LocalStretchEdit.Project(state, facts, objectId, stretch));
    }
}
