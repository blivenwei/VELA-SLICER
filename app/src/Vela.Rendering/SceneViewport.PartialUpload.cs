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

    internal IReadOnlyList<int>? PendingPartialUpload => partialUpload;
    internal int LastPartialUploadMeshes { get; private set; }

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

    private void NoteSceneBaked(IReadOnlyList<RenderMesh> built, int[]? plan)
    {
        if (plan is null || sceneBaked.Length != built.Count) sceneBaked = [.. built];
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
        sceneUpload = null; sceneUploadVertices = null;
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
                NoteSceneBaked(scene, plan);
                return;
            }
            LastPartialUploadMeshes = 0;
        }
        // 6.8 M expanded triangles are 487 MB: the byte count in pointer width, not int. STATIC_DRAW (see above).
        vertexBytes = (long)vertices.Length * PackedVertex.Size;
        if (vertices.Length <= UploadChunkVertices || sceneBufferSubData == null)
        {
            fixed (PackedVertex* pointer = vertices) gl.BufferData(0x8892, (nint)vertexBytes, (nint)pointer, 0x88E4);
            vertexCount = vertices.Length;
            uploadedRanges = ranges;
            lock (paintGate) meshFirstVertex = ranges;
            NoteSceneBaked(scene, null);
            return;
        }
        gl.BufferData(0x8892, (nint)vertexBytes, 0, 0x88E4);   // the storage now, the contents chunk by chunk
        sceneUpload = new(vertices.Length, UploadChunkVertices, ranges);
        sceneUploadVertices = vertices;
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
        vertexCount = upload.Written;
        lock (paintGate) meshFirstVertex = upload.DrawnRanges();
        if (!upload.Complete) { RequestNextFrameRendering(); return; }
        uploadedRanges = upload.Ranges;
        sceneUpload = null; sceneUploadVertices = null;
        Diagnostic?.Invoke("scene upload: " + vertices.Length + " vertices, " + (vertexBytes / 1048576.0).ToString("0.0") + " MB in " + upload.Frames
            + " frames over " + upload.Elapsed.TotalMilliseconds.ToString("0") + " ms; longest frame " + upload.Longest.TotalMilliseconds.ToString("0") + " ms");
    }

    private int[]? TakeUploadPlan(int[] ranges)
    {
        var plan = partialUpload; partialUpload = null;
        var fits = plan is not null && uploadedRanges is { } old && old.AsSpan().SequenceEqual(ranges);
        LastPartialUploadMeshes = fits ? plan!.Length : 0;
        return fits ? plan : null;
    }

    private unsafe void ForgetSceneUpload() { uploadedRanges = null; partialUpload = null; sceneBufferSubData = null; sceneUpload = null; sceneUploadVertices = null; sceneBaked = []; lock (paintGate) sceneDeltas = null; }
}

/// <summary>Bookkeeping of a scene buffer written in chunks over frames; a frame draws each mesh range clipped to the written prefix.</summary>
internal sealed class ChunkedUpload(int total, int chunk, int[] ranges)
{
    private readonly long started = Stopwatch.GetTimestamp();
    public int Total { get; } = total;
    public int[] Ranges { get; } = ranges;
    public int Written { get; private set; }
    public int Frames { get; private set; }
    public TimeSpan Longest { get; private set; }
    public bool Complete => Written >= Total;
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(started);

    public (int First, int Count) Next()
    {
        if (Complete) throw new InvalidOperationException("The upload is complete.");
        var first = Written;
        var count = Math.Min(chunk, Total - first);
        Written = first + count;
        return (first, count);
    }

    public void EndFrame(TimeSpan spent) { Frames++; if (spent > Longest) Longest = spent; }

    public int[] DrawnRanges() => Complete ? Ranges : Array.ConvertAll(Ranges, r => Math.Min(r, Written));
}
