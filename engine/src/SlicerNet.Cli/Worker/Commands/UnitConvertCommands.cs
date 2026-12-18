using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-convert-units</c>（本库新增命令）：模型模式单位换算（右键菜单 Convert from / Restore to inches / meters），写 owned 3MF 后换入；应答 <c>{sceneValidation, changed}</c>。
/// 原版没有对应的 Worker 命令（在界面里直接改）。次序照 <c>model-delete</c>（<see cref="UnitConvertEdit"/>）。
/// </summary>
internal sealed class ModelConvertUnitsCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(UnitConvertEdit.Command, CommandHandling.Self, "document session: converts selected objects or parts from / to inches or meters");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelConvertUnitsCommand());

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

        if (UnitConvertEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = UnitConvertEdit.Apply(cur, req.Conversion, req.Targets);
        return ModelEditCommit.Finish(request, context, session, cur, r, req.OwnedPath);
    }
}

/// <summary><c>project-convert-units</c>（本库新增命令）：工程权威上的单位换算，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 +
/// <c>conversion</c>、<c>targets</c>；写法同 <c>project-delete</c>（内联）。</summary>
internal sealed class ProjectConvertUnitsCommand : IWorkerCommand
{
    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "conversion", "targets"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(UnitConvertEdit.ProjectCommand, "converts objects or parts of a SliceCore project authority from / to inches or meters");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectConvertUnitsCommand());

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
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project unit conversion requires the exact authority binding, conversion and targets.");
        }

        if (ProjectContract.ConvertUnitsInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project unit conversion requires a valid authority binding.");
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        JsonElement conversion = ProjectGeomEditSupport.Element(payload, "conversion");
        JsonElement targets = ProjectGeomEditSupport.Element(payload, "targets");
        return ProjectGeomEditSupport.Release(request, UnitConvertEdit.ProjectCommand)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => UnitConvertEdit.Project(state, facts, conversion, targets));
    }
}

/// <summary>
/// 单位换算与解除切割关联的模型模式收尾（同 <c>model-delete</c>）：编辑失败照回；释放上游作业（失败回 Busy）→ 写 owned 3MF（写失败回 IoError，状态不变）→
/// 换入（一次提交；被并发修改时撤销 owned 登记并回 Busy）→ 应答 <c>{sceneValidation, changed: true}</c>。
/// </summary>
internal static class ModelEditCommit
{
    public static bool Finish(WorkerRequest request, WorkerCommandContext context, DocumentSession session, DocumentState cur, SessionOutcome r, string ownedPath)
    {
        if (!r.Succeeded)
        {
            DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return true;
        }

        if (DocumentSessionHost.WriteOwned(r.State!, ownedPath, System.Threading.CancellationToken.None, out _, out DocumentSessionHost.OwnedRegistration? written) is { } writeFailed)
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

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written!.WriteSha(w);
            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, committed);
            w.WriteBoolean("changed", true);
            w.WriteEndObject();
        });
        return true;
    }
}
