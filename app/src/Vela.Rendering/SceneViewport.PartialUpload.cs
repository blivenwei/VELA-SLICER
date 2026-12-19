using System.Diagnostics;
using System.Numerics;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

// After an edit of one object the new scene keeps the other objects' RenderMesh objects (same references, same order). When every
// mesh's vertex range is unchanged, only the replaced meshes' segments are written (glBufferSubData); else the whole buffer.
// A whole buffer larger than one chunk is written over several frames, at most UploadBudget of glBufferSubData each (a dense scan of
// 6.8 M triangles is 487 MB). The buffer is STATIC_DRAW: ANGLE (D3D11) binds only static buffers directly and copies a dynamic
// one's attributes into its streaming buffer at every draw, which held the UI thread 9 s at the first frame of that scan.
// A scene of another mesh count (paste, clone, delete, undo) keeps the segments already on the GPU: the new buffer takes them by
// glCopyBufferSubData from the old one and only the other meshes are written from memory, so the unchanged objects never leave the
// screen; the new meshes show once written. As the original's GLCanvas3D::reload_scene (GLCanvas3D.cpp 3607-3632, Snapmaker Orca
// 2.4.1) keeps the GLVolumes of unchanged volumes and builds only the new ones; there one buffer per volume, here one per scene.
public sealed partial class SceneViewport
{
    /// <summary>Vertices written by one glBufferSubData call of a chunked upload (6 MB).</summary>
    internal const int UploadChunkVertices = 1 << 18;
    /// <summary>The upload work of one frame: chunks are written until this much time has passed.</summary>
    internal static readonly TimeSpan UploadBudget = TimeSpan.FromMilliseconds(24);
    private ChunkedUpload? sceneUpload;
    private PackedVertex[]? sceneUploadVertices;
    internal bool SceneUploadPending => sceneUpload is not null;
    // The vertex ranges of the scene buffer on the GPU (null: nothing uploaded, or the context was released).
    private int[]? uploadedRanges;
    // The meshes replaced since the last upload (null: the whole buffer is uploaded at the next frame).
    private int[]? partialUpload;
    private unsafe delegate* unmanaged<int, nint, nint, void*, void> sceneBufferSubData;
    private unsafe delegate* unmanaged<int, int, nint, nint, nint, void> sceneCopyBufferSubData;
    // The meshes of a scene being written whose segments are not written yet (null: none); they are not drawn.
    private bool[]? unwrittenMeshes;
    // The layout of the scene buffer on the GPU, also while it is being written (null: no buffer); its meshes are sceneBaked.
    private int[]? bufferRanges;

    internal IReadOnlyList<int>? PendingPartialUpload => partialUpload;
    internal int LastPartialUploadMeshes { get; private set; }
    /// <summary>The meshes whose segments the last whole upload took from the previous buffer on the GPU instead of writing them.</summary>
    internal int LastReusedMeshes { get; private set; }
    /// <summary>The meshes the last upload wrote from memory (all of a whole upload but the reused ones; the replaced ones of a partial
    /// one).</summary>
    internal int LastWrittenMeshes { get; private set; }

    /// <summary>Which meshes of <paramref name="candidate"/> replace those of the current scene; only a scene of the same mesh count
    /// after a complete upload qualifies.</summary>
    private void PlanPartialUpload(IReadOnlyList<RenderMesh> current, IReadOnlyList<RenderMesh> candidate)
    {
        var whole = dirty && partialUpload is null;   // a whole upload is still due: it stays whole
        if (uploadedRanges is null || whole || current.Count != candidate.Count || current.Count == 0) { partialUpload = null; return; }
        var changed = new SortedSet<int>(partialUpload ?? []);
        for (var i = 0; i < candidate.Count; i++)
            if (!ReferenceEquals(current[i], candidate[i]) && !FollowsByMatrix(i, candidate[i])) changed.Add(i);
        partialUpload = changed.Count < candidate.Count ? [.. changed] : null;
    }

    // The meshes each GPU segment of the scene buffer was built from (BakedTransforms), and per mesh the matrix from that build's world
    // to the current scene's (null: all identity).
    private RenderMesh[] sceneBaked = [];
    private Matrix4x4[]? sceneDeltas;

    /// <summary>A replacement that only moves the mesh: its uploaded segment stays and is drawn through a matrix (BakedTransforms).</summary>
    private bool FollowsByMatrix(int mesh, RenderMesh candidate) => mesh < sceneBaked.Length && BakedTransforms.SameGeometry(sceneBaked[mesh], candidate)
        && BakedTransforms.Delta(sceneBaked[mesh].Transform, candidate.Transform) is not null;

    private void NoteSceneBaked(IReadOnlyList<RenderMesh> built, int[]? plan, RenderMesh[]? baked = null)
    {
        if (baked is not null) sceneBaked = baked;
        else if (plan is null || sceneBaked.Length != built.Count) sceneBaked = [.. built];
        else foreach (var m in plan) sceneBaked[m] = built[m];
        UpdateSceneDeltas();
    }

    private void UpdateSceneDeltas()
    {
        var deltas = BakedTransforms.Deltas(sceneBaked, scene);
        lock (paintGate) sceneDeltas = deltas;
    }

    internal Matrix4x4 SceneDelta(int mesh) { lock (paintGate) return BakedTransforms.Of(sceneDeltas, mesh); }

    /// <summary>The frame's upload: the replaced segments alone when every range is unchanged, else the whole buffer (at once when it
    /// fits one chunk, else continued by <see cref="ContinueSceneUpload"/>). Sets the ranges the frame draws.</summary>
    private unsafe void UploadSceneVertices(GlInterface gl, PackedVertex[] vertices, int[] ranges)
    {
        var onGpu = SegmentsOnGpu();   // before the upload in progress is dropped: the meshes it has written stay usable
        sceneUpload = null; sceneUploadVertices = null;
        lock (paintGate) unwrittenMeshes = null;
        gl.BindBuffer(0x8892, vertexBuffer);
        if (sceneBufferSubData == null) sceneBufferSubData = (delegate* unmanaged<int, nint, nint, void*, void>)gl.GetProcAddress("glBufferSubData");
        if (TakeUploadPlan(ranges) is { } plan)
        {
            if (sceneBufferSubData != null)
            {
                fixed (PackedVertex* pointer = vertices)
                    foreach (var m in plan)
                    {
                        long first = ranges[m], count = ranges[m + 1] - ranges[m];
                        if (count > 0) sceneBufferSubData(0x8892, (nint)(first * PackedVertex.Size), (nint)(count * PackedVertex.Size), pointer + first);
                    }
                lock (paintGate) meshFirstVertex = ranges;
                bufferRanges = ranges;
                LastReusedMeshes = 0; LastWrittenMeshes = plan.Length;
                NoteSceneBaked(scene, plan);
                return;
            }
            LastPartialUploadMeshes = 0;
        }
        var reuse = TakeReusePlan(ranges, onGpu);
        if (reuse is not null && ReuseSegments(gl, vertices, ranges, reuse, onGpu.Ranges!)) return;
        LastReusedMeshes = 0; LastWrittenMeshes = scene.Count;
        // 6.8 M expanded triangles are 487 MB: the byte count in pointer width, not int. STATIC_DRAW (see above).
        vertexBytes = (long)vertices.Length * PackedVertex.Size;
        if (vertices.Length <= UploadChunkVertices || sceneBufferSubData == null)
        {
            fixed (PackedVertex* pointer = vertices) gl.BufferData(0x8892, (nint)vertexBytes, (nint)pointer, 0x88E4);
            vertexCount = vertices.Length;
            uploadedRanges = ranges; bufferRanges = ranges;
            lock (paintGate) meshFirstVertex = ranges;
            NoteSceneBaked(scene, null);
            return;
        }
        gl.BufferData(0x8892, (nint)vertexBytes, 0, 0x88E4);   // the storage now, the contents chunk by chunk
        uploadedRanges = null;   // the buffer on the GPU is not the old one any more: no partial or reused upload until complete
        sceneUpload = new(vertices.Length, UploadChunkVertices, ranges);
        sceneUploadVertices = vertices;
        bufferRanges = ranges;
        vertexCount = 0;
        lock (paintGate) meshFirstVertex = sceneUpload.DrawnRanges();
        NoteSceneBaked(scene, null);
        ContinueSceneUpload(gl);
    }

    /// <summary>Writes the next chunks for at most <see cref="UploadBudget"/>; asks for another frame while some are left.</summary>
    private unsafe void ContinueSceneUpload(GlInterface gl)
    {
        if (sceneUpload is not { } upload || sceneUploadVertices is not { } vertices || sceneBufferSubData == null) return;
        gl.BindBuffer(0x8892, vertexBuffer);
        WriteUploadChunks(upload, vertices);
        if (!upload.Segmented) vertexCount = upload.Written;
        lock (paintGate) { meshFirstVertex = upload.DrawnRanges(); unwrittenMeshes = upload.Unwritten(); }
        if (!upload.Complete) { RequestNextFrameRendering(); return; }
        uploadedRanges = upload.Ranges;
        sceneUpload = null; sceneUploadVertices = null;
        Diagnostic?.Invoke("scene upload: " + vertices.Length + " vertices, " + (vertexBytes / 1048576.0).ToString("0.0") + " MB in " + upload.Frames
            + " frames over " + upload.Elapsed.TotalMilliseconds.ToString("0") + " ms; longest frame " + upload.Longest.TotalMilliseconds.ToString("0") + " ms");
    }

    /// <summary>The layout of the scene buffer on the GPU and per mesh whether its segment is written (null: all are); no ranges: no
    /// buffer.</summary>
    private (int[]? Ranges, bool[]? Written) SegmentsOnGpu() =>
        bufferRanges is not { } layout || sceneBaked.Length + 1 != layout.Length ? (null, null) : (layout, sceneUpload?.WrittenMeshes());

    /// <summary>Per new mesh the old mesh whose segment on the GPU it takes (BakedTransforms.Reusable), among the written ones; null:
    /// everything is written.</summary>
    private int[]? TakeReusePlan(int[] ranges, (int[]? Ranges, bool[]? Written) onGpu) =>
        onGpu.Ranges is { } old ? BakedTransforms.Reusable(sceneBaked, old, scene, ranges, onGpu.Written) : null;

    /// <summary>The meshes the GPU segments were built from after a reused upload: a reused mesh keeps the old segment's transform, so its
    /// delta draws it where it now is.</summary>
    private RenderMesh[] BakedAfterReuse(int[] reuse)
    {
        var baked = new RenderMesh[scene.Count];
        for (var j = 0; j < baked.Length; j++)
        {
            var mesh = scene[j];
            baked[j] = reuse[j] < 0 ? mesh : new RenderMesh(mesh.Mesh, sceneBaked[reuse[j]].Transform.AsSpan().ToArray(), mesh.Color, mesh.MaterialSlot)
                { ObjectIndex = mesh.ObjectIndex, VolumeIndex = mesh.VolumeIndex, InstanceIndex = mesh.InstanceIndex, VolumeType = mesh.VolumeType };
        }
        return baked;
    }

    /// <summary>The meshes of <paramref name="ranges"/> not taken from the old buffer, as runs of vertices to write.</summary>
    internal static (int First, int Count)[] WrittenRuns(int[] ranges, int[] reuse)
    {
        var runs = new List<(int First, int Count)>();
        for (var j = 0; j < reuse.Length; j++)
        {
            if (reuse[j] >= 0 || ranges[j + 1] <= ranges[j]) continue;
            if (runs.Count > 0 && runs[^1].First + runs[^1].Count == ranges[j]) runs[^1] = (runs[^1].First, runs[^1].Count + ranges[j + 1] - ranges[j]);
            else runs.Add((ranges[j], ranges[j + 1] - ranges[j]));
        }
        return [.. runs];
    }

    /// <summary>A new buffer: the reused segments copied from the old one on the GPU, the others written (over frames when larger than one
    /// chunk; not drawn until written). False without glCopyBufferSubData (then the whole buffer is written).</summary>
    private unsafe bool ReuseSegments(GlInterface gl, PackedVertex[] vertices, int[] ranges, int[] reuse, int[] old)
    {
        if (sceneBufferSubData == null) return false;
        if (sceneCopyBufferSubData == null) sceneCopyBufferSubData = (delegate* unmanaged<int, int, nint, nint, nint, void>)gl.GetProcAddress("glCopyBufferSubData");
        if (sceneCopyBufferSubData == null) return false;
        for (var i = 0; i < 16 && gl.GetError() != 0; i++) { }   // earlier errors are not this one's
        var buffer = gl.GenBuffer();
        var bytes = (long)vertices.Length * PackedVertex.Size;
        gl.BindBuffer(0x8F37, buffer);   // COPY_WRITE_BUFFER
        gl.BufferData(0x8F37, (nint)bytes, 0, 0x88E4);
        if (gl.GetError() != 0)
        {
            // both buffers do not fit (GL_OUT_OF_MEMORY): the whole buffer is written into the old one's place
            gl.BindBuffer(0x8F37, 0); gl.DeleteBuffer(buffer); gl.BindBuffer(0x8892, vertexBuffer);
            Diagnostic?.Invoke("scene buffer copy refused (no room for a second buffer): whole upload");
            return false;
        }
        vertexBytes = bytes;
        gl.BindBuffer(0x8F36, vertexBuffer);   // COPY_READ_BUFFER
        var reused = 0;
        for (var j = 0; j < reuse.Length; j++)
        {
            if (reuse[j] < 0) continue;
            reused++;
            // consecutive meshes taking consecutive old segments go in one copy
            var from = old[reuse[j]]; var to = ranges[j]; var end = j;
            while (end + 1 < reuse.Length && reuse[end + 1] >= 0 && reuse[end + 1] == reuse[end] + 1) { end++; reused++; }
            long count = ranges[end + 1] - to;
            sceneCopyBufferSubData(0x8F36, 0x8F37, (nint)((long)from * PackedVertex.Size), (nint)((long)to * PackedVertex.Size), (nint)(count * PackedVertex.Size));
            j = end;
        }
        gl.BindBuffer(0x8F36, 0); gl.BindBuffer(0x8F37, 0);
        if (gl.GetError() != 0)
        {
            gl.DeleteBuffer(buffer); gl.BindBuffer(0x8892, vertexBuffer);
            Diagnostic?.Invoke("scene buffer copy failed: whole upload");
            return false;
        }
        gl.DeleteBuffer(vertexBuffer);
        vertexBuffer = buffer;
        gl.BindBuffer(0x8892, vertexBuffer);
        var runs = WrittenRuns(ranges, reuse);
        long toWrite = 0; foreach (var r in runs) toWrite += r.Count;
        LastReusedMeshes = reused; LastWrittenMeshes = reuse.Count(x => x < 0);
        Diagnostic?.Invoke("scene buffer rebuilt on the GPU: " + reused + " meshes kept, " + LastWrittenMeshes + " written (" + toWrite + " of " + vertices.Length + " vertices)");
        vertexCount = vertices.Length;
        var baked = BakedAfterReuse(reuse);
        if (toWrite <= UploadChunkVertices)
        {
            fixed (PackedVertex* pointer = vertices)
                foreach (var (first, count) in runs)
                    sceneBufferSubData(0x8892, (nint)((long)first * PackedVertex.Size), (nint)((long)count * PackedVertex.Size), pointer + first);
            uploadedRanges = ranges; bufferRanges = ranges;
            lock (paintGate) meshFirstVertex = ranges;
            NoteSceneBaked(scene, null, baked);
            return true;
        }
        uploadedRanges = null; bufferRanges = ranges;
        sceneUpload = new(vertices.Length, UploadChunkVertices, ranges, runs, Array.ConvertAll(reuse, x => x >= 0));
        sceneUploadVertices = vertices;
        lock (paintGate) { meshFirstVertex = ranges; unwrittenMeshes = sceneUpload.Unwritten(); }
        NoteSceneBaked(scene, null, baked);
        ContinueSceneUpload(gl);
        return true;
    }

    /// <summary>The mesh layers a frame draws by: those not written yet are hidden (2) like a hidden volume. Under paintGate.</summary>
    private byte[] DrawnLayers()
    {
        if (unwrittenMeshes is not { } pending || pending.Length != meshLayers.Length || !pending.Contains(true)) return meshLayers;
        var layers = (byte[])meshLayers.Clone();
        for (var m = 0; m < layers.Length; m++) if (pending[m]) layers[m] = 2;
        return layers;
    }

    private int[]? TakeUploadPlan(int[] ranges)
    {
        var plan = partialUpload; partialUpload = null;
        var fits = plan is not null && uploadedRanges is { } old && old.AsSpan().SequenceEqual(ranges);
        LastPartialUploadMeshes = fits ? plan!.Length : 0;
        return fits ? plan : null;
    }

    private unsafe void ForgetSceneUpload() { uploadedRanges = null; partialUpload = null; sceneBufferSubData = null; sceneCopyBufferSubData = null; bufferRanges = null; sceneUpload = null; sceneUploadVertices = null; sceneBaked = []; lock (paintGate) { sceneDeltas = null; unwrittenMeshes = null; } }
}

/// <summary>Bookkeeping of a scene buffer written in chunks over frames; a frame draws each mesh range clipped to the written prefix.
/// With <paramref name="runs"/> only those vertex runs are written (the others were copied on the GPU, <paramref name="copied"/> per
/// mesh): every range is drawn but the meshes not yet written (<see cref="Unwritten"/>).</summary>
internal sealed class ChunkedUpload(int total, int chunk, int[] ranges, (int First, int Count)[]? runs = null, bool[]? copied = null)
{
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly (int First, int Count)[] parts = runs ?? [(0, total)];
    private readonly int toWrite = runs?.Sum(r => r.Count) ?? total;
    private int part, offset;
    public int Total { get; } = total;
    public int[] Ranges { get; } = ranges;
    public bool Segmented => runs is not null;
    /// <summary>The vertices written so far (without runs: the written prefix).</summary>
    public int Written { get; private set; }
    public int Frames { get; private set; }
    public TimeSpan Longest { get; private set; }
    public bool Complete => Written >= toWrite;
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(started);

    public (int First, int Count) Next()
    {
        if (Complete) throw new InvalidOperationException("The upload is complete.");
        while (parts[part].Count - offset <= 0) { part++; offset = 0; }
        var first = parts[part].First + offset;
        var count = Math.Min(chunk, parts[part].Count - offset);
        offset += count; Written += count;
        if (offset >= parts[part].Count) { part++; offset = 0; }
        return (first, count);
    }

    public void EndFrame(TimeSpan spent) { Frames++; if (spent > Longest) Longest = spent; }

    public int[] DrawnRanges() => Complete || Segmented ? Ranges : Array.ConvertAll(Ranges, r => Math.Min(r, Written));

    /// <summary>Per mesh whether its whole segment is in the buffer (copied, or written); null when all are.</summary>
    public bool[]? WrittenMeshes()
    {
        if (Complete) return null;
        if (Unwritten() is { } unwritten) return Array.ConvertAll(unwritten, x => !x);
        var flags = new bool[Ranges.Length - 1];
        for (var m = 0; m < flags.Length; m++) flags[m] = Ranges[m + 1] <= Written;
        return flags;
    }

    /// <summary>With runs, per mesh whether its segment is still to be written; null when none is (or without runs).</summary>
    public bool[]? Unwritten()
    {
        if (!Segmented || Complete) return null;
        var position = part < parts.Length ? parts[part].First + offset : int.MaxValue;
        var flags = new bool[Ranges.Length - 1];
        for (var m = 0; m < flags.Length; m++)
            flags[m] = (copied is null || m >= copied.Length || !copied[m]) && Ranges[m + 1] > Ranges[m] && Ranges[m + 1] > position;
        return flags;
    }
}
