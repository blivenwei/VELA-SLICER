using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vela.Contracts;

public static partial class EnginePackageVerifier
{
    // Resource content identity is independent of the machine path and the Core that deployed the payload. Startup reads these
    // bounded sidecars only; packaging/recovery still verify every payload byte.
    private static KernelResult VerifyResourceMetadata(string resourcesPath, JsonElement expected)
    {
        try
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(resourcesPath)) ?? throw new InvalidDataException("Resource package has no parent directory.");
            var idBytes = ReadResourceSidecar(Path.Combine(parent, "resources-id.txt"), 256);
            var id = new UTF8Encoding(false, true).GetString(idBytes).TrimStart('\uFEFF').Trim();
            var manifestBytes = ReadResourceSidecar(Path.Combine(parent, "resources-manifest.json"), 16 * 1024 * 1024);
            using var manifest = JsonDocument.Parse(manifestBytes);
            var m = manifest.RootElement;
            var sha = expected.GetProperty("sha256").GetString()!;
            var count = expected.GetProperty("fileCount").GetInt32();
            var bytes = expected.GetProperty("totalBytes").GetInt64();
            if (sha.Length != 64 || sha.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) || count < 0 || bytes < 0
                || id != sha[..16] || m.GetProperty("schema").GetString() != "orca.resources/1"
                || m.GetProperty("id").GetString() != id || m.GetProperty("hash_rule").GetString() != ResourceTreeFingerprint.HashRule
                || m.GetProperty("tree_sha256").GetString() != sha || m.GetProperty("file_count").GetInt32() != count
                || m.GetProperty("total_bytes").GetInt64() != bytes)
                return new(ErrorCode.ProtocolMismatch, "Resource identity sidecars differ from the selected engine. Reinstall the complete application package.");

            var bindingPath = Path.Combine(parent, "sdk-resources-binding.json");
            if (File.Exists(bindingPath))
            {
                using var binding = JsonDocument.Parse(ReadResourceSidecar(bindingPath, 256 * 1024));
                var b = binding.RootElement;
                if (b.GetProperty("schema").GetString() is not ("orca.sdk.resources-linked-deployment/1" or "orca.sdk.resources-deployment/2")
                    || b.GetProperty("HashRule").GetString() != ResourceTreeFingerprint.HashRule
                    || b.GetProperty("TreeSha256").GetString() != sha || b.GetProperty("FileCount").GetInt32() != count
                    || b.GetProperty("TotalBytes").GetInt64() != bytes
                    || b.GetProperty("ResourcesManifestSha256").GetString() != Convert.ToHexStringLower(SHA256.HashData(manifestBytes)))
                    return new(ErrorCode.ProtocolMismatch, "Resource deployment binding differs from its resource package. Reinstall the complete application package.");
            }
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException
            or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            return new(ErrorCode.ProtocolMismatch, "Resource package metadata is missing or invalid. Reinstall the complete application package. " + ex.Message);
        }
    }

    private static byte[] ReadResourceSidecar(string path, int maximumBytes)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Resource metadata cannot be a reparse point.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > maximumBytes)
            throw new InvalidDataException("Resource metadata exceeds its byte budget.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
