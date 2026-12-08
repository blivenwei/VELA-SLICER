using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Vela.Contracts.TcoTyped;

// Schema-driven immutable wire records only. Counts use the explicitly bounded
// host Int64 representation; decoder reports Unsupported outside that domain.
public sealed record TcoPrintSummaryDto(
 [property: JsonPropertyName("schema")] string Schema,
 [property: JsonPropertyName("calibration")] string Calibration,
 [property: JsonPropertyName("total_s")] double TotalSeconds,
 [property: JsonPropertyName("toolchanges")] long Toolchanges,
 [property: JsonPropertyName("last_toolchange_z")] double LastToolchangeZ,
 [property: JsonPropertyName("layers")] long Layers,
 [property: JsonPropertyName("toolchange_layers")] long ToolchangeLayers,
 [property: JsonPropertyName("tools_used")] ImmutableArray<long> ToolsUsed,
 [property: JsonPropertyName("extrusion_bbox")] TcoExtrusionBoundsDto? ExtrusionBounds,
 [property: JsonPropertyName("tower")] TcoTowerDto Tower,
 [property: JsonPropertyName("tower_time_without_s6_s")] double? TowerTimeWithoutS6Seconds,
 [property: JsonPropertyName("bed_mesh")] TcoBedMeshDto BedMesh,
 [property: JsonPropertyName("features")] ImmutableArray<TcoFeatureDto> Features,
 [property: JsonPropertyName("materials_applied")] TcoMaterialsAppliedDto? MaterialsApplied);
public sealed record TcoExtrusionBoundsDto(
 [property: JsonPropertyName("min_x")] double MinX, [property: JsonPropertyName("min_y")] double MinY,
 [property: JsonPropertyName("max_x")] double MaxX, [property: JsonPropertyName("max_y")] double MaxY,
 [property: JsonPropertyName("max_z")] double MaxZ);
public sealed record TcoTowerDto(
 [property: JsonPropertyName("mode")] string Mode,
 [property: JsonPropertyName("s4_off_reason")] string S4OffReason,
 [property: JsonPropertyName("s4_off_message")] string S4OffMessage,
 [property: JsonPropertyName("skipped_layers")] long SkippedLayers,
 [property: JsonPropertyName("first_skipped_z")] double FirstSkippedZ,
 [property: JsonPropertyName("x")] double? X = null, [property: JsonPropertyName("y")] double? Y = null,
 [property: JsonPropertyName("width")] double? Width = null, [property: JsonPropertyName("depth")] double? Depth = null,
 [property: JsonPropertyName("brim_width")] double? BrimWidth = null,
 [property: JsonPropertyName("classic_peak_depth_mm")] double? ClassicPeakDepthMm = null,
 [property: JsonPropertyName("needed_depth_mm")] TcoDepthStatsDto? NeededDepthMm = null,
 [property: JsonPropertyName("needed_depth_by_layer")] ImmutableArray<ImmutableArray<double>>? NeededDepthByLayer = null,
 [property: JsonPropertyName("depth_profile")] ImmutableArray<ImmutableArray<double>>? DepthProfile = null);
public sealed record TcoDepthStatsDto(
 [property: JsonPropertyName("p50")] double P50, [property: JsonPropertyName("p90")] double P90,
 [property: JsonPropertyName("max")] double Max, [property: JsonPropertyName("mean")] double Mean);
// Receipt of the calibration's materials block: what the job accepted and what took effect.
public sealed record TcoMaterialsAppliedDto(
 [property: JsonPropertyName("materials_version")] long MaterialsVersion,
 [property: JsonPropertyName("family_registry")] string FamilyRegistry,
 [property: JsonPropertyName("registry_version")] string RegistryVersion,
 [property: JsonPropertyName("bindings")] ImmutableArray<TcoMaterialBindingDto> Bindings,
 [property: JsonPropertyName("unbound_entries")] ImmutableArray<string> UnboundEntries,
 [property: JsonPropertyName("unbound_filaments")] ImmutableArray<long> UnboundFilaments);
public sealed record TcoMaterialBindingDto(
 [property: JsonPropertyName("filament")] long Filament,
 [property: JsonPropertyName("material_key")] string MaterialKey,
 [property: JsonPropertyName("effective_profile_sha256")] string EffectiveProfileSha256,
 [property: JsonPropertyName("extruder")] long? Extruder,
 [property: JsonPropertyName("status")] string? Status = null,
 [property: JsonPropertyName("reason")] string? Reason = null,
 [property: JsonPropertyName("fields")] TcoMaterialFieldsDto? Fields = null);
public sealed record TcoMaterialFieldsDto(
 [property: JsonPropertyName("family_id")] TcoMaterialFieldDto? FamilyId = null,
 [property: JsonPropertyName("parked_temperature_c")] TcoMaterialFieldDto? ParkedTemperatureC = null,
 [property: JsonPropertyName("hold_threshold_s")] TcoMaterialFieldDto? HoldThresholdSeconds = null,
 [property: JsonPropertyName("drip_observations")] TcoDripObservationsDto? DripObservations = null);
// requested/effective carry whatever value the material entry sent (any JSON type).
public sealed record TcoMaterialFieldDto(
 [property: JsonPropertyName("status")] string Status,
 [property: JsonPropertyName("requested")] System.Text.Json.JsonElement Requested,
 [property: JsonPropertyName("effective")] System.Text.Json.JsonElement Effective,
 [property: JsonPropertyName("reason")] string? Reason = null);
public sealed record TcoDripObservationsDto(
 [property: JsonPropertyName("status")] string Status,
 [property: JsonPropertyName("matched_at_c")] double MatchedAtC,
 [property: JsonPropertyName("selected")] long? Selected,
 [property: JsonPropertyName("reason")] string? Reason = null,
 [property: JsonPropertyName("upper_bound_only")] bool? UpperBoundOnly = null);
public sealed record TcoBedMeshDto(
 [property: JsonPropertyName("requested")] bool Requested, [property: JsonPropertyName("limited")] bool Limited,
 [property: JsonPropertyName("probe_points")] long? ProbePoints, [property: JsonPropertyName("s9_off_reason")] string S9OffReason);
public sealed record TcoFeatureDto([property: JsonPropertyName("key")] string Key, [property: JsonPropertyName("value")] string Value);

public sealed record TcoToolchangeEventsDto([property: JsonPropertyName("schema")] string Schema,
 [property: JsonPropertyName("events")] ImmutableArray<TcoToolchangeEventDto> Events);
public sealed record TcoToolchangeEventDto(
 [property: JsonPropertyName("i")] long Index, [property: JsonPropertyName("from")] long From,
 [property: JsonPropertyName("to")] long To, [property: JsonPropertyName("layer")] long Layer,
 [property: JsonPropertyName("in_start")] bool InStart, [property: JsonPropertyName("z")] double Z,
 [property: JsonPropertyName("nozzle_z")] double NozzleZ, [property: JsonPropertyName("x")] double X,
 [property: JsonPropertyName("y")] double Y, [property: JsonPropertyName("t_model_s")] double ModelTimeSeconds,
 [property: JsonPropertyName("idle_s")] double IdleSeconds, [property: JsonPropertyName("heater_state")] string HeaterState,
 [property: JsonPropertyName("line")] long Line, [property: JsonPropertyName("byte_offset")] long ByteOffset,
 [property: JsonPropertyName("purge")] TcoEventPurgeDto Purge);
public sealed record TcoEventPurgeDto([property: JsonPropertyName("dest")] string Destination,
 [property: JsonPropertyName("volume_mm3")] double VolumeMm3, [property: JsonPropertyName("tower_mm3")] double TowerMm3,
 [property: JsonPropertyName("ramming_mm3")] double RammingMm3, [property: JsonPropertyName("dock_mm3")] double DockMm3);

public sealed record TcoTimeBreakdownDto(
 [property: JsonPropertyName("schema")] string Schema, [property: JsonPropertyName("firmware_family")] string FirmwareFamily,
 [property: JsonPropertyName("total_s")] double TotalSeconds, [property: JsonPropertyName("motion_s")] double MotionSeconds,
 [property: JsonPropertyName("toolchange_s")] double ToolchangeSeconds, [property: JsonPropertyName("heat_wait_s")] double HeatWaitSeconds,
 [property: JsonPropertyName("purge_s")] double PurgeSeconds, [property: JsonPropertyName("tower_wall_s")] double TowerWallSeconds,
 [property: JsonPropertyName("tower_z_s")] double TowerZSeconds, [property: JsonPropertyName("preextrude_s")] double PreextrudeSeconds,
 [property: JsonPropertyName("start_sequence_s")] double StartSequenceSeconds,
 [property: JsonPropertyName("start_sequence_source")] string StartSequenceSource,
 [property: JsonPropertyName("toolchanges")] long Toolchanges, [property: JsonPropertyName("layers")] long Layers,
 [property: JsonPropertyName("planner")] TcoPlannerDto Planner,
 [property: JsonPropertyName("time_table")] ImmutableArray<TcoTypedTimeRow> TimeTable);
public sealed record TcoPlannerDto([property: JsonPropertyName("motion_s")] double MotionSeconds,
 [property: JsonPropertyName("restarts")] long Restarts, [property: JsonPropertyName("restart_s")] double RestartSeconds,
 [property: JsonPropertyName("dwell_s")] double DwellSeconds);
public sealed record TcoTypedTimeRow(double ModelTimeSeconds, long ByteOffset, long Layer, long ToolchangeIndex);

public sealed record TcoHeaterPlanDto([property: JsonPropertyName("schema")] string Schema,
 [property: JsonPropertyName("max_concurrent_heating")] long MaxConcurrentHeating,
 [property: JsonPropertyName("heads")] ImmutableArray<TcoHeaterHeadDto> Heads);
public sealed record TcoHeaterHeadDto([property: JsonPropertyName("head")] long Head,
 [property: JsonPropertyName("segments")] ImmutableArray<TcoHeaterSegmentDto> Segments);
public sealed record TcoHeaterSegmentDto([property: JsonPropertyName("t0")] double StartSeconds,
 [property: JsonPropertyName("t1")] double EndSeconds, [property: JsonPropertyName("state")] string State,
 [property: JsonPropertyName("target_c")] double TargetCelsius);

public sealed record TcoPurgePlanDto([property: JsonPropertyName("schema")] string Schema,
 [property: JsonPropertyName("total_volume_mm3")] double TotalVolumeMm3, [property: JsonPropertyName("total_grams")] double TotalGrams,
 [property: JsonPropertyName("by_dest")] TcoPurgeDestinationsDto ByDestination,
 [property: JsonPropertyName("s5_shadow")] TcoS5ShadowDto S5Shadow,
 [property: JsonPropertyName("toolchanges")] ImmutableArray<TcoPurgeChangeDto> Toolchanges);
// Published N4 shadow analysis only; these values do not claim a changed toolpath.
public sealed record TcoS5ShadowDto(
 [property: JsonPropertyName("tower_primes")] long TowerPrimes,
 [property: JsonPropertyName("hideable")] long Hideable,
 [property: JsonPropertyName("ratio")] double Ratio,
 [property: JsonPropertyName("hideable_volume_mm3")] double HideableVolumeMm3);
public sealed record TcoPurgeDestinationsDto([property: JsonPropertyName("tower")] TcoPurgeTotalDto Tower,
 [property: JsonPropertyName("dock")] TcoPurgeTotalDto Dock, [property: JsonPropertyName("infill")] TcoPurgeTotalDto Infill,
 [property: JsonPropertyName("none")] TcoPurgeTotalDto None);
public sealed record TcoPurgeTotalDto([property: JsonPropertyName("count")] long Count,
 [property: JsonPropertyName("volume_mm3")] double VolumeMm3, [property: JsonPropertyName("grams")] double Grams);
public sealed record TcoPurgeChangeDto([property: JsonPropertyName("i")] long Index,
 [property: JsonPropertyName("from")] long From, [property: JsonPropertyName("to")] long To,
 [property: JsonPropertyName("dest")] string Destination, [property: JsonPropertyName("volume_mm3")] double VolumeMm3,
 [property: JsonPropertyName("grams")] double Grams, [property: JsonPropertyName("hideable")] bool Hideable,
 [property: JsonPropertyName("not_hideable_reason")] string NotHideableReason,
 [property: JsonPropertyName("required_mm3")] double RequiredMm3,
 [property: JsonPropertyName("available_mm3")] double AvailableMm3);

public sealed record TcoRegionExposureDto([property: JsonPropertyName("schema")] string Schema,
 [property: JsonPropertyName("regions")] ImmutableArray<TcoRegionDto> Regions);
public sealed record TcoRegionDto([property: JsonPropertyName("region_id")] long RegionId,
 [property: JsonPropertyName("tool")] long Tool, [property: JsonPropertyName("object")] string Object,
 [property: JsonPropertyName("instances")] long Instances, [property: JsonPropertyName("z_min")] double MinZ,
 [property: JsonPropertyName("z_max")] double MaxZ, [property: JsonPropertyName("volume_mm3")] double VolumeMm3,
 [property: JsonPropertyName("exposed_side_mm2")] double ExposedSideMm2);
