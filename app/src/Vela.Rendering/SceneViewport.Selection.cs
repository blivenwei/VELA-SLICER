using System.Numerics;
using Avalonia.OpenGL;
using Vela.Contracts;

namespace Vela.Rendering;

// Selection drawing: the outline and fill over the scene (SceneViewport.Silhouette.cs), and white corner brackets around the selection's
// box, three segments per corner, each 0.2 of the box size long. A selected volume keeps its colour; only where the outline cannot be
// drawn is it brightened, in HSL lightness by 0.25 (the scene shader does it per draw range, uniform "highlight").
// A selected volume wins the depth test over coplanar faces of other volumes. Bambu / Orca draw selected volumes first with GL_LESS,
// which keeps exact ties only; rounding noise of coplanar triangles still shows as stripes. Here the selected ranges are drawn with a
// small polygon offset toward the viewer (SelectedLift) (known difference: Bambu leaves the stripes).
public sealed partial class SceneViewport
{
    private static readonly Vector3 SelectionBoxColor = new(1, 1, 1);
    /// <summary>glPolygonOffset added to selected ranges (factor, units): toward the viewer, by less than the paint overlays' own (-1, -2).</summary>
    internal static readonly (float Factor, float Units) SelectedLift = (-1, -1);
    private bool[] selectedMeshes = [];
    private int[] meshFirstVertex = [], overlayFirstVertex = [];
    private float[] selectionLines = [];
    private bool selectionLinesDirty = true;
    private int selectionVertexArray, selectionVertexBuffer, selectionLineVertices, highlightLocation = -1;
    private unsafe delegate* unmanaged<int, int, void> glUniform1i;

    public int SelectedMeshCount { get { lock (paintGate) return selectedMeshes.Count(x => x); } }
    public IReadOnlyList<RenderMesh> SceneMeshes => scene;
    public CameraBounds? SelectionBounds { get; private set; }

    public void SetSelection(Func<RenderMesh, bool>? isSelected)
    {
        var current = scene;
        var flags = new bool[current.Count];
        for (var m = 0; m < current.Count; m++)
            if (isSelected is not null && isSelected(current[m])) flags[m] = true;
        bool changed, draggedOther;
        lock (paintGate)
        {
            changed = !selectedMeshes.SequenceEqual(flags);
            // A drag moves the meshes it started with: a selection that changes under it ends it, so the release never commits another
            // selection's move.
            draggedOther = moveArmed && moved && !towerMove && movingMeshes.Length == flags.Length && !movingMeshes.SequenceEqual(flags);
        }
        if (changed) CancelTransformGizmo();
        if (draggedOther) EndMove();
        lock (paintGate) selectedMeshes = flags;
        // The box comes from what is drawn: each mesh's world bounds through its pending matrix, with the drag offset when dragged.
        RefreshSelectionLines();
        RequestNextFrameRendering();
    }

    private static float[] CornerBrackets(Vector3 min, Vector3 max)
    {
        var size = (max - min) * .2f;
        var lines = new List<float>(8 * 3 * 2 * 6);
        foreach (var x in new[] { min.X, max.X })
        foreach (var y in new[] { min.Y, max.Y })
        foreach (var z in new[] { min.Z, max.Z })
        {
            var corner = new Vector3(x, y, z);
            var inward = new Vector3(x == min.X ? size.X : -size.X, y == min.Y ? size.Y : -size.Y, z == min.Z ? size.Z : -size.Z);
            Segment(corner, corner + new Vector3(inward.X, 0, 0));
            Segment(corner, corner + new Vector3(0, inward.Y, 0));
            Segment(corner, corner + new Vector3(0, 0, inward.Z));
        }
        return lines.ToArray();
        void Segment(Vector3 a, Vector3 b)
        {
            lines.Add(a.X); lines.Add(a.Y); lines.Add(a.Z); lines.Add(SelectionBoxColor.X); lines.Add(SelectionBoxColor.Y); lines.Add(SelectionBoxColor.Z);
            lines.Add(b.X); lines.Add(b.Y); lines.Add(b.Z); lines.Add(SelectionBoxColor.X); lines.Add(SelectionBoxColor.Y); lines.Add(SelectionBoxColor.Z);
        }
    }

    private void DrawSceneRanges(GlInterface gl, IReadOnlyList<RenderMesh> meshes)
    {
        int[] first; ScenePalette? shown; Matrix4x4[]? deltas; lock (paintGate) { first = meshFirstVertex; shown = palette; deltas = sceneDeltas; }
        DrawRanges(gl, first, vertexCount, SceneSegments(shown, meshes), deltas, baseOffset: null);
    }

    /// <summary>The polygon offset of one range: <paramref name="baseOffset"/> (null: none), plus SelectedLift when <paramref
    /// name="selected"/>.</summary>
    private unsafe void SetRangeOffset(GlInterface gl, (float Factor, float Units)? baseOffset, bool selected)
    {
        if (glPolygonOffset == null) return;
        var (factor, units) = RangeOffset(baseOffset, selected);
        if (factor == 0 && units == 0) { glPolygonOffset(0, 0); gl.Disable(0x8037); }
        else { gl.Enable(0x8037); glPolygonOffset(factor, units); }
    }

    internal static (float Factor, float Units) RangeOffset((float Factor, float Units)? baseOffset, bool selected) =>
        ((baseOffset?.Factor ?? 0) + (selected ? SelectedLift.Factor : 0), (baseOffset?.Units ?? 0) + (selected ? SelectedLift.Units : 0));

    /// <summary>A buffer laid out per scene mesh (<paramref name="first"/>: each mesh's first vertex, then the end) in runs of equally drawn
    /// meshes: selected runs displaced while dragged (and brightened without the outline), runs partly outside the print volume shaded; the
    /// scene and the paint overlays alike. With <paramref name="segments"/> each mesh range draws as its segments (mesh, start, count -> start, count, override
    /// colour; null keeps the buffer's colour). <paramref name="deltas"/>: per mesh the matrix from the buffer's world to the current one
    /// (BakedTransforms), applied before the pending matrix and the handle preview. <paramref name="baseOffset"/>: the caller's polygon
    /// offset, in effect again on return; the selected ranges add SelectedLift to it.</summary>
    private unsafe void DrawRanges(GlInterface gl, int[] first, int total, Func<int, int, int, IEnumerable<(int Start, int Count, uint? Color)>>? segments,
        Matrix4x4[]? deltas, (float Factor, float Units)? baseOffset)
    {
        bool[] flags, movingFlags; byte[] partly, layers; Vector3 offset; bool plain; var brighten = silhouetteUnavailable;
        lock (paintGate) { flags = selectedMeshes; movingFlags = movingMeshes; partly = meshPartlyInside; offset = moveOffset; layers = DrawnLayers(); plain = selectionPlain; }
        // Modifier-like volumes (layer 1) draw later in the transparent pass, hidden ones (2) not at all.
        var layered = layers.Length == flags.Length && layers.Any(x => x != 0);
        var vertexCount = total;
        if (glUniform1i == null) glUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
        if (glUniform1i == null) highlightLocation = -1;
        var moving = offset != Vector3.Zero;
        int Kind(int mesh) => (flags[mesh] ? 1 : 0) | (mesh < partly.Length && partly[mesh] != 0 ? 2 : 0)
            | (moving && mesh < movingFlags.Length && movingFlags[mesh] ? 4 : 0) | (layered && layers[mesh] != 0 ? 8 : 0);
        // The decal preview draws per mesh: a stand-in matrix and grey, a hidden mesh, the projected mask.
        var (preview, projection) = DecalPreviewFrame();
        var pendingDraw = pendingMatrices is { } pendingNow && pendingNow.Length == flags.Length || deltas is not null && deltas.Length == flags.Length
            || transformMeshPreviews is { } perInstance && perInstance.Length == flags.Length;
        if ((segments is not null || preview is not null || projection is not null || pendingDraw) && glUniform1i != null && recolorLocation >= 0 && first.Length == flags.Length + 1)
        {
            for (var mesh = 0; mesh < flags.Length; mesh++)
            {
                var start = first[mesh]; var count = first[mesh + 1] - start;
                if (count <= 0 || layered && layers[mesh] != 0) continue;
                Matrix4x4? standIn = null;
                if (preview is not null && preview.Meshes.TryGetValue(mesh, out var previewMatrix))
                {
                    if (previewMatrix is null) continue;   // hidden: only the projected mask shows the change
                    standIn = previewMatrix;
                }
                var kind = Kind(mesh);
                SetRangeOffset(gl, baseOffset, (kind & 1) != 0);
                if (highlightLocation >= 0) glUniform1i(highlightLocation, brighten && (kind & 1) != 0 && !plain && standIn is null && !Overridden(mesh) ? 1 : 0);
                UniformCutColor((kind & 1) != 0 && standIn is null);
                UniformMoveOffset((kind & 4) != 0 ? offset : Vector3.Zero);
                SetOutsideCheck((kind & 2) != 0 && !plain);
                if (standIn is { } s) UniformMeshMatrix(gl, BakedTransforms.Of(deltas, mesh) * s); else UniformMeshPreview(gl, mesh, (kind & 1) != 0, deltas);
                UniformDecalProjection(gl, projection, mesh);
                if (segments is null)
                {
                    UniformRecolor(standIn is not null ? preview!.Color : null);
                    gl.DrawArrays(0x0004, start, count);
                    continue;
                }
                foreach (var (segmentStart, segmentCount, color) in segments(mesh, start, count))
                {
                    if (segmentCount <= 0) continue;
                    UniformRecolor(standIn is not null ? preview!.Color : color);
                    gl.DrawArrays(0x0004, segmentStart, segmentCount);
                }
            }
            SetRangeOffset(gl, baseOffset, false);
            UniformRecolor(null);
            UniformDecalProjection(gl, null, -1);
            if (highlightLocation >= 0) glUniform1i(highlightLocation, 0);
            UniformCutColor(false);
            SetOutsideCheck(false); UniformMoveOffset(Vector3.Zero);
            UniformTransformPreview(gl, false);
            return;
        }
        if (layered && first.Length == flags.Length + 1 && highlightLocation < 0)
        {
            // No highlight uniform: the opaque meshes in runs, the others left to the transparent pass.
            for (var r = 0; r < flags.Length;)
            {
                var end = r; var skip = layers[r] != 0;
                while (end < flags.Length && (layers[end] != 0) == skip) end++;
                if (!skip && first[end] > first[r]) gl.DrawArrays(0x0004, first[r], first[end] - first[r]);
                r = end;
            }
            return;
        }
        if (highlightLocation < 0 || first.Length != flags.Length + 1 || !layered && !flags.Any(x => x) && !partly.Any(x => x != 0) && !(moving && movingFlags.Any(x => x)))
        {
            if (highlightLocation >= 0) glUniform1i(highlightLocation, 0);
            UniformCutColor(false);
            SetOutsideCheck(false); UniformMoveOffset(Vector3.Zero);
            UniformTransformPreview(gl, false);
            gl.DrawArrays(0x0004, 0, vertexCount);
            return;
        }
        var m = 0;
        while (m < flags.Length)
        {
            var end = m; var kind = Kind(m);
            while (end < flags.Length && Kind(end) == kind) end++;
            var start = first[m]; var count = first[end] - start;
            if (count > 0 && (kind & 8) == 0)
            {
                SetRangeOffset(gl, baseOffset, (kind & 1) != 0);
                glUniform1i(highlightLocation, brighten && (kind & 1) != 0 && !plain ? 1 : 0);
                UniformCutColor((kind & 1) != 0);
                UniformMoveOffset((kind & 4) != 0 ? offset : Vector3.Zero);
                SetOutsideCheck((kind & 2) != 0 && !plain);
                UniformTransformPreview(gl, (kind & 1) != 0);
                gl.DrawArrays(0x0004, start, count);
            }
            m = end;
        }
        SetRangeOffset(gl, baseOffset, false);
        glUniform1i(highlightLocation, 0);
        UniformCutColor(false);
        SetOutsideCheck(false); UniformMoveOffset(Vector3.Zero);
        UniformTransformPreview(gl, false);
    }

    private unsafe void RenderSelectionBox(GlInterface gl, Matrix4x4 matrix)
    {
        // the assembly view marks the selection with the yellow outline alone (GLCanvas3D.cpp 3208)
        if (flatProgram == 0 || SelectionFrameHidden || assemblyView && !silhouetteUnavailable) return;
        float[] lines; bool upload;
        lock (paintGate) { lines = selectionLines; upload = selectionLinesDirty; selectionLinesDirty = false; }
        if (selectionVertexArray == 0) { selectionVertexArray = gl.GenVertexArray(); selectionVertexBuffer = gl.GenBuffer(); upload = true; }
        gl.BindVertexArray(selectionVertexArray);
        gl.BindBuffer(0x8892, selectionVertexBuffer);
        if (upload)
        {
            fixed (float* pointer = lines) gl.BufferData(0x8892, lines.Length * sizeof(float), (nint)pointer, 0x88E4);
            selectionLineVertices = lines.Length / 6;
        }
        if (selectionLineVertices == 0) return;
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0);
        gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(flatProgram);
        matrix = TransformSelectionBoxMatrix(matrix);
        gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix);
        gl.DrawArrays(0x0001, 0, selectionLineVertices);
    }

    private void ReleaseSelection(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (selectionVertexBuffer != 0) gl.DeleteBuffer(selectionVertexBuffer);
            if (selectionVertexArray != 0) gl.DeleteVertexArray(selectionVertexArray);
        }
        selectionVertexArray = selectionVertexBuffer = selectionLineVertices = 0;
        highlightLocation = -1;
        unsafe { glUniform1i = null; }
        lock (paintGate) selectionLinesDirty = true;
    }

    // Picking as Lix: the model is picked on left button down (Ctrl adds / toggles, Alt picks the part); a left button up over empty
    // space without dragging clears the selection.
    private const double ClickSlop = 4;
    private Avalonia.Point? leftPress;
    private bool leftOnModel, leftDragged;

    /// <summary>Left button down on the model: the pick (object / part / instance in scene summary indices) and the modifiers (Ctrl or
    /// Cmd: add / toggle; Alt: part).</summary>
    public event Action<PaintHit, bool, bool>? ModelPicked;
    public event Action? EmptyClicked;
    /// <summary>Left click (no drag) on empty space, with the world XY where it meets the bed plane (z 0), to select the plate clicked on.
    /// Raised before <see cref="EmptyClicked"/>.</summary>
    public event Action<Vector2>? BedClicked;

    private void SelectionPressed(Avalonia.Input.PointerPressedEventArgs e, Avalonia.Point position)
    {
        leftPress = position; leftDragged = false; leftOnModel = false;
        if (paintMode) return;
        var ray = PickRayAt(position);
        var hit = ShownPick(position, volumes: true);   // a modifier-like volume is selected itself, a part's instance
        var picked = -1;
        var towerDistance = ray is { } r ? WipeTowerHit(r, out picked) : null;
        // The nearer of the model and the tower placeholder takes the click; the picked plate's tower becomes the current one.
        if (towerDistance is { } t && (hit is null || t <= Vector3.Distance(hit.Value.WorldHit, ray!.Value.Origin)))
        {
            leftOnModel = true;
            PickTower(picked);
            var wasSelected = towerSelected;
            towerSelected = true; RequestNextFrameRendering();
            WipeTowerPicked?.Invoke();
            if (!CtrlTurnsView(e.KeyModifiers)) ArmTowerMove(ray!.Value.Origin + ray.Value.Direction * t, position, requiresThreshold: !wasSelected);
            return;
        }
        if (hit is { } h)
        {
            leftOnModel = true;
            if (towerSelected) { towerSelected = false; RequestNextFrameRendering(); }
            var already = PressKeepsSelection(h);
            var keys = e.KeyModifiers;
            ModelPicked?.Invoke(h, (keys & (Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Meta)) != 0,
                (keys & Avalonia.Input.KeyModifiers.Alt) != 0);
            // Alt turns the press into a part pick, no move until Alt is released (as Bambu).
            if ((keys & Avalonia.Input.KeyModifiers.Alt) == 0 && !CtrlTurnsView(keys))
                ArmMove(h, position, requiresThreshold: !already, shift: (keys & Avalonia.Input.KeyModifiers.Shift) != 0);
        }
    }

    /// <summary>What was pressed is selected and stays the selection, so a drag may start at once. A modifier-like volume of a selected
    /// object becomes the selection by the press: it moves only past the threshold (known difference: the original moves it with the first
    /// pixel, GLCanvas3D.cpp 6076-6080, and a click could shift a text).</summary>
    private bool PressKeepsSelection(PaintHit hit)
    {
        if (!MeshSelected(hit)) return false;
        lock (paintGate)
            return scene.FirstOrDefault(m => m.ObjectIndex == hit.ObjectIndex && m.VolumeIndex == hit.VolumeIndex) is not { IsModelPart: false }
                || !scene.Where((m, i) => m.IsModelPart && i < selectedMeshes.Length && selectedMeshes[i]).Any();
    }

    /// <summary>With a tool open Ctrl keeps a press on a model or tower for the camera (GLCanvas3D.cpp 6111).</summary>
    private bool CtrlTurnsView(Avalonia.Input.KeyModifiers keys) => SelectionFrameHidden
        && (keys & (Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Meta)) != 0;

    private void SelectionMoved(Avalonia.Point position)
    {
        if (leftPress is { } start && (Math.Abs(position.X - start.X) > ClickSlop || Math.Abs(position.Y - start.Y) > ClickSlop)) leftDragged = true;
    }

    private void SelectionReleased()
    {
        var clicked = leftPress is not null && !leftDragged && !leftOnModel && !paintMode && !showToolpaths;
        if (clicked && !assemblyView && leftPress is { } at && PickRayAt(at) is { } ray && Math.Abs(ray.Direction.Z) > 1e-6f)
        {
            var t = -ray.Origin.Z / ray.Direction.Z;
            if (t > 0) { var hit = ray.Origin + ray.Direction * t; BedClicked?.Invoke(new(hit.X, hit.Y)); }
        }
        leftPress = null;
        if (clicked && towerSelected) { towerSelected = false; RequestNextFrameRendering(); }
        if (clicked) EmptyClicked?.Invoke();
    }
}
