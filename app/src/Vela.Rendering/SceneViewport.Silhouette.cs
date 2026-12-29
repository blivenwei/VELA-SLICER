using System.Numerics;
using Avalonia.OpenGL;

namespace Vela.Rendering;

/// <summary>
/// The mark of what is selected, after Bambu Studio 2.9.2.62 (GLCanvas3D::_render_silhouette_effect and _composite_silhouette_effect,
/// GLCanvas3D.cpp 12206-12395; silhouette_composite.fs): over the finished scene and in front of everything, so a selected part shows
/// through the model around it, the shape of the selection is filled 40 % with a grey of its colour and has an outline two pixels wide in
/// that colour, white in the prepare view and yellow in the assembly view. The parts keep their own colours.
/// Three steps: the selected meshes drawn flat into a one-channel texture, that texture blurred by a pixel (which widens the shape so
/// that thin letters keep an outline), the result laid over the frame inside the selection's rectangle on the screen.
/// Not with the cut tool, as there (is_allow_show_volume_highlight_outline, GLGizmosManager.cpp 734-740), nor while painting
/// (GLCanvas3D.cpp 9341-9390). A driver that refuses the framebuffer gets the selection brightened instead (uniform "highlight").
/// </summary>
public sealed partial class SceneViewport
{
    internal const float SilhouetteAlpha = .4f;
    /// <summary>How far outside the shape the outline can reach, in pixels: one from the blur, two from the outline's own taps.</summary>
    private const int SilhouetteReach = 3;

    /// <summary>A rectangle of the screen (NDC corners in <c>rect</c>) without vertex data.</summary>
    internal const string SilhouetteQuadVertex = """
        uniform vec4 rect;
        void main() {
            gl_Position = vec4(gl_VertexID % 2 == 0 ? rect.x : rect.z, gl_VertexID < 2 ? rect.y : rect.w, 0.0, 1.0);
        }
        """;

    // Four taps between the pixels read the nine around each: 0 without any of the shape, 1 with nothing but it.
    internal const string SilhouetteBlurFragment = """
        uniform sampler2D shape;
        uniform vec2 texel;
        out vec4 fragmentColor;
        void main() {
            vec2 at = gl_FragCoord.xy;
            fragmentColor = vec4(0.25 * (texture(shape, (at + vec2(-0.5, -0.5)) * texel).r + texture(shape, (at + vec2(0.5, -0.5)) * texel).r
                + texture(shape, (at + vec2(-0.5, 0.5)) * texel).r + texture(shape, (at + vec2(0.5, 0.5)) * texel).r));
        }
        """;

    // The original's kernel, 9 in the middle and -1 around, two pixels apart, on "any of the shape here". Blended with SRC_ALPHA, so the
    // fill counts its alpha twice: 0.16 of the colour and 0.6 of what is there.
    internal const string SilhouetteCompositeFragment = """
        uniform sampler2D shape;
        uniform vec2 texel;
        uniform vec3 color;
        uniform float alpha;
        out vec4 fragmentColor;
        float some(vec2 offset) { return texture(shape, (gl_FragCoord.xy + offset) * texel).r > 0.0 ? 1.0 : 0.0; }
        void main() {
            float middle = texture(shape, gl_FragCoord.xy * texel).r;
            float around = some(vec2(-2.0, 2.0)) + some(vec2(0.0, 2.0)) + some(vec2(2.0, 2.0)) + some(vec2(-2.0, 0.0)) + some(vec2(2.0, 0.0))
                + some(vec2(-2.0, -2.0)) + some(vec2(0.0, -2.0)) + some(vec2(2.0, -2.0));
            float edge = abs((middle > 0.0 ? 9.0 : 0.0) - around);
            if (edge == 0.0) discard;
            fragmentColor = edge == 1.0 && middle > 0.998 ? vec4(color * alpha, alpha) : vec4(color, min(edge * alpha, 1.0));
        }
        """;

    private bool silhouetteHidden, silhouetteUnavailable;
    private int silhouetteProgram, silhouetteMatrixLocation = -1;
    private int silhouetteBlurProgram, silhouetteBlurRect = -1, silhouetteBlurTexel = -1;
    private int silhouetteCompositeProgram, silhouetteCompositeRect = -1, silhouetteCompositeTexel = -1, silhouetteCompositeColor = -1, silhouetteCompositeAlpha = -1;
    private int silhouetteFramebuffer, silhouetteBlurFramebuffer, silhouetteTexture, silhouetteBlurTexture, silhouetteVertexArray, silhouetteWidth, silhouetteHeight;

    /// <summary>The selection is not marked on the model (the cut tool shows the two halves in colours of its own).</summary>
    public bool SilhouetteHidden
    {
        get { lock (paintGate) return silhouetteHidden; }
        set { lock (paintGate) { if (silhouetteHidden == value) return; silhouetteHidden = value; } RequestNextFrameRendering(); }
    }

    /// <summary>What is drawn of the selection: each selected mesh that is shown, with the matrix from the buffer to where it is drawn. The
    /// wipe tower is not among them.</summary>
    internal IReadOnlyList<(int Mesh, Matrix4x4 Buffer, (Vector3 Minimum, Vector3 Maximum) Bounds, Matrix4x4 World)> SilhouetteMeshes()
    {
        var preview = DecalPreviewFrame().Preview;
        lock (paintGate)
        {
            if (silhouetteHidden || selectionPlain) return [];
            var layers = DrawnLayers(); var flags = selectedMeshes; var deltas = sceneDeltas;
            if (layers.Length != flags.Length) return [];
            var meshes = new List<(int, Matrix4x4, (Vector3, Vector3), Matrix4x4)>();
            for (var m = 0; m < flags.Length && m < scene.Count; m++)
            {
                // the assembly view has no volumes that are no model part (GLCanvas3D.cpp 9371, 9414)
                if (!flags[m] || layers[m] == 2 || assemblyView && layers[m] != 0) continue;
                Matrix4x4 world;
                if (preview is not null && preview.Meshes.TryGetValue(m, out var standIn))
                {
                    if (standIn is not { } at) continue;
                    world = at;
                }
                else world = PendingOf(m) * (transformPreviewSelection ? TransformMeshPreview(m) : Matrix4x4.Identity);
                if (moveOffset != Vector3.Zero && m < movingMeshes.Length && movingMeshes[m]) world *= Matrix4x4.CreateTranslation(moveOffset);
                meshes.Add((m, BakedTransforms.Of(deltas, m), m < meshBounds.Length ? meshBounds[m] : (new(float.MaxValue), new(float.MinValue)), world));
            }
            return meshes;
        }
    }

    /// <summary>The rectangle on the screen (NDC: left, bottom, right, top) that holds the boxes, <paramref name="reach"/> pixels wider;
    /// null when none of it is in the view. A box that reaches behind the eye counts as the whole view.</summary>
    internal static Vector4? SilhouetteRect(IEnumerable<(Vector3 Minimum, Vector3 Maximum, Matrix4x4 ToClip)> boxes, int width, int height, int reach)
    {
        Vector2 low = new(float.MaxValue), high = new(float.MinValue);
        foreach (var (minimum, maximum, toClip) in boxes)
        {
            if (minimum.X > maximum.X) continue;
            for (var corner = 0; corner < 8; corner++)
            {
                var at = Vector4.Transform(new Vector4((corner & 1) == 0 ? minimum.X : maximum.X, (corner & 2) == 0 ? minimum.Y : maximum.Y,
                    (corner & 4) == 0 ? minimum.Z : maximum.Z, 1), toClip);
                if (at.W <= 1e-6f) return new(-1, -1, 1, 1);
                var point = new Vector2(at.X, at.Y) / at.W;
                low = Vector2.Min(low, point); high = Vector2.Max(high, point);
            }
        }
        if (low.X > high.X) return null;
        var margin = new Vector2(2f * reach / width, 2f * reach / height);
        low = Vector2.Max(low - margin, -Vector2.One); high = Vector2.Min(high + margin, Vector2.One);
        return low.X < high.X && low.Y < high.Y ? new(low, high.X, high.Y) : null;
    }

    /// <summary>Over the scene in <paramref name="target"/>, before the frame and the handles of the tools.</summary>
    private unsafe void RenderSilhouette(GlInterface gl, Matrix4x4 matrix, int target, int width, int height)
    {
        if (silhouetteUnavailable) return;
        var meshes = SilhouetteMeshes();
        TowerShape? tower = null; Vector3 towerAt = default; int[] first;
        lock (paintGate)
        {
            first = meshFirstVertex;
            if (towerSelected && WipeTowersDrawn && towerIndex >= 0 && towerIndex < towerShapes.Length && !silhouetteHidden && !selectionPlain) (tower, towerAt) = (towerShapes[towerIndex], towerOffset);
        }
        if (meshes.Count == 0 && tower is null) return;
        var towerMatrix = Matrix4x4.CreateTranslation(towerAt) * matrix;
        var boxes = meshes.Select(m => (m.Bounds.Minimum, m.Bounds.Maximum, m.World * matrix));
        if (tower is not null && WipeTowerBounds is { } box) boxes = boxes.Append((box.Minimum, box.Maximum, matrix));
        if (SilhouetteRect(boxes, width, height, SilhouetteReach + 1) is not { } rect || !EnsureSilhouette(gl, target, width, height)) return;

        gl.Disable(0x0B71); gl.Disable(0x0BE2);
        gl.ClearColor(0, 0, 0, 0);
        gl.BindFramebuffer(0x8D40, silhouetteFramebuffer);
        gl.Clear(0x4000);
        gl.UseProgram(silhouetteProgram);
        gl.BindVertexArray(vertexArray);
        gl.BindBuffer(0x8892, vertexBuffer);
        BindPackedSceneLayout(gl);
        foreach (var (mesh, buffer, _, world) in meshes)
        {
            if (mesh + 1 >= first.Length || first[mesh + 1] <= first[mesh]) continue;
            var draw = buffer * world * matrix;
            gl.UniformMatrix4fv(silhouetteMatrixLocation, 1, false, &draw);
            gl.DrawArrays(0x0004, first[mesh], first[mesh + 1] - first[mesh]);
        }
        if (tower is { } shape && towerVertexArray != 0 && shape.First + shape.Count <= towerVertexCount)
        {
            gl.BindVertexArray(towerVertexArray);
            gl.UniformMatrix4fv(silhouetteMatrixLocation, 1, false, &towerMatrix);
            gl.DrawArrays(0x0004, shape.First, shape.Count);
        }

        gl.BindVertexArray(silhouetteVertexArray);
        gl.ActiveTexture(0x84C0);
        gl.BindFramebuffer(0x8D40, silhouetteBlurFramebuffer);
        gl.Clear(0x4000);
        gl.UseProgram(silhouetteBlurProgram);
        gl.BindTexture(0x0DE1, silhouetteTexture);
        glUniform4f(silhouetteBlurRect, rect.X, rect.Y, rect.Z, rect.W);
        glUniform2f(silhouetteBlurTexel, 1f / width, 1f / height);
        gl.DrawArrays(0x0005, 0, 4);

        gl.BindFramebuffer(0x8D40, target);
        gl.UseProgram(silhouetteCompositeProgram);
        gl.BindTexture(0x0DE1, silhouetteBlurTexture);
        glUniform4f(silhouetteCompositeRect, rect.X, rect.Y, rect.Z, rect.W);
        glUniform2f(silhouetteCompositeTexel, 1f / width, 1f / height);
        glUniform3f(silhouetteCompositeColor, 1, 1, assemblyView ? 0 : 1);
        glUniform1f(silhouetteCompositeAlpha, SilhouetteAlpha);
        gl.Enable(0x0BE2); glBlendFunc(0x0302, 0x0303);
        gl.DrawArrays(0x0005, 0, 4);
        gl.Disable(0x0BE2);
        gl.BindTexture(0x0DE1, 0);
        gl.Enable(0x0B71);
        DiagnoseOnce("silhouette", () => "selection outline drawn: " + meshes.Count + " meshes, " + GlError(gl));
    }

    private unsafe bool EnsureSilhouette(GlInterface gl, int target, int width, int height)
    {
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        if (glBlendFunc == null || glUniform1f == null || glUniform2f == null || glUniform3f == null || glUniform4f == null)
            return SilhouetteRefused(gl, target, "an entry point is missing");
        if (silhouetteProgram == 0)
        {
            var error = "";
            silhouetteProgram = SilhouetteShader(gl, DecalDepthVertex, DecalDepthFragment, ref error);
            silhouetteBlurProgram = SilhouetteShader(gl, SilhouetteQuadVertex, SilhouetteBlurFragment, ref error);
            silhouetteCompositeProgram = SilhouetteShader(gl, SilhouetteQuadVertex, SilhouetteCompositeFragment, ref error);
            if (error.Length > 0) return SilhouetteRefused(gl, target, error);
            silhouetteMatrixLocation = gl.GetUniformLocationString(silhouetteProgram, "decalDepthMatrix");
            silhouetteBlurRect = gl.GetUniformLocationString(silhouetteBlurProgram, "rect");
            silhouetteBlurTexel = gl.GetUniformLocationString(silhouetteBlurProgram, "texel");
            silhouetteCompositeRect = gl.GetUniformLocationString(silhouetteCompositeProgram, "rect");
            silhouetteCompositeTexel = gl.GetUniformLocationString(silhouetteCompositeProgram, "texel");
            silhouetteCompositeColor = gl.GetUniformLocationString(silhouetteCompositeProgram, "color");
            silhouetteCompositeAlpha = gl.GetUniformLocationString(silhouetteCompositeProgram, "alpha");
            silhouetteVertexArray = gl.GenVertexArray();
            silhouetteFramebuffer = gl.GenFramebuffer(); silhouetteBlurFramebuffer = gl.GenFramebuffer();
        }
        if (silhouetteWidth == width && silhouetteHeight == height) return true;
        gl.ActiveTexture(0x84C0);
        foreach (var (framebuffer, blurred) in new[] { (silhouetteFramebuffer, false), (silhouetteBlurFramebuffer, true) })
        {
            ref var texture = ref blurred ? ref silhouetteBlurTexture : ref silhouetteTexture;
            if (texture == 0) texture = gl.GenTexture();
            gl.BindTexture(0x0DE1, texture);
            gl.TexImage2D(0x0DE1, 0, 0x8229, width, height, 0, 0x1903, 0x1401, 0);   // GL_R8 / GL_RED / GL_UNSIGNED_BYTE
            gl.TexParameteri(0x0DE1, 0x2802, 0x812F); gl.TexParameteri(0x0DE1, 0x2803, 0x812F);   // clamped to the edge, linear
            gl.TexParameteri(0x0DE1, 0x2800, 0x2601); gl.TexParameteri(0x0DE1, 0x2801, 0x2601);
            gl.BindFramebuffer(0x8D40, framebuffer);
            gl.FramebufferTexture2D(0x8D40, 0x8CE0, 0x0DE1, texture, 0);
            var status = gl.CheckFramebufferStatus(0x8D40);
            if (status != 0x8CD5) return SilhouetteRefused(gl, target, "framebuffer incomplete, status 0x" + status.ToString("X4"));
        }
        gl.BindTexture(0x0DE1, 0);
        (silhouetteWidth, silhouetteHeight) = (width, height);
        return true;
    }

    private int SilhouetteShader(GlInterface gl, string vertex, string fragment, ref string error)
    {
        if (error.Length > 0) return 0;
        var vertexShader = gl.CreateShader(0x8B31); var fragmentShader = gl.CreateShader(0x8B30);
        try
        {
            error = gl.CompileShaderAndGetError(vertexShader, shaderPrefix + vertex) ?? "";
            if (error.Length == 0) error = gl.CompileShaderAndGetError(fragmentShader, shaderPrefix + fragment) ?? "";
            if (error.Length > 0) return 0;
            var built = gl.CreateProgram();
            gl.AttachShader(built, vertexShader); gl.AttachShader(built, fragmentShader);
            gl.BindAttribLocationString(built, 0, "position");
            error = gl.LinkProgramAndGetError(built) ?? "";
            if (error.Length == 0) return built;
            gl.DeleteProgram(built);
            return 0;
        }
        finally { gl.DeleteShader(vertexShader); gl.DeleteShader(fragmentShader); }
    }

    /// <summary>The selection is brightened from the next frame on.</summary>
    private bool SilhouetteRefused(GlInterface gl, int target, string reason)
    {
        ReleaseSilhouette(gl);
        silhouetteUnavailable = true;
        gl.BindFramebuffer(0x8D40, target);
        gl.Enable(0x0B71);
        DiagnoseOnce("silhouette", () => "selection outline refused, the selection is brightened instead: " + reason);
        Avalonia.Threading.Dispatcher.UIThread.Post(RequestNextFrameRendering);
        return false;
    }

    private void ReleaseSilhouette(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (silhouetteTexture != 0) gl.DeleteTexture(silhouetteTexture);
            if (silhouetteBlurTexture != 0) gl.DeleteTexture(silhouetteBlurTexture);
            if (silhouetteFramebuffer != 0) gl.DeleteFramebuffer(silhouetteFramebuffer);
            if (silhouetteBlurFramebuffer != 0) gl.DeleteFramebuffer(silhouetteBlurFramebuffer);
            if (silhouetteVertexArray != 0) gl.DeleteVertexArray(silhouetteVertexArray);
            if (silhouetteProgram != 0) gl.DeleteProgram(silhouetteProgram);
            if (silhouetteBlurProgram != 0) gl.DeleteProgram(silhouetteBlurProgram);
            if (silhouetteCompositeProgram != 0) gl.DeleteProgram(silhouetteCompositeProgram);
        }
        silhouetteTexture = silhouetteBlurTexture = silhouetteFramebuffer = silhouetteBlurFramebuffer = silhouetteVertexArray = 0;
        silhouetteProgram = silhouetteBlurProgram = silhouetteCompositeProgram = silhouetteWidth = silhouetteHeight = 0;
        silhouetteMatrixLocation = silhouetteBlurRect = silhouetteBlurTexel = -1;
        silhouetteCompositeRect = silhouetteCompositeTexel = silhouetteCompositeColor = silhouetteCompositeAlpha = -1;
        silhouetteUnavailable = false;
    }
}
