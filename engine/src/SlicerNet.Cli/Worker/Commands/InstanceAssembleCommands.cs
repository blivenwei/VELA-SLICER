using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-instances-to-objects</c>（本库新增命令）：模型模式把实例拆成独立对象（右键实例菜单），写 owned 3MF 后换入；应答 <c>{sceneValidation, changed}</c>。
/// 原版没有对应的 Worker 命令（在界面里直接改）。次序照 <c>model-delete</c>，拆分见 <see cref="InstanceSplitEdit"/>。
/// </summary>
internal sealed class ModelInstancesToObjectsCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(InstanceSplitEdit.Command, CommandHandling.Self, "document session: sets instances of an object as individual objects");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelInstancesToObjectsCommand());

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

        if (InstanceSplitEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = InstanceSplitEdit.Apply(cur, req.ObjectIndex, req.Instances);
        return ModelEditCommit.Finish(request, context, session, cur, r, req.OwnedPath);
    }
}

/// <summary>
/// <c>project-instances-to-objects</c>（本库新增命令）：工程权威上把实例拆成独立对象，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 +
/// <c>objectId</c>、<c>instanceIds</c>；写法同 <c>project-delete</c>（内联）。
/// </summary>
internal sealed class ProjectInstancesToObjectsCommand : IWorkerCommand
{
    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "objectId", "instanceIds"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(InstanceSplitEdit.ProjectCommand, "sets instances of an object of a SliceCore project authority as individual objects");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectInstancesToObjectsCommand());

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
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project instance split requires the exact authority binding, objectId and instanceIds.");
        }

        if (ProjectContract.InstancesToObjectsInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project instance split requires a valid authority binding.");
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        JsonElement objectId = ProjectGeomEditSupport.Element(payload, "objectId");
        JsonElement instanceIds = ProjectGeomEditSupport.Element(payload, "instanceIds");
        return ProjectGeomEditSupport.Release(request, InstanceSplitEdit.ProjectCommand)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => InstanceSplitEdit.Project(state, facts, objectId, instanceIds));
    }
}

/// <summary>
/// <c>model-assemble</c>（本库新增命令）：模型模式把选中的对象 / 实例合并为一个多零件对象（右键多选菜单 Assemble），写 owned 3MF 后换入；
/// 应答 <c>{sceneValidation, changed}</c>，新对象在列表末尾。原版没有对应的 Worker 命令（在界面里直接改）。次序照 <c>model-delete</c>，合并见 <see cref="AssembleEdit"/>。
/// </summary>
internal sealed class ModelAssembleCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(AssembleEdit.Command, CommandHandling.Self, "document session: assembles selected objects or instances into one multi-part object");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelAssembleCommand());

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

        if (AssembleEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = AssembleEdit.Apply(cur, req.Targets, req.Name);
        return ModelEditCommit.Finish(request, context, session, cur, r, req.OwnedPath);
    }
}

/// <summary>
/// <c>project-assemble</c>（本库新增命令）：工程权威上的合并，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 + <c>targets</c>、<c>name</c>；写法同 <c>project-delete</c>（内联）。
/// </summary>
internal sealed class ProjectAssembleCommand : IWorkerCommand
{
    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "targets", "name"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(AssembleEdit.ProjectCommand, "assembles objects or instances of a SliceCore project authority into one multi-part object");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectAssembleCommand());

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
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project assemble requires the exact authority binding, targets and name.");
        }

        if (ProjectContract.AssembleInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project assemble requires a valid authority binding.");
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        JsonElement targets = ProjectGeomEditSupport.Element(payload, "targets");
        JsonElement name = ProjectGeomEditSupport.Element(payload, "name");
        return ProjectGeomEditSupport.Release(request, AssembleEdit.ProjectCommand)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => AssembleEdit.Project(state, facts, targets, name));
    }
}
