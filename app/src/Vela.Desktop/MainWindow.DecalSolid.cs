using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Contracts;
using Vela.Rendering;
namespace Vela.Desktop;

// The solid preview while editing text. The engine outline (the one the distance field shows) is triangulated, subdivided to
// 0.5 mm and dropped onto the host along the projection on a background thread (one build in flight, the newest input next);
// the heights follow the panel at once on the UI thread (no rays). While a new build is on its way the last solid follows
// the placement rigidly, as the grey stand-in does.
public sealed partial class MainWindow
{
    private const string DecalNoSolidNote = "The solid preview is not available here: previewed with the grey stand-in";

    private (DecalOutline Outline, DecalField Field, int Main, int Plate, long At)? decalSolidOutline;

    /// <summary>What the rays of a solid depend on: picker (scene), working instance, outline, field, the shown placement with
    /// the size factor in L, profile and band width.</summary>
    private sealed record DecalSolidKey(MeshPicker Picker, double[] Instance, DecalOutline Outline, DecalField Field, DecalProjectionPlacement Placement,
        string Profile, double Width, int Main, int Plate)
    {
        public bool Same(DecalSolidKey? o) => o is not null && ReferenceEquals(Picker, o.Picker) && Instance.SequenceEqual(o.Instance) && ReferenceEquals(Outline, o.Outline)
            && ReferenceEquals(Field, o.Field) && Placement == o.Placement && Profile == o.Profile && Width == o.Width && Main == o.Main && Plate == o.Plate;
    }

    private sealed record DecalSolidRequest(DecalSolidKey Key, DecalSolidInput Input, DecalInstanceFrame Frame, HashSet<int> Hosts, int Object, int Instance,
        DecalProjectionPlacement Shown, double K, DecalSolidParams Params, uint MainColour, uint PlateColour);

    private sealed class DecalSolidBuilt(DecalSolidKey key, DecalSolidSurface surface, DecalProjectionPlacement shown, double k)
    {
        public DecalSolidKey Key { get; } = key;
        public DecalSolidSurface Surface { get; } = surface;
        public DecalProjectionPlacement Shown { get; } = shown;
        public double K { get; } = k;
        public (DecalSolidParams Params, uint Main, uint Plate)? HeightsOf;
        public DecalSolidMesh? Mesh;
    }

    private DecalSolidBuilt? decalSolidBuilt;
    private (DecalSolidKey Key, CancellationTokenSource Cts)? decalSolidRunning;
    private DecalSolidRequest? decalSolidNext;
    private DecalSolidKey? decalSolidFailed;
    /// <summary>The key the panel wants now (set on every refresh that could compute one): a build finishing for another
    /// host, instance or text is not shown.</summary>
    private DecalSolidKey? decalSolidLatest;
    /// <summary>The solid on screen (null: none), what the debug comparison measures on settling.</summary>
    private (DecalSolidMesh Mesh, double[] Object, DecalProjectionPlacement Shown, double[] Bounds, int ObjectIndex, int Instance)? decalSolidShown;
    internal double DecalSolidBuildMs { get; private set; }
    /// <summary>From the outline answer (its field ready) to the solid of that outline on screen (ms; budget 50 ms).</summary>
    internal double DecalSolidLatencyMs { get; private set; } = double.NaN;
    /// <summary>The last heights recomputation on the UI thread (ms; a height change, budget 5 ms).</summary>
    internal double DecalSolidHeightsMs { get; private set; } = double.NaN;
    internal int DecalSolidVertices => decalSolidBuilt?.Surface.VertexCount ?? 0;
    internal bool DecalSolidShown => decalSolidShown is not null;
    internal Task DecalSolidIdle => decalSolidIdle.Task;
    private TaskCompletionSource decalSolidIdle = Completed();
    private static TaskCompletionSource Completed() { var t = new TaskCompletionSource(); t.SetResult(); return t; }

    private static double[] OutlineBounds(DecalOutline outline, int main, int plate)
    {
        double x0 = double.PositiveInfinity, y0 = double.PositiveInfinity, x1 = double.NegativeInfinity, y1 = double.NegativeInfinity;
        foreach (var g in new[] { main, plate })
        {
            if (g < 0 || g >= outline.Groups.Count) continue;
            foreach (var polygon in outline.Groups[g])
                foreach (var ring in new[] { polygon.Contour }.Concat(polygon.Holes))
                    for (var k = 0; k + 1 < ring.Length; k += 2)
                    { x0 = Math.Min(x0, ring[k]); x1 = Math.Max(x1, ring[k]); y0 = Math.Min(y0, ring[k + 1]); y1 = Math.Max(y1, ring[k + 1]); }
        }
        return [x0, y0, x1, y1];
    }

    /// <summary>The solid for this refresh: null when it is on screen, else why not: "pending" (the first build is on its way:
    /// no note) or "failed" (no engine outline, picker not ready, build failed: the status line says so).</summary>
    private string? ShowDecalSolid(DecalEditState state, DecalTextSource source, DecalProjectionPlacement shown, double kDrag, int o, IReadOnlyDictionary<int, double[]?> instances)
    {
        var effect = state.MainRow.Effect;
        var parameters = DecalSolidParams.From(effect, state.Params, state.PlateRow is not null);
        var main = FilamentColour(state.MainRow.Filament) ?? 0x808080u;
        var plate = state.PlateRow is { } pr ? FilamentColour(pr.Filament) ?? 0xC8C8C8u : 0xC8C8C8u;
        // the size factor since the outline was laid out (as the mask's box, DecalMaskBox) times the scale handle's
        var k = (decalFieldSource == "engine" && double.IsFinite(decalFieldSize) && decalFieldSize > 0 && double.IsFinite(source.Size) && source.Size > 0 ? source.Size / decalFieldSize : 1) * kDrag;
        string? Follow()
        {
            // the last solid follows rigidly until the new one is built
            if (decalSolidBuilt is not { } b) return "pending";
            return Draw(b, DecalProxyMath.ObjectProxy(b.Shown, shown, k / b.K)) ? null : "pending";
        }
        bool Draw(DecalSolidBuilt b, double[] objectProxy)
        {
            if (b.HeightsOf != (parameters, main, plate))
            {
                var clock = Stopwatch.StartNew();
                b.Mesh = DecalSolidBuilder.Heights(b.Surface, parameters, main, plate);
                b.HeightsOf = (parameters, main, plate);
                DecalSolidHeightsMs = clock.Elapsed.TotalMilliseconds;
            }
            if (b.Mesh is not { } mesh || mesh.TriangleCount == 0) return false;
            var matrices = new List<Matrix4x4>();
            foreach (var (_, m) in instances.OrderBy(x => x.Key))
                if (m is not null) matrices.Add(DecalProxyMath.ToRender(ModelTransforms.Multiply(m, objectProxy)));
            if (matrices.Count == 0) return false;
            viewport.SetDecalSolid(new(mesh.Opaque, mesh.Engrave, mesh.Modifier, matrices));
            decalSolidShown = (mesh, objectProxy, shown, OutlineBounds(b.Key.Outline, b.Key.Main, b.Key.Plate), o, decalInstance);
            if (decalSolidOutline is { } so && ReferenceEquals(so.Outline, b.Key.Outline) && so.At != 0)
            {
                DecalSolidLatencyMs = Stopwatch.GetElapsedTime(so.At).TotalMilliseconds;
                decalSolidOutline = so with { At = 0 };
                if (DebugSettings.Enabled)
                    Vela.Application.Diagnostics.AppLog.Info("decal", string.Format(CultureInfo.InvariantCulture, "solid preview: {0} vertices, {1} triangles, build {2:0.0} ms, outline to solid {3:0.0} ms",
                        b.Surface.VertexCount, mesh.TriangleCount, DecalSolidBuildMs, DecalSolidLatencyMs));
            }
            return true;
        }
        if (parameters.Effect is not (DecalProtocol.Raise or DecalProtocol.Engrave or DecalProtocol.Inlay)) return "off";
        if (decalSolidOutline is not { } src || decalField is null || !ReferenceEquals(src.Field, decalField) || decalFieldSource is null)
            return decalMaskWanted is string ? Follow() : "failed";
        if (viewport.ScenePickerIfReady is not { } picker)
        {
            DeferDecalOverlay(viewport.ScenePickerReady());
            return decalSolidBuilt is not null ? Follow() : "failed";
        }
        if (DecalFrame() is not { } frame) return "failed";
        var scaled = shown with { L00 = shown.L00 * k, L01 = shown.L01 * k, L10 = shown.L10 * k, L11 = shown.L11 * k };
        var key = new DecalSolidKey(picker, frame.Matrix.ToArray(), src.Outline, src.Field, scaled, parameters.Profile, parameters.Width, src.Main, src.Plate);
        decalSolidLatest = key;
        if (key.Same(decalSolidBuilt?.Key)) { decalSolidNext = null; return Draw(decalSolidBuilt!, ModelTransforms.Identity()) ? null : "failed"; }
        if (key.Same(decalSolidFailed)) return "failed";
        var field = src.Field;
        var hosts = new HashSet<int>();
        foreach (var mesh in viewport.SceneMeshes)
            if (mesh.ObjectIndex == o && mesh.InstanceIndex == decalInstance && mesh.VolumeIndex >= 0 && IsDecalHost(o, mesh.VolumeIndex)) hosts.Add(mesh.VolumeIndex);
        var input = new DecalSolidInput(src.Outline, src.Main, src.Plate, scaled, frame.Linear3x3(), DecalSolidLift(o), parameters.Profile, parameters.Width,
            parameters.Straight ? null : (x, y) => field.Sample(x, y));
        RunDecalSolid(new(key, input, frame, hosts, o, decalInstance, shown, k, parameters, main, plate));
        return Follow();
    }

    /// <summary>How far above the card a parallel ray starts (object mm): the object's world diagonal over the instance's
    /// smallest scale, plus 10 (from the boxes the viewport prepared).</summary>
    private double DecalSolidLift(int o)
    {
        var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
        var meshes = viewport.SceneMeshes;
        for (var i = 0; i < meshes.Count; i++)
            if (meshes[i].ObjectIndex == o && meshes[i].InstanceIndex == decalInstance && viewport.SceneMeshBounds(i) is { } b) { lo = Vector3.Min(lo, b.Minimum); hi = Vector3.Max(hi, b.Maximum); }
        var world = lo.X > hi.X ? 100 : (hi - lo).Length();
        var scale = DecalFrame() is { } f ? new[] { f.DirectionToWorld(new(1, 0, 0)).Length, f.DirectionToWorld(new(0, 1, 0)).Length, f.DirectionToWorld(new(0, 0, 1)).Length }.Min() : 1;
        return world / Math.Max(scale, 1e-6) + 10;
    }

    /// <summary>One build in flight; a newer request waits and replaces any older waiting one.</summary>
    private void RunDecalSolid(DecalSolidRequest r)
    {
        if (decalSolidRunning is { } running)
        {
            // the newest input wins the waiting place; back to the one being built, nothing needs to wait
            decalSolidNext = running.Key.Same(r.Key) ? null : r;
            return;
        }
        decalSolidNext = null;
        var cts = new CancellationTokenSource();
        decalSolidRunning = (r.Key, cts);
        if (decalSolidIdle.Task.IsCompleted) decalSolidIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = decalSolidBuilt is { } b && ReferenceEquals(b.Key.Picker, r.Key.Picker) ? b.Surface : null;
        _ = Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            DecalSolidSurface? surface = null; Exception? error = null;
            try { surface = BuildDecalSolidSurface(r, previous, cts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException) { error = ex; }
            var ms = clock.Elapsed.TotalMilliseconds;
            Dispatcher.UIThread.Post(() => OnDecalSolidBuilt(r, cts, surface, ms, error));
        });
    }

    /// <summary>The rays of one build (background): the picker window of the card, each ray in world through the working
    /// instance, the hit and its normals back in object coordinates.</summary>
    private static DecalSolidSurface? BuildDecalSolidSurface(DecalSolidRequest r, DecalSolidSurface? previous, CancellationToken ct)
    {
        var picker = r.Key.Picker; var frame = r.Frame; var p = r.Input.Placement;
        var dir = p.Dir.Normalized(); var up = p.Up.Normalized(); var right = DecalPlacementMath.Right(p);
        var perspective = p.Perspective && p.EyeDistance > 0;
        var e = p.EyeDistance;
        Vector2? ToCard(Vector3 world)
        {
            var rel = frame.PointToObject(new(world.X, world.Y, world.Z)) - p.Centre;
            double x = right.Dot(rel), y = up.Dot(rel);
            if (!perspective) return new((float)x, (float)y);
            var depth = e - dir.Dot(rel);
            if (!(depth > 1e-9)) return null;
            var t = e / depth;
            return new((float)(x * t), (float)(y * t));
        }
        var bounds = OutlineBounds(r.Input.Outline, r.Input.MainGroup, r.Input.PlateGroup);
        float u0 = float.MaxValue, v0 = float.MaxValue, u1 = float.MinValue, v1 = float.MinValue;
        foreach (var (gx, gy) in new[] { (bounds[0], bounds[1]), (bounds[2], bounds[1]), (bounds[2], bounds[3]), (bounds[0], bounds[3]) })
        {
            float u = (float)(p.L00 * gx + p.L01 * gy + p.OffX), v = (float)(p.L10 * gx + p.L11 * gy + p.OffY);
            u0 = Math.Min(u0, u); u1 = Math.Max(u1, u); v0 = Math.Min(v0, v); v1 = Math.Max(v1, v);
        }
        if (!(u1 >= u0) || !(v1 >= v0)) return null;
        var hosts = r.Hosts; int o = r.Object, instance = r.Instance;
        var window = picker.Window(ToCard, new(u0 - 1, v0 - 1), new(u1 + 1, v1 + 1), (oo, ii, vv) => oo == o && ii == instance && hosts.Contains(vv), ct);
        var facing = ToVector(frame.DirectionToWorld(dir).Normalized());
        DecalSolidHit? Cast(DecalVector origin, DecalVector direction)
        {
            var wo = frame.PointToWorld(origin); var wd = frame.DirectionToWorld(direction).Normalized();
            if (picker.PickInWindow(new PickRay(ToVector(wo), ToVector(wd), null), window) is not { } h) return null;
            var s = frame.PointToObject(new(h.Hit.WorldHit.X, h.Hit.WorldHit.Y, h.Hit.WorldHit.Z));
            var face = frame.NormalToObject(new(h.OutwardNormal.X, h.OutwardNormal.Y, h.OutwardNormal.Z));
            DecalVector? vertex = picker.VertexNormal(h, facing) is { } n ? frame.NormalToObject(new(n.X, n.Y, n.Z)) : null;
            return new DecalSolidHit(s, face, vertex);
        }
        return DecalSolidBuilder.Surface(r.Input, Cast, previous, ct);
    }

    private static Vector3 ToVector(DecalVector v) => new((float)v.X, (float)v.Y, (float)v.Z);

    private void OnDecalSolidBuilt(DecalSolidRequest r, CancellationTokenSource cts, DecalSolidSurface? surface, double ms, Exception? error)
    {
        if (decalSolidRunning is not { } running || !ReferenceEquals(running.Cts, cts)) return;
        decalSolidRunning = null;
        if (cts.IsCancellationRequested || !decalOpen) { decalSolidIdle.TrySetResult(); return; }
        if (surface is null)
        {
            decalSolidFailed = r.Key;
            Vela.Application.Diagnostics.AppLog.Warning("decal", "solid preview not built (" + (error?.Message ?? "no hit on the host, or too many vertices") + "): the grey stand-in shows");
        }
        else if (decalSolidLatest is { } latest && !latest.Same(r.Key) && (latest.Same(decalSolidBuilt?.Key) || !(ReferenceEquals(latest.Picker, r.Key.Picker) && latest.Instance.SequenceEqual(r.Key.Instance)
            && ReferenceEquals(latest.Outline, r.Key.Outline) && ReferenceEquals(latest.Field, r.Key.Field) && latest.Profile == r.Key.Profile && latest.Width == r.Key.Width
            && latest.Main == r.Key.Main && latest.Plate == r.Key.Plate)))
        {
            // the panel wants another text, host or instance by now: not shown (it would flash back), the newest runs next; also when
            // what is built is already the wanted one, an older card position must not replace it
        }
        else
        {
            decalSolidBuilt = new(r.Key, surface, r.Shown, r.K);
            DecalSolidBuildMs = ms;
        }
        if (decalSolidNext is { } next) RunDecalSolid(next);
        if (decalSolidRunning is null) decalSolidIdle.TrySetResult();
        RefreshDecalPreview();
    }

    /// <summary>The solid off screen (it stays built for the next edit). <paramref name="settled"/>: the result is back,
    /// so in debug mode the last solid is measured against the derived parts.</summary>
    private void HideDecalSolid(bool settled, DecalInfo? based)
    {
        if (decalSolidShown is { } last && settled && DebugSettings.Enabled && based is { Parts.Count: > 0 }) CompareDecalSolid(last, based);
        decalSolidShown = null;
        viewport.SetDecalSolid(null);
    }

    private void EndDecalSolid()
    {
        decalSolidRunning?.Cts.Cancel();
        decalSolidRunning = null; decalSolidNext = null; decalSolidLatest = null; decalSolidBuilt = null; decalSolidFailed = null; decalSolidOutline = null; decalSolidShown = null;
        decalSolidIdle.TrySetResult();
        viewport.SetDecalSolid(null);
    }

    /// <summary>Rays on a 0.05 mm grid of the card along −Dir, the first hit on the last solid shown and on the derived parts
    /// read back; max, p99, mean and the share over 0.2 mm of the difference (world mm) go to the debug log.</summary>
    private void CompareDecalSolid((DecalSolidMesh Mesh, double[] Object, DecalProjectionPlacement Shown, double[] Bounds, int ObjectIndex, int Instance) last, DecalInfo based)
    {
        if (ShownSceneJson is not { } scene || DecalFrame() is not { } frame) return;
        var parts = based.Parts.Select(p => p.Part).ToHashSet();
        var derived = new List<RenderMesh>(); var hostFaces = 0;
        foreach (var mesh in viewport.SceneMeshes)
        {
            if (mesh.ObjectIndex != last.ObjectIndex || mesh.InstanceIndex != last.Instance) continue;
            if (VolumeId(scene, mesh.ObjectIndex, mesh.VolumeIndex) is { } id && parts.Contains(id)) derived.Add(mesh with { VolumeType = 0 });
            else hostFaces += mesh.Mesh.Indices.Length / 3;
        }
        if (derived.Count == 0) return;
        var key = based.Key;
        var world = ModelTransforms.Multiply(frame.Matrix, last.Object);
        float[] transform = [(float)world[0], (float)world[1], (float)world[2], (float)world[3], (float)world[4], (float)world[5], (float)world[6], (float)world[7], (float)world[8], (float)world[9], (float)world[10], (float)world[11]];
        var lift = DecalSolidLift(last.ObjectIndex);
        _ = Task.Run(() =>
        {
            try
            {
                var all = last.Mesh.Opaque.Concat(last.Mesh.Engrave).Concat(last.Mesh.Modifier).ToArray();
                var count = all.Length / DecalSolidMesh.Stride;
                var vertices = new float[count * 3]; var indices = new uint[count];
                for (var i = 0; i < count; i++) { vertices[i * 3] = all[i * 9]; vertices[i * 3 + 1] = all[i * 9 + 1]; vertices[i * 3 + 2] = all[i * 9 + 2]; indices[i] = (uint)i; }
                var solid = new MeshPicker([new RenderMesh(new MeshData(vertices, indices), transform, 0)]);
                var real = new MeshPicker(derived);
                var p = last.Shown; var b = last.Bounds;
                var area = (b[2] - b[0]) * (b[3] - b[1]);
                var step = Math.Max(0.05, Math.Sqrt(area / 250000));
                var diffs = new List<double>();
                var dir = frame.DirectionToWorld(p.Dir.Normalized()).Normalized();
                for (var y = b[1]; y <= b[3]; y += step)
                    for (var x = b[0]; x <= b[2]; x += step)
                    {
                        var q = DecalPlacementMath.CardPoint(p, x, y) + p.Dir.Normalized() * lift;
                        var ray = new PickRay(ToVector(frame.PointToWorld(q)), ToVector(-dir), null);
                        if (solid.Pick(ray) is { } a && real.Pick(ray) is { } c) diffs.Add(Vector3.Distance(a.WorldHit, ray.Origin) - Vector3.Distance(c.WorldHit, ray.Origin) is var d ? Math.Abs(d) : 0);
                    }
                if (diffs.Count == 0) return;
                diffs.Sort();
                Vela.Application.Diagnostics.AppLog.Info("decal", string.Format(CultureInfo.InvariantCulture,
                    "solid preview vs derived parts {0}: max {1:0.000} mm, p99 {2:0.000} mm, mean {3:0.000} mm, over 0.2 mm {4:0.0}%, {5} rays, host {6} faces",
                    key, diffs[^1], diffs[(int)Math.Min(diffs.Count - 1, Math.Floor(diffs.Count * 0.99))], diffs.Average(), 100.0 * diffs.Count(v => v > 0.2) / diffs.Count, diffs.Count, hostFaces));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Vela.Application.Diagnostics.AppLog.Warning("decal", "solid preview comparison failed: " + ex.Message); }
        });
    }
}
