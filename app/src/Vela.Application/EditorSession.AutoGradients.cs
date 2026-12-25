using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>The "auto generate gradients" preference (off by default): on, the engine generates every pairwise mixed filament row and
/// opens projects saved with such rows. A project keeps the value it was opened with; a slice carries it as the SliceCore host switch
/// <see cref="AutoGradientsOverrideKey"/> (no switch line, no upload gate).</summary>
public sealed partial class EditorSession
{
    public const string AutoGradientsOverrideKey = "u1tco_auto_generate_gradients";
    public const string AutoGradientsRefusalText = "Persisted automatic mixed recipes";

    public Func<bool>? AutoGenerateGradientsSource { get; set; }
    public bool AutoGenerateGradients => AutoGenerateGradientsSource?.Invoke() ?? false;

    // The value each opened project archive copy was opened with: a Worker recovery reopens the copy with it, a project slice sends it.
    // Guarded by sceneGate like projectOpenRules.
    private readonly Dictionary<string,bool> projectOpenAutoGradients=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    internal bool? ProjectOpenAutoGradientsOf(string? ownedPath)=>ownedPath is not null&&projectOpenAutoGradients.TryGetValue(ownedPath,out var value)?value:null;

    // The value the current model document was imported with (-1: none yet, the preference): the engine keeps it with the document and
    // shows the automatic mixed rows by it (D-MIX-008), so re-imports after a Worker restart and model slices send the same value.
    private int modelOpenAutoGradients = -1;
    internal bool ModelAutoGradients => Volatile.Read(ref modelOpenAutoGradients) is var value and >= 0 ? value == 1 : AutoGenerateGradients;

    private TcoSliceRequest? WithAutoGradients(TcoSliceRequest? request)
    {
        var snapshot = Document.Snapshot();
        var on = snapshot.ProjectAuthority is not null ? ProjectOpenAutoGradientsOf(snapshot.KernelInputPath) ?? false : ModelAutoGradients;
        if (!on) return request;
        JsonObject overrides = request?.ConfigurationOverridesJson is { Length: > 0 } json
            ? JsonNode.Parse(json) as JsonObject ?? new JsonObject()
            : new JsonObject();
        overrides[AutoGradientsOverrideKey] = "1";
        var merged = overrides.ToJsonString();
        return request is null ? new TcoSliceRequest(ConfigurationOverridesJson: merged, SessionId: SessionId)
                               : request with { ConfigurationOverridesJson = merged };
    }
}
