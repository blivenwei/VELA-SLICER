using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-invalidate-cut</c>（本库新增命令）：模型模式解除切割关联（右键菜单 Invalidate cut info），写 owned 3MF 后换入；应答 <c>{sceneValidation, changed}</c>。
/// 原版没有对应的 Worker 命令（在界面里直接改）。次序照 <c>model-delete</c>（<see cref="CutInfoEdit"/>）。
/// </summary>
internal sealed class ModelInvalidateCutCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(CutInfoEdit.Command, CommandHandling.Self, "document session: invalidates the cut information of a cut object and its cut siblings");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelInvalidateCutCommand());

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

        if (CutInfoEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = CutInfoEdit.Apply(cur, req.ObjectIndex);
        return ModelEditCommit.Finish(request, context, session, cur, r, req.OwnedPath);
    }
}

/// <summary>
/// <c>project-invalidate-cut</c>（本库新增命令）：工程权威上解除切割关联，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 + <c>objectId</c>；写法同 <c>project-delete</c>（内联）。
/// </summary>
internal sealed class ProjectInvalidateCutCommand : IWorkerCommand
{
    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "objectId"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(CutInfoEdit.ProjectCommand, "invalidates the cut information of a cut object of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectInvalidateCutCommand());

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
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project invalidate cut requires the exact authority binding and objectId.");
        }

        if (ProjectContract.InvalidateCutInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project invalidate cut requires a valid authority binding.");
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        JsonElement objectId = ProjectGeomEditSupport.Element(payload, "objectId");
        return ProjectGeomEditSupport.Release(request, CutInfoEdit.ProjectCommand)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => CutInfoEdit.Project(state, facts, objectId));
    }
}
