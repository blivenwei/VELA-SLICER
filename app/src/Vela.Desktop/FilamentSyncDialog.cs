using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Vela.Application.FilamentSync;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>A plate of the sync previews: its number (shown "01") and its slot raster (rendered on demand, null when
/// the plate has nothing to show).</summary>
internal sealed record FilamentSyncPlate(int Number, Func<Task<FilamentSlotRaster?>> Render);

/// <param name="MixedRecipes">The recipes a slot may be mapped to (the device library, or the project's own without one).</param>
/// <param name="ProjectRecipes">The project's mixed recipes: no source cards (as the original's Source row), they colour the
/// previews at their virtual numbers.</param>
/// <param name="MixedPreview">The project's recipe colours for four new physical colours and types (null: not estimated).</param>
internal sealed record FilamentSyncRequest(IReadOnlyList<FilamentSyncEntry> Design, IReadOnlyList<FilamentSyncEntry> Machine,
    IReadOnlyList<FilamentSyncPlate> Plates, int CurrentPlate = 0,
    IReadOnlyList<MixedFilamentRecipe>? MixedRecipes = null, IReadOnlyList<MixedFilamentRecipe>? ProjectRecipes = null,
    Func<IReadOnlyList<string>, IReadOnlyList<string>, Task<IReadOnlyDictionary<int, string>?>>? MixedPreview = null)
{
    /// <summary>Set: the window changes the heads of the print running on the printer instead of the project's filaments.</summary>
    public HeadChangeUse? HeadChange { get; init; }
}

/// <summary>立即同步: the mode, the machine filament chosen for every slot (匹配映射) and the check box.</summary>
internal sealed record FilamentSyncChoice(FilamentSyncMode Mode, IReadOnlyList<FilamentSyncEntry> Chosen, bool AddUnused, IReadOnlyDictionary<int, int>? RecipeAssignments = null);

/// <summary>Snapmaker Orca "Sync Filament Information" (as Lix SyncFilamentColorDialog): the 匹配映射 / 直接覆盖 toggle, a box per project
/// slot with the chosen head, before / after previews with the plate selector, the note and the "add the other heads" check box, 重置 /
/// 立即同步. Sizes and colours are Lix's Figma values.</summary>
// User extension: nozzle cards replace the original dropdown picker; the physical nozzle library keeps a fixed order.
internal sealed partial class FilamentSyncDialog
{
    private static readonly IBrush DialogBg = ThemePalette.Brush("#F3F4F6"), BlockBg = ShellStyles.Surface, LabelInk = ThemePalette.Brush("#242424"),
        BlockBorder = ThemePalette.Brush("#F0F0F0"), Separator = ThemePalette.Brush("#F3F4F6"), CardBorder = ThemePalette.Brush("#DBDBDA"), CardInk = ThemePalette.Brush("#333333"),
        DisabledBody = ThemePalette.Brush("#E8E8E8"), PreviewBg = ThemePalette.Brush("#D9D9D9"), Accent = ShellStyles.Accent, ToggleInk = ThemePalette.Brush("#4A4A4A"),
        HintInk = ThemePalette.Brush("#8F8F8F"), PickSelected = ShellStyles.AccentSoft, NoneInk = ThemePalette.Brush("#BBBBBB");
    private const double CardWidth = 67, TopBar = 26, BodyEnabled = 112, CardGap = 12;
    private static readonly DataFormat<string> FilamentDragFormat = DataFormat.CreateStringApplicationFormat("Vela.FilamentSync.Head");
    internal const int LeftPreview = 146, RightPreview = 146;

    private readonly Dictionary<int, int> recipeAssignments = new();
    private static readonly DataFormat<string> RecipeDragFormat = DataFormat.CreateStringApplicationFormat("Vela.FilamentSync.Recipe");
    private readonly FilamentSyncRequest request;
    private readonly HeadChangeUse? change;
    /// <summary>The printer's nozzles as last reported (a head change follows a filament loaded while the window is open).</summary>
    private IReadOnlyList<FilamentSyncEntry> machine;
    private readonly TaskCompletionSource<FilamentSyncChoice?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly FilamentSyncEntry[] chosen;
    private readonly int[] availableHeads;
    private readonly StackPanel availableItems = new() { Name = "FilamentSyncAvailable", Orientation = Orientation.Horizontal, Spacing = 12 };
    private readonly Button mappingTab, overwriteTab, resetButton, syncButton;
    private readonly WrapPanel cards;
    private readonly Border hintPanel, availablePanel;
    private readonly Border? virtualLibrary;
    private readonly CheckBox addUnused;
    private readonly Image originalImage, mappedImage;
    private readonly TextBlock mappedLabel;
    private readonly ComboBox plateBox;
    private FilamentSlotRaster? raster;
    private int plate;
    private int draggedHead = -1;
    private int draggedSlot = -1, draggedAvailable = -1;
    private int keyboardSlot = -1, keyboardAvailable = -1;
    private string? dragToken;
    private bool dragCommitted;
    /// <summary>Starts the native drag of a head. UI tests replace it: headless Avalonia has no drag source to hold a drag open.</summary>
    internal Func<PointerEventArgs, IDataTransfer, DragDropEffects, Task<DragDropEffects>> StartPlatformDrag { get; set; } = DragDrop.DoDragDropAsync;
    /// <summary>Asked when a native drag ended with no drop accepted: was the button released outside this window
    /// (rather than Escape)? <see cref="NativeDragEnd"/> by default; UI tests replace it.</summary>
    internal Func<bool> DragReleasedOutsideWindow { get; set; }
    /// <summary>Asked before syncing a project that has mixed recipes (the original's onSync confirmation); null syncs at once.</summary>
    internal Func<Task<bool>>? ConfirmMixedChange { get; set; }
    internal const string MixedChangeText = "Some filaments used in color mixing will be replaced or removed. This will update the color mixing results. Continue?";

    /// <summary>The original's Yes/No before syncing a project with mixed recipes (SyncFilamentColorDialog.cpp 450-457); closing is No.</summary>
    internal static (Window Window, Task<bool> Decision) BuildMixedChangeConfirmation()
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get("Warning"), Name = "SyncMixedConfirm", Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12 };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 18 };
        panel.Children.Add(new TextBlock { Name = "SyncMixedMessage", TextWrapping = TextWrapping.Wrap, Text = LocalText.Get(MixedChangeText) });
        var yes = new Button { Name = "SyncMixedYes", Content = LocalText.Get("Yes"), IsDefault = true, Padding = new Thickness(14, 4) };
        var no = new Button { Name = "SyncMixedNo", Content = LocalText.Get("No"), IsCancel = true, Padding = new Thickness(14, 4) };
        yes.Click += (_, _) => { decision.TrySetResult(true); window.Close(); };
        no.Click += (_, _) => { decision.TrySetResult(false); window.Close(); };
        window.Closed += (_, _) => decision.TrySetResult(false);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { yes, no } });
        window.Content = panel;
        return (window, decision.Task);
    }
    private Border? dropTarget;
    /// <summary>Where the last drop landed: a slot (0-based), <see cref="Unassigned"/> (taken off its slot) or none.</summary>
    private int? dropLanding;
    private const int Unassigned = -1;
    private IBrush? dropOriginalBrush;
    private Thickness dropOriginalThickness;
    private readonly Dictionary<Border, IBrush?> dragTargetBrushes = new();
    private readonly Canvas dragOverlay = new() { Name = "FilamentSyncDragOverlay", IsHitTestVisible = false };
    private readonly FilamentDragGhost dragGhost;
    internal FilamentDragGhost DragGhost => dragGhost;
    private readonly TextBlock dragHint = new() { FontSize = ShellStyles.SmallFontSize, Foreground = HintInk, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 0), Name = "FilamentSyncDragHint" };
    private readonly TextBlock modeHint = new() { FontSize = ShellStyles.SmallFontSize, Foreground = HintInk, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 8), Name = "FilamentSyncModeHint" };
    private const string DragInstructions = "Drag a library filament onto a slot to assign it, or a slot onto a library filament to select it. Drag between slots to swap. Drag a slot out of the source row to unassign.";

    public Window Window { get; }
    public Task<FilamentSyncChoice?> Result => result.Task;
    public FilamentSyncMode Mode { get; private set; } = FilamentSyncMode.Mapping;
    public IReadOnlyList<FilamentSyncEntry> Boxes => Mode == FilamentSyncMode.Mapping ? chosen : FilamentSyncService.CoverDisplay(request.Design.Count, machine);
    /// <summary>The latest preview render (tests wait for it).</summary>
    public Task PreviewTask { get; private set; } = Task.CompletedTask;
    /// <summary>Colours of the right preview per project slot (index = slot).</summary>
    public IReadOnlyList<string> MappedColours => MappedPalette();
    /// <summary>Raised with <see cref="MappedColours"/> whenever the "after sync" thumbnail is recoloured (mapping or mode change).</summary>
    public event Action<IReadOnlyList<string>>? MappedColoursChanged;

    public FilamentSyncDialog(FilamentSyncRequest request)
    {
        this.request = request;
        machine = request.Machine;
        change = request.HeadChange;
        if (change is not null) StartHeadChange(change);
        availableHeads = Enumerable.Range(0, machine.Count).OrderBy(h => machine[h].Index).ToArray();
        dragGhost = new FilamentDragGhost(dragOverlay);
        chosen = StartMapping();
        plate = Math.Clamp(request.CurrentPlate, 0, Math.Max(0, request.Plates.Count - 1));
        Window = new Window { Title = LocalText.Get(change is null ? "Sync Filament Information" : "Change Heads"), Name = "FilamentSyncDialog", Width = 900, SizeToContent = SizeToContent.Height,
            CanResize = false, MaxHeight = change is null ? 640 : 760, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = DialogBg };
        DragReleasedOutsideWindow = () => NativeDragEnd.ReleasedOutside(Window);
        Window.Opened += (_, _) =>
        {
            if (Window.Screens.ScreenFromWindow(Window) is not { } screen) return;
            // Card limits plus the shadow margin of the shared frame (DialogChrome.Frame).
            Window.MaxHeight = Math.Min(change is null ? 640 : 760, Math.Max(300, screen.WorkingArea.Height / screen.Scaling - 64)) + DialogChrome.Grow;
            Window.MaxWidth = Math.Min(900, screen.WorkingArea.Width / screen.Scaling - 48) + DialogChrome.Grow;
        };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        root.Children.Add(DialogChrome.TitleBar(Window, () => Window.Close()));

        mappingTab = Segment("FilamentSyncMapping", LocalText.Get("Match Mapping"));
        overwriteTab = Segment("FilamentSyncOverwrite", LocalText.Get("Direct Override"));
        mappingTab.Click += (_, _) => SetMode(FilamentSyncMode.Mapping);
        overwriteTab.Click += (_, _) => SetMode(FilamentSyncMode.Overwrite);
        var modeBar = new Border { Background = BlockBg, Height = 40, Child = new Border
        {
            Background = DialogBg, CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { mappingTab, overwriteTab } },
        } };
        Control bar = change is null ? modeBar : HeadChangeBar();
        Grid.SetRow(bar, 1); root.Children.Add(bar);

        // reserve a label column; cards wrap only when the available space is exhausted, in every language
        cards = new WrapPanel { Name = "FilamentSyncBoxes", ItemSpacing = CardGap, LineSpacing = CardGap };
        var labels = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        labels.Children.Add(new TextBlock { Text = LocalText.Get(change is null ? "Source Filament" : "Sliced color"), FontSize = 14, Foreground = LabelInk,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        labels.Children.Add(new TextBlock { Text = LocalText.Get(change is null ? "Printer Filament" : "Printed with"), FontSize = 14, Foreground = LabelInk,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 24, 0, 0) });
        var group = new Grid { ColumnDefinitions = new ColumnDefinitions("96,*") };
        group.Children.Add(labels);
        var cardScroll = new ScrollViewer { Content = cards, MaxHeight = 2 * (TopBar + BodyEnabled) + CardGap, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(cardScroll, 1); group.Children.Add(cardScroll);
        var body = new StackPanel();
        body.Children.Add(modeHint);
        var sourceRow = new Border { Name = "FilamentSyncSourceRow", Background = BlockBg, BorderBrush = BlockBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(12), Child = group };
        EnableSourceRowDrop(sourceRow);
        body.Children.Add(sourceRow);

        // Extension of Lix's picker: expose the same loaded heads between the mappings and previews; assignments still go through
        // Choose and Lix's existing sync plan. No synthetic mixed colours: a mixed filament needs its actual recipe and sync semantics
        // first.
        availablePanel = AvailableFilaments();
        EnableFilamentReturnDrop(availablePanel, -1);
        body.Children.Add(availablePanel);
        if (request.MixedRecipes is { Count: > 0 })
        {
            virtualLibrary = VirtualRecipeLibrary();
            EnableFilamentReturnDrop(virtualLibrary, -1, recipesOnly: true);
            body.Children.Add(virtualLibrary);
        }

        if (change is not null) { body.Children.Add(TimingRow()); body.Children.Add(TaskList()); }

        originalImage = new Image { Name = "FilamentSyncOriginal", Stretch = Stretch.Uniform };
        mappedImage = new Image { Name = "FilamentSyncMapped", Stretch = Stretch.Uniform };
        mappedLabel = new TextBlock { Text = LocalText.Get("After sync (preview)"), FontSize = 14, FontWeight = FontWeight.Medium, Foreground = LabelInk,
            Height = 38, TextWrapping = TextWrapping.Wrap, Name = "FilamentSyncMappedLabel" };
        plateBox = new ComboBox { Name = "FilamentSyncPlate", Width = 62, Height = 30, MinHeight = 30, Padding = new Thickness(8, 2),
            ItemsSource = request.Plates.Select(p => p.Number.ToString("00", CultureInfo.InvariantCulture)).ToArray(), SelectedIndex = request.Plates.Count == 0 ? -1 : plate,
            IsEnabled = request.Plates.Count > 1 };
        plateBox.SelectionChanged += (_, _) => { if (plateBox.SelectedIndex >= 0 && plateBox.SelectedIndex != plate) ShowPlate(plateBox.SelectedIndex); };
        var previous = Arrow("FilamentSyncPlatePrevious", "filament_picker_left_arrow", -1);
        var next = Arrow("FilamentSyncPlateNext", "filament_picker_right_arrow", +1);
        var nav = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 8, 0, 0) };
        nav.Children.Add(previous);
        var middle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
        middle.Children.Add(new TextBlock { Text = LocalText.Get("Plate", "FilamentSync"), FontSize = 12, Foreground = ThemePalette.Brush("#4A4A4A"), VerticalAlignment = VerticalAlignment.Center });
        middle.Children.Add(plateBox);
        Grid.SetColumn(middle, 1); nav.Children.Add(middle);
        Grid.SetColumn(next, 2); nav.Children.Add(next);
        var left = new StackPanel { Width = LeftPreview };
        left.Children.Add(new TextBlock { Text = LocalText.Get(change is null ? "Before sync" : "As planned now"), FontSize = 14, FontWeight = FontWeight.Medium, Foreground = LabelInk,
            Height = 38, TextWrapping = TextWrapping.Wrap });
        left.Children.Add(PreviewFrame(originalImage, LeftPreview));
        var right = new StackPanel { Width = RightPreview, Margin = new Thickness(12, 0, 0, 0) };
        right.Children.Add(mappedLabel);
        right.Children.Add(PreviewFrame(mappedImage, RightPreview));
        var previews = new StackPanel { Orientation = Orientation.Horizontal, Children = { left, right } };
        addUnused = new CheckBox { Name = "FilamentSyncAddUnused", Content = new TextBlock {
            Text = LocalText.Get("Add filaments from the remaining toolheads to the software filament list"), TextWrapping = TextWrapping.Wrap },
            FontSize = 12, Foreground = LabelInk };
        var hint = new StackPanel();
        hint.Children.Add(new TextBlock { Name = "FilamentSyncNote", Text = LocalText.Get("Note: Only filament types and colors are synchronized. Nozzle assignments are not included."),
            FontSize = 12, Foreground = HintInk, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 12) });
        hint.Children.Add(new Border { Height = 1, Background = Separator });
        hint.Children.Add(new Border { Padding = new Thickness(0, 10, 0, 0), Child = addUnused });
        hintPanel = new Border { Name = "FilamentSyncHintPanel", Child = hint };
        var previewBlock = new StackPanel { Children = {
            new TextBlock { Text = LocalText.Get(change is null ? "Changes apply to every plate. Switching plates only changes the preview." : "What is printed already keeps its color. The planned changes start at their layers."),
                FontSize = ShellStyles.SmallFontSize, Foreground = HintInk, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) }, previews, nav, hintPanel } };
        // Independent scroll areas keep a long source palette from pushing the preview or actions away.
        var workspace = new Grid { ColumnDefinitions = new ColumnDefinitions("*,330"), ColumnSpacing = 12, Margin = new Thickness(12) };
        workspace.Children.Add(new ScrollViewer { Name = "FilamentSyncAssignmentScroll", Content = body,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var previewScroll = new ScrollViewer { Content = new Border { Background = BlockBg, BorderBrush = BlockBorder,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12), Child = previewBlock },
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(previewScroll, 1); workspace.Children.Add(previewScroll);
        if (change is not null)
        {
            nav.IsVisible = false;
            // A file that is not from the open project has nothing to show.
            if (request.Plates.Count == 0) { previewScroll.IsVisible = false; workspace.ColumnDefinitions = new ColumnDefinitions("*,0"); workspace.ColumnSpacing = 0; Window.Width = 640; }
        }
        Grid.SetRow(workspace, 2); root.Children.Add(workspace);

        resetButton = new Button { Name = "FilamentSyncReset", Content = LocalText.Get("Reset"), Height = 36, MinHeight = 36, Background = BlockBg,
            BorderBrush = ThemePalette.Brush("#D1D5DC"), Foreground = LabelInk, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        resetButton.Click += (_, _) => Reset();
        syncButton = new Button { Name = change is null ? "FilamentSyncNow" : "HeadChangeApply", Content = LocalText.Get("Sync Now"), Height = 36, MinHeight = 36, IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        syncButton.Click += (_, _) => Sync();
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*"), Margin = new Thickness(12, 10) };
        buttons.Children.Add(resetButton);
        Grid.SetColumn(syncButton, 2); buttons.Children.Add(syncButton);
        var footer = new Border { Background = BlockBg, Child = buttons, Name = "FilamentSyncButtons" };
        Grid.SetRow(footer, 3); root.Children.Add(footer);

        Window.Content = DialogChrome.Frame(Window, new Panel { Children = { root, dragOverlay } }, DialogBg);
        DragDrop.SetAllowDrop(Window, true);
        // A slot's filament or recipe released anywhere outside the source row is unassigned (with the pop); drags from a library
        // still fly back when they land on no target.
        Window.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (dragToken is not null) dragGhost.Move(e.GetPosition(dragOverlay));
            if (e.Handled) return;
            e.Handled = true;
            if (TakingOffSlot(e)) { HighlightDropTarget(null); ActionDragHint(UnassignHint); e.DragEffects = DragDropEffects.Copy; return; }
            e.DragEffects = DragDropEffects.None;
            if (dragToken is not null) { HighlightDropTarget(null); ActionDragHint("Release to cancel"); }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        Window.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (e.Handled) return;
            e.Handled = true;
            if (TakingOffSlot(e)) { HighlightDropTarget(null); dropLanding = Unassigned; dragCommitted = DropOnAvailable(-1); }
            e.DragEffects = dragCommitted ? DragDropEffects.Copy : DragDropEffects.None;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        Window.Closed += (_, _) => { dragGhost.Remove(); result.TrySetResult(null); };
        Window.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (dragToken is not null) { e.Handled = true; return; }
            if (keyboardSlot >= 0 || keyboardAvailable >= 0)
            { keyboardSlot = keyboardAvailable = -1; HighlightDropTarget(null); e.Handled = true; return; }
            result.TrySetResult(null); Window.Close();
        };
        SetMode(FilamentSyncMode.Mapping);
        if (request.Plates.Count > 0) ShowPlate(plate);
    }

    /// <summary>As Lix: mapping shows all slots; overwrite shows min(slots, heads). This drag UI preserves the pending mapping across
    /// mode changes; Reset restores automatic matching.</summary>
    public void SetMode(FilamentSyncMode mode)
    {
        Mode = mode;
        keyboardSlot = keyboardAvailable = -1;
        if (mode == FilamentSyncMode.Mapping)
        {
            RenderAvailableItems();
        }
        Style(mappingTab, mode == FilamentSyncMode.Mapping); Style(overwriteTab, mode == FilamentSyncMode.Overwrite);
        hintPanel.IsVisible = mode == FilamentSyncMode.Mapping && change is null;
        availablePanel.IsVisible = mode == FilamentSyncMode.Mapping;
        HighlightDropTarget(null);
        resetButton.IsVisible = mode == FilamentSyncMode.Mapping;
        Grid.SetColumn(syncButton, mode == FilamentSyncMode.Mapping ? 2 : 0);
        Grid.SetColumnSpan(syncButton, mode == FilamentSyncMode.Mapping ? 1 : 3);
        mappedLabel.Text = LocalText.Get(mode == FilamentSyncMode.Mapping ? "After sync (preview)" : "After overwrite (preview)");
        modeHint.Text = mode == FilamentSyncMode.Mapping ? LocalText.Get("Colors are matched automatically. Drag to adjust the plan before applying.")
            : LocalText.Get("Overwrite in device order: %1% project slots become %2% slots.").Replace("%1%", request.Design.Count.ToString(CultureInfo.InvariantCulture))
                .Replace("%2%", FilamentSyncService.OverwriteSlots(request.Design.Count, machine).Count.ToString(CultureInfo.InvariantCulture));
        syncButton.Content = LocalText.Get(mode == FilamentSyncMode.Mapping ? "Sync Now" : "Apply overwrite");
        if (change is not null)
        {
            mappedLabel.Text = LocalText.Get("With this change");
            modeHint.Text = LocalText.Get("Drag a nozzle onto a color, choose when, then add it. The software pauses the print, changes the nozzle and goes on by itself.");
        }
        RenderCards();
        Recolour();
    }

    public void Reset()
    {
        if (Mode != FilamentSyncMode.Mapping) return;
        recipeAssignments.Clear(); availablePanel.IsEnabled = true; addUnused.IsEnabled = true; overwriteTab.IsEnabled = true;
        Array.Copy(StartMapping(), chosen, chosen.Length);
        SetMode(FilamentSyncMode.Mapping);
    }

    /// <summary>The mapping the window starts with and Reset returns to: the automatic match, or for a head change the heads in use.</summary>
    private FilamentSyncEntry[] StartMapping() => change is null ? [.. FilamentSyncService.AutoMatch(request.Design, machine)]
        : [.. Enumerable.Range(0, request.Design.Count).Select(WithoutChoice)];

    /// <summary>What a slot holds when its choice is taken away: nothing, or for a head change the head it prints with now (every colour
    /// of a running print needs one).</summary>
    private FilamentSyncEntry WithoutChoice(int slot) =>
        change is not null && machine.FirstOrDefault(m => m.Index == baseline[slot]) is { } head ? head : FilamentSyncService.Placeholder(slot);

    /// <summary>Maps box <paramref name="slot"/> to head <paramref name="head"/>; an empty head cannot be chosen. Assignments borrow
    /// entries without reordering the physical library.</summary>
    public bool Choose(int slot, int head)
    {
        if (Mode != FilamentSyncMode.Mapping || slot < 0 || slot >= chosen.Length || head < 0 || head >= machine.Count || machine[head].IsNone) return false;
        chosen[slot] = machine[head];
        recipeAssignments.Remove(slot + 1);
        RenderCards();
        Recolour();
        return true;
    }

    public bool AddUnused { get => addUnused.IsChecked == true; set => addUnused.IsChecked = value; }

    public void Sync() => _ = SyncAsync();

    private bool confirming;
    private async Task SyncAsync()
    {
        if (change is not null) { AddHeadChange(change); return; }
        if (Mode == FilamentSyncMode.Mapping && Enumerable.Range(0, chosen.Length).Any(i => !recipeAssignments.ContainsKey(i + 1) && chosen[i].IsNone)) return;
        // As the original (SyncFilamentColorDialog.cpp onSync): a project with mixed recipes asks first; No keeps the dialog open.
        if (request.ProjectRecipes is { Count: > 0 } && ConfirmMixedChange is { } confirm)
        {
            if (confirming) return;
            confirming = true;
            try { if (!await confirm()) return; }
            finally { confirming = false; }
        }
        result.TrySetResult(new(Mode, chosen.ToArray(), Mode == FilamentSyncMode.Mapping && AddUnused,
            Mode == FilamentSyncMode.Mapping && recipeAssignments.Count > 0 ? new Dictionary<int, int>(recipeAssignments) : null));
        Window.Close();
    }

    private void RenderCards()
    {
        HighlightDropTarget(null);
        cards.Children.Clear();
        var boxes = Boxes;
        var visible = Mode == FilamentSyncMode.Mapping ? request.Design.Count : Math.Min(request.Design.Count, machine.Count);
        for (var i = 0; i < visible; i++) cards.Children.Add(Card(i, request.Design[i], boxes[i], Mode == FilamentSyncMode.Mapping));
        if (change is not null) UpdateHeadChange();
        else syncButton.IsEnabled = Mode != FilamentSyncMode.Mapping || Enumerable.Range(0, chosen.Length).All(i => recipeAssignments.ContainsKey(i + 1) || !chosen[i].IsNone);
        if (change is null) ToolTip.SetTip(syncButton, syncButton.IsEnabled ? null : LocalText.Get("Assign a filament to every source slot before syncing."));
        if (dragToken is null) IdleDragHint();
    }

    // The mapping follows Lix FilamentColorMapBox. The nozzle silhouette is this app's own source-kind design.
    private Control Card(int slot, FilamentSyncEntry design, FilamentSyncEntry below, bool enabled)
    {
        var number = (slot + 1).ToString(CultureInfo.InvariantCulture);
        var colour = Colour(design.Colour);
        var bar = new Border { Height = TopBar, Background = new SolidColorBrush(colour), CornerRadius = new CornerRadius(6, 6, 0, 0),
            Child = new TextBlock { Text = (change is null ? number : (change.Filaments[slot].Filament + 1).ToString(CultureInfo.InvariantCulture)) + " " + (design.Type.Length == 0 ? "NONE" : design.Type), FontSize = 10,
                Foreground = ShellStyles.BadgeText(colour), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Name = "FilamentSyncDesign_" + number } };
        var recipe = Mode == FilamentSyncMode.Mapping && recipeAssignments.TryGetValue(slot + 1, out var virtualId)
            ? request.MixedRecipes?.FirstOrDefault(r => r.VirtualId == virtualId) : null;
        var nozzle = recipe is null ? NozzleCard(below, physical: change is not null) : RecipeTile(recipe);
        nozzle.IsHitTestVisible = enabled;
        nozzle.Name = "FilamentSyncBox_" + number;
        if (enabled) EnableKeyboardMapping(nozzle, slot: slot);
        var head = MachineIndex(below);
        if (enabled && head >= 0 && recipe is null) EnableFilamentDrag(nozzle, head, fromSlot: slot);
        // A placed recipe drags like a placed nozzle: onto another slot (swap), a loaded nozzle (replace),
        // or anywhere outside the source row (unassign).
        if (enabled && recipe is not null) EnableFilamentDrag(nozzle, -1, fromSlot: slot, ghost: () => RecipeTile(recipe));
        var frame = new Border { Width = CardWidth, BorderBrush = enabled && (change is null ? below.IsNone : HeadProblem(slot) is not null) ? ThemePalette.Brush("#C06000") : CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Background = enabled ? ShellStyles.Surface : DisabledBody, ClipToBounds = true,
            Child = new StackPanel { Children = { bar, nozzle } }, Name = "FilamentSyncCard_" + number };
        if (enabled) { EnableFilamentDrop(frame, slot); EnableRecipeDrop(frame, slot); }
        return frame;
    }

    private Border RecipeTile(MixedFilamentRecipe recipe) => new()
    {
        Width = 64, Height = BodyEnabled, Background = BlockBg, Child = new StackPanel {
            Spacing = 8, Margin = new Thickness(3, 18, 3, 0), Children = { ShellStyles.FilamentBadge(Colour(recipe.DisplayColor), recipe.VirtualId.ToString(CultureInfo.InvariantCulture), 32),
                SourceKindCaption(LocalText.Get("Virtual recipe")) } }
    };

    /// <summary>The source-kind caption under a slot tile ("Nozzle filament" / "Virtual recipe"): one style, centred and wrapped
    /// within the tile's width.</summary>
    private static TextBlock SourceKindCaption(string text) => new()
    {
        Text = text, FontSize = 10, Width = 58, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        Foreground = ThemePalette.Brush("#6F6F78"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top
    };

    private Border NozzleCard(FilamentSyncEntry filament, bool physical = false)
    {
        var number = (filament.Index + 1).ToString(CultureInfo.InvariantCulture);
        var colour = Colour(filament.Colour);
        var body = ShellStyles.Icon("nozzle_filament_body", 64); body.Height = 84; body.VerticalAlignment = VerticalAlignment.Top;
        var circle = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Margin = new Thickness(0, 14, 0, 0),
            Background = new SolidColorBrush(colour), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = filament.IsNone && !physical ? "—" : number, FontSize = 14, FontWeight = FontWeight.Bold,
                Foreground = ShellStyles.BadgeText(colour), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        var material = new Border { Background = Brush.Parse("#858585"), CornerRadius = new CornerRadius(8), Height = 18, Width = 48,
            Margin = new Thickness(0, 45, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = filament.IsNone ? LocalText.Get(physical ? "No filament loaded" : "Unassigned") : filament.Type, FontSize = 10, FontWeight = FontWeight.Bold,
                MaxWidth = 44, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        var sourceKind = SourceKindCaption(filament.IsNone && !physical ? "" : LocalText.Get("Nozzle filament"));
        sourceKind.Margin = new Thickness(0, 84, 0, 0);
        var content = new Grid { Children = { body, circle, material, sourceKind } };
        var frame = new Border { Width = 64, Height = BodyEnabled, Child = content, Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
        var description = filament.IsNone && !physical ? LocalText.Get("Unassigned") : LocalText.Get("Nozzle filament") + " " + number + " · "
            + (filament.IsNone ? LocalText.Get("No filament loaded") : filament.Type);
        ToolTip.SetTip(frame, description + "\n" + filament.Name);
        Avalonia.Automation.AutomationProperties.SetName(frame, description);
        return frame;
    }

    private void EnableRecipeDrag(Control badge, MixedFilamentRecipe recipe)
    {
        Point? start = null;
        badge.PointerPressed += (_, e) => { if (Mode == FilamentSyncMode.Mapping && e.GetCurrentPoint(badge).Properties.IsLeftButtonPressed) start = e.GetPosition(badge); };
        badge.PointerReleased += (_, _) => start = null;
        badge.PointerMoved += async (_, e) =>
        {
            if (start is not { } from || !e.GetCurrentPoint(badge).Properties.IsLeftButtonPressed) return;
            var delta = e.GetPosition(badge) - from; if (delta.X * delta.X + delta.Y * delta.Y < 16) return;
            start = null; dragToken = Guid.NewGuid().ToString("N"); dragCommitted = false; dropLanding = null;
            e.Pointer.Capture(null);   // like a nozzle drag: the native drag owns the pointer now
            var data = new DataTransfer(); data.Add(DataTransferItem.Create(RecipeDragFormat, dragToken + ":" + recipe.StableId.ToString(CultureInfo.InvariantCulture)));
            dragGhost.Show(badge, e.GetPosition(dragOverlay), RecipeTile(recipe));
            IndicateDragTargets();   // like a nozzle drag: the source slots are the recipe's targets
            var effect = DragDropEffects.None;
            try { effect = await StartPlatformDrag(e, data, DragDropEffects.Copy); }
            finally
            {
                dragToken = null; FinishGhost(effect == DragDropEffects.Copy && dragCommitted, fromSlot: false);
                HighlightDropTarget(null); RestoreDragTargets(); IdleDragHint();
            }
        };
    }
    private void EnableRecipeDrop(Border target, int slot)
    {
        DragDrop.SetAllowDrop(target, true);
        MixedFilamentRecipe? ReadRecipe(DragEventArgs e)
        {
            var value = e.DataTransfer.TryGetValue(RecipeDragFormat);
            if (dragToken is null || value is null || !value.StartsWith(dragToken + ":", StringComparison.Ordinal)
                || !ulong.TryParse(value[(dragToken.Length + 1)..], out var stable)) return null;
            return request.MixedRecipes?.FirstOrDefault(r => r.StableId == stable && r.Enabled && !r.Deleted);
        }
        // A valid slot lights up under a recipe as under a nozzle. The shared DragLeave handler (EnableFilamentDrop) clears it again.
        void DragOver(object? sender, DragEventArgs e)
        {
            if (Mode != FilamentSyncMode.Mapping || ReadRecipe(e) is null) return;
            ActionDragHint("Drop to assign filament");
            HighlightDropTarget(target);
            e.DragEffects = DragDropEffects.Copy; e.Handled = true;
        }
        target.AddHandler(DragDrop.DragEnterEvent, DragOver, RoutingStrategies.Bubble);
        target.AddHandler(DragDrop.DragOverEvent, DragOver, RoutingStrategies.Bubble);
        target.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (Mode != FilamentSyncMode.Mapping || ReadRecipe(e) is not { } recipe) return;
            dropLanding = slot;
            recipeAssignments[slot + 1] = recipe.VirtualId; dragCommitted = true; e.DragEffects = DragDropEffects.Copy; e.Handled = true;
            addUnused.IsChecked = false; addUnused.IsEnabled = false;
            RenderCards(); Recolour();
        }, RoutingStrategies.Bubble);
    }

    // Virtual identities deliberately live outside availableHeads/Machine: a recipe is never a fifth nozzle.
    private Border VirtualRecipeLibrary()
    {
        var recipes = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
        foreach (var recipe in request.MixedRecipes!.Where(r => r.Enabled && !r.Deleted).OrderBy(r => r.VirtualId))
        {
            var color = Colour(recipe.DisplayColor);
            var badge = ShellStyles.FilamentBadge(color, recipe.VirtualId.ToString(CultureInfo.InvariantCulture), 30);
            var card = new Border { Name = "FilamentSyncRecipe_" + recipe.StableId, Background = BlockBg, BorderBrush = CardBorder,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(8), Width = 208 };
            var content = new Grid { ColumnDefinitions = new ColumnDefinitions("30,*"), ColumnSpacing = 8 };
            content.Children.Add(badge);
            var label = new StackPanel { Children = {
                new TextBlock { Text = LocalText.Get("Mixed filament") + " " + recipe.VirtualId, Foreground = LabelInk, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = LocalText.Get("Virtual recipe · estimated color"), Foreground = HintInk, FontSize = 11, TextWrapping = TextWrapping.Wrap } } };
            Grid.SetColumn(label, 1); content.Children.Add(label); card.Child = content;
            EnableRecipeDrag(card, recipe);
            ToolTip.SetTip(card, LocalText.Get("Virtual recipes preserve their identity and do not add physical toolheads."));
            recipes.Children.Add(card);
        }
        return new Border { Name = "FilamentSyncVirtualLibrary", Background = BlockBg, BorderBrush = BlockBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(12), Margin = new Thickness(0, 12, 0, 0),
            Child = new StackPanel { Spacing = 8, Children = { new TextBlock { Text = LocalText.Get("Virtual recipe library"), FontSize = 14 }, recipes } } };
    }
    private Border AvailableFilaments()
    {
        var panel = new Grid { ColumnDefinitions = new ColumnDefinitions("96,*"), RowDefinitions = new RowDefinitions("Auto,Auto") };
        panel.Children.Add(new TextBlock { Text = LocalText.Get("Nozzle filament library"), FontSize = 14, Foreground = LabelInk,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) });
        var scroll = new ScrollViewer { Content = availableItems, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(scroll, 1); panel.Children.Add(scroll);
        Grid.SetRow(dragHint, 1); Grid.SetColumnSpan(dragHint, 2); panel.Children.Add(dragHint);
        var frame = new Border { Name = "FilamentSyncAvailablePanel", Child = panel, Background = BlockBg, BorderBrush = BlockBorder,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8), Margin = new Thickness(0, 12, 0, 0) };
        if (change is null) ToolTip.SetTip(frame, LocalText.Get("The nozzle library stays in physical order. Drop a slot on a loaded nozzle to select it; release it anywhere outside the source row to unassign."));
        return frame;
    }

    private void RenderAvailableItems()
    {
        availableItems.Children.Clear();
        for (var position = 0; position < availableHeads.Length; position++)
        {
            var at = position; var head = availableHeads[position];
            var filament = machine[head];
            var item = NozzleCard(filament, physical: true);
            EnableKeyboardMapping(item, position: at);
            item.Name = "FilamentSyncAvailable_" + at.ToString(CultureInfo.InvariantCulture);
            if (!filament.IsNone) EnableFilamentDrag(item, head, fromAvailable: at);
            else item.Opacity = .55;
            EnableFilamentReturnDrop(item, at);
            availableItems.Children.Add(item);
        }
    }

    private int MachineIndex(FilamentSyncEntry entry)
    {
        if (entry.IsNone) return -1;
        for (var i = 0; i < machine.Count; i++) if (machine[i].Index == entry.Index) return i;
        return -1;
    }

    private bool AssignAvailableToSlot(int position, int slot)
    {
        if (Mode != FilamentSyncMode.Mapping || position < 0 || position >= availableHeads.Length || slot < 0 || slot >= chosen.Length) return false;
        var head = availableHeads[position];
        if (machine[head].IsNone) return false;
        chosen[slot] = machine[head];
        recipeAssignments.Remove(slot + 1);
        RefreshMappings();
        return true;
    }

    private void RefreshMappings() { RenderCards(); RenderAvailableItems(); Recolour(); }

    private bool DropOnSlot(int slot)
    {
        if (draggedAvailable >= 0) return AssignAvailableToSlot(draggedAvailable, slot);
        if (draggedSlot < 0 || draggedSlot >= chosen.Length) return false;
        (chosen[slot], chosen[draggedSlot]) = (chosen[draggedSlot], chosen[slot]);
        var targetRecipe = recipeAssignments.GetValueOrDefault(slot + 1);
        var sourceRecipe = recipeAssignments.GetValueOrDefault(draggedSlot + 1);
        recipeAssignments.Remove(slot + 1); recipeAssignments.Remove(draggedSlot + 1);
        if (sourceRecipe > 0) recipeAssignments[slot + 1] = sourceRecipe;
        if (targetRecipe > 0) recipeAssignments[draggedSlot + 1] = targetRecipe;
        RefreshMappings();
        return true;
    }

    private bool DropOnAvailable(int position)
    {
        if (draggedSlot >= 0)
        {
            if (position >= 0) return AssignAvailableToSlot(position, draggedSlot);
            // Only the mapping changes; every physical nozzle keeps its permanent library position.
            chosen[draggedSlot] = WithoutChoice(draggedSlot);
            recipeAssignments.Remove(draggedSlot + 1);
            RefreshMappings();
            return true;
        }
        return false;
    }

    // Keyboard equivalent of the same pick/drop operation; there is no separate replacement menu.
    private void EnableKeyboardMapping(Border item, int slot = -1, int position = -1)
    {
        item.Focusable = true;
        ToolTip.SetTip(item, ToolTip.GetTip(item) + "\n" + LocalText.Get(change is null ? "Space: pick up. Enter: place. Delete: unassign. Escape: cancel." : "Space: pick up. Enter: place. Delete: back to its nozzle. Escape: cancel."));
        item.KeyDown += (_, e) =>
        {
            if (Mode != FilamentSyncMode.Mapping || dragToken is not null) return;
            if (e.Key == Key.Escape && (keyboardSlot >= 0 || keyboardAvailable >= 0))
            { keyboardSlot = keyboardAvailable = -1; HighlightDropTarget(null); e.Handled = true; return; }
            if (e.Key is Key.Delete or Key.Back && slot >= 0)
            {
                chosen[slot] = WithoutChoice(slot);
                recipeAssignments.Remove(slot + 1);
                keyboardSlot = keyboardAvailable = -1; RefreshMappings(); e.Handled = true; return;
            }
            if (e.Key is not (Key.Space or Key.Enter)) return;
            if (keyboardSlot < 0 && keyboardAvailable < 0)
            {
                var head = slot >= 0 ? MachineIndex(chosen[slot]) : availableHeads[position];
                if (head < 0 || machine[head].IsNone) { e.Handled = true; return; }
                keyboardSlot = slot; keyboardAvailable = position; HighlightDropTarget(item);
            }
            else
            {
                draggedSlot = keyboardSlot; draggedAvailable = keyboardAvailable;
                draggedHead = keyboardSlot >= 0 ? MachineIndex(chosen[keyboardSlot]) : availableHeads[keyboardAvailable];
                keyboardSlot = keyboardAvailable = -1; HighlightDropTarget(null);
                if (slot >= 0) DropOnSlot(slot); else DropOnAvailable(position);
                draggedSlot = draggedAvailable = draggedHead = -1;
            }
            e.Handled = true;
        };
    }

    private void EnableFilamentReturnDrop(Border target, int position, bool recipesOnly = false)
    {
        DragDrop.SetAllowDrop(target, true);
        // Not a target for this drag: the event bubbles on (the library panel, then the window decide).
        target.AddHandler(DragDrop.DragOverEvent, (sender, e) =>
        {
            if (!(TryDraggedHead(e, out _) && CanDropOnAvailable(position) && (!recipesOnly || DraggingRecipe))) return;
            ActionDragHint(position < 0 ? UnassignHint : "Drop to select this nozzle filament");
            HighlightDropTarget(target); e.DragEffects = DragDropEffects.Copy; e.Handled = true;
        });
        target.AddHandler(DragDrop.DragLeaveEvent, (_, _) => { if (dropTarget == target) HighlightDropTarget(null); });
        target.AddHandler(DragDrop.DropEvent, (sender, e) =>
        {
            var valid = TryDraggedHead(e, out _) && CanDropOnAvailable(position) && (!recipesOnly || DraggingRecipe);
            if (!valid) return;
            HighlightDropTarget(null);
            dropLanding = position < 0 ? Unassigned : null;
            dragCommitted = valid && DropOnAvailable(position);
            e.DragEffects = dragCommitted ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
        });
    }

    /// <summary>This dialog's drag of an assigned slot (nozzle or recipe): released off the source row it unassigns.</summary>
    private bool TakingOffSlot(DragEventArgs e) => draggedSlot >= 0 && TryDraggedHead(e, out _);

    private string UnassignHint => change is null ? "Drop to unassign" : "Drop to go back to its nozzle";

    /// <summary>Inside the source row but not on a slot (the gaps, the labels): nothing changes, the drag flies back.</summary>
    private void EnableSourceRowDrop(Border row)
    {
        DragDrop.SetAllowDrop(row, true);
        row.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (dragToken is null) return;
            HighlightDropTarget(null); ActionDragHint("Release to cancel");
            e.DragEffects = DragDropEffects.None; e.Handled = true;
        });
        row.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (dragToken is null) return;
            HighlightDropTarget(null); e.DragEffects = DragDropEffects.None; e.Handled = true;
        });
    }

    private bool CanDropOnAvailable(int position) => draggedSlot >= 0
        && (position < 0 || position < availableHeads.Length && !machine[availableHeads[position]].IsNone);

    /// <summary><paramref name="head"/> &lt; 0 with <paramref name="ghost"/>: a placed virtual recipe (only from a slot).</summary>
    private void EnableFilamentDrag(Border source, int head, int fromSlot = -1, int fromAvailable = -1, Func<Control>? ghost = null)
    {
        Point? pressedAt = null;
        source.PointerPressed += (_, e) =>
        {
            if (Mode != FilamentSyncMode.Mapping || dragToken is not null || !e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
            pressedAt = e.GetPosition(source);
            e.Pointer.Capture(source);
            e.Handled = true;
        };
        source.PointerReleased += (_, e) =>
        {
            pressedAt = null;
            if (e.Pointer.Captured == source) e.Pointer.Capture(null);
        };
        source.PointerCaptureLost += (_, _) => pressedAt = null;
        source.PointerMoved += async (_, e) =>
        {
            if (Mode != FilamentSyncMode.Mapping || dragToken is not null || pressedAt is not { } start
                || !e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
            var movement = e.GetPosition(source) - start;
            if (movement.X * movement.X + movement.Y * movement.Y < 16) return;
            pressedAt = null;
            draggedHead = head;
            keyboardSlot = keyboardAvailable = -1;
            draggedSlot = fromSlot; draggedAvailable = fromAvailable;
            dragCommitted = false; dropLanding = null;
            dragToken = Guid.NewGuid().ToString("N");
            IndicateDragTargets();
            ActionDragHint("Drag to a highlighted target");
            source.Opacity = 0.6;
            // the ghost is the same print-head icon as the dragged card, semi-transparent, under the pointer
            dragGhost.Show(source, e.GetPosition(dragOverlay), head >= 0 ? NozzleCard(machine[head], physical: true) : ghost!());
            e.Pointer.Capture(null);
            e.Handled = true;
            var effect = DragDropEffects.None;
            try
            {
                var data = new DataTransfer();
                data.Add(DataTransferItem.Create(FilamentDragFormat, dragToken));
                // Avalonia owns the data transfer until the native drag completes (including Escape / outside drops).
                effect = await StartPlatformDrag(e, data, DragDropEffects.Copy);
                // A slot's filament or recipe released outside the dialog window is unassigned; the pop plays where the ghost last was
                // inside the window. Escape (the button still held) cancels with no change. Library drags keep flying back.
                if (fromSlot >= 0 && !(effect == DragDropEffects.Copy && dragCommitted) && DragReleasedOutsideWindow())
                {
                    dropLanding = Unassigned;
                    dragCommitted = DropOnAvailable(-1);
                    effect = dragCommitted ? DragDropEffects.Copy : effect;
                }
            }
            finally
            {
                dragToken = null;
                draggedHead = -1; draggedSlot = -1; draggedAvailable = -1;
                source.Opacity = 1;
                FinishGhost(effect == DragDropEffects.Copy && dragCommitted, fromSlot >= 0);
                HighlightDropTarget(null);
                RestoreDragTargets();
                IdleDragHint();
            }
        };
    }

    /// <summary>Not placed: the ghost flies back. Placed from a library: it flies into its slot. Taken off a slot: a bubble pop. Other
    /// moves: it just ends. The mapping is committed before; the animation never holds the next drag.</summary>
    private void FinishGhost(bool committed, bool fromSlot)
    {
        if (!committed) dragGhost.ReturnHome();
        else if (dropLanding == Unassigned) dragGhost.Pop();
        else if (!fromSlot && dropLanding is { } slot && SlotTile(slot) is { } tile) dragGhost.FlyInto(tile);
        else dragGhost.Remove();
        dropLanding = null;
    }

    private Rect? SlotTile(int slot)
    {
        Window.UpdateLayout();
        var name = "FilamentSyncBox_" + (slot + 1).ToString(CultureInfo.InvariantCulture);
        var tile = cards.GetLogicalDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name);
        return tile?.TranslatePoint(default, dragOverlay) is { } at ? new Rect(at, tile.Bounds.Size) : null;
    }

    private bool TryDraggedHead(DragEventArgs e, out int head)
    {
        head = draggedHead;
        // Only this dialog's active drag is accepted; an external payload cannot supply a colour or a head index.
        return Mode == FilamentSyncMode.Mapping && dragToken is not null
            && (DraggingRecipe || head >= 0 && head < machine.Count && !machine[head].IsNone)
            && e.DataTransfer.TryGetValue(FilamentDragFormat) == dragToken;
    }

    private bool DraggingRecipe => draggedHead < 0 && draggedSlot >= 0 && recipeAssignments.ContainsKey(draggedSlot + 1);

    private void EnableFilamentDrop(Border target, int slot)
    {
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DragEnterEvent, DragOver);
        target.AddHandler(DragDrop.DragOverEvent, DragOver);
        target.AddHandler(DragDrop.DragLeaveEvent, (_, _) => { if (dropTarget == target) HighlightDropTarget(null); });
        target.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (e.DataTransfer.TryGetValue(RecipeDragFormat) is not null) return;
            var valid = TryDraggedHead(e, out var head);
            HighlightDropTarget(null);
            dropLanding = slot;
            dragCommitted = valid && DropOnSlot(slot);
            e.DragEffects = dragCommitted ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        void DragOver(object? sender, DragEventArgs e)
        {
            if (e.DataTransfer.TryGetValue(RecipeDragFormat) is not null) return;
            var valid = TryDraggedHead(e, out _);
            ActionDragHint(valid ? draggedAvailable >= 0 || chosen[slot].IsNone ? "Drop to assign filament" : "Drop to swap filaments" : "Release to cancel");
            HighlightDropTarget(valid ? target : null);
            e.DragEffects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void HighlightDropTarget(Border? target)
    {
        if (dropTarget == target) return;
        if (dropTarget is not null) { dropTarget.BorderBrush = dropOriginalBrush; dropTarget.BorderThickness = dropOriginalThickness; }
        dropTarget = target;
        if (target is not null) { dropOriginalBrush = target.BorderBrush; dropOriginalThickness = target.BorderThickness; target.BorderBrush = Accent; target.BorderThickness = new Thickness(2); }
    }

    private void IndicateDragTargets()
    {
        foreach (var target in cards.Children.OfType<Border>().Concat(draggedSlot >= 0
                ? availableItems.Children.OfType<Border>().Where((_, p) => !machine[availableHeads[p]].IsNone) : Enumerable.Empty<Border>())
            .Concat(draggedSlot >= 0 ? new[] { availablePanel } : Array.Empty<Border>())
            .Concat(DraggingRecipe && virtualLibrary is not null ? new[] { virtualLibrary } : Array.Empty<Border>()))
        { dragTargetBrushes[target] = target.BorderBrush; target.BorderBrush = ShellStyles.Accent; }
    }
    private void RestoreDragTargets()
    {
        foreach (var (target, brush) in dragTargetBrushes) target.BorderBrush = brush;
        dragTargetBrushes.Clear();
    }
    private void ActionDragHint(string key)
    {
        dragHint.Text = LocalText.Get(key); dragHint.Foreground = key == "Release to cancel" ? HintInk : Accent;
        // "Release to unassign" also shows at the ghost, wherever the pointer is.
        dragGhost.Caption(key == UnassignHint ? LocalText.Get(key) : null);
    }
    private void IdleDragHint()
    {
        if (change is not null)
        {
            var problem = Enumerable.Range(0, chosen.Length).Select(HeadProblem).FirstOrDefault(p => p is not null);
            dragHint.Text = problem ?? LocalText.Get("Drag a nozzle onto a color. Drag a color out of its row to go back to the nozzle it prints with.");
            dragHint.Foreground = problem is null ? HintInk : ThemePalette.Brush("#C06000");
            return;
        }
        var missing = Enumerable.Range(0, chosen.Length).Count(i => !recipeAssignments.ContainsKey(i + 1) && chosen[i].IsNone);
        dragHint.Text = missing > 0 ? LocalText.Get("Unassigned slots: %1%. Assign every slot before syncing.").Replace("%1%", missing.ToString(CultureInfo.InvariantCulture))
            : LocalText.Get("Drag a filament onto a slot to assign it. Drag a slot out of the source row to unassign.");
        ToolTip.SetTip(dragHint, LocalText.Get(DragInstructions));
        dragHint.Foreground = missing > 0 ? ThemePalette.Brush("#C06000") : HintInk;
    }

    private Button Segment(string name, string text)
    {
        var button = new Button { Name = name, Content = text, MinWidth = 80, Height = 28, MinHeight = 28, Padding = new Thickness(6, 2), CornerRadius = new CornerRadius(4),
            FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        button.Classes.Add("tool");
        return button;
    }

    private static void Style(Button segment, bool selected)
    {
        segment.Background = selected ? Accent : Brushes.Transparent;
        segment.Foreground = selected ? Brush.Parse("#FEFEFE") : ToggleInk;
        segment.CornerRadius = new CornerRadius(4);
    }

    private Button Arrow(string name, string icon, int step)
    {
        var button = new Button { Name = name, Content = ShellStyles.Icon(icon, 20), Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = request.Plates.Count > 1 };
        button.Classes.Add("tool");
        button.Click += (_, _) => { if (request.Plates.Count > 1) plateBox.SelectedIndex = (plate + step + request.Plates.Count) % request.Plates.Count; };
        return button;
    }

    private static Border PreviewFrame(Image image, double size) => new()
    {
        Width = size, Height = size, Background = PreviewBg, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 4, 0, 0), ClipToBounds = true, Child = image,
    };

    /// <summary>Plate switch: the plate's render, then both previews.</summary>
    private void ShowPlate(int index)
    {
        plate = index;
        if (plateBox.SelectedIndex != index) plateBox.SelectedIndex = index;
        var render = request.Plates[index].Render;
        PreviewTask = Load();
        async Task Load()
        {
            FilamentSlotRaster? next;
            try { next = await render(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OutOfMemoryException) { next = null; }
            if (plate != index) return;
            raster = next;
            var design = BeforePalette();
            (IReadOnlyList<(double Below, IReadOnlyList<string> Colours)> Below, IReadOnlyList<string> Above)? bands = change is null ? null : Bands(withEdit: false);
            var original = next is null ? null : await Task.Run(() => FilamentSyncPreview.Colourize(next, bands?.Above ?? design, design, bands?.Below));
            if (plate != index || !ReferenceEquals(raster, next)) return;
            originalImage.Source = next is null || original is null ? null : Bitmap(original, next.Size);
            await Recolour();
        }
    }

    /// <summary>The right preview in the mapped colours. A drop must not hold the UI thread, so the thumbnail is coloured on the
    /// thread pool and only the finished picture is swapped in; a later change supersedes a pending one (a stale picture is never
    /// shown). <see cref="PreviewTask"/> is the latest.</summary>
    private Task Recolour()
    {
        var palette = MappedPalette();
        MappedColoursChanged?.Invoke(palette);
        var version = ++recolourVersion;
        var fallback = BeforePalette();
        var task = Apply();
        PreviewTask = task;
        return task;
        async Task Apply()
        {
            var key = mixedPreviewKey;
            await UpdateMixedPreview();
            if (version != recolourVersion) return;
            if (mixedPreviewKey != key) { palette = MappedPalette(); MappedColoursChanged?.Invoke(palette); }
            if (raster is not { } source) { mappedImage.Source = null; return; }
            (IReadOnlyList<(double Below, IReadOnlyList<string> Colours)> Below, IReadOnlyList<string> Above)? bands = change is null ? null : Bands(withEdit: true);
            var bgra = await Task.Run(() => FilamentSyncPreview.Colourize(source, bands?.Above ?? palette, fallback, bands?.Below));
            if (version != recolourVersion || !ReferenceEquals(source, raster)) return;
            mappedImage.Source = Bitmap(bgra, source.Size);
        }
    }

    private int recolourVersion;

    private IReadOnlyList<string> MappedPalette() => WithProjectRecipes(PhysicalPalette(),
        Mode == FilamentSyncMode.Mapping && recipeAssignments.Count == 0 && MixedPreviewKey() == mixedPreviewKey ? mixedPreview : null);

    private IReadOnlyList<string> PhysicalPalette()
    {
        if (change is not null) return HeadPalette(chosen);
        if (Mode == FilamentSyncMode.Mapping && recipeAssignments.Count > 0)
            return request.Design.Select((d, i) => recipeAssignments.TryGetValue(i + 1, out var id)
                ? request.MixedRecipes?.FirstOrDefault(r => r.VirtualId == id)?.DisplayColor ?? d.Colour : chosen[i].Colour).ToArray();
        if (Mode == FilamentSyncMode.Mapping) return chosen.Select(c => c.Colour).ToArray();
        var slots = FilamentSyncService.OverwriteSlots(request.Design.Count, machine);
        var remap = FilamentSyncService.OverwriteRemap(request.Design.Count, machine);
        if (remap is null) return request.Design.Select(d => d.Colour).ToArray();
        return Enumerable.Range(1, request.Design.Count).Select(k => remap[k] >= 1 && remap[k] <= slots.Count ? slots[remap[k] - 1].Colour : request.Design[k - 1].Colour).ToArray();
    }

    /// <summary>The "before" colours: the project slots, then each project recipe at its virtual number (index = number - 1).</summary>
    private string[] BeforePalette() => change is not null ? HeadPalette(StartMapping()) : WithProjectRecipes(request.Design.Select(d => d.Colour).ToArray(), null).ToArray();

    /// <summary><paramref name="physical"/> extended to the project's recipe numbers: a recipe takes <paramref name="mixed"/>'s colour when
    /// given, else its own; gaps stay empty (no colour).</summary>
    private IReadOnlyList<string> WithProjectRecipes(IReadOnlyList<string> physical, IReadOnlyDictionary<int, string>? mixed)
    {
        if (request.ProjectRecipes is not { Count: > 0 } recipes) return physical;
        var palette = new string[Math.Max(physical.Count, recipes.Max(r => r.VirtualId))];
        for (var i = 0; i < palette.Length; i++) palette[i] = i < physical.Count ? physical[i] : "";
        foreach (var recipe in recipes)
            if (recipe.VirtualId > physical.Count)
                palette[recipe.VirtualId - 1] = mixed?.GetValueOrDefault(recipe.VirtualId) ?? recipe.DisplayColor;
        return palette;
    }

    // The original's mapped preview recomputes the recipe colours from the new physical colours (SyncFilamentColorDialog.cpp
    // 671-698); here the engine estimates them for the chosen nozzles, the latest estimate kept with the mapping it was made for.
    private IReadOnlyDictionary<int, string>? mixedPreview;
    private string? mixedPreviewKey;
    private string MixedPreviewKey() => string.Join(";", chosen.Select(c => c.Colour + "/" + c.Type));

    private async Task UpdateMixedPreview()
    {
        if (request.MixedPreview is not { } estimate || Mode != FilamentSyncMode.Mapping || recipeAssignments.Count > 0 || chosen.Any(c => c.IsNone)) return;
        var key = MixedPreviewKey();
        if (key == mixedPreviewKey) return;
        IReadOnlyDictionary<int, string>? colours;
        try { colours = await estimate(chosen.Select(c => c.Colour).ToArray(), chosen.Select(c => c.Type).ToArray()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException) { colours = null; }
        if (colours is null || key != MixedPreviewKey()) return;
        mixedPreview = colours; mixedPreviewKey = key;
    }

    private static WriteableBitmap Bitmap(byte[] bgra, int size)
    {
        var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var locked = bitmap.Lock();
        for (var y = 0; y < size; y++)
            System.Runtime.InteropServices.Marshal.Copy(bgra, y * size * 4, locked.Address + y * locked.RowBytes, size * 4);
        return bitmap;
    }

    private static Color Colour(string hex)
    {
        var (r, g, b) = FilamentSyncAlgorithm.MainColour(hex);
        return Color.FromRgb(r, g, b);
    }
}
