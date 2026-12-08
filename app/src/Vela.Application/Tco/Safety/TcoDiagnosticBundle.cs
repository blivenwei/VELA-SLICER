using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application.Tco.Safety;

/// <summary>App and SDK identity written to the bundle. BridgeSha256, CoreManifestSha256 and NativeCommit are what the running engine
/// reported; Release is the product version with the four release components under the release record's keys.</summary>
public sealed record TcoDiagnosticIdentity(string AppVersion, string? BridgeSha256, string? CoreManifestSha256, string? NativeCommit,
    ReleaseComponents? Release = null);

public sealed record TcoDiagnosticQuery(string Query, string Status, ReadOnlyMemory<byte> Json);

/// <summary>Everything a bundle may contain. The full calibration JSON is deliberately absent: only its label
/// and SHA-256. <see cref="GcodePath"/> is read only when the user opts in.</summary>
public sealed record TcoDiagnosticInputs(
    TcoDiagnosticIdentity Identity,
    string? TcoHeaderLine,
    IReadOnlyDictionary<string, string> EffectiveSwitches,
    ReadOnlyMemory<byte> ValidationReportJson,
    IReadOnlyList<TcoDiagnosticQuery> JobQueries,
    string CalibrationLabel,
    string? CalibrationSha256,
    TcoUploadVerdict? Verdict,
    IReadOnlyList<TcoFallbackRecord> FallbackHistory,
    Guid? JobId,
    string? GcodeSha256,
    string? GcodePath,
    IReadOnlyList<Diagnostics.DiagnosticAttachment>? Attachments = null);

public sealed record TcoDiagnosticEntry(string Name, long Bytes, string Sha256);

public sealed record TcoDiagnosticManifest(string Schema, DateTimeOffset CreatedUtc, bool GcodeIncluded,
    ImmutableArray<TcoDiagnosticEntry> Entries, ImmutableArray<string> Missing, JsonObject Json);

/// <summary>Diagnostic bundle: a zip with manifest.json plus the slice's TCO lines and reports.</summary>
public static class TcoDiagnosticBundle
{
    public const string Schema = "tco.diagnostic/1";
    public const string ManifestName = "manifest.json", HeaderName = "tco_header.txt", ValidationName = "validation.json",
        SwitchesName = "switches.json", VerdictName = "verdict.json", FallbackName = "fallback.json", GcodeName = "slice.gcode";
    public static ImmutableArray<string> Queries { get; } = ["PRINT_SUMMARY", "TIME_BREAKDOWN", "TOOLCHANGE_EVENTS"];
    public static string QueryEntryName(string query) => query.ToLowerInvariant() + ".json";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static ImmutableArray<(string Name, byte[] Bytes)> BuildEntries(TcoDiagnosticInputs inputs, out ImmutableArray<string> missing)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var entries = ImmutableArray.CreateBuilder<(string, byte[])>();
        var absent = ImmutableArray.CreateBuilder<string>();
        if (inputs.TcoHeaderLine is { Length: > 0 } header) entries.Add((HeaderName, Encoding.UTF8.GetBytes(header.TrimEnd() + "\n")));
        else absent.Add(HeaderName);
        if (!inputs.ValidationReportJson.IsEmpty) entries.Add((ValidationName, inputs.ValidationReportJson.ToArray()));
        else absent.Add(ValidationName);
        foreach (var query in Queries)
        {
            var answer = inputs.JobQueries.FirstOrDefault(q => q.Query == query);
            if (answer is { Status: "TCO_OK" } && !answer.Json.IsEmpty) entries.Add((QueryEntryName(query), answer.Json.ToArray()));
            else absent.Add(QueryEntryName(query) + (answer is null ? "" : " (" + answer.Status + ")"));
        }
        var switches = new JsonObject();
        foreach (var (key, value) in inputs.EffectiveSwitches.Where(p => p.Key != TcoSwitchCatalog.CalibrationKey).OrderBy(p => p.Key, StringComparer.Ordinal))
            switches[key] = value;
        entries.Add((SwitchesName, Utf8(switches)));
        if (inputs.Verdict is { } verdict) entries.Add((VerdictName, Utf8(VerdictJson(verdict))));
        if (inputs.FallbackHistory.Count != 0)
            entries.Add((FallbackName, Utf8(new JsonArray(inputs.FallbackHistory.Select(r => (JsonNode)new JsonObject
            {
                ["at"] = r.At.ToString("O"), ["trigger"] = r.TriggerReason.ToString(), ["outcome"] = r.Outcome.ToString(),
                ["turned_off"] = new JsonArray(r.TurnedOff.Select(s => (JsonNode)s).ToArray()),
                ["kept_on"] = new JsonArray(r.KeptOn.Select(s => (JsonNode)s).ToArray()),
                ["message"] = r.Message, ["verdict"] = r.Verdict is null ? null : VerdictJson(r.Verdict),
            }).ToArray()))));
        missing = absent.ToImmutable();
        return entries.ToImmutable();
    }

    public static TcoDiagnosticManifest BuildManifest(TcoDiagnosticInputs inputs, IEnumerable<(string Name, byte[] Bytes)> entries,
        ImmutableArray<string> missing, bool gcodeIncluded, DateTimeOffset createdUtc)
    {
        var list = entries.Select(e => new TcoDiagnosticEntry(e.Name, e.Bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(e.Bytes)))).ToImmutableArray();
        var json = new JsonObject
        {
            ["schema"] = Schema,
            ["created_utc"] = createdUtc.UtcDateTime.ToString("O"),
            ["app"] = new JsonObject { ["version"] = inputs.Identity.AppVersion },
            // Same keys as the release record.
            ["release"] = inputs.Identity.Release?.ToJson(),
            // What the running engine reported; compare with "release" to spot a mismatched deployment.
            ["sdk"] = new JsonObject
            {
                ["bridge_sha256"] = inputs.Identity.BridgeSha256, ["core_manifest_sha256"] = inputs.Identity.CoreManifestSha256,
                ["native_commit"] = inputs.Identity.NativeCommit,
            },
            ["slice"] = new JsonObject { ["job_id"] = inputs.JobId?.ToString("D"), ["gcode_sha256"] = inputs.GcodeSha256 },
            ["calibration"] = new JsonObject { ["label"] = inputs.CalibrationLabel, ["sha256"] = inputs.CalibrationSha256 },
            ["gcode_included"] = gcodeIncluded,
            ["entries"] = new JsonArray(list.Select(e => (JsonNode)new JsonObject { ["name"] = e.Name, ["bytes"] = e.Bytes, ["sha256"] = e.Sha256 }).ToArray()),
            ["missing"] = new JsonArray(missing.Select(m => (JsonNode)m).ToArray()),
        };
        return new(Schema, createdUtc, gcodeIncluded, list, missing, json);
    }

    /// <summary>Writes the zip to <paramref name="zipPath"/> (staged next to it, then moved). The G-code body is
    /// included only when <paramref name="includeGcode"/> is true.</summary>
    public static async Task<KernelResult<TcoDiagnosticManifest>> WriteAsync(TcoDiagnosticInputs inputs, string zipPath, bool includeGcode,
        DateTimeOffset createdUtc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (string.IsNullOrWhiteSpace(zipPath) || !Path.IsPathFullyQualified(zipPath)) return new(ErrorCode.InvalidArgument, null, "An absolute bundle path is required.");
        string target = Path.GetFullPath(zipPath);
        if (includeGcode && (inputs.GcodePath is not { } gcodePath || !File.Exists(gcodePath)))
            return new(ErrorCode.InvalidArgument, null, "The slice G-code is not available.");
        if (inputs.GcodePath is { } source && string.Equals(Path.GetFullPath(source), target, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return new(ErrorCode.InvalidArgument, null, "The bundle path is the slice G-code.");
        var entries = BuildEntries(inputs, out var missing).ToList();
        string staged = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            TcoDiagnosticManifest manifest;
            await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var (name, bytes) in entries)
                    {
                        await using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    }
                    manifest = BuildManifest(inputs, entries, missing, includeGcode, createdUtc);
                    if (includeGcode)
                    {
                        var gcodeEntry = await CopyGcodeAsync(zip, inputs.GcodePath!, ct).ConfigureAwait(false);
                        manifest = manifest with { Entries = manifest.Entries.Add(gcodeEntry) };
                        manifest.Json["entries"]!.AsArray().Add(new JsonObject { ["name"] = gcodeEntry.Name, ["bytes"] = gcodeEntry.Bytes, ["sha256"] = gcodeEntry.Sha256 });
                    }
                    manifest = await WriteAttachmentsAsync(zip, inputs.Attachments, manifest, ct).ConfigureAwait(false);
                    await using (var stream = zip.CreateEntry(ManifestName, CompressionLevel.Optimal).Open())
                        await stream.WriteAsync(Utf8(manifest.Json), ct).ConfigureAwait(false);
                }
                await file.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(staged, target, overwrite: true);
            return new(ErrorCode.Success, manifest);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        finally { try { if (File.Exists(staged)) File.Delete(staged); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    public const string AttachmentPrefix = "attachments/";

    /// <summary>Adds each attachment as <c>attachments/&lt;name&gt;</c> and lists it in <c>entries</c> and <c>attachments</c>; an
    /// unreadable source is listed with its error.</summary>
    private static async Task<TcoDiagnosticManifest> WriteAttachmentsAsync(ZipArchive zip, IReadOnlyList<Diagnostics.DiagnosticAttachment>? attachments,
        TcoDiagnosticManifest manifest, CancellationToken ct)
    {
        var listed = new JsonArray();
        foreach (var attachment in attachments ?? [])
        {
            ct.ThrowIfCancellationRequested();
            string name = AttachmentPrefix + attachment.EntryName.Replace('\\', '/');
            var item = new JsonObject { ["name"] = name, ["source"] = attachment.SourcePath is null ? "generated" : Path.GetFileName(attachment.SourcePath) };
            try
            {
                var (bytes, original, truncated) = attachment.Read();
                await using (var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open())
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                var entry = new TcoDiagnosticEntry(name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
                manifest = manifest with { Entries = manifest.Entries.Add(entry) };
                manifest.Json["entries"]!.AsArray().Add(new JsonObject { ["name"] = entry.Name, ["bytes"] = entry.Bytes, ["sha256"] = entry.Sha256 });
                item["bytes"] = bytes.Length; item["original_bytes"] = original; item["truncated"] = truncated;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { item["error"] = ex.Message; }
            listed.Add(item);
        }
        manifest.Json["attachments"] = listed;
        return manifest;
    }

    private static async Task<TcoDiagnosticEntry> CopyGcodeAsync(ZipArchive zip, string path, CancellationToken ct)
    {
        await using var stream = zip.CreateEntry(GcodeName, CompressionLevel.Optimal).Open();
        await using var gcode = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920]; long total = 0; int n;
        while ((n = await gcode.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        { hash.AppendData(buffer, 0, n); total += n; await stream.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false); }
        return new(GcodeName, total, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    /// <summary>Human label of the calibration a slice used, without its contents: "built-in v0" when none, otherwise firmware
    /// family/version/speed tier and the SHA-256 prefix.</summary>
    public static string CalibrationLabel(ReadOnlySpan<byte> calibrationJson, string? calibrationSha256)
    {
        if (calibrationJson.IsEmpty) return calibrationSha256 is null ? "built-in v0" : "unknown (sha256 " + calibrationSha256[..Math.Min(12, calibrationSha256.Length)] + ")";
        string label = "custom";
        try
        {
            using var document = JsonDocument.Parse(calibrationJson.ToArray());
            if (document.RootElement.TryGetProperty("firmware", out var fw) && fw.ValueKind == JsonValueKind.Object)
            {
                string? Text(string name) => fw.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var parts = new[] { Text("family"), Text("version"), Text("speed_tier") }.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
                if (parts.Length != 0) label = string.Join(' ', parts!);
            }
        }
        catch (JsonException) { label = "unreadable"; }
        return calibrationSha256 is { Length: >= 12 } sha ? label + " (sha256 " + sha[..12] + ")" : label;
    }

    private static JsonObject VerdictJson(TcoUploadVerdict verdict) => new()
    {
        ["allowed"] = verdict.Allowed, ["reason"] = verdict.Reason.ToString(), ["message"] = verdict.Message,
        ["non_overridable"] = new JsonArray(verdict.NonOverridableRules.Select(r => (JsonNode)r).ToArray()),
        ["failures"] = new JsonArray(verdict.Failures.Select(f => (JsonNode)new JsonObject { ["rule"] = f.Rule, ["line"] = f.Line, ["message"] = f.Message }).ToArray()),
        ["binding"] = verdict.Binding is not { } b ? null : new JsonObject
        { ["job_id"] = b.JobId.ToString("D"), ["content_sha256"] = b.ContentSha256, ["validator_version"] = b.ValidatorVersion, ["rules_version"] = b.RulesVersion },
    };

    private static byte[] Utf8(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString(Indented));
}
