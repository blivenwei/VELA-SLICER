using System.Diagnostics;
using System.Numerics;
using Avalonia.OpenGL;
using Avalonia.Threading;
using Vela.Contracts;

namespace Vela.Rendering;

// A model painted all over has a paint overlay buffer as large as the scene buffer (millions of triangles: seconds of building on
// the UI thread, then a ~500 MB upload). An overlay of more than OverlayBackgroundTriangles is built on the thread pool (the frame
// meanwhile keeps the shown overlay when it belongs to the current scene, else draws none) and written in chunks over frames like
// the scene buffer; a smaller one is built and uploaded in the frame.
// A scene that only moves meshes keeps the overlay (BakedTransforms): neither rebuilt nor hidden, each mesh range is drawn through
// the matrix from the scene it was built for to the current one.
public sealed partial class SceneViewport
{
    internal const long OverlayBackgroundTriangles = 200_000;

    private sealed record OverlayBuild(int Version, IReadOnlyList<RenderMesh> Meshes, Task<(PackedVertex[] Vertices, int[] Ranges, PaintOverlayRun[][] Runs)> Work, CancellationTokenSource Cancel);
    private OverlayBuild? overlayBuild;
    private ChunkedUpload? overlayUpload;
    private PackedVertex[]? overlayUploadVertices;
    private IReadOnlyList<RenderMesh>? overlayScene;
    private Matrix4x4[]? overlayDeltas;
    private bool overlayShown;

    internal Matrix4x4 OverlayDelta(int mesh) { lock (paintGate) return BakedTransforms.Of(overlayDeltas, mesh); }
    internal bool OverlayShownOverScene => overlayShown;
    internal int OverlayUploads { get; private set; }

    /// <summary>True when the overlay on the GPU, or the one being built, serves <paramref name="candidate"/> by matrices: the same
    /// parts in the same order, every built transform invertible.</summary>
    private bool OverlayFollows(IReadOnlyList<RenderMesh> candidate) => OverlayFollows(overlayBuild?.Meshes ?? overlayScene, candidate);

    private static bool OverlayFollows(IReadOnlyList<RenderMesh>? built, IReadOnlyList<RenderMesh> candidate)
    {
        if (built is null || !BakedTransforms.SameParts(built, candidate)) return false;
        for (var m = 0; m < candidate.Count; m++)
            if (!ReferenceEquals(built[m], candidate[m]) && BakedTransforms.Delta(built[m].Transform, candidate[m].Transform) is null) return false;
        return true;
    }

    /// <summary>Test seam (headless tests draw no GL frame): what the next frame's RenderPaint does with the overlay before uploading
    /// it. Returns true when an overlay was (re)built.</summary>
    internal bool RunFrameOverlayWork()
    {
        PaintOverlay[] overlays; uint[] colors; int version;
        lock (paintGate) { overlays = paintOverlays; colors = paintColors; version = paintVersion; }
        if (version == paintUploadedVersion || OverlayVertices(overlays, colors, version) is not var (_, _, _, meshes)) return false;
        overlayScene = meshes;
        OverlayUploads++;
        UpdateOverlayDeltas();
        paintUploadedVersion = version;
        return true;
    }

    private void UpdateOverlayDeltas()
    {
        var built = overlayScene;
        var shown = OverlayFollows(built, scene);
        var deltas = shown ? BakedTransforms.Deltas(built!, scene) : null;
        lock (paintGate) overlayDeltas = deltas;
        overlayShown = shown;
    }

    /// <summary>The overlay buffer of <paramref name="version"/>: built now when small, else taken from its background build (started
    /// here when there is none; null until it has finished).</summary>
    private (PackedVertex[] Vertices, int[] Ranges, PaintOverlayRun[][] Runs, IReadOnlyList<RenderMesh> Meshes)? OverlayVertices(PaintOverlay[] overlays, uint[] colors, int version)
    {
        if (overlays.Length == 0 || PaintOverlayBuffer.Triangles(overlays, colors) <= OverlayBackgroundTriangles)
        {
            CancelOverlayBuild();
            var ranges = new int[scene.Count + 1];
            var runs = new PaintOverlayRun[scene.Count][];
            return (overlays.Length == 0 ? [] : PaintOverlayBuffer.BuildPacked(scene, overlays, colors, ranges, runs), ranges, runs, scene);
        }
        if (overlayBuild is { } running && running.Version == version)
        {
            if (!running.Work.IsCompleted) return null;
            overlayBuild = null;
            running.Cancel.Dispose();
            if (!running.Work.IsCompletedSuccessfully) return null;
            var (vertices, builtRanges, builtRuns) = running.Work.Result;
            return (vertices, builtRanges, builtRuns, running.Meshes);
        }
        CancelOverlayBuild();
        var meshes = scene;
        var cancel = new CancellationTokenSource();
        var work = Task.Run(() =>
        {
            var ranges = new int[meshes.Count + 1];
            var runs = new PaintOverlayRun[meshes.Count][];
            return (PaintOverlayBuffer.BuildPacked(meshes, overlays, colors, ranges, runs, cancel.Token), ranges, runs);
        }, cancel.Token);
        overlayBuild = new(version, meshes, work, cancel);
        work.ContinueWith(t =>
        {
            if (t.IsFaulted) Dispatcher.UIThread.Post(() => RenderError?.Invoke("paint overlay build failed: " + t.Exception!.GetBaseException().Message));
            else if (!t.IsCanceled) Dispatcher.UIThread.Post(RequestNextFrameRendering);
        }, TaskScheduler.Default);
        return null;
    }

    private void CancelOverlayBuild()
    {
        if (overlayBuild is not { } running) return;
        overlayBuild = null;
        running.Cancel.Cancel();
        running.Work.ContinueWith(_ => running.Cancel.Dispose(), TaskScheduler.Default);
    }

    private unsafe void UploadOverlayVertices(GlInterface gl, PackedVertex[] vertices, int[] ranges, PaintOverlayRun[][] runs, IReadOnlyList<RenderMesh> meshes)
    {
        overlayUpload = null; overlayUploadVertices = null;
        overlayScene = meshes;
        OverlayUploads++;
        UpdateOverlayDeltas();
        gl.BindBuffer(0x8892, overlayVertexBuffer);
        if (sceneBufferSubData == null) sceneBufferSubData = (delegate* unmanaged<int, nint, nint, void*, void>)gl.GetProcAddress("glBufferSubData");
        var bytes = (nint)((long)vertices.Length * PackedVertex.Size);
        if (vertices.Length <= UploadChunkVertices || sceneBufferSubData == null)
        {
            fixed (PackedVertex* pointer = vertices) gl.BufferData(0x8892, bytes, (nint)pointer, 0x88E4);
            overlayVertexCount = vertices.Length;
            lock (paintGate) { overlayFirstVertex = ranges; overlayRuns = runs; }
            return;
        }
        gl.BufferData(0x8892, bytes, 0, 0x88E4);
        overlayUpload = new(vertices.Length, UploadChunkVertices, ranges);
        overlayUploadVertices = vertices;
        overlayVertexCount = 0;
        lock (paintGate) { overlayFirstVertex = []; overlayRuns = runs; }
        ContinueOverlayUpload(gl);
    }

    /// <summary>The next chunks of a chunked overlay upload. The overlay is drawn once complete (the scene under it draws what is
    /// written so far).</summary>
    private unsafe void ContinueOverlayUpload(GlInterface gl)
    {
        if (overlayUpload is not { } upload || overlayUploadVertices is not { } vertices || sceneBufferSubData == null) return;
        gl.BindBuffer(0x8892, overlayVertexBuffer);
        WriteUploadChunks(upload, vertices);
        if (!upload.Complete) { RequestNextFrameRendering(); return; }
        overlayVertexCount = upload.Written;
        lock (paintGate) overlayFirstVertex = upload.Ranges;
        overlayUpload = null; overlayUploadVertices = null;
        Diagnostic?.Invoke("paint overlay upload: " + vertices.Length + " vertices, " + ((long)vertices.Length * PackedVertex.Size / 1048576.0).ToString("0.0")
            + " MB in " + upload.Frames + " frames over " + upload.Elapsed.TotalMilliseconds.ToString("0") + " ms; longest frame " + upload.Longest.TotalMilliseconds.ToString("0") + " ms");
    }

    private unsafe void WriteUploadChunks(ChunkedUpload upload, PackedVertex[] vertices)
    {
        var started = Stopwatch.GetTimestamp();
        fixed (PackedVertex* pointer = vertices)
            do
            {
                var (first, count) = upload.Next();
                sceneBufferSubData(0x8892, (nint)((long)first * PackedVertex.Size), (nint)((long)count * PackedVertex.Size), pointer + first);
            }
            while (!upload.Complete && Stopwatch.GetElapsedTime(started) < UploadBudget);
        upload.EndFrame(Stopwatch.GetElapsedTime(started));
    }

    private void ForgetOverlayUpload()
    {
        CancelOverlayBuild();
        overlayUpload = null; overlayUploadVertices = null; overlayScene = null; overlayShown = false;
        lock (paintGate) overlayDeltas = null;
    }
}
