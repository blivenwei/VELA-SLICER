using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Add part / negative part / modifier / support blocker / support enforcer, and change a volume's type, as official Orca
// GUI_ObjectList (load_generic_subobject, load_subobject / load_modifier, change_part_type). The engine (SliceCore VolumeEdit)
// makes the meshes, places them and applies the rules (last solid part, text parts, sorting by type); here the request is sent
// in scene summary indices (model mode) or entity ids (complete projects) and the result is one undo step, published as a
// topology edit like delete (EditorSession.ModelDelete.cs). Afterwards the new volumes are selected, one alone or several in
// part mode, and a changed volume stays selected.
public sealed partial class EditorSession
{
    internal const string VolumeEditSourceName = "volume-edit.3mf";
    public const string NoVolumeTarget = "Select one whole object or instance first.";

    public bool VolumeEditServed => EngineServes(Document.Snapshot().ProjectAuthority is null ? VolumeEditProtocol.Command : VolumeEditProtocol.ProjectCommand);

    /// <summary>The selection as one whole instance or one whole object (the instance is the first selected one, 0 for a whole
    /// object); null otherwise. The add submenus are enabled exactly when this is not null.</summary>
    public (int Object, int Instance)? VolumeAddTarget
    {
        get
        {
            var selected = Selection;
            if (selected.IsEmpty || selected.Mode != SelectionMode.Instance || Document.Snapshot().Geometry is null || !VolumeEditServed) return null;
            if (selected.Items.Length == 1 && selected.Items[0] is { VolumeIndex: < 0 } only)
                return (only.ObjectIndex, Math.Max(0, only.InstanceIndex));
            return null;
        }
    }

    /// <summary>Adds <paramref name="shape"/> (one of <see cref="VolumeEditProtocol.Shapes"/>) as a volume of
    /// <paramref name="type"/> to object <paramref name="objectIndex"/>, placed beside instance <paramref name="instanceIndex"/>.
    /// One undo step; the new volume is selected.</summary>
    public Task<KernelResult> AddPrimitiveVolumeAsync(int objectIndex, int instanceIndex, VolumeType type, string shape, CancellationToken ct = default)
    {
        if (!VolumeEditProtocol.Shapes.Contains(shape)) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Unknown shape."));
        return AddVolumesAsync(objectIndex, instanceIndex, type, new { kind = "primitive", shape }, ct);
    }

    /// <summary>Every file in <paramref name="paths"/> becomes one volume of <paramref name="type"/>, placed by its source offset;
    /// one undo step for all of them; a file that cannot be read changes nothing.</summary>
    public async Task<KernelResult> AddVolumesFromFilesAsync(int objectIndex, int instanceIndex, VolumeType type, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (paths.Count is 0 or > VolumeEditProtocol.MaximumPaths || paths.Any(p => !Path.IsPathFullyQualified(p)))
            return new KernelResult(ErrorCode.InvalidArgument, "Choose 1 to 64 model files.");
        // An engine that serves the reload takes "sourceFiles": the files become session-owned copies first (as Add Models) and each
        // new part records the user's own file, so "Reload from disk" finds it. Another engine reads the user's files as before.
        if (SliceCore?.Serves(ModelFileProtocol.ReloadVolumesCommand) != true) return await AddVolumesAsync(objectIndex, instanceIndex, type, new { kind = "files", paths = paths.ToArray() }, ct);
        var prepared = new List<PreparedProjectInput>();
        try
        {
            foreach (var path in paths)
            {
                var preparation = await opener.PrepareAsync(new ProjectOpenRequest(SessionId, Guid.NewGuid(), Document.Revision, path, ProjectOpenIntent.ImportGeometry), ct);
                if (!preparation.IsSuccess || preparation.Value is null) return new(preparation.ErrorCode, AppendFileName(preparation.Message, path));
                prepared.Add(preparation.Value);
            }
            return await AddVolumesAsync(objectIndex, instanceIndex, type,
                new { kind = "files", paths = prepared.Select(p => p.OwnedPath).ToArray(), sourceFiles = paths.Select(Path.GetFullPath).ToArray() }, ct);
        }
        finally
        {
            foreach (var p in prepared) p.Dispose();
        }
    }

    /// <summary>Volume <paramref name="volumeIndex"/> of object <paramref name="objectIndex"/> becomes <paramref name="type"/>; its
    /// settings stay. The same type changes nothing. One undo step; the volume stays selected.</summary>
    public async Task<KernelResult> ChangeVolumeTypeAsync(int objectIndex, int volumeIndex, VolumeType type, CancellationToken ct = default)
    {
        var scene = Document.Snapshot();
        if (scene.Geometry is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
        var ids = VolumeIds(SummaryOf(scene), objectIndex);
        if (volumeIndex < 0 || volumeIndex >= ids.Length) return new(ErrorCode.InvalidArgument, "Volume edit target outside model");
        if (VolumeTypeOf(SummaryOf(scene), objectIndex, volumeIndex) == (int)type) return new(ErrorCode.Success);
        var volumeId = ids[volumeIndex];
        var result = await VolumeEditAsync(objectIndex, (index, summary) => new { op = "type", @object = index, volume = volumeIndex, type = (int)type },
            (objectId, summary) => new { op = "type", objectId, volumeId, type = (int)type }, ct);
        if (result.IsSuccess) SelectVolumes(objectIndex, [volumeId]);
        return result;
    }

    /// <summary>Renames object <paramref name="objectIndex"/> (<paramref name="volumeIndex"/> -1; an object with one volume renames
    /// it too) or its volume. The engine checks the name; the same name changes nothing. One undo step.</summary>
    public async Task<KernelResult> RenameAsync(int objectIndex, int volumeIndex, string name, CancellationToken ct = default)
    {
        var scene = Document.Snapshot();
        if (scene.Geometry is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
        var summary = SummaryOf(scene);
        if (objectIndex < 0 || objectIndex >= ObjectCount(summary)) return new(ErrorCode.InvalidArgument, "Volume edit target outside model");
        var ids = VolumeIds(summary, objectIndex);
        if (volumeIndex >= ids.Length) return new(ErrorCode.InvalidArgument, "Volume edit target outside model");
        var current = volumeIndex < 0 ? summary.GetProperty("objects")[objectIndex] : Entries(summary, objectIndex, "volumes")[volumeIndex];
        if (current.TryGetProperty("name", out var old) && old.ValueKind == JsonValueKind.String && old.GetString() == name
            && (volumeIndex >= 0 || ids.Length != 1 || Entries(summary, objectIndex, "volumes")[0].TryGetProperty("name", out var only) && only.GetString() == name))
            return new(ErrorCode.Success);
        var kept = Selection;
        var result = volumeIndex < 0
            ? await VolumeEditAsync(objectIndex, (index, _) => new { op = "name", @object = index, name }, (objectId, _) => new { op = "name", objectId, name }, ct)
            : await VolumeEditAsync(objectIndex, (index, _) => new { op = "name", @object = index, volume = volumeIndex, name },
                (objectId, _) => new { op = "name", objectId, volumeId = ids[volumeIndex], name }, ct);
        if (result.IsSuccess && !kept.IsEmpty) SetSelection(kept);
        return result;
    }

    private async Task<KernelResult> AddVolumesAsync(int objectIndex, int instanceIndex, VolumeType type, object source, CancellationToken ct)
    {
        var scene = Document.Snapshot();
        if (scene.Geometry is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
        var summary = SummaryOf(scene);
        if (objectIndex < 0 || objectIndex >= ObjectCount(summary) || instanceIndex < 0 || instanceIndex >= InstanceIds(summary, objectIndex).Length)
            return new(ErrorCode.InvalidArgument, "Volume edit target outside model");
        var before = VolumeIds(summary, objectIndex).ToHashSet();
        var result = await VolumeEditAsync(objectIndex, (index, _) => new { op = "add", @object = index, instance = instanceIndex, type = (int)type, source },
            (objectId, now) => new { op = "add", objectId, instanceId = InstanceIds(now, objectIndex)[instanceIndex], type = (int)type, source }, ct);
        if (result.IsSuccess) SelectVolumes(objectIndex, VolumeIds(SummaryOf(Document.Snapshot()), objectIndex).Where(id => !before.Contains(id)).ToArray());
        return result;
    }

    private async Task<KernelResult> VolumeEditAsync(int objectIndex, Func<int, JsonElement, object> modelEdit, Func<ulong, JsonElement, object> projectEdit,
        CancellationToken ct, string modelCommand = VolumeEditProtocol.Command, string projectCommand = VolumeEditProtocol.ProjectCommand,
        string sourceName = VolumeEditSourceName)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        if (Document.Snapshot().ProjectAuthority is null) return await VolumeEditModelAsync(objectIndex, modelEdit, ct, modelCommand, sourceName);
        return await ChangeWithRestorePointsAsync((scene, authority) =>
        {
            var objects = authority.Summary.GetProperty("objects");
            if (objectIndex < 0 || objectIndex >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Volume edit target outside model"));
            var edit = projectEdit(objects[objectIndex].GetProperty("id").GetUInt64(), authority.Summary);
            return (projectCommand, new ProjectVolumeEditInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), JsonSerializer.SerializeToElement(edit)), null);
        }, rebaseline: false, ct, reprojectGeometry: true);
    }

    // Model mode, as DeleteModelAsync: native edits its live model and writes it into the session's owned assets; the readback is
    // published with that file as one step. The engine runs the command in the background; cancelling before it publishes leaves
    // everything as it was.
    private async Task<KernelResult> VolumeEditModelAsync(int objectIndex, Func<int, JsonElement, object> edit, CancellationToken ct,
        string command = VolumeEditProtocol.Command, string sourceName = VolumeEditSourceName)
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
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, "Scene changed before the volume edit.");
            if (previous.Geometry is null || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, "No model loaded.");
            // A standalone SliceCore that cannot export paint would leave the Document's paint indexed against the old volumes.
            if (PaintNeedsReference && previous.Paint is { IsEmpty: false }) return new(ErrorCode.Unsupported, PaintedTopologyUnsupported);
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return synced;
            owned = assets.ReserveInput(sourceName);
            var payload = JsonSerializer.SerializeToNode(edit(objectIndex, previous.Geometry.Json))!.AsObject();
            payload["ownedPath"] = owned;
            sent = true;
            var response = await worker.RequestNativeAsync(command, payload, Guid.NewGuid(), linked.Token);
            // Native is atomic: on an error reply (or a cancel before it published) the live model is unchanged and no file is left.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            if (response.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("changed", out var changed) && changed.ValueKind == JsonValueKind.False)
            { sent = false; return new(ErrorCode.Success); }
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token, previous.Geometry, objectIndex);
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
            })) return new(ErrorCode.Cancelled, "Scene changed during the volume edit.");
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

    // After adding: one new volume is selected alone, several go into part selection all selected; part rows of the list select
    // instance 0 (SelectPart).
    private void SelectVolumes(int objectIndex, IReadOnlyList<ulong> volumeIds)
    {
        var ids = VolumeIds(SummaryOf(Document.Snapshot()), objectIndex);
        var indices = volumeIds.Select(id => Array.IndexOf(ids, id)).Where(i => i >= 0).Order().ToArray();
        if (indices.Length == 0) return;
        SetSelection(new(SelectionMode.Volume, indices.Select(v => Item(objectIndex, 0, v)).ToImmutableArray()));
    }

    private static JsonElement SummaryOf(SceneSnapshot scene) => scene.ProjectAuthority?.Summary ?? scene.Geometry?.Json ?? default;

    private static int ObjectCount(JsonElement summary) =>
        summary.ValueKind == JsonValueKind.Object && summary.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array ? objects.GetArrayLength() : 0;

    internal static ulong[] VolumeIds(JsonElement summary, int objectIndex) => Entries(summary, objectIndex, "volumes")
        .Select(v => (v.TryGetProperty("volume_id", out var id) || v.TryGetProperty("id", out id)) && id.TryGetUInt64(out var value) ? value : 0UL).ToArray();

    private static ulong[] InstanceIds(JsonElement summary, int objectIndex) => Entries(summary, objectIndex, "instances")
        .Select(v => (v.TryGetProperty("instance_id", out var id) || v.TryGetProperty("id", out id)) && id.TryGetUInt64(out var value) ? value : 0UL).ToArray();

    private static int? VolumeTypeOf(JsonElement summary, int objectIndex, int volumeIndex)
    {
        var volumes = Entries(summary, objectIndex, "volumes");
        return volumeIndex >= 0 && volumeIndex < volumes.Length && volumes[volumeIndex].TryGetProperty("type", out var t) && t.TryGetInt32(out var type) ? type : null;
    }

    private static JsonElement[] Entries(JsonElement summary, int objectIndex, string name)
    {
        if (objectIndex < 0 || objectIndex >= ObjectCount(summary)) return [];
        var obj = summary.GetProperty("objects")[objectIndex];
        return obj.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];
    }
}
