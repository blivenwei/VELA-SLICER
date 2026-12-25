using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>clear-model</c>：载荷必须是 <c>{}</c>；清空对象、盘记录与导入报告，保留配置与预设选择；应答无 data。</summary>
internal sealed class ClearModelCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("clear-model", CommandHandling.Self, "document session: clears SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ClearModelCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (!DocumentSessionHost.IsEmptyObject(request.Payload))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "clear-model takes no fields.");
            return true;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        DocumentState next = cur with { Objects = [], Plates = [], ImportReportJson = null, Origin = null, PlateIndex = 0, AssemblyJson = null, Assembly = null, ExplosionPlan = null };
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return true;
        }

        if (!session.TryCommit(cur.Revision, next, out _))
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null);
        return true;
    }
}
