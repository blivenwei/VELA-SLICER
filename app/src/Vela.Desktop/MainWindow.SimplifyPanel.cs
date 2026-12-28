using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Notifications;

namespace Vela.Desktop;

// The simplify tool as in Bambu Studio: a non-modal window with a title bar at the top left of the 3D view just below the
// toolbar. The preview is computed in the background each time a setting changes (a running computation is cancelled and
// restarted) and drawn in place of the part. Apply replaces the part's mesh in one undo step and closes; Cancel, the close
// button and Esc close. The look is this application's; the window is a card in the 3D view, movable by its title bar.
public sealed partial class MainWindow
{
    // Design sizes (px at 96 DPI).
    internal const double SimplifyWindowWidth = 365, SimplifyBorder = 24, SimplifyRowGap = 12, SimplifyBlockPadX = 8, SimplifyBlockPadY = 16,
        SimplifyMethodRow = 193, SimplifyGaugeWidth = 140, SimplifyGaugeHeight = 4, SimplifyInfoGap = 4, SimplifyLevelHeight = 16,
        SimplifyButtonWidth = 60, SimplifyButtonHeight = 24;
    /// <summary>Detail level → maximal quadric error, from the highest detail to the lowest.</summary>
    internal static readonly float[] SimplifyMaxErrors = [1e-3f, 1e-2f, 0.1f, 0.5f, 1f];
    internal static readonly string[] SimplifyDetailCaptions = ["Extra high", "High", "Medium", "Low", "Extra low"];
    /// <summary>Model names longer than this are shortened.</summary>
    internal const int SimplifyMaxNameChars = 30;
    /// <summary>The original's notice when the mesh change cleared painting (Snapmaker Orca 2.4.1 Plater::clear_before_change_mesh,
    /// Plater.cpp:23484; the catalogue carries its translation).</summary>
    internal const string SimplifyPaintRemovedText = "Custom supports and color painting were removed before repairing.";

    private static readonly IBrush SimplifyLine = ThemePalette.Brush("#EEEEEE", "#45454C");
    private static readonly IBrush SimplifyBlock = ThemePalette.Brush("#F5F5F5", "#38383E");
    private static readonly IBrush SimplifyMark = ThemePalette.Brush("#CECECE", "#6C6C72");

    internal sealed record SimplifyTarget(int Object, int Volume, RenderMesh Mesh, string Name, int Triangles);
    /// <summary>The method and the value the preview is computed with.</summary>
    internal sealed record SimplifyConfig(bool UseCount, float MaxError, uint WantedCount);
    private sealed record SimplifyResult(SimplifyTarget Target, SimplifyConfig Config, float[] Vertices, int[] Triangles, float[] Shown);

    private Border? simplifyPanel;
    private Control? simplifySceneHost;
    private bool simplifyOpen, simplifyMoved, simplifyApplying;
    private SimplifyTarget? simplifyTarget;
    private SceneSelection? simplifySelection;
    // kept for the session: the method is kept when another part is chosen, the values start from their defaults
    private bool simplifyUseCount;
    private int simplifyDetail = 2;
    private float simplifyRatio = 50f;
    private bool simplifyWireframe;
    private CancellationTokenSource? simplifyCancel;
    private Task? simplifyWorker;
    private SimplifyConfig? simplifyRunConfig;
    private SimplifyTarget? simplifyRunTarget;
    private bool simplifyRunning, simplifyCancelling;
    private int simplifyProgress, simplifyProgressPosted = -1;
    private SimplifyResult? simplifyResult;
    private long simplifyWireVersion;
    private bool simplifyRefreshing;

    private TextBlock? simplifyNameValue, simplifyTriangleValue, simplifyResultLabel, simplifyDetailCaption, simplifyGaugeText;
    private ComboBox? simplifyMethodCombo;
    private Control? simplifyDetailRow, simplifyRatioRow;
    private SimplifyLevelSlider? simplifyDetailSlider;
    private Slider? simplifyRatioSlider;
    private TextBox? simplifyRatioInput;
    private CheckBox? simplifyWireframeBox;
    private ProgressBar? simplifyGauge;
    private Button? simplifyApply, simplifyCancelButton;

    internal bool SimplifyOpen => simplifyOpen;
    internal SimplifyTarget? SimplifyTargetShown => simplifyTarget;
    internal int? SimplifyPreviewTriangles => SimplifyPreviewCurrent ? simplifyResult!.Triangles.Length / 3 : null;
    internal bool SimplifyRunning => simplifyRunning;
    internal Task? SimplifyApplyTask { get; private set; }
    internal Border? SimplifyPanelControl => simplifyPanel;
    internal Task? SimplifyWorkerTask => simplifyWorker;
    /// <summary>Test seam: the engine call of Apply (object, part, triangles; default EditorSession.SimplifyPartAsync).</summary>
    internal Func<int, int, int, Task<KernelResult>>? SimplifyRunner { get; set; }

    private SimplifyConfig SimplifyCurrentConfig(SimplifyTarget target) =>
        new(simplifyUseCount, SimplifyMaxErrors[Math.Clamp(simplifyDetail, 0, 4)], SimplifyWantedCount(simplifyRatio, target.Triangles));

    /// <summary>The triangles left after removing <paramref name="ratio"/> percent.</summary>
    internal static uint SimplifyWantedCount(float ratio, int triangles) =>
        ratio <= 0f ? (uint)triangles : ratio >= 100f ? 0u : (uint)Math.Round(triangles * (100f - ratio) / 100f);

    private bool SimplifyPreviewCurrent => simplifyResult is { } r && simplifyTarget is { } t && ReferenceEquals(r.Target, t) && r.Config == SimplifyCurrentConfig(t);

    // ---- availability, opening ----

    /// <summary>Why the tool cannot open now, else null (one whole object or one part; one instance, ordinary parts only). A painted part
    /// opens as in the original (GLGizmoSimplify::on_is_activable has no paint check); Apply clears the object's painting.</summary>
    private string? SimplifyReason() => SimplifyTargetOf(out var reason) is null ? reason : null;

    private SimplifyTarget? SimplifyTargetOf(out string? reason)
    {
        reason = null;
        if (busy || closing || editor.IsSlicing) { reason = LocalText.Get("Wait for the current operation to finish."); return null; }
        if (IsPreviewMode || PaintModeActive || CutToolActive) { reason = LocalText.Get("Return to Prepare and finish the active tool first."); return null; }
        if (EngineReason("geometry-tools", "project-geometry-tools") is { } engine) { reason = engine; return null; }
        var selection = editor.Selection;
        if (selection.IsEmpty || selection.Items.Length != 1) { reason = LocalText.Get("Please select single object."); return null; }
        var item = selection.Items[0];
        var meshes = editor.Meshes;
        var parts = meshes.Where(m => m.ObjectIndex == item.ObjectIndex && m.VolumeIndex >= 0).Select(m => m.VolumeIndex).Distinct().ToArray();
        var volume = item.VolumeIndex >= 0 ? item.VolumeIndex : parts.Length == 1 ? parts[0] : -1;
        if (volume < 0) { reason = LocalText.Get("Simplification is currently only allowed when a single part is selected"); return null; }
        if (meshes.Where(m => m.ObjectIndex == item.ObjectIndex).Select(m => m.InstanceIndex).Distinct().Count() != 1)
        { reason = LocalText.Get("Topology tools require an object with one instance."); return null; }
        if (editor.GeometryToolsUnavailableReason("simplify", item.ObjectIndex) is { } native) { reason = LocalText.Get(native); return null; }
        var mesh = meshes.FirstOrDefault(m => m.ObjectIndex == item.ObjectIndex && m.VolumeIndex == volume);
        if (mesh is null || mesh.Mesh.Indices.Length < 3) { reason = LocalText.Get("Please select single object."); return null; }
        return new(item.ObjectIndex, volume, mesh, SimplifyPartName(item.ObjectIndex, volume), mesh.Mesh.Indices.Length / 3);
    }

    private string SimplifyPartName(int objectIndex, int volume)
    {
        var name = "";
        if (editor.Document.Snapshot().Geometry?.Json is { } json && json.TryGetProperty("objects", out var objects) && objectIndex < objects.GetArrayLength()
            && objects[objectIndex].TryGetProperty("volumes", out var volumes) && volume < volumes.GetArrayLength()
            && volumes[volume].TryGetProperty("name", out var n) && n.GetString() is { } text) name = text;
        return name.Length > SimplifyMaxNameChars ? name[..(SimplifyMaxNameChars - 3)] + "..." : name;
    }

    /// <summary>Opens the tool on the selection, or closes it when open (the menu opens it again for the new selection).</summary>
    internal void OpenSimplify()
    {
        if (!OpenAfterTransformFlush(OpenSimplify)) return;   // the tool reads the synchronised scene
        if (!CloseOtherModelTools(ModelToolOwner.Geometry, OpenSimplify)) return;
        if (simplifyOpen) CloseSimplify();
        if (SimplifyTargetOf(out var reason) is not { } target) { status.Text = reason ?? ""; UpdateAvailability(); return; }
        simplifyOpen = true; simplifyMoved = false; simplifyApplying = false;
        simplifySelection = editor.Selection;
        SimplifyRetarget(target);
        if (simplifyPanel is not null) simplifyPanel.IsVisible = true;
        Vela.Application.Diagnostics.AppLog.Info("simplify", $"opened on object {target.Object} part {target.Volume}, {target.Triangles} triangles");
        UpdateAvailability();
    }

    /// <summary>A newly chosen part: both values back to their defaults, the method kept.</summary>
    private void SimplifyRetarget(SimplifyTarget target)
    {
        simplifyTarget = target;
        simplifyDetail = 2; simplifyRatio = 50f;
        HideSimplifyPreview();
        SimplifyProcess();
        RefreshSimplifyPanel();
    }

    private void CloseSimplify()
    {
        if (!simplifyOpen && simplifyPanel is not { IsVisible: true }) return;
        simplifyOpen = false; simplifyTarget = null; simplifySelection = null; simplifyResult = null;
        simplifyCancel?.Cancel();
        if (simplifyRunning) simplifyCancelling = true;
        HideSimplifyPreview();
        if (simplifyPanel is not null) simplifyPanel.IsVisible = false;
        RefreshToolView();
    }

    /// <summary>From the availability refresh: another part restarts the tool, a selection it cannot work on closes it; a changed
    /// mesh (an undo, a repair) counts as another part.</summary>
    private void RefreshSimplifyAvailability()
    {
        if (!simplifyOpen || simplifyApplying) return;
        if (closing || IsPreviewMode || PaintModeActive || CutToolActive) { CloseSimplify(); return; }
        if (ReferenceEquals(simplifySelection, editor.Selection) && simplifyTarget is { } shown
            && editor.Meshes.Any(m => ReferenceEquals(m, shown.Mesh))) { RefreshSimplifyPanel(); return; }
        if (busy) { RefreshSimplifyPanel(); return; }
        simplifySelection = editor.Selection;
        var next = SimplifyTargetOf(out _);
        if (next is null) { CloseSimplify(); return; }
        if (simplifyTarget is { } current && current.Object == next.Object && current.Volume == next.Volume && ReferenceEquals(current.Mesh.Mesh, next.Mesh.Mesh))
        {
            // the same mesh in a new scene list: keep the settings and the preview, only follow the new scene's mesh
            simplifyTarget = next;
            if (simplifyResult is { } r) simplifyResult = r with { Target = next };
            ShowSimplifyPreview();
            RefreshSimplifyPanel();
            return;
        }
        SimplifyRetarget(next);
    }

    private bool TryHandleSimplifyKey(KeyEventArgs e)
    {
        // Esc closes the window the same as Cancel
        if (e.Key != Key.Escape || !simplifyOpen) return false;
        CloseSimplify(); UpdateAvailability(); e.Handled = true; return true;
    }

    // ---- the background computation ----

    /// <summary>Nothing when the preview (or the running computation) matches; a computation with old settings is cancelled and
    /// restarts itself when it has stopped; otherwise a new one starts on a copy of the mesh.</summary>
    private void SimplifyProcess()
    {
        if (!simplifyOpen || simplifyTarget is not { } target) return;
        var config = SimplifyCurrentConfig(target);
        var matches = ReferenceEquals(simplifyRunTarget, target) && simplifyRunConfig == config;
        if (simplifyRunning && matches || SimplifyPreviewCurrent) return;
        if (simplifyRunning) { simplifyCancel?.Cancel(); simplifyCancelling = true; return; }
        simplifyRunConfig = config; simplifyRunTarget = target; simplifyRunning = true; simplifyCancelling = false;
        simplifyProgress = 0; simplifyProgressPosted = -1;
        var cancel = simplifyCancel = new CancellationTokenSource();
        var ct = cancel.Token;
        var mesh = target.Mesh;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        simplifyWorker = Task.Run(() =>
        {
            var vertices = mesh.Mesh.Vertices.AsSpan().ToArray();
            var source = mesh.Mesh.Indices.AsSpan();
            var indices = new int[source.Length];
            for (var k = 0; k < source.Length; k++) indices[k] = (int)source[k];
            var (v, t) = QuadricEdgeCollapse.Simplify(vertices, indices, config.UseCount ? config.WantedCount : 0u, config.UseCount ? null : config.MaxError,
                SimplifyProgressFromWorker, ct);
            ct.ThrowIfCancellationRequested();
            return new SimplifyResult(target, config, v, t, SimplifyShownTriangles(mesh, v, t));
        }, ct).ContinueWith(task =>
        {
            if (ReferenceEquals(simplifyCancel, cancel)) { simplifyCancel = null; }
            cancel.Dispose();
            SimplifyWorkerFinished(task, started);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        RefreshSimplifyPanel();
    }

    /// <summary>The percent, shown on the UI thread once per change.</summary>
    private void SimplifyProgressFromWorker(int percent)
    {
        Volatile.Write(ref simplifyProgress, percent);
        if (Interlocked.Exchange(ref simplifyProgressPosted, percent) == percent) return;
        Dispatcher.UIThread.Post(RefreshSimplifyProgress);
    }

    /// <summary>The result is shown (even for older settings), then a newer setting restarts the work.</summary>
    private void SimplifyWorkerFinished(Task<SimplifyResult> task, long started)
    {
        simplifyRunning = false; simplifyCancelling = false;
        if (task.IsCompletedSuccessfully && simplifyOpen)
        {
            var r = task.Result;
            Vela.Application.Diagnostics.AppLog.Info("simplify", $"preview {r.Target.Triangles} -> {r.Triangles.Length / 3} triangles in "
                + $"{System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms ({(r.Config.UseCount ? "ratio" : "detail " + r.Config.MaxError.ToString(CultureInfo.InvariantCulture))})");
            if (simplifyTarget is { } t && t.Object == r.Target.Object && t.Volume == r.Target.Volume && ReferenceEquals(t.Mesh.Mesh, r.Target.Mesh.Mesh))
            {
                simplifyResult = r with { Target = t };
                ShowSimplifyPreview();
            }
        }
        else if (task.IsFaulted) Vela.Application.Diagnostics.AppLog.Warning("simplify", "preview failed: " + task.Exception?.GetBaseException().Message);
        if (simplifyOpen) SimplifyProcess();
        RefreshSimplifyPanel();
    }

    /// <summary>The preview's triangles in the scene layout, world space, the part's colour.</summary>
    private static float[] SimplifyShownTriangles(RenderMesh mesh, float[] vertices, int[] triangles)
    {
        var indices = new uint[triangles.Length];
        for (var k = 0; k < triangles.Length; k++) indices[k] = (uint)triangles[k];
        var shown = new float[triangles.Length * Vela.Rendering.SceneGeometry.Stride];
        var at = 0;
        Vela.Rendering.SceneGeometry.Append(shown, ref at, vertices, indices, mesh.Transform, Vela.Rendering.SceneGeometry.ForRendering(mesh.Color));
        return at == shown.Length ? shown : shown[..at];
    }

    /// <summary>The preview's edges once each, world space (the wireframe).</summary>
    internal static float[] SimplifyEdges(RenderMesh mesh, float[] vertices, int[] triangles)
    {
        var keys = new long[triangles.Length];
        for (var k = 0; k < triangles.Length; k += 3)
            for (var j = 0; j < 3; j++)
            {
                long a = triangles[k + j], b = triangles[k + (j + 1) % 3];
                keys[k + j] = a < b ? (a << 32) | b : (b << 32) | a;
            }
        Array.Sort(keys);
        var m = mesh.Transform;
        Vector3 World(long i) { var p = 3 * (int)i; float x = vertices[p], y = vertices[p + 1], z = vertices[p + 2];
            return new(m[0] * x + m[1] * y + m[2] * z + m[3], m[4] * x + m[5] * y + m[6] * z + m[7], m[8] * x + m[9] * y + m[10] * z + m[11]); }
        var lines = new List<float>(keys.Length * 3);
        for (var k = 0; k < keys.Length; k++)
        {
            if (k > 0 && keys[k] == keys[k - 1]) continue;
            var a = World(keys[k] >> 32); var b = World(keys[k] & 0xFFFFFFFFL);
            lines.Add(a.X); lines.Add(a.Y); lines.Add(a.Z); lines.Add(b.X); lines.Add(b.Y); lines.Add(b.Z);
        }
        return [.. lines];
    }

    /// <summary>The part hidden and the preview drawn in its place.</summary>
    private void ShowSimplifyPreview()
    {
        if (!simplifyOpen || simplifyResult is not { } r) return;
        var meshes = viewport.SceneMeshes;
        var hidden = new Dictionary<int, Matrix4x4?>();
        for (var i = 0; i < meshes.Count; i++)
            if (meshes[i].ObjectIndex == r.Target.Object && meshes[i].VolumeIndex == r.Target.Volume) hidden[i] = null;
        viewport.SetMeshPreview(hidden, null);
        viewport.SetDecalSolid(new(r.Shown, [], [], [Matrix4x4.Identity]));
        UpdateSimplifyWireframe();
    }

    private void UpdateSimplifyWireframe()
    {
        var version = ++simplifyWireVersion;
        if (!simplifyOpen || !simplifyWireframe || simplifyResult is not { } r) { viewport.SetWireframe(null); return; }
        _ = Task.Run(() => SimplifyEdges(r.Target.Mesh, r.Vertices, r.Triangles)).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && version == simplifyWireVersion && simplifyOpen && simplifyWireframe) viewport.SetWireframe(t.Result);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void HideSimplifyPreview()
    {
        simplifyWireVersion++;
        viewport.SetWireframe(null);
        viewport.SetDecalSolid(null);
        viewport.SetMeshPreview(null, null);
    }

    // ---- apply ----

    /// <summary>The part gets the preview's mesh in one undo step and the tool closes. The engine makes the mesh again with the
    /// preview's triangle count and, as the original's clear_before_change_mesh, clears the painting of every part of the object in
    /// the same step (one undo brings back mesh and painting); a notice then says so.</summary>
    private async Task ApplySimplifyAsync()
    {
        if (!simplifyOpen || simplifyApplying || simplifyRunning || !SimplifyPreviewCurrent || simplifyResult is not { } r) return;
        var target = r.Target; var count = r.Triangles.Length / 3;
        simplifyApplying = true;
        CloseSimplify();
        simplifyApplying = false;
        if (count >= target.Triangles || count < 4) { UpdateAvailability(); return; }
        if (busy || closing || !(await PrepareWorkspaceNavigationAsync()).IsSuccess) { UpdateAvailability(); return; }
        var painted = editor.Document.Snapshot().Paint is { IsEmpty: false } paint && paint.Volumes.Any(p => p.ObjectIndex == target.Object);
        busy = true; UpdateAvailability(); KernelResult result;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { result = await SceneWorkAsync("Processing model...", () => SimplifyRunner?.Invoke(target.Object, target.Volume, count) ?? editor.SimplifyPartAsync(target.Object, target.Volume, count)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        Vela.Application.Diagnostics.AppLog.Info("simplify", $"applied {target.Triangles} -> {count} triangles: {result.ErrorCode} in "
            + $"{System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
        if (closing) return;
        if (result.IsSuccess)
        {
            ApplySceneChange();
            if (painted)
                Notifications.Push(new Notification { Kind = NotificationKind.Custom, Level = NotificationLevel.PrintInfo, Text = LocalText.Get(SimplifyPaintRemovedText),
                    Key = "simplify-paint", DurationSeconds = NotificationCenter.StandardDuration(NotificationLevel.PrintInfo) });
        }
        else { UpdateAvailability(); await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Simplify); }
    }

    // ---- the window ----

    private Control CreateSimplifyPanel()
    {
        var body = new StackPanel { Name = "SimplifyBody", Margin = new Thickness(SimplifyBorder) };
        var content = SimplifyWindowWidth - 2 * SimplifyBorder;

        StackPanel Info(string label, out TextBlock value, double top)
        {
            value = new TextBlock { Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center };
            return new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, top, 0, 0),
                Children = { localized.Bind(new TextBlock { VerticalAlignment = VerticalAlignment.Center }, label, LocalizedTarget.Text), value } };
        }
        body.Children.Add(Info("Mesh name:", out var nameValue, 0)); simplifyNameValue = nameValue; nameValue.Name = "SimplifyMeshName";
        body.Children.Add(Info("Triangle count:", out var triangleValue, SimplifyInfoGap)); simplifyTriangleValue = triangleValue; triangleValue.Name = "SimplifyTriangleCount";

        body.Children.Add(new Border { Height = 1, Background = SimplifyLine, Margin = new Thickness(0, SimplifyRowGap, 0, 0) });

        simplifyMethodCombo = new ComboBox { Name = "SimplifyMethod", MinHeight = 28, VerticalAlignment = VerticalAlignment.Center,
            Items = { new ComboBoxItem { Name = "SimplifyMethodDetail" }, new ComboBoxItem { Name = "SimplifyMethodRatio" } }, SelectedIndex = 0 };
        simplifyMethodCombo.SelectionChanged += (_, _) =>
        {
            if (simplifyRefreshing || !simplifyOpen || simplifyMethodCombo.SelectedIndex < 0) return;
            var useCount = simplifyMethodCombo.SelectedIndex == 1;
            if (useCount == simplifyUseCount) return;
            simplifyUseCount = useCount; SimplifyProcess(); RefreshSimplifyPanel();
        };
        var methodLabel = localized.Bind(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, "Simplification method", LocalizedTarget.Text);
        var methodRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto"), Margin = new Thickness(0, SimplifyRowGap, 0, 0) };
        methodRow.Children.Add(methodLabel);
        Grid.SetColumn(simplifyMethodCombo, 1); methodRow.Children.Add(simplifyMethodCombo);
        methodLabel.SizeChanged += (_, _) => simplifyMethodCombo.MinWidth = Math.Min(content - methodLabel.Bounds.Width - 8, Math.Max(SimplifyMethodRow - methodLabel.Bounds.Width - 8, 120));
        body.Children.Add(methodRow);

        var sliderWidth = content - 2 * SimplifyBlockPadX - 2 * 12 - 72;
        simplifyDetailSlider = new SimplifyLevelSlider(5, 2) { Name = "SimplifyDetailSlider", Width = sliderWidth, Height = SimplifyLevelHeight + 12,
            Track = SimplifyMark, Ring = ShellStyles.Accent, VerticalAlignment = VerticalAlignment.Center };
        simplifyDetailSlider.ValueChanged += value =>
        {
            if (simplifyRefreshing || !simplifyOpen) return;
            value = Math.Clamp(value, 0, 4);
            if (value == simplifyDetail) return;
            simplifyDetail = value; SimplifyProcess(); RefreshSimplifyPanel();
        };
        simplifyDetailCaption = new TextBlock { Name = "SimplifyDetailCaption", Foreground = ShellStyles.Accent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var detail = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        detail.Children.Add(simplifyDetailSlider);
        Grid.SetColumn(simplifyDetailCaption, 1); detail.Children.Add(simplifyDetailCaption);
        simplifyDetailRow = detail;

        simplifyRatioSlider = new Slider { Name = "SimplifyRatioSlider", Minimum = 0, Maximum = 100, Value = 50, Width = sliderWidth, VerticalAlignment = VerticalAlignment.Center,
            IsSnapToTickEnabled = true, TickFrequency = 1 };
        simplifyRatioSlider.ValueChanged += (_, e) => SimplifyRatioChanged((float)e.NewValue);
        simplifyRatioInput = new TextBox { Name = "SimplifyRatioInput", Width = 64, MinHeight = 26, Padding = new Thickness(4, 2), HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };
        void TypedRatio()
        {
            if (simplifyRefreshing || simplifyRatioInput.Text is not { } text) return;
            if (float.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
                || float.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) SimplifyRatioChanged(Math.Clamp(value, 0f, 100f));
        }
        simplifyRatioInput.KeyDown += (_, e) => { if (e.Key == Key.Enter) { TypedRatio(); e.Handled = true; } };
        simplifyRatioInput.LostFocus += (_, _) => TypedRatio();
        var ratioValue = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { simplifyRatioInput, new TextBlock { Text = "%", Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center } } };
        var ratio = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        ratio.Children.Add(simplifyRatioSlider);
        Grid.SetColumn(ratioValue, 1); ratio.Children.Add(ratioValue);
        simplifyRatioRow = ratio;

        body.Children.Add(new Border { Name = "SimplifyBlock", Background = SimplifyBlock, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, SimplifyRowGap, 0, 0),
            Padding = new Thickness(SimplifyBlockPadX, SimplifyBlockPadY), Child = new Panel { Children = { detail, ratio } } });

        simplifyResultLabel = new TextBlock { Name = "SimplifyResultCount", Foreground = ShellStyles.MutedInk, Margin = new Thickness(0, SimplifyRowGap, 0, 0) };
        body.Children.Add(simplifyResultLabel);

        simplifyWireframeBox = localized.Bind(new CheckBox { Name = "SimplifyWireframe", Margin = new Thickness(0, SimplifyRowGap - 4, 0, 0) }, "Show wireframe", LocalizedTarget.Content);
        simplifyWireframeBox.IsCheckedChanged += (_, _) =>
        {
            if (simplifyRefreshing || !simplifyOpen) return;
            simplifyWireframe = simplifyWireframeBox.IsChecked == true; UpdateSimplifyWireframe();
        };
        body.Children.Add(simplifyWireframeBox);

        simplifyGauge = new ProgressBar { Name = "SimplifyProgress", Minimum = 0, Maximum = 100, Width = SimplifyGaugeWidth, MinWidth = SimplifyGaugeWidth, Height = SimplifyGaugeHeight, MinHeight = SimplifyGaugeHeight,
            Foreground = ShellStyles.Accent, VerticalAlignment = VerticalAlignment.Center };
        simplifyGaugeText = new TextBlock { Name = "SimplifyProgressText", Foreground = ShellStyles.MutedInk, MinWidth = 36, Margin = new Thickness(SimplifyRowGap, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        simplifyApply = localized.Bind(new Button { Name = "SimplifyApply", MinWidth = SimplifyButtonWidth, MinHeight = SimplifyButtonHeight, Padding = new Thickness(12, 2),
            CornerRadius = new CornerRadius(12), Foreground = Brushes.White, Background = ShellStyles.Accent, BorderBrush = ShellStyles.Accent, BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 }, "Apply", LocalizedTarget.Content);
        simplifyApply.Classes.Add("simplify-apply");
        simplifyApply.Click += (_, _) => SimplifyApplyTask = ModelEditOperation = ApplySimplifyAsync();
        ToolTip.SetShowOnDisabled(simplifyApply, true);
        simplifyCancelButton = localized.Bind(new Button { Name = "SimplifyCancel", MinWidth = SimplifyButtonWidth, MinHeight = SimplifyButtonHeight, Padding = new Thickness(12, 2),
            CornerRadius = new CornerRadius(12), Background = ShellStyles.Surface, BorderBrush = ShellStyles.Ink, BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(SimplifyRowGap, 0, 0, 0) },
            "Cancel", LocalizedTarget.Content);
        simplifyCancelButton.Click += (_, _) => { CloseSimplify(); UpdateAvailability(); };
        ToolTip.SetShowOnDisabled(simplifyCancelButton, true);
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), Margin = new Thickness(0, SimplifyRowGap, 0, 0) };
        buttons.Children.Add(simplifyGauge);
        Grid.SetColumn(simplifyGaugeText, 1); buttons.Children.Add(simplifyGaugeText);
        Grid.SetColumn(simplifyApply, 3); buttons.Children.Add(simplifyApply);
        Grid.SetColumn(simplifyCancelButton, 4); buttons.Children.Add(simplifyCancelButton);
        body.Children.Add(buttons);

        // The title bar of every popup window (DialogChrome.TitleBar); it moves the card.
        var title = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Background = Brush.Parse("#24282B"), Height = DialogChrome.TitleBarHeight, Name = "SimplifyTitleBar" };
        var icon = ShellStyles.Icon("ui_cube", 20, "* { stroke: #FF6B1C !important; } .solid, circle[fill] { fill: #FF6B1C !important; }");
        icon.Margin = new Thickness(16, 0, 8, 0); icon.VerticalAlignment = VerticalAlignment.Center;
        title.Children.Add(icon);
        var caption = localized.Bind(new TextBlock { FontSize = 17, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis }, "Simplify model", LocalizedTarget.Text);
        Grid.SetColumn(caption, 1); title.Children.Add(caption);
        var close = new Button { Name = "SimplifyClose", Content = ShellStyles.Icon("ui_close", 18, "* { stroke: #FFFFFF !important; } .solid, circle[fill] { fill: #FFFFFF !important; }"),
            Width = 32, Height = 32, MinWidth = 32, MinHeight = 32, Padding = new Thickness(5), CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 6, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        close.Classes.Add("filament-dialog-close");
        ToolTip.SetTip(close, LocalText.Get("Close"));
        close.Click += (_, _) => { CloseSimplify(); UpdateAvailability(); };
        Grid.SetColumn(close, 2); title.Children.Add(close);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        root.Children.Add(title);
        Grid.SetRow(body, 1); root.Children.Add(body);
        var panel = new Border { Name = "SimplifyPanel", Width = SimplifyWindowWidth, IsVisible = false, ClipToBounds = true, CornerRadius = new CornerRadius(12),
            Background = ShellStyles.Surface, BoxShadow = BoxShadows.Parse(DialogChrome.Shadow), Child = root,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        TextElement.SetFontSize(panel, 13);
        TextElement.SetForeground(panel, ShellStyles.Ink);
        simplifyPanel = panel;
        AttachSimplifyMove(title, close);
        panel.AttachedToVisualTree += (_, _) =>
        {
            simplifySceneHost = panel.GetVisualParent() as Control;
            if (simplifySceneHost is not null) simplifySceneHost.LayoutUpdated += OnSimplifySceneLayout;
            RefreshSimplifyPanel();
        };
        panel.DetachedFromVisualTree += (_, _) =>
        {
            if (simplifySceneHost is not null) simplifySceneHost.LayoutUpdated -= OnSimplifySceneLayout;
            simplifySceneHost = null; CloseSimplify();
        };
        panel.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty && panel.IsVisible) PositionSimplifyPanel(); };
        var layer = new Canvas { Name = "SimplifyLayer", ClipToBounds = true };
        layer.Children.Add(panel);
        return layer;
    }

    private void SimplifyRatioChanged(float value)
    {
        if (simplifyRefreshing || !simplifyOpen || simplifyTarget is null) return;
        value = Math.Clamp(value, 0f, 100f);
        if (value == simplifyRatio) return;
        simplifyRatio = value; SimplifyProcess(); RefreshSimplifyPanel();
    }

    private void OnSimplifySceneLayout(object? sender, EventArgs e) => PositionSimplifyPanel();

    /// <summary>The window's top left at the 3D view's left edge, just below the main toolbar; kept inside the view, and where the
    /// user put it after a move.</summary>
    private void PositionSimplifyPanel()
    {
        if (simplifyPanel is not { IsVisible: true } panel || simplifySceneHost is not { } scene || scene.Bounds.Width <= 0 || scene.Bounds.Height <= 0) return;
        panel.Measure(new Size(scene.Bounds.Width, scene.Bounds.Height));
        var size = panel.DesiredSize;
        double x, y;
        if (simplifyMoved) { x = Canvas.GetLeft(panel); y = Canvas.GetTop(panel); }
        else
        {
            x = 0;
            y = prepareToolbar?.TranslatePoint(new Point(0, prepareToolbar.Bounds.Height), scene) is { } below ? below.Y : 0;
            y = ClearOfReturnButton(x, y);
        }
        x = Math.Clamp(double.IsFinite(x) ? x : 0, 0, Math.Max(0, scene.Bounds.Width - size.Width));
        y = Math.Clamp(double.IsFinite(y) ? y : 0, 0, Math.Max(0, scene.Bounds.Height - size.Height));
        if (Canvas.GetLeft(panel) != x) Canvas.SetLeft(panel, x);
        if (Canvas.GetTop(panel) != y) Canvas.SetTop(panel, y);
    }

    /// <summary>The title bar drags the window inside the 3D view.</summary>
    private void AttachSimplifyMove(Control bar, Control close)
    {
        Point? grab = null;
        bar.PointerPressed += (_, e) =>
        {
            if (e.Source is Visual source && (source == close || source.GetVisualAncestors().Contains(close))) return;
            if (simplifyPanel is null || !e.GetCurrentPoint(bar).Properties.IsLeftButtonPressed) return;
            grab = e.GetPosition(simplifyPanel); e.Pointer.Capture(bar); e.Handled = true;
        };
        bar.PointerMoved += (_, e) =>
        {
            if (grab is not { } g || simplifyPanel is null || simplifySceneHost is not { } scene) return;
            var at = e.GetPosition(scene);
            Canvas.SetLeft(simplifyPanel, at.X - g.X); Canvas.SetTop(simplifyPanel, at.Y - g.Y);
            simplifyMoved = true; PositionSimplifyPanel();
        };
        bar.PointerReleased += (_, e) => { grab = null; e.Pointer.Capture(null); };
        bar.PointerCaptureLost += (_, _) => grab = null;
    }

    /// <summary>Every control from the state; events raised meanwhile are ignored.</summary>
    private void RefreshSimplifyPanel()
    {
        if (simplifyPanel is null) return;
        simplifyRefreshing = true;
        try
        {
            var target = simplifyTarget;
            simplifyNameValue!.Text = target?.Name ?? "";
            simplifyTriangleValue!.Text = target?.Triangles.ToString(CultureInfo.InvariantCulture) ?? "";
            var count = SimplifyPreviewTriangles is { } n ? n.ToString(CultureInfo.InvariantCulture) : "-";
            simplifyResultLabel!.Text = LocalText.Get("Triangles after simplification: %1%").Replace("%1%", count, StringComparison.Ordinal);
            ((ComboBoxItem)simplifyMethodCombo!.Items[0]!).Content = LocalText.Get("Detail level");
            ((ComboBoxItem)simplifyMethodCombo.Items[1]!).Content = LocalText.Get("Decimate ratio");
            simplifyMethodCombo.SelectedIndex = simplifyUseCount ? 1 : 0;
            simplifyDetailSlider!.Value = simplifyDetail;
            simplifyDetailCaption!.Text = LocalText.Get(SimplifyDetailCaptions[Math.Clamp(simplifyDetail, 0, 4)]);
            simplifyRatioSlider!.Value = Math.Round(simplifyRatio);
            if (FocusManager?.GetFocusedElement() != simplifyRatioInput) simplifyRatioInput!.Text = simplifyRatio.ToString("0.00", CultureInfo.CurrentCulture);
            simplifyDetailRow!.IsVisible = !simplifyUseCount;
            simplifyRatioRow!.IsVisible = simplifyUseCount;
            simplifyWireframeBox!.IsChecked = simplifyWireframe;
            simplifyGauge!.IsVisible = simplifyGaugeText!.IsVisible = simplifyRunning;
            RefreshSimplifyProgress();
            simplifyApply!.IsEnabled = simplifyResult is not null && SimplifyPreviewCurrent && !simplifyRunning && !simplifyApplying;
            ToolTip.SetTip(simplifyApply, simplifyRunning ? LocalText.Get("Can't apply when process preview.") : null);
            simplifyCancelButton!.IsEnabled = !simplifyCancelling || !simplifyOpen;
            ToolTip.SetTip(simplifyCancelButton, simplifyCancelling ? LocalText.Get("Operation already cancelling. Please wait few seconds.") : null);
        }
        finally { simplifyRefreshing = false; }
    }

    private void RefreshSimplifyProgress()
    {
        if (simplifyGauge is null || simplifyGaugeText is null) return;
        var p = Math.Clamp(Volatile.Read(ref simplifyProgress), 0, 100);
        simplifyGauge.Value = p;
        simplifyGaugeText.Text = p.ToString(CultureInfo.InvariantCulture) + "%";
    }
}

/// <summary>The detail level slider: marks on a line, the selected one a ring in the accent colour; a click or drag snaps to
/// the nearest mark.</summary>
internal sealed class SimplifyLevelSlider : Control
{
    private readonly int levels;
    private int value;
    public SimplifyLevelSlider(int levels, int value) { this.levels = levels; this.value = Math.Clamp(value, 0, levels - 1); Cursor = new Cursor(StandardCursorType.Hand); }
    public IBrush Track { get; init; } = Brushes.Gray;
    public IBrush Ring { get; init; } = Brushes.OrangeRed;
    public event Action<int>? ValueChanged;
    public int Value { get => value; set { var v = Math.Clamp(value, 0, levels - 1); if (v == this.value) return; this.value = v; InvalidateVisual(); } }

    // the ring of the selected mark stays inside, so the marks start one radius in
    private const double Inset = 12;
    private double XOf(int index) => Inset + (Bounds.Width - 2 * Inset) * index / (levels - 1);

    public override void Render(DrawingContext context)
    {
        var y = Bounds.Height / 2;
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        context.DrawLine(new Pen(Track, 1), new Point(XOf(0), y), new Point(XOf(levels - 1), y));
        for (var i = 0; i < levels; i++) if (i != value) context.DrawEllipse(Track, null, new Point(XOf(i), y), 2, 2);
        context.DrawEllipse(Ring, null, new Point(XOf(value), y), 7, 7);
        context.DrawEllipse(Brushes.White, null, new Point(XOf(value), y), 3, 3);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(this); Pick(e.GetPosition(this).X); e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (ReferenceEquals(e.Pointer.Captured, this) && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) Pick(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (ReferenceEquals(e.Pointer.Captured, this)) e.Pointer.Capture(null);
    }

    private void Pick(double x)
    {
        var width = Bounds.Width - 2 * Inset;
        var index = width > 0 ? Math.Clamp((int)Math.Round((x - Inset) * (levels - 1) / width), 0, levels - 1) : value;
        if (index == value) return;
        value = index; InvalidateVisual();
        ValueChanged?.Invoke(value);
    }
}
