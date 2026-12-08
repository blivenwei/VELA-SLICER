using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application.Tco.Switches;

public interface ITcoSwitchCatalogSource
{
    Task<KernelResult<TcoSwitchCatalog>> GetSwitchesAsync(CancellationToken cancellationToken);
}

/// <summary>Worker command that forwards tco_get_switches (request <c>{}</c>, reply data <c>{"switches": [...]}</c>). The Worker does not
/// implement it yet; until it does, the request is refused locally and no switch is written.</summary>
public static class TcoSwitchCommands
{
    public const string GetSwitches = "tco-switches";
}

internal sealed class WorkerTcoSwitchCatalogSource(Func<WorkerClient> currentWorker) : ITcoSwitchCatalogSource
{
    // Resolved per call: Worker recovery switches the session's Worker.
    private WorkerClient worker => currentWorker();

    public async Task<KernelResult<TcoSwitchCatalog>> GetSwitchesAsync(CancellationToken ct)
    {
        var response = await worker.RequestAsync(TcoSwitchCommands.GetSwitches, new { }, ct).ConfigureAwait(false);
        if (response.ErrorCode != ErrorCode.Success)
            return new(response.ErrorCode, null, response.ErrorCode == ErrorCode.InvalidArgument && response.Message is null
                ? "Worker does not expose " + TcoSwitchCommands.GetSwitches + " (tco_get_switches) yet." : response.Message);
        if (response.Data is not { } data || data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("switches", out var switches))
            return new(ErrorCode.ProtocolMismatch, null, TcoSwitchCommands.GetSwitches + " reply has no switches array.");
        return TcoSwitchCatalog.Parse(switches);
    }
}

/// <summary>Fixed list, for tests and snapshots only (never the runtime source).</summary>
public sealed class StaticTcoSwitchCatalogSource(TcoSwitchCatalog catalog) : ITcoSwitchCatalogSource
{
    public Task<KernelResult<TcoSwitchCatalog>> GetSwitchesAsync(CancellationToken cancellationToken)
        => Task.FromResult(new KernelResult<TcoSwitchCatalog>(ErrorCode.Success, catalog));
}
