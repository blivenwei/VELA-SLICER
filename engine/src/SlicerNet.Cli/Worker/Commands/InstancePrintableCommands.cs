using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-instance-printable</c>（本库新增命令）：模型模式把实例置为可打印或不可打印，写 owned 3MF 后换入；应答 <c>{sceneValidation, changed}</c>。
/// 原版没有对应的 Worker 命令（在界面里直接改）。次序照 <c>model-delete</c>（<see cref="InstancePrintableEdit"/>）。值都不变时不写文件、不提交，回成功（<c>changed: false</c>）。
/// </summary>
internal sealed class ModelInstancePrintableCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(InstancePrintableEdit.Command, CommandHandling.Self, "document session: sets instances printable or not printable");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelInstancePrintableCommand());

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

        if (InstancePrintableEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = InstancePrintableEdit.Apply(cur, req.Targets, req.Printable, out bool changed);
        if (!r.Succeeded)
        {
            DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        if (!changed)
        {
            Succeeded(request, context, cur, changed: false);
            return true;
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return true;
        }

        // 换入之前写 owned 3MF（G4）：写失败回 IoError，状态不变，写出器不留文件。
        if (DocumentSessionHost.WriteOwned(r.State!, req.OwnedPath, System.Threading.CancellationToken.None, out _, out DocumentSessionHost.OwnedRegistration? written) is { } writeFailed)
        {
            DocumentSessionHost.Reply(request, context, "IoError", writeFailed);
            return true;
        }

        if (!session.TryCommit(cur.Revision, r.State!, out DocumentState committed))
        {
            DocumentSessionHost.DiscardOwned(written!); // 未发布：撤销登记并删文件（G4）
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        Succeeded(request, context, committed, changed: true, written);
        return true;
    }

    private static void Succeeded(WorkerRequest request, WorkerCommandContext context, DocumentState state, bool changed,
        DocumentSessionHost.OwnedRegistration? written = null) =>
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written?.WriteSha(w);
            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, state);
            w.WriteBoolean("changed", changed);
            w.WriteEndObject();
        });
}

/// <summary>
/// <c>project-instance-printable</c>（本库新增命令）：工程权威上把实例置为可打印或不可打印，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 +
/// <c>targets</c>、<c>printable</c>；写法同 <c>project-delete</c>（内联）。
/// </summary>
internal sealed class ProjectInstancePrintableCommand : IWorkerCommand
{
    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "targets", "printable"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(InstancePrintableEdit.ProjectCommand, "sets instances of a SliceCore project authority printable or not printable");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectInstancePrintableCommand());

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
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project printable edit requires the exact authority binding, targets and printable.");
        }

        if (ProjectContract.InstancePrintableInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project printable edit requires a valid authority binding.");
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        JsonElement targets = ProjectGeomEditSupport.Element(payload, "targets");
        JsonElement printable = ProjectGeomEditSupport.Element(payload, "printable");
        return ProjectGeomEditSupport.Release(request, InstancePrintableEdit.ProjectCommand)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => InstancePrintableEdit.Project(state, facts, targets, printable));
    }
}
