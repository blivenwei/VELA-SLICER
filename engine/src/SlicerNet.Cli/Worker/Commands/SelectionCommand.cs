using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>selection</c>：读回上一次成功的 <c>select-presets</c> 的选择元数据；还没有成功的选择时 data 为 JSON null。只读，不看 payload；工程模式回 Unsupported。</summary>
internal sealed class SelectionCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("selection", CommandHandling.Self, "document session: SliceCore's last preset selection");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new SelectionCommand());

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

        DocumentState cur = DocumentSessionHost.Session.Current;
        if (cur.Mode == DocumentMode.Project)
        {
            DocumentSessionHost.Reply(request, context, "Unsupported", "selection is a model-mode command.");
            return true;
        }

        string? resolved = cur.Presets?.ResolvedJson;
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            if (resolved is null)
            {
                w.WriteNullValue();
            }
            else
            {
                w.WriteRawValue(resolved, skipInputValidation: true);
            }
        });
        return true;
    }
}
