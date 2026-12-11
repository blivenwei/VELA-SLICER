using System.Diagnostics;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// Plate type vs filament, live (D-BED-001 §5), as the official 2.4.1: after every change of the settings, the filaments, the model or
// the plate (the scene check's revision and debounce, or a plate switch) SliceCore judges the active plate with its pre-slice function,
// off the UI thread. The Cool Steel Plate refusal is a red "Error:" card and greys Slice plate / Print for that plate (Slice all skips
// it, and greys when every plate is refused), as Plater.cpp sync_cold_plate_notification and MainFrame.cpp get_enable_slice_status;
// the TPU on Cool Steel Plate finding is an orange serious warning; the plate notes are plain notes (notify_filament_compatibility_after_apply).
// The cards come from this check only: the slice's own W-BED warnings are not shown again. The slice still refuses (safety net).
public sealed partial class MainWindow
{
    private long bedCheckedRevision = -1;
    private int bedCheckedPlate = -1;
    private bool bedCheckUnsupported;
    private CancellationTokenSource? bedCheckCancel;
    internal Task? BedTypeCheckOperation { get; private set; }
    internal int BedTypeCheckRuns { get; private set; }
    /// <summary>The last check's result (its plate and revision inside). Kept until the next result: a plate stays refused while a newer
    /// change is still being checked, so the button does not flicker.</summary>
    internal BedTypeCheck? LastBedTypeCheck { get; private set; }
    internal Func<long, CancellationToken, Task<KernelResult<BedTypeCheck>>>? BedTypeChecker { get; set; }
    private Func<long, CancellationToken, Task<KernelResult<BedTypeCheck>>>? ActiveBedTypeChecker =>
        // The pre-slice check carries this check (one preparation in the engine): no separate run then.
        SliceCheckActive ? null
        : BedTypeChecker ?? (editor.SliceCore is not null && editor.EngineServes(BedTypeCheckProtocol.Command) && !bedCheckUnsupported ? editor.CheckBedTypeAsync : null);

    // A SliceCore Worker that declares the check (its hello capability list); the scene check's EngineIdentity gate is the reference
    // engine's and stays off with a standalone SliceCore.
    /// <summary>Whether the live check stands for the slice's W-BED warnings (it answered at least once).</summary>
    private bool BedTypeCheckLive => LastBedTypeCheck is not null;

    /// <summary>The Cool Steel Plate refuses a filament used on plate <paramref name="index"/>.</summary>
    internal bool PlateBedBlocked(int index) => LastBedTypeCheck?.BlockedPlates.Contains(index) == true;

    internal bool ActivePlateBedBlocked => PlateBedBlocked(editor.ActivePlateIndex);

    /// <summary>Slice all has nothing to slice: every plate with models is refused (plate type) or failed its pre-slice check.</summary>
    private bool AllPlatesBlocked
    {
        get
        {
            if (LastBedTypeCheck is not { BlockedPlates.Count: > 0 } && invalidPlates.Count == 0) return false;
            var plates = editor.Plates;
            var withModels = plates.Where(p => p.Members.Count > 0 || (plates.Count == 1 && editor.Meshes.Count > 0)).Select(p => p.Index).ToArray();
            return withModels.Length > 0 && withModels.All(PlateBlocked);
        }
    }

    /// <summary>The refusal in the UI language (the tooltip of the greyed buttons, the official wording of the red card).</summary>
    private string? BedRefusalText => LastBedTypeCheck is { Refusal: { } r } check && check.PlateIndex == editor.ActivePlateIndex ? Render(r)
        : ActivePlateBedBlocked ? LocalText.Get(BedRefusedFallback) : null;

    /// <summary>The refusal of a plate whose own card is not shown (another plate was checked last).</summary>
    internal const string BedRefusedFallback = "The Cool Steel Plate is not recommended for a filament on this plate. To continue printing, set the bed temperature above 0°C for this filament.";

    private static string Render(BedTypeFinding f) => EngineText.Render(f.MessageId, f.Parameters, f.Message);

    /// <summary>From the scene check's tick: once the revision has been still for the debounce, or at once after a plate switch.</summary>
    private void BedTypeCheckTick(long revision, DateTime now)
    {
        var plate = editor.ActivePlateIndex;
        if ((revision == bedCheckedRevision && plate == bedCheckedPlate) || BedTypeCheckOperation is { IsCompleted: false } || busy || editor.IsSlicing
            || editor.TransformsPending || TowerMovesPending || ActiveBedTypeChecker is not { } checker) return;
        if (revision != bedCheckedRevision && now - revisionChangedAt < SceneValidationDebounce) return;
        // The scene check of this revision first (both wait on the session's scene gate); a plate switch alone does not wait.
        if (SceneValidationOperation is { IsCompleted: false }) return;
        BedTypeCheckOperation = RunBedTypeCheckAsync(revision, plate, checker);
    }

    private async Task RunBedTypeCheckAsync(long revision, int plate, Func<long, CancellationToken, Task<KernelResult<BedTypeCheck>>> checker)
    {
        var cancel = new CancellationTokenSource();
        bedCheckCancel = cancel;
        var clock = Stopwatch.StartNew();
        KernelResult<BedTypeCheck> result;
        try { result = await Task.Run(() => checker(revision, cancel.Token)); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("validation", "plate type check failed: " + ex.Message);
            (bedCheckedRevision, bedCheckedPlate) = (revision, plate);
            return;
        }
        finally { if (ReferenceEquals(bedCheckCancel, cancel)) bedCheckCancel = null; cancel.Dispose(); }
        if (!IsPresentationActive) return;
        BedTypeCheckRuns++;
        switch (result.ErrorCode)
        {
            case ErrorCode.Success when result.Value is { } check && editor.Document.IsCurrent(revision) && editor.ActivePlateIndex == plate:
                (bedCheckedRevision, bedCheckedPlate) = (revision, plate);
                Vela.Application.Diagnostics.AppLog.Info("validation", $"plate type check of revision {revision}, plate {plate + 1}: {clock.Elapsed.TotalMilliseconds:0} ms"
                    + (check.Refusal is null ? "" : ", refused") + (check.Notes.Count == 0 ? "" : ", " + string.Join(",", check.Notes.Select(n => n.MessageId))));
                PublishBedTypeCheck(check);
                break;
            case ErrorCode.Success: case ErrorCode.Cancelled:
                break;
            case ErrorCode.Busy:
                revisionChangedAt = DateTime.UtcNow;   // the engine is slicing: try again after another quiet period
                break;
            case ErrorCode.Unsupported:
                // An engine without the check (the reference engine): the slice's own refusal and warnings stay as they were.
                bedCheckUnsupported = true;
                Vela.Application.Diagnostics.AppLog.Info("validation", "plate type check not available: " + result.Message);
                break;
            default:
                (bedCheckedRevision, bedCheckedPlate) = (revision, plate);
                Vela.Application.Diagnostics.AppLog.Warning("validation", "plate type check unavailable: " + result.ErrorCode + " " + result.Message);
                break;
        }
    }

    /// <summary>The check's cards replace the last ones (gone findings close, unchanged ones stay); the buttons follow.</summary>
    internal void PublishBedTypeCheck(BedTypeCheck check)
    {
        LastBedTypeCheck = check;
        Notifications.Replace(NotificationKind.PlateFilament, BedTypeCards(check));
        if (check.Refusal is not null && SlicingProgressCard.State is SlicingProgressState.Completed or SlicingProgressState.Cancelled) SlicingProgressCard.Hide();
        UpdateAvailability();
        RefreshPlateToolbar();
    }

    /// <summary>The official cards: the refusal "Error:" + text (red, ValidateError), the level-1 finding "Serious warning:" + text
    /// (orange, SlicingSeriousWarning), each note its plain text (a regular notification fading after 10 s, CustomNotification).</summary>
    internal static IReadOnlyList<Notification> BedTypeCards(BedTypeCheck check)
    {
        var cards = new List<Notification>();
        if (check.Refusal is { } refusal)
            cards.Add(new Notification { Kind = NotificationKind.PlateFilament, Level = NotificationLevel.Error, Key = "bed-type\u0001" + refusal.MessageId,
                Text = LocalText.Get("Error:") + "\n" + Render(refusal) });
        foreach (var note in check.Notes)
            cards.Add(note.Level == 1
                ? new Notification { Kind = NotificationKind.PlateFilament, Level = NotificationLevel.SeriousWarning, Key = "bed-type\u0001" + note.MessageId,
                    Text = LocalText.Get("Serious warning:") + "\n" + Render(note) }
                : new Notification { Kind = NotificationKind.PlateFilament, Level = NotificationLevel.Regular, Key = "bed-type\u0001" + note.MessageId,
                    Text = Render(note), DurationSeconds = NotificationCenter.StandardDuration(NotificationLevel.Regular) });
        return cards;
    }

    /// <summary>A plate switch: the cards described the plate left; the new plate's check runs at the next tick.</summary>
    private void NoteBedTypePlateSwitched()
    {
        if (LastBedTypeCheck is { } check && check.PlateIndex != editor.ActivePlateIndex) Notifications.CloseKind(NotificationKind.PlateFilament);
    }

    private void StopBedTypeCheck() => bedCheckCancel?.Cancel();

    /// <summary>The slice's W-BED warnings are the live check's cards already: left out of the slice's cards while the check answers.</summary>
    internal IReadOnlyList<SliceWarning>? WithoutBedTypeWarnings(IReadOnlyList<SliceWarning>? warnings) =>
        warnings is null || !BedTypeCheckLive ? warnings
        : [.. warnings.Where(w => w.EngineMessageId is not { } id || !id.StartsWith("W-BED-", StringComparison.Ordinal))];
}
