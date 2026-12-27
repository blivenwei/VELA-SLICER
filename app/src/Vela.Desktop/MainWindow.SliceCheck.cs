using System.Diagnostics;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// The pre-slice check, live (D-VAL-003), as the official 2.4.1 validates after every change (Plater.cpp update_background_process
// 13594-13640): once the revision has been still for the scene check's debounce, or at once after a plate switch, SliceCore runs the
// slice's own preparation and checks up to its pre-slice stage, off the UI thread. An error is a red "Error:" card (ValidateError) and
// Slice plate / Print plate are greyed with the error as their tooltip (PartPlate::update_apply_result_invalid, MainFrame.cpp 2028); Slice
// all skips such plates (Plater.cpp find_next_sliceable_plate_for_slice_all) and the plate bar shows them failed. The warnings are the
// validation warning cards (process_validation_warning). The plate type vs filament check comes from the same run (bedType, D-BED-001 §5),
// so the engine prepares once. Engines without the command keep the scene check / plate type check they declare.
public sealed partial class MainWindow
{
    private long sliceCheckedRevision = -1;
    private int sliceCheckedPlate = -1;
    private bool sliceCheckUnsupported;
    private CancellationTokenSource? sliceCheckCancel;
    internal Task? SliceCheckOperation { get; private set; }
    internal int SliceCheckRuns { get; private set; }
    internal TimeSpan LastSliceCheckTime { get; private set; }
    /// <summary>The last check's result (its plate and revision inside).</summary>
    internal SliceCheck? LastSliceCheck { get; private set; }
    /// <summary>Plates whose last check found an error: their first error, in the UI language when it was shown. Kept until the plate is
    /// checked again (official: the plate's apply_result_invalid stays until it is validated again).</summary>
    private readonly Dictionary<int, string> invalidPlates = [];
    internal Func<long, CancellationToken, Task<KernelResult<SliceCheck>>>? SliceChecker { get; set; }
    private Func<long, CancellationToken, Task<KernelResult<SliceCheck>>>? ActiveSliceChecker =>
        SliceChecker ?? (editor.ServesSliceCheck && !sliceCheckUnsupported ? editor.CheckSliceAsync : null);

    /// <summary>The pre-slice check runs live: the scene check and the plate type check of older engines stand aside.</summary>
    internal bool SliceCheckActive => ActiveSliceChecker is not null;

    /// <summary>The last check of plate <paramref name="index"/> found an error.</summary>
    internal bool PlateCheckBlocked(int index) => invalidPlates.ContainsKey(index);

    /// <summary>The plate cannot be sliced: the check found an error, or the Cool Steel Plate refuses a filament.</summary>
    internal bool PlateBlocked(int index) => PlateCheckBlocked(index) || PlateBedBlocked(index);

    internal bool ActivePlateBlocked => PlateBlocked(editor.ActivePlateIndex);

    /// <summary>Plates Slice all skips.</summary>
    internal IReadOnlySet<int> BlockedPlates => (LastBedTypeCheck?.BlockedPlates ?? new HashSet<int>()).Concat(invalidPlates.Keys).ToHashSet();

    /// <summary>The marks kept by plate index (failed check, failed slice, refused plate type) follow a plate moved from
    /// <paramref name="from"/> to <paramref name="to"/>, or deleted (null): the deleted plate's marks go, the plates between move along.</summary>
    internal void ReorderPlateMarks(int from, int? to)
    {
        int? Now(int index) => index == from ? to
            : to is { } target ? index + (from < index && index <= target ? -1 : target <= index && index < from ? 1 : 0)
            : index > from ? index - 1 : index;
        var invalid = invalidPlates.Select(p => (Index: Now(p.Key), Text: p.Value)).Where(p => p.Index is not null).ToArray();
        invalidPlates.Clear();
        foreach (var (index, text) in invalid) invalidPlates[index!.Value] = text;
        int[] Follow(IEnumerable<int> plates) => plates.Select(Now).OfType<int>().ToArray();
        var failed = Follow(failedPlates);
        failedPlates.Clear(); failedPlates.UnionWith(failed);
        if (LastBedTypeCheck is { BlockedPlates.Count: > 0 } bed) LastBedTypeCheck = bed with { BlockedPlates = Follow(bed.BlockedPlates).ToHashSet() };
    }

    /// <summary>The plates of the scene and what is on them, for <see cref="DropPlateMarksOfOtherPlates"/>.</summary>
    private string PlateOrder() => string.Join("|", editor.Plates.Select(p => p.EntityId + ":" + p.Name + ":" + string.Join(",", p.Members)));

    /// <summary>After an undo / redo from <paramref name="before"/>: when it changed the plates, an index may name another plate and the
    /// marks go (the active plate is checked again at once, the others when they are shown or sliced).</summary>
    private void DropPlateMarksOfOtherPlates(string before)
    {
        if (PlateOrder() == before) return;
        invalidPlates.Clear(); failedPlates.Clear();
    }

    /// <summary>Why the active plate cannot be sliced, in the UI language: the check's first error, else the plate type refusal.</summary>
    private string? BlockedReasonText => invalidPlates.TryGetValue(editor.ActivePlateIndex, out var text) ? text
        : ActivePlateBedBlocked ? BedRefusalText ?? LocalText.Get(BedRefusedFallback) : null;

    /// <summary>From the scene check's tick: once the revision has been still for the debounce, or at once after a plate switch.</summary>
    private void SliceCheckTick(long revision, DateTime now)
    {
        var plate = editor.ActivePlateIndex;
        if ((revision == sliceCheckedRevision && plate == sliceCheckedPlate) || SliceCheckOperation is { IsCompleted: false } || busy || editor.IsSlicing
            || editor.TransformsPending || TowerMovesPending || ActiveSliceChecker is not { } checker) return;
        if (revision != sliceCheckedRevision && now - revisionChangedAt < SceneValidationDebounce) return;
        SliceCheckOperation = RunSliceCheckAsync(revision, plate, checker);
    }

    private async Task RunSliceCheckAsync(long revision, int plate, Func<long, CancellationToken, Task<KernelResult<SliceCheck>>> checker)
    {
        var cancel = new CancellationTokenSource();
        sliceCheckCancel = cancel;
        var clock = Stopwatch.StartNew();
        KernelResult<SliceCheck> result;
        try { result = await Task.Run(() => checker(revision, cancel.Token)); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("validation", "pre-slice check failed: " + ex.Message);
            (sliceCheckedRevision, sliceCheckedPlate) = (revision, plate);
            return;
        }
        finally { if (ReferenceEquals(sliceCheckCancel, cancel)) sliceCheckCancel = null; cancel.Dispose(); }
        if (!IsPresentationActive) return;
        SliceCheckRuns++;
        switch (result.ErrorCode)
        {
            case ErrorCode.Success when result.Value is { } check && editor.Document.IsCurrent(revision) && editor.ActivePlateIndex == plate:
                (sliceCheckedRevision, sliceCheckedPlate) = (revision, plate);
                LastSliceCheckTime = clock.Elapsed;
                Vela.Application.Diagnostics.AppLog.Info("validation", $"pre-slice check of revision {revision}, plate {plate + 1}: {clock.Elapsed.TotalMilliseconds:0} ms"
                    + (check.Errors.Count == 0 ? "" : ", errors " + string.Join(",", check.Errors.Select(e => e.MessageId ?? e.Kind)))
                    + (check.Warnings.Count == 0 ? "" : ", warnings " + string.Join(",", check.Warnings.Select(w => w.EngineMessageId ?? "?")))
                    + (check.Bed.Refusal is null ? "" : ", plate type refused") + (check.Bed.Notes.Count == 0 ? "" : ", " + string.Join(",", check.Bed.Notes.Select(n => n.MessageId))));
                PublishSliceCheck(check);
                break;
            case ErrorCode.Success: case ErrorCode.Cancelled:
                break;
            case ErrorCode.Busy:
                revisionChangedAt = DateTime.UtcNow;   // the engine is slicing: try again after another quiet period
                break;
            case ErrorCode.Unsupported:
                sliceCheckUnsupported = true;
                Vela.Application.Diagnostics.AppLog.Info("validation", "pre-slice check not available: " + result.Message);
                break;
            default:
                (sliceCheckedRevision, sliceCheckedPlate) = (revision, plate);
                Vela.Application.Diagnostics.AppLog.Warning("validation", "pre-slice check unavailable: " + result.ErrorCode + " " + result.Message);
                break;
        }
    }

    /// <summary>The check's cards replace the last ones (gone findings close, unchanged ones stay); the buttons and plate bar follow.</summary>
    internal void PublishSliceCheck(SliceCheck check)
    {
        LastSliceCheck = check;
        var objects = NotificationSources.Objects(editor.Document.Snapshot().Geometry?.Json);
        var errors = SliceCheckErrorCards(check, objects, JumpToObject);
        if (errors.Count > 0) invalidPlates[check.PlateIndex] = ErrorText(check.Errors[0]);
        else invalidPlates.Remove(check.PlateIndex);
        Notifications.Replace(NotificationKind.ValidateError, errors);
        Notifications.Replace(NotificationKind.ValidateWarning, SliceCheckWarningCards(check, objects, JumpToObject));
        if (errors.Count > 0 && SlicingProgressCard.State is SlicingProgressState.Completed or SlicingProgressState.Cancelled) SlicingProgressCard.Hide();
        // The plate type vs filament part of the same run (cards, Cool Steel Plate blocking, Slice all).
        PublishBedTypeCheck(check.Bed);
    }

    /// <summary>The language changed: the cards again from the last result.</summary>
    private void RepublishSliceCheck()
    {
        if (LastSliceCheck is not { } check || check.PlateIndex != editor.ActivePlateIndex) return;
        PublishSliceCheck(check);
    }

    private static string ErrorText(SliceCheckError e) =>
        e.MessageId is { } id ? EngineText.Render(id, e.Parameters, e.Message) : EngineText.SceneMessage(e.Message);

    /// <summary>Official push_validate_error_notification: "Error:" + text (red), "Jump to [object]" when it names an object.</summary>
    internal static IReadOnlyList<Notification> SliceCheckErrorCards(SliceCheck check, IReadOnlyList<NotificationSources.SceneObject> objects, Func<int, bool> jumpTo)
    {
        var cards = new List<Notification>();
        foreach (var error in check.Errors)
        {
            var target = NotificationSources.FindObject(objects, error.ObjectName);
            var text = LocalText.Get("Error:") + "\n" + ErrorText(error);
            if (cards.Any(c => c.Text == text)) continue;
            cards.Add(new Notification
            {
                Kind = NotificationKind.ValidateError, Level = NotificationLevel.Error, Text = text,
                Hypertext = target is null ? "" : LocalText.Get("Jump to") + " [" + target.Name + "]",
                Action = target is null ? null : () => jumpTo(target.Index)   // false: the card stays
            });
        }
        return cards;
    }

    /// <summary>The check's warnings as the slice shows its validate warnings (official process_validation_warning).</summary>
    internal static IReadOnlyList<Notification> SliceCheckWarningCards(SliceCheck check, IReadOnlyList<NotificationSources.SceneObject> objects, Func<int, bool> jumpTo) =>
        NotificationSources.SliceWarnings(check.Warnings.Where(w => w.Source == "validate").ToArray(), objects, jumpTo).Validation;

    /// <summary>A plate switch: the cards described the plate left; the new plate's check runs at the next tick.</summary>
    private void NoteSliceCheckPlateSwitched()
    {
        if (LastSliceCheck is { } check && check.PlateIndex != editor.ActivePlateIndex)
        {
            Notifications.CloseKind(NotificationKind.ValidateError);
            Notifications.CloseKind(NotificationKind.ValidateWarning);
        }
    }

    private void StopSliceCheck() => sliceCheckCancel?.Cancel();
}
