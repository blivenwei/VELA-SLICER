using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>layer-height-model</c>：可变层高工具（自适应 / 平滑 / 清除）在会话中改一个对象的层高曲线，写 owned 3MF 后换入；应答无数据。
/// 检查次序照原版 Worker〔RC2 WorkerHost.LayerHeightTools.cs〕：载荷形状错回无消息的 InvalidArgument；曲线核对见 <see cref="LayerHeightEdit"/>。
/// </summary>
internal sealed class LayerHeightModelCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("layer-height-model", CommandHandling.Self, "document session: variable layer height (adaptive / smooth / reset) in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new LayerHeightModelCommand());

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

        if (!LayerHeightEdit.TryParse(request.Payload, out int objectIndex, out double quality, out int smoothing, out bool reset, out string? path))
        {
            DocumentSessionHost.ReplyWithoutMessage(request, context, "InvalidArgument"); // 原版 Reply 不带消息
            return true;
        }

        if (LayerHeightEdit.NewOwnedPath(path!) is not string ownedPath)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", LayerHeightEdit.OwnedMessage);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = LayerHeightEdit.Apply(cur, objectIndex, quality, smoothing, reset);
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
        if (DocumentSessionHost.WriteOwned(r.State!, ownedPath, System.Threading.CancellationToken.None, out _, out DocumentSessionHost.OwnedRegistration? written) is { } writeFailed)
        {
            DocumentSessionHost.Reply(request, context, "IoError", writeFailed);
            return true;
        }

        if (!session.TryCommit(cur.Revision, r.State!, out _))
        {
            DocumentSessionHost.DiscardOwned(written!); // 未发布：撤销登记并删文件（G4）
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written!.WriteSha(w);
            w.WriteEndObject();
        });
        return true;
    }
}
