using System.Numerics;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>The projected mask of the text and shapes tool for the meshes it is drawn on. Shared values once; per mesh the world
/// → card matrix W_i (System.Numerics form) and the matrix taking world normals to card space (the inverse transpose of W_i's
/// linear part, in its upper 3x3).</summary>
public sealed record DecalProjection(IReadOnlyDictionary<int, (Matrix4x4 WorldToCard, Matrix4x4 NormalToCard)> Meshes, bool Perspective, float EyeDistance,
    Vector4 InverseLinear, Vector2 Offset, Vector4 MaskBox, uint Color)
{
    public DecalRelief? Relief { get; init; }
    /// <summary>Per instance (any key) the occlusion depth map: the first surface only. Null or a mesh not listed in any entry: facing
    /// test only.</summary>
    public IReadOnlyDictionary<int, DecalOcclusionPass>? Occlusion { get; init; }
}

/// <summary><paramref name="Kind"/> 0 flat colour (paint, inlay), 1 raised, 2 engraved; <paramref name="Profile"/> 0 straight, 1
/// chamfer, 2 round; <paramref name="Width"/> / <paramref name="Height"/> the profile width and relief height (mm, shading only);
/// <paramref name="PlateColor"/> the plate's 0xRRGGBB (tinted where the field's second channel is inside).</summary>
public sealed record DecalRelief(int Kind, int Profile, float Width, float Height, uint? PlateColor);

/// <summary>One instance's occlusion depth map: its host meshes drawn with <paramref name="WorldToClip"/> into the map; fragments
/// use <paramref name="CardToClip"/>. <paramref name="Mode"/> 1 parallel, 2 perspective; <paramref name="Params"/> (x, y,
/// tolerance mm, eye distance) as Vela.Application.Decals.DecalOcclusionView.</summary>
public sealed record DecalOcclusionPass(IReadOnlyList<int> Meshes, Matrix4x4 WorldToClip, Matrix4x4 CardToClip, int Mode, Vector4 Params);

/// <summary>Decal editing preview: per-mesh matrices and a colour for the grey stand-in (a null matrix hides the mesh), and the
/// projected text mask on the host meshes. Both are drawn by the scene program in <see cref="DrawRanges"/>: no extra scene pass, no
/// buffer rebuild (occlusion depth maps are their own small pass). Picking is not affected: the picker uses the published
/// world-space meshes.</summary>
public sealed partial class SceneViewport
{
    /// <summary>False uploads the distance field as an 8-bit coverage mask.</summary>
    internal const bool DecalDistanceFieldEnabled = true;

    private sealed record MeshPreviewState(IReadOnlyList<RenderMesh> Scene, IReadOnlyDictionary<int, Matrix4x4?> Meshes, uint Color);
    private sealed record DecalProjectionState(IReadOnlyList<RenderMesh> Scene, DecalProjection Projection)
    {
        public IReadOnlyDictionary<int, int> Occluder { get; } = Occluders(Projection);
        private static Dictionary<int, int> Occluders(DecalProjection p)
        {
            var map = new Dictionary<int, int>();
            if (p.Occlusion is { } passes) foreach (var (key, pass) in passes) foreach (var mesh in pass.Meshes) map[mesh] = key;
            return map;
        }
    }
    /// <summary>The mask: 8-bit coverage (<see cref="Bytes"/>) or the signed distance field (<see cref="Field"/>, mm,
    /// <see cref="Channels"/> per texel); <see cref="Texel"/> mm per texel.</summary>
    private sealed record DecalMaskPixels(byte[]? Bytes, Half[]? Field, int Channels, int Width, int Height, float Texel);

    private volatile bool decalProjectionAvailable = true;
    /// <summary>False when this driver refused the preview part of the scene shaders: the scene is drawn without it and the projected
    /// mask is unavailable (the grey stand-in still is).</summary>
    public bool DecalProjectionAvailable => decalProjectionAvailable;
    private MeshPreviewState? meshPreview;
    private DecalProjectionState? decalProjection;
    private DecalMaskPixels? decalMaskPixels;
    private bool decalMaskDirty;
    private int decalMaskTexture;
    private int decalMaskKind;
    private float decalMaskTexel;
    private bool decalMaskPlate;
    private volatile bool decalFieldRefused;
    private int decalModeLocation = -1, decalWorldToCardLocation = -1, decalNormalToCardLocation = -1, decalEyeLocation = -1, decalInverseLinearLocation = -1,
        decalOffsetLocation = -1, decalMaskBoxLocation = -1, decalColorLocation = -1, decalMaskLocation = -1;
    private int decalMaskKindLocation = -1, decalTexelLocation = -1, decalReliefLocation = -1, decalProfileLocation = -1, decalWidthLocation = -1,
        decalHeightLocation = -1, decalPlateLocation = -1, decalPlateColorLocation = -1, decalOcclusionLocation = -1, decalOcclusionMatrixLocation = -1,
        decalOcclusionParamsLocation = -1, decalOcclusionDepthLocation = -1;

    /// <summary>Per scene mesh (index into <see cref="SceneMeshes"/>): draw it with this world matrix in <paramref name="color"/>
    /// (0xRRGGBB), or not at all (null value). Valid for the current scene only: a new scene drops it.</summary>
    public void SetMeshPreview(IReadOnlyDictionary<int, Matrix4x4?>? perMesh, uint? color)
    {
        lock (paintGate) meshPreview = perMesh is { Count: > 0 } ? new(scene, perMesh, color ?? 0xA0A4A8) : null;
        RequestNextFrameRendering();
    }

    public void SetDecalProjection(DecalProjection? projection)
    {
        lock (paintGate) decalProjection = projection is { Meshes.Count: > 0 } ? new(scene, projection) : null;
        RequestNextFrameRendering();
    }

    /// <summary>The single-channel 8-bit mask (row 0 at the top); <paramref name="width"/> a multiple of 4; <paramref name="texel"/> mm
    /// per texel (0: unknown, no relief). Null clears. Uploaded on the next frame.</summary>
    public void SetDecalMask(byte[]? pixels, int width, int height, float texel = 0)
    {
        if (pixels is not null && (width <= 0 || height <= 0 || width % 4 != 0 || pixels.Length != width * height))
            throw new ArgumentException("The decal mask must be width x height bytes with the width a multiple of 4.", nameof(pixels));
        lock (paintGate) { decalMaskPixels = pixels is null ? null : new(pixels, null, 1, width, height, texel); decalMaskDirty = true; }
        RequestNextFrameRendering();
    }

    /// <summary>The signed distance field: <paramref name="channels"/> (1, or 2 with the plate) half floats per texel, mm, positive
    /// inside, row 0 at the top; <paramref name="width"/> a multiple of 4. Null clears.</summary>
    public void SetDecalField(Half[]? texels, int channels, int width, int height, float texel)
    {
        if (texels is not null && (channels is not (1 or 2) || width <= 0 || height <= 0 || width % 4 != 0 || texels.Length != width * height * channels || !(texel > 0)))
            throw new ArgumentException("The decal field must be width x height x channels half floats with the width a multiple of 4.", nameof(texels));
        lock (paintGate) { decalMaskPixels = texels is null ? null : new(null, texels, channels, width, height, texel); decalMaskDirty = true; }
        RequestNextFrameRendering();
    }

    public int MeshPreviewCount { get { lock (paintGate) return meshPreview is { } p && ReferenceEquals(p.Scene, scene) ? p.Meshes.Count : 0; } }
    public int DecalProjectionCount { get { lock (paintGate) return decalProjection is { } p && ReferenceEquals(p.Scene, scene) && decalMaskPixels is not null ? p.Projection.Meshes.Count : 0; } }
    public string? DecalMaskSet { get { lock (paintGate) return decalMaskPixels is null ? null : decalMaskPixels.Field is not null ? "field" : "coverage"; } }
    public DecalProjection? DecalProjectionSet { get { lock (paintGate) return decalProjection?.Projection; } }

    private void InitDecalPreview(GlInterface gl)
    {
        int L(string name) => gl.GetUniformLocationString(program, name);
        decalModeLocation = L("decalMode");
        decalWorldToCardLocation = L("decalWorldToCard");
        decalNormalToCardLocation = L("decalNormalToCard");
        decalEyeLocation = L("decalEye");
        decalInverseLinearLocation = L("decalInverseLinear");
        decalOffsetLocation = L("decalOffset");
        decalMaskBoxLocation = L("decalMaskBox");
        decalColorLocation = L("decalColor");
        decalMaskLocation = L("decalMask");
        decalMaskKindLocation = L("decalMaskKind");
        decalTexelLocation = L("decalTexel");
        decalReliefLocation = L("decalRelief");
        decalProfileLocation = L("decalProfile");
        decalWidthLocation = L("decalWidth");
        decalHeightLocation = L("decalHeight");
        decalPlateLocation = L("decalPlate");
        decalPlateColorLocation = L("decalPlateColor");
        decalOcclusionLocation = L("decalOcclusion");
        decalOcclusionMatrixLocation = L("decalOcclusionMatrix");
        decalOcclusionParamsLocation = L("decalOcclusionParams");
        decalOcclusionDepthLocation = L("decalOcclusionDepth");
        lock (paintGate) decalMaskDirty = true;
    }

    private (MeshPreviewState? Preview, DecalProjectionState? Projection) DecalPreviewFrame()
    {
        lock (paintGate)
        {
            var preview = meshPreview is { } p && ReferenceEquals(p.Scene, scene) ? p : null;
            var projection = decalProjectionAvailable && decalProjection is { } d && ReferenceEquals(d.Scene, scene) && decalMaskPixels is not null && decalMaskTexture != 0 ? d : null;
            return (preview, projection);
        }
    }

    /// <summary>Uploads a changed mask (texture unit 1, the bed logo uses unit 0) and sets the frame-wide uniforms. A field goes up as
    /// RG16F / R16F; a driver that refuses half floats gets the 8-bit coverage of the field and keeps it for the rest of the context.</summary>
    private unsafe void PrepareDecalPreview(GlInterface gl)
    {
        DecalMaskPixels? mask; bool upload;
        lock (paintGate) { mask = decalMaskPixels; upload = decalMaskDirty; decalMaskDirty = false; }
        // Without the preview shaders the uniform locations are -1 (every set below is a no-op) and no texture is made.
        if (!decalProjectionAvailable) mask = null;
        if (upload)
        {
            if (decalMaskTexture != 0) { gl.DeleteTexture(decalMaskTexture); decalMaskTexture = 0; }
            if (mask is not null)
            {
                decalMaskTexture = gl.GenTexture();
                gl.ActiveTexture(0x84C1); gl.BindTexture(0x0DE1, decalMaskTexture);
                decalMaskTexel = mask.Texel; decalMaskPlate = false;
                var field = mask.Field is not null && DecalDistanceFieldEnabled && !decalFieldRefused;
                if (field)
                {
                    while (gl.GetError() != 0) { }
                    fixed (Half* texels = mask.Field)
                        gl.TexImage2D(0x0DE1, 0, mask.Channels == 2 ? 0x822F : 0x822D, mask.Width, mask.Height, 0, mask.Channels == 2 ? 0x8227 : 0x1903, 0x140B, (nint)texels);
                    var error = gl.GetError();
                    if (error != 0)
                    {
                        decalFieldRefused = true; field = false;
                        DiagnoseOnce("decal-field", () => "decal distance field texture refused (0x" + error.ToString("X4") + "): the mask goes up as 8-bit coverage");
                    }
                    else decalMaskPlate = mask.Channels == 2;
                }
                if (!field)
                {
                    var bytes = mask.Bytes ?? Coverage(mask);
                    fixed (byte* pixels = bytes) gl.TexImage2D(0x0DE1, 0, 0x8229, mask.Width, mask.Height, 0, 0x1903, 0x1401, (nint)pixels);
                }
                decalMaskKind = field ? 1 : 0;
                gl.TexParameteri(0x0DE1, 0x2802, 0x812F); gl.TexParameteri(0x0DE1, 0x2803, 0x812F);
                gl.TexParameteri(0x0DE1, 0x2800, 0x2601); gl.TexParameteri(0x0DE1, 0x2801, 0x2601);
                gl.BindTexture(0x0DE1, 0);
                gl.ActiveTexture(0x84C0);
            }
        }
        if (glUniform1i != null)
        {
            if (decalModeLocation >= 0) glUniform1i(decalModeLocation, 0);
            if (decalMaskLocation >= 0) glUniform1i(decalMaskLocation, 1);
            if (decalOcclusionDepthLocation >= 0) glUniform1i(decalOcclusionDepthLocation, 2);
            if (decalMaskKindLocation >= 0) glUniform1i(decalMaskKindLocation, decalMaskKind);
            if (decalPlateLocation >= 0) glUniform1i(decalPlateLocation, decalMaskPlate ? 1 : 0);
            if (decalOcclusionLocation >= 0) glUniform1i(decalOcclusionLocation, 0);
        }
        if (glUniform1f != null && decalTexelLocation >= 0) glUniform1f(decalTexelLocation, decalMaskTexel > 0 ? decalMaskTexel : 0.05f);
        if (decalMaskTexture != 0) { gl.ActiveTexture(0x84C1); gl.BindTexture(0x0DE1, decalMaskTexture); gl.ActiveTexture(0x84C0); }
    }

    private static byte[] Coverage(DecalMaskPixels mask)
    {
        var bytes = new byte[mask.Width * mask.Height];
        var t = mask.Texel > 0 ? mask.Texel : 0.05f;
        for (var k = 0; k < bytes.Length; k++) bytes[k] = (byte)Math.Round(255 * Math.Clamp(0.5 + (float)mask.Field![k * mask.Channels] / t, 0, 1));
        return bytes;
    }

    private unsafe void UniformDecalProjection(GlInterface gl, DecalProjectionState? state, int mesh)
    {
        if (glUniform1i == null || decalModeLocation < 0) return;
        var shared = state?.Projection;
        if (shared is null || !shared.Meshes.TryGetValue(mesh, out var m)) { glUniform1i(decalModeLocation, 0); return; }
        glUniform1i(decalModeLocation, shared.Perspective ? 2 : 1);
        var worldToCard = m.WorldToCard; var normalToCard = m.NormalToCard;
        if (decalWorldToCardLocation >= 0) gl.UniformMatrix4fv(decalWorldToCardLocation, 1, false, &worldToCard);
        if (decalNormalToCardLocation >= 0) gl.UniformMatrix4fv(decalNormalToCardLocation, 1, false, &normalToCard);
        if (glUniform1f != null && decalEyeLocation >= 0) glUniform1f(decalEyeLocation, shared.EyeDistance);
        if (glUniform4f != null)
        {
            if (decalInverseLinearLocation >= 0) glUniform4f(decalInverseLinearLocation, shared.InverseLinear.X, shared.InverseLinear.Y, shared.InverseLinear.Z, shared.InverseLinear.W);
            if (decalMaskBoxLocation >= 0) glUniform4f(decalMaskBoxLocation, shared.MaskBox.X, shared.MaskBox.Y, shared.MaskBox.Z, shared.MaskBox.W);
        }
        if (glUniform2f != null && decalOffsetLocation >= 0) glUniform2f(decalOffsetLocation, shared.Offset.X, shared.Offset.Y);
        if (glUniform3f != null && decalColorLocation >= 0)
        {
            var c = SceneGeometry.ForRendering(shared.Color);
            glUniform3f(decalColorLocation, ((c >> 16) & 255) / 255f, ((c >> 8) & 255) / 255f, (c & 255) / 255f);
        }
        var relief = shared.Relief;
        var kind = relief is null || decalMaskKind == 0 && !(decalMaskTexel > 0) ? 0 : relief.Kind;
        glUniform1i(decalReliefLocation, kind);
        if (relief is not null)
        {
            if (decalProfileLocation >= 0) glUniform1i(decalProfileLocation, relief.Profile);
            if (glUniform1f != null)
            {
                if (decalWidthLocation >= 0) glUniform1f(decalWidthLocation, relief.Width);
                if (decalHeightLocation >= 0) glUniform1f(decalHeightLocation, relief.Height);
            }
            if (glUniform3f != null && decalPlateColorLocation >= 0)
            {
                var c = SceneGeometry.ForRendering(relief.PlateColor ?? shared.Color);
                glUniform3f(decalPlateColorLocation, ((c >> 16) & 255) / 255f, ((c >> 8) & 255) / 255f, (c & 255) / 255f);
            }
        }
        if (decalPlateLocation >= 0) glUniform1i(decalPlateLocation, decalMaskPlate && relief?.PlateColor is not null ? 1 : 0);
        UniformDecalOcclusion(gl, state!, mesh);
    }

    private unsafe void UniformMeshMatrix(GlInterface gl, Matrix4x4 matrix)
    {
        if (transformPreviewLocation < 0) transformPreviewLocation = gl.GetUniformLocationString(program, "transformPreview");
        if (transformPreviewLocation >= 0) gl.UniformMatrix4fv(transformPreviewLocation, 1, false, &matrix);
    }

    private void ReleaseDecalPreview(GlInterface? gl)
    {
        if (gl is not null && decalMaskTexture != 0) gl.DeleteTexture(decalMaskTexture);
        decalMaskTexture = 0;
        decalModeLocation = decalWorldToCardLocation = decalNormalToCardLocation = decalEyeLocation = decalInverseLinearLocation = -1;
        decalOffsetLocation = decalMaskBoxLocation = decalColorLocation = decalMaskLocation = -1;
        decalMaskKindLocation = decalTexelLocation = decalReliefLocation = decalProfileLocation = decalWidthLocation = decalHeightLocation = -1;
        decalPlateLocation = decalPlateColorLocation = decalOcclusionLocation = decalOcclusionMatrixLocation = decalOcclusionParamsLocation = decalOcclusionDepthLocation = -1;
        decalFieldRefused = false;
        ReleaseDecalOcclusion(gl);
        lock (paintGate) decalMaskDirty = true;
    }
}
