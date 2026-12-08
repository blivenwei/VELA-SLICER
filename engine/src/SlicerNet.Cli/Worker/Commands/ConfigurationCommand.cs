using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>configuration</c>：应答 data 为扁平配置 <c>{键: 原版序列化文本}</c>，不含标定键；同一状态多次读回逐字节相同，并能原样交回 <c>configure</c>。</summary>
internal sealed class ConfigurationCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("configuration", CommandHandling.Self, "document session: configuration from SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ConfigurationCommand());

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

        byte[] json = DocumentSessionHost.Session.Current.Config.ToJson();
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => w.WriteRawValue(json));
        return true;
    }
}
