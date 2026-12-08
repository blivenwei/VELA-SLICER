using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// Filament settings page as the official TabFilament, shown inside the filament card for one physical slot. Rows are the process
// pages' editors on the slot's columns (filament_self_index).
public sealed partial class MainWindow
{
    /// <summary>Overrides page keys, in order. Declared before the pages, which use it (static initializers run in text order).</summary>
    internal static readonly string[] FilamentOverrideKeys =
    [
        "filament_retraction_length", "filament_z_hop", "filament_z_hop_types", "filament_retract_lift_above", "filament_retract_lift_below",
        "filament_retract_lift_enforce", "filament_retraction_speed", "filament_deretraction_speed", "filament_retract_restart_extra",
        "filament_retraction_minimum_travel", "filament_retract_when_changing_layer", "filament_wipe", "filament_wipe_distance",
        "filament_retract_before_wipe", "filament_long_retractions_when_cut", "filament_retraction_distances_when_cut",
        "filament_retract_length_toolchange", "filament_retract_restart_extra_toolchange",
    ];

    internal static readonly ParameterPage[] FilamentParameterPages =
    [
        new("Filament", [
            new("Basic information", "param_information", 4145, ["filament_type", "filament_vendor", "filament_soluble", "filament_is_support",
                "required_nozzle_HRC", "default_filament_colour", "filament_diameter", "filament_density", "filament_shrink",
                "filament_shrinkage_compensation_z", "filament_cost", "temperature_vitrification", "idle_temperature",
                "filament_tower_interface_pre_extrusion_dist", "filament_tower_interface_pre_extrusion_length", "filament_tower_interface_print_temp",
                "filament_tower_ironing_area", "filament_adhesiveness_category",
                new("Recommended nozzle temperature", ["nozzle_temperature_range_low", "nozzle_temperature_range_high"])]),
            new("Flow ratio and Pressure Advance", "param_flow_ratio_and_pressure_advance", 4185, ["pellet_flow_coefficient", "filament_flow_ratio",
                "enable_pressure_advance", "pressure_advance", "adaptive_pressure_advance", "adaptive_pressure_advance_overhangs",
                "adaptive_pressure_advance_bridges", "adaptive_pressure_advance_model"]),
            new("Print chamber temperature", "param_chamber_temp", 4204, ["chamber_temperature", "activate_chamber_temp_control"]),
            new("Print temperature", "param_extruder_temp", 4211, [new("Nozzle", ["nozzle_temperature_initial_layer", "nozzle_temperature"])]),
            new("Bed temperature", "param_bed_temp", 4217, [
                new(SuperTackPlateLine, ["supertack_plate_temp_initial_layer", "supertack_plate_temp"]),
                new("Cool Plate", ["cool_plate_temp_initial_layer", "cool_plate_temp"]),
                new("Textured Cool Plate", ["textured_cool_plate_temp_initial_layer", "textured_cool_plate_temp"]),
                new("Engineering Plate", ["eng_plate_temp_initial_layer", "eng_plate_temp"]),
                new(HotPlateLine, ["hot_plate_temp_initial_layer", "hot_plate_temp"]),
                new("Textured PEI Plate", ["textured_plate_temp_initial_layer", "textured_plate_temp"]),
                new("Graphic Effect Plate", ["graphic_effect_plate_temp_initial_layer", "graphic_effect_plate_temp"])]),
            new("Volumetric speed limitation", "param_volumetric_speed", 4301, ["filament_max_volumetric_speed"]),
        ]),
        new("Cooling", [
            new("Cooling for specific layer", "param_cooling_specific_layer", 4320, ["close_fan_the_first_x_layers", "full_fan_speed_layer"]),
            new("Part cooling fan", "param_cooling_part_fan", 4324, [
                new("Min fan speed threshold", ["fan_min_speed", "fan_cooling_layer_time"]),
                new("Max fan speed threshold", ["fan_max_speed", "slow_down_layer_time"]),
                "reduce_fan_stop_start_freq", "slow_down_for_layer_cooling", "dont_slow_down_outer_wall", "slow_down_min_speed",
                "enable_overhang_bridge_fan", "overhang_fan_threshold", "overhang_fan_speed", "internal_bridge_fan_speed",
                "support_material_interface_fan_speed", "ironing_fan_speed"]),
            new("Auxiliary part cooling fan", "param_cooling_aux_fan", 4347, ["additional_cooling_fan_speed"]),
            new("Exhaust fan", "param_cooling_exhaust", 4350, ["activate_air_filtration",
                new("During print", ["during_print_exhaust_fan_speed"]), new("Complete print", ["complete_print_exhaust_fan_speed"])]),
        ]),
        new("Setting Overrides", [
            new("Retraction", "param_retraction", 3969, FilamentOverrideKeys.Select(k => (ParameterLine)k).ToArray()),
        ]),
        new("Advanced", [
            new("Filament start G-code", "param_gcode", 4370, ["filament_start_gcode"]),
            new("Filament end G-code", "param_gcode", 4381, ["filament_end_gcode"]),
        ]),
        // Notes come before the multi-material page.
        new("Notes", [
            new("Notes", "note", 4452, ["filament_notes"]),
        ]),
        new("Multimaterial", [
            new("Wipe tower parameters", "param_tower", 4394, ["filament_minimal_purge_on_wipe_tower"]),
            // single extruder multi-material tool change (all hidden, FilamentHiddenKeys).
            new("Tool change parameters with single extruder MM printers", "param_toolchange", 4397, ["filament_loading_speed_start",
                "filament_loading_speed", "filament_unloading_speed_start", "filament_unloading_speed", "filament_toolchange_delay",
                "filament_cooling_moves", "filament_cooling_initial_speed", "filament_cooling_final_speed", "filament_stamping_loading_speed",
                "filament_stamping_distance", "filament_ramming_parameters"]),
            new("Tool change parameters with multi extruder MM printers", "param_toolchange_multi_extruder", 4427, ["filament_multitool_ramming",
                "filament_multitool_ramming_volume", "filament_multitool_ramming_flow"]),
        ]),
        // "Dependencies" is not shown: compatibility is a preset property, not a slot value.
    ];

    /// <summary>Official keys this page does not show: the engine reads none of them; the single extruder multi-material group does
    /// not exist on the U1's four tool heads.</summary>
    internal static readonly IReadOnlySet<string> FilamentHiddenKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "required_nozzle_HRC", "filament_loading_speed_start", "filament_loading_speed", "filament_unloading_speed_start", "filament_unloading_speed",
        "filament_toolchange_delay", "filament_cooling_moves", "filament_cooling_initial_speed", "filament_cooling_final_speed",
        "filament_stamping_loading_speed", "filament_stamping_distance", "filament_ramming_parameters",
    };

    private static readonly HashSet<string> MultilineFilamentKeys = new(StringComparer.Ordinal)
    { "filament_start_gcode", "filament_end_gcode", "filament_notes", "adaptive_pressure_advance_model" };

    internal const string SuperTackPlateLine = "Cool Plate (SuperTack)", HotPlateLine = "Smooth PEI Plate / High Temp Plate";
    internal const string FilamentSettingsTitle = "Filament settings";
    internal const string SharedPresetNote = "{0} other filament slot(s) use this preset; saving updates them too.";
    internal const string DiscardFilamentQuestion = "Discard the changes made to filament {0}?";
    internal const string DiscardFilamentTip = "Discard the changes of this filament";
    internal const string DiscardLayoutTip = "In a complete 3MF project the changes can only be discarded when each filament has one column.";
    internal const string SavedNotInProjectText = "Saved as {0}. The project keeps its previous preset: it cannot take this preset here.";

    private int? editingFilamentSlot;
    private int selectedFilamentTab;
    internal int? EditingFilamentSlot => editingFilamentSlot;
    internal Task? FilamentSettingsOperation { get; private set; }
    /// <summary>Test seam: option definitions (null keys: the whole schema).</summary>
    internal Func<IReadOnlyList<string>?, Task<KernelResult<IReadOnlyList<OptionDefinition>>>>? FilamentSchemaSource { get; set; }
    /// <summary>Test seam: (name, parent, configuration, overwrite).</summary>
    internal Func<string, string, IReadOnlyDictionary<string, string>, bool, Task<KernelResult>>? FilamentPresetSaver { get; set; }
    /// <summary>Test seam: (slot, keep edits).</summary>
    internal Func<int, bool, Task<KernelResult>>? ProjectFilamentReloader { get; set; }

    internal const string FilamentSettingsDialogName = "FilamentSettingsDialog";
    private Window? filamentSettingsWindow;
    private (int Tab, Vector Offset) filamentSettingsScroll;
    internal Window? FilamentSettingsWindow => filamentSettingsWindow;
    internal Task? FilamentSettingsWindowShown { get; private set; }
    /// <summary>Tests: true = the old sidebar panel, false = the window; null: the stored app.filament_edit.</summary>
    internal bool? FilamentSettingsInPanelOverride { get; set; }
    private bool FilamentSettingsInPanel => FilamentSettingsInPanelOverride ?? DebugSettings.FilamentEditInPanel;

    /// <summary>Opens the settings of slot <paramref name="slot"/> (0-based) in their own modal window, or below the filament list in
    /// panel mode. An open window switches to the slot.</summary>
    internal void EditFilament(int slot)
    {
        if (closing) return;
        editingFilamentSlot = slot;
        if (FilamentSettingsInPanel) { collapsedSections.Remove(FilamentSection); RefreshScene(); return; }
        if (filamentSettingsWindow is not null) { filamentSettingsScroll = default; RefreshFilamentSettingsWindow(editor.Document.Snapshot()); return; }
        FilamentSettingsWindowShown = ShowFilamentSettingsWindowAsync();
    }

    internal void CloseFilamentSettings()
    {
        if (filamentSettingsWindow is not null) { CloseFilamentSettingsWindow(); return; }
        if (editingFilamentSlot is null) return;
        editingFilamentSlot = null;
        RefreshScene();
    }

    // One window, 75 x 60 em, resizable, centred on the main window; modal as Bambu's ParamsDialog (the other windows are disabled).
    private async Task ShowFilamentSettingsWindowAsync()
    {
        var window = new Window { Name = FilamentSettingsDialogName, Title = LocalText.Get(FilamentSettingsTitle), Width = 750, Height = 600,
            MinWidth = 520, MinHeight = 400, CanResize = true, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = ShellStyles.SourceFont, FontSize = ShellStyles.SmallFontSize, ShowInTaskbar = false };
        PreferencesWindow.AccentTicks(window);
        // The rows' check boxes sit at the right edge of the value column, as the Preferences rows; also on pages built later (lazy tabs).
        window.Styles.Add(new Style(x => x.OfType<ResponsiveParameterRow>().Child().OfType<CheckBox>())
        { Setters = { new Setter(Layoutable.HorizontalAlignmentProperty, HorizontalAlignment.Right) } });
        filamentSettingsWindow = window; filamentSettingsScroll = default;
        // Leaving a box submits it; the title bar's close does not move the focus by itself.
        window.Closing += (_, _) => window.FocusManager?.ClearFocus();
        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(filamentSettingsWindow, window)) return;
            filamentSettingsWindow = null; editingFilamentSlot = null;
        };
        RefreshFilamentSettingsWindow(editor.Document.Snapshot());
        if (!ReferenceEquals(filamentSettingsWindow, window)) return;
        try
        {
            await WaitForWorkspaceForegroundAsync();
            if (!ReferenceEquals(filamentSettingsWindow, window) || closing) { CloseFilamentSettingsWindow(); return; }
            DialogChrome.Apply(window);
            await window.ShowDialog(DialogOwner);
        }
        catch (OperationCanceledException) { CloseFilamentSettingsWindow(); }
    }

    /// <summary>Rebuilds the open window's content after every sidebar rebuild; closes it when the slot left the list.</summary>
    private void RefreshFilamentSettingsWindow(SceneSnapshot snapshot)
    {
        if (filamentSettingsWindow is not { } window) return;
        if (closing || CreateFilamentSettings(snapshot, inWindow: true) is not { } content) { CloseFilamentSettingsWindow(); return; }
        var wasRebuilding = rebuildingSidebar; rebuildingSidebar = true;
        try { window.Content = content; }
        finally { rebuildingSidebar = wasRebuilding; }
    }

    private void CloseFilamentSettingsWindow()
    {
        if (filamentSettingsWindow is not { } window) return;
        filamentSettingsWindow = null; editingFilamentSlot = null;
        window.Close();
    }

    private Task<KernelResult<IReadOnlyList<OptionDefinition>>> FilamentSchema(IReadOnlyList<string>? keys) =>
        (FilamentSchemaSource ?? (k => editor.GetOptionSchemaAsync(k)))(keys);

    // ---- the panel ----

    /// <summary>The settings of the open slot, or null (closed, or the slot left the list): the sidebar panel, or with
    /// <paramref name="inWindow"/> the window's content (no close button, scrolled pages, the visibility switch).</summary>
    private Control? CreateFilamentSettings(SceneSnapshot snapshot, bool inWindow = false)
    {
        if (editingFilamentSlot is not { } slot) return null;
        var count = FilamentSlots.Count(snapshot.ConfigurationJson);
        if (slot >= count || configuration.ValueKind != JsonValueKind.Object || !configuration.EnumerateObject().Any()) { editingFilamentSlot = null; return null; }
        EnsureParameterSchema();
        Panel panel = inWindow ? new Grid { Name = "FilamentSettings", RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 6, Margin = new Thickness(8, 8, 8, 4) }
            : new StackPanel { Name = "FilamentSettings", Spacing = 4 };
        var edits = CurrentPresetEdits(snapshot);
        var names = FilamentPresetNames(snapshot, count);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(inWindow ? "Auto,*,Auto,Auto" : "Auto,*,Auto"), Margin = new Thickness(6, 2, 0, 0) };
        if (!inWindow)
            header.Children.Add(localized.Bind(new TextBlock { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0), Name = "FilamentSettingsTitle" }, FilamentSettingsTitle, LocalizedTarget.Text));
        var slots = new List<ComboBoxItem>();
        var colours = Config("filament_colour").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < count; i++)
        {
            if (i >= colours.Length || !Color.TryParse(colours[i], out var colour)) colour = Colors.Gray;
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            item.Children.Add(ShellStyles.FilamentBadge(colour, (i + 1).ToString(CultureInfo.InvariantCulture)));
            // The closed box shows the chosen row through a VisualBrush of this content, outside the window's tree, where nothing passes a
            // foreground down (black on the dark theme): the text carries the theme's ink itself.
            item.Children.Add(new TextBlock { Text = ModifiedLabel(names[i], names[i].Length != 0 && edits.Slots.Contains(i)), VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Foreground = ShellStyles.Ink });
            slots.Add(new ComboBoxItem { Content = item, Tag = i, Name = "FilamentSettingsSlot_" + (i + 1) });
        }
        var selector = new ComboBox { ItemsSource = slots, SelectedItem = slots[slot], Name = "FilamentSettingsSlot", HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = 26, IsEnabled = !busy && !closing };
        selector.SelectionChanged += (_, _) =>
        {
            if (rebuildingSidebar || selector.SelectedItem is not ComboBoxItem { Tag: int chosen } || chosen == editingFilamentSlot) return;
            editingFilamentSlot = chosen; filamentSettingsScroll = default; RefreshScene();
        };
        AddAt(header, selector, column: 1);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, Margin = new Thickness(4, 0, 0, 0) };
        var loaded = !busy && !closing && names[slot].Length != 0 && ParameterReadOnlyReason(snapshot) is null;
        var save = Tool("save", "Save preset", enabled: loaded, size: 16); save.Name = "FilamentSettingsSave";
        save.Click += (_, _) => { if (!busy && !closing && !filamentSettingsStep) FilamentSettingsOperation = SaveFilamentPresetAsync(slot, saveAs: false); };
        var saveAs = Tool("ui_copy", "Save preset as", enabled: loaded, size: 16); saveAs.Name = "FilamentSettingsSaveAs";
        saveAs.Click += (_, _) => { if (!busy && !closing && !filamentSettingsStep) FilamentSettingsOperation = SaveFilamentPresetAsync(slot, saveAs: true); };
        var layoutOk = snapshot.ProjectAuthority is null || OneColumnPerSlot(count);
        var discard = Tool("undo", layoutOk ? DiscardFilamentTip : DiscardLayoutTip, enabled: loaded && edits.Slots.Contains(slot) && layoutOk, size: 16);
        discard.Name = "FilamentSettingsDiscard"; ToolTip.SetShowOnDisabled(discard, true);
        discard.Click += (_, _) => { if (!busy && !closing && !filamentSettingsStep) FilamentSettingsOperation = DiscardFilamentEditsAsync(slot); };
        var close = new Button { Content = new TextBlock { Text = "✕", FontSize = 13, Foreground = ShellStyles.MutedInk }, Name = "FilamentSettingsClose",
            MinWidth = 26, MinHeight = 26, Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
        close.Classes.Add("tool"); localized.Bind(close, "Close", LocalizedTarget.Tooltip);
        close.Click += (_, _) => CloseFilamentSettings();
        buttons.Children.Add(save); buttons.Children.Add(saveAs); buttons.Children.Add(discard);
        if (!inWindow) buttons.Children.Add(close);
        AddAt(header, buttons, column: 2);
        if (inWindow)
        {
            var mode = CreateParameterModeSwitch();
            foreach (var named in mode.GetLogicalDescendants().OfType<Control>().Prepend(mode).Where(c => c.Name?.StartsWith("ParameterMode", StringComparison.Ordinal) == true))
                named.Name = "FilamentSettings" + named.Name!["Parameter".Length..];
            mode.Margin = new Thickness(12, 0, 0, 0);
            AddAt(header, mode, column: 3);
        }
        panel.Children.Add(header);
        JsonElement? baseline = null;
        if (snapshot.PresetBaselineJson is { } presetJson)
            try { using var parsed = JsonDocument.Parse(presetJson); baseline = parsed.RootElement.Clone(); }
            catch (JsonException) { /* No modified markers without a readable preset baseline. */ }
        var tabs = new TabControl { Margin = new Thickness(0), FontSize = ShellStyles.SidebarFontSize, Name = "FilamentParameterTabs" };
        tabs.Resources["TabItemHeaderSelectedBackground"] = Brushes.Transparent;
        tabs.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new WrapPanel { ItemSpacing = 2, LineSpacing = 2 });
        tabs.Classes.Add("parameter-tabs"); tabs.Classes.Add(SettingsControls.CheckScope);
        var pending = new Dictionary<TabItem, Action>();
        var previousTarget = processParameterTarget; var previousConfig = objectParameterConfiguration;
        try
        {
            // The filament page always edits the whole project, also while an object's settings are open in the process card.
            processParameterTarget = null; objectParameterConfiguration = null;
            foreach (var page in FilamentParameterPages)
            {
                var enabled = page.Groups.SelectMany(g => g.Lines).Any(line => ResolveParameterKeys(VisibleFilamentKeys(line.Keys, slot, count)).Length > 0);
                var values = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, inWindow ? 12 : 0, 8), Name = "FilamentPage_" + page.Title };
                var tab = localized.Bind(new TabItem { Content = inWindow ? FilamentPageScroll(values, tabs) : values, IsEnabled = enabled, Name = "FilamentTab_" + page.Title },
                    page.Title, LocalizedTarget.Header);
                pending.Add(tab, () =>
                {
                    var target = processParameterTarget; var config = objectParameterConfiguration;
                    try { processParameterTarget = null; objectParameterConfiguration = null; AddFilamentPage(values, page, slot, count, snapshot, baseline); }
                    finally { processParameterTarget = target; objectParameterConfiguration = config; }
                });
                tabs.Items.Add(tab);
            }
            AttachLazyTabs(tabs, pending, selectedFilamentTab, index => selectedFilamentTab = index);
        }
        finally { processParameterTarget = previousTarget; objectParameterConfiguration = previousConfig; }
        var surface = new Panel { ClipToBounds = true };
        var indicator = new SelectionIndicator(surface, ShellStyles.AccentSoft, pill: true);
        surface.Children.Add(indicator); surface.Children.Add(tabs);
        tabs.SelectionChanged += (_, e) => { if (ReferenceEquals(e.Source, tabs)) indicator.Select(tabs.SelectedItem as Control); };
        indicator.Select(tabs.SelectedItem as Control);
        if (inWindow)
        {
            Grid.SetRow(surface, 1);
            panel.Children.Add(surface);
            return panel;
        }
        panel.Children.Add(surface);
        return new Border { Child = panel, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 4, 0, 0),
            Margin = new Thickness(0, 4, 0, 0), Name = "FilamentSettingsPanel" };
    }

    /// <summary>A window page in its own scroll area (the tab row stays on top); the position is kept over the rebuild after each commit.</summary>
    private ScrollViewer FilamentPageScroll(Control page, TabControl tabs)
    {
        var scroll = new ScrollViewer { Content = page, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        var restored = false;
        scroll.ScrollChanged += (_, _) =>
        {
            if (!restored || rebuildingSidebar || tabs.SelectedIndex < 0 || !ReferenceEquals(tabs.SelectedContent, scroll)) return;
            filamentSettingsScroll = (tabs.SelectedIndex, scroll.Offset);
        };
        scroll.LayoutUpdated += (_, _) =>
        {
            if (restored || scroll.Extent.Height <= 0) return;
            restored = true;
            if (ReferenceEquals(tabs.SelectedContent, scroll) && filamentSettingsScroll.Tab == tabs.SelectedIndex && filamentSettingsScroll.Offset != default)
                scroll.Offset = filamentSettingsScroll.Offset;
        };
        return scroll;
    }

    private string[] FilamentPresetNames(SceneSnapshot snapshot, int count)
    {
        var selection = snapshot.Presets?.Request is { } request && request.Filaments.Length == count ? request : null;
        var ids = ParameterValues.RawStringItems(Config("filament_settings_id")).Select(ParameterValues.StringValue).ToArray();
        return Enumerable.Range(0, count).Select(i => selection is not null ? selection.Filaments[i] : i < ids.Length ? ids[i] : "").ToArray();
    }

    /// <summary>Each slot owns one column (filament_self_index absent or 1..N): the layout the engine's project slot discard works on.</summary>
    private bool OneColumnPerSlot(int count)
    {
        var map = Config("filament_self_index");
        if (map.Length == 0) return true;
        var items = ParameterValues.Items(map).Select(x => x.Trim()).ToArray();
        return items.Length == count && items.Select((x, i) => x == (i + 1).ToString(CultureInfo.InvariantCulture)).All(x => x);
    }

    private void AddFilamentPage(StackPanel content, ParameterPage page, int slot, int count, SceneSnapshot snapshot, JsonElement? baseline)
    {
        foreach (var group in page.Groups)
        {
            var rows = new StackPanel { Spacing = 0 };
            foreach (var line in group.Lines)
            {
                var before = rows.Children.Count;
                AddFilamentRows(rows, VisibleFilamentKeys(line.Keys, slot, count), slot, count, snapshot, baseline);
                if (line.Label is { } caption && rows.Children.Count > before)
                    rows.Children.Insert(before, localized.Bind(new TextBlock { Name = "FilamentLine_" + line.Keys[0], Margin = new Thickness(12, 6, 12, 0),
                        Foreground = ThemePalette.Brush("#6B6B6B"), FontSize = ShellStyles.SidebarFontSize }, FilamentLineLabel(caption), LocalizedTarget.Text));
            }
            if (rows.Children.Count == 0) continue;
            content.Children.Add(ParameterGroupTitle(group));
            content.Children.Add(rows);
        }
    }

    // On the U1 the SuperTack slot is the "Cool Steel Plate" and the smooth PEI line drops "/ High Temp Plate".
    private string FilamentLineLabel(string caption) => !IsU1() ? caption
        : caption == SuperTackPlateLine ? "Cool Steel Plate" : caption == HotPlateLine ? "Smooth PEI Plate" : caption;

    private bool IsU1()
    {
        var model = Config("printer_model");
        return EditorSession.IsU1Printer(CurrentPrinterName(editor.Document.Snapshot()))
            || model.Contains("Snapmaker", StringComparison.OrdinalIgnoreCase) && model.Contains("U1", StringComparison.OrdinalIgnoreCase);
    }

    private void AddFilamentRows(StackPanel rows, string[] keys, int slot, int count, SceneSnapshot snapshot, JsonElement? baseline)
    {
        var readOnly = ParameterReadOnlyReason(snapshot) is not null || parameterSchema is null;
        var plateScoped = snapshot.ProjectAuthority?.PlateScopedKeys;
        var spread = FilamentPresetValues.SpreadCount(snapshot.ConfigurationJson);
        var selfIndex = configuration.TryGetProperty("filament_self_index", out var map) && map.ValueKind == JsonValueKind.String ? map.GetString() : null;
        foreach (var key in ResolveParameterKeys(keys))
        {
            OptionDefinition? definition = null;
            parameterSchema?.TryGetValue(key, out definition);
            var strings = definition?.Type == "string";
            var rowId = "fil" + (slot + 1).ToString(CultureInfo.InvariantCulture) + "_" + key;
            if (definition is null || readOnly)
            { rows.Children.Add(ParameterValueRow(key, definition, FilamentValue(key, slot, strings, spread, selfIndex))); continue; }
            if (plateScoped?.Contains(key) == true)
            {
                var scoped = ParameterValueRow(key, definition, FilamentValue(key, slot, strings, spread, selfIndex));
                scoped.Name = "PlateScoped_" + rowId;
                ToolTip.SetTip(scoped, LocalText.Get("%1% : read only").Replace("%1%", LocalText.Get("Plate Settings")));
                rows.Children.Add(scoped); continue;
            }
            if (!definition.IsVector) { rows.Children.Add(ParameterRow(definition, rowId, null, null, baseline)); continue; }
            var codec = new ItemCodec(strings, spread, MultilineFilamentKeys.Contains(key));
            var length = ParameterValues.SlotItems(Config(key), strings, spread).Length;
            var indices = ParameterValues.FilamentItemIndices(selfIndex, slot, length);
            if (indices.Count == 0) continue;
            Control row = definition.Nullable && Array.IndexOf(FilamentOverrideKeys, key) >= 0
                ? FilamentOverrideRow(definition, rowId, indices, codec, baseline, slot, count)
                : ParameterRow(definition, rowId, indices, null, baseline, codec);
            if (!FilamentKeyEnabled(key, slot, count)) row.IsEnabled = false;
            rows.Children.Add(row);
        }
    }

    private string FilamentValue(string key, int slot, bool strings, int spread, string? selfIndex)
    {
        var text = Config(key);
        if (text.Length == 0) return "";
        var items = ParameterValues.SlotItems(text, strings, spread);
        var indices = ParameterValues.FilamentItemIndices(selfIndex, slot, items.Length);
        return indices.Count == 0 ? "" : ParameterValues.SlotItem(text, indices[0], strings, spread);
    }

    private string FilamentItem(string key, int slot, int count)
    {
        var selfIndex = configuration.TryGetProperty("filament_self_index", out var map) && map.ValueKind == JsonValueKind.String ? map.GetString() : null;
        var spread = selfIndex is { Length: > 0 } ? ParameterValues.Items(selfIndex).Length : count;
        return FilamentValue(key, slot, strings: false, spread, selfIndex);
    }

    // ---- toggles (Tab.cpp 4502-4641, overrides 4047-4135) ----

    private static readonly string[] PlatePrefixes = ["supertack_plate", "cool_plate", "textured_cool_plate", "eng_plate", "hot_plate", "textured_plate", "graphic_effect_plate"];

    private static string? PlatePrefix(string key)
    {
        var stem = key.EndsWith("_temp_initial_layer", StringComparison.Ordinal) ? key[..^"_temp_initial_layer".Length]
            : key.EndsWith("_temp", StringComparison.Ordinal) ? key[..^"_temp".Length] : null;
        return stem is not null && PlatePrefixes.Contains(stem) ? stem : null;
    }

    private string[] VisibleFilamentKeys(string[] keys, int slot, int count) => keys.Where(k => FilamentKeyVisible(k, slot, count)).ToArray();

    internal bool FilamentKeyVisible(string key, int slot, int count)
    {
        if (FilamentHiddenKeys.Contains(key)) return false;
        bool On(string k) => FilamentItem(k, slot, count) == "1";
        var pellet = Config("pellet_modded_printer") == "1";
        var pa = On("enable_pressure_advance");
        switch (key)
        {
            case "pellet_flow_coefficient": return pellet;
            case "filament_diameter": return !pellet;
            case "filament_tower_interface_pre_extrusion_dist" or "filament_tower_interface_pre_extrusion_length"
                or "filament_tower_interface_print_temp": return IsU1();
            case "adaptive_pressure_advance_overhangs" or "adaptive_pressure_advance_bridges" or "adaptive_pressure_advance_model":
                return pa && On("adaptive_pressure_advance");
            case "filament_long_retractions_when_cut": return Config("enable_long_retraction_when_cut") == "2";
            case "filament_retraction_distances_when_cut":
                return Config("enable_long_retraction_when_cut") == "2" && On("filament_long_retractions_when_cut");
        }
        if (PlatePrefix(key) is { } plate)
        {
            // U1 without support_multi_bed_types shows the smooth PEI, textured PEI and graphic effect plates; with it every plate (graphic
            // effect only on the U1); other printers the current plate only.
            var u1 = IsU1();
            if (Config("support_multi_bed_types") == "1") return plate != "graphic_effect_plate" || u1;
            if (u1) return plate is "hot_plate" or "textured_plate" or "graphic_effect_plate";
            return ParameterValues.BedTemperatureKeys(Config("curr_bed_type")) is { } current && current.Temperature == plate + "_temp";
        }
        return true;
    }

    internal bool FilamentKeyEnabled(string key, int slot, int count)
    {
        bool On(string k) => FilamentItem(k, slot, count) == "1";
        return key switch
        {
            "pressure_advance" or "adaptive_pressure_advance" or "adaptive_pressure_advance_overhangs" => On("enable_pressure_advance"),
            "overhang_fan_speed" or "overhang_fan_threshold" or "internal_bridge_fan_speed" => On("enable_overhang_bridge_fan"),
            "additional_cooling_fan_speed" => Config("auxiliary_fan") == "1",
            "dont_slow_down_outer_wall" => On("slow_down_for_layer_cooling"),
            "filament_multitool_ramming_volume" or "filament_multitool_ramming_flow" => On("filament_multitool_ramming"),
            _ => true,
        };
    }

    /// <summary>An overrides page row: the "override" box before the label; unticked (nil) the field is grey and shows the printer's
    /// value, ticking writes the printer's value, unticking writes nil. With the retraction length overridden to 0 the other overrides
    /// are grey.</summary>
    private Control FilamentOverrideRow(OptionDefinition definition, string rowId, IReadOnlyList<int> indices, ItemCodec codec, JsonElement? baseline, int slot, int count)
    {
        var key = definition.Key;
        var current = Config(key);
        // Overridden when any column of the slot holds a value: a mixed slot is never shown as "not overridden".
        var nil = indices.All(i => codec.Item(current, i) == "nil");
        var length = FilamentItem("filament_retraction_length", slot, count);
        var retracts = length is "nil" or "" || double.TryParse(length, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0;
        var allowed = key == "filament_retraction_length" || retracts;
        var printer = FilamentOverridePrinterValue(key, slot, count);
        var check = new CheckBox { IsChecked = !nil, Name = "Override_" + rowId, IsEnabled = allowed && !busy && (!nil || printer is not null),
            MinWidth = 0, Padding = new Thickness(0), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        check.IsCheckedChanged += (_, _) =>
        {
            var on = check.IsChecked == true;
            if (on == !nil || on && printer is null) return;
            SubmitParameter(rowId, key, null, () => codec.With(current, indices, on ? printer! : "nil"));
        };
        Control editor;
        Button? restore = null;
        bool modified;
        if (!nil)
        {
            var built = BuildParameterEditor(definition, rowId, indices, baseline, compact: false, codec);
            editor = built.Editor; restore = built.Restore; modified = built.Modified;
            if (!allowed) editor.IsEnabled = false;
        }
        else
        {
            var shown = printer ?? "";
            editor = definition.Type == "bool"
                ? new CheckBox { IsChecked = shown == "1", IsEnabled = false, Name = "Parameter_" + rowId, MinHeight = 26 }
                : new TextBox { Text = definition.Enum?.FirstOrDefault(x => x.Value == shown) is { } e ? LocalText.Get(e.Label.Length != 0 ? e.Label : e.Value) : shown,
                    IsEnabled = false, IsReadOnly = true, MinHeight = 26, Name = "Parameter_" + rowId };
            ToolTip.SetTip(editor, LocalText.Get("Printer") + ": " + shown);
            string? preset = baseline is { } presetConfig && presetConfig.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            modified = preset is not null && codec.Item(preset, indices[0]) != "nil";
            if (modified)
            {
                restore = new Button { Content = ShellStyles.Icon("undo", 14), Name = "Restore_" + rowId, Padding = new Thickness(2), MinWidth = 20,
                    VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
                restore.Classes.Add("tool");
                ToolTip.SetTip(restore, LocalText.Get("Click to reset current value and attach to the global value.") + " (" + codec.Item(preset!, indices[0]) + ")");
                restore.Click += (_, _) => SubmitParameter(rowId, key, null, () => codec.Restore(current, preset!, indices));
            }
        }
        var label = Label(RowLabel(definition), modified ? ModifiedBrush : null);
        label.TextWrapping = TextWrapping.Wrap;
        ParamTips.ParamTipCard.Attach(label, definition.Key, RowLabel(definition), definition.Tooltip);
        var labelled = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Name = "OverrideLabel_" + rowId };
        labelled.Children.Add(check);
        AddAt(labelled, label, column: 1);
        var notes = new StackPanel { Spacing = 2 };
        AddError(notes, rowId);
        return new ResponsiveParameterRow(labelled, editor, restore, notes.Children.Count > 0 ? notes : null);
    }

    /// <summary>The printer value an override falls back to: the printer option without "filament_", its column of the slot's head
    /// (filament_map) and filament variant. The original takes extruder 0. Null when the printer has no such option.</summary>
    internal string? FilamentOverridePrinterValue(string key, int slot, int count)
    {
        var text = Config(key["filament_".Length..]);
        if (text.Length == 0) return null;
        var items = ParameterValues.Items(text);
        var heads = ParameterValues.Items(Config("filament_map"));
        var head = slot < heads.Length && int.TryParse(heads[slot].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mapped) && mapped > 0 ? mapped - 1 : slot;
        var ids = Config("printer_extruder_id") is { Length: > 0 } idText ? ParameterValues.Items(idText).Select(x => x.Trim()).ToArray() : [];
        var variants = ParameterValues.RawStringItems(Config("printer_extruder_variant")).Select(ParameterValues.StringValue).ToArray();
        var slotVariant = FilamentValue("filament_extruder_variant", slot, strings: true, FilamentPresetValues.SpreadCount(editor.Document.Snapshot().ConfigurationJson),
            configuration.TryGetProperty("filament_self_index", out var map) && map.ValueKind == JsonValueKind.String ? map.GetString() : null);
        var owner = (head + 1).ToString(CultureInfo.InvariantCulture);
        var column = -1;
        if (ids.Length == items.Length)
        {
            for (var k = 0; k < ids.Length && column < 0; k++) if (ids[k] == owner && k < variants.Length && variants[k] == slotVariant) column = k;
            for (var k = 0; k < ids.Length && column < 0; k++) if (ids[k] == owner) column = k;
        }
        if (column < 0) column = head < items.Length ? head : 0;
        return items[column].Trim();
    }

    // ---- save, save as, discard ----

    /// <summary>A save or discard of the panel is running (from the first click, its questions included): the buttons refuse a second one.</summary>
    private bool filamentSettingsStep;

    /// <summary>Typed values go in first (the navigation gate: an edit in progress is awaited, a draft submitted); a failed one keeps
    /// the page as it is and stops the step.</summary>
    private async Task<bool> FlushParameterDraftsAsync()
    {
        var flushed = await PrepareWorkspaceNavigationAsync();
        if (flushed.IsSuccess) return true;
        if (!closing) { status.Text = flushed.ErrorCode + (string.IsNullOrWhiteSpace(flushed.Message) ? "" : ": " + flushed.Message); RefreshScene(); }
        return false;
    }

    private async Task SaveFilamentPresetAsync(int slot, bool saveAs)
    {
        if (filamentSettingsStep) return;
        filamentSettingsStep = true;
        try { await SaveFilamentPresetStepAsync(slot, saveAs); }
        finally { filamentSettingsStep = false; }
    }

    private async Task SaveFilamentPresetStepAsync(int slot, bool saveAs)
    {
        // The values saved are the slot's values with what was typed (a draft not yet submitted).
        if (!await FlushParameterDraftsAsync() || busy || closing) return;
        string? afterStatus = null;
        await RunPresetStep(async () =>
        {
            var snapshot = editor.Document.Snapshot();
            var count = FilamentSlots.Count(snapshot.ConfigurationJson);
            var names = FilamentPresetNames(snapshot, count);
            if (slot >= count || names[slot].Length == 0) return new(ErrorCode.InvalidArgument, "The filament slot has no preset.");
            var current = names[slot];
            if (userPresets is null) { ReloadUserPresets(); await LoadUserPresetsAsync(CatalogVendor(snapshot)); }
            var filaments = userPresets?.Filaments ?? [];
            var user = filaments.FirstOrDefault(x => x.Name == current);
            var shared = Enumerable.Range(0, count).Count(i => i != slot && names[i] == current);
            var initial = saveAs ? "" : user?.Name ?? "";
            var title = LocalText.Get(saveAs ? "Save preset as" : "Save preset");
            var existing = filaments.Select(x => x.Name).ToArray();
            var prompt = PresetNamePrompt ?? ((t, i, e) => ShowPresetNameDialog(t, i, e, "Filament preset name",
                shared > 0 ? FilamentText(SharedPresetNote, shared) : null));
            if (await prompt(title, initial, existing) is not { } choice) return new(ErrorCode.Success);
            var overwrite = existing.Contains(choice.Name);
            // Other slots selecting the preset saved over take its new values too: said in the question.
            var sharing = Enumerable.Range(0, count).Count(i => i != slot && names[i] == choice.Name);
            if (overwrite && !await Confirm(title,
                LocalText.Get("Preset \"%1%\" already exists.").Replace("%1%", choice.Name) + "\n" + LocalText.Get("File already exists. Overwrite?")
                + (sharing > 0 ? "\n" + FilamentText(SharedPresetNote, sharing) : "")))
                return new(ErrorCode.Success);
            var schema = await FilamentSchema(null);
            if (!schema.IsSuccess) return new(schema.ErrorCode, schema.Message);
            var latest = editor.Document.Snapshot();
            var values = FilamentPresetValues.SlotConfiguration(latest.ConfigurationJson, slot, schema.Value!);
            // detach takes a system preset or a standalone user preset as parent; a user preset with a parent saves from that parent, with its
            // own compatibility.
            var parent = user is { Inherits.Length: > 0 } ? user.Inherits : current;
            if (user is { Inherits.Length: > 0 })
                foreach (var compatible in FilamentPresetValues.CompatibilityKeys)
                    if (user.Values.TryGetValue(compatible, out var text)) values[compatible] = text;
            var saved = await (FilamentPresetSaver ?? ((n, p, c, o) => editor.SaveUserFilamentPresetAsync(n, p, c, o)))(choice.Name, parent, values, overwrite);
            if (!saved.IsSuccess) return saved;
            ReloadUserPresets();
            await LoadUserPresetsAsync(CatalogVendor(latest));
            latest = editor.Document.Snapshot();
            if (latest.ProjectAuthority is null)
            {
                if (latest.Presets is not { } presets || presets.Request.Filaments.Length != count) return saved;
                var edit = FilamentSlots.SetPreset(presets.Request, latest.ConfigurationJson, slot, choice.Name);
                var switched = await (FilamentSlotsCommitter ?? ((e, carry) => editor.ChangeFilamentSlotsAsync(e, carry)))(edit, true);
                if (!switched.IsSuccess) return new(switched.ErrorCode, switched.Message);
                afterStatus = switched.Value?.Warning;
                return saved;
            }
            if (!editor.ProjectUserFilamentSupported && ProjectFilamentReloader is null || !OneColumnPerSlot(count))
            { afterStatus = FilamentText(SavedNotInProjectText, choice.Name); return saved; }
            return choice.Name == current
                ? await (ProjectFilamentReloader ?? ((s, keep) => editor.ReloadProjectFilamentPresetAsync(s, keep)))(slot, false)
                : await (ProjectFilamentPresetCommitter ?? ((s, p, keep) => editor.SetProjectFilamentPresetAsync(s, p, keep)))(slot, choice.Name, false);
        });
        if (afterStatus is not null && !closing) status.Text = afterStatus;
    }

    private async Task DiscardFilamentEditsAsync(int slot)
    {
        if (busy || closing || filamentSettingsStep) return;
        filamentSettingsStep = true;
        try { await DiscardFilamentEditsStepAsync(slot); }
        finally { filamentSettingsStep = false; }
    }

    private async Task DiscardFilamentEditsStepAsync(int slot)
    {
        if (!await Confirm(LocalText.Get("Discard"), FilamentText(DiscardFilamentQuestion, slot + 1)) || busy || closing) return;
        // The slot's typed values are discarded with it; an edit still being committed lands first.
        var prefix = "fil" + (slot + 1).ToString(CultureInfo.InvariantCulture) + "_";
        foreach (var id in parameterTextDrafts.Where(x => x.Value.RowId.StartsWith(prefix, StringComparison.Ordinal)).Select(x => x.Key).ToArray())
            parameterTextDrafts.Remove(id);
        parameterError = null;
        if (ParameterOperation is { IsCompleted: false } pending) await pending;
        if (busy || closing) return;
        var snapshot = editor.Document.Snapshot();
        if (snapshot.ProjectAuthority is not null)
        {
            await RunPresetStep(() => (ProjectFilamentReloader ?? ((s, keep) => editor.ReloadProjectFilamentPresetAsync(s, keep)))(slot, false));
            return;
        }
        if (snapshot.PresetBaselineJson is not { } baselineJson) return;
        var changed = PresetEdits.ChangedKeys(snapshot.ConfigurationJson, baselineJson);
        if (changed.Count == 0) return;
        busy = true; UpdateAvailability();
        KernelResult<IReadOnlyList<OptionDefinition>> schema;
        try { schema = await FilamentSchema(changed); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { schema = new(ErrorCode.WorkerExited, null, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (!schema.IsSuccess) { status.Text = schema.ErrorCode + ": " + schema.Message; RefreshScene(); return; }
        snapshot = editor.Document.Snapshot();
        using var current = JsonDocument.Parse(snapshot.ConfigurationJson);
        using var preset = JsonDocument.Parse(snapshot.PresetBaselineJson ?? baselineJson);
        var spread = FilamentPresetValues.SpreadCount(snapshot.ConfigurationJson);
        var selfIndex = current.RootElement.TryGetProperty("filament_self_index", out var map) && map.ValueKind == JsonValueKind.String ? map.GetString() : null;
        var edits = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var definition in schema.Value!)
        {
            if (definition.Preset != "filament" || !definition.IsVector || FilamentPresetValues.Excluded(definition.Key)) continue;
            if (!current.RootElement.TryGetProperty(definition.Key, out var now) || now.ValueKind != JsonValueKind.String
                || !preset.RootElement.TryGetProperty(definition.Key, out var before) || before.ValueKind != JsonValueKind.String) continue;
            var strings = definition.Type == "string";
            var text = now.GetString()!;
            var indices = ParameterValues.FilamentItemIndices(selfIndex, slot, ParameterValues.SlotItems(text, strings, spread).Length);
            if (indices.Count == 0) continue;
            if (indices.All(i => ParameterValues.SlotItem(text, i, strings, spread) == ParameterValues.SlotItem(before.GetString()!, i, strings, spread))) continue;
            edits[definition.Key] = ParameterValues.RestoreSlotItems(text, before.GetString()!, indices, strings, spread);
        }
        if (edits.Count == 0) { RefreshScene(); return; }
        ParameterOperation = CommitParametersAsync("FilamentSettingsDiscard", edits);
        await ParameterOperation;
    }
}
