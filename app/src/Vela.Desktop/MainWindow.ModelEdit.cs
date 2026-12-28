using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop;

// Moving objects and the prime tower placeholder in the Prepare view (the viewport does the dragging):
// - the left button up after dragging the selection commits the move as one undo step, as pending targets in the application
//   (synchronised with the engine later, MainWindow.TransformQueue.cs);
// - arrow keys move the selection 10 mm, Shift 1 mm, Ctrl along the camera's right / forward; the key up commits it;
// - the placeholders, one per plate (D-TWC-010, as GLCanvas3D::reload_scene of official 2.4.1), show the estimates for the scene and
//   follow every scene refresh (adding / deleting plates, paste, clone, delete, undo, filaments); dropping one after a drag writes
//   that plate's wipe_tower_x / wipe_tower_y item (EditorSession.PlaceWipeTowerAsync). Only the parameter goes to the engine: no busy state or
//   card, no scene refresh, the meshes, paint and sidebar stay; the tower stays drawn where it was dropped and the drop's own
//   estimate replaces it. Drops made meanwhile queue (one undo step each); a drag is never refused because a drop is still
//   being applied;
// - a complete project moves the same way; the commits run in the background without the busy state.
public sealed partial class MainWindow
{
    internal Func<IReadOnlyList<TransformEdit>, TransformDrop, Task<KernelResult>>? Transformer
    {
        get => transformer;
        set { transformer = value; BindTransformEngine(); }
    }
    private Func<IReadOnlyList<TransformEdit>, TransformDrop, Task<KernelResult>>? transformer;
    internal Func<double, double, Task<KernelResult<WipeTowerEstimate>>>? TowerMover { get; set; }
    internal Func<Task<KernelResult<WipeTowerEstimate>>>? TowerEstimator { get; set; }
    /// <summary>Test seam: the placeholders of every plate (wins over <see cref="TowerEstimator"/>).</summary>
    internal Func<Task<KernelResult<IReadOnlyList<WipeTowerEstimate>>>>? TowersEstimator { get; set; }
    /// <summary>Test seam: a drop of plate <c>plate</c>'s tower (wins over <see cref="TowerMover"/>).</summary>
    internal Func<int, double, double, Task<KernelResult<WipeTowerEstimate>>>? PlateTowerMover { get; set; }
    internal Task? ModelEditOperation { get; private set; }
    internal Task? WipeTowerRefresh { get; private set; }
    internal Task? TowerMoveOperation { get; private set; }
    internal bool TowerMovesPending => towerDropsRunning;
    private bool towerDropsRunning;
    private readonly Queue<(int Plate, double X, double Y)> towerDrops = new();
    private bool towerRefreshDeferred;
    private bool modelEditAttached;
    private long towerSequence;
    private Key? nudgeKey;

    private void AttachModelEdit()
    {
        if (modelEditAttached) return;
        modelEditAttached = true;
        AttachTransformEvents();
        viewport.SelectionMoveFinished += delta => { if (!closing) ModelEditOperation = CommitMoveAsync(delta, nudge: false); };
        viewport.MoveUnavailable += () =>
        {
            if (closing) return;
            var (code, message) = MoveBlockedReason();
            ReportEditFailure("move", code, message);
        };
        viewport.WipeTowerPicked += () => { if (!closing && !IsPreviewMode) { editor.ClearSelection(); RefreshGizmoAvailability(); RefreshGizmoPanel(); ShowObjectInfo(); } };
        viewport.EmptyClicked += () => { if (!closing) RefreshGizmoAvailability(); };
        viewport.WipeTowerMoved += (x, y) => { if (!closing) { ModelEditOperation = QueueTowerMove(x, y); if (ActiveGizmo == GizmoKind.Move) RefreshGizmoPanel(); } };
        workspaceRoot.KeyUp += OnModelEditKeyUp;
    }

    internal (ErrorCode Code, string Message) MoveBlockedReason() =>
        busy ? (ErrorCode.Busy, MoveBusyText)
        : IsPreviewMode ? (ErrorCode.Unsupported, MovePreviewText)
        : PaintModeActive ? (ErrorCode.Unsupported, MovePaintText)
        : (ErrorCode.Unsupported, MoveUnavailableText);

    internal const string MoveBusyText = "Objects cannot be moved while an operation is running.";
    internal const string MovePreviewText = "Objects are moved in the Prepare view.";
    internal const string MovePaintText = "Close the painting tool to move objects.";
    internal const string MoveUnavailableText = "Objects cannot be moved now.";

    /// <summary>Every refused or failed edit: the application log (ErrorCode and message) and the status line.</summary>
    internal void ReportEditFailure(string what, ErrorCode code, string? message)
    {
        Vela.Application.Diagnostics.AppLog.Warning("model-edit", what + " failed: " + code + (string.IsNullOrWhiteSpace(message) ? "" : ": " + message));
        if (!closing) status.Text = code + (string.IsNullOrWhiteSpace(message) ? "" : ": " + LocalText.Get(message));
    }

    private bool ModelEditAvailable() => !busy && !closing && !IsPreviewMode && !PaintModeActive && !CutToolActive && SceneHasModel();
    // Place on face takes a press on a face only; anywhere else on the object the press starts a drag, as with no tool (GLCanvas3D.cpp
    // 5986-6120: the gizmo manager uses a press only with a grabber or face under it).
    private void RefreshModelEditAvailability() =>
        viewport.MoveEnabled = ModelEditAvailable() && (!SurfaceToolActive || surfaceTool == SurfaceTool.Flatten) && (!AssemblyToolActive || AssemblyViewActive && AssemblyToolsAtRest);

    internal async Task CommitMoveAsync(Vector3 delta, bool nudge)
    {
        if (closing) return;
        if (!viewport.MoveEnabled || ShownSceneJson is not { } scene || editor.Selection.IsEmpty)
        {
            viewport.CancelMove();
            var (code, message) = viewport.MoveEnabled ? (ErrorCode.InvalidArgument, "Please select at least one object.") : MoveBlockedReason();
            ReportEditFailure("move", code, message);
            return;
        }
        IReadOnlyList<TransformEdit> edits;
        try { edits = ModelTransforms.Translate(scene, editor.Selection, delta.X, delta.Y, delta.Z); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        { viewport.CancelMove(); ReportEditFailure("move", ErrorCode.ProtocolMismatch, ex.Message); return; }
        if (edits.Count == 0) { viewport.CancelMove(); ReportEditFailure("move", ErrorCode.InvalidArgument, "No model loaded."); return; }
        // The drag offset becomes a pending transform in the same UI turn: model and box move on together.
        viewport.ClearMoveOffset();
        await RunTransformAsync(edits, TransformDrop.Move);
    }

    internal Task RunTransformAsync(IReadOnlyList<TransformEdit> edits, TransformDrop drop, long? expectedRevision = null) => QueueTransforms(edits, drop);

    internal Task QueueTowerMove(double x, double y)
    {
        if (closing || !double.IsFinite(x) || !double.IsFinite(y)) return TowerMoveOperation ?? Task.CompletedTask;
        towerDrops.Enqueue((viewport.WipeTower?.Plate ?? 0, x, y));
        if (!towerDropsRunning) { towerDropsRunning = true; TowerMoveOperation = ApplyTowerDropsAsync(); }
        return TowerMoveOperation!;
    }

    private async Task ApplyTowerDropsAsync()
    {
        KernelResult<WipeTowerEstimate> last = new(ErrorCode.Success, null);
        var applied = false;
        // Every placeholder is estimated again when drops went to several plates, or when item 0 was written while other plates are shown
        // (a plate past the end of wipe_tower_x / wipe_tower_y reads item 0, as get_at): the drop's own estimate covers its plate only.
        var placedPlates = new HashSet<int>();
        var wroteFirstItem = false;
        try
        {
            await Task.Yield();   // the drop returns to the input loop first
            while (!closing && towerDrops.TryDequeue(out var drop))
            {
                var t = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    // The estimate reads the engine's model: moves of objects still held by the application go first (no card, no busy state).
                    var flushed = await FlushModelTransformsAsync();
                    last = !flushed.IsSuccess ? new(flushed.ErrorCode, null, flushed.Message)
                        : !editor.Document.Snapshot().Transforms.IsEmpty ? new(ErrorCode.InvalidArgument, null, TransformRevertedText)
                        : PlateTowerMover is { } plateMover ? await plateMover(drop.Plate, drop.X, drop.Y)
                        : TowerMover is { } mover ? await mover(drop.X, drop.Y)
                        : await editor.PlaceWipeTowerAsync(drop.Plate, drop.X, drop.Y);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { last = new(ErrorCode.InternalError, null, ex.Message); }
                if (closing) return;
                applied |= last.IsSuccess;
                if (last.IsSuccess) { placedPlates.Add(drop.Plate); wroteFirstItem |= last.Value is { ConfigIndex: 0 }; }
                Vela.Application.Diagnostics.AppLog.Info("wipe-tower", "prime tower of plate " + (drop.Plate + 1).ToString(CultureInfo.InvariantCulture) + " move to " + drop.X.ToString("0.###", CultureInfo.InvariantCulture) + ", "
                    + drop.Y.ToString("0.###", CultureInfo.InvariantCulture) + ": " + last.ErrorCode + " in "
                    + System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms");
                if (!last.IsSuccess) ReportEditFailure("prime tower move", last.ErrorCode, last.Message);
            }
        }
        finally { towerDrops.Clear(); towerDropsRunning = false; }
        if (closing) return;
        if (applied) ShowTowerMoved();
        if (applied && last.IsSuccess) status.Text = "";
        if (!last.IsSuccess || towerRefreshDeferred || placedPlates.Count > 1 || (wroteFirstItem && viewport.WipeTowers.Count > 1))
        { towerRefreshDeferred = false; QueueWipeTowerRefresh(); }
        else if (last.Value is { } placed) ShowTowerPlaceholder(placed);
    }

    /// <summary>What a tower move changes on screen besides the placeholder: the parameter edit made a new revision, so the slice
    /// results are stale and the title shows the unsaved change. The models, their paint and the bed are untouched; the sidebar is
    /// rebuilt only when a preset's modified mark changed.</summary>
    private void ShowTowerMoved()
    {
        if (!IsPresentationActive) { workspaceSceneDirty = true; NotifyWorkspaceState(); return; }
        var snapshot = editor.Document.Snapshot();
        using (var json = JsonDocument.Parse(snapshot.ConfigurationJson)) configuration = json.RootElement.Clone();
        if (editor.CurrentPreview is null) { viewport.ClearPreview(); loadedPreviewJob = null; if (previewOverlay is not null) previewOverlay.IsVisible = false; }
        UpdateSliceConflictBanner();
        UpdateDimensionCalibrationBanner();
        UpdateNozzleFollowBanner();
        RefreshNotifications();
        RefreshPlateBar();
        RefreshPlateToolbar();
        RefreshProjectTitle();
        RefreshProjectInfoAvailability();
        if (sidebarBuiltFrom is { } built && SamePresetMarks(built, snapshot)) RecordSidebarInputs(snapshot);
        else RebuildSidebar(snapshot);
        UpdateAvailability();
        QueueTcoContextRefresh();
        QueueDecalRead();
    }

    private bool SamePresetMarks(SidebarInputs built, SceneSnapshot now)
    {
        if (!ReferenceEquals(built.Presets, now.Presets) || built.PresetBaselineJson != now.PresetBaselineJson || !ReferenceEquals(built.Authority, now.ProjectAuthority)
            || !ReferenceEquals(built.ColourSource, now.ColourSource) || built.ProjectPath != now.ProjectPath || sidebarBuiltLanguage != LocalText.Current.Language
            || sidebarBuiltBusy || sidebar.Children.Count == 0 || !TowerKeysOnly(built.ConfigurationJson, now.ConfigurationJson)) return false;
        var before = CurrentPresetEdits(now with { ConfigurationJson = built.ConfigurationJson });
        var after = CurrentPresetEdits(now);
        return before.Printer == after.Printer && before.Process == after.Process && before.Slots.SetEquals(after.Slots);
    }

    internal static bool TowerKeysOnly(string beforeJson, string afterJson)
    {
        if (beforeJson == afterJson) return true;
        using var before = JsonDocument.Parse(beforeJson);
        using var after = JsonDocument.Parse(afterJson);
        var a = before.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText(), StringComparer.Ordinal);
        var b = after.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText(), StringComparer.Ordinal);
        return a.Keys.Union(b.Keys).All(k => k is "wipe_tower_x" or "wipe_tower_y" || a.TryGetValue(k, out var x) && b.TryGetValue(k, out var y) && x == y);
    }

    private void ShowTowerPlaceholder(WipeTowerEstimate placed)
    {
        if (!IsPresentationActive) { workspaceSceneDirty = true; return; }
        if (viewport.WipeTowerDragging) return;
        ++towerSequence;   // an older placeholder refresh still under way is not shown over it
        viewport.SetWipeTower(placed, TowerFilamentColor);
    }

    // A new prime tower waits for its place while the document must stay as it is: a paint stroke is running, or a tool is open that
    // closes itself when the revision moves. A slice places it all the same.
    private bool TowerHold()
    {
        var hold = paintStroke is not null || Dispatcher.UIThread.CheckAccess() && (CutPanelActive || StretchToolActive || layerHeightPanel?.IsVisible == true
            || booleanOpen || geometryFlyout is not null || SurfaceToolActive && !MeasureActive || LegacyAssembleOpen);
        if (hold) towerHeld = true;
        return hold;
    }
    private bool towerHeld;

    /// <summary>A prime tower that waited is placed once nothing holds the document any more.</summary>
    private void ReleaseHeldTower()
    {
        if (!towerHeld || busy || closing || TowerHold()) return;
        QueueWipeTowerRefresh();
    }

    private void QueueWipeTowerRefresh()
    {
        towerHeld = false;
        if (!IsPresentationActive) { workspaceSceneDirty = true; return; }
        var sequence = ++towerSequence;
        WipeTowerRefresh = RefreshWipeTowerAsync(sequence);
    }

    private async Task RefreshWipeTowerAsync(long sequence)
    {
        KernelResult<IReadOnlyList<WipeTowerEstimate>> result;
        var moved = false;
        try
        {
            if (!SceneHasModel()) result = new(ErrorCode.Success, []);
            // no tower without enable_prime_tower; the engine is not asked.
            else if (Config("enable_prime_tower") is "0" or "false") { editor.NoteNoWipeTowers(); result = new(ErrorCode.Success, []); }
            else if (TowersEstimator is { } towers) result = await towers();
            else if (TowerEstimator is { } single)
            {
                var one = await single();
                result = one.IsSuccess ? new(ErrorCode.Success, one.Value is { Visible: true } tower ? [tower] : []) : new(one.ErrorCode, null, one.Message);
            }
            // One per plate, model and complete project alike (D-TWC-010); a new one finds its place first (engine D-TWC-011).
            else
            {
                var placed = await editor.PlaceNewWipeTowersAsync(TowerHold);
                moved = placed.Value is { Moved: true };
                result = new(placed.ErrorCode, placed.Value?.Towers, placed.Message);
            }
        }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        if (sequence != towerSequence && !moved) return;
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => Apply()); return; }
        Apply();
        void Apply()
        {
            if (closing) return;
            // The document changed, whatever a newer refresh draws.
            if (moved) { moved = false; ShowTowerMoved(); }
            if (sequence != towerSequence) return;
            if (!IsPresentationActive) { pendingTowerPresentation = Apply; return; }
            // Drops are still being applied: the dropped tower stays drawn; the last drop asks again.
            if (TowerMovesPending) { towerRefreshDeferred = true; return; }
            // Busy (a slice holds the engine): keep the placeholder drawn; the scene refresh after it asks again.
            if (result.ErrorCode == ErrorCode.Busy) return;
            if (!result.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("wipe-tower", "prime tower placeholder: " + result.ErrorCode + " " + result.Message);
            viewport.SetWipeTowers(result.IsSuccess ? result.Value! : [], TowerFilamentColor);
        }
    }

    // the filament's colour, the first one for an id past the list.
    private uint TowerFilamentColor(int filament)
    {
        if (FilamentChoices().FirstOrDefault(x => x.Index == filament) is { } choice)
            return (uint)choice.Color.R << 16 | (uint)choice.Color.G << 8 | choice.Color.B;
        var colours = FilamentSlots.SplitColours(Config("filament_colour"));
        if (colours.Length == 0) return 0x00AE96;
        var text = colours[filament >= 1 && filament <= colours.Length ? filament - 1 : 0].TrimStart('#');
        return uint.TryParse(text.Length > 6 ? text[..6] : text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value & 0xFFFFFF : 0x00AE96;
    }

    private bool TryHandleMoveKey(KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return false;
        if (IsPreviewMode || e.Source is TextBox || DialogOwner.FocusManager?.GetFocusedElement() is TextBox) return false;
        if ((e.KeyModifiers & ~(KeyModifiers.Shift | KeyModifiers.Control)) != 0) return false;
        if (!viewport.MoveEnabled || EditToolOpen || editor.Selection.IsEmpty) return false;   // is_ban_move_glvolume, GLGizmosManager.cpp 627-637
        e.Handled = true;
        var step = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? 1f : 10f;
        Vector3 direction = e.Key switch { Key.Left => -Vector3.UnitX, Key.Right => Vector3.UnitX, Key.Up => Vector3.UnitY, _ => -Vector3.UnitY };
        if ((e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            var right = viewport.Camera.Right; var forward = -viewport.Camera.Backward; forward.Z = 0; right.Z = 0;
            if (forward.LengthSquared() > 1e-6f) forward = Vector3.Normalize(forward); else forward = viewport.Camera.Up with { Z = 0 };
            if (right.LengthSquared() > 1e-6f) right = Vector3.Normalize(right);
            direction = e.Key switch { Key.Left => -right, Key.Right => right, Key.Up => forward, _ => -forward };
        }
        nudgeKey = e.Key;
        viewport.NudgeSelection(direction * step);
        return true;
    }

    private void OnModelEditKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl) viewport.TransformCtrlKey(false);
        if (nudgeKey is not { } key || e.Key != key) return;
        nudgeKey = null;
        if (!closing && viewport.MoveOffset != Vector3.Zero) ModelEditOperation = CommitMoveAsync(viewport.MoveOffset, nudge: true);
    }
}
