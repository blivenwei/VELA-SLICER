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

    internal static object WithFilamentMap(object payload, int[]? map)
    {
        if (map is null) return payload;
        var node = JsonSerializer.SerializeToNode(payload, WorkerProtocol.JsonOptions)!.AsObject();
        node["filamentMap"] = JsonSerializer.SerializeToNode(map);
        return node;
    }

    /// <param name="clipboardFilaments">A paste of a model-mode copy: the copying tab's filaments.</param>
    private async Task<KernelResult> AppendModelCoreAsync(string path, CancellationToken ct, PlateMember[]? members = null, AppendFilamentTable? clipboardFilaments = null)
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
            var resynced = await ResyncNativeModelAsync(ct);
            if (!resynced.IsSuccess) return resynced;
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
            owned = assets.ReserveInput(AppendedSourceName);
            ct.ThrowIfCancellationRequested();
            // The caller's cancel reaches the Worker operation; only its terminal decides (native is atomic). An added file's parts remember the
            // user's file; a paste keeps its snapshot's sources.
            var appended = await worker.RequestNativeAsync("append-model", WithFilamentMap(WithSourceFile(new { path = input, ownedPath = owned, plate = target, members = members?.Select(m => new { objectIndex = m.ObjectIndex, instanceIndex = m.InstanceIndex }).ToArray() },
                members is null ? SourceFileFor(path) : null), colourMap.Map), Guid.NewGuid(), ct);
            if (appended.ErrorCode != ErrorCode.Success) return new(appended.ErrorCode, appended.Message);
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
            using var colorSource = JsonDocument.Parse(previous.ConfigurationJson);
            var meshes = (previous.Geometry?.Meshes ?? Array.Empty<RenderMesh>()).Where(x => x.ObjectIndex >= 0 && x.ObjectIndex < first).ToList();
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
                        var copied = await worker.RequestAsync("mesh", new { objectIndex = o, volumeIndex = v, outputPath = temp });
                        if (copied.ErrorCode != ErrorCode.Success) { warning ??= ImportWarning(MeshWarning, copied.ErrorCode, copied.Message); continue; }
                        var geometry = await Task.Run(() => MeshExchange.Read(temp));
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
            PaintMap? paint = previous.Paint;
            var paintCurrent = true;
            if (previous.Paint is not null || string.Equals(Path.GetExtension(path), ".3mf", StringComparison.OrdinalIgnoreCase))
            {
                var read = await ReadImportedPaintAsync(previous.Paint, ct);
                if (read.IsSuccess) paint = read.Value; else { paintCurrent = false; warning ??= ImportWarning(PaintWarning, read.ErrorCode, read.Message); }
            }
            var effective = await ReadEffectivePaintAsync(ct);
            string sha256;
            await using (var stream = new FileStream(owned, FileMode.Open, FileAccess.Read, FileShare.Read))
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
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
