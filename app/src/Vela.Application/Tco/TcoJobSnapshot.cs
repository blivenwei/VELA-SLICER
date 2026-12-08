using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
using Vela.Contracts.Tco;

namespace Vela.Application.Tco;

public sealed record TcoFilamentFingerprint(long Filament, string Sha256);

/// <summary>The retained native job a slice reply describes (<c>data.tcoJob</c>, <see cref="TcoJobSummary"/>). Upload validation must use the
/// calibration the slice used: calibrationSha256 null means the built-in table (no calibration passed); set means the exact bytes written
/// by tco_set_machine_calibration are needed (<c>calibrationJson</c>), else <see cref="HasSliceCalibration"/> is false and uploads are
/// blocked.</summary>
public sealed class TcoJobSnapshot
{
    private readonly byte[]? calibrationUtf8;
    public Guid JobId { get; }
    public ulong InputEpoch { get; }
    public ulong SliceEpoch { get; }
    public ulong ResultGeneration { get; }
    public ulong LeaseCookie { get; }
    /// <summary>Null = native built-in v0 table (no calibration injected).</summary>
    public string? CalibrationSha256 { get; }
    public ImmutableArray<TcoFilamentFingerprint> Fingerprints { get; }
    public string GcodeSha256 { get; }
    public long GcodeLength { get; }
    public TcoPrintSummary? PrintSummary { get; }
    /// <summary>The Worker's eager tco_validate_gcode on job.gcode. Informational; the upload gate always revalidates the
    /// Application-held file.</summary>
    public TcoValidationReport? Validation { get; }
    public string? HeaderState { get; }
    public ImmutableArray<string> Warnings { get; }
    public bool HasSliceCalibration => CalibrationSha256 is null || calibrationUtf8 is not null;
    public byte[]? CopyCalibrationUtf8() => (byte[]?)calibrationUtf8?.Clone();
    public TcoJobKey KeyFor(Guid sessionId) => new(sessionId, JobId, InputEpoch, SliceEpoch);

    private TcoJobSnapshot(Guid jobId, ulong inputEpoch, ulong sliceEpoch, ulong resultGeneration, ulong leaseCookie,
        byte[]? calibration, string? calibrationSha256, ImmutableArray<TcoFilamentFingerprint> fingerprints,
        string gcodeSha256, long gcodeLength, TcoPrintSummary? printSummary, TcoValidationReport? validation, string? headerState,
        ImmutableArray<string> warnings)
    {
        JobId = jobId; InputEpoch = inputEpoch; SliceEpoch = sliceEpoch; ResultGeneration = resultGeneration; LeaseCookie = leaseCookie;
        calibrationUtf8 = calibration; CalibrationSha256 = calibrationSha256; Fingerprints = fingerprints;
        GcodeSha256 = gcodeSha256; GcodeLength = gcodeLength; PrintSummary = printSummary; Validation = validation; HeaderState = headerState;
        Warnings = warnings;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Reads <c>data.tcoJob</c> from a slice reply: Unsupported when absent (old Worker), ProtocolMismatch when malformed.</summary>
    public static KernelResult<TcoJobSnapshot> FromSliceReply(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("tcoJob", out var job) || job.ValueKind == JsonValueKind.Null)
            return new(ErrorCode.Unsupported, null, "The slice reply carries no retained TCO job.");
        try
        {
            if (job.ValueKind != JsonValueKind.Object) throw new JsonException("tcoJob must be an object.");
            var jobId = job.GetProperty("jobId").GetGuid();
            if (jobId == Guid.Empty) throw new JsonException("tcoJob.jobId is empty.");
            ulong input = job.GetProperty("inputEpoch").GetUInt64(), slice = job.GetProperty("sliceEpoch").GetUInt64();
            ulong generation = job.GetProperty("resultGeneration").GetUInt64(), cookie = job.GetProperty("leaseCookie").GetUInt64();
            string? calibrationSha = Optional(job, "calibrationSha256") is { } shaText ? Digest(shaText.GetString(), "calibrationSha256") : null;
            // Exact calibration text the Worker passed to tco_set_machine_calibration (UTF-8, no BOM).
            byte[]? calibration = null;
            if (Optional(job, "calibrationJson") is { } calibrationText)
            {
                if (calibrationText.ValueKind != JsonValueKind.String || calibrationSha is null)
                    throw new JsonException("tcoJob.calibrationJson must be the exact calibration text with its calibrationSha256.");
                calibration = StrictUtf8.GetBytes(calibrationText.GetString()!);
                if (calibration.Length == 0 || Convert.ToHexStringLower(SHA256.HashData(calibration)) != calibrationSha)
                    throw new JsonException("tcoJob.calibrationJson does not hash to calibrationSha256.");
            }
            var fingerprints = ImmutableArray.CreateBuilder<TcoFilamentFingerprint>();
            if (job.TryGetProperty("fingerprints", out var prints) && prints.ValueKind != JsonValueKind.Null)
                foreach (var item in prints.EnumerateArray())
                    fingerprints.Add(new(item.GetProperty("filament").GetInt64(), Digest(item.GetProperty("sha256").GetString(), "fingerprint")));
            string gcodeSha = Digest(job.GetProperty("gcodeSha256").GetString(), "gcodeSha256");
            long gcodeLength = job.GetProperty("gcodeLength").GetInt64();
            if (gcodeLength <= 0) throw new JsonException("tcoJob.gcodeLength must be positive.");
            TcoPrintSummary? summary = null;
            if (Optional(job, "printSummary") is { } summaryJson)
            {
                var decoded = TcoQueryDecoder.DecodePrintSummary(Raw(summaryJson));
                if (!decoded.IsSuccess) return new(decoded.ErrorCode, null, decoded.Message);
                summary = decoded.Value;
            }
            TcoValidationReport? validation = null;
            if (Optional(job, "validation") is { } validationJson)
            {
                var decoded = TcoQueryDecoder.DecodeValidation(Raw(validationJson));
                if (!decoded.IsSuccess) return new(decoded.ErrorCode, null, decoded.Message);
                validation = decoded.Value;
            }
            string? headerState = Optional(job, "header") is { ValueKind: JsonValueKind.Object } header
                && header.TryGetProperty("state", out var state) ? state.GetString() : null;
            var warnings = ImmutableArray.CreateBuilder<string>();
            if (Optional(job, "warnings") is { } warningList) foreach (var w in warningList.EnumerateArray()) warnings.Add(w.GetString()!);
            return new(ErrorCode.Success, new(jobId, input, slice, generation, cookie, calibration, calibrationSha,
                fingerprints.ToImmutable(), gcodeSha, gcodeLength, summary, validation, headerState, warnings.ToImmutable()));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or EncoderFallbackException)
        { return new(ErrorCode.ProtocolMismatch, null, "tcoJob: " + ex.Message); }
    }

    private static JsonElement? Optional(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;
    private static byte[] Raw(JsonElement value) => value.ValueKind == JsonValueKind.Object
        ? Encoding.UTF8.GetBytes(value.GetRawText()) : throw new JsonException("Expected an embedded JSON object.");
    internal static string Digest(string? value, string field) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? value : throw new JsonException(field + " must be lowercase hex SHA-256.");
}
