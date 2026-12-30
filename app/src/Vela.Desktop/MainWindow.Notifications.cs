using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Vela.Application;
using Vela.Application.Tco;
using Vela.Contracts;
using Vela.Desktop.Notifications;
using Vela.Localization;
namespace Vela.Desktop;

// Notifications over the 3D scene: the slicing progress card with the daily tips, and the warning / info cards of the scene
// check, the large meshes and the slice's TCO safety check, stacked at the lower right of Prepare and Preview. The status bar
// keeps its short text; real failures keep their dialog.
public sealed partial class MainWindow
{
    // Debug-only cards (D-UI-029) are drawn while debug mode is on.
    internal NotificationCenter Notifications { get; } = new() { ShowDebugOnly = () => DebugSettings.Enabled };
    internal SlicingProgress SlicingProgressCard { get; } = new();
    internal DailyTips? Tips { get; private set; }
    internal NotificationStackView? NotificationStack { get; private set; }
    /// <summary>The plate number of "Slicing plate %1%:" (1-based): the plate being sliced, which is the active plate (Slice all
    /// selects each plate before slicing it). Test seam: null uses the active plate.</summary>
    internal Func<int>? SlicingPlateNumber { get; set; }
    private int CurrentSlicingPlateNumber => SlicingPlateNumber?.Invoke() ?? editor.ActivePlateIndex + 1;
    internal HintPreferenceStore HintStore { get; set; } = new(Path.Combine(DataRoot.Root, "preferences.json"));

    private Control CreateNotificationStack()
    {
        Tips = new DailyTips(LoadHints(), HintStore);
        NotificationStack = new NotificationStackView(Notifications, SlicingProgressCard, Tips, CancelSlice, seriousWarnings ?? (Control?)sliceConflictBanner, CreatePlateProgressPanel());
        if (sliceConflictLife is not null && sliceConflictBanner is not null) NotificationStack.AttachTimed(sliceConflictLife, sliceConflictBanner);
        NotificationStack.Covered = () => IsDevicePageShown || IsCalibrationPageShown || homeHost?.IsVisible == true || projectInfoHost?.IsVisible == true;
        LayoutNotificationStack();
        return NotificationStack;
    }

    internal static IReadOnlyList<HintSource> LoadHints()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Vela.Desktop/Assets/Data/hints.ini"));
            using var reader = new StreamReader(stream);
            return DailyTips.Parse(reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is IOException or FileNotFoundException or InvalidOperationException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("notifications", "hints unavailable: " + ex.Message);
            return [];
        }
    }

    /// <summary>10 px from the right and bottom; over a loaded G-code preview, clear of the layer sliders.</summary>
    private void LayoutNotificationStack()
    {
        if (NotificationStack is null) return;
        var sliders = IsPreviewMode && editor.CurrentPreview is not null && viewport.PreviewSummary is not null;
        // The preview also has the toolhead player bar along the bottom (play controls, nozzle / opacity options, collision badge): the
        // cards sit above it.
        var player = sliders && previewOverlay is { IsVisible: true } overlay ? overlay.PlayerTopFromBottom : 0;
        NotificationStack.Margin = sliders ? new Thickness(0, 0, 164 * 0.6, Math.Max(64 * 0.6, player + 8)) : new Thickness(0, 0, 10, 10);
        NotificationStack.PreviewMode = IsPreviewMode;
    }

    /// <summary>"Slicing" + " plate %1%:" + the stage, as Lix words the progress card; the card adds the full stop. In a Slice all of
    /// several plates the plate also says which of them it is, "plate 2 (2/3):".</summary>
    internal static string SlicingProgressCardText(int plate, string? message, int ordinal = 0, int count = 0)
    {
        var label = plate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (count > 1 && ordinal > 0)
            label += string.Create(System.Globalization.CultureInfo.InvariantCulture, $" ({ordinal}/{count})");
        return LocalText.Get("Slicing") + LocalText.Get(" plate %1%:").Replace("%1%", label, StringComparison.Ordinal) + SliceProgressText(message);
    }

    /// <summary>Which plate of the running Slice all is being sliced (null: a single plate).</summary>
    private SliceAllProgress? sliceAllPosition;

    /// <summary>A Slice all starts a plate: the card goes back to its preparing stage at 0 %, so the plate's own progress shows (the
    /// card ignores a lower percentage than it shows).</summary>
    internal void NoteSliceAllPlateBegan(SliceAllProgress progress)
    {
        if (!sliceRunning) return;
        sliceAllPosition = progress;
        if (SlicingProgressCard.State is not (SlicingProgressState.Began or SlicingProgressState.Progress)) return;
        SlicingProgressCard.Preparing(SlicingProgressCardText(progress.PlateIndex + 1, PreparingToSliceText, progress.Ordinal, progress.Count));
    }

    /// <summary>The engine has finished: the card stays at the engine's last percentage (98 %, Saving the output files) while the
    /// preview loads, and moves with its stages.</summary>
    internal void NoteSlicePreviewLoading() =>
        SlicingProgressCard.LoadingPreview(LocalText.Get("Loading preview…"), Math.Max(PreviewLoadFloor, SlicingProgressCard.Percentage));

    private const double PreviewLoadFloor = 0.98;

    /// <summary>A WebGPU preview load stage (posted from the render thread). The first preview of a view creates its GPU device first
    /// ("Preparing the 3D view…", about 1–2 s).</summary>
    internal void NotePreviewLoadStage(Vela.Rendering.PreviewLoadStage stage)
    {
        var (text, percentage) = stage switch
        {
            Vela.Rendering.PreviewLoadStage.PreparingView => ("Preparing the 3D view…", 0.98),
            Vela.Rendering.PreviewLoadStage.Reading => ("Loading preview…", 0.985),
            Vela.Rendering.PreviewLoadStage.Uploading => ("Loading preview…", 0.99),
            _ => ("Loading preview…", 0.995),
        };
        SlicingProgressCard.PreviewLoadStage(LocalText.Get(text), percentage);
    }

    /// <summary>The slicing warnings of the last slice go, the card waits for the first progress, another tip.</summary>
    internal void NoteSlicingBegan()
    {
        Notifications.CloseKind(NotificationKind.SlicingWarning);
        Notifications.CloseKind(NotificationKind.SlicingError);
        SlicingProgressCard.Began();
        Tips?.Randomize();
        // Known difference: Lix keeps the card hidden until the first progress. Here the session and the Worker prepare for seconds
        // first (scene gate, output reservation, TCO request, model re-import), so the card shows at once in a preparing stage.
        SlicingProgressCard.Preparing(LocalText.Get(PreparingToSliceText));
    }

    internal const string PreparingToSliceText = "Preparing to slice…";

    private void HideRunningSlicingCard()
    {
        if (SlicingProgressCard.State is SlicingProgressState.Began or SlicingProgressState.Progress) SlicingProgressCard.Hide();
    }

    // 100 % from the engine does not complete the card: "Slice complete" waits for the preview (Slice()).
    internal void NoteSlicingProgress(string? message, double? percent) =>
        SlicingProgressCard.SetPercentage(SlicingProgressCardText(CurrentSlicingPlateNumber, message, sliceAllPosition?.Ordinal ?? 0, sliceAllPosition?.Count ?? 0),
            percent is { } value ? value / 100 : Math.Max(0, SlicingProgressCard.Percentage), completeAtFull: false);

    /// <summary>The end of a slice: complete, cancelled, or a failure, which hides the card and keeps its dialog.</summary>
    internal void NoteSlicingFinished(ErrorCode code)
    {
        if (code == ErrorCode.Success) SlicingProgressCard.Complete();
        else if (code == ErrorCode.Cancelled) SlicingProgressCard.Cancelled(LocalText.Get("Slicing Canceled"));
        else SlicingProgressCard.Hide();
    }

    /// <summary>The slice's warnings (bridge "warnings", including the Print::validate warnings, which replace the validation cards)
    /// and its non-blocking TCO safety-check warnings.</summary>
    internal const string TowerRelocatedTemplate = "The wipe tower overlapped the objects and was moved from ({0}, {1}) to ({2}, {3}).";
    /// <summary>"No sparse layers": the toolhead would have hit the model while printing on the lowered tower (D-TCO-005 0.4).</summary>
    internal const string TowerMovedForToolheadMessageId = "W-TC-025";
    internal const string TowerMovedForToolheadTemplate = "The wipe tower was moved from ({0}, {1}) to ({2}, {3}) so the toolhead does not hit the model.";
    /// <summary>SliceCore moved the tower back inside the printable area: the generated tower with its brim went past the bed edge.</summary>
    internal const string TowerMovedIntoBedTemplate = "The wipe tower went outside the printable area and was moved from ({0}, {1}) to ({2}, {3}).";
    /// <summary>The lane tower option was on but the print file has the normal prime tower.</summary>
    internal const string LaneTowerOffTemplate = "The lane tower is not used: {0}. The print file has the normal prime tower.";
    internal const string TowerNearObjectsTemplate = "Tower only on filament-change layers is not used: a part within {0} mm of the prime tower is taller than the toolhead can clear, so the whole tower is printed on every layer. Move the part or the prime tower further apart and slice again.";
    internal const string TowerNearObjectsText = "Tower only on filament-change layers is not used: a part close to the prime tower is taller than the toolhead can clear, so the whole tower is printed on every layer. Move the part or the prime tower further apart and slice again.";
    private static string Mm(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The card text for a tower SliceCore moved, in the UI language: why (off the objects, into the printable area, away from the
    /// model the toolhead would hit) and from where to where.</summary>
    internal static string TowerRelocationText(TowerRelocation moved) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture,
            LocalText.Get(moved.ForToolhead ? TowerMovedForToolheadTemplate : moved.OutOfBed ? TowerMovedIntoBedTemplate : TowerRelocatedTemplate, "slicecore"),
            Mm(moved.FromX), Mm(moved.FromY), Mm(moved.X), Mm(moved.Y));
    internal static Notification TowerRelocationNote(TowerRelocation moved) => new()
    {
        Kind = NotificationKind.SlicingWarning, Level = NotificationLevel.PrintInfo, Key = "tower-relocation", ToolTip = "tower-relocation", DebugOnly = true,
        Text = LocalText.Get(NotificationSources.DebugInfoHeading, "slicecore") + "\n" + TowerRelocationText(moved),
        DurationSeconds = NotificationCenter.StandardDuration(NotificationLevel.PrintInfo)
    };
    private static string ObjectDisplayName(System.Text.Json.JsonElement? scene, int index) =>
        scene is { ValueKind: System.Text.Json.JsonValueKind.Object } json && json.TryGetProperty("objects", out var objects) && index >= 0 && index < objects.GetArrayLength()
            && objects[index].TryGetProperty("name", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String ? name.GetString()! : "#" + (index + 1);

    internal void PublishSliceNotifications()
    {
        var preview = editor.CurrentPreview;
        // The engine's "tower placed elsewhere for the toolhead" line (W-TC-025) is what the live check shows before slicing; after the
        // slice the tower-relocation card below says it with the written-back position.
        var sliceWarnings = WithoutBedTypeWarnings(preview?.Warnings)?.Where(w => w.EngineMessageId != TowerMovedForToolheadMessageId).ToArray();
        var (slicing, validation) = NotificationSources.SliceWarnings(sliceWarnings,
            NotificationSources.Objects(editor.Document.Snapshot().Geometry?.Json), JumpToObject,
            preview is null ? null : NotificationSources.LayerLookup(viewport.PreviewSummary));
        foreach (var card in slicing) Notifications.Push(card);
        LogDebugOnly(slicing.Concat(validation));
        // Dimension calibration: objects that did not take it, the plate's shrinkage outcome, notes.
        var sceneObjects = editor.Document.Snapshot().Geometry?.Json;
        foreach (var card in DimensionCalibrationCards(preview?.DimensionCalibration, index => ObjectDisplayName(sceneObjects, index)))
            Notifications.Push(card);
        UpdateDimensionCalibrationBanner();
        // SliceCore moved the wipe tower off the objects or back inside the printable area; written back to the project for a
        // model-mode slice. Already put right, nothing for the user to do: a debug-only note (owner 2026-12-28).
        if (preview is not null && editor.TowerRelocationOf(preview.JobId) is { } moved)
        {
            var note = TowerRelocationNote(moved);
            Notifications.Push(note);
            LogDebugOnly([note]);
        }
        // "Tower only on filament-change layers" fell back because a part is near the tower.
        if (PrintSummaryView.NearTowerFallback(preview?.TcoJob?.PrintSummary))
            Notifications.Push(new Notification
            {
                Kind = NotificationKind.SlicingWarning, Level = NotificationLevel.Warning, Key = "tower-near-objects",
                Text = double.TryParse(Config("extruder_clearance_radius"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var radius) && radius > 0
                    ? string.Format(System.Globalization.CultureInfo.InvariantCulture, LocalText.Get(TowerNearObjectsTemplate, "slicecore"), Mm(radius))
                    : LocalText.Get(TowerNearObjectsText, "slicecore")
            });
        if (preview?.TcoJob?.PrintSummary is { } summary && editor.CurrentTcoJobKey is { } laneKey
            && summary.Features.Any(f => f.Key == LaneComparisonView.SwitchKey && f.Value == "1"))
            _ = PublishLaneTowerOffAsync(laneKey, summary);
        if (preview?.Warnings is not null) Notifications.Replace(NotificationKind.ValidateWarning, validation);
        // The TCO safety check's warnings stay in the TCO results card and the upload check, not in this stack: one card per finding
        // flooded the view.
    }

    /// <summary>D-UI-029: the warnings no user can act on are in the log (and so in the diagnostics bundle) whether or not debug mode
    /// shows them.</summary>
    private static void LogDebugOnly(IEnumerable<Notification> cards)
    {
        foreach (var card in cards.Where(c => c.DebugOnly))
            Vela.Application.Diagnostics.AppLog.Info("notifications", "debug-only warning (" + card.ToolTip + "): " + card.Text.Replace('\n', ' ')
                + (card.Details.Length == 0 ? "" : " | " + card.Details.Replace('\n', ' ')));
    }

    /// <summary>The lane tower option is on but the file has another tower: one warning card with the reason from the job's lane plan.
    /// Best effort; a failed query shows nothing here and the TCO results card still reports it.</summary>
    private async Task PublishLaneTowerOffAsync(TcoJobKey key, Vela.Contracts.Tco.TcoPrintSummary summary)
    {
        try
        {
            var lane = await editor.TcoJobResults.LanePlanAsync(key, CancellationToken.None);
            if (!lane.IsSuccess || lane.Value is null) return;
            var view = LaneComparisonView.From(lane.Value, null, summary);
            if (view.GcodeTower == LaneGcodeTower.Lane) return;
            string why = view.OffReason.Length == 0 ? Tco.TcoText.Get("no prime tower") : LaneComparisonView.OffReasonLabel(view.OffReason, Tco.TcoText.Get);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (editor.CurrentTcoJobKey != key) return;
                Notifications.Push(new Notification
                {
                    Kind = NotificationKind.SlicingWarning, Level = NotificationLevel.Warning, Key = "lane-tower-off",
                    Text = string.Format(System.Globalization.CultureInfo.InvariantCulture, LocalText.Get(LaneTowerOffTemplate, "slicecore"), why)
                });
            });
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException)
        { System.Diagnostics.Trace.WriteLine("lane tower notice: " + ex.Message); }
    }

    /// <summary>After a published import: the scene check's warnings (the last set replaced) and the simplify suggestions.</summary>
    internal void PublishImportNotifications(ImportReportPresentation report, bool validationCards = true)
    {
        var snapshot = editor.Document.Snapshot();
        var objects = NotificationSources.Objects(snapshot.Geometry?.Json);
        var current = ImportValidationIsCurrent(report, snapshot.Revision);
        // The pre-slice check, when the engine has it, is the live validation: the import's own scene check is not shown and does not
        // stand for the check of this revision.
        if (!SliceCheckActive)
        {
            PublishValidation(validationCards && current ? report.SceneValidation : null, objects);
            if (current && report.SceneValidation is { ValueKind: System.Text.Json.JsonValueKind.Object })
                NoteSceneValidated(snapshot.Revision);
        }
        foreach (var (obj, triangles) in NotificationSources.LargeMeshes(objects, snapshot.Geometry?.Meshes ?? []))
            Notifications.Push(NotificationSources.SimplifySuggestion(obj, triangles));
    }

    /// <summary>Slicing warnings of deleted objects close, the rest are greyed while the scene differs from the slice they describe
    /// (current again when an undo returns to it).</summary>
    private void ActualizeSlicingWarnings()
    {
        var living = NotificationSources.Objects(editor.Document.Snapshot().Geometry?.Json).Select(o => o.Key).OfType<string>().ToHashSet();
        Notifications.CloseReleasedObjects(NotificationKind.SlicingWarning, living);
        Notifications.SetGray(NotificationKind.SlicingWarning, editor.CurrentPreview is null);
    }

    /// <summary>The check's warnings replace the validation warning cards; its errors become the error cards (closed when it
    /// passes), and an error hides the slicing progress card.</summary>
    private System.Text.Json.JsonElement? publishedValidation;

    private void RepublishValidation()
    {
        if (SliceCheckActive) { RepublishSliceCheck(); return; }
        PublishValidation(publishedValidation, NotificationSources.Objects(editor.Document.Snapshot().Geometry?.Json));
    }

    private void PublishValidation(System.Text.Json.JsonElement? validation, IReadOnlyList<NotificationSources.SceneObject> objects)
    {
        publishedValidation = validation?.Clone();
        Notifications.Replace(NotificationKind.ValidateWarning, NotificationSources.ValidationWarnings(validation, objects, JumpToObject));
        var errors = NotificationSources.ValidationErrors(validation, objects, JumpToObject);
        Notifications.Replace(NotificationKind.ValidateError, errors);
        if (errors.Count > 0 && SlicingProgressCard.State is SlicingProgressState.Completed or SlicingProgressState.Cancelled) SlicingProgressCard.Hide();
    }

    /// <summary>Prepare, the object's row selected. False keeps the card.</summary>
    internal bool JumpToObject(int index)
    {
        if (closing || index < 0 || index >= NotificationSources.Objects(editor.Document.Snapshot().Geometry?.Json).Count) return false;
        SelectMode(false);
        editor.SelectObjects([index]);
        FrameJumpTarget(index);
        return false;
    }

    /// <summary>Known difference: Lix's "Jump to" only switches to Prepare and selects the row; here the camera also frames the object
    /// as the zoom button / row double-click do.</summary>
    private void FrameJumpTarget(int index) => viewport.FitObject(index);

    /// <summary>A scene refresh: object cards of deleted objects close; the slicing warnings go with the slice they describe.</summary>
    private void RefreshNotifications()
    {
        var snapshot = editor.Document.Snapshot();
        var living = NotificationSources.LargeMeshes(NotificationSources.Objects(snapshot.Geometry?.Json), snapshot.Geometry?.Meshes ?? [])
            .Select(x => NotificationSources.ObjectKey(x.Object, x.Triangles)).ToHashSet();
        Notifications.CloseReleasedObjects(NotificationKind.SimplifySuggestion, living);
        ActualizeSlicingWarnings();
        LayoutNotificationStack();
    }
}
