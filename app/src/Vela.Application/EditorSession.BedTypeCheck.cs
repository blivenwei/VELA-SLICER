using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>One finding of the plate type vs filament check: SliceCore's message id, English text and parameters (shown through the
/// engine message table like a slice's warnings), and the slice reply's level (1: serious warning).</summary>
public sealed record BedTypeFinding(string MessageId, string Message, JsonElement? Parameters, int Level);

/// <summary>The plate type vs filament check of <see cref="PlateIndex"/> (D-BED-001 §5): the Cool Steel Plate refusal (the plate
/// cannot be sliced), the notes, and every plate the refusal blocks (0-based plate indices).</summary>
public sealed record BedTypeCheck(long Revision, int PlateIndex, BedTypeFinding? Refusal, IReadOnlyList<BedTypeFinding> Notes, IReadOnlySet<int> BlockedPlates)
{
    public static BedTypeCheck None(long revision, int plate) => new(revision, plate, null, [], new HashSet<int>());
}

// The official 2.4.1 checks the plate type against the filaments whenever the settings, the filaments or the plate change, and greys
// the slice button while the Cool Steel Plate refuses a filament (Plater.cpp sync_cold_plate_notification, MainFrame.cpp 2040).
// SliceCore answers it with the same function its pre-slice stage uses, without slicing (bed-type-check / project-bed-type-check).
public sealed partial class EditorSession
{
    /// <summary>The check of the active plate of the Document at <paramref name="expectedRevision"/>. Busy while slicing; Cancelled when
    /// the Document or the active plate moved on; Unsupported when the Worker has no such check (the slice still refuses).</summary>
    public async Task<KernelResult<BedTypeCheck>> CheckBedTypeAsync(long expectedRevision, CancellationToken ct = default)
    {
        try { await sceneGate.WaitAsync(ct); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        try
        {
            if (lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var snapshot = Document.Snapshot();
            if (snapshot.Revision != expectedRevision) return new(ErrorCode.Cancelled, null);
            var plate = ActiveIndex(snapshot);
            if (snapshot.Geometry is null || snapshot.Geometry.Meshes.Count == 0) return new(ErrorCode.Success, BedTypeCheck.None(expectedRevision, plate));
            WorkerResponse checkedPlate;
            var plates = ReadPlates(snapshot);
            if (snapshot.ProjectAuthority is { } authority)
                checkedPlate = await worker.RequestAsync(BedTypeCheckProtocol.ProjectCommand,
                    new ProjectPlateRequest(SessionId, authority.AuthorityId, authority.NativeRevision, authority.ActivePlateId), ct);
            else
            {
                if (snapshot.KernelInputPath is null) return new(ErrorCode.Success, BedTypeCheck.None(expectedRevision, plate));
                var synced = await SyncNativeModelForCheckAsync(snapshot, expectedRevision, ct);
                if (!synced.IsSuccess) return new(synced.ErrorCode, null, "engine model sync: " + synced.Message);
                checkedPlate = await worker.RequestAsync(BedTypeCheckProtocol.Command, new { plate }, ct);
            }
            if (checkedPlate.ErrorCode != ErrorCode.Success) return new(checkedPlate.ErrorCode, null, "check: " + checkedPlate.Message);
            if (!Document.IsCurrent(expectedRevision) || ActiveIndex(Document.Snapshot()) != plate) return new(ErrorCode.Cancelled, null);
            return new(ErrorCode.Success, ReadBedTypeCheck(checkedPlate.Data, expectedRevision, plate, plates));
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally { sceneGate.Release(); }
    }

    /// <summary><c>{refusal, notes, blockedPlates | blockedPlateIds}</c>; project plate ids become plate indices.</summary>
    internal static BedTypeCheck ReadBedTypeCheck(JsonElement? data, long revision, int plate, IReadOnlyList<PlateView> plates)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root) return BedTypeCheck.None(revision, plate);
        var refusal = root.TryGetProperty("refusal", out var r) && r.ValueKind == JsonValueKind.Object ? Finding(r) : null;
        var notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Array
            ? n.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(Finding).ToArray() : [];
        var blocked = new HashSet<int>();
        if (root.TryGetProperty("blockedPlates", out var indices) && indices.ValueKind == JsonValueKind.Array)
            foreach (var i in indices.EnumerateArray()) blocked.Add(i.GetInt32());
        if (root.TryGetProperty("blockedPlateIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
            foreach (var id in ids.EnumerateArray())
                if (plates.FirstOrDefault(p => p.EntityId == id.GetUInt64()) is { } view) blocked.Add(view.Index);
        return new(revision, plate, refusal, notes, blocked);

        static BedTypeFinding Finding(JsonElement x) => new(x.GetProperty("messageId").GetString() ?? "", x.GetProperty("message").GetString() ?? "",
            x.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p.Clone() : null,
            x.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 0);
    }
}
