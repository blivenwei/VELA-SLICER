using System.Globalization;
using System.Text;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application.DimensionCalibration;

/// <summary>Why calibration was not applied to the whole slice, decided by the application.</summary>
public static class DimCalAppReason
{
    public const string CapabilityMissing = "capability-missing";
    public const string BuildFailed = "build-failed";
    public const string NoReply = "no-reply";
}

/// <summary>What the table builder produced: the table (null: send none), the app-side reason when calibration exists but none is
/// sent, and the scene object index of each table object.</summary>
public sealed record DimCalRequest(DimCalApplyTable? Table, string? AppReason, IReadOnlyDictionary<long, int> SceneIndexOf)
{
    public static DimCalRequest None { get; } = new(null, null, new Dictionary<long, int>());
}

/// <summary>The engine's result for one object, with the scene object index it maps to (-1: unknown).</summary>
public sealed record DimCalObjectOutcome(long Object, int SceneIndex, bool Applied, string? Reason, string? FilamentShrink,
    IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Manual, int BadEntries);

public sealed record DimCalSliceOutcome(bool Requested, string? AppReason, string? Table, string? TableProblem, IReadOnlyList<DimCalObjectOutcome> Objects,
    string? PlateOutcome, string? PlateShrink, string? FallbackReason)
{
    /// <summary>Calibration was meant to apply but this slice is uncalibrated: shown prominently.</summary>
    public bool NotApplied => AppReason is DimCalAppReason.CapabilityMissing or DimCalAppReason.BuildFailed or DimCalAppReason.NoReply
        || Table == "table-invalid" || PlateOutcome == "fallback";

    public DimCalObjectOutcome? ForObject(int sceneIndex) => PlateOutcome == "fallback" ? null : Objects.FirstOrDefault(o => o.SceneIndex == sceneIndex);
}

/// <summary>Builds the per-slice apply table and reads the engine's report back.</summary>
public static class DimCalApply
{
    /// <summary>The engine's limits of a cell: a cell beyond them is not sent.</summary>
    public const double ShrinkMin = 95, ShrinkMax = 105, CompensationMax = 0.5264;

    public sealed record Cell(int Slot, int Head, double Shrink, double Contour, double Hole, double Foot);

    /// <summary>The cells of a plate configuration: for each physical slot F and head h, when slot F's preset is a user preset of this
    /// machine with the tick on and a valid result for head h's nozzle diameter: −c/s, h/s, max(0, e/s), and the plate's own
    /// <c>filament_shrink</c> of F. A cell beyond the engine's limits is left out.</summary>
    public static IReadOnlyList<Cell> Cells(IReadOnlyDictionary<string, string> config, DimCalCatalog catalog)
    {
        var (slots, heads) = DimCalConfig.Counts(config);
        var cells = new List<Cell>();
        for (var f = 1; f <= slots; f++)
        {
            if (catalog.Find(DimCalConfig.PresetName(config, f)) is not { Apply: true, Record: not null } preset) continue;
            if (DimCalNumbers.Percent(DimCalConfig.FilamentValue(config, "filament_shrink", f)) is not { } shrink) continue;
            for (var h = 1; h <= heads; h++)
            {
                if (DimCalConfig.NozzleDiameter(config, h) is not { } d || preset.Valid(d) is not { } found) continue;
                var (contour, hole, foot) = DimCalFit.Compensations(found.S, found.Nozzle);
                if (shrink < ShrinkMin - DimCalNumbers.Tolerance || shrink > ShrinkMax + DimCalNumbers.Tolerance
                    || Math.Abs(contour) > CompensationMax + DimCalNumbers.Tolerance || Math.Abs(hole) > CompensationMax + DimCalNumbers.Tolerance
                    || foot > CompensationMax + DimCalNumbers.Tolerance) continue;
                cells.Add(new(f, h, shrink, contour, hole, foot));
            }
        }
        return cells;
    }

    /// <summary>The table lists every object of the sliced plate (<paramref name="objects"/>: scene indices; <paramref name="objectIds"/>:
    /// their table ids, project mode the summary ids, model mode the scene indices) with the same cells. No cell anywhere: no table.</summary>
    public static DimCalRequest Build(string plateConfiguration, IReadOnlyList<int> objects, IReadOnlyList<long> objectIds, DimCalCatalog catalog, CancellationToken ct)
    {
        var cells = Cells(DimCalConfig.Configuration(plateConfiguration), catalog);
        if (cells.Count == 0) return DimCalRequest.None;
        var entries = cells.Select(c => new DimCalApplyEntry(c.Slot, c.Head, "combo", DimCalNumbers.RoundTrip(c.Shrink), DimCalNumbers.RoundTrip(c.Contour),
            DimCalNumbers.RoundTrip(c.Hole), DimCalNumbers.RoundTrip(c.Foot))).ToArray();
        var tableObjects = new List<DimCalApplyObject>(objects.Count);
        var sceneIndex = new Dictionary<long, int>();
        for (var k = 0; k < objects.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            sceneIndex[objectIds[k]] = objects[k];
            tableObjects.Add(new(objectIds[k], entries));
        }
        return new(new(DimCalApplyTable.SchemaName, tableObjects), null, sceneIndex);
    }

    /// <summary>The cells a plate's result depends on: the slots its objects print with (app assignments, parts', modifiers' and the
    /// object's <c>extruder</c> and outer wall filament overrides), each on the head that really prints it
    /// (<see cref="DimCalConfig.EffectiveHead"/>; every head when decided only when slicing), distinct and ordered.</summary>
    public static IReadOnlyList<(string Preset, string Diameter)> UsedCells(SceneGeometry? geometry, string plateConfiguration, IReadOnlyList<int> objects, Func<int, int, int?>? assigned = null)
    {
        var config = DimCalConfig.Configuration(plateConfiguration);
        var (slots, heads) = DimCalConfig.Counts(config);
        var cells = new SortedSet<(string, string)>(Comparer<(string, string)>.Create((a, b) =>
            string.CompareOrdinal(a.Item1, b.Item1) is var c and not 0 ? c : string.CompareOrdinal(a.Item2, b.Item2)));
        foreach (var slot in geometry is null ? [] : UsedSlots(geometry, plateConfiguration, objects, assigned))
        {
            if (slot < 1 || slot > slots || DimCalConfig.PresetName(config, slot) is not { } name) continue;
            IEnumerable<int> on = DimCalConfig.EffectiveHead(config, slot) is { } h ? [h] : Enumerable.Range(1, heads);
            foreach (var head in on)
                if (head >= 1 && head <= heads && DimCalConfig.NozzleDiameter(config, head) is { } d) cells.Add((name, d));
        }
        return cells.ToArray();
    }

    /// <summary>The key of <paramref name="cells"/>: per cell the preset name, user preset or not, data readable, the tick, and the
    /// diameter's s, c, h, e or "none". A change of another preset leaves it the same.</summary>
    public static string CellsKey(IReadOnlyList<(string Preset, string Diameter)> cells, DimCalCatalog catalog)
    {
        static string N(double v) => DimCalNumbers.RoundTrip(v);
        var text = new StringBuilder();
        foreach (var (name, d) in cells)
        {
            text.Append(name).Append('\t').Append(d).Append(' ');
            if (catalog.Find(name) is not { } preset) text.Append("system");
            else if (preset.Problem is not null) text.Append("unreadable");
            else
            {
                text.Append(preset.Apply ? "apply " : "off ");
                if (preset.Valid(d) is { } found)
                    text.Append(N(found.S)).Append(' ').Append(N(found.Nozzle.C)).Append(' ').Append(N(found.Nozzle.H)).Append(' ').Append(N(found.Nozzle.E));
                else text.Append('-');
            }
            text.Append('\n');
        }
        return DimCalNumbers.Sha256Hex(text.ToString());
    }

    public static IEnumerable<int> UsedSlots(SceneGeometry geometry, string plateConfiguration, IReadOnlyList<int> objects, Func<int, int, int?>? assigned = null)
    {
        var jsonObjects = geometry.Json.GetProperty("objects");
        static int? Slot(JsonElement item, string key) =>
            item.TryGetProperty("config", out var layer) && layer.ValueKind == JsonValueKind.Object && layer.TryGetProperty(key, out var v)
            && int.TryParse(v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
        var used = new SortedSet<int>();
        foreach (var o in objects)
        {
            var obj = jsonObjects[o];
            var config = DimCalConfig.Configuration(plateConfiguration, obj.TryGetProperty("config", out var layer) ? layer : null);
            var objectSlot = assigned?.Invoke(o, -1) is int given && given > 0 ? given : Slot(obj, "extruder") ?? 1;
            used.Add(objectSlot);
            if (config.TryGetValue("outer_wall_filament_id", out var outer) && int.TryParse(outer, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wall) && wall > 0) used.Add(wall);
            if (obj.TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array)
                for (var v = 0; v < volumes.GetArrayLength(); v++)
                {
                    used.Add(assigned?.Invoke(o, v) is int part && part > 0 ? part : Slot(volumes[v], "extruder") ?? objectSlot);
                    if (Slot(volumes[v], "outer_wall_filament_id") is { } partWall) used.Add(partWall);
                }
        }
        return used;
    }

    /// <summary>Reads <c>dimensionCalibration</c> of a slice reply. Never fails the slice: a malformed member reads as "no reply" (logged).</summary>
    public static DimCalSliceOutcome Read(JsonElement? reply, DimCalRequest request)
    {
        var requested = request.Table is not null;
        DimCalSliceOutcome Plain(string? reason) => new(requested, reason, null, null, [], null, null, null);
        if (!requested) return Plain(request.AppReason);
        if (reply is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("dimensionCalibration", out var dc) || dc.ValueKind != JsonValueKind.Object)
            return Plain(DimCalAppReason.NoReply);
        try
        {
            var objects = new List<DimCalObjectOutcome>();
            if (dc.TryGetProperty("objects", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                {
                    var id = item.GetProperty("object").GetInt64();
                    var values = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (item.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Object)
                        foreach (var p in v.EnumerateObject()) values[p.Name] = p.Value.GetString() ?? "";
                    var manual = item.TryGetProperty("manual", out var m) && m.ValueKind == JsonValueKind.Array
                        ? m.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
                    var bad = item.TryGetProperty("bad_entries", out var b) && b.ValueKind == JsonValueKind.Array ? b.GetArrayLength() : 0;
                    objects.Add(new(id, request.SceneIndexOf.TryGetValue(id, out var scene) ? scene : -1,
                        item.TryGetProperty("applied", out var applied) && applied.ValueKind == JsonValueKind.True, Str(item, "reason"), Str(item, "filament_shrink"),
                        values, manual, bad));
                }
            var plate = dc.TryGetProperty("plate", out var pl) && pl.ValueKind == JsonValueKind.Object ? pl : default;
            return new(true, null, Str(dc, "table"), Str(dc, "table_problem"), objects,
                plate.ValueKind == JsonValueKind.Object ? Str(plate, "outcome") : null, plate.ValueKind == JsonValueKind.Object ? Str(plate, "filament_shrink") : null,
                plate.ValueKind == JsonValueKind.Object ? Str(plate, "fallback_reason") : null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            Diagnostics.AppLog.Warning("slice", "dimension calibration reply unreadable: " + ex.Message);
            return Plain(DimCalAppReason.NoReply);
        }
        static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>The reply's <c>shrinkage.xyFactor</c> as written; null when the reply has no shrinkage or the factor is not a positive
    /// finite number.</summary>
    public static string? XyFactor(JsonElement? reply)
    {
        if (reply is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("shrinkage", out var shrinkage) || shrinkage.ValueKind != JsonValueKind.Object
            || !shrinkage.TryGetProperty("xyFactor", out var factor) || factor.ValueKind != JsonValueKind.Number) return null;
        return factor.TryGetDouble(out var value) && double.IsFinite(value) && value > 0 ? factor.GetRawText() : null;
    }
}
