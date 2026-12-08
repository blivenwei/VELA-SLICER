using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vela.Application.DimensionCalibration;

// Calibration data kept in a user filament preset (members u1tco_dimcal_apply and u1tco_dimcal) and the measurement session handed
// over by the calibration tab.

/// <summary>JSON of the calibration records: the member names as written here, nulls kept.</summary>
public static class DimCalJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.Strict,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>A stored measurement: the nominal is normalised to k = 1 and, for outer and hole points, to zero compensation (nominal / k
/// + 2 · the contour or hole compensation in force). <see cref="Compensation"/>: an elephant foot point's compensation in force (mm;
/// null: 0), added back as s · p when fitting; always null for outer and hole points.</summary>
public sealed record DimCalPoint(long Seq, string SessionId, string RecordedAt, int Head, string Kind, string Feature, double Nominal, double Measured, double? Side,
    double? Compensation = null);

/// <summary>One value measured on a calibration piece: the nominal as on the piece (80, 50, 10, 20, 6, 10, 20).</summary>
public sealed record DimCalMeasurement(string Kind, string Feature, double Nominal, double Measured, double? Side = null);

/// <summary>The process a nozzle diameter was last calibrated with (shown only).</summary>
public sealed record DimCalProcessInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("layer_height")] string LayerHeight,
    [property: JsonPropertyName("outer_wall_line_width")] string OuterWallLineWidth,
    [property: JsonPropertyName("wall_loops")] string WallLoops,
    [property: JsonPropertyName("filament_flow_ratio")] string FilamentFlowRatio,
    [property: JsonPropertyName("recordedAt")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RecordedAt = null);

public sealed record DimCalSessionRecord(string SessionId, string RecordedAt, double? K);

public sealed record DimCalNozzleRecord(string Diameter, DimCalProcessInfo? Process, DimCalPoint[] Points);

public sealed record DimCalNozzleResult(string Diameter, double C, double H, double E, int Points, bool Valid);

/// <summary>The derived result of a preset: the shared s and every diameter's intercepts.</summary>
public sealed record DimCalPresetResult(double S, double ResidualMax, DimCalNozzleResult[] Nozzles)
{
    [JsonIgnore] public bool Valid => Nozzles.Length > 0 && Nozzles.All(n => n.Valid);
    public DimCalNozzleResult? Nozzle(string diameter) => Nozzles.FirstOrDefault(n => n.Diameter == diameter);
}

public sealed record DimCalPresetRecord(string Schema, long NextSeq, string Shrink, DimCalSessionRecord[] Sessions, DimCalNozzleRecord[] Nozzles, DimCalPresetResult? Result)
{
    /// <summary>Written by this version (elephant foot points carry their compensation).</summary>
    public const string SchemaName = "u1.dimcal.preset/2";
    /// <summary>Read as well: every point of it was sliced with no compensation.</summary>
    public const string PreviousSchemaName = "u1.dimcal.preset/1";
    public const string ApplyMember = "u1tco_dimcal_apply", DataMember = "u1tco_dimcal";
    /// <summary>UTF-8 limit of the member text.</summary>
    public const int MaximumBytes = 256 * 1024;

    [JsonIgnore] public IEnumerable<DimCalPoint> AllPoints => Nozzles.SelectMany(n => n.Points);
    [JsonIgnore] public string? LastRecordedAt => AllPoints.Select(p => p.RecordedAt).DefaultIfEmpty().Max(StringComparer.Ordinal);
}

/// <summary>The contour, hole and elephant foot compensation (mm) a head's piece was sliced with.</summary>
public sealed record DimCalCompensation(double Contour, double Hole, double Foot);

public sealed record DimCalPresetRef(string Name, bool System);

/// <summary>One head of a measurement session; <see cref="Compensation"/>: what its piece was sliced with (required: a session
/// without it fails the check).</summary>
public sealed record DimCalSessionHead(int Head, int Slot, DimCalPresetRef Preset, string FilamentShrink, string NozzleDiameter, DimCalProcessInfo Process,
    DimCalMeasurement[] Points, DimCalCompensation? Compensation = null);

/// <summary>A measurement session (schema <c>u1.dimcal.session/3</c>); <see cref="K"/>: the shrink factor its piece was sliced with.</summary>
public sealed record DimCalSessionInput(string Schema, string SessionId, string RecordedAt, double K, DimCalSessionHead[] Heads)
{
    public const string SchemaName = "u1.dimcal.session/3";
}
