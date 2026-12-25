using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;

namespace Vela.Desktop;

// Place on face as Bambu Studio GLGizmoFlatten:
// - one line under the icon, "Mode: [x] Convex hull [ ] Triangular facet", plus a warning when the convex hull offers no face; no
//   title, hint or Done button;
// - convex hull mode draws the hull's faces and places the hovered one on a press; triangular facet mode highlights the triangle
//   under the mouse and places it;
// - a press turns the instance so the face points down and drops it on the bed, one undo step; the tool stays open;
// - it needs one whole instance and closes when that stops; F opens and closes it, Esc closes it;
// - the mode is kept while the app runs, not saved.
// The faces are computed off the UI thread and shown when ready.
public sealed partial class MainWindow
{
    private enum FlattenMode { ConvexHull, Triangle }
    private FlattenMode flattenMode;
    private Border? flattenPanel;
    private TextBlock? flattenModeLabel, flattenWarning;
    private CheckBox? flattenHullBox, flattenTriangleBox;
    private bool flattenSync;
    private int flattenGeneration;
    private FlattenFaces? flattenFaces;

    private sealed record FlattenFaces(int Object, int Instance, MeshData[] Meshes, Matrix4x4[] Worlds, IReadOnlyList<FlattenPlane>? Planes);

    internal Task FlattenFacesOperation { get; private set; } = Task.CompletedTask;
    internal IReadOnlyList<FlattenPlane>? FlattenFacesShown => flattenFaces?.Planes;
    internal bool FlattenTriangleMode => flattenMode == FlattenMode.Triangle;
    internal bool FlattenToolOpen => surfaceTool == SurfaceTool.Flatten;

    private Control CreateFlattenPanel()
    {
        CheckBox Check(string name)
        {
            var box = new CheckBox { Name = name, MinHeight = 0, Height = GizmoFrameHeight + 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            box.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize);
            return box;
        }
        flattenModeLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        flattenHullBox = Check("FlattenConvexHull");
        flattenTriangleBox = Check("FlattenTriangle");
        // unticking one box ticks the other
        flattenHullBox.IsCheckedChanged += (_, _) => { if (!flattenSync) SetFlattenMode(flattenHullBox.IsChecked == true ? FlattenMode.ConvexHull : FlattenMode.Triangle); };
        flattenTriangleBox.IsCheckedChanged += (_, _) => { if (!flattenSync) SetFlattenMode(flattenTriangleBox.IsChecked == true ? FlattenMode.Triangle : FlattenMode.ConvexHull); };
        flattenWarning = new TextBlock { Name = "FlattenWarning", Foreground = ShellStyles.ErrorText, TextWrapping = TextWrapping.Wrap, MaxWidth = 360, IsVisible = false };
        var body = new StackPanel { Spacing = GizmoRowSpacing, Children =
        {
            new StackPanel { Orientation = Orientation.Horizontal, Children = { flattenModeLabel, flattenHullBox, flattenTriangleBox } },
            flattenWarning,
        } };
        var panel = flattenPanel = new Border { Name = "FlattenPanel", Child = body, IsVisible = false,
            Background = ShellStyles.Surface, CornerRadius = new CornerRadius(3), Padding = GizmoWindowPadding,
            BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        TextElement.SetFontSize(panel, GizmoFontSize);
        TextElement.SetForeground(panel, ShellStyles.Ink);
        return panel;
    }

    private void OpenFlattenTool()
    {
        surfaceToolPanel!.IsVisible = false;
        flattenPanel!.IsVisible = true;
        viewport.SurfaceHandlePress = FlattenPress;
        RefreshFlattenTool();
    }

    private void CloseFlattenTool()
    {
        flattenGeneration++; flattenFaces = null;
        if (flattenPanel is not null) flattenPanel.IsVisible = false;
        viewport.SetFlattenPlanes(null); viewport.SetFlattenTriangle(null);
        viewport.SurfaceHandlePress = null; viewport.SurfacePickAccept = null;
    }

    /// <summary>True when place on face must close: no whole instance selected any more, the preview, or the window closing. A running
    /// operation does not close it (its presses wait), so an undo keeps it open as in Bambu.</summary>
    private bool FlattenCloseReason() => closing || IsPreviewMode || PaintModeActive || !SceneHasModel()
        || editor.SceneJson is not { } scene || ModelTransforms.SingleInstance(scene, editor.Selection) is null;

    private void RefreshFlattenTool()
    {
        if (surfaceTool != SurfaceTool.Flatten) return;
        flattenModeLabel!.Text = LocalText.Get("Mode") + ":";
        flattenHullBox!.Content = LocalText.Get("Convex hull");
        flattenTriangleBox!.Content = LocalText.Get("Triangular facet");
        flattenWarning!.Text = LocalText.Get("Warning: All triangle areas are too small,The current function is not working.");
        flattenSync = true;
        try { flattenHullBox.IsChecked = flattenMode == FlattenMode.ConvexHull; flattenTriangleBox.IsChecked = flattenMode == FlattenMode.Triangle; }
        finally { flattenSync = false; }
        RefreshFlattenPlanes();
    }

    private void SetFlattenMode(FlattenMode mode)
    {
        flattenMode = mode;
        viewport.SetFlattenTriangle(null);
        RefreshFlattenTool();
        ShowFlattenFaces();
    }

    /// <summary>Brings the faces up to the shown instance: unchanged, moved with it (a rigid change keeps them), or computed again in
    /// the background (another object, a change of scale, mirror or parts).</summary>
    private void RefreshFlattenPlanes()
    {
        if (surfaceTool != SurfaceTool.Flatten) return;
        if (editor.SceneJson is not { } scene || ModelTransforms.SingleInstance(scene, editor.Selection) is not { } one)
        { flattenGeneration++; flattenFaces = null; ShowFlattenFaces(); return; }
        // the raycast covers the selected object only; the convex hull mode has its faces (FlattenPress) and takes nothing from the model
        viewport.SurfacePickAccept = (o, i, _) => flattenMode == FlattenMode.Triangle && o == one.Object && i == one.Instance;
        var parts = ShownMeshes.Where(m => m.ObjectIndex == one.Object && m.InstanceIndex == one.Instance && m.IsModelPart).ToArray();
        var meshes = parts.Select(m => m.Mesh).ToArray();
        var worlds = parts.Select(m => MeshPicker.ToMatrix(m.Transform)).ToArray();
        if (flattenFaces is { } known && known.Object == one.Object && known.Instance == one.Instance
            && known.Meshes.Length == meshes.Length && known.Meshes.Zip(meshes).All(x => ReferenceEquals(x.First, x.Second)))
        {
            if (known.Worlds.Zip(worlds).All(x => x.First == x.Second)) return;
            if (known.Planes is { } planes && Matrix4x4.Invert(known.Worlds[0], out var inverse))
            {
                var delta = inverse * worlds[0];
                if (FlattenPlanes.IsRigid(delta) && known.Worlds.Zip(worlds).All(x => Near(x.First * delta, x.Second)))
                {
                    flattenFaces = known with { Worlds = worlds, Planes = FlattenPlanes.Moved(planes, delta) };
                    ShowFlattenFaces();
                    return;
                }
            }
        }
        var generation = ++flattenGeneration;
        flattenFaces = new FlattenFaces(one.Object, one.Instance, meshes, worlds, null);
        ShowFlattenFaces();
        if (meshes.Length == 0) return;
        var input = meshes.Zip(worlds).Select(x => (x.First, x.Second)).ToArray();
        FlattenFacesOperation = ComputeFlattenFacesAsync(generation, input);

        static bool Near(Matrix4x4 a, Matrix4x4 b)
        {
            var d = a - b;
            return Math.Abs(d.M11) + Math.Abs(d.M12) + Math.Abs(d.M13) + Math.Abs(d.M21) + Math.Abs(d.M22) + Math.Abs(d.M23)
                + Math.Abs(d.M31) + Math.Abs(d.M32) + Math.Abs(d.M33) < 1e-3f && Math.Abs(d.M41) + Math.Abs(d.M42) + Math.Abs(d.M43) < 1e-2f;
        }
    }

    private async Task ComputeFlattenFacesAsync(int generation, (MeshData, Matrix4x4)[] parts)
    {
        IReadOnlyList<FlattenPlane> planes;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { planes = await Task.Run(() => FlattenPlanes.Compute(parts)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("place-on-face", "faces not computed: " + ex.Message);
            planes = [];
        }
        Vela.Application.Diagnostics.AppLog.Info("place-on-face", planes.Count + " faces from " + parts.Sum(p => p.Item1.Vertices.Length / 3)
            + " vertices in " + System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ms");
        if (generation != flattenGeneration || surfaceTool != SurfaceTool.Flatten || flattenFaces is null) return;
        flattenFaces = flattenFaces with { Planes = planes };
        ShowFlattenFaces();
    }

    private void ShowFlattenFaces()
    {
        var planes = flattenFaces?.Planes;
        viewport.SetFlattenPlanes(surfaceTool == SurfaceTool.Flatten && flattenMode == FlattenMode.ConvexHull ? planes : null);
        if (flattenWarning is not null) flattenWarning.IsVisible = surfaceTool == SurfaceTool.Flatten && flattenMode == FlattenMode.ConvexHull && planes is { Count: 0 };
    }

    private void FlattenPointerMoved(Point position)
    {
        if (flattenMode == FlattenMode.ConvexHull) { viewport.FlattenHover = viewport.FlattenPlaneAt(position); return; }
        if (viewport.SurfaceHit(position) is not { } hit) { viewport.SetFlattenTriangle(null); return; }
        try
        {
            var mesh = ShownMeshOf(hit);
            var indices = mesh.Mesh.Indices; var vertices = mesh.Mesh.Vertices;
            if (hit.Facet < 0 || 3 * hit.Facet + 2 >= indices.Length) { viewport.SetFlattenTriangle(null); return; }
            var world = MeshPicker.ToMatrix(mesh.Transform);
            var lift = hit.WorldNormal.LengthSquared() > 0 ? Vector3.Normalize(hit.WorldNormal) * 0.05f : Vector3.Zero;
            var triangle = new Vector3[3];
            for (var k = 0; k < 3; k++)
            {
                var v = (int)indices[3 * hit.Facet + k];
                triangle[k] = Vector3.Transform(new Vector3(vertices[3 * v], vertices[3 * v + 1], vertices[3 * v + 2]), world) + lift;
            }
            viewport.SetFlattenTriangle(triangle);
        }
        catch (OperationCanceledException) { viewport.SetFlattenTriangle(null); }
    }

    private void ClearFlattenHover() { viewport.FlattenHover = -1; viewport.SetFlattenTriangle(null); }

    /// <summary>A left press in the convex hull mode: on a face, the face goes down; elsewhere the press goes on as usual.</summary>
    private bool FlattenPress(Point position)
    {
        if (surfaceTool != SurfaceTool.Flatten || flattenMode != FlattenMode.ConvexHull) return false;
        var index = viewport.FlattenPlaneAt(position);
        var planes = viewport.FlattenPlanesShown;
        if (index < 0 || index >= planes.Count || flattenFaces is not { } faces) return false;
        if (!busy && !closing) ModelEditOperation = PlaceFaceDownAsync(faces.Object, faces.Instance, planes[index].Normal);
        return true;
    }

    private bool TryHandleFlattenKey(KeyEventArgs e)
    {
        if (e.Key != Key.F || e.KeyModifiers != KeyModifiers.None || IsPreviewMode || PaintModeActive || closing
            || e.Source is TextBox || FocusManager?.GetFocusedElement() is TextBox) return false;
        if (surfaceTool != SurfaceTool.Flatten && flattenButton?.IsEnabled != true) return false;
        ToggleSurfaceTool(SurfaceTool.Flatten); e.Handled = true; return true;
    }

    /// <summary>Turns the selected instance so <paramref name="normal"/> (world) points down and drops it on the bed: a pure transform
    /// held in the application like a rotation and synchronised later, one undo step.</summary>
    private async Task PlaceFaceDownAsync(int objectIndex, int instanceIndex, Vector3 normal)
    {
        if (editor.SceneJson is not { } scene || ModelTransforms.SingleInstance(scene, editor.Selection) is not { } one
            || one.Object != objectIndex || one.Instance != instanceIndex)
        { status.Text = LocalText.Get("Select one complete instance and click one of its faces."); return; }
        var revision = editor.Document.Revision;
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess || revision != editor.Document.Revision || surfaceTool != SurfaceTool.Flatten || busy || closing) return;
        IReadOnlyList<TransformEdit> edits;
        try { edits = ModelSurfaceTransforms.PlaceOnFace(ShownSceneJson ?? scene, editor.Selection, objectIndex, instanceIndex, normal); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException or IndexOutOfRangeException)
        { await ShowError(ErrorCode.InvalidArgument, ex.Message, operation: SceneOperation.PlaceOnFace); return; }
        ClearFlattenHover();
        await RunTransformAsync(edits, TransformDrop.Rotate);
        UpdateAvailability();
    }
}
