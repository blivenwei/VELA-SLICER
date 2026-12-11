using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>bed-type-check</c>：模型模式的热床与耗材即时检查（<see cref="SessionBedTypeCheck"/>，D-BED-001 §5）。载荷 <c>plate</c> 为当前盘的 0 起序号（缺省 0）；
/// 应答 <c>{refusal, notes, blockedPlates}</c>。只读，不改会话。</summary>
internal sealed class BedTypeCheckCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("bed-type-check", CommandHandling.Self, "document session: plate type vs filament check (refusal and notes) without slicing");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new BedTypeCheckCommand());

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

        int plate = 0;
        if (request.Payload.ValueKind == JsonValueKind.Object && request.Payload.TryGetProperty("plate", out JsonElement p) && p.ValueKind != JsonValueKind.Null)
        {
            if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out plate) || plate < 0)
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "plate must be a non-negative integer");
                return true;
            }
        }

        DocumentState state = DocumentSessionHost.Session.Current;
        SessionBedTypeCheck.Outcome outcome = SessionBedTypeCheck.Model(state, plate);
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => SessionBedTypeCheck.Write(w, outcome, project: false));
        return true;
    }
}
