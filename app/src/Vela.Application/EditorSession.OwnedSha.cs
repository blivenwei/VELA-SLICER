using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>SHA-256 of an owned 3MF the engine has just written: the engine hashed it after closing the file and replies "ownedSha256"
    /// (lower-case hex, D-PERF-010 4.5), so the file is not read again here. A reply without it (an older engine, the legacy Worker) falls back
    /// to hashing the file.</summary>
    private static async Task<string> OwnedSha256Async(WorkerResponse reply, string owned, CancellationToken ct)
    {
        if (reply.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("ownedSha256", out var digest)
            && digest.ValueKind == JsonValueKind.String && digest.GetString() is { Length: 64 } hex && hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return hex;
        await using var stream = new FileStream(owned, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }
}
