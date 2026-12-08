using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

// The projected mask from the engine's compiled outline. decal-outline reads no session state, so it is sent while a decal edit is in
// flight (the engine answers instead of Busy) and needs no scene gate.
public sealed partial class EditorSession
{
    /// <summary>SliceCore lists decal-outline in its identity as handled itself ("self"); an older engine has no such row (its default
    /// handling does not count: the command is never forwarded to the bundled Worker).</summary>
    public bool DecalOutlineServed => SliceCore is { } core && core.Commands.TryGetValue(DecalProtocol.Outline, out var handling) && handling == "self";

    public async Task<KernelResult<DecalOutline>> DecalOutlineAsync(JsonObject payload, CancellationToken ct = default)
    {
        if (!DecalOutlineServed) return new(ErrorCode.Unsupported, null, "decal-outline is not served by this engine.");
        try
        {
            var response = await worker.RequestAsync(DecalProtocol.Outline, payload, ct);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            return response.Data is { ValueKind: JsonValueKind.Object } data ? new(ErrorCode.Success, DecalRead.Outline(data)) : new(ErrorCode.ProtocolMismatch, null, "decal-outline omitted its result.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }

    /// <summary>The stored outline of decal <paramref name="key"/> on object <paramref name="objectIndex"/>: the preview of a decal whose
    /// font is not on this computer. Read-only; null value when it is not listed or its outline could not be computed.</summary>
    public async Task<KernelResult<DecalOutline?>> StoredDecalOutlineAsync(int objectIndex, string key, CancellationToken ct = default)
    {
        if (!DecalOutlineServed) return new(ErrorCode.Unsupported, null, "decal-outline is not served by this engine.");
        var scene = Document.Snapshot();
        try
        {
            WorkerResponse response;
            if (scene.ProjectAuthority is { } authority)
            {
                var ids = ObjectIds(authority.Summary).Where(x => x.Value == objectIndex).Select(x => x.Key).ToArray();
                if (ids.Length != 1) return new(ErrorCode.Success, null);
                response = await worker.RequestAsync(DecalProtocol.ProjectList, new { sessionId = SessionId, authorityId = authority.AuthorityId, expectedNativeRevision = authority.NativeRevision, objectId = ids[0], outlines = true }, ct);
            }
            else response = await worker.RequestAsync(DecalProtocol.List, new { @object = objectIndex, outlines = true }, ct);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            if (response.Data is not { ValueKind: JsonValueKind.Object } data) return new(ErrorCode.ProtocolMismatch, null, "decal-list omitted its result.");
            return new(ErrorCode.Success, DecalRead.List(data).SelectMany(o => o.Decals).FirstOrDefault(d => d.Key == key)?.Outline);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }
}
