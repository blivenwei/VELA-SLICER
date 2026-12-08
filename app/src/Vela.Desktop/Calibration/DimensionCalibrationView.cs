using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.DimensionCalibration;
using Vela.Contracts;

namespace Vela.Desktop.Calibration;

/// <summary>What the dimension calibration view needs from its window: the busy card, confirmations, the name prompt and the other
/// project tabs are the window's.</summary>
internal sealed class DimCalViewHost
{
    public required EditorSession Editor { get; init; }
    public required DimCalPendingStore Pending { get; init; }
    public required Func<string, string, Task<bool>> Confirm { get; init; }
    public required Func<string, Action, object> BeginBusy { get; init; }
    public required Action<object> EndBusy { get; init; }
    public required Action<object, string> FailBusy { get; init; }
    /// <summary>All project tabs are in use (no piece is generated then).</summary>
    public required Func<bool> ProjectTabsFull { get; init; }
    public required Func<Task<KernelResult<(EditorSession Editor, Func<bool, Task<KernelResult>> Finish)>>> CreatePieceSession { get; init; }
    /// <summary>Every open project session (refreshed after a preset write).</summary>
    public required Func<IReadOnlyList<EditorSession>> OpenEditors { get; init; }
    public required Func<string, string, IReadOnlyCollection<string>, Task<string?>> AskPresetName { get; init; }
    public required Func<string, Task<KernelResult>> OpenProjectTab { get; init; }
    public required Func<DateTimeOffset> Clock { get; init; }
}

/// <summary>
/// The dimension calibration view: the heads of the current project, the calibrated filament presets, the pieces waiting for
/// measurements, and the wizard (in place of the overview). Every refresh reads the session and the files again; long work runs off the
/// UI thread with the window's busy card and can be cancelled.
/// </summary>
internal sealed partial class DimensionCalibrationView : Grid, IDisposable
{
    private readonly DimCalViewHost host;
    private readonly StackPanel overview = new() { Name = "DimCalOverview", Spacing = 16, Margin = new Thickness(24, 16, 24, 24) };
    private readonly ScrollViewer overviewScroll;
    private readonly ContentControl wizardHost = new() { Name = "DimCalWizard", IsVisible = false };
    private bool disposed, refreshQueued;
    private readonly CancellationTokenSource lifetime = new();
    private int pendingRead;
    private KernelResult<DimCalPendingFile>? pendingFile;
    private Task? operation;

    internal Task? Operation => operation;
    internal bool WizardShown => wizardHost.IsVisible;
    internal Task? PendingLoad { get; private set; }
    internal Task? CatalogLoad { get; private set; }

    public DimensionCalibrationView(DimCalViewHost host)
    {
        this.host = host;
        Name = "DimensionCalibrationView";
        overviewScroll = new ScrollViewer { Content = overview, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Children.Add(overviewScroll);
        Children.Add(wizardHost);
        host.Editor.DimensionCalibrationChanged += OnCalibrationChanged;
        Refresh();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        host.Editor.DimensionCalibrationChanged -= OnCalibrationChanged;
        wizardCancel?.Cancel();
        lifetime.Cancel();
    }

    // Raised on a pool thread or the caller's: the view refreshes on the UI thread.
    private void OnCalibrationChanged() => Dispatcher.UIThread.Post(QueueRefresh);

    private void QueueRefresh()
    {
        if (disposed || refreshQueued) return;
        refreshQueued = true;
        Dispatcher.UIThread.Post(() => { refreshQueued = false; if (!disposed) BuildOverview(); }, DispatcherPriority.Background);
    }

    internal void Refresh()
    {
        if (disposed) return;
        var read = ++pendingRead;
        PendingLoad = Task.Run(host.Pending.Load).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            if (disposed || read != pendingRead) return;
            pendingFile = t.IsCompletedSuccessfully ? t.Result : new(ErrorCode.IoError, null, t.Exception?.GetBaseException().Message);
            BuildOverview();
        }), TaskScheduler.Default);
        CatalogLoad = Task.Run(host.Editor.RefreshDimensionCalibrationCatalogAsync);
        BuildOverview();
    }

    private bool Running => operation is { IsCompleted: false };

    private async Task RunAsync(Func<Task> work)
    {
        if (Running) return;
        var task = work();
        operation = task;
        BuildOverview();
        try { await task; }
        finally { if (!disposed) Refresh(); }
    }

    // ---- overview ----

    private void BuildOverview()
    {
        if (disposed) return;
        overview.Children.Clear();
        var start = Primary("Start calibration…", "DimCalStartButton");
        start.Click += (_, _) => StartWizard();
        start.IsEnabled = !Running;
        var title = new TextBlock { Text = Tr("Dimension calibration"), FontSize = 20, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var head = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(start, Dock.Right);
        head.Children.Add(start); head.Children.Add(title);
        overview.Children.Add(head);
        overview.Children.Add(Note(Tr("Calibration results belong to the filament preset: choosing a calibrated preset in a slot uses its calibration.")));
        overview.Children.Add(Note(Tr("Calibrated sizes are accurate to about ±0.05 mm; local errors such as rounded corners or seams are not compensated.")));
        if (!host.Editor.DimensionCalibrationPatchSupported)
            overview.Children.Add(Warning(Tr("The current slicing engine cannot save dimension calibration.")));
        var rows = host.Editor.DimensionCalibrationHeadRows();
        overview.Children.Add(HeadsSection(rows));
        overview.Children.Add(PresetsSection(rows));
        overview.Children.Add(PendingSection());
    }

    private Control HeadsSection(IReadOnlyList<DimCalHeadRow> rows)
    {
        var section = Section("Heads of this project");
        if (rows.Count == 0) { section.Children.Add(Note(Tr("No filament on the active plate."))); return section; }
        var project = host.Editor.Document.Snapshot().ProjectAuthority is not null;
        foreach (var row in rows)
        {
            var panel = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4) };
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            label.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), row.Head), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            if (row.Slot is { } slot)
            {
                if (row.Colour is { } colour) label.Children.Add(Swatch(colour));
                label.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, Tr("Filament {0}"), slot) + " " + row.Preset, VerticalAlignment = VerticalAlignment.Center });
            }
            if (row.Diameter is { } d)
                label.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, Tr("nozzle {0} mm"), d), Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(label);
            var good = row.State is DimCalHeadState.Applied;
            panel.Children.Add(new TextBlock { Name = "DimCalStatus_" + row.Head + "_" + (row.Slot ?? 0), Text = StatusText(row), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
                Foreground = good ? ShellStyles.SuccessText : row.State is DimCalHeadState.NotCalibrated or DimCalHeadState.NotApplied ? ShellStyles.MutedInk : ShellStyles.AccentText });
            if (StatusNote(row) is { } note) panel.Children.Add(Note(note));
            if (row.Result is { } result && row.State is DimCalHeadState.Applied or DimCalHeadState.NotApplied)
                panel.Children.Add(Note(ValuesText(row.ProjectShrink, result.S, result.Nozzle) + "   "
                    + string.Format(CultureInfo.CurrentCulture, Tr("Last measured: {0}"), LastMeasured(row.PresetState?.Record))));
            if (row.ShrinkEdited)
            {
                var edited = Warning(project ? Tr("The shrinkage in this project was not updated with the preset.") : Tr("The shrinkage was changed in this project."));
                if (project && row.Slot is { } projectSlot && host.Editor.ProjectUserFilamentSupported)
                {
                    var refresh = Plain("Take the preset's values", "DimCalRefreshSlot_" + projectSlot);
                    refresh.IsEnabled = !Running;
                    refresh.Click += async (_, _) => await RunAsync(async () =>
                    {
                        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        var busy = host.BeginBusy(Tr("Updating the project…"), cancel.Cancel);
                        Finish(busy, await host.Editor.RefreshProjectFilamentPresetAsync(projectSlot - 1, cancel.Token));
                    });
                    panel.Children.Add(Row(edited, refresh));
                }
                else panel.Children.Add(edited);
            }
            section.Children.Add(Card(panel));
        }
        section.Children.Add(Note(Tr("This shows what the presets hold; whether a slice applied the calibration is reported with the slice.")));
        return section;
    }

    private Control PresetsSection(IReadOnlyList<DimCalHeadRow> rows)
    {
        var section = Section("Calibrated filament presets");
        var inUse = rows.Select(r => r.Preset).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var presets = host.Editor.DimensionCalibrationCatalog.Presets.Values.Where(p => p.HasData)
            .OrderByDescending(p => inUse.Contains(p.Name)).ThenBy(p => p.Name, StringComparer.CurrentCulture).ToArray();
        if (presets.Length == 0) { section.Children.Add(Note(Tr("None."))); return section; }
        foreach (var preset in presets)
        {
            var name = preset.Name;
            if (preset.Problem is not null)
            {
                var clear = Plain("Clear this data", "DimCalClearUnreadable_" + Id(name));
                clear.IsEnabled = !Running && host.Editor.DimensionCalibrationPatchSupported;
                clear.Click += async (_, _) =>
                {
                    if (!await host.Confirm(Tr("Dimension calibration"), Tr("Delete the dimension calibration data of this preset that cannot be read?"))) return;
                    await RunAsync(() => RewriteAsync(Tr("Clearing the calibration…"), ct => host.Editor.ClearUnreadableDimensionCalibrationAsync(name, ct), name, refresh: false));
                };
                section.Children.Add(Card(Row(new StackPanel { Spacing = 2, Children =
                {
                    new TextBlock { Text = name, FontWeight = FontWeight.SemiBold },
                    Warning(Tr("The dimension calibration data in this preset cannot be read")),
                } }, clear)));
                continue;
            }
            var record = preset.Record!;
            var tick = new CheckBox { Name = "DimCalApply_" + Id(name), IsChecked = preset.Apply, Content = Tr("Apply"),
                IsEnabled = !Running && host.Editor.DimensionCalibrationPatchSupported };
            ToolTip.SetTip(tick, Tr("Only the outer, hole and elephant foot compensations; the shrinkage always applies."));
            tick.IsCheckedChanged += async (_, _) =>
            {
                var wanted = tick.IsChecked == true;
                if (wanted == preset.Apply || Running) return;
                await RunAsync(async () =>
                {
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    var busy = host.BeginBusy(Tr("Saving the preset…"), cancel.Cancel);
                    var result = await host.Editor.SetDimensionCalibrationApplyAsync(name, wanted, cancel.Token);
                    if (result.ErrorCode == ErrorCode.Busy) host.FailBusy(busy, Tr("The preset was just changed elsewhere; click again."));
                    else Finish(busy, result);
                });
            };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            header.Children.Add(tick);
            header.Children.Add(new TextBlock { Text = name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            header.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, Tr("XY shrinkage {0}%"), record.Result is { } r ? DimCalNumbers.Parameter(100 * r.S, 2) : record.Shrink)
                + "   " + LastMeasured(record), Foreground = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center });
            if (inUse.Contains(name))
                header.Children.Add(new Border { Background = ShellStyles.AccentSoft, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1),
                    Child = new TextBlock { Text = Tr("In use in this project"), Foreground = ShellStyles.AccentText, FontSize = ShellStyles.SmallFontSize } });
            var body = new StackPanel { Spacing = 6 };
            foreach (var nozzle in record.Nozzles)
            {
                var diameter = nozzle.Diameter;
                var result = record.Result?.Nozzle(diameter);
                var lines = new StackPanel { Spacing = 0 };
                lines.Children.Add(new TextBlock { Text = string.Format(CultureInfo.CurrentCulture, Tr("nozzle {0} mm"), diameter), FontWeight = FontWeight.SemiBold });
                lines.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SmallFontSize,
                    Foreground = result is { Valid: true } ? ShellStyles.Ink : ShellStyles.AccentText,
                    Text = result is null || record.Result is null ? Tr("No result")
                        : CompensationText(record.Result.S, result) + "   " + string.Format(CultureInfo.CurrentCulture, Tr("{0} points"), nozzle.Points.Length)
                          + "   " + Tr(result.Valid ? "valid" : "out of range") });
                if (nozzle.Process is { } p)
                    lines.Children.Add(Note(string.Format(CultureInfo.CurrentCulture, Tr("Calibrated with: {0}, layer height {1} mm, outer wall line width {2} mm, {3} walls, flow ratio {4}"),
                        p.Name, p.LayerHeight, p.OuterWallLineWidth, p.WallLoops, p.FilamentFlowRatio)));
                var delete = Plain("Delete this diameter's records", "DimCalDeleteNozzle_" + Id(name) + "_" + diameter);
                delete.IsEnabled = !Running && host.Editor.DimensionCalibrationPatchSupported;
                delete.Click += async (_, _) =>
                {
                    if (!await host.Confirm(Tr("Dimension calibration"), Tr("Delete the points of this nozzle diameter? The rest are fitted again and the shrinkage follows."))) return;
                    await RunAsync(() => RewriteAsync(Tr("Deleting calibration records…"), ct => host.Editor.DeleteDimensionCalibrationNozzleAsync(name, diameter, ct), name));
                };
                body.Children.Add(Row(lines, delete));
            }
            if (record.Result is { } fit)
                body.Children.Add(Note(string.Format(CultureInfo.CurrentCulture, Tr("largest residual {0} mm"), DimCalNumbers.Parameter(fit.ResidualMax, 3))));
            var clearAll = Plain("Clear all calibration of this preset", "DimCalClear_" + Id(name));
            clearAll.IsEnabled = !Running && host.Editor.DimensionCalibrationPatchSupported;
            clearAll.Click += async (_, _) =>
            {
                if (!await host.Confirm(Tr("Dimension calibration"), Tr("The shrinkage goes back to 100% and every measured point is deleted."))) return;
                await RunAsync(() => RewriteAsync(Tr("Clearing the calibration…"), ct => host.Editor.ClearDimensionCalibrationAsync(name, ct), name));
            };
            body.Children.Add(clearAll);
            section.Children.Add(new Expander { Header = header, Content = body, HorizontalAlignment = HorizontalAlignment.Stretch, Name = "DimCalPreset_" + Id(name) });
        }
        return section;
    }

    /// <summary>A delete or clear: the preset is rewritten, then every open project takes its new shrinkage.</summary>
    private async Task RewriteAsync(string title, Func<CancellationToken, Task<KernelResult<(string? Old, string New)>>> rewrite, string preset, bool refresh = true)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var busy = host.BeginBusy(title, cancel.Cancel);
        var done = await rewrite(cancel.Token);
        if (!done.IsSuccess) { Finish(busy, new(done.ErrorCode, done.Message)); return; }
        // Clearing unreadable data keeps the shrinkage: nothing for the projects to take.
        var outcomes = refresh ? await RefreshProjectsAsync(preset, done.Value.Old, done.Value.New) : [];
        host.EndBusy(busy);
        if (!disposed && RefreshText(outcomes) is { } text) Problem(new(ErrorCode.Success, text), text);
    }

    internal async Task<IReadOnlyList<DimCalRefreshOutcome>> RefreshProjectsAsync(string preset, string? old, string current)
    {
        var outcomes = new List<DimCalRefreshOutcome>();
        foreach (var editor in host.OpenEditors())
            try { outcomes.Add(await editor.ApplyCalibratedPresetAsync(preset, old, current)); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Vela.Application.Diagnostics.AppLog.Warning("dimcal", "project not refreshed: " + ex.GetType().Name + ": " + ex.Message);
                outcomes.Add(DimCalRefreshOutcome.Failed);
            }
        return outcomes;
    }

    internal static string? RefreshText(IReadOnlyList<DimCalRefreshOutcome> outcomes)
    {
        var lines = new List<string>();
        if (outcomes.Contains(DimCalRefreshOutcome.EditedKept)) lines.Add(Tr("A project changed the shrinkage of this preset itself; its value was kept."));
        if (outcomes.Contains(DimCalRefreshOutcome.ProjectNotRefreshed)) lines.Add(Tr("An open project could not take the new shrinkage: the slicing engine cannot select user filament presets in a project."));
        if (outcomes.Contains(DimCalRefreshOutcome.Failed)) lines.Add(Tr("An open project could not take the new shrinkage; select the preset in its slot again."));
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private Control PendingSection()
    {
        var section = Section("Calibration pieces waiting for measurements");
        if (pendingFile is null) { section.Children.Add(Note(Tr("Reading…"))); return section; }
        if (!pendingFile.IsSuccess)
        {
            var rebuild = Plain("Rebuild", "DimCalPendingRebuildButton");
            rebuild.IsEnabled = !Running;
            rebuild.Click += async (_, _) =>
            {
                if (!await host.Confirm(Tr("Dimension calibration"), Tr("The damaged file is renamed and kept; the list of calibration pieces starts empty."))) return;
                await RunAsync(async () =>
                {
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    var busy = host.BeginBusy(Tr("Rebuilding the list of calibration pieces…"), cancel.Cancel);
                    Finish(busy, await host.Pending.SetAsideDamagedAsync(cancel.Token));
                });
            };
            section.Children.Add(Row(Warning(Tr("The list of calibration pieces cannot be read")), rebuild));
            return section;
        }
        var items = pendingFile.Value!.Pending;
        if (items.Length == 0) { section.Children.Add(Note(Tr("None."))); return section; }
        foreach (var item in items.OrderByDescending(i => i.CreatedAt, StringComparer.Ordinal))
        {
            var heads = string.Join(", ", item.Heads.Select(h => string.Format(CultureInfo.CurrentCulture, Tr("Head {0}"), h.Head) + " " + h.Preset.Name
                + (h.Saved ? " (" + Tr("saved") + ")" : "")));
            var enter = Primary("Enter measurements", "DimCalEnter_" + item.SessionId);
            var reopen = Plain("Open again", "DimCalReopen_" + item.SessionId);
            var discard = Plain("Discard", "DimCalDiscard_" + item.SessionId);
            enter.IsEnabled = reopen.IsEnabled = discard.IsEnabled = !Running;
            enter.Click += (_, _) => StartMeasurement(item);
            reopen.Click += async (_, _) => await RunAsync(() => OpenPieceAsync(item.PiecePath));
            discard.Click += async (_, _) =>
            {
                if (!await host.Confirm(Tr("Dimension calibration"), Tr("Discard this calibration piece and its file?"))) return;
                await RunAsync(() => DiscardPendingAsync(item));
            };
            var sliced = item.Slice is { } slice
                ? string.Format(CultureInfo.CurrentCulture, Tr("Sliced with XY shrinkage {0}%"), DimCalNumbers.Parameter(100 * slice.K, 2))
                : Tr("Not sliced yet");
            section.Children.Add(Card(new StackPanel { Spacing = 4, Children =
            {
                new TextBlock { Text = heads, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                Note(LocalTime(item.CreatedAt) + "   " + sliced + "   " + Path.GetFileName(item.PiecePath)),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { enter, reopen, discard } },
            } }));
        }
        return section;
    }

    private async Task DiscardPendingAsync(DimCalPendingItem item)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var busy = host.BeginBusy(Tr("Discarding the calibration piece…"), cancel.Cancel);
        var removed = await host.Pending.RemoveAsync(item.SessionId, cancel.Token);
        KernelResult deleted = new(ErrorCode.Success);
        if (removed.IsSuccess)
            deleted = await Task.Run(() =>
            {
                try { File.Delete(item.PiecePath); return new KernelResult(ErrorCode.Success); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Vela.Application.Diagnostics.AppLog.Warning("dimcal", "piece not deleted: " + ex.Message);
                    return new KernelResult(ErrorCode.IoError, string.Format(CultureInfo.CurrentCulture, Tr("The piece was taken off the list, but its file could not be deleted: {0}"), item.PiecePath));
                }
            });
        Finish(busy, removed.IsSuccess ? deleted : new(removed.ErrorCode, removed.Message));
    }

    // ---- shared pieces ----

    private void Finish(object busy, KernelResult result)
    {
        if (result.IsSuccess || result.ErrorCode == ErrorCode.Cancelled) host.EndBusy(busy);
        else host.FailBusy(busy, FailureText(result));
    }

    private void Problem(KernelResult result, string? text = null)
    {
        var busy = host.BeginBusy(Tr("Dimension calibration"), () => { });
        host.FailBusy(busy, text ?? FailureText(result));
    }

    internal static string FailureText(KernelResult result) => result.ErrorCode switch
    {
        ErrorCode.Busy => Tr("Another program is writing the calibration data; try again in a moment."),
        ErrorCode.Unsupported => Tr("The current slicing engine cannot save dimension calibration."),
        _ => string.Format(CultureInfo.CurrentCulture, Tr("Failed ({0}): {1}"), (int)result.ErrorCode, result.Message ?? result.ErrorCode.ToString()),
    };

    internal static string Tr(string text) => LocalText.Get(text);

    private static string Id(string name) => DimCalNumbers.Sha256Hex(name)[..8];

    internal static string StatusText(DimCalHeadRow row) => Tr(row.State switch
    {
        DimCalHeadState.Applied => "Calibrated, applied",
        DimCalHeadState.NotApplied => "Calibrated, not applied",
        DimCalHeadState.DiameterMissing => "This nozzle diameter is not calibrated yet",
        DimCalHeadState.Unreadable => "The calibration data cannot be read",
        DimCalHeadState.MappedWhenSlicing => "The filament of this head is decided when slicing",
        _ => "Not calibrated",
    });

    internal static string? StatusNote(DimCalHeadRow row) => row.State switch
    {
        DimCalHeadState.NotApplied => Tr("The outer, hole and elephant foot compensations are not applied; the shrinkage in the preset still is."),
        DimCalHeadState.NotCalibrated when !row.User => Tr("A system preset cannot hold the calibration directly; after calibrating, a user preset is saved from it."),
        DimCalHeadState.MappedWhenSlicing => Tr("Map the filaments manually, each to the head that prints it, to calibrate."),
        _ => null,
    };

    internal static string CompensationText(double s, DimCalNozzleResult n)
    {
        var (contour, hole, foot) = DimCalFit.Compensations(s, n);
        return string.Format(CultureInfo.CurrentCulture, Tr("outer compensation {0} mm, hole compensation {1} mm, elephant foot compensation {2} mm"),
            DimCalNumbers.Parameter(contour, 3), DimCalNumbers.Parameter(hole, 3), DimCalNumbers.Parameter(foot, 3));
    }

    internal static string ValuesText(string? projectShrink, double s, DimCalNozzleResult n) =>
        string.Format(CultureInfo.CurrentCulture, Tr("XY shrinkage {0}%"), DimCalNumbers.Percent(projectShrink) is { } p ? DimCalNumbers.Parameter(p, 2) : DimCalNumbers.Parameter(100 * s, 2))
        + ", " + CompensationText(s, n) + ", " + string.Format(CultureInfo.CurrentCulture, Tr("{0} points"), n.Points);

    private static string LastMeasured(DimCalPresetRecord? record) => record?.LastRecordedAt is { Length: > 0 } last ? LocalTime(last) : "—";

    internal static string LocalTime(string iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : iso;

    internal static Control Swatch(string colour)
    {
        IBrush brush = Color.TryParse(colour.Length == 9 ? "#" + colour[7..] + colour[1..7] : colour, out var c) ? new SolidColorBrush(c) : Brushes.Transparent;
        return new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(3), Background = brush, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
    }

    internal static StackPanel Section(string title, params Control[] children)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = Tr(title), FontSize = 17, FontWeight = FontWeight.SemiBold });
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    internal static Border Card(Control child) => new()
    {
        Child = child, Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(6), BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), Background = ShellStyles.Surface,
    };

    internal static TextBlock Note(string text) => new() { Text = text, Foreground = ShellStyles.MutedInk, FontSize = ShellStyles.SmallFontSize, TextWrapping = TextWrapping.Wrap };
    internal static TextBlock Warning(string text) => new() { Text = text, Foreground = ShellStyles.AccentText, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    internal static Control Row(Control left, Control right)
    {
        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(right, Dock.Right);
        right.Margin = new Thickness(8, 0, 0, 0);
        dock.Children.Add(right); dock.Children.Add(left);
        return dock;
    }

    internal static Button Primary(string text, string name) => new()
    {
        Name = name, Content = Tr(text), Background = ShellStyles.PrimaryButton, Foreground = Brushes.White, Padding = new Thickness(14, 6), CornerRadius = new CornerRadius(6),
    };

    internal static Button Plain(string text, string name) => new() { Name = name, Content = Tr(text), Padding = new Thickness(12, 6), CornerRadius = new CornerRadius(6) };
}
