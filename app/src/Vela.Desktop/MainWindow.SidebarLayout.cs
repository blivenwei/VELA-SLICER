using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Localization;
namespace Vela.Desktop;

// Sidebar layout: foldable section titles, the process pages' option groups and the settings visibility mode.
public sealed partial class MainWindow
{
    internal const string PrinterSection = "Printer", FilamentSection = "Filament", ProcessSection = "Process";
    internal const string CycleModeText = "Cycle settings visibility";
    internal static readonly string[] ModeTexts = ["Simple settings", "Advanced settings", "Expert settings"];

    // ---- foldable sections ----

    // Not saved: every start shows the sections open.
    private readonly HashSet<string> collapsedSections = new(StringComparer.Ordinal);
    internal bool IsSectionCollapsed(string section) => collapsedSections.Contains(section);
    private readonly Dictionary<string, Action> sectionExpanders = new(StringComparer.Ordinal);
    internal void ExpandSection(string section) { if (collapsedSections.Contains(section) && sectionExpanders.TryGetValue(section, out var expand)) expand(); }

    /// <summary>A left click on a section title folds or unfolds it; the area from the first title button rightwards is excluded,
    /// so a click on or between the buttons never folds. The process title folds too, which the original's does not.</summary>
    internal static string SectionHeaderName(string section) => "SectionHeader_" + section;

    // Shared by every section's fold arrow (parsing per section showed in a tab's opening). Parsed on first use, not in the type
    // initializer: parsing needs the platform, which a host (the headless test app) may not have started yet.
    private static Geometry? foldCollapsedGlyph, foldExpandedGlyph;
    private static Geometry FoldCollapsedGlyph => foldCollapsedGlyph ??= Geometry.Parse("M0,0 L5,5 L10,0");
    private static Geometry FoldExpandedGlyph => foldExpandedGlyph ??= Geometry.Parse("M0,5 L5,0 L10,5");
    private void MakeCollapsible(Panel header, Control? buttons, string section, IReadOnlyList<Control> content)
    {
        header.Cursor = new Cursor(StandardCursorType.Hand);
        var fold = new Button { Name = "SectionFold_" + section, MinWidth = 28, MinHeight = 28,
            Padding = new Thickness(3), VerticalAlignment = VerticalAlignment.Center };
        fold.Classes.Add("tool");
        localized.Bind(fold, "Collapse or expand section", LocalizedTarget.Tooltip);
        void Apply()
        {
            var collapsed = collapsedSections.Contains(section);
            foreach (var control in content) control.IsVisible = !collapsed;
            fold.Content = new Avalonia.Controls.Shapes.Path { Data = collapsed ? FoldCollapsedGlyph : FoldExpandedGlyph,
                Width = 10, Height = 5, Stroke = ShellStyles.MutedInk, StrokeThickness = 1.5 };
        }
        void Toggle() { if (!collapsedSections.Remove(section)) collapsedSections.Add(section); Apply(); }
        sectionExpanders[section] = () => { if (collapsedSections.Remove(section)) Apply(); };
        if (buttons is Panel actions && section != FilamentSection) actions.Children.Add(fold);
        fold.Click += (_, _) => Toggle();
        Apply();
        header.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || SidebarCardWasDragged) return;
            if (buttons is { IsVisible: true } && e.GetPosition(buttons).X >= 0) return;
            Toggle();
        };
    }

    // ---- settings visibility mode ----

    /// <summary>Test seam: where the mode is kept. Default: preferences.json in the user data directory (app.user_mode).</summary>
    internal UserModePreferenceStore UserModeStore
    {
        get => userModeStore ??= new(System.IO.Path.Combine(DataRoot.Root, "preferences.json"));
        set { userModeStore = value; parameterMode = null; }
    }
    private UserModePreferenceStore? userModeStore;
    private int? parameterMode;
    /// <summary>0 simple, 1 advanced, 2 expert.</summary>
    internal int ParameterMode => parameterMode ??= UserModeStore.Load();

    // A line shows when its option mode <= the mode. "develop" options need a developer mode this sidebar does not offer.
    private static int ModeLevel(string mode) => mode switch { "simple" => 0, "advanced" => 1, "expert" => 2, _ => 3 };
    private bool Visible(OptionDefinition definition) => ModeLevel(definition.Mode) <= ParameterMode;

    internal void SetParameterMode(int mode)
    {
        mode = Math.Clamp(mode, 0, 2);
        if (mode == ParameterMode) return;
        parameterMode = mode;
        var saved = UserModeStore.Save(mode);
        if (!saved.IsSuccess) status.Text = saved.ErrorCode + ": " + saved.Message;
        RefreshScene();
    }

    // The two-part switches of the process header ("Global | Objects", "Normal | Advanced"), as high as Bambu's SwitchButton
    // (SwitchButton.cpp Rescale): the coloured part is the text plus 6 pixels high, the grey track one pixel larger on every side.
    internal const double SegmentHeight = 18, SegmentTrackHeight = 20;
    /// <summary>One device pixel at every scaling from 100 to 200 %, after layout rounding.</summary>
    private static readonly Thickness SegmentGap = new(2.0 / 3);

    private static void StyleSegment(Button button, double height = SegmentHeight)
    {
        button.Classes.Add("process-segment");
        button.MinWidth = 0; button.MinHeight = 0; button.Height = height; button.FontSize = 12; button.Padding = new Thickness(6, 0);
        button.VerticalContentAlignment = VerticalAlignment.Center; button.CornerRadius = new CornerRadius(height / 2);
    }

    /// <summary>The grey track around two segments; the indicator in it marks the selected one.</summary>
    private static (Border Track, SelectionIndicator Indicator) SegmentTrack(params Button[] segments)
    {
        var surface = new Panel { HorizontalAlignment = HorizontalAlignment.Left };
        var indicator = new SelectionIndicator(surface, ShellStyles.PrimaryButton, liquid: true, inset: 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        buttons.Children.AddRange(segments);
        surface.Children.Add(indicator); surface.Children.Add(buttons);
        return (new Border { Child = surface, Background = ThemePalette.Brush("#EEEEEE"), CornerRadius = new CornerRadius(SegmentTrackHeight / 2),
            Padding = SegmentGap, VerticalAlignment = VerticalAlignment.Center }, indicator);
    }

    /// <summary>Normal/advanced stay as they were; the highest level is a separate explicit action instead of a hidden third switch
    /// position.</summary>
    private Control CreateParameterModeSwitch()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center, Name = "ParameterModeSwitch" };
        var buttons = new Button[2];
        for (var i = 0; i < 2; i++)
        {
            var target = i;
            var button = TextButton(i == 0 ? "Normal" : "Advanced", () =>
            { SetParameterMode(target); return Task.CompletedTask; });
            button.Name = "ParameterMode_" + i;
            StyleSegment(button);
            button.Background = Brushes.Transparent;
            button.Foreground = ParameterMode == i ? Brushes.White : ShellStyles.MutedInk;
            ToolTip.SetTip(button, LocalText.Get(ModeTexts[i]));
            Avalonia.Automation.AutomationProperties.SetItemStatus(button, ParameterMode == i ? "selected" : "");
            buttons[i] = button;
        }
        var (track, indicator) = SegmentTrack(buttons);
        indicator.Select(ParameterMode < 2 ? buttons[ParameterMode] : null);
        panel.Children.Add(track);
        var all = TextButton("Show all", () => { SetParameterMode(2); return Task.CompletedTask; });
        all.Name = "ParameterMode_2"; StyleSegment(all, SegmentTrackHeight);
        all.Background = ParameterMode == 2 ? ShellStyles.PrimaryButton : Brushes.Transparent;
        all.Foreground = ParameterMode == 2 ? Brushes.White : ShellStyles.MutedInk;
        all.BorderThickness = new Thickness(1); all.BorderBrush = ParameterMode == 2 ? ShellStyles.PrimaryButton : ShellStyles.Outline;
        ToolTip.SetTip(all, LocalText.Get(ModeTexts[2]));
        Avalonia.Automation.AutomationProperties.SetItemStatus(all, ParameterMode == 2 ? "selected" : "");
        panel.Children.Add(all);
        return panel;
    }

    // ---- process pages ----

    private void AddLazyParameterPages(TabControl tabs, SceneSnapshot snapshot, JsonElement? baseline, bool objects = false)
    {
        // Object settings are built with a temporary inherited JsonDocument; deferred editors own their JSON, so a later visit never
        // uses a disposed one.
        var ownedBaseline = baseline?.Clone();
        var target = processParameterTarget;
        var objectConfig = objectParameterConfiguration;
        var pending = new Dictionary<TabItem, Action>();
        foreach (var page in ParameterPages)
        {
            var enabled = page.Groups.SelectMany(g => g.Lines).Any(line => line.Keys is [var only] && (only == LaneTowerRowKey || IsSwitchRowKey(only))
                ? target is null : ResolveParameterKeys(line.Keys).Length > 0);
            if (objects && !enabled) continue;
            var values = new StackPanel { Spacing = 2, Margin = objects ? default : new Thickness(0, 0, 0, 12), Name = "ParameterPage_" + page.Title };
            var tab = localized.Bind(new TabItem { Content = values, IsEnabled = enabled }, page.Title, LocalizedTarget.Header);
            pending.Add(tab, () =>
            {
                var previousTarget = processParameterTarget;
                var previousConfig = objectParameterConfiguration;
                try
                {
                    processParameterTarget = target; objectParameterConfiguration = objectConfig;
                    AddParameterPage(values, page, snapshot, ownedBaseline);
                }
                finally { processParameterTarget = previousTarget; objectParameterConfiguration = previousConfig; }
            });
            tabs.Items.Add(tab);
        }
        AttachLazyTabs(tabs, pending, selectedParameterTab, index => selectedParameterTab = index);
    }

    /// <summary>Selects the remembered tab (or the first enabled one), builds a tab's rows when first shown and remembers the user's pick.</summary>
    private void AttachLazyTabs(TabControl tabs, Dictionary<TabItem, Action> pending, int selected, Action<int> remember)
    {
        void PopulateSelected()
        {
            if (tabs.SelectedItem is TabItem { IsEnabled: true } current && pending.Remove(current, out var populate)) populate();
        }
        if (selected < tabs.ItemCount && tabs.Items[selected] is TabItem { IsEnabled: true }) tabs.SelectedIndex = selected;
        else tabs.SelectedItem = tabs.Items.OfType<TabItem>().FirstOrDefault(t => t.IsEnabled);
        PopulateSelected();
        tabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, tabs)) return;
            PopulateSelected();
            if (!rebuildingSidebar && tabs.SelectedIndex >= 0) remember(tabs.SelectedIndex);
        };
    }

    /// <summary>One tab: every option group with a visible line gets its icon title and rows; a group with all lines hidden is left out.</summary>
    private void AddParameterPage(StackPanel content, ParameterPage page, SceneSnapshot snapshot, JsonElement? baseline)
    {
        foreach (var group in page.Groups)
        {
            var rows = new StackPanel { Spacing = 0 };
            foreach (var line in group.Lines)
            {
                var before = rows.Children.Count;
                AddParameterRows(rows, page.Title, line.Keys, snapshot, baseline);
                // A multi-option line: its label above its options.
                if (line.Label is { } caption && rows.Children.Count > before)
                    rows.Children.Insert(before, localized.Bind(new TextBlock { Name = "ParameterLine_" + line.Keys[0], Margin = new Thickness(12, 6, 12, 0),
                        Foreground = ThemePalette.Brush("#6B6B6B"), FontSize = ShellStyles.SidebarFontSize }, caption, LocalizedTarget.Text));
            }
            if (rows.Children.Count == 0) continue;
            var title = ParameterGroupTitle(group);
            content.Children.Add(title);
            content.Children.Add(rows);
            // A group of U1 switch rows only shows its title only while one of them is shown.
            if (group.Lines.All(line => line.Keys is [var only] && IsSwitchRowKey(only))) FollowRowVisibility(title, rows);
        }
    }

    private Control ParameterGroupTitle(ParameterGroup group)
    {
        var title = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), Margin = new Thickness(0, 8, 0, 4), Name = "ParameterGroup_" + group.LixLine };
        var icon = ShellStyles.Icon(group.Icon, 16); icon.Margin = new Thickness(0, 0, 8, 0); title.Children.Add(icon);
        AddAt(title, localized.Bind(new TextBlock { FontWeight = FontWeight.SemiBold, FontSize = ShellStyles.SidebarTitleFontSize, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.Ink }, group.Title, LocalizedTarget.Text), column: 1);
        AddAt(title, new Border { Height = 1, Background = ShellStyles.Outline, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }, column: 2);
        return title;
    }
}
