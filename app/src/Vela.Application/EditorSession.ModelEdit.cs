using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Model editing in the Prepare view: a move / rotate / scale reaches the engine as "set-instance-transforms"; native applies the
// transforms, drops instances onto the bed and writes a geometry-only 3MF into the owned assets, which becomes the Document's single
// source (one undo step). Meshes keep their data and colours. The prime tower placeholders, one per plate, come from "wipe-tower-estimate"
// ("project-wipe-tower-estimate" for a complete project); dragging one writes that plate's wipe_tower_x / wipe_tower_y item as one
// parameter edit (D-TWC-010). Moving objects of complete projects is Unsupported here.
public sealed partial class EditorSession
{
    public const string ProjectEditUnsupported = "Moving objects is not available for complete 3MF projects.";
    internal const string EditedSourceName = "edited.3mf";

    public Task<KernelResult> SetTransformsAsync(IReadOnlyList<TransformEdit> edits, TransformDrop drop, CancellationToken ct = default) =>
        SetTransformsCoreAsync(edits, drop, ct, null);

    /// <summary>Commits transforms derived from a captured scene only if that revision still owns the scene gate.</summary>
    public Task<KernelResult> SetTransformsAsync(IReadOnlyList<TransformEdit> edits, TransformDrop drop, CancellationToken ct, long expectedRevision) =>
        SetTransformsCoreAsync(edits, drop, ct, expectedRevision);

    private async Task<KernelResult> SetTransformsCoreAsync(IReadOnlyList<TransformEdit> edits, TransformDrop drop, CancellationToken ct, long? expectedRevision,
        TransformFlushBinding? flush = null, bool assemble = false)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        if (edits.Count == 0 || !Enum.IsDefined(drop) || edits.Any(x => x is null || x.Transform is not { Count: 16 } || x.Transform.Any(v => !double.IsFinite(v))))
            return new(ErrorCode.InvalidArgument, "A transform edit needs 16 finite numbers.");
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        var sent = false;
        string? owned = null;
        var published = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy);
            var previous = Document.Snapshot();
            if (expectedRevision is { } expected && previous.Revision != expected)
                return new(ErrorCode.Cancelled, "The scene changed. Select the face again.");
            // A synchronisation binds to the confirmed scene it was sent from.
            if (flush is not null && !ReferenceEquals(previous.Geometry, flush.Base)) return new(ErrorCode.Cancelled, "Scene changed while moving objects.");
            if (!assemble && edits.Any(e => IsPlateObjectLocked(previous, e.ObjectIndex, e.VolumeIndex >= 0 ? -1 : e.InstanceIndex)))
                return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Unsupported, ProjectEditUnsupported);
            if (previous.KernelInputPath is null || previous.Geometry is null
                || !previous.Geometry.Json.TryGetProperty("objects", out var existing) || existing.GetArrayLength() == 0)
                return new(ErrorCode.InvalidArgument, "No model loaded.");
            var tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return resynced;
            EditStage("resync native model", tStage); tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            owned = assets.ReserveInput(EditedSourceName);
            object Entry(TransformEdit x) => x.VolumeIndex < 0
                ? new { @object = x.ObjectIndex, instance = x.InstanceIndex, transform = x.Transform }
                : new { @object = x.ObjectIndex, volume = x.VolumeIndex, transform = x.Transform };
            sent = true;
            var request = new Dictionary<string, object>
            {
                ["instances"] = edits.Where(x => x.VolumeIndex < 0).Select(Entry).ToArray(),
                ["volumes"] = edits.Where(x => x.VolumeIndex >= 0).Select(Entry).ToArray(),
                ["drop"] = ModelEditProtocol.DropName(drop), ["ownedPath"] = owned,
            };
            if (assemble) request["assemble"] = true;
            var response = await worker.RequestAsync(ModelEditProtocol.Command, request, linked.Token);
            // Native is atomic: on an error reply the live model is unchanged and no file was written.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, response.Message); }
            EditStage("engine " + ModelEditProtocol.Command + " (apply + write owned 3MF)", tStage); tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            EditStage("engine scene summary", tStage); tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } sceneData)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, summary.Message ?? "Missing native scene summary.");
            var geometry = MoveGeometry(previous.Geometry, sceneData);
            EditStage("move geometry (app)", tStage); tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            string sha256;
            sha256 = await OwnedSha256Async(response, owned, lifetime.Token);
            EditStage("SHA-256 of owned 3MF (" + new FileInfo(owned).Length / 1048576.0 + " MB)", tStage); tStage = System.Diagnostics.Stopwatch.GetTimestamp();
            assets.CompleteOutput(owned);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha256);
            void Published()
            {
                KeepSelection(previous.Geometry, geometry);
                published = true;
                nativeKernelInputPath = owned;
                Volatile.Write(ref nativeModelDiverged, false);
            }
            // A synchronisation replaces the current state in place (no history step).
            if (flush is not null ? !Document.PublishModelTransformFlush(flush.Base, flush.Sent, owned, geometry, identity, Published, flush.Moved, flush.AssembleOnly)
                : !Document.TryPublish(previous.Revision, () => { Document.TransformModel(owned, geometry, identity); Published(); }))
                return new(ErrorCode.Cancelled, "Scene changed while moving objects.");
            EditStage("publish", tStage);
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            try
            {
                if (!published)
                {
                    // Native may hold the edited model after a reply it sent: resync from the Document before the next operation.
                    if (sent) Volatile.Write(ref nativeModelDiverged, true);
                    if (owned is not null) try { assets.Release(owned); } catch (IOException) { }
                }
            }
            finally
            {
                if (entered) sceneGate.Release();
                lock (disposeGate) ownedOperations.Remove(operation);
                operation.TrySetResult();
            }
        }
    }

    /// <summary>The prime tower placeholder of plate 0 for the current Document (its configuration laid over the engine's, for this
    /// estimate only); <paramref name="x"/> / <paramref name="y"/> clamp a proposed position (world). Hidden for an empty scene.</summary>
    public Task<KernelResult<WipeTowerEstimate>> EstimateWipeTowerAsync(double? x = null, double? y = null, CancellationToken ct = default) =>
        EstimateWipeTowerAsync(0, x, y, ct);

    /// <summary>The placeholder of plate <paramref name="plate"/> (D-TWC-010): the engine estimates it on that plate (its instances, its
    /// wipe_tower_x / wipe_tower_y item); X / Y come back in world coordinates. A complete project asks "project-wipe-tower-estimate" and
    /// stays hidden when the engine does not serve it.</summary>
    public async Task<KernelResult<WipeTowerEstimate>> EstimateWipeTowerAsync(int plate, double? x, double? y, CancellationToken ct = default)
    {
        if (x is { } px && !double.IsFinite(px) || y is { } py && !double.IsFinite(py)) return new(ErrorCode.InvalidArgument, null, "Tower position must be finite.");
        var all = await EstimateWipeTowersCoreAsync(plate, x, y, ct);
        if (!all.IsSuccess) return new(all.ErrorCode, null, all.Message);
        return new(ErrorCode.Success, all.Value!.Count > 0 ? all.Value[0] : WipeTowerEstimate.Hidden("emptyPlate"));
    }

    /// <summary>The placeholders of every plate, as official 2.4.1 draws one per plate on every scene reload (D-TWC-010); the hidden
    /// ones are left out.</summary>
    public async Task<KernelResult<IReadOnlyList<WipeTowerEstimate>>> EstimateWipeTowersAsync(CancellationToken ct = default) =>
        await EstimateWipeTowersCoreAsync(null, null, null, ct);

    // plate null: every plate, the visible ones; otherwise that plate alone, hidden or not.
    // optimalSpacing: also ask for the place beside the models (part spacing in mm; ModelEditProtocol.WipeTowerOptimalFeature).
    private async Task<KernelResult<IReadOnlyList<WipeTowerEstimate>>> EstimateWipeTowersCoreAsync(int? only, double? x, double? y, CancellationToken ct, double? optimalSpacing = null)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var snapshot = Document.Snapshot();
            IReadOnlyList<WipeTowerEstimate> Hidden(string reason) => only is null ? [] : [WipeTowerEstimate.Hidden(reason)];
            if (snapshot.Geometry is null) return new(ErrorCode.Success, Hidden("emptyPlate"));
            var plates = ReadPlates(snapshot);
            if (plates.Count == 0) plates = [new PlateView(0, 0, "", false, 0, 0, [])];
            if (only is { } wanted && (wanted < 0 || wanted >= plates.Count)) return new(ErrorCode.InvalidArgument, null, "Unknown plate.");
            var targets = only is { } one ? [plates[one]] : plates;
            var result = new List<WipeTowerEstimate>();
            if (snapshot.ProjectAuthority is { } authority)
            {
                // Only SliceCore serves it (D-TWC-010); the native engine keeps a complete project without placeholder.
                if (!SliceCoreServes(ModelEditProtocol.ProjectWipeTowerCommand)) return new(ErrorCode.Success, Hidden("project"));
                foreach (var plate in targets)
                {
                    var payload = new Dictionary<string, object?>
                    {
                        ["sessionId"] = SessionId, ["authorityId"] = authority.AuthorityId, ["expectedNativeRevision"] = authority.NativeRevision,
                        ["plateEntityId"] = plate.EntityId,
                    };
                    if (x is { } ax) payload["x"] = ax - plate.OriginX;
                    if (y is { } ay) payload["y"] = ay - plate.OriginY;
                    if (optimalSpacing is { } apart) payload["optimalSpacing"] = apart;
                    var response = await worker.RequestAsync(ModelEditProtocol.ProjectWipeTowerCommand, payload, linked.Token);
                    if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
                    var tower = ReadWipeTower(response.Data, plate);
                    if (tower.Visible || only is not null) result.Add(tower);
                }
                return new(ErrorCode.Success, result);
            }
            if (snapshot.KernelInputPath is null) return new(ErrorCode.Success, Hidden("emptyPlate"));
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
            using var config = JsonDocument.Parse(snapshot.ConfigurationJson);
            // The plate field comes with project-wipe-tower-estimate (D-TWC-010); the native Worker and older engines refuse it, so only
            // plate 0 is asked there (its tower as before).
            var plateField = SliceCoreServes(ModelEditProtocol.ProjectWipeTowerCommand);
            foreach (var plate in targets)
            {
                if (plate.Index > 0 && !plateField) { if (only is not null) result.Add(WipeTowerEstimate.Hidden("engine")); continue; }
                var payload = new Dictionary<string, object?>();
                if (x is { } ax) payload["x"] = ax - plate.OriginX;
                if (y is { } ay) payload["y"] = ay - plate.OriginY;
                // plate 0 leaves the field out (engines before D-TWC-010 refuse it).
                if (plate.Index > 0) payload["plate"] = plate.Index;
                if (config.RootElement.ValueKind == JsonValueKind.Object && config.RootElement.EnumerateObject().Any()) payload["configuration"] = config.RootElement;
                if (optimalSpacing is { } apart) payload["optimalSpacing"] = apart;
                // The real tower shows while the slice of this scene is current.
                else if (x is null && y is null && CurrentSlice is not null) payload["sliced"] = true;
                var response = await worker.RequestAsync(ModelEditProtocol.WipeTowerCommand, payload, linked.Token);
                if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
                var tower = ReadWipeTower(response.Data, plate);
                if (tower.Visible || only is not null) result.Add(tower);
            }
            return new(ErrorCode.Success, result);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally
        {
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    /// <summary>Moves the tower: the dropped position, clamped as PartPlate::estimate_wipe_tower_polygon does, becomes wipe_tower_x /
    /// wipe_tower_y of the plate (one parameter edit, one undo step). Returns the clamped position.</summary>
    public async Task<KernelResult<(double X, double Y)>> MoveWipeTowerAsync(double x, double y, CancellationToken ct = default)
    {
        var placed = await PlaceWipeTowerAsync(x, y, ct);
        return placed.IsSuccess ? new(ErrorCode.Success, (placed.Value!.X, placed.Value.Y)) : new(placed.ErrorCode, default, placed.Message);
    }

    /// <summary><see cref="MoveWipeTowerAsync"/> answering with the placeholder at the new corner (dimensions do not depend on the position),
    /// so the view shows it without asking the engine again.</summary>
    public Task<KernelResult<WipeTowerEstimate>> PlaceWipeTowerAsync(double x, double y, CancellationToken ct = default) => PlaceWipeTowerAsync(0, x, y, ct);

    /// <summary>Moves plate <paramref name="plate"/>'s tower to the world corner <paramref name="x"/>, <paramref name="y"/>: the clamped
    /// position, less the plate's origin, becomes that plate's wipe_tower_x / wipe_tower_y item (as GLCanvas3D::do_move of official 2.4.1;
    /// a shorter vector is first filled with its first item, as ConfigOptionVector::set_at).</summary>
    public async Task<KernelResult<WipeTowerEstimate>> PlaceWipeTowerAsync(int plate, double x, double y, CancellationToken ct = default)
    {
        var estimate = await EstimateWipeTowerAsync(plate, x, y, ct);
        if (!estimate.IsSuccess || estimate.Value is not { } tower) return new(estimate.ErrorCode, null, estimate.Message);
        if (!tower.Visible) return new(ErrorCode.Unsupported, null, "No prime tower on this plate.");
        double localX = Math.Round(tower.X - tower.OriginX, 3), localY = Math.Round(tower.Y - tower.OriginY, 3);
        var shown = Document.Snapshot();
        var set = await SetParametersCoreAsync(null, snapshot => TowerItems(snapshot.ConfigurationJson, [(tower.ConfigIndex, localX, localY)]), ct,
            tower: new(ReadPlates(shown) is var plates && plate >= 0 && plate < plates.Count ? [TowerKey(shown, plates[plate])] : [], Amend: false));
        return set.IsSuccess ? new(ErrorCode.Success, tower with { ConfigX = localX, ConfigY = localY }) : new(set.ErrorCode, null, set.Message);
    }

    /// <summary>wipe_tower_x / wipe_tower_y with the corners of <paramref name="moves"/> (plate coordinates, by item index); the other
    /// plates' items stay (ConfigOptionFloats per plate). <paramref name="plateCount"/>: a vector that is shorter is filled first, so a
    /// plate past its end does not follow item 0.</summary>
    internal static Dictionary<string, string> TowerItems(string configurationJson, IReadOnlyList<(int Index, double X, double Y)> moves, int plateCount = 0)
    {
        using var config = JsonDocument.Parse(configurationJson);
        string Items(string key, Func<(int Index, double X, double Y), double> value)
        {
            var serialized = config.RootElement.TryGetProperty(key, out var current) && current.ValueKind == JsonValueKind.String ? current.GetString() : null;
            foreach (var move in moves)
            {
                var text = value(move).ToString("0.###", CultureInfo.InvariantCulture);
                if (string.IsNullOrEmpty(serialized)) serialized = text;
                if (serialized.Split(',') is var items && items.Length < plateCount) serialized += string.Concat(Enumerable.Repeat("," + items[0].Trim(), plateCount - items.Length));
                serialized = WithPlateItem(serialized, move.Index, text);
            }
            return serialized ?? "";
        }
        return new() { ["wipe_tower_x"] = Items("wipe_tower_x", m => m.X), ["wipe_tower_y"] = Items("wipe_tower_y", m => m.Y) };
    }

    /// <summary>Item <paramref name="index"/> of a per-plate vector set to <paramref name="value"/>; a shorter vector is first filled with
    /// its first item (ConfigOptionVector::set_at).</summary>
    internal static string WithPlateItem(string serialized, int index, string value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        var items = serialized.Split(',').Select(i => i.Trim()).ToList();
        while (items.Count <= index) items.Add(items[0]);
        items[index] = value;
        return string.Join(',', items);
    }

    /// <summary>The engine's estimate for <paramref name="plate"/>: X / Y moved to world coordinates by the plate's origin.</summary>
    internal static WipeTowerEstimate ReadWipeTower(JsonElement? data, PlateView plate)
    {
        var tower = ReadWipeTower(data);
        if (!tower.Visible) return tower with { Plate = plate.Index, OriginX = plate.OriginX, OriginY = plate.OriginY };
        var index = data is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("plate", out var item) && item.ValueKind == JsonValueKind.Number ? item.GetInt32() : plate.Index;
        return tower with { X = tower.X + plate.OriginX, Y = tower.Y + plate.OriginY, Plate = plate.Index, ConfigIndex = index, OriginX = plate.OriginX, OriginY = plate.OriginY };
    }

    internal static WipeTowerEstimate ReadWipeTower(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("visible", out var visible)) throw new InvalidDataException("Missing wipe tower estimate.");
        if (visible.ValueKind != JsonValueKind.True) return WipeTowerEstimate.Hidden(root.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
        double D(string key) => root.GetProperty(key).GetDouble();
        float[] vertices = []; uint[] indices = [];
        if (root.TryGetProperty("brim", out var brim) && brim.ValueKind == JsonValueKind.Object && brim.TryGetProperty("vertices", out var v) && brim.TryGetProperty("indices", out var i))
        { vertices = v.EnumerateArray().Select(x => x.GetSingle()).ToArray(); indices = i.EnumerateArray().Select(x => x.GetUInt32()).ToArray(); }
        if (vertices.Length % 3 != 0 || indices.Length % 3 != 0 || indices.Any(x => x >= vertices.Length / 3)) throw new InvalidDataException("Invalid wipe tower brim.");
        float[] realVertices = []; uint[] realIndices = [];
        if (root.TryGetProperty("realMesh", out var real) && real.ValueKind == JsonValueKind.Object)
        {
            realVertices = real.GetProperty("vertices").EnumerateArray().Select(x => x.GetSingle()).ToArray();
            realIndices = real.GetProperty("indices").EnumerateArray().Select(x => x.GetUInt32()).ToArray();
            if (realVertices.Length % 3 != 0 || realIndices.Length % 3 != 0 || realIndices.Any(x => x >= realVertices.Length / 3)) throw new InvalidDataException("Invalid real wipe tower mesh.");
        }
        return new(true, null, D("x"), D("y"), D("configX"), D("configY"), D("width"), D("depth"), D("height"), D("brimWidth"), D("margin"), D("rotation"),
            root.GetProperty("filaments").EnumerateArray().Select(x => x.GetInt32()).ToArray(), D("plateWidth"), D("plateDepth"), vertices, indices)
        {
            RealVertices = realVertices, RealIndices = realIndices,
            Optimal = root.TryGetProperty("optimal", out var optimal) && optimal.ValueKind == JsonValueKind.Object
                ? new(optimal.GetProperty("x").GetDouble(), optimal.GetProperty("y").GetDouble(), optimal.GetProperty("usable").GetBoolean()) : null
        };
    }
}
