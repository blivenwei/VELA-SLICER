using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

// A slot of a complete project takes another filament preset; its global-layer edits are reapplied or dropped.
public sealed partial class EditorSession
{
    // Project options and the preset names are not the slot's filament settings.
    internal static readonly HashSet<string> SlotProjectKeys = new(StringComparer.Ordinal)
    {
        "filament_colour", "filament_multi_colors", "filament_colour_mode", "filament_colour_type", "filament_multi_colour",
        "filament_map", "filament_volume_map", "filament_settings_id", "filament_ids"
    };

    /// <summary>Slot <paramref name="slot"/> takes filament preset <paramref name="preset"/>; with <paramref name="keepEdits"/> its
    /// global-layer edits are reapplied on it, else dropped. Undo/redo restore native snapshots.</summary>
    public Task<KernelResult> SetProjectFilamentPresetAsync(int slot, string preset, bool keepEdits, CancellationToken ct = default) =>
        ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var names = SlotPresets(authority);
            if (slot < 0 || slot >= names.Count) return (null, null, new(ErrorCode.InvalidArgument, "Filament slot outside the project."));
            if (string.IsNullOrWhiteSpace(preset)) return (null, null, new(ErrorCode.InvalidArgument, "A filament preset name is required."));
            if (names[slot] == preset) return (null, null, new(ErrorCode.Success));
            return ("project-filament-preset", new ProjectFilamentPresetInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), slot, preset, ProjectUserPresetDirectory, keepEdits), null);
        }, rebaseline: true, ct);

    /// <summary>Slot <paramref name="slot"/> takes its current preset again with its edits kept, so a user preset whose file
    /// changed (a calibration written back) gives the project its new values. No short cut for the same name.</summary>
    public Task<KernelResult> RefreshProjectFilamentPresetAsync(int slot, CancellationToken ct = default) =>
        ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var names = SlotPresets(authority);
            if (slot < 0 || slot >= names.Count) return (null, null, new(ErrorCode.InvalidArgument, "Filament slot outside the project."));
            if (string.IsNullOrWhiteSpace(names[slot])) return (null, null, new(ErrorCode.InvalidArgument, "A filament preset name is required."));
            return ("project-filament-preset", new ProjectFilamentPresetInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), slot, names[slot], ProjectUserPresetDirectory, KeepEdits: true), null);
        }, rebaseline: true, ct);

    /// <summary>Slot <paramref name="slot"/> takes its current preset again from the file, edits kept or dropped (no same-name short cut).</summary>
    public Task<KernelResult> ReloadProjectFilamentPresetAsync(int slot, bool keepEdits, CancellationToken ct = default) =>
        ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var names = SlotPresets(authority);
            if (slot < 0 || slot >= names.Count) return (null, null, new(ErrorCode.InvalidArgument, "Filament slot outside the project."));
            if (string.IsNullOrWhiteSpace(names[slot])) return (null, null, new(ErrorCode.InvalidArgument, "A filament preset name is required."));
            return ("project-filament-preset", new ProjectFilamentPresetInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), slot, names[slot], ProjectUserPresetDirectory, keepEdits), null);
        }, rebaseline: true, ct);

    /// <summary>True when the engine declares <see cref="ProjectUserFilament.Capability"/> and takes user filament presets in a
    /// project.</summary>
    public bool ProjectUserFilamentSupported =>
        SliceCore is { } core && core.Commands.TryGetValue(ProjectUserFilament.Capability, out var handling) && handling is "self" or "partial";

    /// <summary>The user preset folder sent with project-open / project-filament-preset: only to an engine that takes it.</summary>
    internal string? ProjectUserPresetDirectory => ProjectUserFilamentSupported ? UserPresetDirectory : null;

    private async Task<KernelResult<ProjectReadAuthority>> RequestProjectFilamentPresetAsync(ProjectReadAuthority authority, long expectedSceneRevision,
        int slot, string preset, bool keepEdits)
    {
        var request = new ProjectFilamentPresetInput(SessionId, authority.AuthorityId, authority.NativeRevision,
            expectedSceneRevision, checked(expectedSceneRevision + 1), slot, preset, ProjectUserPresetDirectory, keepEdits);
        var response = await worker.RequestAsync("project-filament-preset", request, lifetime.Token);
        if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
        var configured = response.Data?.Deserialize<ProjectWorkerConfigured>(WorkerProtocol.JsonOptions)
            ?? throw new JsonException("project-filament-preset omitted its authority.");
        return new(ErrorCode.Success, authority.Rebind(configured));
    }

    internal static IReadOnlyList<string> SlotPresets(ProjectReadAuthority authority)
    {
        var active = authority.Plates.Single(x => x.EntityId == authority.ActivePlateId);
        using var config = JsonDocument.Parse(active.ConfigurationJson);
        return config.RootElement.TryGetProperty("filament_settings_id", out var ids) && ids.ValueKind == JsonValueKind.String
            ? ids.GetString()!.Split(';').Select(x => x.Trim().Trim('"')).ToArray() : [];
    }

    /// <summary>True when the global layer edits a filament setting of <paramref name="slot"/> (project options and preset names
    /// excluded). Decides whether a preset change asks Keep / Discard first.</summary>
    internal static bool ProjectSlotHasEdits(SceneSnapshot snapshot, int slot, IReadOnlySet<string>? filamentKeys = null, IReadOnlySet<string>? stringKeys = null,
        bool unmatchedIsEdit = false)
    {
        if (snapshot.ProjectAuthority is not { } authority || JsonNode.Parse(authority.GlobalOverridesJson) is not JsonObject layer || layer.Count == 0) return false;
        var count = SlotPresets(authority).Count;
        var baseline = snapshot.PresetBaselineJson is { } json ? JsonNode.Parse(json) as JsonObject : null;
        foreach (var (key, value) in layer)
        {
            if (SlotProjectKeys.Contains(key) || value is not JsonValue v || !v.TryGetValue<string>(out var text)) continue;
            // Process edits are not slot edits: native drop_layer_slot only drops filament options. Without the schema every key counts.
            if (filamentKeys is not null && !filamentKeys.Contains(key)) continue;
            // One value is broadcast to every slot natively; expand it before comparing.
            var strings = stringKeys?.Contains(key) == true;
            var slots = Broadcast(SlotValues(text, strings), count);
            // Items that cannot be matched to the slots count as edited (ask once too often rather than drop an edit without asking).
            if (slots is null || slot >= slots.Length) { if (filamentKeys is not null || unmatchedIsEdit) return true; continue; }
            var opened = baseline?[key] is JsonValue b && b.TryGetValue<string>(out var baseText) ? Broadcast(SlotValues(baseText, strings), count) : null;
            if (opened is null || opened[slot] != slots[slot]) return true;
        }
        return false;
        // Native serializes string vectors with ';' (items quoted when they hold a ';', quote-aware here) and numeric vectors with ','.
        static string[] SlotValues(string text, bool strings) => strings || text.Contains('"') ? PresetEdits.Items(text, strings: true) : text.Split(text.Contains(';') ? ';' : ',');
        static string[]? Broadcast(string[] values, int count) => values.Length == count ? values : values.Length == 1 && count > 1 ? Enumerable.Repeat(values[0], count).ToArray() : null;
    }

    /// <summary><see cref="ProjectSlotHasEdits"/> with the filament options of the edited keys from the native schema; a schema
    /// that cannot be read leaves every key counted.</summary>
    public async Task<bool> ProjectSlotHasEditsAsync(int slot, CancellationToken ct = default)
    {
        var snapshot = Document.Snapshot();
        if (snapshot.ProjectAuthority is not { } authority || JsonNode.Parse(authority.GlobalOverridesJson) is not JsonObject layer || layer.Count == 0) return false;
        var schema = await GetOptionSchemaAsync(layer.Select(x => x.Key).ToArray(), ct);
        if (!schema.IsSuccess) return ProjectSlotHasEdits(snapshot, slot, unmatchedIsEdit: true);
        var keys = schema.Value!.Where(x => x.VectorScope == "filament").Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var strings = schema.Value!.Where(x => x.VectorScope == "filament" && x.Type == "string").Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        return ProjectSlotHasEdits(snapshot, slot, keys, strings);
    }

    internal static IReadOnlyList<(int Slot, string Preset)> ProjectSlotPresetDiff(ProjectReadAuthority from, ProjectReadAuthority to)
    {
        var now = SlotPresets(from); var target = SlotPresets(to);
        if (now.Count != target.Count) return [];
        return Enumerable.Range(0, target.Count).Where(i => now[i] != target[i] && target[i].Length != 0).Select(i => (i, target[i])).ToArray();
    }
}
