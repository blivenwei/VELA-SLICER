using System.Text.Json;
namespace Vela.Contracts;

public sealed record BridgeBinaryIdentity(string FileName, string Sha256);
public sealed record EnginePackageManifest(int SchemaVersion, JsonElement EngineIdentity, BridgeBinaryIdentity BridgeDll);
public sealed record VerifiedEngine(JsonElement Identity, string BridgeSha256, string ResourcesSha256, bool SourceProvenanceVerified);
public static class EngineCompatibility
{
    private static readonly string[] Required = ["modelImport", "effectiveConfig", "sceneMeshCopy", "sliceGcode", "nativePresetComposition", "previewCopy"];
    public static KernelResult Validate(JsonElement identity, string? expectedSourceHead = null)
    {
        try
        {
            var preview = identity.GetProperty("preview");
            if (identity.GetProperty("schemaVersion").GetInt32() != 1 || identity.GetProperty("abiVersion").GetInt32() != 1
                || preview.GetProperty("schemaVersion").GetInt32() != 1 || preview.GetProperty("recordStride").GetInt32() != PreviewExchange.RecordBytes
                || preview.GetProperty("infoSize").GetInt32() != 64 || preview.GetProperty("maxPageRecords").GetInt32() != PreviewExchange.MaximumPageRecords)
                return new(ErrorCode.ProtocolMismatch, "Engine ABI/preview schema is incompatible.");
            var capabilities = identity.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
            if (Required.Any(x => !capabilities.Contains(x))) return new(ErrorCode.Unsupported, "Engine lacks a required capability.");
            if (expectedSourceHead is not null && identity.GetProperty("kernel").GetProperty("sourceHeadAtBuild").GetString() != expectedSourceHead)
                return new(ErrorCode.ProtocolMismatch, "Engine source baseline does not match the selected package.");
            _ = identity.GetProperty("sourceProvenanceVerified").GetBoolean();
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, "Invalid engine identity: " + ex.Message); }
    }
}
public static partial class EnginePackageVerifier
{
    public static KernelResult<EnginePackageManifest> ReadAndVerifyBinary(string libraryPath)
    {
        try
        {
            libraryPath = Path.GetFullPath(libraryPath);
            string manifestPath = Path.Combine(Path.GetDirectoryName(libraryPath)!, "kernel-build.json");
            if (new FileInfo(manifestPath).Length > 256 * 1024) return new(ErrorCode.ProtocolMismatch, null, "Engine manifest is too large.");
            var manifest = JsonSerializer.Deserialize<EnginePackageManifest>(File.ReadAllText(manifestPath), WorkerProtocol.JsonOptions);
            if (manifest is null || manifest.SchemaVersion != 1 || manifest.BridgeDll is null
                || !string.Equals(manifest.BridgeDll.FileName, Path.GetFileName(libraryPath), StringComparison.Ordinal))
                return new(ErrorCode.ProtocolMismatch, null, "Engine package manifest is invalid.");
            if (!string.Equals(ResourceTreeFingerprint.HashFile(libraryPath), manifest.BridgeDll.Sha256, StringComparison.Ordinal))
                return new(ErrorCode.ProtocolMismatch, null, "Native bridge hash does not match its package.");
            return new(ErrorCode.Success, manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }
    /// <summary>The engine identity without reading the resource files: the embedded identity equals the package manifest, is
    /// compatible, uses the known fingerprint rule, and the resource folder exists. The resource digest is the identity's declared one.
    /// Startup uses this (the per-file check took minutes on a cold disk); bounded sidecar checks reject a missing or mismatched package.</summary>
    public static KernelResult<VerifiedEngine> VerifyIdentity(EnginePackageManifest package, string resourcesPath, JsonElement embedded,
        string? expectedSourceHead = null)
    {
        try
        {
            if (!JsonElement.DeepEquals(package.EngineIdentity, embedded))
                return new(ErrorCode.ProtocolMismatch, null, "Embedded engine identity differs from the package manifest.");
            var compatible = EngineCompatibility.Validate(embedded, expectedSourceHead);
            if (!compatible.IsSuccess) return new(compatible.ErrorCode, null, compatible.Message);
            var expected = embedded.GetProperty("resources");
            if (expected.GetProperty("hashRule").GetString() != ResourceTreeFingerprint.HashRule)
                return new(ErrorCode.ProtocolMismatch, null, "Unsupported resource fingerprint rule.");
            var root = Path.GetFullPath(resourcesPath);
            if (!Directory.Exists(root)) return new(ErrorCode.ProtocolMismatch, null, "Engine resource directory missing.");
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return new(ErrorCode.ProtocolMismatch, null, "Resource root cannot be a reparse point.");
            var declared = expected.GetProperty("sha256").GetString();
            if (declared is null || declared.Length != 64) return new(ErrorCode.ProtocolMismatch, null, "Engine identity declares no resource fingerprint.");
            var metadata = VerifyResourceMetadata(root, expected);
            if (!metadata.IsSuccess) return new(metadata.ErrorCode, null, metadata.Message);
            return new(ErrorCode.Success, new(embedded.Clone(), package.BridgeDll.Sha256, declared,
                embedded.GetProperty("sourceProvenanceVerified").GetBoolean()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }

    /// <summary><see cref="VerifyIdentity"/> plus the full resource fingerprint: every file read and hashed, compared with the
    /// identity's tree hash, file count and total size (owned-directory recovery).</summary>
    public static KernelResult<VerifiedEngine> VerifyResourcesAndIdentity(EnginePackageManifest package,
        string resourcesPath, JsonElement embedded, string? expectedSourceHead = null,Action<ResourceFingerprintPhase,bool>? diagnostics=null)
    {
        var identity = VerifyIdentity(package, resourcesPath, embedded, expectedSourceHead);
        if (!identity.IsSuccess) return identity;
        try
        {
            var expected = embedded.GetProperty("resources");
            var actual = ResourceTreeFingerprint.Calculate(resourcesPath,diagnostics:diagnostics);
            if (actual.Sha256 != expected.GetProperty("sha256").GetString()
                || actual.FileCount != expected.GetProperty("fileCount").GetInt32()
                || actual.TotalBytes != expected.GetProperty("totalBytes").GetInt64())
                return new(ErrorCode.ProtocolMismatch, null, "Resource package does not match the selected engine.");
            return identity;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }
}
