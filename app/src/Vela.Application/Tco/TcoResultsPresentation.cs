using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Vela.Contracts;
using Vela.Contracts.Tco;

namespace Vela.Application.Tco;

// Framework-free presentation models for the TCO panel; every number shown comes straight from the native JSON. Labels are English
// sources; the Desktop passes its translator to the *Text functions (%1%-style placeholders).

public static class TcoUiText
{
    public static string Format(Func<string, string>? tr, string source, params string[] values)
    {
        var text = tr is null ? source : tr(source);
        for (int i = 0; i < values.Length; i++) text = text.Replace("%" + (i + 1).ToString(CultureInfo.InvariantCulture) + "%", values[i], StringComparison.Ordinal);
        return text;
    }

    public static string T(Func<string, string>? tr, string source) => tr is null ? source : tr(source);
}

public sealed record TimeSegmentView(string Key, string Label, double Seconds, double Fraction);
public sealed record TimeBreakdownView(double TotalSeconds, ImmutableArray<TimeSegmentView> Segments,
    string StartSequenceSource, string FirmwareFamily, long Layers, long Toolchanges)
{
    public static TimeBreakdownView From(TcoTimeBreakdown t)
    {
        (string Key, string Label, double Seconds)[] parts =
        [
            ("motion_s", "Moving", t.MotionSeconds), ("toolchange_s", "Head changes", t.ToolchangeSeconds),
            ("heat_wait_s", "Waiting for heat", t.HeatWaitSeconds), ("purge_s", "Purging", t.PurgeSeconds),
            ("tower_wall_s", "Tower walls", t.TowerWallSeconds), ("tower_z_s", "Tower up/down moves", t.TowerZSeconds),
            ("preextrude_s", "Pre-extrusion", t.PreextrudeSeconds), ("start_sequence_s", "Start-up routine", t.StartSequenceSeconds),
        ];
        double sum = parts.Sum(p => p.Seconds);
        double scale = Math.Max(sum, t.TotalSeconds);
        var segments = parts.Select(p => new TimeSegmentView(p.Key, p.Label, p.Seconds, scale > 0 ? p.Seconds / scale : 0)).ToImmutableArray();
        return new(t.TotalSeconds, segments, t.StartSequenceSource, t.FirmwareFamily, t.Layers, t.Toolchanges);
    }
}

public sealed record HeaterSegmentView(string State, double StartSeconds, double EndSeconds, double TargetCelsius, double StartFraction, double WidthFraction);
public sealed record HeaterHeadView(long Head, ImmutableArray<HeaterSegmentView> Segments);
public sealed record HeaterPlanView(long MaxConcurrentHeating, double SpanSeconds, ImmutableArray<HeaterHeadView> Heads)
{
    public static readonly ImmutableArray<string> States = ["print", "hold", "idle", "standby", "heating"];
    public static HeaterPlanView From(TcoHeaterPlan plan, double? totalSeconds = null)
    {
        double span = totalSeconds ?? 0;
        foreach (var head in plan.Heads) foreach (var s in head.Segments) span = Math.Max(span, s.EndSeconds);
        var heads = plan.Heads.Select(h => new HeaterHeadView(h.Head, h.Segments.Select(s => new HeaterSegmentView(s.State, s.StartSeconds, s.EndSeconds,
            s.TargetCelsius, span > 0 ? s.StartSeconds / span : 0, span > 0 ? Math.Max(0, s.EndSeconds - s.StartSeconds) / span : 0)).ToImmutableArray())).ToImmutableArray();
        return new(plan.MaxConcurrentHeating, span, heads);
    }
}

public sealed record PurgeDestinationView(string Destination, string Label, long Count, double VolumeMm3, double Grams);
public sealed record PurgePlanView(double TotalVolumeMm3, double TotalGrams, ImmutableArray<PurgeDestinationView> ByDestination,
    long ShadowTowerPrimes, long ShadowHideable, double ShadowRatio, double ShadowHideableVolumeMm3, int ToolchangeCount)
{
    public static PurgePlanView From(TcoPurgePlan p)
    {
        var d = p.ByDestination;
        // The dock row only appears when the file really purged there (CLI experiment path); the app never does.
        ImmutableArray<PurgeDestinationView> rows =
        [
            new("tower", "Prime tower", d.Tower.Count, d.Tower.VolumeMm3, d.Tower.Grams),
            .. (d.Dock.Count != 0 ? [new PurgeDestinationView("dock", "Dock waste chute", d.Dock.Count, d.Dock.VolumeMm3, d.Dock.Grams)] : ImmutableArray<PurgeDestinationView>.Empty),
            new("infill", "Inside infill", d.Infill.Count, d.Infill.VolumeMm3, d.Infill.Grams),
            new("none", "Not purged", d.None.Count, d.None.VolumeMm3, d.None.Grams),
        ];
        return new(p.TotalVolumeMm3, p.TotalGrams, rows, p.S5Shadow.TowerPrimes, p.S5Shadow.Hideable, p.S5Shadow.Ratio,
            p.S5Shadow.HideableVolumeMm3, p.Toolchanges.Length);
    }
}

public sealed record TowerView(string Mode, string ModeLabel, double? X, double? Y, double? Width, double? Depth, double? BrimWidth,
    bool S4Active, string S4OffReason, string S4Text, long SkippedLayers);
public sealed record BedMeshView(bool Requested, bool Limited, long? ProbePoints, string S9OffReason, string S9Text);
public sealed record MaterialFieldView(string Field, string Requested, string Effective, string Status, string? Reason);
public sealed record MaterialBindingView(long Filament, long? Extruder, string MaterialKey, string EffectiveProfileSha256,
    string? Status, string? Reason, ImmutableArray<MaterialFieldView> Fields);
public sealed record MaterialsView(string RegistryVersion, ImmutableArray<MaterialBindingView> Bindings,
    ImmutableArray<string> UnboundEntries, ImmutableArray<long> UnboundFilaments);
public sealed record PrintSummaryView(string Calibration, double TotalSeconds, long Layers, long Toolchanges, ImmutableArray<long> ToolsUsed,
    TowerView Tower, BedMeshView BedMesh, MaterialsView? Materials)
{
    public static string S4ReasonText(string code, Func<string, string>? tr = null) => code switch
    {
        "" => TcoUiText.T(tr, "Active: the tower is printed only on filament-change layers"),
        "not_requested" => TcoUiText.T(tr, "The option is off"),
        "by_object" => TcoUiText.T(tr, "Not supported when printing object by object"),
        "tower_type" => TcoUiText.T(tr, "Not supported by the current prime tower type"),
        "near_tower" => TcoUiText.T(tr, "A part is too close to the prime tower"),
        "all_layers_needed" => TcoUiText.T(tr, "No layer could be skipped safely"),
        "not_faster" => TcoUiText.T(tr, "Skipping layers would not be faster"),
        "clearance_assertion" => TcoUiText.T(tr, "The clearance check failed"),
        _ => code,
    };
    /// <summary>"Tower only on filament-change layers" was asked for but a part near the tower made the whole tower print on every layer
    /// (s4_off_reason near_tower): the one fallback the user can fix by moving things.</summary>
    public static bool NearTowerFallback(TcoPrintSummary? s) => s?.Tower.S4OffReason == "near_tower";
    public static string S9ReasonText(string code, Func<string, string>? tr = null) => code switch
    {
        "" => TcoUiText.T(tr, "Active: only the printed area is measured"),
        "not_requested" => TcoUiText.T(tr, "The option is off"),
        "no_mesh_line" => TcoUiText.T(tr, "The printer start code has no bed leveling step"),
        "several_mesh_lines" => TcoUiText.T(tr, "The printer start code has more than one bed leveling step"),
        "no_area" => TcoUiText.T(tr, "There is no printed area to measure"),
        _ => code,
    };
    public static string TowerModeText(string mode, Func<string, string>? tr = null) => mode switch
    {
        "none" => TcoUiText.T(tr, "No prime tower"), "every_layer" => TcoUiText.T(tr, "Every layer"),
        "change_layers_only" => TcoUiText.T(tr, "Filament-change layers only"), _ => mode,
    };

    public static PrintSummaryView From(TcoPrintSummary s)
    {
        var t = s.Tower;
        // Native s4_off_message wins over the local code table.
        string s4Text = !string.IsNullOrWhiteSpace(t.S4OffMessage) ? t.S4OffMessage : S4ReasonText(t.S4OffReason);
        var tower = new TowerView(t.Mode, TowerModeText(t.Mode), t.X, t.Y, t.Width, t.Depth, t.BrimWidth,
            t.S4OffReason.Length == 0, t.S4OffReason, s4Text, t.SkippedLayers);
        var mesh = new BedMeshView(s.BedMesh.Requested, s.BedMesh.Limited, s.BedMesh.ProbePoints, s.BedMesh.S9OffReason, S9ReasonText(s.BedMesh.S9OffReason));
        MaterialsView? materials = s.MaterialsApplied is { } m
            ? new(m.RegistryVersion, m.Bindings.Select(Binding).ToImmutableArray(), m.UnboundEntries, m.UnboundFilaments)
            : null;
        return new(s.Calibration, s.TotalSeconds, s.Layers, s.Toolchanges, s.ToolsUsed, tower, mesh, materials);
    }

    private static MaterialBindingView Binding(TcoMaterialBinding b)
    {
        var fields = ImmutableArray.CreateBuilder<MaterialFieldView>();
        if (b.Fields is { } f)
        {
            Add("family_id", f.FamilyId); Add("parked_temperature_c", f.ParkedTemperatureC); Add("hold_threshold_s", f.HoldThresholdS);
            if (f.DripObservations is { } drip)
                fields.Add(new("drip_observations", "", drip.Selected?.ToString(CultureInfo.InvariantCulture) ?? "—", drip.Status, drip.Reason));
        }
        return new(b.Filament, b.Extruder, b.MaterialKey, b.EffectiveProfileSha256, b.Status, b.Reason, fields.ToImmutable());

        void Add(string name, TcoMaterialField? field)
        { if (field is not null) fields.Add(new(name, Text(field.Requested), Text(field.Effective), field.Status, field.Reason)); }
    }

    internal static string Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.TryGetDouble(out var d) ? d.ToString("0.###", CultureInfo.InvariantCulture) : value.GetRawText(),
        JsonValueKind.Null or JsonValueKind.Undefined => "—",
        _ => value.GetRawText(),
    };
}

public enum LaneGcodeTower { Classic, Lane, None }

public sealed record LaneRammingView(long Toolchange, long From, long To, double RammingMm3, double TowerMm3, double? RammingShare);
public sealed record LaneTowerRowView(string Group, ImmutableArray<long> Tools, long StructureTool, bool Feasible, double X, double Y,
    double SideMm, double BrimMm, double HeightMm, string Zone, string ZoneText, double Mm3, double TimeSeconds);
public sealed record LaneProfilePoint(double Z, double DepthMm);

/// <summary>Tower comparison. The tower the G-code really has comes from LANE_PLAN.emitted (the Print's own state, including native
/// fallbacks such as generation_failed); only when emitted is absent (older producers) it is inferred: lane when u1tco_lane_tower is on and the
/// plan is active (no off_reason, exactly one tower), else classic. With the lane tower in the file the classic baseline is null and
/// ClassicBaselineHint is set.</summary>
public sealed record LaneComparisonView(double TotalMm3, double TotalSeconds, double? ClassicMm3, double? ClassicSeconds, double? Mm3Ratio,
    double PurgeMm3, string OffReason, string OffReasonText, bool PlanActive, bool? SwitchOn, bool FromEmitted, LaneGcodeTower? GcodeTower,
    string GcodeTowerText, string? ClassicBaselineHint,
    ImmutableArray<LaneTowerRowView> Towers, ImmutableArray<LaneRammingView> Ramming, double RammingMm3, double TowerMm3,
    ImmutableArray<LaneProfilePoint> ClassicProfile)
{
    public const string SwitchKey = "u1tco_lane_tower";
    public const string ClassicBaselineHintText = "Turn off the lane tower and slice again to compare with the normal tower.";

    public static string OffReasonLabel(string code, Func<string, string>? tr = null) => code switch
    {
        "" => "",
        "no_tower_purge" => TcoUiText.T(tr, "nothing is purged on the tower"),
        "no_feasible_area" => TcoUiText.T(tr, "no room for the tower"),
        "multi_tower" => TcoUiText.T(tr, "more than one tower would be needed"),
        "switch_off" => TcoUiText.T(tr, "the option is off"),
        "single_extruder" => TcoUiText.T(tr, "one extruder prints several materials"),
        "local_z" => TcoUiText.T(tr, "the heads use different layer heights"),
        "generation_failed" => TcoUiText.T(tr, "the tower could not be generated"),
        "no_tower" => TcoUiText.T(tr, "no prime tower"),
        // Soft materials never go on the lane tower; a pause near the tower could hit a part.
        "soft_material" => TcoUiText.T(tr, "a soft or unlisted material is used, and soft materials never go on the lane tower"),
        "window" => TcoUiText.T(tr, "if the print paused at the tower, the toolhead could hit a part on its way to the waste chute; move the parts or the tower apart"),
        _ => code,
    };
    public static string ZoneLabel(string zone, Func<string, string>? tr = null)
        => zone switch { "near" => TcoUiText.T(tr, "near zone"), "far" => TcoUiText.T(tr, "far zone"), "" => "—", _ => zone };

    public string TowerText(Func<string, string>? tr = null) => DescribeTower(GcodeTower, OffReason, SwitchOn, PlanActive, FromEmitted, tr);

    public static string DescribeTower(LaneGcodeTower? tower, string reason, bool? switchOn, bool active, bool fromEmitted, Func<string, string>? tr = null)
    {
        string why = OffReasonLabel(reason, tr);
        if (fromEmitted)
            return tower switch
            {
                LaneGcodeTower.Lane => TcoUiText.T(tr, "Print file: lane tower"),
                LaneGcodeTower.None => reason is "" or "no_tower" ? TcoUiText.T(tr, "Print file: no prime tower. Each head change leaves a blob and strings where printing resumes.") : TcoUiText.Format(tr, "Print file: no prime tower (%1%). Each head change leaves a blob and strings where printing resumes.", why),
                _ => TcoUiText.Format(tr, "Print file: normal prime tower (%1%)", why),
            };
        return (switchOn, active) switch
        {
            (true, true) => TcoUiText.T(tr, "Print file: lane tower (option on, plan used)"),
            (true, false) => TcoUiText.Format(tr, "Print file: normal prime tower (option on, fell back: %1%)", why),
            (false, _) => TcoUiText.T(tr, "Print file: normal prime tower (lane tower is off)"),
            (null, true) => TcoUiText.T(tr, "Plan: usable (option state unknown; with the option on, the file gets the lane tower)"),
            (null, false) => TcoUiText.Format(tr, "Plan: fell back (%1%); the file gets the normal tower", why),
        };
    }

    public static LaneComparisonView From(TcoLanePlan plan, TcoToolchangeEvents? events, TcoPrintSummary? summary = null)
    {
        var ramming = events is null ? ImmutableArray<LaneRammingView>.Empty
            : events.Events.Select(e => new LaneRammingView(e.Index, e.From, e.To, e.Purge.RammingMm3, e.Purge.TowerMm3,
                e.Purge.TowerMm3 > 0 ? e.Purge.RammingMm3 / e.Purge.TowerMm3 : null)).ToImmutableArray();
        var towers = plan.Towers.Select(t => new LaneTowerRowView(t.Group, t.Tools, t.StructureTool, t.Feasible, t.X, t.Y, t.SideMm, t.BrimMm,
            t.HeightMm, t.Zone, ZoneLabel(t.Zone), t.Mm3, t.TimeSeconds)).ToImmutableArray();
        // The lane tower is built as exactly one tower; a complete plan with several towers falls back natively (multi_tower).
        string planReason = plan.OffReason.Length != 0 ? plan.OffReason : plan.Towers.Length != 1 ? "multi_tower" : "";
        bool active = planReason.Length == 0;
        bool? switchOn = summary is null ? null : summary.Features.Any(f => f.Key == SwitchKey && f.Value == "1");
        string reason;
        LaneGcodeTower? tower;
        if (plan.Emitted is { } emitted)
        {
            // The decoder admits only lane/classic/none.
            reason = emitted.OffReason ?? "";
            tower = emitted.Tower switch { "lane" => LaneGcodeTower.Lane, "none" => LaneGcodeTower.None, _ => LaneGcodeTower.Classic };
        }
        else
        {
            reason = planReason;
            tower = switchOn switch
            {
                true when active => LaneGcodeTower.Lane,
                null when active => null,
                _ => LaneGcodeTower.Classic,
            };
        }
        string text = DescribeTower(tower, reason, switchOn, active, plan.Emitted is not null);
        bool lane = tower == LaneGcodeTower.Lane;
        // With the lane tower in the file there is no classic baseline (null since emitted; an older producer measured
        // the lane tower itself), and PRINT_SUMMARY's depth profile describes the lane tower, not a classic one.
        var profile = tower == LaneGcodeTower.Classic && summary?.Tower.DepthProfile is { } points
            ? points.Where(p => p.Length >= 2).Select(p => new LaneProfilePoint(p[0], p[1])).ToImmutableArray()
            : ImmutableArray<LaneProfilePoint>.Empty;
        return new(plan.Total.Mm3, plan.Total.TimeSeconds, lane ? null : plan.Classic.Mm3, lane ? null : plan.Classic.TimeSeconds,
            lane ? null : plan.Mm3Ratio, plan.PurgeMm3, reason, OffReasonLabel(reason), active, switchOn, plan.Emitted is not null, tower, text,
            lane ? ClassicBaselineHintText : null, towers, ramming, ramming.Sum(r => r.RammingMm3), ramming.Sum(r => r.TowerMm3), profile);
    }
}
/// <summary>Lazy per-(job, epoch) cache of the retained job's query answers. PRINT_SUMMARY arrives eagerly with the slice reply; the rest
/// are fetched when the panel expands. Pinned jobs (kept results of other plates, whose jobs the Worker no longer holds) keep their
/// answers.</summary>
public sealed class TcoJobResultsCache(ITcoJobQueries queries)
{
    private readonly Lock gate = new();
    private readonly Dictionary<(TcoJobKey, string), object> answers = [];
    private readonly HashSet<TcoJobKey> pinned = [];
    private TcoJobKey? current;

    public void Pin(IEnumerable<TcoJobKey> jobs)
    {
        lock (gate)
        {
            pinned.Clear(); pinned.UnionWith(jobs);
            foreach (var key in answers.Keys.Where(k => k.Item1 != current && !pinned.Contains(k.Item1)).ToArray()) answers.Remove(key);
        }
    }

    public void Forget(TcoJobKey job)
    {
        lock (gate)
        {
            if (pinned.Contains(job)) return;
            foreach (var key in answers.Keys.Where(k => k.Item1 == job).ToArray()) answers.Remove(key);
            if (current == job) current = null;
        }
    }

    public int CachedAnswers(TcoJobKey job) { lock (gate) return answers.Keys.Count(k => k.Item1 == job); }

    public Task<KernelResult<TcoTimeBreakdown>> TimeBreakdownAsync(TcoJobKey job, CancellationToken ct) => GetAsync(job, TcoQueryNames.TimeBreakdown, b => TcoQueryDecoder.DecodeTimeBreakdown(b.Span), ct);
    public Task<KernelResult<TcoHeaterPlan>> HeaterPlanAsync(TcoJobKey job, CancellationToken ct) => GetAsync(job, TcoQueryNames.HeaterPlan, b => TcoQueryDecoder.DecodeHeaterPlan(b.Span), ct);
    public Task<KernelResult<TcoPurgePlan>> PurgePlanAsync(TcoJobKey job, CancellationToken ct) => GetAsync(job, TcoQueryNames.PurgePlan, b => TcoQueryDecoder.DecodePurgePlan(b.Span), ct);
    public Task<KernelResult<TcoToolchangeEvents>> ToolchangeEventsAsync(TcoJobKey job, CancellationToken ct) => GetAsync(job, TcoQueryNames.ToolchangeEvents, b => TcoQueryDecoder.DecodeToolchangeEvents(b.Span), ct);
    public Task<KernelResult<TcoLaneInput>> LaneInputAsync(TcoJobKey job, CancellationToken ct) => GetAsync(job, TcoQueryNames.LaneInput, b => TcoQueryDecoder.DecodeLaneInput(b.Span), ct);
    public Task<KernelResult<TcoLanePlan>> LanePlanAsync(TcoJobKey job, CancellationToken ct) => GetAsync(job, TcoQueryNames.LanePlan, b => TcoQueryDecoder.DecodeLanePlan(b.Span), ct);
    public Task<KernelResult<TcoRegionExposure>> RegionExposureAsync(TcoJobKey job, CancellationToken ct) => GetAsync(job, TcoQueryNames.RegionExposure, b => TcoQueryDecoder.DecodeRegionExposure(b.Span), ct);

    public async Task<KernelResult<ImmutableArray<TcoTimeRow>>> TimeTableAsync(TcoJobKey job, CancellationToken ct)
    {
        lock (gate) { Retarget(job); if (answers.TryGetValue((job, "#time-table"), out var hit)) return new(ErrorCode.Success, (ImmutableArray<TcoTimeRow>)hit); }
        var result = await queries.GetTimeTableAsync(job, ct).ConfigureAwait(false);
        if (result.IsSuccess) lock (gate) if (current == job || pinned.Contains(job)) answers[(job, "#time-table")] = result.Value;
        return result;
    }

    public void Invalidate() { lock (gate) { answers.Clear(); pinned.Clear(); current = null; } }

    private async Task<KernelResult<T>> GetAsync<T>(TcoJobKey job, string query, Func<ReadOnlyMemory<byte>, KernelResult<T>> decode, CancellationToken ct) where T : class
    {
        lock (gate) { Retarget(job); if (answers.TryGetValue((job, query), out var hit)) return new(ErrorCode.Success, (T)hit); }
        var fetched = await queries.QueryAsync(job, [query], ct).ConfigureAwait(false);
        if (!fetched.IsSuccess) return new(fetched.ErrorCode, null, fetched.Message);
        var answer = fetched.Value.Single();
        if (!answer.IsOk) return new(answer.TcoStatus == "TCO_E_STATE" ? ErrorCode.ProtocolMismatch : ErrorCode.InternalError, null, answer.TcoStatus + ": " + answer.Message);
        var decoded = decode(answer.Json);
        if (decoded.IsSuccess) lock (gate) if (current == job || pinned.Contains(job)) answers[(job, query)] = decoded.Value!;
        return decoded;
    }

    private void Retarget(TcoJobKey job)
    {
        if (current == job) return;
        // A pinned job answers from the cache; switching to it keeps the previous job's answers when that one is pinned too.
        foreach (var key in answers.Keys.Where(k => k.Item1 != job && !pinned.Contains(k.Item1)).ToArray()) answers.Remove(key);
        current = job;
    }
}
