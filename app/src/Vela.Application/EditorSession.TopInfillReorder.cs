using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>Top surface line reorder (as Snapmaker Orca v2.4.2-alpha, always on there). SliceCore ports it behind its own host switch
/// <see cref="TopInfillReorderOverrideKey"/> (off by default). The desktop shows the preference only in debug mode, but the stored
/// value alone decides. Not a TCO switch: no switch line, no upload gate.</summary>
public sealed partial class EditorSession
{
    public const string TopInfillReorderOverrideKey = "u1tco_top_infill_reorder";

    public Func<bool>? TopInfillReorderSource { get; set; }
    public bool TopInfillReorder => TopInfillReorderSource?.Invoke() ?? false;

    private TcoSliceRequest? WithTopInfillReorder(TcoSliceRequest? request) => TopInfillReorder ? AddTopInfillReorder(request, SessionId) : request;

    internal static TcoSliceRequest AddTopInfillReorder(TcoSliceRequest? request, Guid sessionId)
    {
        JsonObject overrides = request?.ConfigurationOverridesJson is { Length: > 0 } json
            ? JsonNode.Parse(json) as JsonObject ?? new JsonObject()
            : new JsonObject();
        overrides[TopInfillReorderOverrideKey] = "1";
        var merged = overrides.ToJsonString();
        return request is null ? new TcoSliceRequest(ConfigurationOverridesJson: merged, SessionId: sessionId)
                               : request with { ConfigurationOverridesJson = merged };
    }
}
