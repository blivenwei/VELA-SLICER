using System.Diagnostics;
using System.Numerics;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>Which occlusion depth maps must be drawn this frame: an instance's map is redrawn when its view matrix changed or its
/// host meshes are not the same objects any more, and only then; maps of instances no longer wanted are dropped. No GL: the
/// viewport draws what <see cref="Plan"/> returns and reports it with <see cref="Drawn"/>.</summary>
internal sealed class DecalOcclusionTracker
{
    private readonly Dictionary<int, (Matrix4x4 WorldToClip, RenderMesh[] Meshes, int Side)> drawn = [];

    public int Redraws { get; private set; }
    public IReadOnlyCollection<int> Instances => drawn.Keys;

    public List<int> Plan(IReadOnlyList<RenderMesh> scene, IReadOnlyDictionary<int, DecalOcclusionPass> wanted, int side, List<int> removed)
    {
        foreach (var key in drawn.Keys.ToArray())
            if (!wanted.ContainsKey(key)) { drawn.Remove(key); removed.Add(key); }
        var redraw = new List<int>();
        foreach (var (key, pass) in wanted)
        {
            if (!drawn.TryGetValue(key, out var before) || before.Side != side || before.WorldToClip != pass.WorldToClip || before.Meshes.Length != pass.Meshes.Count) { redraw.Add(key); continue; }
            for (var i = 0; i < pass.Meshes.Count; i++)
            {
                var index = pass.Meshes[i];
                if (index < 0 || index >= scene.Count || !ReferenceEquals(scene[index], before.Meshes[i])) { redraw.Add(key); break; }
            }
        }
        return redraw;
    }

    public void Drawn(int key, IReadOnlyList<RenderMesh> scene, DecalOcclusionPass pass, int side)
    {
        drawn[key] = (pass.WorldToClip, [.. pass.Meshes.Select(i => i >= 0 && i < scene.Count ? scene[i] : null!)], side);
        Redraws++;
    }

    public void Forget() => drawn.Clear();
}

/// <summary>The occlusion depth maps of the decal preview: per instance one depth texture, its host parts drawn from the card's
/// viewpoint (orthographic down -Dir, or perspective from the eye) by a depth-only program; the scene fragment compares with it
/// (first surface only). Drawn only in the frame a map went stale. A framebuffer the driver will not complete turns occlusion off
/// (facing test only).</summary>
public sealed partial class SceneViewport
{
    /// <summary>False draws no maps (the facing test only).</summary>
    internal const bool DecalOcclusionEnabled = true;
    /// <summary>The map's texels a side (2048, or 1024 when the pass is over budget).</summary>
    internal const int DecalOcclusionSide = 2048;
    public const int DecalOcclusionSideShown = DecalOcclusionSide;

    internal const string DecalDepthVertex = """
        in vec3 position;
        uniform mat4 decalDepthMatrix;
        void main() { gl_Position = decalDepthMatrix * vec4(position, 1.0); }
        """;
    internal const string DecalDepthFragment = """
        out vec4 fragmentColor;
        void main() { fragmentColor = vec4(1.0); }
        """;

    private readonly DecalOcclusionTracker decalOcclusionTracker = new();
    private readonly Dictionary<int, int> decalOcclusionTextures = [];
    private int decalDepthProgram, decalDepthMatrixLocation = -1, decalOcclusionFramebuffer, decalOcclusionColor;
    private bool decalOcclusionUnavailable;
    internal int DecalOcclusionRedraws => decalOcclusionTracker.Redraws;
    internal DecalOcclusionTracker DecalOcclusionTrackerForTests => decalOcclusionTracker;

    /// <summary>Logs the decal preview's GPU time per frame to <see cref="Diagnostic"/> (debug mode).</summary>
    public bool DecalTiming { get; set; }

    /// <summary>Draws the stale occlusion maps of this frame's projection. Called with the scene buffer and layout bound,
    /// before the scene program is used; restores the framebuffer, viewport and depth state.</summary>
    private unsafe void RenderDecalOcclusion(GlInterface gl, string prefix, int width, int height)
    {
        // The projection of this scene with a mask set (its texture is made later this frame, in PrepareDecalPreview).
        DecalProjectionState? state;
        lock (paintGate) state = decalProjectionAvailable && decalProjection is { } d && ReferenceEquals(d.Scene, scene) && decalMaskPixels is not null ? d : null;
        if (!DecalOcclusionEnabled || decalOcclusionUnavailable || state?.Projection.Occlusion is not { Count: > 0 } wanted)
        {
            if (decalOcclusionTextures.Count > 0) { foreach (var t in decalOcclusionTextures.Values) gl.DeleteTexture(t); decalOcclusionTextures.Clear(); decalOcclusionTracker.Forget(); }
            return;
        }
        var removed = new List<int>();
        var redraw = decalOcclusionTracker.Plan(scene, wanted, DecalOcclusionSide, removed);
        foreach (var key in removed) if (decalOcclusionTextures.Remove(key, out var t)) gl.DeleteTexture(t);
        if (redraw.Count == 0) return;
        if (!EnsureDecalDepthProgram(gl, prefix)) return;
        int[] first; Matrix4x4[]? deltas; lock (paintGate) { first = meshFirstVertex; deltas = sceneDeltas; }
        gl.GetIntegerv(0x8CA6, out var previousFramebuffer);
        gl.GetIntegerv(0x8B8D, out var previousProgram);
        var clock = DecalTiming ? Stopwatch.StartNew() : null;
        gl.BindFramebuffer(0x8D40, decalOcclusionFramebuffer);
        gl.Viewport(0, 0, DecalOcclusionSide, DecalOcclusionSide);
        gl.UseProgram(decalDepthProgram);
        gl.Enable(0x0B71); gl.DepthFunc(0x0203); gl.DepthMask(1);
        foreach (var key in redraw)
        {
            var pass = wanted[key];
            if (!decalOcclusionTextures.TryGetValue(key, out var texture))
            {
                texture = gl.GenTexture();
                gl.ActiveTexture(0x84C2); gl.BindTexture(0x0DE1, texture);
                // GL_DEPTH_COMPONENT24 / GL_DEPTH_COMPONENT / GL_UNSIGNED_INT; nearest (depth textures are not filterable on ES).
                gl.TexImage2D(0x0DE1, 0, 0x81A6, DecalOcclusionSide, DecalOcclusionSide, 0, 0x1902, 0x1405, 0);
                gl.TexParameteri(0x0DE1, 0x2802, 0x812F); gl.TexParameteri(0x0DE1, 0x2803, 0x812F);
                gl.TexParameteri(0x0DE1, 0x2800, 0x2600); gl.TexParameteri(0x0DE1, 0x2801, 0x2600);
                gl.BindTexture(0x0DE1, 0); gl.ActiveTexture(0x84C0);
                decalOcclusionTextures[key] = texture;
            }
            gl.FramebufferTexture2D(0x8D40, 0x8D00, 0x0DE1, texture, 0);   // GL_DEPTH_ATTACHMENT
            if (gl.CheckFramebufferStatus(0x8D40) != 0x8CD5)
            {
                decalOcclusionUnavailable = true;
                DiagnoseOnce("decal-occlusion", () => "decal occlusion framebuffer incomplete: the projected mask uses the facing test only");
                break;
            }
            gl.ClearDepth(1);
            gl.Clear(0x0100);
            var matrix = pass.WorldToClip;
            gl.UniformMatrix4fv(decalDepthMatrixLocation, 1, false, &matrix);
            foreach (var mesh in pass.Meshes)
                if (mesh >= 0 && mesh + 1 < first.Length && first[mesh + 1] > first[mesh])
                {
                    var moved = BakedTransforms.Of(deltas, mesh);
                    if (!moved.IsIdentity) { var meshMatrix = moved * pass.WorldToClip; gl.UniformMatrix4fv(decalDepthMatrixLocation, 1, false, &meshMatrix); }
                    gl.DrawArrays(0x0004, first[mesh], first[mesh + 1] - first[mesh]);
                    if (!moved.IsIdentity) gl.UniformMatrix4fv(decalDepthMatrixLocation, 1, false, &matrix);
                }
            decalOcclusionTracker.Drawn(key, scene, pass, DecalOcclusionSide);
        }
        gl.FramebufferTexture2D(0x8D40, 0x8D00, 0x0DE1, 0, 0);
        gl.BindFramebuffer(0x8D40, previousFramebuffer);
        gl.Viewport(0, 0, width, height);
        gl.UseProgram(previousProgram);
        if (clock is not null)
        {
            gl.Finish();
            var ms = clock.Elapsed.TotalMilliseconds;
            Diagnostic?.Invoke("decal timing: occlusion maps " + redraw.Count + " drawn in " + ms.ToString("0.00") + " ms (budget 3 ms, CPU wall time with glFinish)");
        }
    }

    private static Stopwatch DecalTimingStart(GlInterface gl) { gl.Finish(); return Stopwatch.StartNew(); }

    /// <summary>The scene draw with the projected mask on, CPU wall time between two glFinish (Avalonia's GL interface has no timer
    /// queries).</summary>
    private void DecalTimingEnd(GlInterface gl, Stopwatch clock)
    {
        gl.Finish();
        Diagnostic?.Invoke("decal timing: scene draw with the projected mask " + clock.Elapsed.TotalMilliseconds.ToString("0.00") + " ms");
    }

    private bool EnsureDecalDepthProgram(GlInterface gl, string prefix)
    {
        if (decalDepthProgram != 0) return true;
        var vertexShader = gl.CreateShader(0x8B31); var fragmentShader = gl.CreateShader(0x8B30);
        try
        {
            var error = gl.CompileShaderAndGetError(vertexShader, prefix + DecalDepthVertex);
            if (string.IsNullOrEmpty(error)) error = gl.CompileShaderAndGetError(fragmentShader, prefix + DecalDepthFragment);
            var built = 0;
            if (string.IsNullOrEmpty(error))
            {
                built = gl.CreateProgram();
                gl.AttachShader(built, vertexShader); gl.AttachShader(built, fragmentShader);
                gl.BindAttribLocationString(built, 0, "position");
                error = gl.LinkProgramAndGetError(built);
            }
            if (!string.IsNullOrEmpty(error))
            {
                if (built != 0) gl.DeleteProgram(built);
                decalOcclusionUnavailable = true;
                DiagnoseOnce("decal-occlusion-shader", () => "decal occlusion shader refused, facing test only: " + error);
                return false;
            }
            decalDepthProgram = built;
            decalDepthMatrixLocation = gl.GetUniformLocationString(built, "decalDepthMatrix");
            decalOcclusionFramebuffer = gl.GenFramebuffer();
            decalOcclusionColor = gl.GenRenderbuffer();
            gl.BindRenderbuffer(0x8D41, decalOcclusionColor);
            gl.RenderbufferStorage(0x8D41, 0x8058, DecalOcclusionSide, DecalOcclusionSide);
            gl.GetIntegerv(0x8CA6, out var previous);
            gl.BindFramebuffer(0x8D40, decalOcclusionFramebuffer);
            gl.FramebufferRenderbuffer(0x8D40, 0x8CE0, 0x8D41, decalOcclusionColor);
            gl.BindFramebuffer(0x8D40, previous);
            return true;
        }
        finally { gl.DeleteShader(vertexShader); gl.DeleteShader(fragmentShader); }
    }

    private unsafe void UniformDecalOcclusion(GlInterface gl, DecalProjectionState state, int mesh)
    {
        if (glUniform1i == null || decalOcclusionLocation < 0) return;
        if (decalOcclusionUnavailable || !state.Occluder.TryGetValue(mesh, out var key) || state.Projection.Occlusion is not { } passes
            || !passes.TryGetValue(key, out var pass) || !decalOcclusionTextures.TryGetValue(key, out var texture))
        { glUniform1i(decalOcclusionLocation, 0); return; }
        glUniform1i(decalOcclusionLocation, pass.Mode);
        var matrix = pass.CardToClip;
        if (decalOcclusionMatrixLocation >= 0) gl.UniformMatrix4fv(decalOcclusionMatrixLocation, 1, false, &matrix);
        if (glUniform4f != null && decalOcclusionParamsLocation >= 0) glUniform4f(decalOcclusionParamsLocation, pass.Params.X, pass.Params.Y, pass.Params.Z, pass.Params.W);
        gl.ActiveTexture(0x84C2); gl.BindTexture(0x0DE1, texture); gl.ActiveTexture(0x84C0);
    }

    private void ReleaseDecalOcclusion(GlInterface? gl)
    {
        if (gl is not null)
        {
            foreach (var t in decalOcclusionTextures.Values) gl.DeleteTexture(t);
            if (decalDepthProgram != 0) gl.DeleteProgram(decalDepthProgram);
            if (decalOcclusionFramebuffer != 0) gl.DeleteFramebuffer(decalOcclusionFramebuffer);
            if (decalOcclusionColor != 0) gl.DeleteRenderbuffer(decalOcclusionColor);
        }
        decalOcclusionTextures.Clear();
        decalOcclusionTracker.Forget();
        decalDepthProgram = decalOcclusionFramebuffer = decalOcclusionColor = 0;
        decalDepthMatrixLocation = -1;
        decalOcclusionUnavailable = false;
    }
}
