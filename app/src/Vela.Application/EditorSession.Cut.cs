using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>One cut: the plane (world, row-major rigid 4 x 4, normal pointing to the upper half = object A), the halves kept and what
/// happens to each (keep orientation / place on cut / flip; cut to parts).</summary>
public sealed record CutRequest(IReadOnlyList<double> Plane, bool KeepUpper = true, bool KeepLower = true, bool PlaceUpperOnCut = false,
    bool PlaceLowerOnCut = false, bool FlipUpper = false, bool FlipLower = false, bool CutToParts = false);

public sealed partial class EditorSession
{
    public const string CutSingleInstanceOnly = "Cutting requires one complete object with a single instance.";

    // As Lix GLGizmoCut: single full instance activation, at least one kept side, one snapshot, KeepPaint, replace the old object and
    // select the appended pieces.
    public Task<KernelResult> CutSelectedObjectAsync(double z, bool keepUpper = true, bool keepLower = true, CancellationToken ct = default) =>
        double.IsFinite(z) ? CutSelectedObjectAsync(new CutRequest(ModelTransforms.Translation(0, 0, z), keepUpper, keepLower, PlaceUpperOnCut: true), ct)
            : Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Choose a finite cut height and keep at least one side."));

    /// <summary>The engine takes flipUpper / flipLower / cutToParts / separateHalves (its <c>cut-options</c> line).</summary>
    public const string CutOptionsCapability = "cut-options";
    public bool CutOptionsSupported => Declares(CutOptionsCapability);

    /// <summary>A cut through any plane: the plane's world matrix, the halves kept, each half's placement. With an engine that declares
    /// <c>cut-options</c> the halves are kept apart as Bambu does (separateHalves); without it only plane, keep and place on cut are sent.</summary>
    public Task<KernelResult> CutSelectedObjectAsync(CutRequest request, CancellationToken ct = default)
    {
        if (request.Plane is not { Count: 16 } plane || plane.Any(x => !double.IsFinite(x)) || !request.KeepUpper && !request.KeepLower)
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Choose a finite cut height and keep at least one side."));
        if (request.CutToParts && (!request.KeepUpper || !request.KeepLower))
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Cut to parts keeps both halves."));
        var options = CutOptionsSupported;
        if (!options && (request.FlipUpper || request.FlipLower || request.CutToParts))
            return Task.FromResult(new KernelResult(ErrorCode.Unsupported, "This engine does not support this tool yet."));
        var cut = CutPayload(request, options);
        return Document.Snapshot().ProjectAuthority is null ? CutModelAsync(cut, ct) : CutProjectAsync(cut, ct);
    }

    internal static Dictionary<string, object> CutPayload(CutRequest r, bool options)
    {
        var parts = r.CutToParts;
        var cut = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["planeTransform"] = r.Plane.ToArray(), ["keepUpper"] = r.KeepUpper, ["keepLower"] = r.KeepLower,
            ["placeUpperOnCut"] = !parts && r.PlaceUpperOnCut, ["placeLowerOnCut"] = !parts && r.PlaceLowerOnCut,
        };
        if (!options) return cut;
        cut["flipUpper"] = !parts && r.FlipUpper; cut["flipLower"] = !parts && r.FlipLower;
        cut["cutToParts"] = parts; cut["separateHalves"] = !parts;
        return cut;
    }

    private static (int Object, int Instance)? CutTarget(SceneSnapshot snapshot, SceneSelection selected)
    {
        if (snapshot.Geometry is null || selected.Mode != SelectionMode.Instance || selected.IsEmpty) return null;
        var targets = ModelTransforms.SelectedInstances(snapshot.Geometry.Json, selected);
        if (targets.Count != 1) return null;
        var target = targets[0];
        return ModelTransforms.ObjectAt(snapshot.Geometry.Json, target.Object).GetProperty("instances").GetArrayLength() == 1 ? target : null;
    }

    private async Task<KernelResult> CutModelAsync(Dictionary<string, object> cut, CancellationToken ct)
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
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Cancelled, "Scene changed before cutting.");
            var target = CutTarget(previous, Selection);
            if (target is not { } selected || previous.KernelInputPath is null) return new(ErrorCode.InvalidArgument, CutSingleInstanceOnly);
            if (IsPlateObjectLocked(previous, selected.Object)) return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
            // A standalone SliceCore cannot export paint and does not re-project it onto the cut halves: refuse painted scenes up front.
            if (PaintNeedsReference && previous.Paint is { IsEmpty: false }) return new(ErrorCode.Unsupported, PaintedTopologyUnsupported);
            var synced = await ResyncNativeModelAsync(linked.Token);
            if (!synced.IsSuccess) return synced;
            owned = assets.ReserveInput("cut.3mf");
            sent = true;
            var payload = new Dictionary<string, object>(cut, StringComparer.Ordinal) { ["object"] = selected.Object, ["instance"] = selected.Instance, ["ownedPath"] = owned };
            var response = await worker.RequestNativeAsync("cut-model", payload, Guid.NewGuid(), linked.Token);
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            // Once native has committed, finish its readback even if the caller cancels.
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message);
            var geometry = await ReadCutModelGeometryAsync(scene, previous.ConfigurationJson, lifetime.Token);
            var paint = PaintNeedsReference
                ? new KernelResult<PaintMap>(ErrorCode.Success, PaintMap.Empty)
                : await ExportPaintAsync(-1, -1, lifetime.Token);
            if (!paint.IsSuccess || paint.Value is null) return new(paint.ErrorCode, paint.Message);
            var effective = await ReadEffectivePaintAsync(lifetime.Token);
            var oldCount = previous.Geometry!.Json.GetProperty("objects").GetArrayLength();
            var newCount = scene.GetProperty("objects").GetArrayLength();
            if (newCount < oldCount) return new(ErrorCode.ProtocolMismatch, "Cut did not return its replacement objects.");
            var filaments = CutFilaments(previous.ObjectFilaments, scene, selected.Object);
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
            })) return new(ErrorCode.Cancelled, "Scene changed while cutting.");
            SelectObjects(Enumerable.Range(oldCount - 1, newCount - oldCount + 1));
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

    private static ObjectFilamentMap CutFilaments(ObjectFilamentMap? previous, JsonElement scene, int removed)
    {
        var map = ObjectFilamentMap.Empty;
        foreach (var item in previous?.Assignments ?? [])
            if (item.ObjectIndex != removed) map = map.With(item.ObjectIndex > removed ? item.ObjectIndex - 1 : item.ObjectIndex, item.VolumeIndex, item.Filament);
        // The resulting objects carry the native inherited configs. Keep those in the replay map as native re-import drops overrides.
        var objects = scene.GetProperty("objects");
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var obj = objects[o];
            if (obj.TryGetProperty("config", out var objectConfig))
                map = map.WithParameters(o, -1, objectConfig.EnumerateObject().Where(x => x.Name != "extruder")
                    .ToDictionary(x => x.Name, x => (string?)x.Value.GetString(), StringComparer.Ordinal));
            if (obj.TryGetProperty("extruder", out var extruder) && extruder.TryGetInt32(out var filament) && filament > 0) map = map.With(o, -1, filament);
            var v = 0;
            foreach (var part in obj.GetProperty("volumes").EnumerateArray())
            {
                if (part.TryGetProperty("config", out var partConfig))
                    map = map.WithParameters(o, v, partConfig.EnumerateObject().Where(x => x.Name != "extruder")
                        .ToDictionary(x => x.Name, x => (string?)x.Value.GetString(), StringComparer.Ordinal));
                if (part.TryGetProperty("extruder_override", out var own) && own.TryGetInt32(out var value) && value > 0) map = map.With(o, v, value);
                v++;
            }
        }
        return map;
    }

    /// <param name="reuse">The geometry before the edit (same object count): an object other than <paramref name="edited"/> whose parts
    /// keep their mesh keys (<c>mesh_key</c>, same part count) keeps its <see cref="RenderMesh"/> objects when indices, matrix, colour,
    /// slot and type match; null reads every part.</param>
    /// <param name="moved">With <paramref name="reuse"/>, after objects were removed: new object index → its index in
    /// <paramref name="reuse"/>; such an object other than <paramref name="edited"/> keeps its meshes, renumbered.</param>
    private async Task<SceneGeometry> ReadCutModelGeometryAsync(JsonElement scene, string configurationJson, CancellationToken ct, SceneGeometry? reuse = null, int? edited = null,
        IReadOnlyDictionary<int, int>? moved = null)
    {
        using var config = JsonDocument.Parse(configurationJson);
        var meshes = new List<RenderMesh>(); var objects = scene.GetProperty("objects");
        var reusable = edited is not null && reuse is { } r && r.Json.GetProperty("objects").GetArrayLength() == objects.GetArrayLength() ? r : null;
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var obj = objects[o]; var volumes = obj.GetProperty("volumes");
            if (reusable is not null && o != edited && KeptObjectMeshes(reusable, o, obj, config.RootElement, scene) is { } kept) { meshes.AddRange(kept); continue; }
            if (moved is not null && reuse is not null && o != edited && moved.TryGetValue(o, out var was) && KeptObjectMeshes(reuse, was, obj, config.RootElement, scene) is { } shifted)
            { meshes.AddRange(was == o ? shifted : shifted.Select(m => m with { ObjectIndex = o })); continue; }
            for (var v = 0; v < volumes.GetArrayLength(); v++)
            {
                var part = volumes[v]; var volumeType = VolumeTypeOf(part); if (!IsDrawnVolumeType(volumeType)) continue;
                var path = Vela.Contracts.AppTemp.NewFilePath("vela-cut-", ".orcamesh");
                try
                {
                    var response = await worker.RequestAsync("mesh", new { objectIndex = o, volumeIndex = v, outputPath = path }, ct);
                    if (response.ErrorCode != ErrorCode.Success) throw new ProjectInputException(response.ErrorCode, response.Message ?? "Cut mesh readback failed.");
                    var mesh = MeshExchange.Read(path); var local = Matrix(part.GetProperty("transform"));
                    var slot = MaterialSlot(part); var i = 0;
                    foreach (var instance in obj.GetProperty("instances").EnumerateArray())
                        meshes.Add(new(mesh, Multiply(Matrix(instance.GetProperty("transform")), local), MaterialColor(config.RootElement, slot, scene), slot)
                            { ObjectIndex = o, VolumeIndex = v, InstanceIndex = i++, VolumeType = volumeType });
                }
                finally { if (File.Exists(path)) File.Delete(path); }
            }
        }
        return new(scene.Clone(), meshes.AsReadOnly());
    }

    private static string? IdText(JsonElement e) => e.TryGetProperty("object_id", out var value) ? value.GetRawText() : null;

    // The part's mesh content key (scene summary "mesh_key", S-WRK-001 9.4.2-3; same value as the project summary's meshKey).
    // A summary without it (an older engine) gives null: nothing is reused.
    private static string? MeshKeyOf(JsonElement volume) =>
        volume.TryGetProperty("mesh_key", out var key) && key.ValueKind == JsonValueKind.String && key.GetString() is { Length: > 0 } text ? text : null;

    /// <summary>The meshes object <paramref name="o"/> had before, when they still describe it exactly (same object id, the same parts by
    /// mesh key, and each mesh it would get now has an old one with the same indices, matrix, colour, slot and type). Null otherwise.</summary>
    private static IReadOnlyList<RenderMesh>? KeptObjectMeshes(SceneGeometry before, int o, JsonElement obj, JsonElement config, JsonElement scene)
    {
        var old = before.Json.GetProperty("objects")[o]; var volumes = obj.GetProperty("volumes"); var oldVolumes = old.GetProperty("volumes");
        if (IdText(old) != IdText(obj) || oldVolumes.GetArrayLength() != volumes.GetArrayLength()) return null;
        for (var v = 0; v < volumes.GetArrayLength(); v++)
            if (MeshKeyOf(volumes[v]) is not { } key || MeshKeyOf(oldVolumes[v]) != key) return null;
        var had = before.Meshes.Where(m => m.ObjectIndex == o).ToArray();
        var kept = new List<RenderMesh>();
        for (var v = 0; v < volumes.GetArrayLength(); v++)
        {
            var part = volumes[v]; var volumeType = VolumeTypeOf(part); if (!IsDrawnVolumeType(volumeType)) continue;
            var local = Matrix(part.GetProperty("transform")); var slot = MaterialSlot(part); var color = MaterialColor(config, slot, scene); var i = 0;
            foreach (var instance in obj.GetProperty("instances").EnumerateArray())
            {
                var transform = Multiply(Matrix(instance.GetProperty("transform")), local);
                var index = i++;
                if (had.FirstOrDefault(m => m.VolumeIndex == v && m.InstanceIndex == index) is not { } mesh || mesh.Color != color || mesh.MaterialSlot != slot
                    || mesh.VolumeType != volumeType
                    || !mesh.Transform.AsSpan().SequenceEqual(transform)) return null;
                kept.Add(mesh);
            }
        }
        return kept.Count == had.Length ? kept : null;
    }
}
