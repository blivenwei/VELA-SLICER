using System.Numerics;
using System.Text.Json;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop;

// Move / rotate / scale held by the application, synchronised with the engine when needed: a gesture applies at once and is
// one undo step, with no engine command, card or busy state; the viewport draws the pending targets over the scene it shows;
// everything pending goes to the engine in one command (EditorSession.FlushTransformsAsync) before anything that needs the
// engine's model and 2 s after the last gesture, without a card or blocking; a refusal puts the sent targets back and the
// status line says so in plain words (the error code goes to the log only).
public sealed partial class MainWindow
{
    /// <summary>Test seam for the engine command of a synchronisation (default: the engine through EditorSession). <see
    /// cref="Transformer"/> takes precedence.</summary>
    internal Func<IReadOnlyList<TransformEdit>, TransformDrop, CancellationToken, Task<KernelResult>>? TransformCommitter
    {
        get => transformCommitter;
        set { transformCommitter = value; BindTransformEngine(); }
    }
    private Func<IReadOnlyList<TransformEdit>, TransformDrop, CancellationToken, Task<KernelResult>>? transformCommitter;

    private void BindTransformEngine() => editor.TransformFlushEngine = transformer is { } recorder ? (edits, drop, _) => recorder(edits, drop) : transformCommitter;

    /// <summary>Quiet time after the last gesture before the pending moves are synchronised.</summary>
    internal static TimeSpan IdleTransformFlush { get; set; } = TimeSpan.FromSeconds(2);
    internal TimeSpan? IdleFlushAfter { get; set; }
    private DispatcherTimer? idleFlushTimer;
    private Task<KernelResult>? transformFlush;
    private Task sceneFollow = Task.CompletedTask;
    private bool transformEventsAttached;

    internal Task TransformCommits => Task.WhenAll(transformFlush ?? Task.FromResult(new KernelResult(ErrorCode.Success)), sceneFollow);
    /// <summary>Moves shown but not yet synchronised with the engine (or a synchronisation running), prime tower drops included.</summary>
    internal bool TransformsPending => editor.TransformsPending || TowerMovesPending;
    /// <summary>As <see cref="TransformsPending"/>, or a new prime tower is on its way to its place, or paint strokes to the Document: an operation that works on the scene
    /// as it is now calls <see cref="FlushTransformsAsync"/> first.</summary>
    private bool SceneSettling => TransformsPending || Painting || !editor.TowersPlaced.IsCompleted;

    internal JsonElement? ShownSceneJson => AssemblyViewActive && AssemblySceneJson is { } assembly ? assembly : editor.ShownSceneJson;
    private JsonElement? DisplayedSceneJson => displayedScene ?? editor.SceneJson;
    private JsonElement? displayedScene;
    private IReadOnlyList<RenderMesh>? displayedMeshes;
    private IReadOnlyList<RenderMesh>? shownMeshes;
    private void NoteDisplayedScene()
    {
        var geometry = editor.Document.Snapshot().Geometry;
        displayedGeometry = geometry; displayedScene = geometry?.Json; displayedMeshes = geometry?.Meshes;
        ShowPendingTransforms(refreshTools: false);
    }
    private SceneGeometry? displayedGeometry;
    internal IReadOnlyList<RenderMesh> ShownMeshes => AssemblyViewActive && assemblyViewMeshes.Length > 0 ? assemblyViewMeshes : shownMeshes ?? displayedMeshes ?? editor.Meshes;

    internal const string TransformRevertedText = "This change could not be applied; the object is back where it was.";
    internal const string TransformLockedText = "The plate is locked, so the object is back where it was.";
    internal const string TransformEngineStoppedText = "The slicing engine stopped, so the object is back where it was.";

    private void AttachTransformEvents()
    {
        if (transformEventsAttached) return;
        transformEventsAttached = true;
        editor.TransformsChanged += () => OnUi(() => { ShowPendingTransforms(); RestartIdleFlush(); RefreshProjectTitle(); });
        editor.TransformsFlushed += result => OnUi(() => sceneFollow = FollowTransformFlushAsync(sceneFollow, result));
    }

    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action(); else Dispatcher.UIThread.Post(action);
    }

    internal Task QueueTransforms(IReadOnlyList<TransformEdit> edits, TransformDrop drop)
    {
        if (closing || edits.Count == 0) return Task.CompletedTask;
        // in the assembly view a move or a rotation changes the assembly positions only, at once in the engine
        if (AssemblyViewActive) return ModelEditOperation = CommitAssemblyTransformsAsync(edits);
        AttachTransformEvents();
        var result = editor.ApplyLocalTransforms(edits, drop);
        if (!result.IsSuccess)
        {
            viewport.CancelMove();
            viewport.CancelTransformGizmo();
            ShowPendingTransforms();
            Vela.Application.Diagnostics.AppLog.Warning("model-edit", "transform refused: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
            status.Text = LocalText.Get(TransformFailureText(result));
            return Task.CompletedTask;
        }
        status.Text = "";
        UpdateAvailability();
        return Task.CompletedTask;
    }

    private static string TransformFailureText(KernelResult result) =>
        result.Message is EditorSession.PlateObjectsLocked or EditorSession.ResultEntersLockedPlate ? TransformLockedText
        : result.ErrorCode == ErrorCode.WorkerExited ? TransformEngineStoppedText : TransformRevertedText;

    private void RestartIdleFlush()
    {
        if (closing) return;
        idleFlushTimer ??= CreateIdleFlushTimer();
        idleFlushTimer.Stop();
        idleFlushTimer.Interval = IdleFlushAfter ?? IdleTransformFlush;
        if (editor.Document.Snapshot().Transforms.Count > 0) idleFlushTimer.Start();
    }

    private DispatcherTimer CreateIdleFlushTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (closing || editor.Document.Snapshot().Transforms.IsEmpty) return;
            // Not while another operation runs, a stroke is drawn, a slice runs or the decal tool has a request out.
            if (busy || Painting || editor.IsSlicing || decalQueue?.Saving == true || transformFlush is { IsCompleted: false }) { timer.Start(); return; }
            _ = FlushTransformsAsync();
        };
        return timer;
    }

    /// <summary>Synchronises the pending moves with the engine (one command) and waits until the viewport shows the result; no card,
    /// no busy state.</summary>
    internal async Task<KernelResult> FlushTransformsAsync()
    {
        await PaintSettled();
        // Prime tower drops still being applied are part of what is shown: whatever needs the engine's state waits for them first.
        if (TowerMoveOperation is { IsCompleted: false } towers) await towers;
        var result = await FlushModelTransformsAsync();
        // The scene shown after it may have brought a new prime tower: its place belongs to the step before what comes next.
        await editor.TowersPlaced;
        return result;
    }

    private async Task<KernelResult> FlushModelTransformsAsync()
    {
        AttachTransformEvents();
        idleFlushTimer?.Stop();
        if (!editor.TransformsPending) { await sceneFollow; return new(ErrorCode.Success); }
        var flush = editor.FlushTransformsAsync();
        transformFlush = flush;
        KernelResult result;
        try { result = await flush; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { result = new(ErrorCode.InternalError, ex.Message); }
        await sceneFollow;
        if (!closing && !editor.Document.Snapshot().Transforms.IsEmpty) RestartIdleFlush();
        return result;
    }

    private async Task<KernelResult> FlushThen(Func<Task<KernelResult>> work) => await FlushTransformsAsync() is { IsSuccess: false } failed ? failed : await work();

    /// <summary>Every place that needed the engine's model current first.</summary>
    internal Task DrainTransformsAsync() => FlushTransformsAsync();

    /// <summary>A tool that reads the scene opens on the synchronised scene: with moves pending, or strokes on their way to the Document, it
    /// waits for them and opens afterwards; false means "not now, it reopens itself".</summary>
    private bool OpenAfterTransformFlush(Action open, bool afterStrokes = true)
    {
        if (!editor.TransformsPending && !(afterStrokes && Painting)) return true;
        _ = Reopen();
        return false;
        async Task Reopen()
        {
            var result = await FlushTransformsAsync();
            if (!closing && result.IsSuccess && !editor.TransformsPending) open();
        }
    }

    // After a synchronisation the engine's scene replaces the shown one (prepared off the UI thread; pending targets stay drawn over it).
    private async Task FollowTransformFlushAsync(Task previous, KernelResult result)
    {
        await previous;
        if (closing) return;
        if (!result.IsSuccess)
        {
            viewport.CancelMove();
            viewport.CancelTransformGizmo();
            ShowPendingTransforms();
            MeasureSceneChanged(reverted: true);   // the targets went back: features from the reverted meshes, selection cleared
            status.Text = CliHistoryNotice = LocalText.Get(TransformFailureText(result));   // an undo or redo that sent them reports it
            UpdateAvailability();
            ShowObjectInfo();
            return;
        }
        // Until the viewport shows the engine's scene, pending matrices are computed against the scene it shows, so the model does not jump.
        ShowPendingTransforms();
        await PrepareSceneRefreshAsync();
        if (closing) return;
        viewport.KeepMoveAcrossNextScene();
        ApplySceneChange();
    }

    private void ShowPendingTransforms(bool refreshTools = true)
    {
        shownMeshes = null;
        var snapshot = editor.Document.Snapshot();
        if (DisplayedSceneJson is not { } displayed || snapshot.Geometry is not { } confirmed
            || (displayedGeometry is null || ReferenceEquals(displayedGeometry, confirmed)) && snapshot.Transforms.IsEmpty && assembleDragPreview is null)
            viewport.SetPendingTransforms(null);
        else
        {
            var shown = editor.Shown(confirmed, snapshot.Transforms);
            var perMesh = new Dictionary<int, Matrix4x4>();
            var meshes = viewport.SceneMeshes;
            var list = new List<RenderMesh>(meshes.Count);
            var objects = shown.GetProperty("objects").GetArrayLength();
            if (!displayed.TryGetProperty("objects", out var drawnObjects) || drawnObjects.GetArrayLength() != objects) { viewport.SetPendingTransforms(null); goto tools; }
            for (var m = 0; m < meshes.Count; m++)
            {
                var mesh = meshes[m];
                list.Add(mesh);
                if (mesh.VolumeIndex < 0 || mesh.ObjectIndex < 0 || mesh.ObjectIndex >= objects) continue;
                double[] before, after;
                try
                {
                    before = ModelTransforms.Multiply(ModelTransforms.InstanceMatrix(displayed, mesh.ObjectIndex, mesh.InstanceIndex), ModelTransforms.VolumeMatrix(displayed, mesh.ObjectIndex, mesh.VolumeIndex));
                    after = ModelTransforms.Multiply(ModelTransforms.InstanceMatrix(shown, mesh.ObjectIndex, mesh.InstanceIndex), ModelTransforms.VolumeMatrix(shown, mesh.ObjectIndex, mesh.VolumeIndex));
                }
                catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or ArgumentException or InvalidDataException) { continue; }
                var delta = ModelTransforms.Multiply(after, ModelTransforms.Invert(before));
                // the assemble tool's ring drag turns its moving part or object live, nothing committed
                if (assembleDragPreview is { } drag && drag.Moves(mesh)) delta = ModelTransforms.Multiply(drag.World, delta);
                if (delta.Select((x, k) => Math.Abs(x - (k % 5 == 0 ? 1 : 0))).Max() < 1e-9) continue;
                perMesh[m] = new((float)delta[0], (float)delta[4], (float)delta[8], (float)delta[12], (float)delta[1], (float)delta[5], (float)delta[9], (float)delta[13],
                    (float)delta[2], (float)delta[6], (float)delta[10], (float)delta[14], (float)delta[3], (float)delta[7], (float)delta[11], (float)delta[15]);
                var world = ModelTransforms.Multiply(delta, mesh.Transform.Select(x => (double)x).ToArray());
                list[m] = new RenderMesh(mesh.Mesh, world.Select(x => (float)x).ToArray(), mesh.Color, mesh.MaterialSlot)
                    { ObjectIndex = mesh.ObjectIndex, VolumeIndex = mesh.VolumeIndex, InstanceIndex = mesh.InstanceIndex, VolumeType = mesh.VolumeType };
            }
            shownMeshes = perMesh.Count == 0 ? null : list;
            viewport.SetPendingTransforms(perMesh.Count == 0 ? null : perMesh);
        }
        tools:
        if (refreshTools && IsPresentationActive) { RefreshGizmoPanel(); RefreshTransformHandles(); RefreshMeasureState(); RefreshFlattenPlanes(); }   // the measure tool follows a gesture or its undo at once
    }
}
