using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// The objects of another file join the current scene (Worker "append-model"). Native keeps the session configuration, existing object
// indices and filament assignments, places the new objects next to the existing ones and writes the whole model as a geometry-only
// 3MF into the session's owned assets. That 3MF becomes the Document's single source, so slice re-import, resync, Worker recovery and
// undo keep working from one file.
public sealed partial class EditorSession
{
    internal const string ProjectAppendUnsupported = "完整 3MF 工程模式暂不支持添加模型，请先以模型方式导入。";
    internal const string AppendedSourceName = "scene.3mf";
    // The KernelInputPath the live native model was last loaded from. Undo/redo can switch the Document source; ResyncNativeModelAsync
    // re-imports when they differ. Guarded by sceneGate.
    private string? nativeKernelInputPath;

    /// <summary>Adds the objects of <paramref name="path"/> to the scene. An empty scene imports it instead, except a file the app made
    /// itself (a primitive): it is added to the empty model, so the project stays untitled and never takes the temporary file as its own.</summary>
    public async Task<KernelResult> AppendModelAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return new(ErrorCode.InvalidArgument, "No model file.");
        if (Document.Snapshot() is { KernelInputPath: null, ProjectAuthority: null } empty && !(empty.Geometry is null && IsBuiltinInput(path)))
            return await ImportAsync(path, ct);
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (lifetime.IsCancellationRequested || ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
            if (openOperations.Count >= MaximumPendingOpens) return new(ErrorCode.Busy, "Project open queue is full.");
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            openOperations.Add(operation); ownedOperations.Add(operation);
        }
        try { return Document.Snapshot().ProjectAuthority is not null ? await AppendProjectModelAsync(path, ct) : await AppendModelCoreAsync(path, ct); }
        finally
        {
            lock (disposeGate) { openOperations.Remove(operation); ownedOperations.Remove(operation); }
            operation.TrySetResult();
        }
    }

    /// <summary>Mesh content key (scene summary mesh_key) → the MeshData a drawn part of <paramref name="geometry"/> already holds.</summary>
    private static Dictionary<string, MeshData> MeshesByKey(SceneGeometry? geometry)
    {
        var shared = new Dictionary<string, MeshData>(StringComparer.Ordinal);
        if (geometry is null) return shared;
        var objects = geometry.Json.GetProperty("objects");
        foreach (var mesh in geometry.Meshes)
        {
            if (mesh.ObjectIndex < 0 || mesh.ObjectIndex >= objects.GetArrayLength()) continue;
            var volumes = objects[mesh.ObjectIndex].GetProperty("volumes");
            if (mesh.VolumeIndex < 0 || mesh.VolumeIndex >= volumes.GetArrayLength() || MeshKeyOf(volumes[mesh.VolumeIndex]) is not { } key) continue;
            shared.TryAdd(key, mesh.Mesh);
        }
        return shared;
    }

    /// <summary>The paint after objects were appended from <paramref name="first"/> on: the objects before it are unchanged, so only the
    /// new model parts are exported and merged into <paramref name="current"/> (many new parts: the whole model, as an import).</summary>
    /// <param name="copiesConfirmed">The engine's append reply said each new object carries its member's object's paint unchanged
    /// (<c>paintCopies</c>) and the engine's paint before the paste was <paramref name="current"/>: the guess needs no digest.</param>
    private async Task<KernelResult<PaintMap?>> ReadAppendedPaintAsync(PaintMap? current, JsonElement scene, int first, PlateMember[]? members, CancellationToken ct,
        bool copiesConfirmed = false)
    {
        var objects = scene.GetProperty("objects");
        // A paste of this scene's own objects (clone, copy and paste): each new object is a copy of its member's object, paint included. That
        // guess is taken when the engine's paint digest confirms it exactly; otherwise the new parts are exported.
        if (members is { Length: > 0 } && objects.GetArrayLength() - first == members.Length && !PaintNeedsReference)
        {
            var guess = current ?? PaintMap.Empty;
            var copies = new List<(int From, int To)>();
            for (var k = 0; k < members.Length; k++) copies.Add((members[k].ObjectIndex, first + k));
            if (copies.All(c => c.From >= 0 && c.From < first && objects[c.From].GetProperty("volumes").GetArrayLength() == objects[c.To].GetProperty("volumes").GetArrayLength()))
            {
                foreach (var (from, to) in copies) guess = guess.Union(guess.Remap((o, v) => o == from ? (to, v) : null));
                if (copiesConfirmed || await NativePaintEqualsAsync(guess, ct)) return new(ErrorCode.Success, guess.IsEmpty && current is null ? null : guess);
            }
        }
        var parts = new List<(int Object, int Volume)>();
        for (var o = first; o < objects.GetArrayLength(); o++)
        {
            var volumes = objects[o].GetProperty("volumes");
            for (var v = 0; v < volumes.GetArrayLength(); v++) if (VolumeTypeOf(volumes[v]) == (int)VolumeType.Part) parts.Add((o, v));
        }
        if (parts.Count > AppendedPaintParts) return await ReadImportedPaintAsync(current, ct);
        var exported = PaintMap.Empty;
        foreach (var (o, v) in parts)
        {
            var part = await ExportPaintAsync(o, v, ct);
            if (part.ErrorCode == ErrorCode.Unsupported) return new(ErrorCode.Success, current);
            // A part the engine will not export alone (a decal's derived part): the whole model, as an import.
            if (part.ErrorCode == ErrorCode.InvalidArgument) return await ReadImportedPaintAsync(current, ct);
            if (!part.IsSuccess) return new(part.ErrorCode, null, part.Message);
            exported = exported.Union(part.Value!);
        }
        var map = (current ?? PaintMap.Empty).Merge(exported, false, parts);
        return new(ErrorCode.Success, map.IsEmpty && current is null ? null : map);
    }

    private const int AppendedPaintParts = 64;

    internal static object WithFilamentMap(object payload, int[]? map)
    {
        if (map is null) return payload;
        var node = JsonSerializer.SerializeToNode(payload, WorkerProtocol.JsonOptions)!.AsObject();
        node["filamentMap"] = JsonSerializer.SerializeToNode(map);
        return node;
    }

    /// <param name="clipboardFilaments">A paste of a model-mode copy: the copying tab's filaments.</param>
    private async Task<KernelResult> AppendModelCoreAsync(string path, CancellationToken ct, PlateMember[]? members = null, AppendFilamentTable? clipboardFilaments = null,
        bool placeCopies = false, bool nearestCell = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        try { await sceneGate.WaitAsync(ct); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        PreparedProjectInput? prepared = null;
        string? owned = null;
        string? clipboardInput = null;
        var published = false;
        try
        {
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Unsupported, ProjectAppendUnsupported);
            var target = ActiveIndex(previous);
            if (ReadPlates(previous).ElementAtOrDefault(target)?.Locked == true) return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
            // A paste also goes into an empty scene (new tab, new project): the engine holds the empty model with the session's configuration.
            // Adding a file to an empty scene imports it, except a primitive the app wrote, which is appended like a paste.
            var emptyScene = previous is { KernelInputPath: null, Geometry: null };
            if ((previous.KernelInputPath is null || previous.Geometry is null) && !(emptyScene && (members is not null || IsBuiltinInput(path))))
                return new(ErrorCode.InvalidArgument, "No model loaded.");
            // Native must hold the Document's model (and filament map) before objects are added to it.
            var tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            var resynced = await ResyncNativeModelAsync(ct);
            if (!resynced.IsSuccess) return resynced;
            tStage = EditMark(tStage, "append: resync native model");
            var request = new ProjectOpenRequest(SessionId, Guid.NewGuid(), previous.Revision, path, ProjectOpenIntent.ImportGeometry);
            string input;
            if (members is not null)
            {
                clipboardInput = await assets.CopyAsync(path, ct);
                input = clipboardInput;
            }
            else
            {
                var preparation = await opener.PrepareAsync(request, ct);
                if (!preparation.IsSuccess || preparation.Value is null) return new(preparation.ErrorCode, preparation.Message);
                prepared = preparation.Value;
                input = prepared.OwnedPath;
            }
            var colourMap = await AskAppendColourMapAsync(input, members is null ? path : null, members, clipboardFilaments,
                AppendFilamentTable.Of(previous.ConfigurationJson), ct);
            if (colourMap.Stop is { } stopped) return stopped;
            tStage = EditMark(tStage, "append: input copy + colour map");
            owned = assets.ReserveInput(AppendedSourceName);
            ct.ThrowIfCancellationRequested();
            // The caller's cancel reaches the Worker operation; only its terminal decides (native is atomic). An added file's parts remember the
            // user's file; a paste keeps its snapshot's sources.
            var appended = await worker.RequestNativeAsync("append-model", WithFilamentMap(WithSourceFile(new { path = input, ownedPath = owned, plate = target, members = members?.Select(m => new { objectIndex = m.ObjectIndex, instanceIndex = m.InstanceIndex }).ToArray(),
                placeCopies = placeCopies ? true : (bool?)null, nearestCell = nearestCell ? true : (bool?)null },
                members is null ? SourceFileFor(path) : null), colourMap.Map), Guid.NewGuid(), ct);
            if (appended.ErrorCode != ErrorCode.Success) return new(appended.ErrorCode, appended.Message);
            tStage = EditMark(tStage, "append: engine append-model (read input + write owned 3MF)");
            // Native now holds the appended model: a later cancel is ignored; only session disposal stops publication.
            var callerToken = ct;
            ct = lifetime.Token;
            string? warning = null;
            var summary = await worker.RequestAsync("scene", new { });
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } sceneData)
            {
                Volatile.Write(ref nativeModelDiverged, true);
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message ?? "Missing native scene summary.");
            }
            var report = ImportReplyField(appended, "importReport");
            var first = report is { } r && r.TryGetProperty("firstObjectIndex", out var index) && index.TryGetInt32(out var value)
                ? value : previous.Geometry?.Json.GetProperty("objects").GetArrayLength() ?? 0;
            var objects = sceneData.GetProperty("objects");
            if (first < 0 || first > objects.GetArrayLength())
            {
                Volatile.Write(ref nativeModelDiverged, true);
                return new(ErrorCode.ProtocolMismatch, "Native append reply does not match the scene.");
            }
            tStage = EditMark(tStage, "append: engine scene summary");
            using var colorSource = JsonDocument.Parse(previous.ConfigurationJson);
            var meshes = (previous.Geometry?.Meshes ?? Array.Empty<RenderMesh>()).Where(x => x.ObjectIndex >= 0 && x.ObjectIndex < first).ToList();
            // Parts with the same mesh content (scene summary mesh_key) share one MeshData, as 2.4.1 copies share their TriangleMesh
            // (ModelVolume::m_mesh is a shared_ptr, Model.hpp 1048): a pasted copy is not read back again.
            var sharedMeshes = MeshesByKey(previous.Geometry);
            for (var o = first; o < objects.GetArrayLength(); o++)
            {
                var obj = objects[o];
                var volumes = obj.GetProperty("volumes");
                for (var v = 0; v < volumes.GetArrayLength(); v++)
                {
                    var volume = volumes[v];
                    var volumeType = VolumeTypeOf(volume);
                    if (!IsDrawnVolumeType(volumeType)) continue;
                    var temp = Vela.Contracts.AppTemp.NewFilePath("vela-", ".orcamesh");
                    try
                    {
                        var meshKey = MeshKeyOf(volume);
                        if (meshKey is null || !sharedMeshes.TryGetValue(meshKey, out var geometry))
                        {
                            var copied = await worker.RequestAsync("mesh", new { objectIndex = o, volumeIndex = v, outputPath = temp });
                            if (copied.ErrorCode != ErrorCode.Success) { warning ??= ImportWarning(MeshWarning, copied.ErrorCode, copied.Message); continue; }
                            geometry = await Task.Run(() => MeshExchange.Read(temp));
                            if (meshKey is not null) sharedMeshes[meshKey] = geometry;
                        }
                        var local = Matrix(volume.GetProperty("transform"));
                        var slot = MaterialSlot(volume);
                        var color = MaterialColor(colorSource.RootElement, slot, sceneData);
                        var instanceIndex = 0;
                        foreach (var instance in obj.GetProperty("instances").EnumerateArray())
                            meshes.Add(new(geometry, Multiply(Matrix(instance.GetProperty("transform")), local), color, slot) { ObjectIndex = o, VolumeIndex = v, InstanceIndex = instanceIndex++, VolumeType = volumeType });
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException) { warning ??= ImportWarning(MeshWarning, ErrorCode.IoError, ex.Message); }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
            }
            tStage = EditMark(tStage, "append: new meshes read back");
            PaintMap? paint = previous.Paint;
            var paintCurrent = true;
            if (previous.Paint is not null || string.Equals(Path.GetExtension(path), ".3mf", StringComparison.OrdinalIgnoreCase))
            {
                // The engine compared each new object's paint with its source's (D-PERF-010 phase 6 I5); with the engine's paint known to be
                // the Document's, that is what the whole-model digest would confirm.
                var copiesConfirmed = appended.Data is { ValueKind: JsonValueKind.Object } appendedData
                    && appendedData.TryGetProperty("paintCopies", out var copiesField) && copiesField.ValueKind == JsonValueKind.True && PaintSynced(previous);
                var read = await ReadAppendedPaintAsync(previous.Paint, sceneData, first, members, ct, copiesConfirmed);
                if (read.IsSuccess) paint = read.Value; else { paintCurrent = false; warning ??= ImportWarning(PaintWarning, read.ErrorCode, read.Message); }
            }
            tStage = EditMark(tStage, "append: paint read back");
            var effective = await ReadEffectivePaintAsync(ct);
            tStage = EditMark(tStage, "append: effective paint");
            string sha256;
            sha256 = await OwnedSha256Async(appended, owned, ct);
            tStage = EditMark(tStage, "append: SHA-256 of owned 3MF (" + (new FileInfo(owned).Length >> 20) + " MB)");
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, request.RequestId, previous.Revision, sha256);
            var lateCancel = false;
            if (!Document.TryPublish(previous.Revision, () =>
            {
                ct.ThrowIfCancellationRequested();
                Document.AppendModel(owned, new(sceneData.Clone(), meshes.AsReadOnly()), identity, paint, effective);
                nativePaint = paint; nativePaintCurrent = paintCurrent;
                published = true;
                nativeKernelInputPath = owned;
                Volatile.Write(ref nativeModelDiverged, false);
                lateCancel = callerToken.IsCancellationRequested;
                PublishImportReport(request, report, ImportReplyField(appended, "sceneValidation"), lateCancel);
            })) { Volatile.Write(ref nativeModelDiverged, true); return new(ErrorCode.Cancelled, "Scene changed while adding the model."); }
            EditMark(tStage, "append: publish");
            var late = lateCancel ? "Cancellation arrived after the model was added; it was kept." : null;
            return new(ErrorCode.Success, warning is null ? late : late is null ? warning : late + " " + warning);
        }
        catch (ProjectInputException ex) { return new(ex.ErrorCode, ex.Message); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        { return new(ErrorCode.ImportFailed, ex.Message); }
        finally
        {
            try
            {
                // The appended file's copy is never a source: the owned 3MF holds the whole scene.
                prepared?.Dispose();
                if (clipboardInput is not null) assets.ReleaseLease(clipboardInput);
                if (owned is not null && !published)
                {
                    // Native may already hold the appended model: resync from the Document before the next operation.
                    if (File.Exists(owned)) Volatile.Write(ref nativeModelDiverged, true);
                    try { assets.Release(owned); } catch (IOException) { }
                }
            }
            finally { sceneGate.Release(); }
        }
    }
}
