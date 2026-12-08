using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>TCO input of the next slice: the switch matrix and factory table, with the switches the fallback turned off applied last, so a
    /// fallback re-slice really runs without them. Null when there is neither.</summary>
    internal async Task<TcoSliceRequest?> TcoRequestForSliceAsync(CancellationToken ct)
    {
        TcoSliceRequest? request = await BuildTcoSliceRequestAsync(ct);
        var fallback = TcoFallbackOverrides;
        // The lane tower is put away: outside debug mode every slice sends it off, also when there is no factory table, so a project
        // configuration that carries it on cannot turn it on.
        bool shelve = !TcoSwitches.DebugMode;
        if (fallback.IsEmpty && !shelve)
            return WithCalibration(WithTopInfillReorder(WithAutoGradients(request)));
        JsonObject overrides = request?.ConfigurationOverridesJson is { Length: > 0 } json
            ? JsonNode.Parse(json) as JsonObject ?? new JsonObject()
            : new JsonObject();
        foreach (var (key, value) in fallback)
            overrides[key] = value;
        if (shelve)
            foreach (var key in Tco.Switches.TcoSwitchMatrix.ShelvedSwitches)
                overrides[key] = "0";
        string merged = overrides.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        return WithCalibration(WithTopInfillReorder(WithAutoGradients(request is null ? new TcoSliceRequest(ConfigurationOverridesJson: merged, SessionId: SessionId)
                               : request with { ConfigurationOverridesJson = merged })));
    }
}
