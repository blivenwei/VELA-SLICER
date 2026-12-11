using System.Diagnostics;
using System.Text.Json;
using Avalonia.Threading;
using Vela.Contracts;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// Lix validates after every change. Every committed Document change (parameter, preset, object edit / move / arrange, add /
// delete, paint, filaments, undo / redo) moves the revision; once it has been still for the debounce, the scene check runs off
// the UI thread and its warnings become the cards. A newer change cancels a running check (its result is discarded); while
// slicing or busy it waits.
public sealed partial class MainWindow
{
    /// <summary>Quiet time after the last change. The check costs one Print::apply + validate on a scratch Print: measured 18 ms for a
    /// small model, 85 ms at 480 000 and ~330 ms at 1.92 M triangles; 500 ms keeps a burst of edits to one check.</summary>
    internal static TimeSpan SceneValidationDebounce { get; set; } = TimeSpan.FromMilliseconds(500);
    private DispatcherTimer? sceneValidationTimer;
    private long observedRevision = -1, validatedRevision = -1;
    private DateTime revisionChangedAt;
    private CancellationTokenSource? sceneValidationCancel;
    internal Task? SceneValidationOperation { get; private set; }
    internal int SceneValidationRuns { get; private set; }
    internal TimeSpan LastSceneValidationTime { get; private set; }
    internal Func<long, CancellationToken, Task<KernelResult<JsonElement?>>>? SceneValidator { get; set; }
    // With the pre-slice check (SliceCore that declares slice-check) that check is the live validation (MainWindow.SliceCheck.cs).
    private Func<long, CancellationToken, Task<KernelResult<JsonElement?>>>? ActiveSceneValidator =>
        SceneValidator ?? (editor.EngineIdentity is not null && !SliceCheckActive ? editor.ValidateSceneAsync : null);

    private void AttachSceneValidation()
    {
        sceneValidationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        sceneValidationTimer.Tick += (_, _) => SceneValidationTick();
        if (IsPresentationActive) sceneValidationTimer.Start();
    }

    private void StopSceneValidation()
    {
        sceneValidationTimer?.Stop();
        sceneValidationCancel?.Cancel();
        StopBedTypeCheck();
        StopSliceCheck();
    }

    private void NoteSceneValidated(long revision) { validatedRevision = revision; observedRevision = revision; }

    internal void SceneValidationTick()
    {
        if (!IsPresentationActive) { StopSceneValidation(); return; }
        var revision = editor.Document.Revision;
        var now = DateTime.UtcNow;
        if (revision != observedRevision)
        {
            observedRevision = revision; revisionChangedAt = now;
            sceneValidationCancel?.Cancel();
            StopBedTypeCheck();
            StopSliceCheck();
            // The slicing warnings describe the slice: greyed while the scene differs from it.
            ActualizeSlicingWarnings();
        }
        SliceCheckTick(revision, now);
        BedTypeCheckTick(revision, now);
        // Moves not synchronised yet: the engine's model is behind what is shown; the check runs after the synchronisation.
        if (revision == validatedRevision || SceneValidationOperation is { IsCompleted: false } || busy || editor.IsSlicing || editor.TransformsPending || TowerMovesPending
            || now - revisionChangedAt < SceneValidationDebounce || ActiveSceneValidator is not { } validator) return;
        SceneValidationOperation = RunSceneValidationAsync(revision, validator);
    }

    private async Task RunSceneValidationAsync(long revision, Func<long, CancellationToken, Task<KernelResult<JsonElement?>>> validator)
    {
        var cancel = new CancellationTokenSource();
        sceneValidationCancel = cancel;
        var clock = Stopwatch.StartNew();
        KernelResult<JsonElement?> result;
        try { result = await Task.Run(() => validator(revision, cancel.Token)); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("validation", "scene check failed: " + ex.Message);
            validatedRevision = revision;
            return;
        }
        finally { if (ReferenceEquals(sceneValidationCancel, cancel)) sceneValidationCancel = null; cancel.Dispose(); }
        if (!IsPresentationActive) return;
        LastSceneValidationTime = clock.Elapsed;
        SceneValidationRuns++;
        switch (result.ErrorCode)
        {
            case ErrorCode.Success when editor.Document.IsCurrent(revision):
                validatedRevision = revision;
                Vela.Application.Diagnostics.AppLog.Info("validation", $"scene check of revision {revision}: {clock.Elapsed.TotalMilliseconds:0} ms");
                PublishSceneValidation(result.Value);
                break;
            case ErrorCode.Success: case ErrorCode.Cancelled:
                break;
            case ErrorCode.Busy:
                revisionChangedAt = DateTime.UtcNow;   // the engine is slicing: try again after another quiet period
                break;
            default:
                validatedRevision = revision;
                Vela.Application.Diagnostics.AppLog.Warning("validation", "scene check unavailable: " + result.ErrorCode + " " + result.Message);
                break;
        }
    }

    /// <summary>The check's warnings become the validation cards (gone ones close, new ones appear, unchanged ones stay).</summary>
    internal void PublishSceneValidation(JsonElement? validation) =>
        PublishValidation(validation, NotificationSources.Objects(editor.Document.Snapshot().Geometry?.Json));
}
