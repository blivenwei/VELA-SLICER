using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application.Tco;

/// <summary>The verdict binding of a SliceCore-produced slice. The Application holds the identity itself (the file bytes it published and
/// the request's calibration); upload validation runs the SliceCore validator on those bytes. A retained <see cref="TcoJobSnapshot"/> the
/// slice carries must agree with this binding and never binds the verdict.</summary>
public sealed class FileValidationJob
{
    private readonly byte[]? calibrationUtf8;
    public Guid JobId { get; }
    public string GcodeSha256 { get; }
    public long GcodeLength { get; }
    /// <summary>Null = no calibration in the request: the validator uses its built-in machine profile, as the slice did. Otherwise the
    /// request's calibration base, which the validator receives as its machine calibration.</summary>
    public string? CalibrationSha256 { get; }
    public SliceProducer Producer { get; }
    public byte[]? CopyCalibrationUtf8() => (byte[]?)calibrationUtf8?.Clone();

    private FileValidationJob(Guid jobId, string gcodeSha256, long gcodeLength, byte[]? calibration, string? calibrationSha256, SliceProducer producer)
    { JobId = jobId; GcodeSha256 = gcodeSha256; GcodeLength = gcodeLength; calibrationUtf8 = calibration; CalibrationSha256 = calibrationSha256; Producer = producer; }

    /// <summary>Creates the job only when the reply names SliceCore as producer, any retained tcoJob names exactly the published bytes and
    /// calibration (it never replaces this binding), and the calibration is known. With a calibration base, the reply's <c>tcoCalibration</c> is
    /// the effective calibration the slice used; its <c>calibrationJson</c> bytes, checked against <c>calibrationSha256</c>, go to the validator.
    /// Materials without that reply field stay blocked (the digests cannot be reproduced here). Anything else returns an error and the slice
    /// stays blocked from upload.</summary>
    public static KernelResult<FileValidationJob> Create(JsonElement? reply, TcoSliceRequest? request, Guid jobId, string gcodeSha256, long gcodeLength)
    {
        var bound = Bind(reply, request, jobId, gcodeSha256, gcodeLength);
        if (!bound.IsSuccess) return bound;
        var agrees = RetainedJobAgrees(reply, bound.Value!.GcodeSha256, bound.Value.GcodeLength, bound.Value.CalibrationSha256);
        return agrees.IsSuccess ? bound : new(agrees.ErrorCode, null, agrees.Message);
    }

    private static KernelResult<FileValidationJob> Bind(JsonElement? reply, TcoSliceRequest? request, Guid jobId, string gcodeSha256, long gcodeLength)
    {
        var producer = SliceProducer.FromSliceReply(reply);
        if (!producer.IsSuccess) return new(producer.ErrorCode, null, producer.Message);
        if (producer.Value is not { IsSliceCore: true } sliceCore) return new(ErrorCode.Unsupported, null, "The slice reply names no SliceCore producer.");
        var effective = EffectiveCalibration(reply);
        if (!effective.IsSuccess) return new(effective.ErrorCode, null, effective.Message);
        if (jobId == Guid.Empty || gcodeLength <= 0 || gcodeSha256 is not { Length: 64 }) return new(ErrorCode.InvalidArgument, null, "Incomplete file identity.");
        if (request?.Materials is not null && effective.Value is null)
            return new(ErrorCode.Unsupported, null, "Material calibration entries cannot be reproduced for a file validation.");
        if (request?.CalibrationBase is not { } calibrationBase)
            return effective.Value is null
                ? new(ErrorCode.Success, new(jobId, gcodeSha256, gcodeLength, null, null, sliceCore))
                : new(ErrorCode.ProtocolMismatch, null, "The slice reply carries a calibration the request did not send.");
        if (effective.Value is { } used)
        {
            // The calibration must be the request's own base and materials: the reply only fills the profile digests.
            if (RequestMismatch(used.Calibration, calibrationBase, request.Materials) is { } mismatch)
                return new(ErrorCode.ProtocolMismatch, null, mismatch);
            return new(ErrorCode.Success, new(jobId, gcodeSha256, gcodeLength, used.Bytes, used.Sha256, sliceCore));
        }
        try
        {
            // Same text the libslic3r Worker injects: the base re-serialized compact.
            if (JsonNode.Parse(calibrationBase.GetRawText()) is not JsonObject calibration
                || calibration["schema"]?.GetValue<string>() != "tco.calibration/1" || calibration.ContainsKey("materials"))
                return new(ErrorCode.InvalidArgument, null, "calibrationBase must be a tco.calibration/1 object without materials.");
            var bytes = new UTF8Encoding(false).GetBytes(calibration.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
            return new(ErrorCode.Success, new(jobId, gcodeSha256, gcodeLength, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)), sliceCore));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        { return new(ErrorCode.InvalidArgument, null, "Invalid calibration base: " + ex.Message); }
    }

    /// <summary>A retained tcoJob in a SliceCore reply must describe the same output: its gcodeSha256 / gcodeLength equal the published bytes
    /// and its calibrationSha256 equals the calibration handed to the validator (both null without calibration). Absent: nothing to check.</summary>
    private static KernelResult RetainedJobAgrees(JsonElement? reply, string gcodeSha256, long gcodeLength, string? calibrationSha256)
    {
        if (reply is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("tcoJob", out var job) || job.ValueKind == JsonValueKind.Null)
            return new(ErrorCode.Success);
        if (job.ValueKind != JsonValueKind.Object
            || !job.TryGetProperty("gcodeSha256", out var sha) || sha.ValueKind != JsonValueKind.String
            || !job.TryGetProperty("gcodeLength", out var length) || length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out long bytes))
            return new(ErrorCode.ProtocolMismatch, "Malformed tcoJob in the SliceCore reply.");
        string? jobCalibration = null;
        if (job.TryGetProperty("calibrationSha256", out var calibration) && calibration.ValueKind != JsonValueKind.Null)
        {
            if (calibration.ValueKind != JsonValueKind.String) return new(ErrorCode.ProtocolMismatch, "Malformed tcoJob in the SliceCore reply.");
            jobCalibration = calibration.GetString();
        }
        if (!string.Equals(sha.GetString(), gcodeSha256, StringComparison.Ordinal) || bytes != gcodeLength)
            return new(ErrorCode.ProtocolMismatch, "The SliceCore tcoJob does not name the published output.");
        if (!string.Equals(jobCalibration, calibrationSha256, StringComparison.Ordinal))
            return new(ErrorCode.ProtocolMismatch, "The SliceCore tcoJob calibration does not match the slice calibration.");
        return new(ErrorCode.Success);
    }

    private sealed record UsedCalibration(byte[] Bytes, string Sha256, JsonObject Calibration);

    /// <summary>Null when the reply calibration is the request's base plus its materials with only <c>profile_identity.effective_profile_sha256</c>
    /// added to each entry (64-digit lowercase hex); otherwise why not.</summary>
    private static string? RequestMismatch(JsonObject used, JsonElement calibrationBase, JsonElement? requestMaterials)
    {
        try
        {
            var reply = (JsonObject)used.DeepClone();
            var materials = reply["materials"];
            reply.Remove("materials");
            if (!JsonNode.DeepEquals(reply, JsonNode.Parse(calibrationBase.GetRawText())))
                return "The slice reply calibration base differs from the request.";
            if (requestMaterials is not { } requested)
                return materials is null ? null : "The slice reply calibration carries materials the request did not send.";
            if (materials is not JsonObject filled || filled["entries"] is not JsonArray entries)
                return "The slice reply calibration lacks the requested materials.";
            foreach (var entry in entries)
            {
                if (entry?["profile_identity"] is not JsonObject identity
                    || identity["effective_profile_sha256"] is not JsonValue digest || !digest.TryGetValue<string>(out var text)
                    || text.Length != 64 || !text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                    return "The slice reply calibration materials lack their profile digests.";
                identity.Remove("effective_profile_sha256");
            }
            return JsonNode.DeepEquals(filled, JsonNode.Parse(requested.GetRawText()))
                ? null : "The slice reply calibration materials differ from the request.";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        { return "Invalid calibration in the slice reply or request: " + ex.Message; }
    }

    /// <summary>The reply's <c>tcoCalibration</c>: null when absent; an error when malformed or its digest does not match its text.</summary>
    private static KernelResult<UsedCalibration?> EffectiveCalibration(JsonElement? reply)
    {
        if (reply is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("tcoCalibration", out var used) || used.ValueKind == JsonValueKind.Null)
            return new(ErrorCode.Success, null);
        try
        {
            if (used.ValueKind != JsonValueKind.Object || !used.TryGetProperty("calibrationJson", out var text) || text.ValueKind != JsonValueKind.String
                || !used.TryGetProperty("calibrationSha256", out var digest) || digest.ValueKind != JsonValueKind.String)
                return new(ErrorCode.ProtocolMismatch, null, "Malformed tcoCalibration in the slice reply.");
            var bytes = new UTF8Encoding(false).GetBytes(text.GetString()!);
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (sha != digest.GetString())
                return new(ErrorCode.ProtocolMismatch, null, "The slice reply calibration does not match its digest.");
            if (JsonNode.Parse(bytes) is not JsonObject calibration || calibration["schema"]?.GetValue<string>() != "tco.calibration/1")
                return new(ErrorCode.ProtocolMismatch, null, "The slice reply calibration is not a tco.calibration/1 object.");
            return new(ErrorCode.Success, new(bytes, sha, calibration));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, "Invalid tcoCalibration in the slice reply: " + ex.Message); }
    }
}

/// <summary>Upload of SliceCore-produced slices, off by default and separate from the front Worker switch. On only with VELA_SLICECORE_UPLOAD=1
/// and the SliceCore executable in VELA_SLICECORE_WORKER (the same one that produced the slice validates it). Off: such slices are blocked.</summary>
public static class SliceCoreUpload
{
    public const string EnvironmentVariable = "VELA_SLICECORE_UPLOAD";
    public const string ExecutableEnvironmentVariable = "VELA_SLICECORE_WORKER";
    public static string? Executable =>
        Environment.GetEnvironmentVariable(EnvironmentVariable) == "1"
        && Environment.GetEnvironmentVariable(ExecutableEnvironmentVariable) is { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : null;
}
