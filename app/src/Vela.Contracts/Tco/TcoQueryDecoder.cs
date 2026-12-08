using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Vela.Contracts.Tco;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(TcoTimeBreakdown))]
[JsonSerializable(typeof(TcoHeaterPlan))]
[JsonSerializable(typeof(TcoPurgePlan))]
[JsonSerializable(typeof(TcoPrintSummary))]
[JsonSerializable(typeof(TcoToolchangeEvents))]
[JsonSerializable(typeof(TcoRegionExposure))]
[JsonSerializable(typeof(TcoLaneInput))]
[JsonSerializable(typeof(TcoLanePlan))]
[JsonSerializable(typeof(TcoValidationReport))]
internal sealed partial class TcoQueryJsonContext : JsonSerializerContext;

/// <summary>Strict decoder for the tco_get_json answers and the validation report. Missing required fields, wrong types, nulls in
/// non-nullable fields, duplicate keys, wrong schema ids, unknown enum values and values below the published minimum are errors.
/// Unknown fields are ignored (schemas only grow).</summary>
public static class TcoQueryDecoder
{
    public const int MaximumJsonBytes = 4 * 1024 * 1024;
    public const int MaximumDepth = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly TcoQueryJsonContext Context = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = MaximumDepth,
        NumberHandling = JsonNumberHandling.Strict,
    });

    public static KernelResult<TcoTimeBreakdown> DecodeTimeBreakdown(ReadOnlySpan<byte> json) => Decode(json, Context.TcoTimeBreakdown, Check);
    public static KernelResult<TcoHeaterPlan> DecodeHeaterPlan(ReadOnlySpan<byte> json) => Decode(json, Context.TcoHeaterPlan, Check);
    public static KernelResult<TcoPurgePlan> DecodePurgePlan(ReadOnlySpan<byte> json) => Decode(json, Context.TcoPurgePlan, Check);
    public static KernelResult<TcoPrintSummary> DecodePrintSummary(ReadOnlySpan<byte> json) => Decode(json, Context.TcoPrintSummary, Check);
    public static KernelResult<TcoToolchangeEvents> DecodeToolchangeEvents(ReadOnlySpan<byte> json) => Decode(json, Context.TcoToolchangeEvents, Check);
    public static KernelResult<TcoRegionExposure> DecodeRegionExposure(ReadOnlySpan<byte> json) => Decode(json, Context.TcoRegionExposure, Check);
    public static KernelResult<TcoLaneInput> DecodeLaneInput(ReadOnlySpan<byte> json) => Decode(json, Context.TcoLaneInput, Check);
    public static KernelResult<TcoLanePlan> DecodeLanePlan(ReadOnlySpan<byte> json) => Decode(json, Context.TcoLanePlan, Check);
    public static KernelResult<TcoValidationReport> DecodeValidation(ReadOnlySpan<byte> json) => Decode(json, Context.TcoValidationReport, Check);

    private static KernelResult<T> Decode<T>(ReadOnlySpan<byte> json, JsonTypeInfo<T> info, Action<T> check) where T : class
    {
        if (json.IsEmpty || json.Length > MaximumJsonBytes) return new(ErrorCode.InvalidArgument, null, "TCO JSON byte budget exceeded.");
        try
        {
            _ = StrictUtf8.GetCharCount(json);
            var value = JsonSerializer.Deserialize(json, info);
            if (value is null) return new(ErrorCode.ProtocolMismatch, null, "TCO JSON is null.");
            check(value);
            return new(ErrorCode.Success, value);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException or FormatException or OverflowException)
        { return new(ErrorCode.ProtocolMismatch, null, typeof(T).Name + ": " + ex.Message); }
    }

    // ---------- semantic checks (schema const / enum / minimum) ----------
    private static void Schema(string actual, string expected) { if (actual != expected) throw new JsonException($"Expected schema {expected}, got {actual}."); }
    private static void Enum(string value, string field, params string[] allowed) { if (Array.IndexOf(allowed, value) < 0) throw new JsonException($"Unknown {field} value '{value}'."); }
    private static void Min(double value, string field, double minimum = 0) { if (!double.IsFinite(value) || value < minimum) throw new JsonException($"{field} below minimum {minimum}."); }
    private static void Min(long value, string field, long minimum = 0) { if (value < minimum) throw new JsonException($"{field} below minimum {minimum}."); }
    private static void Present<T>(ImmutableArray<T> array, string field) { if (array.IsDefault) throw new JsonException($"{field} is missing."); }

    private static void Check(TcoTimeBreakdown v)
    {
        Schema(v.Schema, "tco.time_breakdown/1");
        Enum(v.FirmwareFamily, "firmware_family", "official", "paxx");
        Enum(v.StartSequenceSource, "start_sequence_source", "calibration", "simulated");
        Min(v.TotalSeconds, "total_s"); Min(v.MotionSeconds, "motion_s"); Min(v.ToolchangeSeconds, "toolchange_s");
        Min(v.HeatWaitSeconds, "heat_wait_s"); Min(v.PurgeSeconds, "purge_s"); Min(v.TowerWallSeconds, "tower_wall_s");
        Min(v.TowerZSeconds, "tower_z_s"); Min(v.PreextrudeSeconds, "preextrude_s"); Min(v.StartSequenceSeconds, "start_sequence_s");
        Min(v.Toolchanges, "toolchanges"); Min(v.Layers, "layers");
        Min(v.Planner.MotionSeconds, "planner.motion_s"); Min(v.Planner.Restarts, "planner.restarts");
        Min(v.Planner.RestartSeconds, "planner.restart_s"); Min(v.Planner.DwellSeconds, "planner.dwell_s");
        Present(v.TimeTable, "time_table");
        foreach (var r in v.TimeTable)
        { Min(r.ModelTimeSeconds, "time_table.t"); Min(r.ByteOffset, "time_table.offset"); Min(r.Layer, "time_table.layer"); Min(r.ToolchangeIndex, "time_table.toolchange"); }
    }
    private static void Check(TcoHeaterPlan v)
    {
        Schema(v.Schema, "tco.heater_plan/1");
        Min(v.MaxConcurrentHeating, "max_concurrent_heating", 1);
        Present(v.Heads, "heads");
        foreach (var h in v.Heads)
        {
            Min(h.Head, "head"); Present(h.Segments, "segments");
            foreach (var s in h.Segments)
            {
                Min(s.StartSeconds, "t0"); Min(s.EndSeconds, "t1");
                if (!double.IsFinite(s.TargetCelsius)) throw new JsonException("target_c must be finite.");
                Enum(s.State, "segment state", "print", "hold", "idle", "standby", "heating");
            }
        }
    }
    private static readonly string[] PurgeDestinations = ["tower", "dock", "infill", "none"];
    private static void Check(TcoPurgePlan v)
    {
        Schema(v.Schema, "tco.purge_plan/1");
        Min(v.TotalVolumeMm3, "total_volume_mm3"); Min(v.TotalGrams, "total_grams");
        foreach (var t in new[] { v.ByDestination.Tower, v.ByDestination.Dock, v.ByDestination.Infill, v.ByDestination.None })
        { Min(t.Count, "by_dest.count"); Min(t.VolumeMm3, "by_dest.volume_mm3"); Min(t.Grams, "by_dest.grams"); }
        Min(v.S5Shadow.TowerPrimes, "s5_shadow.tower_primes"); Min(v.S5Shadow.Hideable, "s5_shadow.hideable");
        Min(v.S5Shadow.Ratio, "s5_shadow.ratio"); if (v.S5Shadow.Ratio > 1) throw new JsonException("s5_shadow.ratio above 1.");
        Min(v.S5Shadow.HideableVolumeMm3, "s5_shadow.hideable_volume_mm3");
        Present(v.Toolchanges, "toolchanges");
        foreach (var c in v.Toolchanges)
        {
            Min(c.Index, "i", 1); Min(c.From, "from"); Min(c.To, "to"); Enum(c.Destination, "dest", PurgeDestinations);
            Min(c.VolumeMm3, "volume_mm3"); Min(c.Grams, "grams"); Min(c.RequiredMm3, "required_mm3"); Min(c.AvailableMm3, "available_mm3");
            Enum(c.NotHideableReason, "not_hideable_reason", "", "not_tower", "first_layer", "soluble", "near_top", "insufficient_infill");
        }
    }
    private static readonly string[] MaterialFieldStatus = ["applied", "not_applicable", "unsupported", "no_consumer", "inactive"];
    private static void Check(TcoPrintSummary v)
    {
        Schema(v.Schema, "tco.print_summary/1");
        Min(v.TotalSeconds, "total_s"); Min(v.Toolchanges, "toolchanges"); Min(v.Layers, "layers"); Min(v.ToolchangeLayers, "toolchange_layers");
        Present(v.ToolsUsed, "tools_used"); foreach (var t in v.ToolsUsed) Min(t, "tools_used");
        Present(v.Features, "features");
        var tower = v.Tower;
        Enum(tower.Mode, "tower.mode", "none", "every_layer", "change_layers_only");
        // s4_off_reason: the schema says "new codes may be added"; unknown codes are shown raw, not rejected.
        Min(tower.SkippedLayers, "tower.skipped_layers");
        if (tower.Width is { } w) Min(w, "tower.width");
        if (tower.Depth is { } d) Min(d, "tower.depth");
        if (tower.BrimWidth is { } b) Min(b, "tower.brim_width");
        if (tower.ClassicPeakDepthMm is { } c) Min(c, "tower.classic_peak_depth_mm");
        Enum(v.BedMesh.S9OffReason, "bed_mesh.s9_off_reason", "", "not_requested", "no_mesh_line", "several_mesh_lines", "no_area");
        if (v.MaterialsApplied is { } m)
        {
            if (m.MaterialsVersion != 1) throw new JsonException("materials_applied.materials_version must be 1.");
            if (m.FamilyRegistry != "tco.material_families/1") throw new JsonException("Unknown materials_applied.family_registry.");
            Present(m.Bindings, "bindings"); Present(m.UnboundEntries, "unbound_entries"); Present(m.UnboundFilaments, "unbound_filaments");
            foreach (var f in m.UnboundFilaments) Min(f, "unbound_filaments");
            foreach (var binding in m.Bindings)
            {
                Min(binding.Filament, "bindings.filament");
                if (binding.Extruder is { } e) Min(e, "bindings.extruder", 1);
                if (binding.Status is { } s) Enum(s, "bindings.status", "not_applicable");
                if (binding.Fields is { } fields)
                {
                    foreach (var field in new[] { fields.FamilyId, fields.ParkedTemperatureC, fields.HoldThresholdS })
                        if (field is not null) Enum(field.Status, "material field status", MaterialFieldStatus);
                    if (fields.DripObservations is { } drip)
                    {
                        Enum(drip.Status, "drip_observations.status", "no_consumer", "not_applicable");
                        if (drip.Selected is { } sel) Min(sel, "drip_observations.selected");
                    }
                }
            }
        }
    }
    private static void Check(TcoToolchangeEvents v)
    {
        Schema(v.Schema, "tco.toolchange_events/1");
        Present(v.Events, "events");
        foreach (var e in v.Events)
        {
            Min(e.Index, "i", 1); Min(e.From, "from"); Min(e.To, "to"); Min(e.Layer, "layer"); Min(e.ModelTimeSeconds, "t_model_s");
            Min(e.Line, "line", 1); Min(e.ByteOffset, "byte_offset"); Enum(e.HeaterState, "heater_state", "first", "hold", "standby");
            Enum(e.Purge.Destination, "purge.dest", PurgeDestinations);
            Min(e.Purge.VolumeMm3, "purge.volume_mm3"); Min(e.Purge.TowerMm3, "purge.tower_mm3");
            Min(e.Purge.RammingMm3, "purge.ramming_mm3"); Min(e.Purge.DockMm3, "purge.dock_mm3");
        }
    }
    private static void Check(TcoRegionExposure v)
    {
        Schema(v.Schema, "tco.region_exposure/1");
        Present(v.Regions, "regions");
        foreach (var r in v.Regions)
        { Min(r.RegionId, "region_id", 1); Min(r.Tool, "tool"); Min(r.Instances, "instances", 1); Min(r.VolumeMm3, "volume_mm3"); Min(r.ExposedSideMm2, "exposed_side_mm2"); }
    }
    private static void Check(TcoLaneInput v)
    {
        Schema(v.Schema, "tco.lane_input/1");
        Present(v.Heads, "heads"); Present(v.Toolchanges, "toolchanges");
        foreach (var h in v.Heads) Min(h.Tool, "heads.tool");
        foreach (var t in v.Toolchanges) { Min(t.Index, "toolchanges.i", 1); Min(t.Layer, "toolchanges.layer"); Min(t.PurgeMm3, "purge_mm3"); Min(t.RammingMm3, "ramming_mm3"); }
    }
    private static readonly string[] LaneEmittedOffReasons =
        ["switch_off", "single_extruder", "local_z", "no_tower_purge", "no_feasible_area", "multi_tower", "generation_failed", "no_tower"];
    private static void Check(TcoLanePlan v)
    {
        Schema(v.Schema, "tco.lane_plan/1");
        Enum(v.OffReason, "off_reason", "", "no_tower_purge", "no_feasible_area");
        if (v.Emitted is { } emitted)
        {
            Enum(emitted.Tower, "emitted.tower", "lane", "classic", "none");
            // null exactly when the lane tower was emitted.
            if ((emitted.Tower == "lane") != (emitted.OffReason is null))
                throw new JsonException("emitted.off_reason must be null exactly when emitted.tower is lane.");
            if (emitted.OffReason is { } reason) Enum(reason, "emitted.off_reason", LaneEmittedOffReasons);
        }
        Present(v.Towers, "towers");
        foreach (var t in v.Towers)
        {
            Enum(t.Zone, "tower.zone", "", "near", "far");
            Present(t.Tools, "tower.tools"); Present(t.DockPurges, "tower.dock_purges"); Present(t.ASearch, "tower.a_search");
            foreach (var s in t.ASearch) Enum(s.Rejected, "a_search.rejected", "", "too_small", "layer_time", "aspect", "near_zone", "bed", "lift");
            if (t.Visits is { } visits) foreach (var visit in visits) { Min(visit.Toolchange, "visits.toolchange", 1); Min(visit.DockMm3, "visits.dock_mm3"); }
            if (t.Layers is { } layers) foreach (var layer in layers) Present(layer.Landings, "layers.landings");
        }
    }
    private static void Check(TcoValidationReport v)
    {
        Schema(v.Schema, "tco.validation/1");
        Min(v.ValidatorVersion, "validator_version", 1);
        Present(v.Failures, "failures");
        foreach (var f in v.Failures) if (string.IsNullOrEmpty(f.Rule)) throw new JsonException("Failure without rule.");
    }
}
