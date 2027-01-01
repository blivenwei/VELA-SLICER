using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Device.Control;
using Vela.Application.FilamentSync;
namespace Vela.Desktop;

/// <summary>The sync window's second use (D-DEV-007): other heads for the print running now, at once or from a layer on. The cards are the
/// file's filaments with the heads they print with; a card taken off its place goes back to that head.</summary>
/// <param name="Filaments">Per card the filament of the file (its index and material).</param>
/// <param name="Problem">Why a card cannot go to a head (null: it can).</param>
/// <param name="Add">Plans a change; the text of why not, or null.</param>
/// <param name="Remove">Takes the change planned for a layer back (0: the one asked for at once).</param>
/// <param name="Retry">Tries a failed change again.</param>
/// <param name="Resume">Lets a paused print go on.</param>
/// <param name="LayerBottom">Height in mm at which a layer begins; null: not known.</param>
internal sealed record HeadChangeUse(IReadOnlyList<HeadAssignment> Filaments, HeadChangeView View, Func<int, int, string?> Problem, Func<HeadChangeTask, string?> Add,
    Action<int> Remove, Action Retry, Func<Task<string?>> Resume, Func<int, double>? LayerBottom);

/// <summary>What the printer reports: the head of every card, the nozzles, the layer, whether it is paused, and the planned changes.</summary>
internal sealed record HeadChangeView(bool Over, bool Paused, int? Layer, int? Layers, IReadOnlyList<int> Heads, IReadOnlyList<FilamentSyncEntry> Nozzles, HeadChangeState? State, string? Problem)
{
    /// <summary>The printer pauses at a layer by itself; without that only the open app can.</summary>
    public bool PausesByItself { get; init; } = true;
    /// <summary>The changes this print has behind it, from the bottom up.</summary>
    public IReadOnlyList<HeadChangeMade> Made { get; init; } = [];
}

internal sealed partial class FilamentSyncDialog
{
    /// <summary>The heads the cards print with where the edited change starts: now, or after the changes planned before its layer.</summary>
    private int[] baseline = [];
    private HeadChangeView view = new(false, false, null, null, [], [], null, null);
    private string? headError;
    private readonly TextBlock stateText = new() { Name = "HeadChangeState", FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel taskRows = new() { Name = "HeadChangeTasks", Spacing = 6 };
    private readonly TextBlock taskNote = new() { Name = "HeadChangeNote", FontSize = ShellStyles.SmallFontSize, Foreground = HintInk, TextWrapping = TextWrapping.Wrap };
    private Border? stateBar;
    private string taskKey = "";
    private bool showingLayer;
    public RadioButton AtOnce { get; } = new() { Name = "HeadChangeAtOnce", GroupName = "HeadChangeWhen", IsChecked = true, MinHeight = 0 };
    public RadioButton FromLayer { get; } = new() { Name = "HeadChangeFromLayer", GroupName = "HeadChangeWhen", MinHeight = 0 };
    public NumericUpDown LayerBox { get; } = new() { Name = "HeadChangeLayer", Minimum = 1, Maximum = 1, Value = 1, Increment = 1, FormatString = "0", Width = 120, MinHeight = 30 };
    public Button ResumeButton { get; } = new() { Name = "HeadChangeResume", Padding = new Thickness(14, 5), IsVisible = false };
    public Button RetryButton { get; } = new() { Name = "HeadChangeRetry", Padding = new Thickness(14, 5), IsVisible = false };
    public bool CanAdd => syncButton.IsEnabled;
    public string HeadChangeText => stateText.Text ?? "";
    /// <summary>The heads chosen per card.</summary>
    public IReadOnlyList<int> ChosenHeads => [.. chosen.Select(c => c.Index)];
    private int EditedLayer => FromLayer.IsChecked == true ? (int)(LayerBox.Value ?? 0) : 0;
    private IReadOnlyList<HeadChangeTask> Tasks => view.State?.Schedule.Tasks ?? [];
    private bool Working => view.State is { Activity: HeadChangeActivity.Pausing or HeadChangeActivity.Changing or HeadChangeActivity.Resuming };

    private void StartHeadChange(HeadChangeUse use)
    {
        view = use.View;
        baseline = HeadsAt(0);
        LayerBox.Maximum = Math.Max(1, view.Layers ?? 1);
        LayerBox.Minimum = Math.Min(LayerBox.Maximum, (view.Layer ?? 0) + 1);
        LayerBox.Value = LayerBox.Minimum;
    }

    /// <summary>The heads per card where <paramref name="layer"/> begins (0: now), by the printer's mapping and the changes planned before.</summary>
    private int[] HeadsAt(int layer)
    {
        var heads = view.Heads.ToArray();
        foreach (var task in Tasks.Where(t => t.AtOnce || t.Layer < layer)) Apply(heads, task);
        return heads;
    }

    private void Apply(int[] heads, HeadChangeTask task)
    {
        for (int i = 0; i < heads.Length; i++)
            if (task.Heads.FirstOrDefault(h => h.Filament == change!.Filaments[i].Filament) is { } to) heads[i] = to.Head;
    }

    private Border HeadChangeBar()
    {
        ResumeButton.Content = LocalText.Get("Go on printing");
        ResumeButton.Click += async (_, _) => { headError = await change!.Resume(); UpdateHeadChange(); };
        RetryButton.Content = LocalText.Get("Try again");
        RetryButton.Click += (_, _) => { headError = null; change!.Retry(); };
        foreach (var button in new[] { ResumeButton, RetryButton }) { button.Background = ShellStyles.PrimaryButton; button.Foreground = Brushes.White; }
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, MinHeight = 32 };
        line.Children.Add(stateText);
        Grid.SetColumn(RetryButton, 1); line.Children.Add(RetryButton);
        Grid.SetColumn(ResumeButton, 2); line.Children.Add(ResumeButton);
        return stateBar = new Border { Name = "HeadChangeBar", Padding = new Thickness(16, 6), Child = line };
    }

    private Border Section(string name, Control child) => new()
    {
        Name = name, Background = BlockBg, BorderBrush = BlockBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8), Margin = new Thickness(0, 12, 0, 0), Child = child,
    };

    private Border TimingRow()
    {
        AtOnce.Content = LocalText.Get("At once");
        FromLayer.Content = LocalText.Get("From layer");
        ToolTip.SetTip(AtOnce, LocalText.Get("The new color starts in the middle of the layer being printed. From the next layer on it starts at a clean edge."));
        AtOnce.IsCheckedChanged += (_, _) => WhenChanged();
        LayerBox.ValueChanged += (_, _) => { if (!showingLayer) { if (FromLayer.IsChecked != true) FromLayer.IsChecked = true; else WhenChanged(); } };
        return Section("HeadChangeWhen", new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 16,
            Children = { new TextBlock { Text = LocalText.Get("When"), FontSize = 14, Foreground = LabelInk, Width = 80, VerticalAlignment = VerticalAlignment.Center }, AtOnce,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { FromLayer, LayerBox } } },
        });
    }

    private Border TaskList() => Section("HeadChangePlan", new StackPanel
    {
        Spacing = 8,
        Children = { new TextBlock { Text = LocalText.Get("Planned changes"), FontSize = 14, Foreground = LabelInk }, taskRows,
            taskNote },
    });

    /// <summary>Another time: the cards the user has not moved show the heads in force there.</summary>
    private void WhenChanged()
    {
        if (change is null || view.Heads.Count == 0) return;
        headError = null;
        Rebase(HeadsAt(EditedLayer), machine);
        UpdateHeadChange();
    }

    private void Rebase(int[] heads, IReadOnlyList<FilamentSyncEntry> nozzles)
    {
        var kept = Enumerable.Range(0, chosen.Length).Select(i => chosen[i].Index == baseline[i]).ToArray();
        baseline = heads;
        machine = nozzles;
        for (var i = 0; i < chosen.Length; i++) chosen[i] = kept[i] ? WithoutChoice(i) : machine.FirstOrDefault(m => m.Index == chosen[i].Index) ?? WithoutChoice(i);
        RefreshMappings();
        if (request.Plates.Count > 0) ShowPlate(plate);
    }

    /// <summary>The printer reported again.</summary>
    public void UpdatePrint(HeadChangeView now)
    {
        if (change is null) return;
        var before = view;
        view = now;
        showingLayer = true;
        LayerBox.Maximum = Math.Max(1, now.Layers ?? 1);
        LayerBox.Minimum = Math.Min(LayerBox.Maximum, (now.Layer ?? 0) + 1);
        if (LayerBox.Value < LayerBox.Minimum) LayerBox.Value = LayerBox.Minimum;
        showingLayer = false;
        // A card or nozzle must not be replaced under a drag; the next report brings the same again.
        var nozzles = now.Nozzles.Count > 0 ? now.Nozzles : machine;
        var heads = HeadsAt(EditedLayer);
        if (dragToken is null && (!nozzles.SequenceEqual(machine) || !heads.SequenceEqual(baseline))) Rebase(heads, nozzles);
        else if (request.Plates.Count > 0 && (now.Layer / 10 != before.Layer / 10 || now.Made.Count != before.Made.Count || !Tasks.SequenceEqual(before.State?.Schedule.Tasks ?? []))) ShowPlate(plate);
        UpdateHeadChange();
    }

    private bool HeadChanged(int slot) => chosen[slot].Index != baseline[slot];
    private string? HeadProblem(int slot) => change is not null && HeadChanged(slot) ? change.Problem(slot, chosen[slot].Index) : null;

    private void AddHeadChange(HeadChangeUse use)
    {
        if (!syncButton.IsEnabled) return;
        int layer = EditedLayer;
        headError = use.Add(new(layer, [.. Enumerable.Range(0, chosen.Length).Where(HeadChanged).Select(i => use.Filaments[i] with { Head = chosen[i].Index })]));
        if (headError is null && layer > 0)
        {
            // The next one is most likely for a later layer.
            showingLayer = true; LayerBox.Value = Math.Min(LayerBox.Maximum, layer + 1); showingLayer = false;
        }
        if (headError is null)
        {
            // Planned: the cards start afresh with the heads in force where the next change would begin.
            baseline = HeadsAt(EditedLayer);
            Array.Copy(StartMapping(), chosen, chosen.Length);
            Rebase(baseline, machine);
        }
        UpdateHeadChange();
    }

    private void UpdateHeadChange()
    {
        if (change is null || stateBar is null) return;
        var state = view.State;
        bool failed = state?.Activity == HeadChangeActivity.Failed;
        string? problem = headError ?? (failed ? view.Problem : null);
        stateText.Text = problem ?? (view.Over ? LocalText.Get("This print is over.") : state?.Activity switch
        {
            HeadChangeActivity.Pausing => LocalText.Get("Pausing…"),
            HeadChangeActivity.Changing => LocalText.Get("Changing the nozzle…"),
            HeadChangeActivity.Resuming => LocalText.Get("The nozzle is changed. Heating, priming and going on…"),
            _ => view.Paused ? LocalText.Get("The print is paused. A change at once goes on printing by itself.")
                : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Printing layer {0} of {1}. No need to pause."), view.Layer?.ToString(CultureInfo.InvariantCulture) ?? "—", view.Layers?.ToString(CultureInfo.InvariantCulture) ?? "—"),
        });
        stateBar.Background = problem is not null ? ThemePalette.Brush("#FDECEA", "#4A2323") : view.Paused || Working ? ThemePalette.Brush("#FFF6E5", "#4A3B1D") : ThemePalette.Brush("#EAF6EC", "#20382A");
        stateText.Foreground = problem is not null ? ShellStyles.ErrorText : LabelInk;
        RetryButton.IsVisible = failed;
        ResumeButton.IsVisible = view.Paused && !Working && !view.Over;
        bool layers = view.Layer is not null && view.Layers > view.Layer;
        FromLayer.IsEnabled = LayerBox.IsEnabled = layers;
        bool changed = Enumerable.Range(0, chosen.Length).Any(HeadChanged);
        var blocked = Enumerable.Range(0, chosen.Length).Select(HeadProblem).FirstOrDefault(p => p is not null);
        // For a later layer the nozzle can still be loaded: the task says so until then. At once it must be ready.
        if (EditedLayer > 0) blocked = null;
        syncButton.Content = LocalText.Get(EditedLayer > 0 ? "Add" : view.Paused ? "Change and go on printing" : "Change at once");
        syncButton.IsEnabled = !view.Over && !Working && changed && blocked is null;
        resetButton.IsEnabled = changed;
        ToolTip.SetShowOnDisabled(syncButton, true);
        ToolTip.SetTip(syncButton, syncButton.IsEnabled || Working || view.Over ? null : blocked ?? LocalText.Get("Drag a nozzle onto a color first."));
        taskNote.Text = LocalText.Get(view.PausesByItself ? "Keep this software open and connected until the last change. Without it the printer waits, paused, at the layer of the next change."
            : "Keep this software open and connected until the last change: this printer cannot pause at a layer by itself, so without the software nothing is changed.");
        ShowTasks();
    }

    private void ShowTasks()
    {
        var key = string.Join("|", Tasks.Select(t => t.Layer + ":" + string.Join(",", t.Heads.Select(h => h.Filament + ">" + h.Head)))) + "|" + view.State?.Activity + view.Problem + string.Join(",", view.Heads) + string.Join(",", machine.Select(m => m.Colour + m.Type));
        if (key == taskKey) return;
        taskKey = key;
        taskRows.Children.Clear();
        taskRows.Children.Add(TaskRow("HeadChangeNow", LocalText.Get("Now"), Enumerable.Range(0, view.Heads.Count).Select(i => (i, view.Heads[i])), null, false, null));
        foreach (var task in Tasks)
        {
            bool first = ReferenceEquals(task, Tasks[0]);
            var problem = task.Heads.Select(h => change!.Problem(change.Filaments.ToList().FindIndex(f => f.Filament == h.Filament), h.Head)).FirstOrDefault(p => p is not null);
            var note = !first ? problem : view.State!.Activity switch
            {
                HeadChangeActivity.Failed => LocalText.Get("Not made"), HeadChangeActivity.Waiting => problem ?? LocalText.Get("Up next"), _ => LocalText.Get("Being made…"),
            };
            taskRows.Children.Add(TaskRow("HeadChangeTask_" + task.Layer, task.AtOnce ? LocalText.Get("At once") : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Layer {0}"), task.Layer),
                task.Heads.Select(h => (Card: change!.Filaments.ToList().FindIndex(f => f.Filament == h.Filament), h.Head)).Where(h => h.Card >= 0), note, problem is not null || first && view.Problem is not null, first && Working ? null : task.Layer));
        }
    }

    /// <summary>"Layer 10   (1) → nozzle 2   Next   ✕"</summary>
    private Grid TaskRow(string name, string when, IEnumerable<(int Card, int Head)> heads, string? note, bool warn, int? removable)
    {
        var row = new Grid { Name = name, ColumnDefinitions = new ColumnDefinitions("80,Auto,*,Auto"), ColumnSpacing = 8, MinHeight = 28 };
        row.Children.Add(new TextBlock { Text = when, Foreground = LabelInk, VerticalAlignment = VerticalAlignment.Center });
        var changes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (card, head) in heads)
        {
            var nozzle = machine.FirstOrDefault(m => m.Index == head);
            changes.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5,
                Children =
                {
                    Chip(request.Design[card].Colour, (change!.Filaments[card].Filament + 1).ToString(CultureInfo.InvariantCulture), new CornerRadius(3)),
                    new TextBlock { Text = "→", Foreground = HintInk, VerticalAlignment = VerticalAlignment.Center },
                    Chip(nozzle is null || nozzle.IsNone ? "#CCCCCC" : nozzle.Colour, (head + 1).ToString(CultureInfo.InvariantCulture), new CornerRadius(10)),
                },
            });
        }
        Grid.SetColumn(changes, 1); row.Children.Add(changes);
        var text = new TextBlock { Name = name + "_Note", Text = note ?? "", FontSize = ShellStyles.SmallFontSize, TextWrapping = TextWrapping.Wrap, Foreground = warn ? ThemePalette.Brush("#C06000") : HintInk, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 2); row.Children.Add(text);
        if (removable is { } layer)
        {
            var remove = new Button { Name = name + "_Remove", Content = "✕", Padding = new Thickness(8, 2), MinWidth = 0, MinHeight = 0, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
            ToolTip.SetTip(remove, LocalText.Get("Remove this change"));
            remove.Click += (_, _) => { headError = null; change!.Remove(layer); };
            Grid.SetColumn(remove, 3); row.Children.Add(remove);
        }
        return row;
    }

    private static Border Chip(string colour, string text, CornerRadius corners)
    {
        var fill = Colour(colour);
        return new Border { Width = 20, Height = 20, CornerRadius = corners, Background = new SolidColorBrush(fill), BorderBrush = CardBorder, BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = ShellStyles.BadgeText(fill), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
    }

    // ---- preview ----

    /// <summary>The colours by the file's filament number. A head that ran out has no colour of its own: the sliced one.</summary>
    private string[] HeadPalette(IReadOnlyList<int> heads)
    {
        var palette = new string[change!.Filaments.Count == 0 ? 0 : change.Filaments.Max(f => f.Filament) + 1];
        Array.Fill(palette, "");
        for (var i = 0; i < change.Filaments.Count; i++)
            palette[change.Filaments[i].Filament] = machine.FirstOrDefault(m => m.Index == heads[i]) is { IsNone: false } nozzle ? nozzle.Colour : request.Design[i].Colour;
        return palette;
    }

    private string[] HeadPalette(IReadOnlyList<FilamentSyncEntry> heads) => HeadPalette(heads.Select(h => h.Index).ToArray());

    /// <summary>The print from the bottom up: what was printed with other heads, the present colours up to the first change, then each change from its layer on;
    /// <paramref name="withEdit"/>: with the change being edited in its place.</summary>
    private (IReadOnlyList<(double Below, IReadOnlyList<string> Colours)> Below, IReadOnlyList<string> Above) Bands(bool withEdit)
    {
        var tasks = Tasks.ToList();
        if (withEdit && Enumerable.Range(0, chosen.Length).Any(HeadChanged))
        {
            var edited = new HeadChangeTask(EditedLayer, [.. Enumerable.Range(0, chosen.Length).Where(HeadChanged).Select(i => change!.Filaments[i] with { Head = chosen[i].Index })]);
            tasks.RemoveAll(t => t.Layer == edited.Layer);
            tasks.Add(edited);
        }
        var bands = new List<(double, IReadOnlyList<string>)>();
        if (change!.LayerBottom is { } start)
            foreach (var made in view.Made) bands.Add((start(made.Layer), HeadPalette([.. change.Filaments.Select((f, i) => made.Before.FirstOrDefault(b => b.Filament == f.Filament)?.Head ?? view.Heads[i])])));
        var heads = view.Heads.ToArray();
        foreach (var task in tasks.OrderBy(t => t.Layer))
        {
            if (change!.LayerBottom is { } bottom) bands.Add((bottom(task.AtOnce ? view.Layer ?? 0 : task.Layer), HeadPalette(heads)));
            Apply(heads, task);
        }
        return (bands, HeadPalette(heads));
    }
}
