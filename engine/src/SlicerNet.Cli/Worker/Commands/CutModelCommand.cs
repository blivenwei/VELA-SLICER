using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>cut-model</c>：平面切割一个对象（保留上半 / 下半、切面落床），写 owned 3MF 后换入；应答 <c>{sceneValidation}</c>。
/// 检查次序照原版 Worker〔RC2 WorkerHost.ModelCut.cs〕，切割见 <see cref="CutModelEdit"/>。带涂色的对象回 Unsupported（涂色重投未移植）。
/// </summary>
internal sealed class CutModelCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("cut-model", CommandHandling.Self, "document session: planar cut with caps in SliceCore's session (painted objects unsupported)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new CutModelCommand());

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

        if (CutModelEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = CutModelEdit.Apply(cur, req);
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
