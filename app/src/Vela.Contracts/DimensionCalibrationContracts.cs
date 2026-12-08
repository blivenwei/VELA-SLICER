using System.Text.Json.Serialization;

namespace Vela.Contracts;

// Dimension calibration: the per-slice apply table is the only shape that crosses the Worker boundary. The calibration data itself
// lives in the user filament presets.

/// <summary>One cell of the apply table: the four values of a (filament slot, head) for one object, as the shortest round-trip
/// text of the unrounded value (invariant culture; filament_shrink without %). <c>source</c> is "combo" (filament preset + nozzle
/// diameter).</summary>
public sealed record DimCalApplyEntry(
    [property: JsonPropertyName("filament")] int Filament,
    [property: JsonPropertyName("head")] int Head,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("filament_shrink")] string FilamentShrink,
    [property: JsonPropertyName("xy_contour_compensation")] string XyContourCompensation,
    [property: JsonPropertyName("xy_hole_compensation")] string XyHoleCompensation,
    [property: JsonPropertyName("elefant_foot_compensation")] string ElefantFootCompensation);

/// <summary>An object of the apply table: model mode the scene object index (the objectConfigs index space), project mode
/// the summary <c>objects[].id</c>.</summary>
public sealed record DimCalApplyObject(
    [property: JsonPropertyName("object")] long Object,
    [property: JsonPropertyName("entries")] IReadOnlyList<DimCalApplyEntry> Entries);

/// <summary>The per-slice apply table sent with <c>slice</c> / <c>project-slice</c>.</summary>
public sealed record DimCalApplyTable(
    [property: JsonPropertyName("schema")] string Schema,
    [property: JsonPropertyName("objects")] IReadOnlyList<DimCalApplyObject> Objects)
{
    public const string SchemaName = "u1.dimcal.apply/1";
    /// <summary>The engine's hello capability row: only an engine that declares it gets the new fields.</summary>
    public const string Capability = "dimension-calibration";
}
