using System.Text.Json;

namespace Vela.Contracts;

/// <summary>Optional TCO input of a slice. Absent = no calibration is injected and the native built-in v0 table applies.
/// <see cref="CalibrationBase"/> is the factory table (tco.calibration/1 without "materials"); <see cref="Materials"/> the materials
/// block without effective_profile_sha256 (the Worker fills them). <see cref="ConfigurationOverridesJson"/> is a flat JSON object of
/// string values written to the slice context before the job is acquired (u1tco_* switches); it must not contain u1tco_machine_calibration.</summary>
public sealed record TcoSliceRequest(
    JsonElement? CalibrationBase = null,
    string? CalibrationBaseSha256 = null,
    JsonElement? Materials = null,
    string? ConfigurationOverridesJson = null,
    Guid SessionId = default);

public sealed record TcoJobFingerprint(uint Filament, string Sha256);

/// <summary>Retained job identity and first results, returned as data.tcoJob of a successful slice. CalibrationJson is the exact
/// UTF-8 text passed to tco_set_machine_calibration (hashes to CalibrationSha256), null when none.</summary>
public sealed record TcoJobSummary(
    Guid JobId,
    ulong InputEpoch,
    ulong SliceEpoch,
    ulong ResultGeneration,
    ulong LeaseCookie,
    string? CalibrationSha256,
    string? CalibrationJson,
    IReadOnlyList<TcoJobFingerprint> Fingerprints,
    string GcodeSha256,
    long GcodeLength,
    JsonElement? PrintSummary,
    JsonElement? Validation,
    JsonElement? Header,
    IReadOnlyList<string> Warnings);

/// <summary>tco-job-query request. Query names: PRINT_SUMMARY, TOOLCHANGE_EVENTS, TIME_BREAKDOWN, HEATER_PLAN, PURGE_PLAN,
/// REGION_EXPOSURE, LANE_INPUT, LANE_PLAN; other names are refused natively.</summary>
public sealed record TcoJobQueryRequest(Guid SessionId, Guid JobId, ulong InputEpoch, ulong SliceEpoch, IReadOnlyList<string> Queries);

/// <summary>One query outcome. TcoStatus is the raw native name (TCO_OK, TCO_E_ARG, ...).</summary>
public sealed record TcoJobQueryResult(string Query, string TcoStatus, ErrorCode ErrorCode, JsonElement? Json, string? Message = null);

public sealed record TcoJobQueryReply(Guid JobId, ulong InputEpoch, ulong SliceEpoch, IReadOnlyList<TcoJobQueryResult> Results);

public sealed record TcoJobTimeTableRequest(Guid SessionId, Guid JobId, ulong InputEpoch, ulong SliceEpoch);

/// <summary>Rows are [model_time_s, byte_offset, layer, toolchange_index].</summary>
public sealed record TcoJobTimeTableReply(Guid JobId, ulong InputEpoch, ulong SliceEpoch, IReadOnlyList<double[]> Rows);

public sealed record TcoJobReleaseRequest(Guid SessionId, Guid JobId);

public sealed record TcoSwitchesReply(JsonElement Switches);

public static class TcoJobProtocol
{
    public const string Query = "tco-job-query", TimeTable = "tco-job-time-table", Release = "tco-job-release", Switches = "tco-switches";
    public static IReadOnlyList<string> QueryNames { get; } =
        ["PRINT_SUMMARY", "TOOLCHANGE_EVENTS", "TIME_BREAKDOWN", "HEATER_PLAN", "PURGE_PLAN", "REGION_EXPOSURE", "LANE_INPUT", "LANE_PLAN"];
}
