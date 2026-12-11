using System.Text.Json;
namespace Vela.Application;

/// <summary>
/// D-BED-001 0.3 (owner 12-09): a U1 always lists all 7 plate types and the app has no "Support multi bed types" switch. Official 2.4.1
/// only lets a U1 use a plate outside its default three (textured PEI, smooth PEI, graphic effect) with that printer option on
/// (PrintConfig.cpp 863-903, Plater.cpp 3615-3698), so the option follows the plates in use: on while the global or any plate's own
/// type is outside the three, off otherwise. Slicing, G-code (the config block echoes it) and the saved 3MF then match a user of the
/// original who turned it on for that plate. It is set together with the bed type, never on its own.
/// </summary>
public sealed partial class EditorSession
{
    public const string MultiBedTypesKey = "support_multi_bed_types";
    public const string BedTypeKey = "curr_bed_type";
    public static readonly IReadOnlyList<string> U1DefaultPlates = ["Textured PEI Plate", "High Temp Plate", "Graphic Effect Plate"];

    internal static bool IsU1Model(string? model) =>
        model is not null && model.Contains("snapmaker", StringComparison.OrdinalIgnoreCase) && model.Contains("u1", StringComparison.OrdinalIgnoreCase);

    /// <summary>The support_multi_bed_types value <paramref name="beds"/> need on the printer of <paramref name="globalConfigJson"/>; null
    /// when it already has it or the printer is not a U1.</summary>
    internal static string? MultiBedTypesFor(string globalConfigJson, IEnumerable<string?> beds)
    {
        string model, current;
        try
        {
            using var json = JsonDocument.Parse(globalConfigJson);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            model = Text(json.RootElement, "printer_model");
            current = Text(json.RootElement, MultiBedTypesKey);
        }
        catch (JsonException) { return null; }
        if (!IsU1Model(model)) return null;
        var desired = beds.Any(b => !string.IsNullOrEmpty(b) && b != "Default Plate" && !U1DefaultPlates.Contains(b)) ? "1" : "0";
        return desired == (current.Length == 0 ? "0" : current) ? null : desired;
        static string Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    }

    /// <summary>A global bed type edit with the support_multi_bed_types value it needs (unchanged when it needs none or names it already).</summary>
    internal static IReadOnlyDictionary<string, string> WithMultiBedTypes(IReadOnlyDictionary<string, string> edits, SceneSnapshot snapshot)
    {
        if (!edits.TryGetValue(BedTypeKey, out var bed) || edits.ContainsKey(MultiBedTypesKey)) return edits;
        var value = MultiBedTypesFor(GlobalPlateConfiguration(snapshot), PlateOwnBedTypes(snapshot).Append(bed));
        return value is null ? edits : new Dictionary<string, string>(edits, StringComparer.Ordinal) { [MultiBedTypesKey] = value };
    }

    /// <summary>The support_multi_bed_types value the current plates need after a plate's own bed type changed; null: none.</summary>
    internal static string? MultiBedTypesAfterPlateEdit(SceneSnapshot snapshot)
    {
        var global = GlobalPlateConfiguration(snapshot);
        string? bed = null;
        try
        {
            using var json = JsonDocument.Parse(global);
            if (json.RootElement.TryGetProperty(BedTypeKey, out var v) && v.ValueKind == JsonValueKind.String) bed = v.GetString();
        }
        catch (JsonException) { return null; }
        return MultiBedTypesFor(global, PlateOwnBedTypes(snapshot).Append(bed));
    }

    /// <summary>Each plate's own bed type (null: the plate follows the global one).</summary>
    internal static IReadOnlyList<string?> PlateOwnBedTypes(SceneSnapshot snapshot)
    {
        try
        {
            JsonElement list;
            if (snapshot.ProjectAuthority is { } authority) list = authority.Summary.GetProperty("plates");
            else if (snapshot.Geometry is { } geometry && geometry.Json.TryGetProperty("plates", out var plates) && plates.TryGetProperty("plates", out var inner)) list = inner;
            else return [];
            if (list.ValueKind != JsonValueKind.Array) return [];
            return [.. list.EnumerateArray().Select(p => p.TryGetProperty("config", out var c) && c.ValueKind == JsonValueKind.Object
                && c.TryGetProperty(BedTypeKey, out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null)];
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ObjectDisposedException) { return []; }
    }
}
