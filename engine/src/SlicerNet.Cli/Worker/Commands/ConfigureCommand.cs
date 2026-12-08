using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>configure</c>：<c>configuration</c> 作为补丁叠加到会话配置上，全有或全无；被拒时会话不变。</summary>
internal sealed class ConfigureCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("configure", CommandHandling.Self, "document session: patches SliceCore's session configuration");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ConfigureCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (!request.HasPayload("configuration", out JsonElement patch) || patch.ValueKind != JsonValueKind.Object)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "configure requires a configuration object.");
            return true;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        // 留存作业在应用补丁之前释放：被拒的 configure 同样释放（同原版）。
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        ConfigPatchResult r = SessionConfig.ApplyPatch(cur.Config, patch);
        if (r.Config is null)
        {
            DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        if (!ReferenceEquals(r.Config, cur.Config) && !session.TryCommit(cur.Revision, cur with { Config = r.Config }, out _))
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null);
        return true;
    }
}
