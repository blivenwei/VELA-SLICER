using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-delete</c>：模型模式删除选中的对象 / 实例 / 部件，写 owned 3MF 后换入；应答 <c>{sceneValidation}</c>。
/// 原版没有对应的 Worker 命令（在界面里直接改模型）；检查次序照 <c>geometry-tools</c>，删除见 <see cref="ModelDeleteEdit"/>。
/// </summary>
internal sealed class ModelDeleteCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(ModelDeleteEdit.Command, CommandHandling.Self, "document session: deletes selected objects, instances or parts in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelDeleteCommand());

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

        if (ModelDeleteEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = ModelDeleteEdit.Apply(cur, req.Targets);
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

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written!.WriteSha(w);
            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, committed);
            w.WriteEndObject();
        });
        return true;
    }
}
