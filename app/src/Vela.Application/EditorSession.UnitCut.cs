using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Unit conversion and Invalidate cut info of the right-click menus: the engine converts, sorts the parts, drops the objects to the bed
// and moves them to the end of the list, then the converted objects (or parts) are selected; invalidating applies to every object of
// the same cut. Both are one undo step: model mode publishes the engine's owned 3MF, complete projects use restore points.
public sealed partial class EditorSession
{
    internal const string ConvertedSourceName = "convert-units.3mf";
    internal const string InvalidatedSourceName = "invalidate-cut.3mf";

    public bool UnitConversionServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? UnitConvertProtocol.Command : UnitConvertProtocol.ProjectCommand);

    public bool InvalidateCutServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? InvalidateCutProtocol.Command : InvalidateCutProtocol.ProjectCommand);

    /// <summary>
    /// The selection's unit targets: parts (every item a part of the same object) give that object and the parts; objects /
    /// instances give the objects (distinct, ascending) and null parts. Null when nothing applies (empty, parts of more than one
    /// object, parts mixed with objects).
    /// </summary>
    public static (IReadOnlyList<int> Objects, IReadOnlyList<int>? Volumes)? UnitTargets(SceneSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.IsEmpty) return null;
        if (selection.Items.Any(x => x.VolumeIndex >= 0))
        {
            var o = selection.Items[0].ObjectIndex;
            if (selection.Items.Any(x => x.VolumeIndex < 0 || x.ObjectIndex != o)) return null;
            return ([o], selection.Items.Select(x => x.VolumeIndex).Distinct().Order().ToArray());
        }
        return (selection.Items.Select(x => x.ObjectIndex).Distinct().Order().ToArray(), null);
    }

    /// <summary>Whether none of the checked parts (the selected parts, else every part of the selected objects) already has the
    /// target state. False when the selection has no unit targets.</summary>
    public static bool UnitConversionApplies(JsonElement? scene, SceneSelection selection, UnitConversion conversion)
    {
        if (UnitTargets(selection) is not { } targets || scene is not { ValueKind: JsonValueKind.Object } s
            || !s.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array) return false;
        foreach (var o in targets.Objects)
        {
            if (o < 0 || o >= objects.GetArrayLength() || !objects[o].TryGetProperty("volumes", out var volumes)) return false;
            var checkedParts = targets.Volumes ?? Enumerable.Range(0, volumes.GetArrayLength()).ToArray();
            foreach (var v in checkedParts)
            {
                if (v < 0 || v >= volumes.GetArrayLength()) return false;
                var inches = Flag(volumes[v], "source_in_inches", "sourceInInches");
                var meters = Flag(volumes[v], "source_in_meters", "sourceInMeters");
                var respects = conversion switch
                {
                    UnitConversion.FromInches => inches,
                    UnitConversion.ToInches => !inches,
                    UnitConversion.FromMeters => meters,
                    _ => !meters,
                };
                if (respects) return false;
            }
        }
        return true;

        static bool Flag(JsonElement part, string model, string project) =>
            (part.TryGetProperty(model, out var value) || part.TryGetProperty(project, out value)) && value.ValueKind == JsonValueKind.True;
    }

    /// <summary>An item of the selection belongs to an object whose summary says "cut".</summary>
    public static bool SelectionHasCutObject(JsonElement? scene, SceneSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return selection.Items.Select(x => x.ObjectIndex).Distinct().Any(o => IsCutObject(scene, o));
    }

    private static bool IsCutObject(JsonElement? scene, int objectIndex) =>
        scene is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array
        && objectIndex >= 0 && objectIndex < objects.GetArrayLength() && objects[objectIndex].TryGetProperty("cut", out var cut) && cut.ValueKind == JsonValueKind.True;

    // ---- unit conversion ----

    /// <summary>Converts the selection. One undo step; afterwards the converted objects, or the converted parts, are selected.</summary>
    public async Task<KernelResult> ConvertUnitsAsync(UnitConversion conversion, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        var selection = Selection;
        var scene = Document.Snapshot().Geometry?.Json;
        if (UnitTargets(selection) is not { } targets || !UnitConversionApplies(scene, selection, conversion))
            return new(ErrorCode.InvalidArgument, "Unit conversion does not apply to the selection.");
        var objectIds = targets.Objects.Select(o => SceneSelection.ObjectIdOf(scene, o)).ToArray();
        var volumeIds = targets.Volumes?.Select(v => PartId(scene, targets.Objects[0], v)).ToArray();
        var items = targets.Volumes is { } parts
            ? parts.Select(v => (Object: targets.Objects[0], Instance: -1, Volume: v)).ToArray()
            : targets.Objects.Select(o => (Object: o, Instance: -1, Volume: -1)).ToArray();
        if (items.Length > UnitConvertProtocol.MaximumTargets) return new(ErrorCode.InvalidArgument, "Unit conversion does not apply to the selection.");
        KernelResult result;
        if (Document.Snapshot().ProjectAuthority is null) result = await ConvertUnitsModelAsync(conversion, items, ct);
        else
        {
            result = await ChangeWithRestorePointsAsync((now, authority) =>
            {
                var objects = authority.Summary.GetProperty("objects");
                var list = new List<object>(items.Length);
                foreach (var (o, _, v) in items)
                {
                    if (o < 0 || o >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Unit conversion target outside model"));
                    var volumes = objects[o].GetProperty("volumes");
                    if (v >= volumes.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Unit conversion target outside model"));
                    list.Add(new { objectId = objects[o].GetProperty("id").GetUInt64(), instanceId = 0UL, volumeId = v < 0 ? 0UL : volumes[v].GetProperty("id").GetUInt64() });
                }
                return (UnitConvertProtocol.ProjectCommand, new ProjectConvertUnitsInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    now.Revision, checked(now.Revision + 1), UnitConvertProtocol.Name(conversion), JsonSerializer.SerializeToElement(list)), null);
            }, rebaseline: false, ct, reprojectGeometry: true);
        }
        if (result.IsSuccess) SelectConverted(objectIds, volumeIds);
        return result;
    }

    // The new objects (whole) or the converted parts of the new object are selected; ids find them in the new order.
    private void SelectConverted(IReadOnlyList<ulong?> objectIds, IReadOnlyList<ulong?>? volumeIds)
    {
        var scene = Document.Snapshot().Geometry?.Json;
        var count = scene is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("objects", out var objects) ? objects.GetArrayLength() : 0;
        var indices = objectIds.Select(id => Enumerable.Range(0, count).FirstOrDefault(o => id is not null && SceneSelection.ObjectIdOf(scene, o) == id, -1))
            .Where(o => o >= 0).ToArray();
        if (indices.Length == 0) { ClearSelection(); return; }
        if (volumeIds is null) { SelectObjects(indices); return; }
        var o = indices[0];
        var parts = volumeIds.Select(id => Enumerable.Range(0, PartCount(scene, o)).FirstOrDefault(v => id is not null && PartId(scene, o, v) == id, -1))
            .Where(v => v >= 0).Distinct().Order().ToArray();
        if (parts.Length == 0) SelectObjects([o]);
        else SetSelection(new(SelectionMode.Volume, parts.Select(v => Item(o, 0, v)).ToImmutableArray()));
    }

    private static int PartCount(JsonElement? scene, int objectIndex) =>
        scene is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("objects", out var objects) && objectIndex >= 0 && objectIndex < objects.GetArrayLength()
        && objects[objectIndex].TryGetProperty("volumes", out var volumes) ? volumes.GetArrayLength() : 0;

    private static ulong? PartId(JsonElement? scene, int objectIndex, int volumeIndex)
    {
        if (volumeIndex < 0 || volumeIndex >= PartCount(scene, objectIndex)) return null;
        var part = scene!.Value.GetProperty("objects")[objectIndex].GetProperty("volumes")[volumeIndex];
        return (part.TryGetProperty("volume_id", out var id) || part.TryGetProperty("id", out id)) && id.TryGetUInt64(out var value) ? value : null;
    }

    private Task<KernelResult> ConvertUnitsModelAsync(UnitConversion conversion, IReadOnlyList<(int Object, int Instance, int Volume)> items, CancellationToken ct) =>
        OwnedModelEditAsync(UnitConvertProtocol.Command, ConvertedSourceName, "unit conversion", new
        {
            conversion = UnitConvertProtocol.Name(conversion),
            targets = items.Select(t => new { @object = t.Object, instance = t.Instance, volume = t.Volume }).ToArray(),
        }, ct);

    // ---- invalidate cut info ----

    /// <summary>Invalidates the cut information of the object of the selection's first item and of every object of the same cut.
    /// One undo step.</summary>
    public async Task<KernelResult> InvalidateCutAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        var selection = Selection;
        var scene = Document.Snapshot().Geometry?.Json;
        if (selection.IsEmpty || !IsCutObject(scene, selection.Items[0].ObjectIndex)) return new(ErrorCode.InvalidArgument, "The object has no cut information.");
        var target = selection.Items[0].ObjectIndex;
        if (Document.Snapshot().ProjectAuthority is null)
            return await OwnedModelEditAsync(InvalidateCutProtocol.Command, InvalidatedSourceName, "invalidate cut", new { @object = target }, ct);
        return await ChangeWithRestorePointsAsync((now, authority) =>
        {
            var objects = authority.Summary.GetProperty("objects");
            if (target >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Invalidate cut target outside model"));
            return (InvalidateCutProtocol.ProjectCommand, new ProjectInvalidateCutInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                now.Revision, checked(now.Revision + 1), objects[target].GetProperty("id").GetUInt64()), null);
        }, rebaseline: false, ct, reprojectGeometry: true);
    }

    // ---- model mode ----

    // As DeleteModelAsync: native edits its live model into the session's owned assets; the readback is published with that file as
    // one step. Objects keep their ids, so unchanged objects keep their meshes. The scene summary carries no mesh fingerprint: an edit
    // that moves vertices without changing the counts or matrices (a local stretch whose planes lie on existing vertex planes) passes
    // its object as edited, which is always read again.
    private async Task<KernelResult> OwnedModelEditAsync(string command, string sourceName, string what, object payload, CancellationToken ct, int? edited = null)
    {
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously); ownedOperations.Add(operation);
        }
        var entered = false; var sent = false; var published = false; string? owned = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, "Scene changed before the " + what + ".");
            if (previous.Geometry is null || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
            if (PaintNeedsReference && previous.Paint is { IsEmpty: false }) return new(ErrorCode.Unsupported, PaintedTopologyUnsupported);
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return synced;
            owned = assets.ReserveInput(sourceName);
            sent = true;
            var body = JsonSerializer.SerializeToNode(payload)!.AsObject();
            body["ownedPath"] = owned;
            var response = await worker.RequestNativeAsync(command, body, Guid.NewGuid(), linked.Token);
            // Native is atomic: on an error reply the live model is unchanged and no file was written.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token, previous.Geometry, edited,
                moved: MovedObjects(previous.Geometry.Json, scene));
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, PaintMap.Empty)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(paint.ErrorCode, paint.Message);
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            var filaments = CutFilaments(null, scene, -1);
            string sha;
            await using (var stream = File.OpenRead(owned)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, lifetime.Token));
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.EditModelGeometry(owned, geometry, identity, filaments, paint.Value.IsEmpty ? null : paint.Value, effective);
                nativeKernelInputPath = owned; nativeObjectFilaments = filaments;
                nativePaint = paint.Value.IsEmpty ? null : paint.Value; nativePaintCurrent = true;
                Volatile.Write(ref nativeModelDiverged, false); published = true;
            })) return new(ErrorCode.Cancelled, "Scene changed during the " + what + ".");
            return new(ErrorCode.Success);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, ex.Message); }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (!published)
            {
                if (sent) Volatile.Write(ref nativeModelDiverged, true);
                if (owned is not null) try { assets.Release(owned); } catch (IOException) { }
            }
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }
}
