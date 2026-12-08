using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-mesh-boolean</c>（本库新增命令）：模型模式的布尔运算面板（照 Bambu Studio <c>GLGizmoMeshBoolean</c>），写 owned 3MF 后换入；应答 <c>{sceneValidation, changed}</c>。
/// 原版没有对应的 Worker 命令（在界面里直接改模型）。次序照 <c>model-assemble</c>（<see cref="MeshBooleanEdit"/>）。
/// </summary>
internal sealed class ModelMeshBooleanCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(MeshBooleanEdit.Command, CommandHandling.Self, "document session: mesh boolean (union, intersection, difference) of parts or objects");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelMeshBooleanCommand());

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

        if (MeshBooleanEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = MeshBooleanEdit.Apply(cur, req);
        return ModelEditCommit.Finish(request, context, session, cur, r, req.OwnedPath);
    }
}

/// <summary>
/// <c>project-mesh-boolean</c>（本库新增命令）：工程权威上的布尔运算，<c>nativeRevision</c> +1。
/// 字段 = 工程编辑绑定五项 +
/// <c>operation</c>、<c>target</c>、<c>objectId</c>、<c>instanceId</c>、<c>a</c>、<c>b</c>、<c>keepOriginal</c>、<c>entityOnly</c>、<c>keepPaint</c>；写法同
/// <c>project-assemble</c>（内联）。
/// </summary>
internal sealed class ProjectMeshBooleanCommand : IWorkerCommand
{
    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "operation", "target", "objectId", "instanceId",
         "a", "b", "keepOriginal", "entityOnly", "keepPaint"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(MeshBooleanEdit.ProjectCommand, "mesh boolean (union, intersection, difference) of parts or objects of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectMeshBooleanCommand());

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
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project mesh boolean requires the exact authority binding and the boolean fields.");
        }

        if (ProjectContract.MeshBooleanInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project mesh boolean requires a valid authority binding.");
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        JsonElement E(string key) => ProjectGeomEditSupport.Element(payload, key);
        JsonElement operation = E("operation"), target = E("target"), objectId = E("objectId"), instanceId = E("instanceId"), a = E("a"), bList = E("b"),
            keep = E("keepOriginal"), entity = E("entityOnly"), paint = E("keepPaint");
        return ProjectGeomEditSupport.Release(request, MeshBooleanEdit.ProjectCommand)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => MeshBooleanEdit.Project(state, facts, operation, target, objectId, instanceId, a, bList, keep, entity, paint));
    }
}
