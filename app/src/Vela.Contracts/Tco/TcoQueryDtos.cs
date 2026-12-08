using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vela.Contracts.Tco;

// Wire records for the eight tco_get_json answers. Field names follow the schemas. Every schema-required field is `required`;
// unknown fields are ignored so that additive schema changes do not break the page. TcoQueryDecoder adds the checks
// System.Text.Json cannot express (const, enum, minimum).

// ---------- TIME_BREAKDOWN ----------
public sealed record TcoTimeBreakdown
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("firmware_family")] public required string FirmwareFamily { get; init; }
    [JsonPropertyName("total_s")] public required double TotalSeconds { get; init; }
    [JsonPropertyName("motion_s")] public required double MotionSeconds { get; init; }
    [JsonPropertyName("toolchange_s")] public required double ToolchangeSeconds { get; init; }
    [JsonPropertyName("heat_wait_s")] public required double HeatWaitSeconds { get; init; }
    [JsonPropertyName("purge_s")] public required double PurgeSeconds { get; init; }
    [JsonPropertyName("tower_wall_s")] public required double TowerWallSeconds { get; init; }
    [JsonPropertyName("tower_z_s")] public required double TowerZSeconds { get; init; }
    [JsonPropertyName("preextrude_s")] public required double PreextrudeSeconds { get; init; }
    [JsonPropertyName("start_sequence_s")] public required double StartSequenceSeconds { get; init; }
    [JsonPropertyName("start_sequence_source")] public required string StartSequenceSource { get; init; }
    [JsonPropertyName("toolchanges")] public required long Toolchanges { get; init; }
    [JsonPropertyName("layers")] public required long Layers { get; init; }
    [JsonPropertyName("planner")] public required TcoPlanner Planner { get; init; }
    [JsonPropertyName("time_table")] public required ImmutableArray<TcoTimeRow> TimeTable { get; init; }
}
public sealed record TcoPlanner
{
    [JsonPropertyName("motion_s")] public required double MotionSeconds { get; init; }
    [JsonPropertyName("restarts")] public required long Restarts { get; init; }
    [JsonPropertyName("restart_s")] public required double RestartSeconds { get; init; }
    [JsonPropertyName("dwell_s")] public required double DwellSeconds { get; init; }
}
/// <summary>One time-table row: [model_time_s, byte_offset, layer, toolchange_index].</summary>
[JsonConverter(typeof(TcoTimeRowConverter))]
public readonly record struct TcoTimeRow(double ModelTimeSeconds, long ByteOffset, long Layer, long ToolchangeIndex);

// ---------- HEATER_PLAN ----------
public sealed record TcoHeaterPlan
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("max_concurrent_heating")] public required long MaxConcurrentHeating { get; init; }
    [JsonPropertyName("heads")] public required ImmutableArray<TcoHeaterHead> Heads { get; init; }
}
public sealed record TcoHeaterHead
{
    [JsonPropertyName("head")] public required long Head { get; init; }
    [JsonPropertyName("segments")] public required ImmutableArray<TcoHeaterSegment> Segments { get; init; }
}
public sealed record TcoHeaterSegment
{
    [JsonPropertyName("t0")] public required double StartSeconds { get; init; }
    [JsonPropertyName("t1")] public required double EndSeconds { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("target_c")] public required double TargetCelsius { get; init; }
}

// ---------- PURGE_PLAN ----------
public sealed record TcoPurgePlan
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("total_volume_mm3")] public required double TotalVolumeMm3 { get; init; }
    [JsonPropertyName("total_grams")] public required double TotalGrams { get; init; }
    [JsonPropertyName("by_dest")] public required TcoPurgeByDestination ByDestination { get; init; }
    [JsonPropertyName("s5_shadow")] public required TcoS5Shadow S5Shadow { get; init; }
    [JsonPropertyName("toolchanges")] public required ImmutableArray<TcoPurgeToolchange> Toolchanges { get; init; }
}
public sealed record TcoPurgeByDestination
{
    [JsonPropertyName("tower")] public required TcoPurgeTotal Tower { get; init; }
    [JsonPropertyName("dock")] public required TcoPurgeTotal Dock { get; init; }
    [JsonPropertyName("infill")] public required TcoPurgeTotal Infill { get; init; }
    [JsonPropertyName("none")] public required TcoPurgeTotal None { get; init; }
}
public sealed record TcoPurgeTotal
{
    [JsonPropertyName("count")] public required long Count { get; init; }
    [JsonPropertyName("volume_mm3")] public required double VolumeMm3 { get; init; }
    [JsonPropertyName("grams")] public required double Grams { get; init; }
}
public sealed record TcoS5Shadow
{
    [JsonPropertyName("tower_primes")] public required long TowerPrimes { get; init; }
    [JsonPropertyName("hideable")] public required long Hideable { get; init; }
    [JsonPropertyName("ratio")] public required double Ratio { get; init; }
    [JsonPropertyName("hideable_volume_mm3")] public required double HideableVolumeMm3 { get; init; }
}
public sealed record TcoPurgeToolchange
{
    [JsonPropertyName("i")] public required long Index { get; init; }
    [JsonPropertyName("from")] public required long From { get; init; }
    [JsonPropertyName("to")] public required long To { get; init; }
    [JsonPropertyName("dest")] public required string Destination { get; init; }
    [JsonPropertyName("volume_mm3")] public required double VolumeMm3 { get; init; }
    [JsonPropertyName("grams")] public required double Grams { get; init; }
    [JsonPropertyName("hideable")] public required bool Hideable { get; init; }
    [JsonPropertyName("not_hideable_reason")] public required string NotHideableReason { get; init; }
    [JsonPropertyName("required_mm3")] public required double RequiredMm3 { get; init; }
    [JsonPropertyName("available_mm3")] public required double AvailableMm3 { get; init; }
}

// ---------- PRINT_SUMMARY ----------
public sealed record TcoPrintSummary
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("calibration")] public required string Calibration { get; init; }
    [JsonPropertyName("total_s")] public required double TotalSeconds { get; init; }
    [JsonPropertyName("toolchanges")] public required long Toolchanges { get; init; }
    [JsonPropertyName("last_toolchange_z")] public required double LastToolchangeZ { get; init; }
    [JsonPropertyName("layers")] public required long Layers { get; init; }
    [JsonPropertyName("toolchange_layers")] public required long ToolchangeLayers { get; init; }
    [JsonPropertyName("tools_used")] public required ImmutableArray<long> ToolsUsed { get; init; }
    [JsonPropertyName("extrusion_bbox")] public required TcoBounds3? ExtrusionBounds { get; init; }
    [JsonPropertyName("tower")] public required TcoSummaryTower Tower { get; init; }
    [JsonPropertyName("tower_time_without_s6_s")] public required double? TowerTimeWithoutS6Seconds { get; init; }
    [JsonPropertyName("bed_mesh")] public required TcoBedMesh BedMesh { get; init; }
    [JsonPropertyName("features")] public required ImmutableArray<TcoFeature> Features { get; init; }
    [JsonPropertyName("materials_applied")] public required TcoMaterialsApplied? MaterialsApplied { get; init; }
}
public sealed record TcoBounds3
{
    [JsonPropertyName("min_x")] public required double MinX { get; init; }
    [JsonPropertyName("min_y")] public required double MinY { get; init; }
    [JsonPropertyName("max_x")] public required double MaxX { get; init; }
    [JsonPropertyName("max_y")] public required double MaxY { get; init; }
    [JsonPropertyName("max_z")] public required double MaxZ { get; init; }
}
public sealed record TcoSummaryTower
{
    [JsonPropertyName("mode")] public required string Mode { get; init; }
    [JsonPropertyName("s4_off_reason")] public required string S4OffReason { get; init; }
    [JsonPropertyName("s4_off_message")] public required string S4OffMessage { get; init; }
    [JsonPropertyName("skipped_layers")] public required long SkippedLayers { get; init; }
    [JsonPropertyName("first_skipped_z")] public required double FirstSkippedZ { get; init; }
    [JsonPropertyName("x")] public double? X { get; init; }
    [JsonPropertyName("y")] public double? Y { get; init; }
    [JsonPropertyName("width")] public double? Width { get; init; }
    [JsonPropertyName("depth")] public double? Depth { get; init; }
    [JsonPropertyName("brim_width")] public double? BrimWidth { get; init; }
    [JsonPropertyName("classic_peak_depth_mm")] public double? ClassicPeakDepthMm { get; init; }
    [JsonPropertyName("needed_depth_mm")] public TcoDepthStats? NeededDepthMm { get; init; }
    [JsonPropertyName("needed_depth_by_layer")] public ImmutableArray<ImmutableArray<double>>? NeededDepthByLayer { get; init; }
    [JsonPropertyName("depth_profile")] public ImmutableArray<ImmutableArray<double>>? DepthProfile { get; init; }
}
public sealed record TcoDepthStats
{
    [JsonPropertyName("p50")] public required double P50 { get; init; }
    [JsonPropertyName("p90")] public required double P90 { get; init; }
    [JsonPropertyName("max")] public required double Max { get; init; }
    [JsonPropertyName("mean")] public required double Mean { get; init; }
}
public sealed record TcoBedMesh
{
    [JsonPropertyName("requested")] public required bool Requested { get; init; }
    [JsonPropertyName("limited")] public required bool Limited { get; init; }
    [JsonPropertyName("probe_points")] public required long? ProbePoints { get; init; }
    [JsonPropertyName("s9_off_reason")] public required string S9OffReason { get; init; }
}
public sealed record TcoFeature
{
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("value")] public required string Value { get; init; }
}
public sealed record TcoMaterialsApplied
{
    [JsonPropertyName("materials_version")] public required long MaterialsVersion { get; init; }
    [JsonPropertyName("family_registry")] public required string FamilyRegistry { get; init; }
    [JsonPropertyName("registry_version")] public required string RegistryVersion { get; init; }
    [JsonPropertyName("bindings")] public required ImmutableArray<TcoMaterialBinding> Bindings { get; init; }
    [JsonPropertyName("unbound_entries")] public required ImmutableArray<string> UnboundEntries { get; init; }
    [JsonPropertyName("unbound_filaments")] public required ImmutableArray<long> UnboundFilaments { get; init; }
}
public sealed record TcoMaterialBinding
{
    [JsonPropertyName("filament")] public required long Filament { get; init; }
    [JsonPropertyName("material_key")] public required string MaterialKey { get; init; }
    [JsonPropertyName("effective_profile_sha256")] public required string EffectiveProfileSha256 { get; init; }
    [JsonPropertyName("extruder")] public required long? Extruder { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("fields")] public TcoMaterialFields? Fields { get; init; }
}
public sealed record TcoMaterialFields
{
    [JsonPropertyName("family_id")] public TcoMaterialField? FamilyId { get; init; }
    [JsonPropertyName("parked_temperature_c")] public TcoMaterialField? ParkedTemperatureC { get; init; }
    [JsonPropertyName("hold_threshold_s")] public TcoMaterialField? HoldThresholdS { get; init; }
    [JsonPropertyName("drip_observations")] public TcoDripObservations? DripObservations { get; init; }
}
public sealed record TcoMaterialField
{
    [JsonPropertyName("status")] public required string Status { get; init; }
    /// <summary>Any JSON value (schema leaves it untyped); JSON null is kept as a Null element.</summary>
    [JsonPropertyName("requested")] public required JsonElement Requested { get; init; }
    [JsonPropertyName("effective")] public required JsonElement Effective { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
}
public sealed record TcoDripObservations
{
    [JsonPropertyName("status")] public required string Status { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("matched_at_c")] public required double MatchedAtC { get; init; }
    [JsonPropertyName("selected")] public required long? Selected { get; init; }
    [JsonPropertyName("upper_bound_only")] public bool? UpperBoundOnly { get; init; }
}

// ---------- TOOLCHANGE_EVENTS ----------
public sealed record TcoToolchangeEvents
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("events")] public required ImmutableArray<TcoToolchangeEvent> Events { get; init; }
}
public sealed record TcoToolchangeEvent
{
    [JsonPropertyName("i")] public required long Index { get; init; }
    [JsonPropertyName("from")] public required long From { get; init; }
    [JsonPropertyName("to")] public required long To { get; init; }
    [JsonPropertyName("layer")] public required long Layer { get; init; }
    [JsonPropertyName("in_start")] public required bool InStart { get; init; }
    [JsonPropertyName("z")] public required double Z { get; init; }
    [JsonPropertyName("nozzle_z")] public required double NozzleZ { get; init; }
    [JsonPropertyName("x")] public required double X { get; init; }
    [JsonPropertyName("y")] public required double Y { get; init; }
    [JsonPropertyName("t_model_s")] public required double ModelTimeSeconds { get; init; }
    [JsonPropertyName("idle_s")] public required double IdleSeconds { get; init; }
    [JsonPropertyName("heater_state")] public required string HeaterState { get; init; }
    [JsonPropertyName("line")] public required long Line { get; init; }
    [JsonPropertyName("byte_offset")] public required long ByteOffset { get; init; }
    [JsonPropertyName("purge")] public required TcoEventPurge Purge { get; init; }
}
public sealed record TcoEventPurge
{
    [JsonPropertyName("dest")] public required string Destination { get; init; }
    [JsonPropertyName("volume_mm3")] public required double VolumeMm3 { get; init; }
    [JsonPropertyName("tower_mm3")] public required double TowerMm3 { get; init; }
    /// <summary>Old head's ramming volume inside tower_mm3 (S14), not the new head's purge.</summary>
    [JsonPropertyName("ramming_mm3")] public required double RammingMm3 { get; init; }
    [JsonPropertyName("dock_mm3")] public required double DockMm3 { get; init; }
}

// ---------- REGION_EXPOSURE ----------
public sealed record TcoRegionExposure
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("regions")] public required ImmutableArray<TcoRegion> Regions { get; init; }
}
public sealed record TcoRegion
{
    [JsonPropertyName("region_id")] public required long RegionId { get; init; }
    [JsonPropertyName("tool")] public required long Tool { get; init; }
    [JsonPropertyName("object")] public required string Object { get; init; }
    [JsonPropertyName("instances")] public required long Instances { get; init; }
    [JsonPropertyName("z_min")] public required double MinZ { get; init; }
    [JsonPropertyName("z_max")] public required double MaxZ { get; init; }
    [JsonPropertyName("volume_mm3")] public required double VolumeMm3 { get; init; }
    [JsonPropertyName("exposed_side_mm2")] public required double ExposedSideMm2 { get; init; }
}

// ---------- LANE_INPUT ----------
public sealed record TcoLaneInput
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("heads")] public required ImmutableArray<TcoLaneHead> Heads { get; init; }
    [JsonPropertyName("toolchanges")] public required ImmutableArray<TcoLaneToolchange> Toolchanges { get; init; }
    [JsonPropertyName("first_layer_height_mm")] public required double FirstLayerHeightMm { get; init; }
    [JsonPropertyName("tower")] public required TcoPoint2 Tower { get; init; }
    [JsonPropertyName("parts_bbox")] public required TcoBounds2? PartsBounds { get; init; }
    [JsonPropertyName("clearance")] public required TcoClearance Clearance { get; init; }
    [JsonPropertyName("speeds")] public required TcoLaneSpeeds Speeds { get; init; }
    [JsonPropertyName("lift_spacing_mm")] public required double LiftSpacingMm { get; init; }
    [JsonPropertyName("classic")] public required TcoLaneClassic Classic { get; init; }
}
public sealed record TcoLaneHead
{
    [JsonPropertyName("tool")] public required long Tool { get; init; }
    [JsonPropertyName("nozzle_mm")] public required double NozzleMm { get; init; }
    [JsonPropertyName("max_layer_height_mm")] public required double MaxLayerHeightMm { get; init; }
    [JsonPropertyName("filament_type")] public required string FilamentType { get; init; }
    [JsonPropertyName("filament_diameter_mm")] public required double FilamentDiameterMm { get; init; }
}
public sealed record TcoLaneToolchange
{
    [JsonPropertyName("i")] public required long Index { get; init; }
    [JsonPropertyName("layer")] public required long Layer { get; init; }
    [JsonPropertyName("z")] public required double Z { get; init; }
    [JsonPropertyName("from")] public required long From { get; init; }
    [JsonPropertyName("to")] public required long To { get; init; }
    [JsonPropertyName("purge_mm3")] public required double PurgeMm3 { get; init; }
    [JsonPropertyName("ramming_mm3")] public required double RammingMm3 { get; init; }
    [JsonPropertyName("t_s")] public required double TimeSeconds { get; init; }
}
public sealed record TcoPoint2
{
    [JsonPropertyName("x")] public required double X { get; init; }
    [JsonPropertyName("y")] public required double Y { get; init; }
}
public sealed record TcoBounds2
{
    [JsonPropertyName("min_x")] public required double MinX { get; init; }
    [JsonPropertyName("min_y")] public required double MinY { get; init; }
    [JsonPropertyName("max_x")] public required double MaxX { get; init; }
    [JsonPropertyName("max_y")] public required double MaxY { get; init; }
}
public sealed record TcoClearance
{
    [JsonPropertyName("radius_mm")] public required double RadiusMm { get; init; }
    [JsonPropertyName("nozzle_height_mm")] public required double NozzleHeightMm { get; init; }
    [JsonPropertyName("height_to_rod_mm")] public required double HeightToRodMm { get; init; }
    [JsonPropertyName("dist_to_rod_mm")] public required double DistToRodMm { get; init; }
    [JsonPropertyName("height_to_lid_mm")] public required double HeightToLidMm { get; init; }
}
public sealed record TcoLaneSpeeds
{
    [JsonPropertyName("wall_mm_s")] public required double WallMmPerSecond { get; init; }
    [JsonPropertyName("z_mm_s")] public required double ZMmPerSecond { get; init; }
}
/// <summary>The classic tower of the same file; all null when the file has the lane tower (LANE_PLAN emitted.tower lane).</summary>
public sealed record TcoLaneClassic
{
    [JsonPropertyName("mm3")] public required double? Mm3 { get; init; }
    [JsonPropertyName("time_s")] public required double? TimeSeconds { get; init; }
    [JsonPropertyName("width_mm")] public required double? WidthMm { get; init; }
    [JsonPropertyName("depth_mm")] public required double? DepthMm { get; init; }
}

// ---------- LANE_PLAN ----------
public sealed record TcoLanePlan
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("off_reason")] public required string OffReason { get; init; }
    [JsonPropertyName("towers")] public required ImmutableArray<TcoLaneTower> Towers { get; init; }
    [JsonPropertyName("total")] public required TcoLaneCost Total { get; init; }
    [JsonPropertyName("purge_mm3")] public required double PurgeMm3 { get; init; }
    [JsonPropertyName("classic")] public required TcoLaneClassicCost Classic { get; init; }
    [JsonPropertyName("mm3_ratio")] public required double? Mm3Ratio { get; init; }
    /// <summary>Which tower the G-code really has; absent from producers before it was added.</summary>
    [JsonPropertyName("emitted")] public TcoLaneEmitted? Emitted { get; init; }
}
/// <summary>The classic tower of the same file; both null when the file has the lane tower.</summary>
public sealed record TcoLaneClassicCost
{
    [JsonPropertyName("mm3")] public required double? Mm3 { get; init; }
    [JsonPropertyName("time_s")] public required double? TimeSeconds { get; init; }
}
public sealed record TcoLaneEmitted
{
    /// <summary>lane, classic or none.</summary>
    [JsonPropertyName("tower")] public required string Tower { get; init; }
    /// <summary>Why not the lane tower; null when it was emitted.</summary>
    [JsonPropertyName("off_reason")] public required string? OffReason { get; init; }
}
public sealed record TcoLaneCost
{
    [JsonPropertyName("mm3")] public required double Mm3 { get; init; }
    [JsonPropertyName("time_s")] public required double TimeSeconds { get; init; }
}
public sealed record TcoLaneTower
{
    [JsonPropertyName("group")] public required string Group { get; init; }
    [JsonPropertyName("tools")] public required ImmutableArray<long> Tools { get; init; }
    [JsonPropertyName("structure_tool")] public required long StructureTool { get; init; }
    [JsonPropertyName("feasible")] public required bool Feasible { get; init; }
    [JsonPropertyName("x")] public required double X { get; init; }
    [JsonPropertyName("y")] public required double Y { get; init; }
    [JsonPropertyName("side_mm")] public required double SideMm { get; init; }
    [JsonPropertyName("layer_height_mm")] public required double LayerHeightMm { get; init; }
    [JsonPropertyName("zone")] public required string Zone { get; init; }
    [JsonPropertyName("brim_mm")] public required double BrimMm { get; init; }
    [JsonPropertyName("height_mm")] public required double HeightMm { get; init; }
    [JsonPropertyName("aspect")] public required double Aspect { get; init; }
    [JsonPropertyName("layer_count")] public required long LayerCount { get; init; }
    [JsonPropertyName("lift_layers")] public required long LiftLayers { get; init; }
    [JsonPropertyName("dock_purges")] public required ImmutableArray<long> DockPurges { get; init; }
    [JsonPropertyName("time_s")] public required double TimeSeconds { get; init; }
    [JsonPropertyName("mm3")] public required double Mm3 { get; init; }
    [JsonPropertyName("parts_mm3")] public required TcoLanePartsMm3 PartsMm3 { get; init; }
    [JsonPropertyName("a_search")] public required ImmutableArray<TcoLaneSearchStep> ASearch { get; init; }
    [JsonPropertyName("visits")] public ImmutableArray<TcoLaneVisit>? Visits { get; init; }
    [JsonPropertyName("layers")] public ImmutableArray<TcoLaneLayer>? Layers { get; init; }
}
public sealed record TcoLanePartsMm3
{
    [JsonPropertyName("purge")] public required double Purge { get; init; }
    [JsonPropertyName("walls")] public required double Walls { get; init; }
    [JsonPropertyName("lift")] public required double Lift { get; init; }
    [JsonPropertyName("base")] public required double Base { get; init; }
}
public sealed record TcoLaneSearchStep
{
    [JsonPropertyName("side_mm")] public required double SideMm { get; init; }
    [JsonPropertyName("feasible")] public required bool Feasible { get; init; }
    [JsonPropertyName("rejected")] public required string Rejected { get; init; }
    [JsonPropertyName("time_s")] public required double TimeSeconds { get; init; }
    [JsonPropertyName("mm3")] public required double Mm3 { get; init; }
}
public sealed record TcoLaneVisit
{
    [JsonPropertyName("toolchange")] public required long Toolchange { get; init; }
    [JsonPropertyName("layer")] public required long Layer { get; init; }
    [JsonPropertyName("z_top")] public required double ZTop { get; init; }
    [JsonPropertyName("from_mm3")] public required double FromMm3 { get; init; }
    [JsonPropertyName("to_mm3")] public required double ToMm3 { get; init; }
    [JsonPropertyName("closes_layer")] public required bool ClosesLayer { get; init; }
    [JsonPropertyName("to_dock")] public required bool ToDock { get; init; }
    [JsonPropertyName("dock_mm3")] public required double DockMm3 { get; init; }
}
public sealed record TcoLaneLayer
{
    [JsonPropertyName("z_top")] public required double ZTop { get; init; }
    [JsonPropertyName("lift")] public required bool Lift { get; init; }
    [JsonPropertyName("wall_tool")] public required long WallTool { get; init; }
    /// <summary>Opaque per-layer landing tuples; the schema does not type their items.</summary>
    [JsonPropertyName("landings")] public required ImmutableArray<JsonElement> Landings { get; init; }
}

// ---------- tco.validation/1 (tco_validate_gcode report) ----------
public sealed record TcoValidationReport
{
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("validator_version")] public required long ValidatorVersion { get; init; }
    [JsonPropertyName("rules_version")] public required string RulesVersion { get; init; }
    [JsonPropertyName("pass")] public required bool Pass { get; init; }
    [JsonPropertyName("failures")] public required ImmutableArray<TcoValidationFinding> Failures { get; init; }
    [JsonPropertyName("warnings")] public ImmutableArray<TcoValidationFinding>? Warnings { get; init; }
    [JsonPropertyName("failure_count")] public long? FailureCount { get; init; }
    [JsonPropertyName("warning_count")] public long? WarningCount { get; init; }
}
public sealed record TcoValidationFinding
{
    /// <summary>Rule code. New rules may appear; an unknown code is still a failure.</summary>
    [JsonPropertyName("rule")] public required string Rule { get; init; }
    [JsonPropertyName("line")] public long? Line { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
    [JsonPropertyName("fallback_switches")] public ImmutableArray<string>? FallbackSwitches { get; init; }
    /// <summary>SliceCore validator only: message table code and params of <see cref="Message"/>, for showing it in the UI language.
    /// Display only; the gate reads <see cref="Rule"/>.</summary>
    [JsonPropertyName("message_id")] public string? EngineMessageId { get; init; }
    [JsonPropertyName("params")] public JsonElement? EngineParams { get; init; }
}

internal sealed class TcoTimeRowConverter : JsonConverter<TcoTimeRow>
{
    public override TcoTimeRow Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Time row must be an array.");
        reader.Read(); double t = reader.GetDouble();
        reader.Read(); long offset = reader.GetInt64();
        reader.Read(); long layer = reader.GetInt64();
        reader.Read(); long toolchange = reader.GetInt64();
        reader.Read();
        if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException("Time row must have exactly four columns.");
        return new(t, offset, layer, toolchange);
    }
    public override void Write(Utf8JsonWriter writer, TcoTimeRow value, JsonSerializerOptions options)
    {
        writer.WriteStartArray(); writer.WriteNumberValue(value.ModelTimeSeconds); writer.WriteNumberValue(value.ByteOffset);
        writer.WriteNumberValue(value.Layer); writer.WriteNumberValue(value.ToolchangeIndex); writer.WriteEndArray();
    }
}
