using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Vela.Application;

/// <summary>A wipe tower SliceCore moved off the objects, or, <paramref name="OutOfBed"/>, back inside the printable area, or,
/// <paramref name="ForToolhead"/>, away so the toolhead does not hit the model on a lowered "No sparse layers" tower: the plate
/// vector index and the configured and new tower corner (mm).</summary>
public sealed record TowerRelocation(int Plate, double FromX, double FromY, double X, double Y, bool OutOfBed = false, bool ForToolhead = false);

// When the configured tower would be refused SliceCore slices with it moved to the nearest clear spot and reports the slice reply's
// "towerRelocation". A model-mode slice writes it back to the project and keeps the slice as the plate's result (its G-code used
// exactly that position); a complete-project slice only reports it.
public sealed partial class EditorSession
{
    private readonly Lock towerRelocationGate = new();
    private (Guid JobId, string PlateKey, TowerRelocation Relocation)? pendingTowerRelocation;
    private (Guid JobId, TowerRelocation Relocation)? lastTowerRelocation;

    public TowerRelocation? TowerRelocationOf(Guid jobId)
    {
        lock (towerRelocationGate) return lastTowerRelocation is { } last && last.JobId == jobId ? last.Relocation : null;
    }

    /// <summary>The slice reply's "outputName" (the name filename_format gives): a non-empty string, else null.</summary>
    internal static string? OutputNameFromReply(JsonElement? data, string key = "outputName") =>
        data is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.String
            && n.GetString() is { Length: > 0 } name ? name : null;

    internal static TowerRelocation? TowerRelocationFromReply(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("towerRelocation", out var t) || t.ValueKind != JsonValueKind.Object)
            return null;
        static string? Reason(JsonElement e) => e.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        static double? D(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
        return t.TryGetProperty("plate", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var plate) && plate >= 0
            && D(t, "fromX") is { } fx && D(t, "fromY") is { } fy && D(t, "x") is { } x && D(t, "y") is { } y
            ? new TowerRelocation(plate, fx, fy, x, y, Reason(t) == "bed", Reason(t) == "head") : null;
    }

    private void NoteTowerRelocation(Guid jobId, string plateKey, TowerRelocation? relocation)
    {
        lock (towerRelocationGate)
            if (relocation is not null) pendingTowerRelocation = (jobId, plateKey, relocation);
            else if (pendingTowerRelocation is { } pending && pending.JobId == jobId) pendingTowerRelocation = null;
    }

    private (string PlateKey, TowerRelocation Relocation)? TakeTowerRelocation(Guid jobId)
    {
        lock (towerRelocationGate)
        {
            if (pendingTowerRelocation is not { } pending || pending.JobId != jobId) return null;
            pendingTowerRelocation = null;
            return (pending.PlateKey, pending.Relocation);
        }
    }

    private async Task AdoptTowerRelocationAsync(string plateKey, TowerRelocation moved, PreviewSnapshot preview, CancellationToken ct)
    {
        try
        {
            var before = Document.Snapshot();
            if (preview.ProjectBinding is null && before.Revision == preview.SceneRevision)
            {
                using var config = JsonDocument.Parse(before.ConfigurationJson);
                string Item(string name, double value)
                {
                    var text = value.ToString("0.###", CultureInfo.InvariantCulture);
                    return config.RootElement.TryGetProperty(name, out var current) && current.ValueKind == JsonValueKind.String && current.GetString() is { Length: > 0 } serialized
                        ? ParameterValues.WithItems(serialized, [moved.Plate], text) : text;
                }
                var set = await SetParametersAsync(new Dictionary<string, string> { ["wipe_tower_x"] = Item("wipe_tower_x", moved.X), ["wipe_tower_y"] = Item("wipe_tower_y", moved.Y) }, ct);
                var after = Document.Snapshot();
                if (!set.IsSuccess)
                    Diagnostics.AppLog.Warning("slice", "job " + preview.JobId + ": moved wipe tower not written back: " + set.ErrorCode + " " + set.Message);
                else if (!OnlyTowerChanged(before, after))
                    Diagnostics.AppLog.Warning("slice", "job " + preview.JobId + ": moved wipe tower written back, but other inputs changed too (" + ChangedBesidesTower(before, after)
                        + "): the slice is left stale");
                else
                {
                    // The slice was made with this tower position: file the sliced plate's result under the edited fingerprint.
                    var plates = ReadPlates(after);
                    var index = Enumerable.Range(0, Math.Max(1, plates.Count)).FirstOrDefault(i =>
                        PlateResultFingerprint.Key(after, i < plates.Count ? plates[i] : new PlateView(0, 0, "", false, 0, 0, [])) == plateKey, -1);
                    var refiled = false;
                    if (index >= 0)
                    {
                        var print = Fingerprint(after, plates, index);
                        lock (plateResultsGate)
                            if (plateResults.TryGetValue(plateKey, out var entry) && entry.Preview.JobId == preview.JobId)
                            {
                                plateResults[plateKey] = entry with { Fingerprint = print };
                                refiled = true;
                            }
                    }
                    if (!refiled) Diagnostics.AppLog.Warning("slice", "job " + preview.JobId + ": moved wipe tower written back, plate result not refiled (plate " + index + ")");
                }
            }
            else Diagnostics.AppLog.Info("slice", "job " + preview.JobId + ": moved wipe tower not written back (complete project or the scene moved on)");
        }
        catch (Exception ex) when (ex is JsonException or OperationCanceledException)
        {
            Diagnostics.AppLog.Warning("slice", "job " + preview.JobId + ": moved wipe tower not written back: " + ex.Message);
        }
        lock (towerRelocationGate) lastTowerRelocation = (preview.JobId, moved);
    }

    /// <summary>For the log: what else differs between the two snapshots besides the tower position.</summary>
    private static string ChangedBesidesTower(SceneSnapshot before, SceneSnapshot after)
    {
        var parts = new List<string>();
        if (!ReferenceEquals(before.Geometry, after.Geometry)) parts.Add("geometry");
        if (!ReferenceEquals(before.ObjectFilaments, after.ObjectFilaments)) parts.Add("object filaments");
        if (!ReferenceEquals(before.Paint, after.Paint)) parts.Add("paint");
        if (!ReferenceEquals(before.ProjectAuthority, after.ProjectAuthority)) parts.Add("project authority");
        if (before.KernelInputPath != after.KernelInputPath) parts.Add("kernel input");
        if (JsonNode.Parse(before.ConfigurationJson) is JsonObject a && JsonNode.Parse(after.ConfigurationJson) is JsonObject b)
            parts.AddRange(a.Select(p => p.Key).Union(b.Select(p => p.Key)).Where(k => k is not ("wipe_tower_x" or "wipe_tower_y" or "different_settings_to_system")
                && !JsonNode.DeepEquals(a[k], b[k])).Select(k => "config " + k + " " + Short(a[k]) + " -> " + Short(b[k])));
        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
        static string Short(JsonNode? n) => n?.ToJsonString() is { } t ? (t.Length > 40 ? t[..40] + "…" : t) : "(none)";
    }

    // Only wipe_tower_x / wipe_tower_y (and the derived different_settings_to_system) may differ, besides keys native added with their
    // default (no other edit slipped in around the write-back): only then is the old G-code the new scene's result.
    internal static bool OnlyTowerChanged(SceneSnapshot before, SceneSnapshot after)
    {
        if (!ReferenceEquals(before.Geometry, after.Geometry) || !ReferenceEquals(before.ObjectFilaments, after.ObjectFilaments)
            || !ReferenceEquals(before.Paint, after.Paint) || !ReferenceEquals(before.ProjectAuthority, after.ProjectAuthority)
            || before.KernelInputPath != after.KernelInputPath) return false;
        static JsonObject? WithoutTower(string json)
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            // different_settings_to_system is bookkeeping native recomputes on every edit; it does not change the slice.
            o.Remove("wipe_tower_x"); o.Remove("wipe_tower_y"); o.Remove("different_settings_to_system");
            return o;
        }
        if (WithoutTower(before.ConfigurationJson) is not { } a || WithoutTower(after.ConfigurationJson) is not { } b) return false;
        // A key the write-back added (absent before) is native filling in its default, which is also what the slice read for the absent
        // key: not a change (a converted Bambu project gains extruder_nozzle_count, extruder_nozzle_volume_type, handle_hotend_as_extruder).
        foreach (var added in b.Select(p => p.Key).Where(k => !a.ContainsKey(k)).ToArray()) b.Remove(added);
        return JsonNode.DeepEquals(a, b);
    }
}
