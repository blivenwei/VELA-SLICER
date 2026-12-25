using System.Globalization;
using System.Text.Json;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// The assembly view after Bambu Studio's CanvasAssembleView: the model parts of every object only (no bed, no plates), a "return"
// button and Esc go back. The explosion moves every part by its offset in its object times (ratio - 1) and, unlike Bambu, every
// object away from the centre of all parts (AssemblyExplosion). Known differences: D-UI-024.
public sealed partial class MainWindow
{
    private Border? assemblyViewPanel, assemblyReturnLayer;
    private Slider? assemblyExplosion, assemblySection;
    private TextBox? assemblyExplosionBox, assemblySectionBox;
    private TextBlock? assemblySectionCaption, assemblyInfoVolume, assemblyInfoSize;
    private Button? assemblyResetDirection;
    private ComboBox? assemblySelectionMode;
    private Control? assemblyInfo;
    private bool refreshingAssemblyView;
    private Vector3? assemblySectionNormal;
    private RenderMesh[] assemblyViewMeshes = [];
    private (Vector3 Target, double Distance, double Zoom, Vector3 Backward)? assemblyPrepareCamera;

    internal bool AssemblyViewActive => assemblyOverview;
    /// <summary>The assembly view's selection mode is Part: a left click picks the part.</summary>
    private bool AssemblyPartPicks => AssemblyViewActive && assemblySelectionMode?.SelectedIndex == 1;
    /// <summary>The explosion ratio now (1..3); kept between visits.</summary>
    internal double AssemblyExplosionRatio => assemblyExplosion?.Value ?? 1;

    private void InitializeAssemblyView(Panel host)
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(localized.Bind(new TextBlock { Name = "AssemblyViewHelp", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk,
            FontSize = GizmoFontSize }, "Left mouse button: object selection. Alt + left mouse button: part selection.", LocalizedTarget.Text));

        var sectionRow = AssemblyValueRow("AssemblyViewSection", 0, 1, 0, .05, out assemblySection, out assemblySectionBox);
        assemblySectionCaption = localized.Bind(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, "Section View", LocalizedTarget.Text);
        assemblyResetDirection = localized.Bind(new Button { Name = "AssemblyViewResetDirection", Padding = new Thickness(6, 1), MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Content = LocalText.Get("Reset direction"), IsVisible = false },
            "Reset direction", LocalizedTarget.Content);
        assemblyResetDirection.Click += (_, _) => { assemblySectionNormal = null; ApplyAssemblySection(); };
        sectionRow.Children.Add(assemblySectionCaption); sectionRow.Children.Add(assemblyResetDirection);
        assemblySection.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyAssemblySection(); };
        body.Children.Add(sectionRow);

        var explosionRow = AssemblyValueRow("AssemblyViewExplosion", 1, 3, 1, .1, out assemblyExplosion, out assemblyExplosionBox);
        AddAt(explosionRow, localized.Bind(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, "Explosion Ratio", LocalizedTarget.Text));
        assemblyExplosion.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || !AssemblyViewActive) return;
            // move, rotate and measure need the ratio 1: away from it they close
            if (!AssemblyToolsAtRest) { if (ActiveGizmo != GizmoKind.None) CloseGizmo(); if (SurfaceToolActive) CloseSurfaceTool(); }
            RenderAssemblyView();
            UpdateAvailability();
        };
        body.Children.Add(explosionRow);

        var modeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        AddAt(modeRow, localized.Bind(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, "Selection Mode", LocalizedTarget.Text));
        assemblySelectionMode = new ComboBox { Name = "AssemblyViewSelectionMode", HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 90,
            ItemsSource = new[] { LocalText.Get("Object"), LocalText.Get("Part") }, SelectedIndex = 0 };
        assemblySelectionMode.SelectionChanged += (_, _) => { if (!refreshingAssemblyView) OnAssemblySelectionModeChanged(); };
        AddAt(modeRow, assemblySelectionMode, column: 1);
        body.Children.Add(modeRow);

        var info = new StackPanel { Name = "AssemblyViewInfo", Spacing = 2, IsVisible = false };
        info.Children.Add(localized.Bind(new TextBlock { FontWeight = FontWeight.SemiBold }, "Assembly Info", LocalizedTarget.Text));
        info.Children.Add(assemblyInfoVolume = new TextBlock { Name = "AssemblyViewInfoVolume" });
        info.Children.Add(assemblyInfoSize = new TextBlock { Name = "AssemblyViewInfoSize" });
        body.Children.Add(assemblyInfo = new Border { Child = info, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 6, 0, 0), IsVisible = false });

        assemblyViewPanel = new Border { Name = "AssemblyViewPanel", Child = body, Width = 330, Padding = new Thickness(14),
            Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            IsVisible = false };
        host.Children.Add(AnchoredToolPanelLayer("AssemblyViewLayer", assemblyViewPanel, () => assemblyOverviewButton));

        var back = localized.Bind(new Button { Name = "AssemblyViewReturn", Content = LocalText.Get("Return"), Padding = new Thickness(14, 4),
            CornerRadius = new CornerRadius(14), MinHeight = 0 }, "Return", LocalizedTarget.Content);
        localized.Bind(back, "Return to prepare view", LocalizedTarget.Tooltip);
        back.Click += (_, _) =>
        {
            if (!AssemblyViewActive) return;
            if (assemblyActive) CloseAssemblyTool();
            else if (ActiveGizmo != GizmoKind.None) CloseGizmo();
            else if (SurfaceToolActive) CloseSurfaceTool();
            else if (PaintModeActive) SetPaintMode(false);
            else CloseAssemblyView();
            UpdateAvailability();
        };
        assemblyReturnLayer = new Border { Name = "AssemblyViewReturnLayer", Child = back, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(30, 14, 0, 0) };
        host.Children.Add(assemblyReturnLayer);
        assemblyReturnLayer.LayoutUpdated += (_, _) =>
        {
            if (!assemblyReturnLayer.IsVisible || prepareToolbar is null || prepareToolbar.TranslatePoint(new Point(0, prepareToolbar.Bounds.Height), host) is not { } below) return;
            var margin = new Thickness(30, below.Y + 14, 0, 0);
            if (assemblyReturnLayer.Margin != margin) assemblyReturnLayer.Margin = margin;
        };

        editor.SelectionChanged += _ => { if (Dispatcher.UIThread.CheckAccess()) RefreshAssemblyViewPanel(); else Dispatcher.UIThread.Post(RefreshAssemblyViewPanel); };
    }

    /// <summary>A caption column, a slider and its value box ("%1.2f"; a typed value is clamped to the range).</summary>
    private Grid AssemblyValueRow(string name, double min, double max, double value, double step, out Slider slider, out TextBox box)
    {
        var row = new Grid { Name = name + "Row", ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var s = slider = PaintSlider(name, min, max, value);
        s.SmallChange = step; s.LargeChange = step;
        AddAt(row, s, column: 1);
        var b = box = new TextBox { Name = name + "Box", FontSize = GizmoFontSize, MinHeight = 0, MinWidth = 0, Height = GizmoFrameHeight, Width = 52,
            Padding = new Thickness(4, 0), VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Right,
            CornerRadius = new CornerRadius(2), Margin = new Thickness(8, 0, 0, 0) };
        AddAt(row, b, column: 2);
        string Shown() => s.Value.ToString("0.00", CultureInfo.InvariantCulture);
        void Commit()
        {
            if (double.TryParse((b.Text ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var typed) && double.IsFinite(typed))
                s.Value = Math.Clamp(typed, min, max);
            b.Text = Shown();
        }
        s.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty && !b.IsKeyboardFocusWithin) b.Text = Shown(); };
        b.LostFocus += (_, _) => Commit();
        b.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Commit(); } };
        b.Text = Shown();
        return row;
    }

    /// <summary>The view without the bed: the scene of the model parts with the explosion, the section view kept off, the camera framing
    /// the parts (the prepare view's camera comes back on leaving). With an engine that holds the independent assembly model, "enter"
    /// runs first (derive and sync) and the view shows that model.</summary>
    private void EnterAssemblyView()
    {
        assemblyPrepareCamera ??= viewport.SaveCamera();
        viewport.AssemblyView = true;
        assemblyViewSeenSlice = editor.Document.Snapshot().SliceRevision;
        editor.PaintMeshes ??= () => AssemblyViewActive && assemblyViewMeshes.Length > 0 ? AssemblyPaintMeshes() : null;
        assemblySectionNormal = null;
        if (assemblySection is not null) assemblySection.Value = 0;
        refreshingAssemblyView = true;
        try { assemblySelectionMode!.SelectedIndex = editor.Selection is { IsEmpty: false, Mode: Vela.Application.SelectionMode.Volume } ? 1 : 0; }
        finally { refreshingAssemblyView = false; }
        assemblyModelMode = false;
        assemblyViewPanel!.IsVisible = true;
        assemblyReturnLayer!.IsVisible = true;
        if (editor.AssemblyModelServed || editor.AssemblyEditEngine is not null)
        {
            var previous = AssemblyViewOperation ?? Task.CompletedTask;
            AssemblyViewOperation = EnterAssemblyModelViewAsync(previous);
            return;
        }
        ShowEnteredAssemblyView();
    }

    internal Task? AssemblyViewOperation { get; private set; }

    /// <summary>The view shows the engine's assembly model (false: the prepare model at assembly positions).</summary>
    internal bool AssemblyModelShown => AssemblyViewActive && assemblyModelMode;
    private bool assemblyModelMode;

    private async Task EnterAssemblyModelViewAsync(Task previous)
    {
        try { await previous; } catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
        if (closing || !AssemblyViewActive) return;
        var entered = await AssemblyModelStepAsync(ct => Untyped(editor.EnterAssemblyModelAsync(ct)));
        if (closing || !AssemblyViewActive) return;
        if (!entered.IsSuccess)
        {
            CloseAssemblyView(); UpdateAvailability();
            status.Text = OperationFailureText.Line(SceneOperation.AssemblyView, entered.ErrorCode, entered.Message);
            return;
        }
        assemblyModelMode = editor.AssemblyModel is not null;
        if (assemblyModelMode) editor.SetAssemblySelection(true);
        ShowEnteredAssemblyView();
        UpdateAvailability();
    }

    private static async Task<KernelResult> Untyped<T>(Task<KernelResult<T>> task) { var r = await task; return new(r.ErrorCode, r.Message); }

    private void ShowEnteredAssemblyView()
    {
        shownOverlayKey = null;
        RenderAssemblyView();
        viewport.FitModelParts();
        RefreshPaint();
        ApplySelection();
        RefreshAssemblyViewPanel();
    }

    /// <summary>One operation on the assembly model: busy while it runs; the slice revision it leaves is the view's (an in-place
    /// publish is no painting step of the view's undo order).</summary>
    private async Task<KernelResult> AssemblyModelStepAsync(Func<CancellationToken, Task<KernelResult>> work)
    {
        busy = true; UpdateAvailability();
        assemblyHistoryRunning = true;
        KernelResult result;
        try { result = await work(CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        finally { busy = false; assemblyHistoryRunning = false; }
        assemblyViewSeenSlice = editor.Document.Snapshot().SliceRevision;
        if (closing) return result;
        if (!result.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("ui-error", "Assembly model: " + result.ErrorCode + " " + result.Message);
        ApplySceneChange();
        return result;
    }

    /// <summary>The prepare view's scene, selection and camera again; the explosion only ever changed what was drawn. "Leave" writes the
    /// assembly parts' colours back to the prepare model and the assembly model into the project's assembly_model.json text.</summary>
    private void LeaveAssemblyView()
    {
        if (ActiveGizmo != GizmoKind.None) CloseGizmo();
        if (SurfaceToolActive) CloseSurfaceTool();
        if (PaintModeActive) SetPaintMode(false);
        // the painting steps made in the view stay in the prepare history only
        assemblyViewUndo.RemoveAll(x => !x); assemblyViewRedo.RemoveAll(x => !x);
        assemblyViewSeenSlice = -1;
        var leaveModel = assemblyModelMode;
        assemblyModelMode = false;
        if (editor.AssemblySelectionActive) editor.SetAssemblySelection(false);
        viewport.AssemblyView = false;
        viewport.AssemblyClipPlane = null;
        assemblyViewMeshes = []; assemblyPaintInstance = null;
        viewport.SetScene(editor.Meshes);
        viewport.SetSelection(editor.Selection.IsEmpty ? null : editor.Selection.Contains);
        if (assemblyPrepareCamera is { } camera) viewport.RestoreCamera(camera);
        assemblyPrepareCamera = null;
        if (assemblyViewPanel is not null) assemblyViewPanel.IsVisible = false;
        if (assemblyReturnLayer is not null) assemblyReturnLayer.IsVisible = false;
        shownOverlayKey = null;
        RefreshPaint();
        if (leaveModel && !closing)
        {
            var load = editor.Document.LoadGeneration;
            var previous = AssemblyViewOperation ?? Task.CompletedTask;
            AssemblyViewOperation = LeaveAssemblyModelAsync(previous, load);
        }
    }

    private async Task LeaveAssemblyModelAsync(Task previous, long load)
    {
        try { await previous; } catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
        if (closing || editor.Document.LoadGeneration != load || AssemblyViewActive) return;
        var left = await AssemblyModelStepAsync(ct => Untyped(editor.LeaveAssemblyModelAsync(ct)));
        if (!left.IsSuccess && !closing) status.Text = OperationFailureText.Line(SceneOperation.AssemblyView, left.ErrorCode, left.Message);
    }

    /// <summary>The model parts drawn where the assembly view puts them: the instance's and the part's assembly matrices (an engine
    /// without them: the print matrices), M = I_asm·V_asm, then the explosion M.translate((offset_to_assembly + V_asm offset)·(ratio - 1))
    /// and the push between objects, or with an explosion plan in the project the plan's staged movement (<see cref="AssemblyExplosion"/>).
    /// Nothing enters the Document, undo or slicing: only the drawn transforms change.</summary>
    private void RenderAssemblyView()
    {
        var ratio = (float)AssemblyExplosionRatio;
        var scene = AssemblySceneJson;
        var parts = new List<AssemblyExplosion.Part>();
        var model = assemblyModelMode ? editor.AssemblyModel : null;
        foreach (var mesh in model?.Meshes ?? editor.Meshes.Where(m => m.IsModelPart))
        {
            if (scene is { } json && AssemblyMatrix(json, mesh) is { } m)
                parts.Add(new(mesh, m.Matrix, m.Offset + new Vector3((float)m.Volume[3], (float)m.Volume[7], (float)m.Volume[11]), m.Offset != Vector3.Zero));
            else parts.Add(new(mesh, mesh.Transform.ToArray(), Vector3.Zero, false));
        }
        var drawn = AssemblyExplosion.Transforms(parts, ratio, AssemblyPlanLayout(model));
        assemblyViewMeshes = [.. parts.Select((p, k) => new RenderMesh(p.Mesh.Mesh, drawn[k], p.Mesh.Color, p.Mesh.MaterialSlot)
            { ObjectIndex = p.Mesh.ObjectIndex, InstanceIndex = p.Mesh.InstanceIndex, VolumeIndex = p.Mesh.VolumeIndex, VolumeType = p.Mesh.VolumeType })];
        viewport.SetScene(assemblyViewMeshes);
        viewport.SetSelection(editor.Selection.IsEmpty ? null : editor.Selection.Contains);
        if (viewport.AssemblyClipPlane is not null) ApplyAssemblySection();
        RefreshAssemblyViewPanel();
    }

    private AssemblyModelScene? assemblyPlanSource;
    private AssemblyExplosion.PlanLayout? assemblyPlanLayout;

    /// <summary>The project's explosion plan laid out on the assembly model's parts (kept per model: the layout does not depend on
    /// the ratio); null without a usable plan.</summary>
    internal AssemblyExplosion.PlanLayout? AssemblyPlanLayout(AssemblyModelScene? model)
    {
        if (model?.ExplosionPlan is not { } plan) return null;
        if (!ReferenceEquals(assemblyPlanSource, model))
        {
            assemblyPlanSource = model;
            assemblyPlanLayout = AssemblyExplosion.Layout([.. model.Meshes.Select(m => new AssemblyExplosion.Part(m, m.Transform.ToArray(), Vector3.Zero, false))], plan);
        }
        return assemblyPlanLayout;
    }

    private SceneGeometry? assemblySceneSource;
    private JsonElement? assemblySceneJson;

    /// <summary>The engine's scene with the assembly matrices in place of the print ones: the move and rotate tools, their panels and
    /// the measure tool read and write it in the assembly view. Null without a scene.</summary>
    internal JsonElement? AssemblySceneJson
    {
        get
        {
            if (editor.Document.Snapshot().Geometry is not { } geometry) return null;
            if (assemblyModelMode) return editor.AssemblyModel?.Json;   // already in assembly matrices
            if (ReferenceEquals(assemblySceneSource, geometry) && assemblySceneJson is { } cached) return cached;
            var scene = geometry.Json;
            var node = System.Text.Json.Nodes.JsonNode.Parse(scene.GetRawText())!;
            if (node["objects"] is System.Text.Json.Nodes.JsonArray objects)
                foreach (var o in objects)
                {
                    foreach (var key in new[] { "instances", "volumes" })
                        if (o?[key] is System.Text.Json.Nodes.JsonArray items)
                            foreach (var item in items.OfType<System.Text.Json.Nodes.JsonObject>())
                                if ((item["assemble_transform"] ?? item["assembleTransform"]) is { } assemble) item["transform"] = assemble.DeepClone();
                }
            assemblySceneSource = geometry;
            assemblySceneJson = JsonSerializer.SerializeToElement(node);
            return assemblySceneJson;
        }
    }

    /// <summary>The mesh's assembly matrix I_asm·V_asm (row-major 4×4), V_asm alone, and the instance's offset_to_assembly; null when
    /// the scene does not name the mesh.</summary>
    private static (float[] Matrix, double[] Volume, Vector3 Offset)? AssemblyMatrix(JsonElement scene, RenderMesh mesh)
    {
        try
        {
            var i = ModelTransforms.InstanceMatrix(scene, mesh.ObjectIndex, mesh.InstanceIndex);
            var v = ModelTransforms.VolumeMatrix(scene, mesh.ObjectIndex, mesh.VolumeIndex);
            var offset = Vector3.Zero;
            var instance = scene.GetProperty("objects")[mesh.ObjectIndex].GetProperty("instances")[mesh.InstanceIndex];
            if ((instance.TryGetProperty("offset_to_assembly", out var o) || instance.TryGetProperty("offsetToAssembly", out o)) && o.GetArrayLength() == 3)
                offset = new((float)o[0].GetDouble(), (float)o[1].GetDouble(), (float)o[2].GetDouble());
            return (ModelTransforms.Multiply(i, v).Select(x => (float)x).ToArray(), v, offset);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or FormatException)
        { return null; }
    }

    /// <summary>Move, rotate and measure work in the assembly view only at the explosion ratio 1, and not while an operation runs.</summary>
    private bool AssemblyToolsAtRest => Math.Abs(AssemblyExplosionRatio - 1) < 1e-2 && !busy;

    // The steps made in the assembly view, newest last: true for an assembly edit (EditorSession's own assembly stack), false for a
    // document step made there (colour painting). Assembly edits stay across view switches; a document step leaves with the view.
    private readonly List<bool> assemblyViewUndo = [], assemblyViewRedo = [];
    private long assemblyViewSeenSlice = -1;
    private bool assemblyHistoryRunning;

    /// <summary>A move or rotation made in the assembly view: the assembly matrices are published in place (no prepare history step,
    /// the slices stay current), one step on the assembly undo stack.</summary>
    private async Task CommitAssemblyTransformsAsync(IReadOnlyList<TransformEdit> edits)
    {
        var revision = editor.Document.Revision;
        KernelResult result;
        assemblyHistoryRunning = true;
        try { result = assemblyModelMode ? await editor.CommitAssemblyModelTransformsAsync(edits) : await editor.CommitAssemblyEditAsync(edits, revision); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { assemblyHistoryRunning = false; }
        viewport.CancelMove();
        viewport.CancelTransformGizmo();
        if (closing) return;
        if (!result.IsSuccess)
        {
            if (AssemblyViewActive) RenderAssemblyView();
            ReportEditFailure("assembly move", result.ErrorCode, result.Message);
            return;
        }
        assemblyViewUndo.Add(true); assemblyViewRedo.Clear();
        assemblyViewSeenSlice = editor.Document.Snapshot().SliceRevision;
        status.Text = "";
        ApplySceneChange();
    }

    private void NoteAssemblyViewDocumentStep()
    {
        if (!AssemblyViewActive || assemblyHistoryRunning) { assemblyViewSeenSlice = -1; return; }
        var now = editor.Document.Snapshot().SliceRevision;
        if (assemblyViewSeenSlice >= 0 && now != assemblyViewSeenSlice && editor.Document.CanUndo) { assemblyViewUndo.Add(false); assemblyViewRedo.Clear(); }
        assemblyViewSeenSlice = now;
    }

    /// <summary>Undo / redo in the assembly view: the newest step made there, an assembly edit (in place) or a painting step (the
    /// document history, then the assembly positions put back).</summary>
    private async Task RunAssemblyViewHistoryAsync(SceneHistoryCommand command)
    {
        var from = command == SceneHistoryCommand.Undo ? assemblyViewUndo : assemblyViewRedo;
        var to = command == SceneHistoryCommand.Undo ? assemblyViewRedo : assemblyViewUndo;
        if (from.Count == 0) return;
        var assembly = from[^1];
        busy = true; UpdateAvailability();
        assemblyHistoryRunning = true;
        KernelResult result;
        try
        {
            result = await SceneWorkAsync(command == SceneHistoryCommand.Undo ? UndoingText : RedoingText, async () =>
            {
                if (assembly) return assemblyModelMode ? await editor.ExecuteAssemblyModelHistoryAsync(command) : await editor.ExecuteAssemblyHistoryAsync(command);
                string? notice = null;
                if (editor.Document.Snapshot().ProjectAuthority is null)
                {
                    if (!(command == SceneHistoryCommand.Undo ? editor.Document.Undo() : editor.Document.Redo())) return new KernelResult(ErrorCode.Success);
                }
                else
                {
                    var h = await editor.ExecuteHistoryAsync(command, editor.Document.Revision);
                    if (!h.IsSuccess) return h;
                    notice = h.Message;
                }
                // the assembly model takes the prepare part's painting again
                var synced = assemblyModelMode ? await editor.SyncAssemblyModelAfterDocumentStepAsync(historyRan: true) : await editor.ReconcileAssemblyLayerAsync();
                return synced.IsSuccess && !string.IsNullOrWhiteSpace(notice) ? new KernelResult(ErrorCode.Success, notice) : synced;
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        finally { busy = false; assemblyHistoryRunning = false; }
        if (closing) return;
        if (result.IsSuccess) { from.RemoveAt(from.Count - 1); to.Add(assembly); }
        assemblyViewSeenSlice = editor.Document.Snapshot().SliceRevision;
        status.Text = CliHistoryNotice = result.IsSuccess ? HistoryNotice(result) : OperationFailureText.Line(SceneOperation.History, result.ErrorCode, result.Message);
        ApplySceneChange();
    }

    /// <summary>The status line after an undo / redo that succeeded: empty, or the notice of a step the engine could only take part
    /// of (EditorSession.ProjectHistoryPartlyUndone / ProjectHistoryPartlyRedone), in the UI language.</summary>
    private static string HistoryNotice(KernelResult result) => string.IsNullOrWhiteSpace(result.Message) ? "" : LocalText.Get(result.Message);

    /// <summary>After a prepare-view undo / redo the assembly positions go back to the assembly layer's (the prepare history never
    /// moves them).</summary>
    private async Task ReconcileAssemblyAfterHistoryAsync()
    {
        // the independent assembly model is put back from its current snapshot before the next "enter"
        if (editor.AssemblyModelServed) { editor.NoteDocumentHistoryRan(); return; }
        assemblyHistoryRunning = true;
        KernelResult result;
        try { result = await editor.ReconcileAssemblyLayerAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        finally { assemblyHistoryRunning = false; }
        if (closing) return;
        if (!result.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("ui-error", "Assembly positions after undo: " + result.ErrorCode + " " + result.Message);
        ApplySceneChange();
    }

    /// <summary>The section ratio now (0..1).</summary>
    internal double AssemblySectionRatio => assemblySection?.Value ?? 0;

    /// <summary>slicer-cli ui assembly_view --explosion / --section: the sliders' values set like a drag to that value (clamped to the
    /// slider's range), through the sliders' own change handlers. False outside the assembly view.</summary>
    internal bool SetAssemblyViewSliders(double? explosion, double? section)
    {
        if (!AssemblyViewActive || assemblyExplosion is null || assemblySection is null) return false;
        if (explosion is { } e) assemblyExplosion.Value = Math.Clamp(e, assemblyExplosion.Minimum, assemblyExplosion.Maximum);
        if (section is { } s) assemblySection.Value = Math.Clamp(s, assemblySection.Minimum, assemblySection.Maximum);
        return true;
    }

    /// <summary>The parts as the assembly view draws them now (exploded).</summary>
    internal IReadOnlyList<RenderMesh> AssemblyViewDrawn => assemblyViewMeshes;

    /// <summary>The section normal points toward the camera when first moved off 0 or after "Reset direction" (the ratio stays), then is
    /// kept; d = n·c + R - 2R·ratio over the parts drawn (their box, exploded).</summary>
    private void ApplyAssemblySection()
    {
        var ratio = assemblySection?.Value ?? 0;
        if (!AssemblyViewActive || ratio <= 0 || viewport.ModelPartBounds() is not { } bounds)
        { viewport.AssemblyClipPlane = null; if (ratio <= 0) assemblySectionNormal = null; RefreshAssemblySectionCaption(); return; }
        var normal = assemblySectionNormal ??= Vector3.Normalize(viewport.Camera.Backward);
        var radius = (bounds.Maximum - bounds.Minimum).Length() / 2;
        viewport.AssemblyClipPlane = new Vector4(normal, Vector3.Dot(normal, bounds.Center) + radius - 2 * radius * (float)ratio);
        RefreshAssemblySectionCaption();
    }

    private void RefreshAssemblySectionCaption()
    {
        var moved = (assemblySection?.Value ?? 0) > 0;
        if (assemblySectionCaption is not null) assemblySectionCaption.IsVisible = !moved;
        if (assemblyResetDirection is not null) assemblyResetDirection.IsVisible = moved;
    }

    /// <summary>Part picks parts with a plain click; switching keeps the selection.</summary>
    private void OnAssemblySelectionModeChanged() => RefreshAssemblyViewPanel();

    /// <summary>The panel's texts and the "Assembly Info" of the selection's box in the exploded view: "Volume:" is that box's x · y ·
    /// z, not the mesh volume.</summary>
    private void RefreshAssemblyViewPanel()
    {
        if (assemblyViewPanel is null || !AssemblyViewActive) return;
        if (assemblySelectionMode is { } mode)
        {
            var labels = new[] { LocalText.Get("Object"), LocalText.Get("Part") };
            if (mode.ItemsSource is not string[] previous || !previous.SequenceEqual(labels))
            {
                var selected = mode.SelectedIndex; refreshingAssemblyView = true;
                try { mode.ItemsSource = labels; mode.SelectedIndex = selected; } finally { refreshingAssemblyView = false; }
            }
        }
        var selection = editor.Selection;
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        if (!selection.IsEmpty)
            foreach (var mesh in assemblyViewMeshes.Where(selection.Contains))
            {
                var t = mesh.Transform; var v = mesh.Mesh.Vertices;
                for (var i = 0; i + 2 < v.Length; i += 3)
                {
                    var p = new Vector3(t[0] * v[i] + t[1] * v[i + 1] + t[2] * v[i + 2] + t[3], t[4] * v[i] + t[5] * v[i + 1] + t[6] * v[i + 2] + t[7],
                        t[8] * v[i] + t[9] * v[i + 1] + t[10] * v[i + 2] + t[11]);
                    min = Vector3.Min(min, p); max = Vector3.Max(max, p);
                }
            }
        var shown = min.X <= max.X;
        assemblyInfo!.IsVisible = shown;
        if (assemblyInfo is Border { Child: Control inner }) inner.IsVisible = shown;
        if (!shown) return;
        var size = max - min;
        var c = CultureInfo.InvariantCulture;
        assemblyInfoVolume!.Text = LocalText.Get("Volume:") + ((double)size.X * size.Y * size.Z).ToString("0.00", c);
        assemblyInfoSize!.Text = LocalText.Get("Size:") + size.X.ToString("0.00", c) + " x " + size.Y.ToString("0.00", c) + " x " + size.Z.ToString("0.00", c);
    }
}
