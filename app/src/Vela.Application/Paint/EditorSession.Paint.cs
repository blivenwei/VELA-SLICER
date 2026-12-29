using System.Numerics;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public enum PaintTool { Brush, SmartFill, BucketFill, HeightRange, Triangle }

/// <summary>One native paint request on a model part. Points: original triangle + part-local hit. State 0 erases. Brush: Radius
/// (world mm) and part-local Camera; fills: one point and Angle (degrees; bucket fill -1 = connected same colour). Clip: the
/// section plane in world coordinates (n.p - w > 0 is clipped). Overhang: brush / smart fill only past that overhang angle. Drawn: the
/// meshes where they were drawn at the press (<see cref="EditorSession.PaintMeshes"/>), null: as they are drawn now.</summary>
public sealed record PaintStrokeRequest(PaintTool Tool, int ObjectIndex, int VolumeIndex, int InstanceIndex, int State,
    IReadOnlyList<(int Facet, Vector3 Hit)> Points, float Radius = 2f, Vector3 Camera = default, float Angle = 30f, bool Sphere = false, PaintTarget Target = PaintTarget.Color,
    float Height = 0.2f, float? HeightBottom = null, Vector4? Clip = null, float Overhang = 0f, IReadOnlyList<RenderMesh>? Drawn = null);

/// <summary>The project's paint after a stroke, not committed yet; <paramref name="Step"/> is the engine's number of it, null when it keeps none.</summary>
internal sealed record PaintStep(PaintMap Paint, string? Step);

/// <summary>Gap fill: the overlays of the target after merging the fragments, and whether any changed.</summary>
public sealed record GapFillResult(IReadOnlyList<PaintOverlay> Overlays, bool Changed);

// MMU face painting. The Document's PaintMap is the single source in model mode; native receives it by whole-model replacement
// ("paint-import") after every re-import: the slice request, resync and Worker recovery. A stroke edits native first; its end
// exports the part and publishes one undoable Document step.
public sealed partial class EditorSession
{
    internal const string ProjectPaintUnsupported = "Painting is not available for complete 3MF projects.";
    internal const string PaintBusyMessage = "Painting is unavailable while slicing.";
    // Paint the live native model holds (guarded by sceneGate); not current during an uncommitted stroke.
    private PaintMap? nativePaint;
    private bool nativePaintCurrent = true;
    private long strokeRevision = -1;
    private PaintMap? strokePaint; // the Document's paint plus the deltas of the running strokes
    // Complete project: the engine's number of strokePaint, "" for the paint of its authority; null when it keeps none (whole paint files).
    private string? strokeStep;
    private PaintMap? takenPaint;  // strokePaint at the last step taken
    private SceneSnapshot? strokeScene; // the Document the strokes started from, or that has their last committed step

    /// <summary>The strokes still fit the Document: unchanged, or only by an edit that left the paint and the meshes as they were (a parameter, a
    /// move), which the project's strokes then follow.</summary>
    private bool StrokesFollow(SceneSnapshot now)
    {
        if (now.Revision == strokeRevision) return true;
        if (strokeScene is not { Geometry: { } old } was || now is not { ProjectAuthority: not null, Geometry: { } geometry } || !ReferenceEquals(now.Paint, was.Paint)
            || geometry.Meshes.Count != old.Meshes.Count) return false;
        for (var m = 0; m < old.Meshes.Count; m++)
            if (!ReferenceEquals(geometry.Meshes[m].Mesh, old.Meshes[m].Mesh) || geometry.Meshes[m].ObjectIndex != old.Meshes[m].ObjectIndex
                || geometry.Meshes[m].VolumeIndex != old.Meshes[m].VolumeIndex) return false;
        NoteStrokeScene(now);
        return true;
    }
    private void NoteStrokeScene(SceneSnapshot scene) { strokeRevision = scene.Revision; strokeScene = scene; }

    private bool PaintSynced(SceneSnapshot snapshot) => nativePaintCurrent && ReferenceEquals(nativePaint, snapshot.Paint);

    /// <summary>Restores native paint from the Document, using shared history deltas when safe (null clears).
    /// Callers hold sceneGate.</summary>
    private async Task<KernelResult> ReplayPaintAsync(PaintMap? paint, CancellationToken ct)
    {
        // Only a known committed native state can be patched. An abandoned stroke, re-import or uncertain reply must replace all
        // annotations.
        if (nativePaintCurrent && nativePaint is { } previous && paint is not null
            && paint.ReplayChanges(previous) is { } changes)
        {
            nativePaintCurrent = false;
            foreach (var (before, after) in changes)
            {
                var path = PaintTempPath(".json");
                try
                {
                    await using (var file = File.Create(path)) PaintMap.WriteReplayDelta(file, before, after);
                    var imported = await worker.RequestAsync("paint-import", new { path }, ct);
                    // Deployed bridges accept only whole-model orca-paint/1. A full replacement also repairs any earlier parts of this replay.
                    if (imported.ErrorCode is ErrorCode.InvalidArgument or ErrorCode.Unsupported)
                        return await ReplayWholePaintAsync(paint, ct);
                    if (imported.ErrorCode != ErrorCode.Success) return new(imported.ErrorCode, "Paint replay failed: " + imported.Message);
                }
                finally { TryDelete(path); }
            }
            nativePaint = paint; nativePaintCurrent = true;
            return new(ErrorCode.Success);
        }
        return await ReplayWholePaintAsync(paint, ct);
    }

    private async Task<KernelResult> ReplayWholePaintAsync(PaintMap? paint, CancellationToken ct)
    {
        var path = PaintTempPath(".json");
        try
        {
            await using (var file = File.Create(path)) (paint ?? PaintMap.Empty).Write(file);
            var imported = await worker.RequestAsync("paint-import", new { path }, ct);
            if (imported.ErrorCode != ErrorCode.Success) { nativePaintCurrent = false; return new(imported.ErrorCode, "Paint replay failed: " + imported.Message); }
            nativePaint = paint; nativePaintCurrent = true;
            return new(ErrorCode.Success);
        }
        finally { TryDelete(path); }
    }

    /// <summary>Native export of the whole model (both indices -1) or one part. Callers hold sceneGate.</summary>
    private async Task<KernelResult<PaintMap>> ExportPaintAsync(int objectIndex, int volumeIndex, CancellationToken ct)
    {
        var path = PaintTempPath(".json");
        try
        {
            var exported = await worker.RequestAsync("paint-export", new { objectIndex, volumeIndex, outputPath = path }, ct);
            if (exported.ErrorCode != ErrorCode.Success) return new(exported.ErrorCode, null, exported.Message);
            return new(ErrorCode.Success, PaintMap.Read(await File.ReadAllBytesAsync(path, ct)));
        }
        finally { TryDelete(path); }
    }

    /// <summary>Paint a model file brought along (3MF paint_color), merged into <paramref name="current"/>; null when
    /// neither holds any. Callers hold sceneGate and have just imported or appended.</summary>
    private async Task<KernelResult<PaintMap?>> ReadImportedPaintAsync(PaintMap? current, CancellationToken ct)
    {
        var exported = await ExportPaintAsync(-1, -1, ct);
        if (exported.ErrorCode == ErrorCode.Unsupported) return new(ErrorCode.Success, current);
        if (!exported.IsSuccess) return new(exported.ErrorCode, null, exported.Message);
        var map = (current ?? PaintMap.Empty).Merge(exported.Value!, true, []);
        return new(ErrorCode.Success, map.IsEmpty && current is null ? null : map);
    }

    /// <summary>One request of a stroke: paints native, applies the returned delta to the stroke's copy of the Document
    /// paint and returns the part's new overlay (decoded locally). <paramref name="begin"/> on the first request of a
    /// stroke resyncs native with the Document; later requests require an unchanged Document (the commit of an earlier step of the
    /// same strokes excepted).</summary>
    public Task<KernelResult<PaintOverlay>> PaintAsync(PaintStrokeRequest request, bool begin, CancellationToken ct = default) =>
        PaintOperation<PaintOverlay>(async (snapshot, token) =>
        {
            if (IsPlateObjectLocked(snapshot, request.ObjectIndex)) return new(ErrorCode.InvalidArgument, null, PlateObjectsLocked);
            var mesh = snapshot.Geometry?.Meshes.FirstOrDefault(m => m.ObjectIndex == request.ObjectIndex && m.VolumeIndex == request.VolumeIndex)?.Mesh;
            if (mesh is null) return new(ErrorCode.InvalidArgument, null, "No such model part in the scene.");
            IReadOnlyList<PaintStrokeRequest> requests = [request];
            var drawn = request.Drawn ?? PaintMeshes?.Invoke();
            if (request.Tool == PaintTool.HeightRange)
            {
                if (request.Target != PaintTarget.Color || request.Points is not { Count: > 0 and <= 4096 }
                    || !float.IsFinite(request.Height) || request.Height < 0.01f || request.Height > 1000
                    || request.HeightBottom is { } bottom && !float.IsFinite(bottom))
                    return new(ErrorCode.InvalidArgument, null, "Invalid height range painting request.");
                try { requests = HeightRangeRequests(snapshot, request, drawn); }
                catch (ArgumentException ex) { return new(ErrorCode.InvalidArgument, null, ex.Message); }
            }
            if (begin)
            {
                var resynced = await ResyncNativeModelAsync(token);
                if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
                NoteStrokeScene(snapshot); strokePaint = takenPaint = snapshot.Paint ?? PaintMap.Empty;
                strokeStep = snapshot.ProjectAuthority is null ? null : "";
            }
            else if (strokePaint is null || !StrokesFollow(snapshot)) return new(ErrorCode.Cancelled, null, "Scene changed during the stroke.");
            var next = strokePaint!;
            requests = requests.Select(r => r.Clip is { } world ? r with { Clip = LocalClip(snapshot, r, world, drawn) } : r).ToArray();
            foreach (var part in requests)
            {
                var applied = await StrokeAsync(StrokeJson(part), next, token);
                if (!applied.IsSuccess)
                {
                    strokePaint = null;   // steps taken before it can still be committed
                    return new(applied.ErrorCode, null, applied.Message);
                }
                next = applied.Value!;
            }
            strokePaint = next;
            PaintOverlay Shown(int volume) => next.Get(request.ObjectIndex, volume, request.Target) is { } painted
                && snapshot.Geometry!.Meshes.FirstOrDefault(m => m.ObjectIndex == request.ObjectIndex && m.VolumeIndex == volume)?.Mesh is { } part
                ? PaintGeometry.Build(painted, part) : new PaintOverlay(request.ObjectIndex, volume, []);
            return new(ErrorCode.Success, Shown(request.VolumeIndex) with { Others = [.. requests.Skip(1).Select(r => Shown(r.VolumeIndex))] });
        }, ct);

    /// <summary>Ends a stroke: its paint becomes one undoable Document step (nothing when it changed nothing).</summary>
    public Task<KernelResult> CommitPaintAsync(CancellationToken ct = default) =>
        Document.Snapshot().ProjectAuthority is null ? CommitModelPaintAsync(ct) : CommitProjectPaintStrokeAsync(ct);

    /// <summary>Complete project: what was painted since the last step, to be committed later as one undo step while painting goes on from it;
    /// null when nothing changed.</summary>
    internal PaintStep? TakePaintStep()
    {
        if (strokePaint is not { } paint || ReferenceEquals(paint, takenPaint)) return null;
        takenPaint = paint;
        return new(paint, strokeStep is { Length: > 0 } step ? step : null);
    }

    /// <summary>Commits the oldest step taken and not committed yet.</summary>
    internal async Task<KernelResult> CommitPaintStepAsync(PaintStep step, CancellationToken ct = default)
    {
        while (true)
        {
            var start = Document.Revision;
            var result = await CommitProjectAnnotationsAsync(StrokesFollow, step.Paint, ct, step.Step, () => NoteStrokeScene(Document.Snapshot()));
            // An edit that got the scene first: once more on what it left.
            if (result.ErrorCode != ErrorCode.Cancelled || ct.IsCancellationRequested || Document.Snapshot() is var now && (now.Revision == start || !StrokesFollow(now))) return result;
        }
    }

    /// <summary>Completes when the strokes of a <see cref="PaintStrokeQueue"/> are in the Document.</summary>
    internal Task StrokesSettled { get; set; } = Task.CompletedTask;

    /// <summary>No stroke and no step is left.</summary>
    internal void EndPaintSteps() { strokeRevision = -1; strokePaint = takenPaint = null; strokeStep = null; strokeScene = null; }

    private Task<KernelResult> CommitModelPaintAsync(CancellationToken ct) =>
        Untyped(PaintOperation<bool>(async (snapshot, token) =>
        {
            var (revision, paint) = (strokeRevision, strokePaint); strokeRevision = -1; strokePaint = null;
            if (revision != snapshot.Revision || paint is null)
            { nativePaintCurrent = false; return new KernelResult<bool>(ErrorCode.Cancelled, false, "Scene changed during the stroke."); }
            return await PublishModelPaintAsync(snapshot, paint, token);
        }, ct));

    /// <summary>Removes all paint of an object (every model part; null = every object) as one undoable step.</summary>
    public Task<KernelResult> ClearPaintAsync(int? objectIndex, CancellationToken ct = default, PaintTarget target = PaintTarget.Color) =>
        Document.Snapshot().ProjectAuthority is null ? ClearModelPaintAsync(objectIndex, ct, target) : ClearProjectPaintAsync(objectIndex, target, ct);

    private Task<KernelResult> ClearModelPaintAsync(int? objectIndex, CancellationToken ct, PaintTarget target) =>
        Untyped(PaintOperation<bool>(async (snapshot, token) =>
        {
            var parts = snapshot.Paint?.Volumes.Where(x => x.Target == target && (objectIndex is null || x.ObjectIndex == objectIndex)).Select(x => (x.ObjectIndex, x.VolumeIndex)).ToArray() ?? [];
            if (objectIndex is { } selectedObject && IsPlateObjectLocked(snapshot, selectedObject)
                || parts.Any(p => IsPlateObjectLocked(snapshot, p.ObjectIndex)))
                return new(ErrorCode.InvalidArgument, false, PlateObjectsLocked);
            if (parts.Length == 0) return new(ErrorCode.Success, true);
            var resynced = await ResyncNativeModelAsync(token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, false, resynced.Message);
            var paint = snapshot.Paint!;
            foreach (var (o, v) in parts)
            {
                var cleared = await StrokeAsync(new Dictionary<string, object> { ["tool"] = "clear", ["object"] = o, ["volume"] = v, ["target"] = PaintMap.TargetName(target) }, paint, token);
                if (!cleared.IsSuccess) return new(cleared.ErrorCode, false, cleared.Message);
                paint = cleared.Value!;
            }
            return await PublishModelPaintAsync(snapshot, paint, token);
        }, ct));

    /// <summary>Gap fill: patches smaller than <paramref name="area"/> mm² on the object's parts painted on <paramref name="target"/> are
    /// merged into a neighbour. <paramref name="apply"/> false only previews (native is left dirty and resyncs at the next operation).
    /// The overlays of the result are those of every object.</summary>
    public Task<KernelResult<GapFillResult>> GapFillAsync(int objectIndex, PaintTarget target, float area, bool apply, CancellationToken ct = default) =>
        PaintOperation<GapFillResult>(async (snapshot, token) =>
        {
            if (snapshot.ProjectAuthority is not null) return new(ErrorCode.Unsupported, null, ProjectPaintUnsupported);
            if (!float.IsFinite(area) || area < 0 || area > 5) return new(ErrorCode.InvalidArgument, null, "Gap area outside 0..5.");
            if (IsPlateObjectLocked(snapshot, objectIndex)) return new(ErrorCode.InvalidArgument, null, PlateObjectsLocked);
            var parts = snapshot.Paint?.Volumes.Where(x => x.Target == target && x.ObjectIndex == objectIndex).Select(x => (x.ObjectIndex, x.VolumeIndex)).ToArray() ?? [];
            if (parts.Length == 0 || area <= 0) return new(ErrorCode.Success, new GapFillResult(BuildPaintOverlays(snapshot, target), false));
            var resynced = await ResyncNativeModelAsync(token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
            var paint = snapshot.Paint!;
            foreach (var (o, v) in parts)
            {
                var filled = await StrokeAsync(new Dictionary<string, object> { ["tool"] = "gap_fill", ["object"] = o, ["volume"] = v, ["area"] = area,
                    ["target"] = PaintMap.TargetName(target) }, paint, token);
                if (!filled.IsSuccess) return new(filled.ErrorCode, null, filled.Message);
                paint = filled.Value!;
            }
            var changed = !ReferenceEquals(paint, snapshot.Paint);
            if (apply && changed)
            {
                var published = await PublishModelPaintAsync(snapshot, paint, token);
                if (!published.IsSuccess) return new(published.ErrorCode, null, published.Message);
            }
            return new(ErrorCode.Success, new GapFillResult(OverlaysOf(snapshot, paint, target), changed));
        }, ct);

    /// <summary>Overlays of the Document's paint, decoded locally from its paint strings (no native round trip, so undo
    /// and redo show at once; native follows at its next operation).</summary>
    public IReadOnlyList<PaintOverlay> PaintOverlays(PaintTarget target = PaintTarget.Color) => BuildPaintOverlays(Document.Snapshot(), target);
    /// <summary>What the overlays of <paramref name="target"/> are decoded from: the paint map shown and, per painted part, the
    /// MeshData. Overlays are part-local, so equal inputs (same references) give equal overlays.</summary>
    internal PaintOverlayInputs PaintOverlayKey(PaintTarget target = PaintTarget.Color)
    {
        var snapshot = Document.Snapshot();
        var shown = target == PaintTarget.Color && snapshot.EffectivePaint is { } effective ? effective : snapshot.Paint;
        if (shown is not { IsEmpty: false } paint || snapshot.Geometry is null) return new(null, target, []);
        var meshes = paint.Volumes.Where(v => v.Target == target)
            .Select(volume => (object?)snapshot.Geometry.Meshes.FirstOrDefault(m => m.ObjectIndex == volume.ObjectIndex && m.VolumeIndex == volume.VolumeIndex)?.Mesh).ToArray();
        return new(paint, target, meshes);
    }

    private IReadOnlyList<PaintOverlay> BuildPaintOverlays(SceneSnapshot snapshot, PaintTarget target)
    {
        // Decal colours live only in the display-only effective paint: it replaces the multi-colour channel outside a stroke; support,
        // seam and fuzzy skin and the stroke overlay keep the base paint.
        var shown = target == PaintTarget.Color && snapshot.EffectivePaint is { } effective ? effective : snapshot.Paint;
        return OverlaysOf(snapshot, shown, target);
    }

    private static IReadOnlyList<PaintOverlay> OverlaysOf(SceneSnapshot snapshot, PaintMap? shown, PaintTarget target)
    {
        if (shown is not { IsEmpty: false } paint || snapshot.Geometry is null) return [];
        var overlays = new List<PaintOverlay>();
        foreach (var volume in paint.Volumes.Where(v => v.Target == target))
            if (snapshot.Geometry.Meshes.FirstOrDefault(m => m.ObjectIndex == volume.ObjectIndex && m.VolumeIndex == volume.VolumeIndex)?.Mesh is { } mesh
                && mesh.Indices.Count / 3 == volume.TriangleCount)
                overlays.Add(PaintGeometry.Build(volume, mesh));
        return overlays;
    }

    internal Task<KernelResult<PaintOverlay>> NativePaintOverlayAsync(int objectIndex, int volumeIndex, CancellationToken ct = default) =>
        PaintOperation<PaintOverlay>(async (snapshot, token) =>
        {
            var resynced = await ResyncNativeModelAsync(token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
            var path = PaintTempPath(".opnt");
            try
            {
                var rendered = await worker.RequestAsync("paint-render", new { objectIndex, volumeIndex, outputPath = path }, token);
                if (rendered.ErrorCode != ErrorCode.Success) return new(rendered.ErrorCode, null, rendered.Message);
                return new(ErrorCode.Success, PaintOverlayFile.Read(path, objectIndex, volumeIndex));
            }
            finally { TryDelete(path); }
        }, ct);

    // Native stroke with a delta file; native paint then differs from the Document until the stroke is published.
    private async Task<KernelResult<PaintMap>> StrokeAsync(Dictionary<string, object> stroke, PaintMap paint, CancellationToken ct)
    {
        var delta = PaintTempPath(".json");
        try
        {
            stroke["delta"] = delta;
            nativePaintCurrent = false;
            var snapshot = Document.Snapshot();
            var painted = snapshot.ProjectAuthority is { } authority
                ? await PreviewProjectPaintAsync(snapshot, authority, paint, stroke, ct)
                : await worker.RequestAsync("paint-stroke", new { stroke }, ct);
            if (painted.ErrorCode != ErrorCode.Success) return new(painted.ErrorCode, null, painted.Message);
            return new(ErrorCode.Success, paint.ApplyDelta(await File.ReadAllBytesAsync(delta, ct)));
        }
        finally { TryDelete(delta); }
    }

    public long PaintHistoryBytes => Document.PaintHistoryBytes();

    // A stroke / clear in model mode: when decal colours are shown the whole model's effective paint is exported again (native
    // refreshed the derivation on the stroke) and published with the base paint; never per part.
    private async Task<KernelResult<bool>> PublishModelPaintAsync(SceneSnapshot snapshot, PaintMap next, CancellationToken ct)
    {
        if (ReferenceEquals(next, snapshot.Paint) || (next.IsEmpty && snapshot.Paint is null) || snapshot.EffectivePaint is null) return Publish(snapshot, next);
        return Publish(snapshot, next, await ExportEffectivePaintAsync(ct));
    }

    private KernelResult<bool> Publish(SceneSnapshot snapshot, PaintMap next, PaintMap? effective = null)
    {
        if (ReferenceEquals(next, snapshot.Paint) || (next.IsEmpty && snapshot.Paint is null))
        { nativePaint = snapshot.Paint; nativePaintCurrent = true; return new(ErrorCode.Success, true); }
        if (!Document.TryPublish(snapshot.Revision, () => Document.SetPaint(next, effective)))
            return new(ErrorCode.Cancelled, false, "Scene changed while painting.");
        nativePaint = next; nativePaintCurrent = true;
        return new(ErrorCode.Success, true);
    }

    // Scene-gated paint operation; requests that change native paint refuse while slicing.
    private async Task<KernelResult<T>> PaintOperation<T>(Func<SceneSnapshot, CancellationToken, Task<KernelResult<T>>> body, CancellationToken ct, bool readOnly = false)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, default);
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, default);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            var snapshot = Document.Snapshot();
            if (snapshot.KernelInputPath is null)
                return readOnly ? new(ErrorCode.Success, default) : new(snapshot.ProjectAuthority is null ? ErrorCode.InvalidArgument : ErrorCode.Unsupported,
                    default, snapshot.ProjectAuthority is null ? "No model loaded." : ProjectPaintUnsupported);
            if (IsSlicing && !readOnly) return new(ErrorCode.Busy, default, PaintBusyMessage);
            return await body(snapshot, linked.Token);
        }
        catch (OperationCanceledException) { nativePaintCurrent = false; return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, default); }
        catch (ObjectDisposedException) { return new(ErrorCode.WorkerExited, default); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { nativePaintCurrent = false; return new(ErrorCode.IoError, default, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
        { nativePaintCurrent = false; return new(ErrorCode.ProtocolMismatch, default, ex.Message); }
        finally
        {
            if (entered) sceneGate.Release();
            lock (disposeGate) ownedOperations.Remove(operation);
            operation.TrySetResult();
        }
    }

    private static async Task<KernelResult> Untyped(Task<KernelResult<bool>> task) { var r = await task; return new(r.ErrorCode, r.Message); }

    internal static Dictionary<string, object> StrokeJson(PaintStrokeRequest r)
    {
        static float[] V(Vector3 v) => [v.X, v.Y, v.Z];
        var points = r.Points.Select(p => new { facet = p.Facet, hit = V(p.Hit) }).ToArray();
        var stroke = r.Tool switch
        {
            PaintTool.Brush => new Dictionary<string, object> { ["tool"] = "brush", ["object"] = r.ObjectIndex, ["volume"] = r.VolumeIndex, ["instance"] = r.InstanceIndex,
                ["state"] = r.State, ["radius"] = r.Radius, ["camera"] = V(r.Camera), ["cursor"] = r.Sphere ? "sphere" : "circle", ["points"] = points },
            PaintTool.HeightRange => new Dictionary<string, object> { ["tool"] = "height_range", ["object"] = r.ObjectIndex, ["volume"] = r.VolumeIndex, ["instance"] = r.InstanceIndex,
                ["state"] = r.State, ["z"] = r.HeightBottom!.Value, ["height"] = r.Height, ["points"] = points },
            PaintTool.Triangle => new Dictionary<string, object> { ["tool"] = "triangle", ["object"] = r.ObjectIndex, ["volume"] = r.VolumeIndex, ["instance"] = r.InstanceIndex,
                ["state"] = r.State, ["points"] = points },
            _ => new Dictionary<string, object> { ["tool"] = r.Tool == PaintTool.SmartFill ? "smart_fill" : "bucket_fill", ["object"] = r.ObjectIndex,
                ["volume"] = r.VolumeIndex, ["instance"] = r.InstanceIndex, ["state"] = r.State, ["angle"] = r.Angle, ["points"] = points },
        };
        stroke["target"] = PaintMap.TargetName(r.Target);
        if (r.Clip is { } clip) stroke["clip"] = new[] { clip.X, clip.Y, clip.Z, clip.W };
        if (r.Overhang > 0 && r.Tool is PaintTool.Brush or PaintTool.SmartFill) stroke["overhang"] = r.Overhang;
        return stroke;
    }

    /// <summary>The meshes as drawn where a stroke's world quantities (the section plane, the height band) are measured; the assembly
    /// view paints its parts in their assembly positions. Null: the scene's print positions.</summary>
    public Func<IReadOnlyList<RenderMesh>?>? PaintMeshes { get; set; }

    private static Vector4 LocalClip(SceneSnapshot snapshot, PaintStrokeRequest request, Vector4 world, IReadOnlyList<RenderMesh>? drawn = null) =>
        LocalClip((drawn ?? snapshot.Geometry?.Meshes)?.FirstOrDefault(m => m.ObjectIndex == request.ObjectIndex && m.VolumeIndex == request.VolumeIndex
            && m.InstanceIndex == request.InstanceIndex) ?? throw new InvalidOperationException("No such model part in the scene."), world);

    internal static Vector4 LocalClip(RenderMesh mesh, Vector4 world)
    {
        var t = mesh.Transform;
        var n = new Vector3(world.X, world.Y, world.Z);
        var local = new Vector3(t[0] * n.X + t[4] * n.Y + t[8] * n.Z, t[1] * n.X + t[5] * n.Y + t[9] * n.Z, t[2] * n.X + t[6] * n.Y + t[10] * n.Z);
        return new Vector4(local, world.W - (n.X * t[3] + n.Y * t[7] + n.Z * t[11]));
    }

    private static string PaintTempPath(string extension) => Vela.Contracts.AppTemp.NewFilePath("vela-paint-", extension);
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}

public sealed partial class EditorSession
{
    internal const string PaintWarning = "Imported, but the model's painting could not be read: ";

    // After a native import: paint of a 3MF input (other formats carry none). A failure keeps the import with a warning.
    private async Task<(PaintMap? Paint, string? Warning)> ReadImportedPaintForInputAsync(string inputPath, CancellationToken ct)
    {
        if (!string.Equals(Path.GetExtension(inputPath), ".3mf", StringComparison.OrdinalIgnoreCase)) return (null, null);
        try
        {
            var read = await ReadImportedPaintAsync(null, ct);
            return read.IsSuccess ? (read.Value, null) : (null, ImportWarning(PaintWarning, read.ErrorCode, read.Message));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { return (null, ImportWarning(PaintWarning, ErrorCode.ProtocolMismatch, ex.Message)); }
    }
}
