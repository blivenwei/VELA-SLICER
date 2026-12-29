using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop;

// Lix "Arrange" in the Prepare view: the toolbar item opens the arrange options (spacing 0 = auto, auto rotate, multiple materials on
// one plate, align to Y axis off while auto rotate is on); spacing and rotation are kept per print sequence, multiple materials once.
// A arranges all objects, Shift+A the plate, not while a text box has the keyboard or the painting tool is on. The result shows in the
// status line and names what did not fit.
public sealed partial class MainWindow
{
    internal const string NotArrangedText = "Not arranged: {0}";
    internal const string TooTallText = "Taller than the printer can print, not arranged: {0}";
    /// <summary>Test seam: the arrange command (default EditorSession.ArrangeAsync).</summary>
    internal Func<ArrangeOptions, Task<KernelResult<ArrangeOutcome>>>? Arranger { get; set; }
    /// <summary>Test seam: the preferences file of the arrange settings. Default: preferences.json in the user data directory.</summary>
    internal ArrangePreferenceStore ArrangeStore { get; set; } = new(Path.Combine(DataRoot.Root, "preferences.json"));
    internal Task? ArrangeOperation { get; private set; }
    internal Border ArrangeOptionsPanel { get; private set; } = null!;
    internal bool ArrangeOptionsOpen => arrangePopup?.IsOpen == true;
    private Button? arrangeButton;
    private Popup? arrangePopup;
    private TextBox? arrangeSpacing;
    private Slider? arrangeSpacingSlider;
    private bool arrangeSpacingSync;
    private CheckBox? arrangeRotation, arrangeMultiMaterials, arrangeAlignY;
    private bool? arrangeAlignOverride;   // Lix keeps align to Y axis for the session; null = the printer's default
    private bool arrangeLoading;

    private Control CreateArrangeButton(Panel host)
    {
        arrangeButton = Tool("toolbar_arrange", "Arrange", size: 32);
        arrangeButton.Name = "ArrangeButton";
        ToolTip.SetTip(arrangeButton, ArrangeTooltip());
        arrangeButton.Click += (_, _) => { if (arrangePopup!.IsOpen) arrangePopup.IsOpen = false; else OpenArrangeOptions(); };
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(12), MinWidth = 300 };
        var spacingRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        spacingRow.Children.Add(localized.Bind(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) }, "Spacing", LocalizedTarget.Text));
        // As Lix: 0..100 mm slider plus a precise numeric value; 0 means auto. Saved values above 100 mm keep their range instead of
        // changing when the popup opens.
        arrangeSpacingSlider = new Slider { Name = "ArrangeSpacingSlider", Minimum = 0, Maximum = 100,
            SmallChange = .05, LargeChange = 1, TickFrequency = .05, IsSnapToTickEnabled = true,
            MinWidth = 110, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        arrangeSpacing = new TextBox { Name = "ArrangeSpacing", Width = 64, HorizontalAlignment = HorizontalAlignment.Right };
        arrangeSpacingSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || arrangeLoading || arrangeSpacingSync) return;
            arrangeSpacingSync = true;
            try { arrangeSpacing.Text = arrangeSpacingSlider.Value.ToString("0.00", CultureInfo.InvariantCulture); }
            finally { arrangeSpacingSync = false; }
            CommitArrangeSpacing();   // Lix stores every slider step.
        };
        arrangeSpacing.TextChanged += (_, _) => SyncArrangeSpacingSlider();
        // Numeric edits are stored when committed (Enter, leaving the box, Arrange, closing the options).
        arrangeSpacing.LostFocus += (_, _) => CommitArrangeSpacing();
        arrangeSpacing.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; CommitArrangeSpacing(); } };
        AddAt(spacingRow, arrangeSpacingSlider, column: 1);
        AddAt(spacingRow, arrangeSpacing, column: 2);
        panel.Children.Add(spacingRow);
        panel.Children.Add(localized.Bind(new TextBlock { Foreground = ThemePalette.Brush("#6B6B6B") }, "0 means auto spacing.", LocalizedTarget.Text));
        panel.Children.Add(new Separator());
        CheckBox Option(string name, string source)
        {
            var box = localized.Bind(new CheckBox { Name = name }, source, LocalizedTarget.Content);
            box.IsCheckedChanged += (_, _) => { if (!arrangeLoading) OnArrangeOptionChanged(box); };
            panel.Children.Add(box); return box;
        }
        arrangeRotation = Option("ArrangeRotation", "Auto rotate for arrangement");
        arrangeMultiMaterials = Option("ArrangeMultiMaterials", "Allow multiple materials on same plate");
        arrangeAlignY = Option("ArrangeAlignY", "Align to Y axis");
        panel.Children.Add(new Separator());
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var current = TextButton("Arrange current plate", () => { CommitArrangeSpacing(); arrangePopup!.IsOpen = false; return ArrangeOperation = RunArrangeAsync(ArrangeScope.Plate); });
        current.Name = "ArrangeOptionsArrangeCurrent";
        var arrange = TextButton("Arrange all plates", () => { CommitArrangeSpacing(); arrangePopup!.IsOpen = false; return ArrangeOperation = RunArrangeAsync(ArrangeScope.All); });
        arrange.Name = "ArrangeOptionsArrange";
        localized.Bind(arrange, "Arranging all plates may move objects between plates.", LocalizedTarget.Tooltip);
        var reset = TextButton("Reset", () => { ResetArrangeSettings(); return Task.CompletedTask; });
        reset.Name = "ArrangeOptionsReset";
        buttons.Children.Add(current); buttons.Children.Add(arrange); buttons.Children.Add(reset);
        panel.Children.Add(buttons);
        ArrangeOptionsPanel = new Border { Name = "ArrangeOptions", Child = panel, Background = ShellStyles.Surface, BorderBrush = ThemePalette.Brush("#DCDCDC"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
        arrangePopup = new Popup { PlacementTarget = arrangeButton, Placement = PlacementMode.BottomEdgeAlignedLeft, IsLightDismissEnabled = true,
            Child = ArrangeOptionsPanel };
        arrangePopup.Closed += (_, _) => CommitArrangeSpacing();
        host.Children.Add(arrangePopup);
        return arrangeButton;
    }

    private static string ArrangeTooltip() =>
        LocalText.Get("Arrange all objects") + " [A]\n" + LocalText.Get("Arrange objects on selected plates") + " [Shift+A]";

    private bool ArrangeSequential() => configuration.ValueKind == JsonValueKind.Object && configuration.TryGetProperty("print_sequence", out var value)
        && value.ValueKind == JsonValueKind.String && value.GetString() == "by object";
    // As Lix: align to Y axis is the default on i3 printers.
    private bool ArrangeAlignDefault() => configuration.ValueKind == JsonValueKind.Object && configuration.TryGetProperty("printer_structure", out var value)
        && value.ValueKind == JsonValueKind.String && value.GetString() == "i3";

    private void OpenArrangeOptions()
    {
        if (!CloseOtherModelTools(ModelToolOwner.Arrange, OpenArrangeOptions)) return;
        LoadArrangeSettings();
        arrangePopup!.IsOpen = true;
    }

    private void LoadArrangeSettings()
    {
        var (spacing, rotation, multi) = ArrangeStore.Load(ArrangeSequential());
        arrangeLoading = true;
        try
        {
            arrangeSpacing!.Text = spacing.ToString("0.00##############", CultureInfo.InvariantCulture);
            arrangeRotation!.IsChecked = rotation; arrangeMultiMaterials!.IsChecked = multi;
            arrangeAlignY!.IsEnabled = !rotation;
            arrangeAlignY.IsChecked = !rotation && (arrangeAlignOverride ?? ArrangeAlignDefault());
        }
        finally { arrangeLoading = false; }
    }

    private double? ParseSpacing() =>
        double.TryParse(arrangeSpacing?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? Math.Clamp(value, 0, ArrangeProtocol.MaximumSpacing) : null;

    private void SyncArrangeSpacingSlider()
    {
        if (arrangeSpacingSync || arrangeSpacingSlider is null || ParseSpacing() is not { } spacing) return;
        arrangeSpacingSync = true;
        try { arrangeSpacingSlider.Value = Math.Clamp(spacing, 0, 100); }
        finally { arrangeSpacingSync = false; }
    }

    private void CommitArrangeSpacing()
    {
        if (arrangeLoading || ParseSpacing() is not { } spacing) return;
        if (spacing != ArrangeStore.Load(ArrangeSequential()).Spacing) StoreArrangeSettings();
    }

    private void OnArrangeOptionChanged(CheckBox box)
    {
        if (box == arrangeAlignY) { arrangeAlignOverride = arrangeAlignY!.IsChecked == true; return; }
        if (box == arrangeRotation)
        {
            // As Lix: with auto rotation, align to Y axis is off and greyed out.
            var rotation = arrangeRotation!.IsChecked == true;
            arrangeLoading = true;
            try { if (rotation) { arrangeAlignY!.IsChecked = false; arrangeAlignOverride = false; } arrangeAlignY!.IsEnabled = !rotation; }
            finally { arrangeLoading = false; }
        }
        StoreArrangeSettings();
    }

    private void StoreArrangeSettings()
    {
        var stored = ArrangeStore.Save(ArrangeSequential(), ParseSpacing() ?? 0, arrangeRotation!.IsChecked == true, arrangeMultiMaterials!.IsChecked == true);
        if (!stored.IsSuccess) status.Text = stored.ErrorCode + ": " + stored.Message;
    }

    private void ResetArrangeSettings()
    {
        var reset = ArrangeStore.Reset(ArrangeSequential());
        if (!reset.IsSuccess) status.Text = reset.ErrorCode + ": " + reset.Message;
        arrangeAlignOverride = null;
        LoadArrangeSettings();
    }

    // The settings the next arrangement uses: the open options as shown, else the stored ones.
    private ArrangeOptions CurrentArrangeOptions(ArrangeScope scope)
    {
        var (spacing, rotation, multi) = ArrangeStore.Load(ArrangeSequential());
        if (ArrangeOptionsOpen) { spacing = ParseSpacing() ?? spacing; rotation = arrangeRotation!.IsChecked == true; multi = arrangeMultiMaterials!.IsChecked == true; }
        return new(scope, spacing, rotation, multi, !rotation && (arrangeAlignOverride ?? ArrangeAlignDefault()));
    }

    // Complete projects arrange through project-arrange (EditorSession.ArrangeProjectAsync), so they are not excluded here.
    private bool ArrangeAvailable() => !busy && !closing && !CutToolActive && SceneHasModel() && EngineReason(ArrangeProtocol.Command, ProjectWorkflowProtocol.ArrangeCommand) is null;

    private void RefreshArrangeAvailability()
    {
        if (arrangeButton is null) return;
        arrangeButton.IsEnabled = ArrangeAvailable();
        // Lix explains a disabled plate action in its tooltip; arranging a multi-plate scene comes with the plate rules.
        ToolTip.SetTip(arrangeButton, ArrangeTooltip());
        if (!arrangeButton.IsEnabled && arrangePopup is not null) arrangePopup.IsOpen = false;
    }

    /// <summary>A / Shift+A in the Prepare view, unless a text box has the keyboard or the painting tool is on.</summary>
    private bool TryHandleArrangeKey(KeyEventArgs e)
    {
        if (e.Key != Key.A || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return false;
        if (IsPreviewMode || PaintModeActive || e.Source is TextBox || DialogOwner.FocusManager?.GetFocusedElement() is TextBox) return false;
        e.Handled = true;
        if (ArrangeAvailable()) ArrangeOperation = RunArrangeAsync(e.KeyModifiers == KeyModifiers.Shift ? ArrangeScope.Plate : ArrangeScope.All);
        return true;
    }

    /// <summary>Tests: arrange everything as the toolbar button does.</summary>
    internal Task RunArrangeForTestAsync() => RunArrangeAsync(ArrangeScope.All);

    private async Task RunArrangeAsync(ArrangeScope scope, int plate = -1)
    {
        if (!ArrangeAvailable()) return;
        // Arrange starts from the positions shown.
        if (SceneSettling && (!(await FlushTransformsAsync()).IsSuccess || !ArrangeAvailable())) return;
        var options = CurrentArrangeOptions(scope) with { Plate = plate };
        busy = true; UpdateAvailability();
        var plateNumber = (plate >= 0 ? plate : editor.ActivePlateIndex) + 1;
        arrangeProgressScope = WorkspaceTabTitle + " · " + (scope == ArrangeScope.All
            ? LocalText.Get("All plates")
            : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Plate {0}"), plateNumber));
        arrangeProgressRunning = true; WorkspaceTaskFailed = false; workspaceTaskProgress = 0;
        BeginPlateProgress(arrangeProgressScope + " · " + LocalText.Get("Computing arrangement"));
        SetArrangeProgressPhase("Computing arrangement");
        if (IsPresentationActive) status.Text = workspaceTaskStatus;
        KernelResult<ArrangeOutcome> result;
        try { result = await (Arranger ?? (o => editor.ArrangeAsync(o)))(options); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        if (closing) { arrangeProgressRunning = false; EndPlateProgress(); busy = false; return; }
        if (result.IsSuccess && result.Value is { } outcome)
        {
            SetArrangeProgressPhase("Applying arrangement");
            await PrepareSceneRefreshAsync();   // still busy: nothing else changes the scene meanwhile
            if (closing) { arrangeProgressRunning = false; EndPlateProgress(); busy = false; return; }
            busy = false;
            ApplySceneChange();
            await FinishArrangeProgressAsync();
            workspaceTaskStatus = arrangeProgressScope + " · " + ArrangeStatus(scope, outcome);
            if (IsPresentationActive) status.Text = workspaceTaskStatus;
        }
        else
        {
            arrangeProgressRunning = false; EndPlateProgress();
            busy = false;
            WorkspaceTaskFailed = result.ErrorCode != ErrorCode.Cancelled;
            workspaceTaskProgress = 0;
            workspaceTaskStatus = arrangeProgressScope + " · " + OperationFailureText.Line(SceneOperation.Arrange, result.ErrorCode, result.Message);
            if (IsPresentationActive)
            {
                status.Text = workspaceTaskStatus;
                await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Arrange);
            }
        }
        busy = false;
        UpdateAvailability(); NotifyWorkspaceState();
    }

    // Texts as Lix ArrangeJob (nothing to arrange, zero size, done / some items not arranged).
    internal static string ArrangeStatus(ArrangeScope scope, ArrangeOutcome outcome)
    {
        if (outcome.Selected == 0 && scope == ArrangeScope.All) return LocalText.Get("No arrangeable objects are selected.");
        var parts = new List<string>();
        var missing = outcome.Items.Where(x => x.Missing).ToArray();
        string Names(IEnumerable<ArrangedInstance> items) =>
            string.Join(", ", items.GroupBy(x => x.Name).Select(g => g.Count() > 1 ? g.Key + " × " + g.Count().ToString(CultureInfo.CurrentCulture) : g.Key));
        // Less spacing helps only where the room was short.
        var noRoom = missing.Where(x => x.Status is not ("zeroSize" or "tooTall")).ToArray();
        parts.Add(noRoom.Length == 0 ? LocalText.Get("Arranging done.")
            : LocalText.Get("Arranging complete, but some items were not able to be arranged. Reduce spacing and try again."));
        foreach (var name in missing.Where(x => x.Status == "zeroSize").Select(x => x.Name).Distinct())
            parts.Add(LocalText.Get("Object %s has zero size and can't be arranged.").Replace("%s", name, StringComparison.Ordinal));
        if (missing.Where(x => x.Status == "tooTall").ToArray() is { Length: > 0 } tall)
            parts.Add(string.Format(CultureInfo.CurrentCulture, LocalText.Get(TooTallText), Names(tall)));
        if (noRoom.Length > 0) parts.Add(string.Format(CultureInfo.CurrentCulture, LocalText.Get(NotArrangedText), Names(noRoom)));
        return string.Join(" ", parts);
    }
}
