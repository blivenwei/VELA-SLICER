using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>scene</c>：应答 data 为场景摘要（应用形状）。</summary>
internal sealed class SceneCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("scene", CommandHandling.Self, "document session: scene summary from SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new SceneCommand());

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

        byte[] summary = SceneSummaryWriter.Write(DocumentSessionHost.Session.Current);
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => w.WriteRawValue(summary));
        return true;
    }
}
