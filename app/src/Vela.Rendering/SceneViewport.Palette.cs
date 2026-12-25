using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>Display-only colour override of the Prepare view (0xRRGGBB, null = keep the drawn colour): <paramref name="Slots"/> by
/// <see cref="RenderMesh.MaterialSlot"/> for the meshes, <paramref name="States"/> by paint state for the paint overlays. Applied in
/// the shader per draw range, so a change costs O(meshes + painted groups) uniforms per frame and never rebuilds or re-uploads
/// vertex buffers.</summary>
public sealed record ScenePalette(IReadOnlyList<uint?> Slots, IReadOnlyList<uint?> States);

/// <summary>Live recolouring without rebuilding or re-uploading the scene and overlay vertex buffers, so a big painted model
/// recolours without holding the UI thread.</summary>
public sealed partial class SceneViewport
{
    private ScenePalette? palette;
    private int recolorLocation = -1, recolorColorLocation = -1;
    private PaintOverlayRun[][] overlayRuns = [];

    public ScenePalette? Palette { get { lock (paintGate) return palette; } }

    public void SetPalette(ScenePalette? next)
    {
        lock (paintGate) palette = next;
        RequestNextFrameRendering();
    }

    public uint DisplayedColor(RenderMesh mesh) =>
        OverrideColor(mesh) is { } part ? 0xFF000000 | part
        : (PaintBaseColor ?? SlotOverride(Palette, mesh.MaterialSlot)) is { } rgb ? 0xFF000000 | rgb : mesh.Color;

    public uint? DisplayedStateColor(int state)
    {
        uint[] colors; ScenePalette? current;
        lock (paintGate) { colors = paintColors; current = palette; }
        if (state < 1 || state >= colors.Length) return null;
        return StateOverride(current, state) ?? colors[state];
    }

    private static uint? SlotOverride(ScenePalette? p, int slot) => p is not null && slot >= 0 && slot < p.Slots.Count ? p.Slots[slot] : null;
    private static uint? StateOverride(ScenePalette? p, int state) => p is not null && state >= 0 && state < p.States.Count ? p.States[state] : null;

    private void InitPalette(GlInterface gl)
    {
        recolorLocation = gl.GetUniformLocationString(program, "recolor");
        recolorColorLocation = gl.GetUniformLocationString(program, "recolorColor");
    }

    private Func<int, int, int, IEnumerable<(int Start, int Count, uint? Color)>>? SceneSegments(ScenePalette? p, IReadOnlyList<RenderMesh> meshes)
    {
        var over = MeshOverrides(meshes); var unpainted = PaintBaseColor;
        drawnOverrides = over;
        if (p is null && over is null && unpainted is null) return null;
        return (mesh, start, count) => [(start, count, over is not null && mesh < over.Length && over[mesh] is { } c ? c
            : unpainted ?? (mesh < meshes.Count ? SlotOverride(p, meshes[mesh].MaterialSlot) : null))];
    }

    /// <summary>Per scene mesh: its painted groups, each in the state colour of the palette; a mesh with a per-part override is drawn
    /// flat in that colour.</summary>
    private Func<int, int, int, IEnumerable<(int Start, int Count, uint? Color)>>? OverlaySegments(ScenePalette? p, PaintOverlayRun[][] runs, uint?[]? over = null)
    {
        if (p is null && over is null) return null;
        return (mesh, start, count) => over is not null && mesh < over.Length && over[mesh] is { } c ? [(start, count, (uint?)c)]
            : mesh < runs.Length ? runs[mesh].Select(r => (r.FirstVertex, r.VertexCount, StateOverride(p, r.State)))
            : [(start, count, (uint?)null)];
    }

    /// <summary>Display-only per-part colours (0xRRGGBB by (object, instance, volume) in scene summary indices; instance -1 = every
    /// instance), drawn over the meshes' own and the palette's colours; null: none. O(1): the next frame draws with it.</summary>
    public IReadOnlyDictionary<(int Object, int Instance, int Volume), uint>? MeshColorOverride
    {
        get { lock (paintGate) return meshColorOverride; }
        set { lock (paintGate) meshColorOverride = value; RequestNextFrameRendering(); }
    }
    private IReadOnlyDictionary<(int Object, int Instance, int Volume), uint>? meshColorOverride;
    private uint?[]? drawnOverrides;
    private bool Overridden(int mesh) => drawnOverrides is { } o && mesh < o.Length && o[mesh] is not null;

    public uint? OverrideColor(RenderMesh mesh) => OverrideOf(MeshColorOverride, mesh);

    private static uint? OverrideOf(IReadOnlyDictionary<(int Object, int Instance, int Volume), uint>? colors, RenderMesh mesh) =>
        colors is null ? null
        : colors.TryGetValue((mesh.ObjectIndex, mesh.InstanceIndex, mesh.VolumeIndex), out var c) || colors.TryGetValue((mesh.ObjectIndex, -1, mesh.VolumeIndex), out c) ? c : null;

    private uint?[]? MeshOverrides(IReadOnlyList<RenderMesh> meshes)
    {
        var colors = MeshColorOverride;
        if (colors is null || colors.Count == 0) return null;
        var result = new uint?[meshes.Count];
        for (var m = 0; m < meshes.Count; m++) result[m] = OverrideOf(colors, meshes[m]);
        return result;
    }

    private unsafe void UniformRecolor(uint? color)
    {
        if (glUniform1i == null || recolorLocation < 0) return;
        glUniform1i(recolorLocation, color is null ? 0 : 1);
        if (color is { } c && glUniform3f != null && recolorColorLocation >= 0)
        {
            var shown = SceneGeometry.ForRendering(c);
            glUniform3f(recolorColorLocation, ((shown >> 16) & 255) / 255f, ((shown >> 8) & 255) / 255f, (shown & 255) / 255f);
        }
    }
}
