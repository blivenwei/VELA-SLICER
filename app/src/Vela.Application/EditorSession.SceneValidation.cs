using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>The desktop asks for scene validation after a committed Document change: the scene check of the import context
/// (resynced to the Document first, configuration included) or, for a complete project, of the active plate's derived context.</summary>
public sealed partial class EditorSession
{
    /// <summary>The scene check of the Document at <paramref name="expectedRevision"/>; null value for an empty scene. Busy while
    /// slicing; Cancelled when the Document moved on or <paramref name="ct"/> fired (the result would be stale).</summary>
    public async Task<KernelResult<JsonElement?>> ValidateSceneAsync(long expectedRevision, CancellationToken ct = default)
    {
        try { await sceneGate.WaitAsync(ct); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        try
        {
            if (lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var snapshot = Document.Snapshot();
            if (snapshot.Revision != expectedRevision) return new(ErrorCode.Cancelled, null);
            if (snapshot.Geometry is null || snapshot.Geometry.Meshes.Count == 0) return new(ErrorCode.Success, null);
            WorkerResponse validated;
            if (snapshot.ProjectAuthority is { } authority)
                validated = await worker.RequestAsync("project-scene-validation",
                    new ProjectPlateRequest(SessionId, authority.AuthorityId, authority.NativeRevision, authority.ActivePlateId), ct);
            else
            {
                if (snapshot.KernelInputPath is null) return new(ErrorCode.Success, null);
                var synced = await SyncNativeModelForCheckAsync(snapshot, expectedRevision, ct);
                if (!synced.IsSuccess) return new(synced.ErrorCode, null, synced.Message);
                var tValidate = System.Diagnostics.Stopwatch.GetTimestamp();
                validated = await worker.RequestAsync("scene-validation", new { }, ct);
                EditStage("scene validation (engine)", tValidate);
            }
            if (validated.ErrorCode != ErrorCode.Success) return new(validated.ErrorCode, null, validated.Message);
            if (!Document.IsCurrent(expectedRevision)) return new(ErrorCode.Cancelled, null);
            return new(ErrorCode.Success, validated.Data is { ValueKind: JsonValueKind.Object } data ? data.Clone() : null);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (JsonException ex) { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally { sceneGate.Release(); }
    }

    /// <summary>Model mode, under sceneGate: native follows the Document (undo/redo change only the Document: model, filaments,
    /// paint), then its configuration. Cancelled when the Document moved on.</summary>
    private async Task<KernelResult> SyncNativeModelForCheckAsync(SceneSnapshot snapshot, long expectedRevision, CancellationToken ct, bool replayPaint = true)
    {
        var resynced = await ResyncNativeModelAsync(ct, replayPaint);
        return resynced.IsSuccess ? await AlignConfigurationAsync(snapshot, ct, expectedRevision) : resynced;
    }

    /// <summary>The engine takes the Document's settings when it holds others. With <paramref name="expectedRevision"/>: Cancelled instead
    /// when the Document moved on.</summary>
    private async Task<KernelResult> AlignConfigurationAsync(SceneSnapshot snapshot, CancellationToken ct, long? expectedRevision = null)
    {
        var holds = await HoldsConfigurationAsync(snapshot, ct);
        if (!holds.IsSuccess || holds.Value) return new(holds.ErrorCode, holds.Message);
        if (expectedRevision is { } revision && !Document.IsCurrent(revision)) return new(ErrorCode.Cancelled);
        return await ConfigureDocumentAsync(snapshot);
    }

    private async Task<KernelResult<bool>> HoldsConfigurationAsync(SceneSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.ConfigurationJson == "{}") return new(ErrorCode.Success, true);
        var current = await worker.RequestAsync("configuration", new { }, ct);
        return new(current.ErrorCode, current.Data is { ValueKind: JsonValueKind.Object } held && SameJson(held, snapshot.ConfigurationJson), current.Message);
    }

    private static bool SameJson(JsonElement held, string documentJson)
    {
        using var document = JsonDocument.Parse(documentJson);
        var expected = document.RootElement;
        if (expected.ValueKind != JsonValueKind.Object) return false;
        var count = 0;
        foreach (var property in held.EnumerateObject())
        {
            count++;
            if (!expected.TryGetProperty(property.Name, out var value) || value.GetRawText() != property.Value.GetRawText()) return false;
        }
        return count == expected.EnumerateObject().Count();
    }
}
