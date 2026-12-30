using Vela.Application;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// Owner 12-07: an edit that outdates the result the preview page shows keeps the preview page (as Bambu Studio 2.9.2.62,
// Plater::priv::update_background_process: reset_gcode_toolpaths + preview->reload_print, no tab change) and drops the toolpaths;
// a card offers "Slice plate" for the shown plate. Bambu itself shows no card (only the plate goes unsliced and the Slice plate
// button becomes active again); the card is an intended difference the owner asked for. Only the active plate's own result counts:
// display settings, plate switches and preferences never outdate it, and a value still being typed is not committed yet.
public sealed partial class MainWindow
{
    internal const string PreviewOutdatedText = "Settings or model changed; slice again.";
    internal const string PreviewOutdatedSliceText = "Slice plate";

    // The active plate and its result while the preview page shows one; Job is empty after a slice that arrived outdated. Null when it
    // shows none.
    private (int Plate, Guid Job)? previewResultWatched;
    private bool previewOutdatedShown;

    /// <summary>Tests: the plate and job the preview page watches.</summary>
    internal (int Plate, Guid Job)? PreviewResultWatched => previewResultWatched;

    /// <summary>Tests: the "slice again" card while it shows.</summary>
    internal Notification? PreviewOutdatedCard => Notifications.All.FirstOrDefault(n => n.Kind == NotificationKind.SliceOutdated);

    private void WatchShownPreviewResult()
    {
        if (IsPreviewMode && editor.CurrentPreview is { } shown) previewResultWatched = (editor.ActivePlateIndex, shown.JobId);
        else if (!IsPreviewMode) previewResultWatched = null;
        UpdatePreviewOutdatedPrompt();
    }

    /// <summary>Runs after every availability refresh (each scene edit, undo / redo, move, TCO switch change ends in one): the preview page
    /// whose plate result went stale shows the "slice again" card. The card goes when the page shows a current result, another plate,
    /// Prepare, or while a slice runs (its end decides again).</summary>
    private void UpdatePreviewOutdatedPrompt()
    {
        if (closing || !IsPresentationActive) return;
        ShowPreviewShells();
        if (!IsPreviewMode) { previewResultWatched = null; ClosePreviewOutdatedPrompt(); return; }
        if (sliceRunning) { ClosePreviewOutdatedPrompt(); return; }
        var plate = editor.ActivePlateIndex;
        if (editor.CurrentPreview is { } current) { previewResultWatched = (plate, current.JobId); ClosePreviewOutdatedPrompt(); return; }
        if (previewResultWatched is not { } watched) { ClosePreviewOutdatedPrompt(); return; }
        // Another plate is shown now (a plate switch): its result, or none, is its own matter.
        if (watched.Plate != plate) { previewResultWatched = null; ClosePreviewOutdatedPrompt(); return; }
        if (editor.GetPlateResultAvailability(plate).State != PlateResultAvailabilityState.Stale) { ClosePreviewOutdatedPrompt(); return; }
        // Shown once per outdating: a card the user closed stays closed until the plate is current again.
        if (previewOutdatedShown) return;
        previewOutdatedShown = true;
        Vela.Application.Diagnostics.AppLog.Info("preview", "plate " + (plate + 1) + " result outdated in the preview: slice-again card");
        LayoutNotificationStack();   // the toolpaths (and their sliders) are gone
        status.Text = LocalText.Get(PreviewOutdatedText);
        Notifications.Push(new Notification
        {
            Kind = NotificationKind.SliceOutdated, Level = NotificationLevel.Warning, DurationSeconds = 0,   // no toolpaths until the next slice
            Text = LocalText.Get(PreviewOutdatedText), Hypertext = LocalText.Get(PreviewOutdatedSliceText),
            Action = () => { _ = ResliceOutdatedPreviewPlate(); return true; },
        });
    }

    /// <summary>What the preview page draws while it has no toolpaths: the printable instances on the shown plate.</summary>
    private void ShowPreviewShells()
    {
        HashSet<(int, int)>? shown = null;
        if (IsPreviewMode && editor.Plates is var plates && editor.ActivePlateIndex is >= 0 and var active && active < plates.Count)
        {
            var scene = editor.SceneJson;
            shown = [.. plates[active].Members.Select(m => (m.ObjectIndex, m.InstanceIndex)).Where(m => EditorSession.InstancePrintable(scene, m.ObjectIndex, m.InstanceIndex))];
        }
        viewport.ShellInstances = shown;
    }

    private void ClosePreviewOutdatedPrompt()
    {
        if (!previewOutdatedShown) return;
        previewOutdatedShown = false;
        Notifications.CloseKind(NotificationKind.SliceOutdated);
    }

    /// <summary>The card's link: Slice plate for the shown plate, as the sidebar button and a plate item click (the selection only
    /// changes the label, so it is restored).</summary>
    internal async Task ResliceOutdatedPreviewPlate()
    {
        if (busy || closing || !IsPreviewMode || editor.CurrentSlice is not null) return;
        var previous = SliceSelection;
        SelectSliceAction(SliceAction.SlicePlate);
        try { await Slice(); }
        finally { if (!closing) SelectSliceAction(previous); }
    }

    /// <summary>A slice ended, but the scene changed while it ran: the active plate's result is already stale.</summary>
    private bool SliceArrivedOutdated() =>
        editor.CurrentPreview is null && editor.GetPlateResultAvailability(editor.ActivePlateIndex).State == PlateResultAvailabilityState.Stale;

    /// <summary>The outdated slice ended in the preview page: the page stays and watches the plate, so the card shows.</summary>
    private void KeepPreviewAfterOutdatedSlice()
    {
        previewResultWatched = (editor.ActivePlateIndex, Guid.Empty);
        status.Text = LocalText.Get(PreviewOutdatedText);
    }
}
