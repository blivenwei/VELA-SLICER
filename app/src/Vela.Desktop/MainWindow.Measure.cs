using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Application.Measure;
using Vela.Contracts;

namespace Vela.Desktop;

// The measure tool as Bambu Studio GLGizmoMeasure: the feature under the cursor is found by itself, Shift picks a point on it, a
// selected circle's sphere switches to its centre, clicks run the MeasureSelection state machine, Esc steps back, Delete clears, U
// opens and closes the tool. Only the selected volumes are measured and drawn (the rest hidden until the tool closes); a scene
// change clears the selection and keeps the tool. The previous "feature type" drop-down implementation stays reachable through
// LegacyMeasureFeatureMode until the new one is verified.
public sealed partial class MainWindow
{
    /// <summary>Internal switch: true brings back the old measure panel (feature type drop-down, two clicks, "Clear measurement").
    /// Not shown in the UI.</summary>
    internal static bool LegacyMeasureFeatureMode { get; set; }

    private bool MeasureActive => surfaceTool == SurfaceTool.Measure && !LegacyMeasureFeatureMode;

    private readonly MeasureSelection measureSelection = new();
    private MeasureItem? measureHover;
    private int measureHoverSphere;
    /// <summary>What the tool measures and shows: the only holder of the hiding state. The viewport reads it through
    /// <see cref="MeasureShows"/> on every scene it takes; null when the tool is closed.</summary>
    private SceneSelection? measureScope;
    private long measureRevision;
    private SceneGeometry? measureGeometry;
    private System.Collections.Immutable.ImmutableDictionary<TransformKey, TransformTarget>? measureTransforms;
    private Point? measurePointer;
    private bool measureShift;
    private (PaintHit Hit, bool Shift, int Ticket)? measureHoverRequest;
    private readonly MeasureHoverGate measureHoverGate = new();
    private bool measureHoverRunning;
    private StackPanel? measureBody;

    internal MeasureSelection MeasureSelectionState => measureSelection;
    internal MeasureItem? MeasureHoverItem => measureHover;
    internal SceneSelection? MeasureScope => measureScope;

    private bool MeasureShows(RenderMesh mesh) => measureScope is not { } scope || scope.Contains(mesh);

    /// <summary>Applies <see cref="measureScope"/> to the viewport: what is drawn and what a surface pick may hit. Called when the scope
    /// is set or dropped; the viewport re-evaluates it for every scene it is given.</summary>
    private void ApplyMeasureIsolation()
    {
        if (measureScope is { } scope)
        {
            viewport.ShowOnly = MeasureShows;
            viewport.SurfacePickAccept = (o, i, v) => scope.Items.Any(x => x.ObjectIndex == o && (x.InstanceIndex < 0 || x.InstanceIndex == i) && (x.VolumeIndex < 0 || x.VolumeIndex == v));
            viewport.SurfacePickVolumes = true;
        }
        else
        {
            if (viewport.ShowOnly == (Func<RenderMesh, bool>)MeasureShows) viewport.ShowOnly = null;   // not what another tool hides
            viewport.SurfacePickAccept = null; viewport.SurfacePickVolumes = false;
        }
    }

    private void OpenMeasureState()
    {
        measureSelection.Clear(); measureHover = null; measureHoverSphere = 0;
        NoteMeasureScene();
        measureScope = editor.Selection;
        ApplyMeasureIsolation();
        viewport.SurfaceHandlePress = MeasureHandlePress;
        RefreshMeasurePanel(); RenderMeasure();
    }

    private void CloseMeasureState()
    {
        measureSelection.Clear(); measureHover = null; measureHoverSphere = 0; measureHoverRequest = null;
        measureScope = null;
        ApplyMeasureIsolation();
        viewport.SurfaceHandlePress = null;
        if (measurePanel is not null) measurePanel.IsVisible = false;
        measureEditOld = null; measureEditInitialText = null; EndMeasureOwnScale();
        viewport.SetMeasureSolids([], []);
        RefreshMeasureDimensions();
    }

    /// <summary>The document changed under the open tool (undo, an edit elsewhere, a synchronisation or its refusal): the features are
    /// rebuilt from the shown meshes; the selection is cleared unless the change is the tool's own scale.</summary>
    /// <param name="reverted">A synchronisation was refused and its targets went back: the tool's own scale ends too.</param>
    private void MeasureSceneChanged(bool reverted = false)
    {
        if (!FeatureToolActive) return;
        NoteMeasureScene();
        featurePickGeneration++; featureCacheGeneration++; lock (surfaceFeatureCache) surfaceFeatureCache.Clear();
        measureHover = null; measureHoverSphere = 0; measureHoverRequest = null;
        // the tool's own scale keeps the selection and recomputes its features under the new transform
        var finished = false;
        if (reverted || !measureSelection.OwnScalePending || !FollowMeasureOwnScale(out finished)) EndMeasureOwnScale();
        if (!measureSelection.SceneChanged()) CloseMeasureEdit();
        if (measureOwnScale is { } own) own.SelectionVersion = measureSelection.Version;
        if (finished) EndMeasureOwnScale();
        RefreshMeasurePanel(); RenderMeasure();
        PrimeSelectedFeatures();
    }

    /// <summary>A kept selection's planes are drawn from their meshes' features, which a scene change dropped: they are found again in
    /// the background and the view redrawn.</summary>
    private async void PrimeSelectedFeatures()
    {
        var generation = featureCacheGeneration;
        foreach (var item in new[] { measureSelection.First, measureSelection.Second })
        {
            if (item?.Feature.Type != MeasureFeatureType.Plane || ShownMeshOf(item.Volume) is not { } mesh) continue;
            await surfaceFeatureGate.WaitAsync();
            try
            {
                if (generation != featureCacheGeneration || !FeatureToolActive) return;
                var entry = FeatureEntry(mesh);
                if (entry.Features is null) await Task.Run(() => entry.Features ??= MeasureFeatures.FromRenderMesh(mesh));
            }
            catch (InvalidOperationException) { return; }
            finally { surfaceFeatureGate.Release(); }
        }
        if (generation == featureCacheGeneration && FeatureToolActive) RenderMeasure();
    }

    private void RefreshMeasureState()
    {
        if (!FeatureToolActive) return;
        if (MeasureSceneMoved) MeasureSceneChanged();
        else if (MeasureOwnScaleSynchronised) EndMeasureOwnScale();
        // The same volumes under another description (an undo or a synchronisation writes the selection again): the scope follows, the
        // selection stays.
        if (measureScope is { } same && !same.Items.SequenceEqual(editor.Selection.Items) && SameVolumes(same, editor.Selection))
        { measureScope = editor.Selection; ApplyMeasureIsolation(); }
        if (measureScope is { } scope && !scope.Items.SequenceEqual(editor.Selection.Items))
        {
            // the assemble tool: fewer than two volumes left
            if (AssembleActive) { if (!AssembleSelectionReady()) { CloseAssemblyTool(); Avalonia.Threading.Dispatcher.UIThread.Post(UpdateAvailability); return; } }
            else if (editor.Selection.IsEmpty) { CloseSurfaceTool(); return; }
            measureScope = editor.Selection; ApplyMeasureIsolation();
            featurePickGeneration++; measureSelection.Clear(); measureHover = null; measureHoverSphere = 0;
            CloseMeasureEdit(); EndMeasureOwnScale();
            RefreshMeasurePanel(); RenderMeasure();
        }
    }

    private bool SameVolumes(SceneSelection a, SceneSelection b)
    {
        var meshes = ShownMeshes;
        return meshes.All(m => a.Contains(m) == b.Contains(m));
    }

    private void NoteMeasureScene()
    {
        var snapshot = editor.Document.Snapshot();
        measureRevision = editor.Document.Revision; measureGeometry = snapshot.Geometry; measureTransforms = snapshot.Transforms;
    }

    private bool MeasureSceneMoved
    {
        get
        {
            var snapshot = editor.Document.Snapshot();
            return measureRevision != editor.Document.Revision || !ReferenceEquals(measureGeometry, snapshot.Geometry) || !ReferenceEquals(measureTransforms, snapshot.Transforms);
        }
    }

    private void MeasurePointerMoved(Point position, KeyModifiers modifiers)
    {
        measurePointer = position; measureShift = (modifiers & KeyModifiers.Shift) != 0;
        UpdateMeasureHover();
    }

    private void MeasureShiftChanged(bool shift)
    {
        if (!FeatureToolActive || measureShift == shift) return;
        measureShift = shift; UpdateMeasureHover();
    }

    private void UpdateMeasureHover()
    {
        if (!FeatureToolActive || measurePointer is not { } position) return;
        if (AssembleActive && viewport.AssembleRingActive)
        { measureHoverGate.Invalidate(); measureHoverRequest = null; if (measureHover is not null || measureHoverSphere != 0) { measureHover = null; measureHoverSphere = 0; RenderMeasure(); } return; }
        var sphere = MeasureSphereAt(position);
        if (sphere != 0) { measureHoverGate.Invalidate(); measureHover = null; measureHoverRequest = null; measureHoverSphere = sphere; RenderMeasure(); return; }
        measureHoverSphere = 0;
        if (viewport.SurfaceHit(position) is not { } hit) { measureHoverGate.Invalidate(); measureHover = null; measureHoverRequest = null; RenderMeasure(); return; }
        measureHoverRequest = (hit, measureShift, measureHoverGate.Next());
        if (!measureHoverRunning) _ = RunMeasureHoverAsync();
    }

    private void MeasurePointerLeft()
    {
        measurePointer = null; measureHoverRequest = null; measureHoverGate.Invalidate();
        if (measureHover is null && measureHoverSphere == 0) return;
        measureHover = null; measureHoverSphere = 0; RenderMeasure();
    }

    private async Task RunMeasureHoverAsync()
    {
        measureHoverRunning = true;
        try
        {
            while (measureHoverRequest is { } request)
            {
                measureHoverRequest = null;
                var generation = featurePickGeneration;
                MeasureItem? item;
                try { item = await DetectMeasureItemAsync(request.Hit, request.Shift); }
                catch (InvalidOperationException) { item = null; }
                catch (OperationCanceledException) { continue; }
                if (generation != featurePickGeneration || !FeatureToolActive || !measureHoverGate.IsCurrent(request.Ticket)) continue;
                measureHover = item; RenderMeasure();
            }
        }
        finally { measureHoverRunning = false; }
    }

    private async Task<MeasureItem?> DetectMeasureItemAsync(PaintHit hit, bool shift)
    {
        var cacheGeneration = featureCacheGeneration;
        var mesh = ShownMeshOf(hit);
        var volume = new MeasureVolume(hit.ObjectIndex, hit.InstanceIndex, hit.VolumeIndex);
        // The assemble tool: face assembly takes whole planes only, point assembly points and circles (with Shift a point on a face or an
        // edge); nothing else lights.
        AssemblyMode? mode = AssembleActive ? assembleMode : null;
        await surfaceFeatureGate.WaitAsync();
        try
        {
            if (cacheGeneration != featureCacheGeneration) throw new OperationCanceledException();
            var entry = FeatureEntry(mesh);
            return await Task.Run(() =>
            {
                entry.Features ??= MeasureFeatures.FromRenderMesh(mesh);
                var item = MeasureHover.Detect(entry.Features, hit.Facet, Vec3d.From(hit.WorldHit), volume, shift, () => CylinderCircle(entry, hit),
                    onlySelectPlane: mode == AssemblyMode.FaceFace);
                return item is not null && mode is { } m && !AssemblyActions.HoverMeetsMode(m, item.Source, shift) ? null : item;
            });
        }
        finally { surfaceFeatureGate.Release(); }
    }

    private static MeasureFeature? CylinderCircle(FeatureCacheEntry entry, PaintHit hit) =>
        MeasureHover.CylinderCircle(entry.Geometry ??= new SurfaceFeatureGeometry(entry.Mesh), hit);

    private async void OnMeasurePointPicked(PaintHit hit)
    {
        var generation = ++featurePickGeneration; var version = measureSelection.Version;
        var shift = (viewport.SurfacePressModifiers & KeyModifiers.Shift) != 0;
        MeasureItem? item;
        try { item = await DetectMeasureItemAsync(hit, shift); }
        catch (InvalidOperationException) { return; }
        catch (OperationCanceledException) { return; }
        if (generation != featurePickGeneration || !FeatureToolActive || item is null) return;
        if (version != measureSelection.Version) return;
        if (!AssemblePickMeetsMode(item)) return;
        if (measureSelection.ClickIfCurrent(version, item) is null) return;
        measureHover = null; RefreshMeasurePanel(); RenderMeasure();
    }

    private void ApplyMeasureClick(MeasureItem item)
    {
        if (!AssemblePickMeetsMode(item)) return;
        measureSelection.Click(item);
        measureHover = null;
        RefreshMeasurePanel(); RenderMeasure();
    }

    private bool MeasureHandlePress(Point position)
    {
        if (!FeatureToolActive) return false;
        if (MeasureEditing) return true;   // the edit box is modal
        var sphere = MeasureSphereAt(position);
        if (sphere == 0 || measureSelection.SphereItem(sphere) is not { } item) return false;
        featurePickGeneration++;
        ApplyMeasureClick(item);
        return true;
    }

    /// <summary>A selection's sphere is picked within its drawn radius (7.5 px times the inverse zoom, measured on screen across the view).</summary>
    private int MeasureSphereAt(Point position)
    {
        var best = double.MaxValue; var which = 0;
        var r = MeasureOverlay.SpherePixels / viewport.Camera.Zoom;
        foreach (var (item, index) in new[] { (measureSelection.First, 1), (measureSelection.Second, 2) })
        {
            if (item is null || MeasureSelection.SpherePosition(item) is not { } p || viewport.ProjectToViewport(p.ToVector3()) is not { } screen) continue;
            var radius = viewport.ProjectToViewport(p.ToVector3() + viewport.Camera.Right * (float)r) is { } edge ? ((Avalonia.Vector)(edge - screen)).Length : 0;
            var d = ((Avalonia.Vector)(position - screen)).Length;
            if (d <= Math.Max(radius, 1) && d < best) { best = d; which = index; }
        }
        return which;
    }

    private void RenderMeasure()
    {
        if (!FeatureToolActive) return;
        var solids = MeasureOverlay.Build(measureHover, measureShift, measureSelection.First, measureSelection.Second, measureHoverSphere);
        measureSolidZoom = viewport.Camera.Zoom;
        var (normal, hovered) = MeasureOverlay.Mesh(solids, 1 / measureSolidZoom, PlaneTriangles);
        viewport.SetMeasureSolids(normal, hovered);
        RefreshMeasureDimensions();
        RefreshAssembleRing();
    }

    private IReadOnlyList<(Vec3d A, Vec3d B, Vec3d C, Vec3d Normal)>? PlaneTriangles(MeasureVolume volume, int plane)
    {
        if (ShownMeshOf(volume) is not { } mesh) return null;
        FeatureCacheEntry? entry;
        lock (surfaceFeatureCache) surfaceFeatureCache.TryGetValue(new FeatureMeshKey(mesh), out entry);
        if (entry is null) return null;
        lock (entry)
        {
            if (entry.PlaneTriangles.TryGetValue(plane, out var triangles)) return triangles;
            if (entry.Features is not { } features || plane < 0 || plane >= features.PlaneCount) return null;
            return entry.PlaneTriangles[plane] = features.PlaneTriangles(plane);
        }
    }

    private bool TryHandleMeasureKey(KeyEventArgs e)
    {
        if (e.Key is Key.LeftShift or Key.RightShift) { MeasureShiftChanged(true); return false; }
        // The edit box is open: Esc closes it only, not a step of the selection or the tool.
        if (FeatureToolActive && MeasureEditing && e.Key == Key.Escape) { CloseMeasureEdit(); e.Handled = true; return true; }
        if (e.KeyModifiers != KeyModifiers.None || e.Source is TextBox || DialogOwner.FocusManager?.GetFocusedElement() is TextBox) return false;
        if (e.Key == Key.U && !LegacyMeasureFeatureMode)
        {   // shortcut U opens and closes the tool
            if (IsPreviewMode || PaintModeActive || closing) return false;
            e.Handled = true; ToggleSurfaceTool(SurfaceTool.Measure); return true;
        }
        if (!FeatureToolActive) return false;
        if (e.Key == Key.Escape)
        {   // the second selection, the first, then the tool
            featurePickGeneration++;   // a pick still running must not select again
            assembleWrongFeature = false;   // reset_feature1 / reset_feature2 drop the wrong-feature warning
            if (!measureSelection.Escape()) { if (AssembleActive) CloseAssemblyTool(); else CloseSurfaceTool(); UpdateAvailability(); }
            else { measureHover = null; RefreshMeasurePanel(); RenderMeasure(); }
            e.Handled = true; return true;
        }
        if (e.Key == Key.Delete)
        {
            featurePickGeneration++; assembleWrongFeature = false; measureSelection.Clear(); RefreshMeasurePanel(); RenderMeasure();
            e.Handled = true; return true;
        }
        return false;
    }

    /// <summary>The measure panel's own text: the Bambu Studio translation where the "measure" supplement context has one, else the app
    /// catalogue.</summary>
    internal static string MeasureText(string source)
    {
        var bambu = LocalText.Get(source, MeasureTextContext);
        return !ReferenceEquals(bambu, source) && bambu != source ? bambu : LocalText.Get(source);
    }
    internal const string MeasureTextContext = "measure";

    private Border? measurePanel;
    private Control? measureSceneHost;

    /// <summary>The measure tool's own panel: a separate control in its own canvas layer, so the place-on-face panel (surfaceToolPanel)
    /// and the assembly panel keep their look and place.</summary>
    private Control CreateMeasurePanelLayer()
    {
        measureBody = new StackPanel { Name = "MeasurePanelBody", Spacing = 6 };
        measurePanel = new Border { Name = "MeasurePanel", Child = measureBody, Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsVisible = false };
        Avalonia.Controls.Documents.TextElement.SetFontSize(measurePanel, GizmoFontSize);
        measurePanel.AttachedToVisualTree += (_, _) =>
        {
            measureSceneHost = measurePanel.GetVisualParent()?.GetVisualParent() as Control;
            if (measureSceneHost is not null) measureSceneHost.LayoutUpdated += OnMeasureSceneLayout;
            PositionMeasurePanel();
        };
        measurePanel.DetachedFromVisualTree += (_, _) =>
        {
            if (measureSceneHost is not null) measureSceneHost.LayoutUpdated -= OnMeasureSceneLayout;
            measureSceneHost = null;
        };
        var layer = new Canvas { Name = "MeasurePanelLayer", ClipToBounds = true };
        layer.Children.Add(measurePanel);
        return layer;
    }

    private void OnMeasureSceneLayout(object? sender, EventArgs e) => PositionMeasurePanel();

    /// <summary>Bambu Studio placement: the window's top left at the tool icon's left edge just below the top toolbar, fixed, moved up
    /// only when it would leave the view at the bottom. It follows the button when the window resizes or the toolbar wraps
    /// (LayoutUpdated). Also kept inside the view sideways.</summary>
    private void PositionMeasurePanel()
    {
        if (measurePanel is { IsVisible: true } panel && measureSceneHost is { } scene && measureButton is not null)
            PlaceUnderToolButton(panel, scene, measureButton);
    }

    /// <summary>The panel as Bambu Studio draws it in measure mode: no title bar; the two selection rows with a reset button, the
    /// "feature 1 has been reset" tip, a separator, "Measure" and the result table with a copy button per row, a separator, the help icon
    /// with the shortcuts in its tooltip. The original's "Restart selection" button is commented out, so there is none.</summary>
    private void RefreshMeasurePanel()
    {
        if (measureBody is null || measurePanel is null) return;
        RefreshAssemblePanel();
        measurePanel.IsVisible = MeasureActive;
        if (!MeasureActive) return;
        measureBody.Children.Clear();
        var first = measureSelection.First; var second = measureSelection.Second;
        string T(string s) => MeasureText(s);
        var rows = new Grid { Name = "MeasureSelections", ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto") };
        foreach (var (item, index, colour, show) in new[] { (first, 1, MeasureOverlay.First, first is not null), (second, 2, MeasureOverlay.Second, first is not null && second is not null) })
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)(colour.X * 200), (byte)(colour.Y * 200), (byte)(colour.Z * 200)));
            AddAt(rows, new TextBlock { Text = T("Selection") + " " + index, Foreground = brush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 2) }, row: index - 1);
            AddAt(rows, new TextBlock { Name = "MeasureSelection" + index, Text = MeasureSelection.Describe(item, T), Foreground = brush, VerticalAlignment = VerticalAlignment.Center }, row: index - 1, column: 1);
            if (!show) continue;
            var reset = new Button { Name = "MeasureReset" + index, Content = ShellStyles.Icon("undo", 14), Padding = new Thickness(2), MinWidth = 20,
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(reset, T("Reset"));
            var which = index;
            reset.Click += (_, _) => { featurePickGeneration++; if (which == 1) measureSelection.ResetFirst(); else measureSelection.ResetSecond(); RefreshMeasurePanel(); RenderMeasure(); };
            AddAt(rows, reset, row: index - 1, column: 2);
        }
        measureBody.Children.Add(rows);
        if (measureSelection.ShowResetFirstTip)
            measureBody.Children.Add(new TextBlock { Name = "MeasureResetTip", Text = T("Feature 1 has been reset, \nfeature 2 has been feature 1") });
        measureBody.Children.Add(MeasureSeparator());
        measureBody.Children.Add(new TextBlock { Text = T("Measure") });
        MeasurementResult? result = null;
        try { result = measureSelection.Result(); } catch (ArgumentException) { }
        if (result is not null)
        {
            var table = new Grid { Name = "MeasureResults", ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto") };
            var r = 0;
            foreach (var row in MeasureSelection.Rows(result))
            {
                table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                AddAt(table, new TextBlock { Text = T(row.Label), Foreground = ShellStyles.Accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 2) }, row: r);
                AddAt(table, new TextBlock { Name = "MeasureValue" + r, Text = row.Value + row.Unit, VerticalAlignment = VerticalAlignment.Center }, row: r, column: 1);
                var copy = new Button { Name = "MeasureCopy" + r, Content = ShellStyles.Icon("ui_copy", 14), Padding = new Thickness(2), MinWidth = 20,
                    Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                ToolTip.SetTip(copy, T("Copy to clipboard"));
                var value = row.Value;   // the number only, without the unit
                copy.Click += async (_, _) => { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(value); };
                AddAt(table, copy, row: r, column: 2);
                r++;
            }
            measureBody.Children.Add(table);
        }
        measureBody.Children.Add(MeasureSeparator());
        measureBody.Children.Add(MeasureHelpIcon("MeasureHelp"));
        PositionMeasurePanel();
    }

    /// <summary>The help icon of the measure and the assemble panel; its tooltip lists caption: text for point selection, reset and
    /// unselect.</summary>
    private static Border MeasureHelpIcon(string name)
    {
        var tips = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };
        var help = new (string Caption, string Text)[] { ("Shift + Left mouse button", "Select point"), ("Delete", "Restart selection"), ("Esc", "Cancel a feature until exit") };
        for (var i = 0; i < help.Length; i++)
        {
            AddAt(tips, new TextBlock { Text = MeasureText(help[i].Caption) + ": ", Foreground = ShellStyles.Accent, Margin = new Thickness(0, 1, 8, 1) }, row: i);
            AddAt(tips, new TextBlock { Text = MeasureText(help[i].Text), Margin = new Thickness(0, 1) }, row: i, column: 1);
        }
        var helpIcon = new Border { Name = name, Child = ShellStyles.Icon("help", 16), Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(helpIcon, tips);
        return helpIcon;
    }

    private static Border MeasureSeparator() => new() { Height = 1, Background = ShellStyles.Outline, Margin = new Thickness(0, 2) };

    internal static IReadOnlyList<string> MeasureHelpLines() =>
        [MeasureText("Shift + Left mouse button") + ": " + MeasureText("Select point"), MeasureText("Delete") + ": " + MeasureText("Restart selection"),
         MeasureText("Esc") + ": " + MeasureText("Cancel a feature until exit")];

    private RenderMesh ShownMeshOf(PaintHit hit) =>
        ShownMeshes.FirstOrDefault(m => m.ObjectIndex == hit.ObjectIndex && m.VolumeIndex == hit.VolumeIndex && m.InstanceIndex == hit.InstanceIndex)
        ?? throw new OperationCanceledException();

    private FeatureCacheEntry FeatureEntry(RenderMesh mesh)
    {
        var key = new FeatureMeshKey(mesh);
        lock (surfaceFeatureCache)
        {
            if (!surfaceFeatureCache.TryGetValue(key, out var entry)) surfaceFeatureCache[key] = entry = new FeatureCacheEntry(mesh);
            return entry;
        }
    }

    /// <summary>Feature cache key: the mesh data and the transform it is shown with.</summary>
    private sealed class FeatureMeshKey : IEquatable<FeatureMeshKey>
    {
        private readonly MeshData mesh; private readonly float[] transform; private readonly int hash;
        public FeatureMeshKey(RenderMesh shown)
        {
            mesh = shown.Mesh; transform = shown.Transform.ToArray();
            var h = new HashCode(); h.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(mesh)); foreach (var x in transform) h.Add(x); hash = h.ToHashCode();
        }
        public bool Equals(FeatureMeshKey? other) => other is not null && ReferenceEquals(mesh, other.mesh) && transform.AsSpan().SequenceEqual(other.transform);
        public override bool Equals(object? obj) => Equals(obj as FeatureMeshKey);
        public override int GetHashCode() => hash;
    }

    /// <summary>Both feature models of one shown mesh: the assembly tool's SurfaceFeatureGeometry and the measure tool's MeasureFeatures,
    /// each built when first needed (under <see cref="surfaceFeatureGate"/>).</summary>
    private sealed class FeatureCacheEntry(RenderMesh mesh)
    {
        public RenderMesh Mesh { get; } = mesh;
        public SurfaceFeatureGeometry? Geometry;
        public MeasureFeatures? Features;
        public readonly Dictionary<int, IReadOnlyList<(Vec3d A, Vec3d B, Vec3d C, Vec3d Normal)>> PlaneTriangles = [];
    }
}
