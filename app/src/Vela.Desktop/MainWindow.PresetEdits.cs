using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// Lix shows a selected preset that was changed with the modified prefix and takes it off again when a name is read. Which preset
// a changed key belongs to comes from the native option schema.
public sealed partial class MainWindow
{
    private readonly Dictionary<string, string?> presetOwners = new(StringComparer.Ordinal);
    private readonly HashSet<string> presetStringVectors = new(StringComparer.Ordinal);
    private Task? presetOwnerLoad;
    internal Task? PresetOwnerLoad => presetOwnerLoad;

    internal static string ModifiedPrefix => LocalText.Get("*") + " ";
    internal static string ModifiedLabel(string name, bool modified) => modified ? ModifiedPrefix + name : name;
    internal static string WithoutModifiedPrefix(string label) => label.StartsWith(ModifiedPrefix, StringComparison.Ordinal) ? label[ModifiedPrefix.Length..] : label;

    internal PresetEdits CurrentPresetEdits(SceneSnapshot snapshot)
    {
        // One computation per document state and owner set: a sidebar rebuild asks once per row.
        var layerJson = snapshot.ProjectAuthority?.GlobalOverridesJson;
        if (presetEditsCache is { } cached && ReferenceEquals(cached.Configuration, snapshot.ConfigurationJson)
            && ReferenceEquals(cached.Baseline, snapshot.PresetBaselineJson) && ReferenceEquals(cached.Layer, layerJson) && cached.Owners == presetOwners.Count)
            return cached.Edits;
        IReadOnlySet<string>? layer = layerJson is null ? null
            : System.Text.Json.Nodes.JsonNode.Parse(layerJson) is System.Text.Json.Nodes.JsonObject o ? o.Select(x => x.Key).ToHashSet(StringComparer.Ordinal) : null;
        var changed = PresetEdits.ChangedKeys(snapshot.ConfigurationJson, snapshot.PresetBaselineJson, layer);
        var missing = changed.Where(k => !presetOwners.ContainsKey(k)).ToArray();
        if (missing.Length != 0 && presetOwnerLoad is not { IsCompleted: false } && !closing) presetOwnerLoad = LoadPresetOwnersAsync(missing);
        var edits = changed.Count == 0 ? PresetEdits.None
            : PresetEdits.Of(snapshot.ConfigurationJson, snapshot.PresetBaselineJson, presetOwners, FilamentSlots.Count(snapshot.ConfigurationJson), layer, presetStringVectors, SlotEdits(snapshot));
        // Owners still to be read (or a read that failed) leave nothing cached: the next rebuild asks again.
        presetEditsCache = missing.Length == 0 ? (snapshot.ConfigurationJson, snapshot.PresetBaselineJson, layerJson, presetOwners.Count, edits) : null;
        return edits;
    }
    private (string Configuration, string? Baseline, string? Layer, int Owners, PresetEdits Edits)? presetEditsCache;

    private static IReadOnlyList<bool>? SlotEdits(SceneSnapshot snapshot) =>
        snapshot.ProjectAuthority?.Summary is { ValueKind: System.Text.Json.JsonValueKind.Object } summary && summary.TryGetProperty("slotEdits", out var edits)
        && edits.ValueKind == System.Text.Json.JsonValueKind.Array && edits.EnumerateArray().All(x => x.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            ? edits.EnumerateArray().Select(x => x.GetBoolean()).ToArray() : null;

    private async Task LoadPresetOwnersAsync(IReadOnlyList<string> keys)
    {
        KernelResult<IReadOnlyList<OptionDefinition>> result;
        try { result = await (OptionSchemaSource ?? (k => editor.GetOptionSchemaAsync(k)))(keys); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, null, ex.Message); }
        if (closing || !result.IsSuccess) return;
        var known = result.Value!.ToDictionary(x => x.Key, x => x.Preset, StringComparer.Ordinal);
        foreach (var definition in result.Value!.Where(x => x.IsVector && x.Type == "string")) presetStringVectors.Add(definition.Key);
        foreach (var key in keys) presetOwners[key] = known.GetValueOrDefault(key);
        PostRefreshScene();
    }
}
