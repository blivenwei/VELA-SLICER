using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.DimensionCalibration;
using Vela.Contracts;

namespace Vela.Desktop.Calibration;

// The wizard, shown in the right column in place of the overview. Step 1 chooses the heads; step 2 generates the piece in a new project
// tab; step 3 enters the measurements of a pending piece and saves them into the presets.
internal sealed partial class DimensionCalibrationView
{
    private CancellationTokenSource? wizardCancel;
    private Button? generateButton, saveButton;

    internal Button? GenerateButton => generateButton;
    internal Button? SaveButton => saveButton;
    internal Dictionary<(int Head, string Feature), TextBox> MeasurementBoxes { get; } = [];
    internal TextBlock? WizardMessage { get; private set; }
    internal IReadOnlyDictionary<string, string> SavedAs { get; private set; } = new Dictionary<string, string>();

    private void ShowWizard(int step, string title, Control content, Control? footer = null)
    {
        var steps = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        string[] names = ["Choose heads", "Generate the piece", "Enter measurements"];
        for (var i = 0; i < names.Length; i++)
            steps.Children.Add(new TextBlock { Text = (i + 1).ToString(CultureInfo.CurrentCulture) + " " + Tr(names[i]),
                FontWeight = i + 1 == step ? FontWeight.SemiBold : FontWeight.Normal, Foreground = i + 1 == step ? ShellStyles.AccentText : ShellStyles.MutedInk });
        var cancel = Plain("Cancel", "DimCalWizardCancel");
        cancel.Click += (_, _) => CloseWizard();
        var bar = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(cancel, Dock.Right);
        bar.Children.Add(cancel); bar.Children.Add(steps);
        WizardMessage = new TextBlock { Name = "DimCalWizardMessage", Foreground = ShellStyles.AccentText, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(24, 16, 24, 24), Children =
        {
            bar,
            new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
            content,
            WizardMessage,
        } };
        if (footer is not null) body.Children.Add(footer);
        wizardHost.Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        wizardHost.IsVisible = true;
        overviewScroll.IsVisible = false;
    }

    internal void CloseWizard()
    {
        if (Running) return;   // a running generation or save is cancelled from the busy card
        wizardCancel?.Cancel();
        wizardHost.Content = null;
        wizardHost.IsVisible = false;
        overviewScroll.IsVisible = true;
        generateButton = saveButton = null;
        MeasurementBoxes.Clear();
        Refresh();
    }

    private void Say(string text)
    {
        if (WizardMessage is null) return;
        WizardMessage.Text = text;
        WizardMessage.IsVisible = text.Length > 0;
    }

    // ---- step 1: heads ----

    /// <summary>Why the wizard cannot make a head's piece, in plain words. The compensations are not checked: the piece prints with them
    /// and the entry adds them back.</summary>
    internal static string HeadProblemText(string problem, int? other) => problem switch
    {
        DimCalPieceBuilder.OuterWall => string.Format(CultureInfo.CurrentCulture, Tr("The process gives the outer wall to filament {0}; the outer wall of the piece would not be printed by this head."), other),
        DimCalPieceBuilder.MappedWhenSlicing => Tr("Map the filaments manually first, each to the head that really prints it."),
        "changed" => Tr("The new tab does not print the chosen filament on this head; the project changed meanwhile. Start again."),
        _ => problem,
    };

    internal void StartWizard()
    {
        if (Running || disposed) return;
        var editor = host.Editor;
        var config = DimCalConfig.Configuration(editor.ActivePlateConfigurationJson());
        var mapping = DimCalPieceBuilder.MappingProblem(config);
        var rows = new List<(CheckBox Box, int Head, Func<int?> Slot)>();
        var list = new StackPanel { Spacing = 8 };
        if (mapping is not null) list.Children.Add(Warning(HeadProblemText(mapping, null)));
        foreach (var option in editor.DimensionCalibrationHeadOptions())
        {
            var box = new CheckBox { Name = "DimCalWizardHead_" + option.Head, Content = string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), option.Head),
                IsEnabled = option.Slots.Count > 0, MinWidth = 90 };
            var detail = new StackPanel { Spacing = 2 };
            Func<int?> chosen = () => null;
            var problem = new TextBlock { Foreground = ShellStyles.AccentText, TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SmallFontSize, IsVisible = false, Name = "DimCalWizardProblem_" + option.Head };
            void Check(int slot)
            {
                var p = DimCalPieceBuilder.HeadProblem(config, slot);
                problem.Text = p is { } found ? HeadProblemText(found.Problem, found.Other) : "";
                problem.IsVisible = p is not null;
            }
            if (option.Slots.Count == 0) detail.Children.Add(Note(mapping is null ? Tr("No filament is assigned to this head.") : ""));
            else if (option.Slots.Count == 1)
            {
                var only = option.Slots[0];
                detail.Children.Add(SlotText(config, only, option.Head));
                chosen = () => only;
                Check(only);
            }
            else
            {
                var slots = option.Slots.ToArray();
                var picker = new ComboBox { Name = "DimCalWizardSlot_" + option.Head, MinWidth = 260, SelectedIndex = 0,
                    ItemsSource = slots.Select(f => string.Format(CultureInfo.CurrentCulture, Tr("Filament {0}"), f) + " " + DimCalConfig.PresetName(config, f)).ToArray() };
                picker.SelectionChanged += (_, _) => { if (picker.SelectedIndex >= 0) Check(slots[picker.SelectedIndex]); };
                detail.Children.Add(picker);
                chosen = () => picker.SelectedIndex >= 0 ? slots[picker.SelectedIndex] : null;
                Check(slots[0]);
            }
            detail.Children.Add(problem);
            box.IsCheckedChanged += (_, _) => UpdateGenerate();
            rows.Add((box, option.Head, chosen));
            list.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { box, detail } });
        }
        list.Children.Add(Note(Tr("Each head uses the filament this project assigns to it; if that differs from what the printer has loaded, sync the filaments in Prepare first.")));
        list.Children.Add(Note(Tr("The pieces open in a new project tab with this project's printer, process and filament presets; only by-object printing is set there.")));
        foreach (var hint in DimCalPieceBuilder.Hints(config))
            list.Children.Add(Warning(hint == DimCalPieceBuilder.BrimHint
                ? Tr("A brim is on: the bottom width (elephant foot) would be measured on the brim. Turn the brim off before calibrating.")
                : Tr("A prime tower is on: the pieces are printed with a tower, which takes more filament and time.")));
        if (!editor.DimensionCalibrationPatchSupported) list.Children.Add(Warning(Tr("The current slicing engine cannot save dimension calibration.")));
        generateButton = Primary("Generate calibration piece", "DimCalGenerateButton");
        generateButton.Click += async (_, _) =>
        {
            var heads = rows.Where(r => r.Box.IsChecked == true && r.Slot() is not null).Select(r => new DimCalPieceHead(r.Head, r.Slot()!.Value)).ToArray();
            if (heads.Length == 0) return;
            await GenerateAsync(heads);
        };
        void UpdateGenerate() { if (generateButton is not null) generateButton.IsEnabled = !Running && mapping is null && rows.Any(r => r.Box.IsChecked == true); }
        UpdateGenerate();
        ShowWizard(1, Tr("Dimension calibration: choose the heads"), list, generateButton);
    }

    private static Control SlotText(IReadOnlyDictionary<string, string> config, int slot, int head) => new TextBlock
    {
        Text = string.Format(CultureInfo.CurrentCulture, Tr("Filament {0}"), slot) + " " + DimCalConfig.PresetName(config, slot)
            + " · " + string.Format(CultureInfo.CurrentCulture, Tr("nozzle {0} mm"), DimCalConfig.NozzleDiameter(config, head)),
        VerticalAlignment = VerticalAlignment.Center,
    };

    // ---- step 2: generate ----

    private Task GenerateAsync(IReadOnlyList<DimCalPieceHead> heads) => RunAsync(async () =>
    {
        if (host.ProjectTabsFull()) { Say(Tr("All project tabs are in use; close one first.")); return; }
        if (generateButton is not null) generateButton.IsEnabled = false;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var busy = host.BeginBusy(Tr("Generating the calibration piece…"), cancel.Cancel);
        var created = await host.CreatePieceSession();
        if (!created.IsSuccess)
        {
            host.FailBusy(busy, FailureText(new(created.ErrorCode, created.Message)));
            if (generateButton is not null) generateButton.IsEnabled = true;
            return;
        }
        var (piece, finish) = created.Value;
        DimCalGenerateOutcome outcome;
        try
        {
            outcome = await EditorSession.GenerateDimensionCalibrationPieceAsync(host.Editor, piece, heads, host.Pending,
                h => string.Format(CultureInfo.CurrentCulture, Tr("Dimension calibration head {0}"), h), host.Clock(), cancel.Token);
        }
        catch (OperationCanceledException) { outcome = new(new(ErrorCode.Cancelled), false); }
        if (!outcome.KeepTab)
        {
            await finish(false);
            if (outcome.Result.ErrorCode == ErrorCode.Cancelled && outcome.Problem is null) { host.EndBusy(busy); if (generateButton is not null) generateButton.IsEnabled = true; return; }
            host.EndBusy(busy);
            Say(outcome.Problem is { } p ? (p.Head > 0 ? string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), p.Head) + ": " : "") + HeadProblemText(p.Problem, p.Other)
                : outcome.Result.Message == DimCalPieceBuilder.DoesNotFit ? Tr("The pieces do not fit on the plate; choose fewer heads.") : FailureText(outcome.Result));
            if (generateButton is not null) generateButton.IsEnabled = true;
            return;
        }
        var shown = await finish(true);
        host.EndBusy(busy);
        if (disposed) return;   // the page went meanwhile: the piece stays in the pending list
        var done = new StackPanel { Spacing = 8 };
        if (outcome.Item is { } item)
        {
            done.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = Tr("The calibration piece is in a new project tab. Slice and print it there; after printing, measure it and enter the values from the list of pieces waiting for measurements.") });
            done.Children.Add(Note(Tr("The XY shrinkage the piece is sliced with is read from its last slice in that tab.")));
            done.Children.Add(Note(item.PiecePath));
        }
        else done.Children.Add(Warning(string.Format(CultureInfo.CurrentCulture, Tr("The new project tab stays, but step {0} was not done: {1}"), outcome.Step, FailureText(outcome.Result))));
        if (!shown.IsSuccess && shown.ErrorCode != ErrorCode.Cancelled) done.Children.Add(Warning(FailureText(shown)));
        var back = Primary("Back to the overview", "DimCalWizardDone");
        back.Click += (_, _) => CloseWizard();
        ShowWizard(2, outcome.Item is null ? Tr("Calibration piece not complete") : Tr("Calibration piece generated"), done, back);
    });

    private Task OpenPieceAsync(string path) => OpenAsync(path, "The calibration piece could not be opened: {0}");

    private async Task OpenAsync(string path, string failure)
    {
        var opened = await host.OpenProjectTab(path);
        if (!opened.IsSuccess && opened.ErrorCode != ErrorCode.Cancelled)
        {
            var text = string.Format(CultureInfo.CurrentCulture, Tr(failure), opened.Message ?? opened.ErrorCode.ToString());
            if (wizardHost.IsVisible) Say(text);
            else Problem(opened, text);
        }
    }

    // ---- step 3: measurements ----

    internal static string FeatureText(DimCalPendingFeature f) => f.Feature switch
    {
        "armX" => Tr("Long arm along X (80 mm)"),
        "armY" => Tr("Long arm along Y (50 mm)"),
        "square10" => Tr("Square 10 mm"),
        "square20" => Tr("Square 20 mm"),
        "hole6" => Tr("Hole 6 mm"),
        "hole10" => Tr("Hole 10 mm"),
        "foot20" => Tr("Bottom width of the 20 mm square (widest part of the first layer)"),
        _ => f.Feature + " (" + f.Nominal.ToString("0.###", CultureInfo.CurrentCulture) + " mm)",
    };

    internal static double? Measured(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return null;
        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !double.TryParse(t, NumberStyles.Float, CultureInfo.CurrentCulture, out v)) return null;
        return double.IsFinite(v) && v > 0 && v <= 1000 ? v : null;
    }

    private void StartMeasurementKeepingValues(DimCalPendingItem item)
    {
        var typed = MeasurementBoxes.ToDictionary(x => x.Key, x => x.Value.Text);
        var message = WizardMessage?.Text ?? "";
        StartMeasurement(item);
        foreach (var (key, box) in MeasurementBoxes) if (typed.TryGetValue(key, out var text)) box.Text = text;
        Say(message);
    }

    internal void StartMeasurement(DimCalPendingItem item)
    {
        if (Running || disposed) return;
        wizardCancel?.Cancel();
        wizardCancel = new CancellationTokenSource();
        MeasurementBoxes.Clear();
        var content = new StackPanel { Spacing = 12 };
        // without the slice's shrink factor the record cannot be entered
        if (item.Slice is not { } slice)
        {
            content.Children.Add(Warning(Tr("These calibration pieces have no slice record, so the shrinkage they were sliced with is not known; generate the pieces again.")));
            var discard = Plain("Discard", "DimCalWizardDiscard");
            discard.Click += async (_, _) =>
            {
                if (!await host.Confirm(Tr("Dimension calibration"), Tr("Discard this calibration piece and its file?"))) return;
                await RunAsync(() => DiscardPendingAsync(item));
                CloseWizard();
            };
            ShowWizard(3, Tr("Enter the measurements of the calibration piece"), content, discard);
            return;
        }
        // without the compensation each head's piece was sliced with, the values cannot be added back
        if (slice.Compensations is null)
        {
            content.Children.Add(Warning(NoCompensationText));
            var discard = Plain("Discard", "DimCalWizardDiscard");
            discard.Click += async (_, _) =>
            {
                if (!await host.Confirm(Tr("Dimension calibration"), Tr("Discard this calibration piece and its file?"))) return;
                await RunAsync(() => DiscardPendingAsync(item));
                CloseWizard();
            };
            ShowWizard(3, Tr("Enter the measurements of the calibration piece"), content, discard);
            return;
        }
        content.Children.Add(Note(Tr("Measure with calipers at least 3 mm above the bed, except the bottom width, which is the widest part of the first layer.")));
        content.Children.Add(Note(string.Format(CultureInfo.CurrentCulture, Tr("Sliced with XY shrinkage {0}%"), DimCalNumbers.Parameter(100 * slice.K, 2))));
        var diagram = new Diagram();
        foreach (var head in item.Heads)
        {
            var group = new StackPanel { Spacing = 6 };
            group.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), head.Head) + " · "
                + string.Format(CultureInfo.CurrentCulture, Tr("Filament {0}"), head.Slot) + " " + head.Preset.Name + " · "
                + string.Format(CultureInfo.CurrentCulture, Tr("nozzle {0} mm"), head.NozzleDiameter), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (head.Saved) { group.Children.Add(Note(Tr("Saved already."))); content.Children.Add(Card(group)); continue; }
            if (slice.CompensationOf(head.Head) is { } used)
                group.Children.Add(new TextBlock { Name = "DimCalCompensation_" + head.Head, FontSize = ShellStyles.SmallFontSize, TextWrapping = TextWrapping.Wrap,
                    Text = CompensationInForceText(used) });
            foreach (var feature in head.Features)
            {
                var box = new TextBox { Name = "DimCalMeasure_" + head.Head + "_" + feature.Feature, Width = 120, Watermark = "mm" };
                MeasurementBoxes[(head.Head, feature.Feature)] = box;
                var f = feature.Feature;
                box.GotFocus += (_, _) => diagram.Highlight(f);
                box.TextChanged += (_, _) => Validate();
                group.Children.Add(Row(new TextBlock { Text = FeatureText(feature), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }, box));
            }
            content.Children.Add(Card(group));
        }
        saveButton = Primary("Save", "DimCalSaveButton");
        saveButton.Click += async (_, _) => await SaveAsync(item);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(content);
        Grid.SetColumn(diagram, 1);
        diagram.Margin = new Thickness(16, 0, 0, 0);
        diagram.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(diagram);
        ShowWizard(3, Tr("Enter the measurements of the calibration piece"), grid, saveButton);
        Validate();

        void Validate()
        {
            var ok = MeasurementBoxes.Count > 0;
            foreach (var (_, box) in MeasurementBoxes)
            {
                var good = Measured(box.Text) is not null;
                box.BorderBrush = good || string.IsNullOrWhiteSpace(box.Text) ? null : Brushes.Red;
                ok &= good;
            }
            if (saveButton is not null) saveButton.IsEnabled = ok && !Running && host.Editor.DimensionCalibrationPatchSupported;
        }
    }

    /// <summary>Why a pending piece cannot be entered although it was sliced.</summary>
    internal static string NoCompensationText => Tr("The slice record of these calibration pieces does not say which size compensation they were sliced with (they were generated by an older version, or the pieces in their tab are no longer the ones generated); slice them again in their tab, or discard them and generate them again.");

    internal static string CompensationInForceText(DimCalCompensation c) => string.Format(CultureInfo.CurrentCulture,
        Tr("Sliced with compensation: outer {0} mm, hole {1} mm, elephant foot {2} mm"),
        DimCalNumbers.Parameter(c.Contour, 3), DimCalNumbers.Parameter(c.Hole, 3), DimCalNumbers.Parameter(c.Foot, 3));

    /// <summary>The session of the heads not saved yet: the record's preset, shrinkage, diameter and process, the slice's k and each head's
    /// compensation in force, the typed values (the foot's side is the 20 mm square).</summary>
    internal DimCalSessionInput? SessionOf(DimCalPendingItem item)
    {
        if (item.Slice is not { } slice) return null;
        var values = new Dictionary<(int, string), double>();
        foreach (var ((head, feature), box) in MeasurementBoxes)
            if (Measured(box.Text) is { } v) values[(head, feature)] = v; else return null;
        var open = item.Heads.Where(h => !h.Saved).ToArray();
        if (open.Any(h => slice.CompensationOf(h.Head) is null)) return null;
        var heads = open.Select(h => new DimCalSessionHead(h.Head, h.Slot, h.Preset, h.FilamentShrink, h.NozzleDiameter, h.Process,
            h.Features.Select(f => new DimCalMeasurement(f.Kind, f.Feature, f.Nominal, values[(h.Head, f.Feature)],
                f.Kind == DimCalFit.Foot ? values[(h.Head, "square20")] : null)).ToArray(), slice.CompensationOf(h.Head))).ToArray();
        return heads.Length == 0 ? null : new(DimCalSessionInput.SchemaName, item.SessionId, host.Clock().UtcDateTime.ToString("O", CultureInfo.InvariantCulture), slice.K, heads);
    }

    private Task SaveAsync(DimCalPendingItem shown) => RunAsync(async () =>
    {
        if (saveButton is not null) saveButton.IsEnabled = false;
        // The piece tab may have sliced again since the page was shown: the latest record decides k, after its write in this process has
        // ended; a record that could not be written refuses the save.
        if (!await host.Pending.SliceWrittenAsync(shown.SessionId))
        {
            Say(Tr("The last slice of the calibration piece could not be recorded; slice it again in its tab."));
            if (saveButton is not null) saveButton.IsEnabled = true;
            return;
        }
        var latest = await Task.Run(host.Pending.Load);
        if (!latest.IsSuccess || latest.Value!.Pending.FirstOrDefault(p => p.SessionId == shown.SessionId) is not { } item)
        {
            Say(latest.IsSuccess ? Tr("This calibration piece is no longer in the list.") : FailureText(new(latest.ErrorCode, latest.Message)));
            if (saveButton is not null) saveButton.IsEnabled = !latest.IsSuccess;   // a read that failed may be tried again
            return;
        }
        if (item.Slice is null)
        {
            Say(Tr("These calibration pieces have no slice record, so the shrinkage they were sliced with is not known; generate the pieces again."));
            if (saveButton is not null) saveButton.IsEnabled = true;   // a slice in the piece tab records it; save again then
            return;
        }
        if (item.Slice.Compensations is null)
        {
            Say(NoCompensationText);
            if (saveButton is not null) saveButton.IsEnabled = true;   // a slice in the piece tab records them; save again then
            return;
        }
        // Any later slice (another k or other compensations) shows the page again.
        if (item.Slice.K != shown.Slice?.K || item.Slice.SlicedAt != shown.Slice?.SlicedAt)
        {
            Say(string.Format(CultureInfo.CurrentCulture, Tr("The piece was sliced again meanwhile (XY shrinkage {0}%); check the values and save again."), DimCalNumbers.Parameter(100 * item.Slice.K, 2)));
            // Shown again once this save has ended (the page refuses a new step while it runs).
            var running = operation;
            Dispatcher.UIThread.Post(async () =>
            {
                if (running is not null) await running.ContinueWith(_ => { }, TaskScheduler.Default);
                if (!disposed && wizardHost.IsVisible) StartMeasurementKeepingValues(item);
            });
            return;
        }
        if (SessionOf(item) is not { } input) { if (saveButton is not null) saveButton.IsEnabled = true; return; }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var busy = host.BeginBusy(Tr("Saving the measurements…"), cancel.Cancel);
        var existing = host.Editor.DimensionCalibrationCatalog.Presets.Keys.ToArray();
        // A system preset is saved as a user preset under a name the user confirms; asked on the UI thread.
        Task<string?> AskName(string system, CancellationToken ct) => Dispatcher.UIThread.InvokeAsync(() =>
            host.AskPresetName(Tr("Save as a user filament preset"), host.Editor.CalibratedPresetName(system, Tr("calibrated")), existing));
        var saved = await host.Editor.SaveDimensionCalibrationAsync(input, AskName, cancel.Token);
        if (!saved.IsSuccess)
        {
            host.EndBusy(busy);
            if (saved.ErrorCode != ErrorCode.Cancelled)
                Say(saved.ErrorCode == ErrorCode.InvalidArgument ? Tr("Not saved.") + " " + (saved.Message ?? "") : FailureText(new(saved.ErrorCode, saved.Message)));
            if (saveButton is not null) saveButton.IsEnabled = true;
            return;
        }
        var groups = saved.Value!;
        // Saved and already-saved heads are marked; when every head is, the record goes.
        var done = groups.Where(g => g.Status is DimCalSaveStatus.Saved or DimCalSaveStatus.AlreadySaved).SelectMany(g => g.Heads).ToArray();
        KernelResult<DimCalPendingFile> marked = new(ErrorCode.Success, null);
        if (done.Length > 0)
            marked = item.Heads.All(h => h.Saved || done.Contains(h.Head))
                ? await host.Pending.RemoveAsync(item.SessionId, CancellationToken.None)
                : await host.Pending.MarkSavedAsync(item.SessionId, done, CancellationToken.None);
        // Every open project takes the new shrinkage of a written user preset.
        var refreshed = new List<DimCalRefreshOutcome>();
        foreach (var group in groups.Where(g => g is { Status: DimCalSaveStatus.Saved, System: false, NewShrink: not null }))
            refreshed.AddRange(await RefreshProjectsAsync(group.Preset, group.OldShrink, group.NewShrink!));
        host.EndBusy(busy);
        if (disposed) return;
        ShowResults(groups, input);
        var notes = new List<string>();
        if (!marked.IsSuccess) notes.Add(string.Format(CultureInfo.CurrentCulture, Tr("The measurements were saved, but the piece list could not be updated: {0}"), FailureText(new(marked.ErrorCode, marked.Message))));
        if (RefreshText(refreshed) is { } text) notes.Add(text);
        Say(string.Join("\n", notes));
    });

    // The result: per preset the shrinkage, each diameter's compensations and largest residual, every point's residual (red
    // beyond 0.1 mm); the presets saved from system presets and how to use them.
    private void ShowResults(IReadOnlyList<DimCalSaveGroup> groups, DimCalSessionInput input)
    {
        var content = new StackPanel { Spacing = 10 };
        var catalog = host.Editor.DimensionCalibrationCatalog;
        var marked = false;
        var savedAs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var panel = new StackPanel { Spacing = 4 };
            var heads = string.Join(", ", group.Heads.Select(h => string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), h)));
            panel.Children.Add(new TextBlock { Text = heads + " · " + (group.SavedAs ?? group.Preset), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            switch (group.Status)
            {
                case DimCalSaveStatus.AlreadySaved: panel.Children.Add(Note(Tr("The measurements of these heads were saved already."))); break;
                case DimCalSaveStatus.Skipped: panel.Children.Add(Warning(Tr("Not saved: no preset name was given."))); break;
                case DimCalSaveStatus.Failed: panel.Children.Add(Warning(Tr("Not saved.") + " " + FailureText(new(group.Error, group.Message)))); break;
            }
            if (group.Status == DimCalSaveStatus.Saved && group.SavedAs is { } name && catalog.Find(name)?.Record is { Result: { } result } record)
            {
                if (group.System) savedAs[group.Preset] = name;
                panel.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, Tr("XY shrinkage {0}%"), DimCalNumbers.Parameter(100 * result.S, 2))
                    + "   " + string.Format(CultureInfo.CurrentCulture, Tr("largest residual {0} mm"), DimCalNumbers.Parameter(result.ResidualMax, 3)), TextWrapping = TextWrapping.Wrap });
                foreach (var head in input.Heads.Where(h => group.Heads.Contains(h.Head)))
                {
                    var diameter = DimCalNumbers.Normalize(head.NozzleDiameter);
                    if (result.Nozzle(diameter) is not { } n) continue;
                    panel.Children.Add(Note(string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), head.Head) + " · "
                        + string.Format(CultureInfo.CurrentCulture, Tr("nozzle {0} mm"), diameter) + ": " + CompensationText(result.S, n) + "   " + Tr(n.Valid ? "valid" : "out of range")));
                    foreach (var p in record.Nozzles.First(x => x.Diameter == diameter).Points.Where(x => x.SessionId == input.SessionId && x.Head == head.Head))
                    {
                        var residual = DimCalFit.Residual(p, result.S, n);
                        var over = Math.Abs(residual) > DimCalFit.ResidualMark;
                        marked |= over;
                        panel.Children.Add(new TextBlock { Name = "DimCalResidual_" + head.Head + "_" + p.Feature, Foreground = over ? Brushes.Red : ShellStyles.Ink,
                            Text = FeatureText(new(p.Kind, p.Feature, p.Nominal)) + ": " + string.Format(CultureInfo.CurrentCulture, Tr("residual {0} mm"), DimCalNumbers.Parameter(residual, 3)) });
                    }
                }
            }
            content.Children.Add(Card(panel));
        }
        if (marked) content.Children.Add(Warning(Tr("Values in red are more than 0.1 mm off the fit; measure them again.")));
        SavedAs = savedAs;
        if (savedAs.Count > 0)
        {
            content.Children.Add(Note(Tr("A new preset applies only when it is selected in a filament slot.")));
            var use = Plain("Use the new preset in this project", "DimCalUseNewPreset");
            use.Click += async (_, _) => await RunAsync(() => UseNewPresetsAsync(savedAs));
            content.Children.Add(use);
        }
        var back = Primary("Back to the overview", "DimCalWizardDone");
        back.Click += (_, _) => CloseWizard();
        ShowWizard(3, Tr("Measurements saved"), content, back);
    }

    /// <summary>"Use the new preset in this project": the slots selecting the system preset take the new user preset, as choosing it in
    /// the slot would (a model scene re-selects its presets; a project takes the slot's preset when the engine takes user filament
    /// presets).</summary>
    private async Task UseNewPresetsAsync(IReadOnlyDictionary<string, string> savedAs)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var busy = host.BeginBusy(Tr("Updating the project…"), cancel.Cancel);
        var editor = host.Editor;
        var snapshot = editor.Document.Snapshot();
        KernelResult result = new(ErrorCode.Success);
        var changed = false;
        if (snapshot.ProjectAuthority is not null)
        {
            if (!editor.ProjectUserFilamentSupported) result = new(ErrorCode.Unsupported, Tr("The slicing engine cannot select user filament presets in a project."));
            else
            {
                var config = DimCalConfig.Configuration(editor.ActivePlateConfigurationJson());
                var (slots, _) = DimCalConfig.Counts(config);
                for (var f = 1; f <= slots && result.IsSuccess; f++)
                    if (DimCalConfig.PresetName(config, f) is { } name && savedAs.TryGetValue(name, out var user))
                    {
                        result = await editor.SetProjectFilamentPresetAsync(f - 1, user, keepEdits: true, cancel.Token);
                        changed |= result.IsSuccess;
                    }
            }
        }
        else if (snapshot.Presets?.Request is { } request)
        {
            result = await editor.SelectPresetsAsync(request with { Filaments = request.Filaments.Select(f => savedAs.TryGetValue(f, out var user) ? user : f).ToArray(),
                FilamentSlotOrigins = null }, cancel.Token);
            changed = result.IsSuccess;
        }
        // The selection changed outside the window's own flows: it shows the scene again (its slot boxes kept the old presets), also when a
        // later slot of a project failed after an earlier one changed.
        if (changed) editor.RaiseDimensionCalibrationChanged();
        Finish(busy, result);
    }

    /// <summary>The general piece seen from above with the quantity being typed highlighted ("measure here").</summary>
    internal sealed class Diagram : Canvas
    {
        private const double Scale = 3;
        private readonly Dictionary<string, Shape> marks = new(StringComparer.Ordinal);

        public Diagram()
        {
            Name = "DimCalDiagram";
            Width = 80 * Scale + 8; Height = 50 * Scale + 8;
            var fill = new SolidColorBrush(Color.Parse("#D9DEE3"));
            void Rect(double x0, double y0, double x1, double y1, string? feature = null)
            {
                var r = new Rectangle { Width = (x1 - x0) * Scale, Height = (y1 - y0) * Scale, Fill = fill, Stroke = ShellStyles.MutedInk, StrokeThickness = 1 };
                SetLeft(r, 4 + x0 * Scale); SetTop(r, 4 + (50 - y1) * Scale);
                Children.Add(r);
                if (feature is not null) marks[feature] = r;
            }
            void Hole(double cx, double cy, double d, string feature)
            {
                var e = new Ellipse { Width = d * Scale, Height = d * Scale, Fill = ShellStyles.Surface, Stroke = ShellStyles.MutedInk, StrokeThickness = 1 };
                SetLeft(e, 4 + (cx - d / 2) * Scale); SetTop(e, 4 + (50 - cy - d / 2) * Scale);
                Children.Add(e);
                marks[feature] = e;
            }
            Rect(0, 0, 80, 6, "armX"); Rect(0, 0, 6, 50, "armY");
            Rect(14, 14, 34, 34, "square20"); Rect(42, 14, 52, 24, "square10"); Rect(42, 28, 78, 46);
            Hole(51, 37, 10, "hole10"); Hole(69, 37, 6, "hole6");
            marks["foot20"] = marks["square20"];
        }

        public void Highlight(string feature)
        {
            foreach (var (_, shape) in marks) { shape.Stroke = ShellStyles.MutedInk; shape.StrokeThickness = 1; }
            if (marks.TryGetValue(feature, out var mark)) { mark.Stroke = ShellStyles.Accent; mark.StrokeThickness = 3; }
        }
    }
}
