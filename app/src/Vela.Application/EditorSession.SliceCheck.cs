using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>One error of the pre-slice check: what the slice would refuse. Kind is "scene" (the slice's scene validation), "safety" (a
/// safety refusal), "unsupported" (a refusal of a standalone SliceCore) or "input" (the preparation failed). MessageId null: Message is
/// plain text (the scene check's own sentences).</summary>
public sealed record SliceCheckError(string Kind, string Message, string? MessageId, JsonElement? Parameters, string? ObjectName, string? OptKey);

/// <summary>The pre-slice check of <see cref="PlateIndex"/> at <see cref="Revision"/> (D-VAL-003): the errors the slice would refuse with,
/// the warnings the slice would show (the slice reply's shape), and the plate type vs filament check of the same preparation.
/// Checked false: nothing was judged (empty scene or plate).</summary>
public sealed record SliceCheck(long Revision, int PlateIndex, bool Checked, IReadOnlyList<SliceCheckError> Errors, IReadOnlyList<SliceWarning> Warnings, BedTypeCheck Bed)
{
    public static SliceCheck None(long revision, int plate) => new(revision, plate, false, [], [], BedTypeCheck.None(revision, plate));
}

// The official 2.4.1 validates after every change (Plater.cpp update_background_process: background_process.validate after each apply,
// 13594-13640): an error is a red card and the plate cannot be sliced, warnings are notifications. SliceCore answers it with the slice's own
// preparation and checks, stopped before slicing (slice-check / project-slice-check).
public sealed partial class EditorSession
{
    /// <summary>The engine declares the pre-slice check (a SliceCore Worker of this or a later build).</summary>
    public bool ServesSliceCheck => SliceCore is not null && EngineServes(SliceCheckProtocol.Command);

    /// <summary>The check of the active plate of the Document at <paramref name="expectedRevision"/>. Busy while slicing; Cancelled when
    /// the Document or the active plate moved on; Unsupported when the Worker has no such check.</summary>
    public async Task<KernelResult<SliceCheck>> CheckSliceAsync(long expectedRevision, CancellationToken ct = default)
    {
        try { await sceneGate.WaitAsync(ct); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        // The engine takes the scene of the moment it reads the request and checks it in the background (a large model takes seconds):
        // the gate is held until the request is on the connection, not for the whole check, so edits are not held up. The answer
        // is used only while the Document is still at the checked revision.
        var held = true;
        try
        {
            if (lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var snapshot = Document.Snapshot();
            if (snapshot.Revision != expectedRevision) return new(ErrorCode.Cancelled, null);
            var plate = ActiveIndex(snapshot);
            if (snapshot.Geometry is null || snapshot.Geometry.Meshes.Count == 0) return new(ErrorCode.Success, SliceCheck.None(expectedRevision, plate));
            (Task<WorkerResponse> Reply, Task<bool> Sent) request;
            var plates = ReadPlates(snapshot);
            if (snapshot.ProjectAuthority is { } authority)
                request = worker.RequestObservingSend(SliceCheckProtocol.ProjectCommand,
                    new ProjectPlateRequest(SessionId, authority.AuthorityId, authority.NativeRevision, authority.ActivePlateId), ct);
            else
            {
                if (snapshot.KernelInputPath is null) return new(ErrorCode.Success, SliceCheck.None(expectedRevision, plate));
                var synced = await SyncNativeModelForCheckAsync(snapshot, expectedRevision, ct);
                if (!synced.IsSuccess) return new(synced.ErrorCode, null, "engine model sync: " + synced.Message);
                request = worker.RequestObservingSend(SliceCheckProtocol.Command, new { plate }, ct);
            }
            await Task.WhenAny(request.Sent, request.Reply);
            sceneGate.Release();
            held = false;
            var checkedPlate = await request.Reply;
            if (checkedPlate.ErrorCode != ErrorCode.Success) return new(checkedPlate.ErrorCode, null, "check: " + checkedPlate.Message);
            if (!Document.IsCurrent(expectedRevision) || ActiveIndex(Document.Snapshot()) != plate) return new(ErrorCode.Cancelled, null);
            return new(ErrorCode.Success, ReadSliceCheck(checkedPlate.Data, expectedRevision, plate, plates));
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally { if (held) sceneGate.Release(); }
    }

    /// <summary><c>{checked, errors, warnings, bedType}</c>.</summary>
    internal static SliceCheck ReadSliceCheck(JsonElement? data, long revision, int plate, IReadOnlyList<PlateView> plates)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root) return SliceCheck.None(revision, plate);
        var judged = root.TryGetProperty("checked", out var c) && c.ValueKind == JsonValueKind.True;
        var errors = root.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Array
            ? e.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object && Text(x, "message") is { Length: > 0 }).Select(x => new SliceCheckError(
                Text(x, "kind") ?? "", Text(x, "message")!, Text(x, "messageId"),
                x.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p.Clone() : null, Text(x, "objectName"), Text(x, "optKey"))).ToArray()
            : [];
        var warnings = root.TryGetProperty("warnings", out var w) ? SliceWarning.FromArray(w) : [];
        var bed = ReadBedTypeCheck(root.TryGetProperty("bedType", out var b) ? b : null, revision, plate, plates);
        return new(revision, plate, judged, errors, warnings, bed);

        static string? Text(JsonElement x, string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
