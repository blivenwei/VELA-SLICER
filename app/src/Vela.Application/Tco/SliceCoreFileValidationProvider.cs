using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
using Vela.Contracts.Tco;

namespace Vela.Application.Tco;

/// <summary>File validation backend for SliceCore-produced slices: runs <c>slicecore validate &lt;gcode&gt; --mode full
/// [--machine-calibration &lt;file&gt;]</c>
/// on the file SafeOutputService holds. The executable must be the build that produced the slice (its --version commit equals the reply's
/// producer commit). The report lists warnings among its failures with a severity; it is normalized to the gate's form: blocking items
/// (and unknown severity) in failures, warnings apart.</summary>
public sealed class SliceCoreFileValidationProvider : IFileValidationProvider
{
    /// <summary>validator_version / rules_version pairs accepted for upload; a report of any other version blocks (VersionMismatch).
    /// Update together with the bundled SliceCore build.</summary>
    public static ImmutableHashSet<(long ValidatorVersion, string RulesVersion)> AcceptedVersions { get; } =
        // Accepted validator versions 29-51: each is a SliceCore rule revision, owner-approved; the rule changes are recorded with the validator.
        ImmutableHashSet.Create((29L, "u1-firmware/21"), (32L, "u1-firmware/21"), (33L, "u1-firmware/21"), (34L, "u1-firmware/21"), (35L, "u1-firmware/21"),
            (36L, "u1-firmware/21"), (37L, "u1-firmware/21"), (38L, "u1-firmware/21"), (39L, "u1-firmware/21"), (40L, "u1-firmware/22"), (41L, "u1-firmware/23"), (42L, "u1-firmware/23"), (43L, "u1-firmware/23"),
            (44L, "u1-firmware/24"),
            (45L, "u1-firmware/24"), (46L, "u1-firmware/24"), (47L, "u1-firmware/24"),
            // 48: D-VAL-004 (owner 12-15 confirmed items 1-7): self-check rules warn only, soft unload / pure-Z lift aligned to the original.
            (48L, "u1-firmware/25"),
            // 49: online-model test round 2 (owner 12-15): T4+ checked on the mapped heads, chained zero-E scarf starts, lines the
            // firmware ignores ("ADAPTIVE=1 ...") treated as non-moving (S-VAL-001 0.5r).
            (49L, "u1-firmware/25"),
            // 50: online-model test round 3 (owner 12-15): V-A.9 (c) lets the start-of-print descent to the first layer
            // (below the start line) pass like the original (S-VAL-001 0.5s).
            (50L, "u1-firmware/25"),
            // 51: two tower trial switches (one wall filament for the whole tower, first tower layer filled) join the switches with rules.
            (51L, "u1-firmware/26"));
    public static bool Accepts(long validatorVersion, string rulesVersion) => AcceptedVersions.Contains((validatorVersion, rulesVersion));

    private const int MaximumStderrBytes = 4096;
    private readonly string executable;
    public SliceCoreFileValidationProvider(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable)) throw new ArgumentException("A fully qualified SliceCore executable is required.", nameof(executable));
        this.executable = executable;
    }

    public async Task<KernelResult<SafeOutputNativeValidation>> ValidateAsync(SafeOutputValidationInput input, CancellationToken cancellationToken)
    {
        var binding = input.Binding;
        if (binding.FileJob is not { } job || binding.TcoJob is not null)
            return new(ErrorCode.InvalidArgument, null, "The SliceCore validator validates SliceCore-produced slices only.");
        string? calibrationFile = null, snapshotDirectory = null;
        try
        {
            string executableSha;
            await using (var exe = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                executableSha = Convert.ToHexStringLower(await SHA256.HashDataAsync(exe, cancellationToken).ConfigureAwait(false));
            // The validator is the build that produced the slice: "<name> <version>+<40-digit commit>".
            var version = await RunAsync(["--version"], cancellationToken).ConfigureAwait(false);
            if (version.ExitCode == 130) return new(ErrorCode.Cancelled, null, "SliceCore validation cancelled.");
            string versionLine = Encoding.UTF8.GetString(version.Stdout).Trim();
            int plus = versionLine.LastIndexOf('+');
            if (version.ExitCode != 0 || plus < 0 || versionLine[(plus + 1)..] != job.Producer.Commit)
                return new(ErrorCode.ProtocolMismatch, null, "The SliceCore validator build differs from the build that produced the slice: " + versionLine);
            string? calibrationSha = null;
            // The validator reads a private copy of the bytes SafeOutputService holds, not the path: on Unix a held read handle does not stop the
            // path from being replaced. The copy is hashed while written and must be the bound file (SHA-256 and length) before the validator runs.
            snapshotDirectory = Vela.Contracts.AppTemp.CreateSubdirectory("vela-slicecore-validate-");
            string snapshot = Path.Combine(snapshotDirectory, "file.gcode");
            input.HeldContent.Position = 0;
            long copied = 0;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var copy = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    var chunk = new byte[65536];
                    for (int n; (n = await input.HeldContent.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0;)
                    { hash.AppendData(chunk, 0, n); await copy.WriteAsync(chunk.AsMemory(0, n), cancellationToken).ConfigureAwait(false); copied += n; }
                }
                if (copied != binding.FinalGcodeLength || Convert.ToHexStringLower(hash.GetHashAndReset()) != binding.Slice.GcodeSha256)
                    return new(ErrorCode.ProtocolMismatch, null, "The held file differs from the bound bytes.");
            }
            input.HeldContent.Position = 0;
            var arguments = new List<string> { "validate", snapshot, "--mode", "full" };
            if (input.CalibrationUtf8 is { } calibration)
            {
                byte[] bytes = calibration.ToArray();
                calibrationSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                calibrationFile = Vela.Contracts.AppTemp.NewFilePath("vela-slicecore-calibration-", ".json");
                await File.WriteAllBytesAsync(calibrationFile, bytes, cancellationToken).ConfigureAwait(false);
                arguments.AddRange(["--machine-calibration", calibrationFile]);
            }
            var run = await RunAsync(arguments, cancellationToken).ConfigureAwait(false);
            switch (run.ExitCode)
            {
                case 0 or 1: break;
                case 130: return new(ErrorCode.Cancelled, null, "SliceCore validation cancelled.");
                case 2: return new(ErrorCode.InvalidArgument, null, "SliceCore validator input error: " + run.Stderr);
                default: return new(ErrorCode.InternalError, null, "SliceCore validator exit " + run.ExitCode + ": " + run.Stderr);
            }
            var normalized = Normalize(run.Stdout, run.ExitCode);
            if (!normalized.IsSuccess) return new(normalized.ErrorCode, null, normalized.Message);
            using var report = JsonDocument.Parse(normalized.Value);
            // The report is for the snapshot, whose bytes were checked against the binding; SafeOutputService re-hashes the held file before sending.
            return new(ErrorCode.Success, new SafeOutputNativeValidation(binding, new SafeOutputNativeModuleIdentity(executableSha, executableSha, 1),
                report.RootElement, binding.Slice.GcodeSha256, binding.FinalGcodeLength, calibrationSha));
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null, "SliceCore validation cancelled."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return new(ErrorCode.IoError, null, "SliceCore validator could not run: " + ex.Message); }
        finally
        {
            if (calibrationFile is not null) try { File.Delete(calibrationFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (snapshotDirectory is not null) try { Directory.Delete(snapshotDirectory, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Report to the gate's form. Exit code 0 must mean pass with no blocking item, 1 the opposite.</summary>
    internal static KernelResult<byte[]> Normalize(byte[] stdout, int exitCode)
    {
        // The report must be UTF-8. A validator writing in the console code page (GBK on a Chinese Windows) is named plainly instead of a JSON
        // transcoding error; the gate still blocks.
        if (InvalidUtf8Offset(stdout) is { } bad)
            return new(ErrorCode.ProtocolMismatch, null, $"The SliceCore validator report is not valid UTF-8 (byte 0x{stdout[bad]:X2} at offset {bad}, after \""
                + Encoding.UTF8.GetString(stdout, Math.Max(0, bad - 60), Math.Min(bad, 60)).ReplaceLineEndings(" ").Trim('�')
                + "\"). The validator build writes text in a different encoding; the report cannot be read, so output stays blocked.");
        try
        {
            using var document = JsonDocument.Parse(stdout);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.GetString() != "tco.validation/1"
                || !root.TryGetProperty("mode", out var mode) || mode.GetString() != "full"
                || !root.TryGetProperty("pass", out var pass) || pass.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("validator_version", out var validatorVersion) || !validatorVersion.TryGetInt64(out long validator)
                || !root.TryGetProperty("rules_version", out var rulesVersion) || rulesVersion.GetString() is not { Length: > 0 } rules
                || !root.TryGetProperty("failures", out var failures) || failures.ValueKind != JsonValueKind.Array)
                return new(ErrorCode.ProtocolMismatch, null, "SliceCore validator output is not a full-mode tco.validation/1 report.");
            var blocks = new List<JsonElement>(); var warnings = new List<JsonElement>();
            foreach (var item in failures.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("rule", out var rule) || rule.GetString() is not { Length: > 0 })
                    return new(ErrorCode.ProtocolMismatch, null, "SliceCore validator finding without rule.");
                // Anything but an explicit warning blocks.
                (item.TryGetProperty("severity", out var severity) && severity.ValueKind == JsonValueKind.String && severity.GetString() == "warn" ? warnings : blocks).Add(item);
            }
            bool passed = pass.GetBoolean();
            if (passed != (blocks.Count == 0) || (exitCode == 0) != passed)
                return new(ErrorCode.ProtocolMismatch, null, "SliceCore validator pass, findings and exit code disagree.");
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tco.validation/1");
                writer.WriteNumber("validator_version", validator);
                writer.WriteString("rules_version", rules);
                writer.WriteBoolean("pass", passed);
                writer.WriteStartArray("failures"); foreach (var f in blocks) Finding(writer, f); writer.WriteEndArray();
                writer.WriteStartArray("warnings"); foreach (var w in warnings) Finding(writer, w); writer.WriteEndArray();
                writer.WriteNumber("failure_count", blocks.Count);
                writer.WriteNumber("warning_count", warnings.Count);
                writer.WriteString("mode", "full");
                writer.WriteString("validator", "SliceCore");
                writer.WriteEndObject();
            }
            return new(ErrorCode.Success, buffer.ToArray());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return new(ErrorCode.ProtocolMismatch, null, "SliceCore validator output: " + ex.Message); }
    }

    internal static int? InvalidUtf8Offset(ReadOnlySpan<byte> bytes)
    {
        if (System.Text.Unicode.Utf8.IsValid(bytes)) return null;
        var chars = new char[1024];
        int offset = 0;
        while (true)
        {
            var status = System.Text.Unicode.Utf8.ToUtf16(bytes[offset..], chars, out int read, out _, replaceInvalidSequences: false);
            offset += read;
            if (status == System.Buffers.OperationStatus.Done) return null;
            if (status != System.Buffers.OperationStatus.DestinationTooSmall) return offset;
        }
    }

    private static void Finding(Utf8JsonWriter writer, JsonElement item)
    {
        writer.WriteStartObject();
        writer.WriteString("rule", item.GetProperty("rule").GetString());
        if (item.TryGetProperty("line", out var line) && line.TryGetInt64(out long number)) writer.WriteNumber("line", number);
        if (item.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String) writer.WriteString("message", message.GetString());
        // Display only: the UI renders message_id + params in its language; the gate reads the rule.
        if (item.TryGetProperty("message_id", out var id) && id.ValueKind == JsonValueKind.String) writer.WriteString("message_id", id.GetString());
        if (item.TryGetProperty("params", out var ps) && ps.ValueKind == JsonValueKind.Object) { writer.WritePropertyName("params"); ps.WriteTo(writer); }
        writer.WriteEndObject();
    }

    private sealed record Run(int ExitCode, byte[] Stdout, string Stderr);

    /// <summary>Runs the executable to its exit; cancellation kills the process tree and still waits for the exit.</summary>
    private async Task<Run> RunAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("SliceCore validator did not start.");
        var stdout = ReadBoundedAsync(process.StandardOutput.BaseStream, TcoQueryDecoder.MaximumJsonBytes);
        var stderr = ReadBoundedAsync(process.StandardError.BaseStream, MaximumStderrBytes, keepPrefix: true);
        bool cancelled = false;
        try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            cancelled = true;
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        byte[]? output = await stdout.ConfigureAwait(false);
        string error = System.Text.Encoding.UTF8.GetString(await stderr.ConfigureAwait(false) ?? []);
        if (cancelled) return new(130, [], "");
        if (output is null) return new(70, [], "report exceeds the owned byte budget");
        return new(process.ExitCode, output, error.Trim());
    }

    /// <summary>Reads to the end, draining past the budget so the process can exit. Over budget: null, or with keepPrefix
    /// the first <paramref name="budget"/> bytes (diagnostics).</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, int budget, bool keepPrefix = false)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[65536]; bool over = false;
        for (int n; (n = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0;)
        {
            if (over) continue;
            if (buffer.Length + n > budget)
            {
                over = true;
                if (keepPrefix) buffer.Write(chunk, 0, (int)(budget - buffer.Length)); else buffer.SetLength(0);
                continue;
            }
            buffer.Write(chunk, 0, n);
        }
        return over && !keepPrefix ? null : buffer.ToArray();
    }
}
