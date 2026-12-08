using System.Text.Json;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop;

// Project filament list: one compact row per slot (number chip in the filament colour, the filament preset, a ⋯ menu), + / −
// in the header. Every change is a native preset composition through EditorSession.ChangeFilamentSlotsAsync (slot origins +
// colour override), never a hand-edited configure.
public sealed partial class MainWindow
{
    internal const string ChoosePrinterText = "Choose a printer";
    private static string FilamentText(string source, params object?[] args) => string.Format(CultureInfo.CurrentCulture, LocalText.Get(source), args);
    internal const string FilamentListNoPrinterHint = "Choose a printer to add filaments or change filament presets.";
    internal const string RemoveFilamentText = "Remove filament";
    internal const string FilamentListMismatchHint = "The filament list does not match the selected presets. Select the printer again to make changes.";
    internal Func<string, Task<KernelResult<PresetCatalog>>>? PresetCatalogSource
    { get => presetCatalogSource; set { presetCatalogSource = value; presetCatalog = null; presetCatalogFailure = null; presetCatalogVendor = null; presetCatalogGeneration++; } }
    private Func<string, Task<KernelResult<PresetCatalog>>>? presetCatalogSource;
    private int presetCatalogGeneration;
    internal Func<FilamentSlotEdit, bool, Task<KernelResult<FilamentSlotsOutcome>>>? FilamentSlotsCommitter { get; set; }
    internal Func<int, string, bool, Task<KernelResult>>? ProjectFilamentPresetCommitter { get; set; }
    internal Func<int?, Task<KernelResult>>? ProjectFilamentCountCommitter { get; set; }
    internal Func<string, Task<KernelResult<JsonElement>>>? ProjectPrinterPreviewSource { get; set; }
    internal Func<string, bool, Task<KernelResult>>? ProjectPrinterCommitter { get; set; }
    internal const string PrinterNozzleChangeText = "Switching to a printer with a different number of nozzles is not supported in a complete 3MF project.";
    internal Func<int, Color, IReadOnlyList<FilamentUser>, Task<bool>>? FilamentRemoveConfirm { get; set; }
    internal Task? FilamentListOperation { get; private set; }
    internal Task? PresetCatalogLoad => presetCatalogLoad;
    private PresetCatalog? presetCatalog;
    private KernelResult? presetCatalogFailure;
    private Task? presetCatalogLoad;
    private string? presetCatalogVendor;

    private string CatalogVendor(SceneSnapshot snapshot) => snapshot.Presets?.Request.Vendor ?? "Snapmaker";

    private void EnsurePresetCatalog(SceneSnapshot snapshot)
    {
        var vendor = CatalogVendor(snapshot);
        // A failed load (e.g. Busy while slicing) is retried at the next sidebar rebuild; a loaded catalog is kept per vendor until it
        // is marked stale (a calibration wrote a user filament preset).
        if (closing || presetCatalogLoad is { IsCompleted: false } || (presetCatalogVendor == vendor && presetCatalog is not null && !presetCatalogStale)) return;
        presetCatalogVendor = vendor;
        presetCatalogLoad = LoadPresetCatalogAsync(vendor);
    }

    // The user filament presets changed outside this window (dimension calibration): the catalog is read again at the next
    // sidebar rebuild; the old one stays shown until the new one arrives.
    private bool presetCatalogStale;

    internal void MarkPresetCatalogStale()
    {
        presetCatalogStale = true;
        presetCatalogGeneration++;
    }

    // Every field of every entry (the sidebar reads more than names): compared as serialized.
    private static bool SameLists(PresetCatalog a, PresetCatalog b) =>
        System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);

    private async Task LoadPresetCatalogAsync(string vendor)
    {
        var generation = presetCatalogGeneration;
        KernelResult<PresetCatalog> result;
        try { result = await (PresetCatalogSource ?? (v => editor.GetPresetCatalogAsync(v)))(vendor); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, null, ex.Message); }
        if (closing) return;
        if (generation != presetCatalogGeneration) { if (presetCatalogStale) PostRefreshScene(); return; }
        if (result.IsSuccess && result.Value is not null)
        {
            // A stale catalog read again with the same lists changes nothing on screen: no second rebuild (an open slot box would close).
            var same = presetCatalogStale && presetCatalog is { } shown && SameLists(shown, result.Value);
            presetCatalog = result.Value; presetCatalogFailure = null; presetCatalogStale = false;
            if (!same) PostRefreshScene();
        }
        else presetCatalogFailure = new(result.ErrorCode, result.Message);
    }

    private string? CurrentPrinterName(SceneSnapshot snapshot) =>
        snapshot.Presets?.Request.Printer ?? (snapshot.ProjectAuthority is not null && Config("printer_settings_id").Trim('"') is { Length: > 0 } project ? project : null);

    /// <summary>One row of the Prepare printer list: a group header or action separator (not selectable as presets), a user
    /// preset (Key = its name), a system printer model (Key = printer_model, all nozzle variants collapsed, as Lix) or a system
    /// preset without printer_model (Key = its name).</summary>
    internal sealed record PrinterListItem(PrinterListKind Kind, string Label, string Key, string? ThumbnailPreset);
    internal enum PrinterListKind { Header, User, System, Preset, SelectPrinters, CreatePrinter }

    internal InstalledPrinterStore InstalledPrinters { get; set; } = new(Path.Combine(DataRoot.Root, "preferences.json"));

    /// <summary>The list rows as Lix PlaterPresetComboBox::update: "User presets" (always visible, full names), "System presets"
    /// (visible models only, one row per printer_model, the current preset's model always listed), then the "Select/Remove
    /// printers (system presets)" and "Create printer" action separators. Groups sort case-insensitively; empty groups have no
    /// header.</summary>
    internal static IReadOnlyList<PrinterListItem> PrinterListItems(PresetCatalog? catalog, IReadOnlyList<string> userPrinters,
        IReadOnlyList<InstalledPrinterModel> installed, string? current, bool currentModified)
    {
        var rows = new List<PrinterListItem>();
        var currentEntry = catalog?.Printers.FirstOrDefault(p => p.Name == current);
        var users = userPrinters.ToList();
        if (current is not null && currentEntry is null && !users.Contains(current)) users.Add(current);
        if (users.Count > 0)
        {
            rows.Add(new(PrinterListKind.Header, LocalText.Get("User presets"), "", null));
            foreach (var name in users.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                rows.Add(new(PrinterListKind.User, ModifiedLabel(name, currentModified && name == current), name, name));
        }
        if (catalog is not null)
        {
            var systemRows = new List<PrinterListItem>();
            foreach (var model in catalog.Printers.Where(p => p.PrinterModel is { Length: > 0 }
                    && (InstalledPrinterStore.IsVisible(installed, catalog.Vendor, p.PrinterModel, p.PrinterVariant) || p.Name == current))
                .GroupBy(p => p.PrinterModel!, StringComparer.Ordinal))
            {
                var isCurrent = currentEntry?.PrinterModel == model.Key;
                systemRows.Add(new(PrinterListKind.System, ModifiedLabel(model.Key, currentModified && isCurrent), model.Key,
                    isCurrent ? current : model.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).First().Name));
            }
            foreach (var preset in catalog.Printers.Where(p => p.PrinterModel is not { Length: > 0 }))
                systemRows.Add(new(PrinterListKind.Preset, ModifiedLabel(preset.Name, currentModified && preset.Name == current), preset.Name, preset.Name));
            if (systemRows.Count > 0)
            {
                rows.Add(new(PrinterListKind.Header, LocalText.Get("System presets"), "", null));
                rows.AddRange(systemRows.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase));
            }
        }
        rows.Add(new(PrinterListKind.SelectPrinters, LocalText.Get("Select/Remove printers (system presets)"), "", null));
        rows.Add(new(PrinterListKind.CreatePrinter, LocalText.Get("Create printer"), "", null));
        return rows;
    }

    /// <summary>The concrete preset a model row selects, as Lix PresetBundle::get_similar_printer_preset: among the model's
    /// visible system presets the one with the current preset's printer_variant (the nozzle diameter is kept), else the first by
    /// name. Null when the model has no visible preset.</summary>
    internal static string? SimilarPrinterPreset(PresetCatalog catalog, IReadOnlyList<InstalledPrinterModel> installed, string model, string? current)
    {
        var variant = catalog.Printers.FirstOrDefault(p => p.Name == current)?.PrinterVariant;
        var candidates = catalog.Printers.Where(p => p.PrinterModel == model
                && (InstalledPrinterStore.IsVisible(installed, catalog.Vendor, model, p.PrinterVariant) || p.Name == current))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return (candidates.FirstOrDefault(p => variant is not null && p.PrinterVariant == variant) ?? candidates.FirstOrDefault())?.Name;
    }

    private Control CreatePrinterSelector(SceneSnapshot snapshot)
    {
        EnsurePresetCatalog(snapshot);
        EnsureUserPresets(snapshot);
        var current = CurrentPrinterName(snapshot);
        var modified = current is not null && CurrentPresetEdits(snapshot).Printer;
        var system = SystemPresetCatalog;
        var items = PrinterListItems(system, UserPrinterPresets, InstalledPrinters.Load(), current, modified);
        var currentEntry = system?.Printers.FirstOrDefault(p => p.Name == current);
        var selectedRow = items.FirstOrDefault(i => currentEntry is { PrinterModel.Length: > 0 } ? i.Kind == PrinterListKind.System && i.Key == currentEntry.PrinterModel
            : i.Kind is PrinterListKind.User or PrinterListKind.Preset && i.Key == current);
        // Group headers are disabled containers, so keyboard navigation skips them (Lix split items are not selectable).
        var containers = items.Select(row => new ComboBoxItem { Content = PrinterRowView(row), Tag = row, IsEnabled = row.Kind != PrinterListKind.Header }).ToList();
        var selected = containers.FirstOrDefault(c => ReferenceEquals(c.Tag, selectedRow));
        var box = new ComboBox { Name = "PrinterPreset", ItemsSource = containers, SelectedItem = selected, PlaceholderText = LocalText.Get(ChoosePrinterText),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, MinHeight = 32,
            // Complete project: the switch goes through project-printer-preview / -set (as Orca Tab::select_preset).
            IsEnabled = (snapshot.ProjectAuthority is null || ParameterReadOnlyReason(snapshot) is null) && presetCatalog is not null && !busy && !closing, MaxDropDownHeight = 360 };
        var tip = snapshot.ProjectAuthority is not null ? current ?? LocalText.Get(EditorSession.ProjectFilamentListUnsupported)
            : presetCatalogFailure is { } failure ? FilamentText("Printer presets are unavailable.\n{0}: {1}", failure.ErrorCode, LocalText.Get(failure.Message ?? ""))
            : current is null ? LocalText.Get("Choose a printer to use its default filaments.") : current;
        ToolTip.SetTip(box, tip); ToolTip.SetShowOnDisabled(box, true);
        box.SelectionChanged += (_, _) =>
        {
            if (rebuildingSidebar || box.SelectedItem is not ComboBoxItem { Tag: PrinterListItem row } || presetCatalog is null) return;
            switch (row.Kind)
            {
                case PrinterListKind.Header:
                    box.SelectedItem = selected; return;   // a split item restores the last selection (as Lix OnSelect)
                case PrinterListKind.SelectPrinters:
                    box.SelectedItem = selected; FilamentListOperation = SelectInstalledPrintersAsync(); return;
                case PrinterListKind.CreatePrinter:
                    box.SelectedItem = selected; FilamentListOperation = CreatePrinterPresetAsync(); return;
            }
            var printer = row.Kind == PrinterListKind.System ? SimilarPrinterPreset(SystemPresetCatalog!, InstalledPrinters.Load(), row.Key, current) : row.Key;
            if (printer is not null && printer != current) SwitchPrinterTo(printer);
        };
        return box;
    }

    /// <summary>One row's look: a "------ text ------" separator for headers and actions (as Lix), else thumbnail and name.</summary>
    private Control PrinterRowView(PrinterListItem row)
    {
        if (row.Kind is PrinterListKind.Header or PrinterListKind.SelectPrinters or PrinterListKind.CreatePrinter)
            return new TextBlock { Text = "------ " + row.Label + " ------", HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = row.Kind == PrinterListKind.Header ? ThemePalette.Brush("#8A8A8A") : ShellStyles.Ink, Margin = new Thickness(0, 2) };
        var item = new Grid { ColumnDefinitions = new ColumnDefinitions("54,*") };
        item.Children.Add(new Image { Width = 34, Height = 24, Source = PrinterThumbnail(row.ThumbnailPreset) });
        var label = new TextBlock { Text = row.Label, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Foreground = ShellStyles.Ink };
        AddAt(item, label, column: 1); return item;
    }

    internal string? PrinterComboText => FindPrinterCombo()?.SelectedItem is ComboBoxItem { Tag: PrinterListItem row }
        ? (row.Label.StartsWith(ModifiedPrefix, StringComparison.Ordinal) ? ModifiedPrefix : "") + row.ThumbnailPreset : null;

    /// <summary>Test seam: selects <paramref name="preset"/> through the printer list when a row leads to it, else switches to it
    /// directly (another nozzle of the current model, a model that is not installed).</summary>
    internal void SelectPrinterForTest(string preset)
    {
        var box = FindPrinterCombo();
        if (box is null || !box.IsEnabled) return;
        var entry = SystemPresetCatalog?.Printers.FirstOrDefault(p => p.Name == preset);
        var current = CurrentPrinterName(editor.Document.Snapshot());
        var row = box.ItemsSource?.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is PrinterListItem r
            && ((r.Kind is PrinterListKind.User or PrinterListKind.Preset && r.Key == preset)
            || (r.Kind == PrinterListKind.System && entry?.PrinterModel == r.Key && SystemPresetCatalog is { } c
                && SimilarPrinterPreset(c, InstalledPrinters.Load(), r.Key, current) == preset)));
        if (row is not null && !ReferenceEquals(row, box.SelectedItem)) { box.SelectedItem = row; return; }
        if (preset == current) return;
        // Another nozzle of the current model: through the nozzle diameter list when the sidebar shows it; otherwise (model-mode
        // multi-head printers set the nozzle on the head cards) the preset is switched directly.
        var currentEntry = SystemPresetCatalog?.Printers.FirstOrDefault(p => p.Name == current);
        var nozzles = this.GetLogicalDescendants().OfType<ComboBox>().FirstOrDefault(x => x.Name == "NozzleDiameterPreset");
        var item = currentEntry?.PrinterModel == entry?.PrinterModel && entry?.PrinterVariant is { } variant
            ? nozzles?.ItemsSource?.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == variant) : null;
        if (nozzles is { IsEnabled: true } && item is not null) nozzles.SelectedItem = item;
        else SwitchPrinterTo(preset);
    }

    private ComboBox? FindPrinterCombo() => this.GetLogicalDescendants().OfType<ComboBox>().FirstOrDefault(x => x.Name == "PrinterPreset");

    private Task? SwitchPrinterTo(string printer)
    {
        if (presetCatalog is null) return null;
        var latest = editor.Document.Snapshot();
        if (latest.ProjectAuthority is not null) return FilamentListOperation = SwitchProjectPrinterAsync(printer);
        FilamentSlotEdit edit;
        try { edit = FilamentSlots.ForPrinter(presetCatalog, printer, latest.Presets?.Request, latest.ConfigurationJson, UserProcessesFor(printer)); }
        catch (ArgumentException ex) { status.Text = ErrorCode.ConfigurationInvalid + ": " + ex.Message; RefreshScene(); return null; }
        return FilamentListOperation = SwitchWithEditsAsync(LocalText.Get(SwitchPrinterTitle), latest, carry => CommitFilamentSlotsAsync(edit, carry, printer));
    }

    private Control CreateFilamentList(SceneSnapshot snapshot, Panel headerActions)
    {
        EnsurePresetCatalog(snapshot);
        var panel = new StackPanel { Name = "FilamentList", Margin = new Thickness(0, 0, 0, 2) };
        var colours = Config("filament_colour").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var types = Config("filament_type").Split(';', StringSplitOptions.TrimEntries);
        // Rows follow the configuration (native truth); the selection supplies the editable preset names when it matches.
        var count = FilamentSlots.Count(snapshot.ConfigurationJson);
        var names = Config("filament_settings_id").Split(';', StringSplitOptions.TrimEntries).Select(x => x.Trim('"')).ToArray();
        var selection = snapshot.Presets?.Request is { } request && request.Filaments.Length == count ? request : null;
        var editable = snapshot.ProjectAuthority is null && selection is not null && !busy && !closing;
        // Complete project: colours are project data (as Orca project_config) and go into the project's global layer; presets and
        // the slot count stay read-only there.
        var colourEditable = editable || snapshot.ProjectAuthority is not null && ParameterReadOnlyReason(snapshot) is null && !busy && !closing;
        var presetEditable = editable && presetCatalog is not null || snapshot.ProjectAuthority is not null && colourEditable && presetCatalog is not null;
        var countEditable = editable || snapshot.ProjectAuthority is not null && presetEditable;
        var printerName = selection?.Printer ?? CurrentPrinterName(snapshot);
        var maximum = FilamentSlots.Maximum(presetCatalog, printerName, snapshot.ConfigurationJson);
        // One slot per nozzle at least: native would top a removal straight back up.
        var minimum = FilamentSlots.Minimum(presetCatalog, printerName, snapshot.ConfigurationJson);

        var buttons = headerActions;
        var remove = HeaderTool("FilamentRemove", "delete_filament", count > minimum ? LocalText.Get("Remove the last filament")
            : minimum > 1 ? FilamentText("Keep at least {0} filaments, one for each nozzle.", minimum) : LocalText.Get("Keep at least one filament"), countEditable && count > minimum);
        remove.Click += (_, _) => RequestRemoveSlot(count - 1);
        var add = HeaderTool("FilamentAdd", "add_filament", count < maximum ? LocalText.Get("Add filament") : FilamentText("The printer's filament limit ({0}) has been reached.", maximum), countEditable && count < maximum);
        add.Click += (_, _) => RequestAddSlot();
        // Lix shows "Flushing volumes" in the filament title with two or more filaments. U1 uses separate toolheads; its filament
        // header has no flushing-volume matrix.
        if (!EditorSession.IsU1Printer(printerName) && !EditorSession.IsU1Printer(Config("printer_model")))
            buttons.Children.Add(FlushVolumesButton(count > 1 && !busy && !closing && (snapshot.ProjectAuthority is null ? snapshot.Presets is not null
            : ParameterReadOnlyReason(snapshot) is null && !FlushVolumeTable.EditedKeys.Any(snapshot.ProjectAuthority.PlateScopedKeys.Contains))));
        var sync = FilamentSyncButton(colourEditable);
        Avalonia.Automation.AutomationProperties.SetName(sync, LocalText.Get(SyncFilamentText));
        Avalonia.Automation.AutomationProperties.SetName(add, LocalText.Get("Add filament"));
        Avalonia.Automation.AutomationProperties.SetName(remove, LocalText.Get("Remove the last filament"));
        buttons.Children.Add(sync); buttons.Children.Add(add); buttons.Children.Add(remove);

        var compatible = FilamentSlots.CompatibleFilaments(presetCatalog, selection?.Printer ?? CurrentPrinterName(snapshot), selection?.Filaments ?? names);
        // An engine that cannot take user filament presets in a project gets only system presets offered there.
        if (snapshot.ProjectAuthority is not null && !editor.ProjectUserFilamentSupported)
        {
            EnsureUserPresets(snapshot);
            // While the user preset list is still loading, which names are user presets is not known yet: offer the current ones only
            // (the list is rebuilt when it arrives); a failed list falls back to the catalog, also while the retry is still running.
            compatible = userPresets is null && userPresetLoad is { IsCompleted: false } && !userPresetListFailed
                ? compatible.Where(names.Contains).ToArray()
                : FilamentSlots.WithoutUserFilaments(compatible, userPresets?.Filaments?.Select(x => x.Name), names);
        }
        // Lix's double columns (slot i in column i % 2), in a scrolled window at most three rows high.
        var rows = new AdaptiveCardGrid(2, 160) { Name = "FilamentSlots", ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 10, Margin = new Thickness(0, 2, 0, 4) };
        for (var r = 0; r < (count + 1) / 2; r++) rows.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var i = 0; i < count; i++)
        {
            Color color;
            if (i >= colours.Length || !Color.TryParse(colours[i], out color)) color = Colors.Gray;
            var preset = selection is not null ? selection.Filaments[i] : i < names.Length && names[i].Length != 0 ? names[i] : i < types.Length ? types[i] : "";
            var slot = CreateFilamentSlotRow(i, count, minimum, color, preset, compatible, countEditable, colourEditable, presetEditable);
            slot.Margin = new Thickness(0, 2, 0, 2);
            AddAt(rows, slot, row: i / 2, column: i % 2);
        }
        panel.Children.Add(rows);
        panel.Children.Add(CreateMixedFilamentList(colourEditable));
        if (FilamentSettingsInPanel && CreateFilamentSettings(snapshot) is { } settings) panel.Children.Add(settings);
        var hint = snapshot.ProjectAuthority is not null ? countEditable ? null : LocalText.Get(colourEditable ? ProjectColoursOnlyText : EditorSession.ProjectFilamentListUnsupported)
            : snapshot.Presets is null ? LocalText.Get(FilamentListNoPrinterHint) : selection is null ? LocalText.Get(FilamentListMismatchHint) : null;
        if (hint is not null)
            panel.Children.Add(new TextBlock { Name = "FilamentListHint", Text = hint, Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 0, 12, 4) });
        return panel;
    }

    private Button HeaderTool(string name, string icon, string tip, bool enabled)
    {
        var button = new Button { Name = name, Content = ShellStyles.Icon(icon, 16), IsEnabled = enabled,
            MinWidth = 28, MinHeight = 28, Padding = new Thickness(4), VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        button.Classes.Add("tool");
        ToolTip.SetTip(button, tip); ToolTip.SetShowOnDisabled(button, true);
        return button;
    }

    internal const string ProjectColoursOnlyText = "In a complete 3MF project only the filament colours can be changed here.";

    private const double FilamentSlotRowHeight = 34;

    private Control CreateFilamentSlotRow(int slot, int count, int minimum, Color color, string preset, IReadOnlyList<string> compatible, bool editable,
        bool colourEditable, bool presetEditable)
    {
        var number = (slot + 1).ToString(CultureInfo.InvariantCulture);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,24"), Height = 30, Name = "FilamentSlot_" + number };
        var chip = new Button { Name = "FilamentColour_" + number, Content = ShellStyles.FilamentBadge(color, number, 24, ShellStyles.SidebarFontSize), Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, IsEnabled = colourEditable };
        ToolTip.SetTip(chip, FilamentText("Filament {0}, color {1}", number, color.ToString().Replace("#FF", "#", StringComparison.Ordinal).ToUpperInvariant()));
        if (colourEditable) chip.Flyout = ColourFlyout(slot, color);
        row.Children.Add(chip);
        var items = (compatible.Contains(preset) || preset.Length == 0 ? compatible : compatible.Prepend(preset)).ToList();
        var shown = ModifiedLabel(preset, preset.Length != 0 && CurrentPresetEdits(editor.Document.Snapshot()).Slots.Contains(slot));
        if (shown != preset) items[items.IndexOf(preset)] = shown;
        var box = new ComboBox { Name = "FilamentPreset_" + number, ItemsSource = items.Count == 0 ? new[] { shown } : items, SelectedItem = shown,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, Height = 28, MinHeight = 28, Padding = new Thickness(5, 1),
            IsEnabled = presetEditable, MaxDropDownHeight = 360 };
        ToolTip.SetTip(box, preset);
        box.SelectionChanged += (_, _) =>
        {
            if (rebuildingSidebar || box.SelectedItem is not string label) return;
            var chosen = WithoutModifiedPrefix(label);
            if (chosen == preset) return;
            var latest = editor.Document.Snapshot();
            if (latest.ProjectAuthority is not null) { FilamentListOperation = CommitProjectSlotPresetAsync(slot, chosen); return; }
            if (latest.Presets is null) return;
            var edit = FilamentSlots.SetPreset(latest.Presets.Request, latest.ConfigurationJson, slot, chosen);
            FilamentListOperation = SwitchWithEditsAsync(LocalText.Get(SwitchFilamentTitle), latest, carry => CommitFilamentSlotsAsync(edit, carry, FilamentText("Filament {0}: {1}", number, chosen)));
        };
        if (presetEditable) AttachFilamentMenu(box, slot, preset, items.Select(WithoutModifiedPrefix).ToArray());
        AddAt(row, box, column: 1);
        var more = new Button { Name = "FilamentMore_" + number, Content = new TextBlock { Text = "⋯", FontSize = 14, FontWeight = FontWeight.Bold, Foreground = ThemePalette.Brush("#6B6B6B") },
            IsEnabled = !busy && !closing, Width = 26, MinWidth = 0, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        more.Classes.Add("tool");
        ToolTip.SetTip(more, LocalText.Get("More filament options"));
        var removeItem = new MenuItem { Header = FilamentText("Remove filament {0}", number), Name = "FilamentRemove_" + number, IsEnabled = editable && count > minimum };
        removeItem.Click += (_, _) => RequestRemoveSlot(slot);
        var colourItem = new MenuItem { Header = LocalText.Get("Change color"), Name = "FilamentRecolour_" + number, IsEnabled = colourEditable };
        colourItem.Click += (_, _) => chip.Flyout?.ShowAt(chip);
        var editItem = new MenuItem { Header = LocalText.Get("Edit"), Name = "FilamentEdit_" + number };
        editItem.Click += (_, _) => EditFilament(slot);
        var menu = new ContextMenu { ItemsSource = new object[] { editItem, colourItem, removeItem } };
        more.ContextMenu = menu;
        more.Click += (_, _) => menu.Open(more);
        AddAt(row, more, column: 2);
        return row;
    }

    private Flyout ColourFlyout(int slot, Color current)
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(4), Name = "FilamentColourPanel" };
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft, Content = panel };
        var swatches = new WrapPanel { Width = 6 * 30 };
        foreach (var hex in FilamentSlots.Palette.Concat(["#000000", "#C0C0C0", "#B5651D", "#1E3A8A"]).Distinct())
        {
            var c = Color.Parse(hex);
            var swatch = new Button { Name = "FilamentSwatch_" + hex.TrimStart('#'), Width = 26, Height = 26, Margin = new Thickness(2), Padding = new Thickness(0),
                Background = new SolidColorBrush(c), BorderBrush = new SolidColorBrush(c == current ? Colors.Black : Color.FromRgb((byte)(c.R * 0.6), (byte)(c.G * 0.6), (byte)(c.B * 0.6))),
                BorderThickness = new Thickness(c == current ? 2 : 1), CornerRadius = new CornerRadius(3) };
            ToolTip.SetTip(swatch, hex);
            swatch.Click += (_, _) => { flyout.Hide(); CommitColour(slot, hex); };
            swatches.Children.Add(swatch);
        }
        panel.Children.Add(swatches);
        var custom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new TextBox { Name = "FilamentColourHex", Text = "#" + current.R.ToString("X2", CultureInfo.InvariantCulture) + current.G.ToString("X2", CultureInfo.InvariantCulture) + current.B.ToString("X2", CultureInfo.InvariantCulture),
            Watermark = "#RRGGBB", MaxLength = 7, Height = 26, MinHeight = 26, Padding = new Thickness(6, 2) };
        var ok = new Button { Content = LocalText.Get("OK"), Name = "FilamentColourApply", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 2) };
        ok.Click += (_, _) =>
        {
            var hex = (text.Text ?? "").Trim();
            if (!hex.StartsWith('#')) hex = "#" + hex;
            if (!FilamentSlots.IsColour(hex)) { text.BorderBrush = Brushes.Firebrick; return; }
            flyout.Hide(); CommitColour(slot, hex);
        };
        custom.Children.Add(text); AddAt(custom, ok, column: 1);
        panel.Children.Add(custom);
        return flyout;
    }

    internal void CommitColour(int slot, string hex)
    {
        var latest = editor.Document.Snapshot();
        if (busy || closing) return;
        if (latest.ProjectAuthority is not null)
        {
            // The whole colour vector as one global-layer edit; native keeps filament_multi_colors in step.
            var colours = FilamentSlots.Colours(latest.ConfigurationJson).ToArray();
            if (slot < 0 || slot >= colours.Length) return;
            colours[slot] = hex.ToUpperInvariant();
            ParameterOperation = CommitParametersAsync("filament_colour", new Dictionary<string, string> { ["filament_colour"] = string.Join(';', colours) });
            return;
        }
        if (latest.Presets is null) return;
        FilamentListOperation = CommitFilamentSlotsAsync(FilamentSlots.SetColour(latest.Presets.Request, latest.ConfigurationJson, slot, hex), true,
            FilamentText("Filament {0}, color {1}", slot + 1, hex.ToUpperInvariant()));
    }

    private void RequestAddSlot()
    {
        var latest = editor.Document.Snapshot();
        if (busy || closing) return;
        if (latest.ProjectAuthority is not null)
        {
            var added = FilamentSlots.Count(latest.ConfigurationJson) + 1;
            FilamentListOperation = CommitProjectCountAsync(null, FilamentText("Filament {0} added.", added));
            return;
        }
        if (latest.Presets is null) return;
        FilamentListOperation = CommitFilamentSlotsAsync(FilamentSlots.Add(latest.Presets.Request, latest.ConfigurationJson), true,
            FilamentText("Filament {0} added.", latest.Presets.Request.Filaments.Length + 1));
    }

    internal void RequestRemoveSlot(int slot)
    {
        var latest = editor.Document.Snapshot();
        if (latest.ProjectAuthority is not null && !busy && !closing) { FilamentListOperation = RemoveSlotAsync(latest, slot); return; }
        if (latest.Presets is null || busy || closing
            || latest.Presets.Request.Filaments.Length <= FilamentSlots.Minimum(presetCatalog, latest.Presets.Request.Printer, latest.ConfigurationJson)) return;
        FilamentListOperation = RemoveSlotAsync(latest, slot);
    }

    private async Task RemoveSlotAsync(SceneSnapshot snapshot, int slot)
    {
        var users = FilamentSlots.UsersOf(snapshot.Geometry?.Json, slot + 1);
        if (users.Count != 0)
        {
            var colours = FilamentSlots.Colours(snapshot.ConfigurationJson);
            var color = slot < colours.Length && Color.TryParse(colours[slot], out var parsed) ? parsed : Colors.Gray;
            if (!await (FilamentRemoveConfirm ?? ((s, c, u) => ShowModal(BuildFilamentRemoveDialog(s, c, u))))(slot + 1, color, users)) { RefreshScene(); return; }
        }
        if (snapshot.ProjectAuthority is not null) { await CommitProjectCountAsync(slot, FilamentText("Filament {0} removed.", slot + 1)); return; }
        var latest = editor.Document.Snapshot();
        if (latest.Presets is null || slot >= latest.Presets.Request.Filaments.Length || latest.Presets.Request.Filaments.Length <= 1) { RefreshScene(); return; }
        await CommitFilamentSlotsAsync(FilamentSlots.Remove(latest.Presets.Request, latest.ConfigurationJson, slot), true,
            FilamentText("Filament {0} removed.", slot + 1));
    }

    /// <summary>Printer / filament preset switch: with modified parameters ask keep / discard / cancel first (keep carries the
    /// edits onto the recomposed configuration, discard starts from the new presets).</summary>
    /// <summary>Complete project: Keep / Discard / Cancel only when the slot has global-layer edits (Orca's sidebar never asks;
    /// our model mode asks before dropping edits), then project-filament-preset.</summary>
    private async Task CommitProjectSlotPresetAsync(int slot, string preset)
    {
        var latest = editor.Document.Snapshot();
        var choice = await editor.ProjectSlotHasEditsAsync(slot) ? await AskKeepEditsAsync(LocalText.Get(SwitchFilamentTitle), latest) : HeadChangeChoice.Discard;
        if (choice == HeadChangeChoice.Cancel || busy || closing) { RefreshScene(); return; }
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await (ProjectFilamentPresetCommitter ?? ((s, p, keep) => editor.SetProjectFilamentPresetAsync(s, p, keep)))(slot, preset, choice == HeadChangeChoice.Keep); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        RefreshScene();
        if (!result.IsSuccess) { status.Text = result.ErrorCode + ": " + result.Message; await ShowError(result.ErrorCode, result.Message); return; }
        status.Text = FilamentText("Filament {0}: {1}", slot + 1, preset);
    }

    private async Task CommitProjectCountAsync(int? removeSlot, string done)
    {
        if (busy || closing) { RefreshScene(); return; }
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await (ProjectFilamentCountCommitter ?? (slot => slot is { } s ? editor.RemoveProjectFilamentAsync(s) : editor.AddProjectFilamentAsync()))(removeSlot); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        RefreshScene();
        if (!result.IsSuccess) { status.Text = result.ErrorCode + ": " + result.Message; await ShowError(result.ErrorCode, result.Message); return; }
        status.Text = string.IsNullOrWhiteSpace(result.Message) ? done : FilamentText("{0}\n{1}", done, LocalText.Get(result.Message));
    }

    /// <summary>Complete project: preview, then a nozzle count change is refused, Keep / Discard / Cancel only when a preset that
    /// would be replaced has edits (as Orca Tab), then the switch.</summary>
    private async Task SwitchProjectPrinterAsync(string printer)
    {
        if (busy || closing) { RefreshScene(); return; }
        busy = true; UpdateAvailability();
        KernelResult<JsonElement> preview;
        try { preview = await (ProjectPrinterPreviewSource ?? (p => editor.PreviewProjectPrinterAsync(p)))(printer); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { preview = new(ErrorCode.WorkerExited, default, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (!preview.IsSuccess) { RefreshScene(); status.Text = preview.ErrorCode + ": " + preview.Message; await ShowError(preview.ErrorCode, preview.Message); return; }
        var data = preview.Value;
        if (data.TryGetProperty("nozzleCountChange", out var nozzles) && nozzles.ValueKind == JsonValueKind.True)
        { RefreshScene(); await ShowError(ErrorCode.Unsupported, LocalText.Get(PrinterNozzleChangeText)); return; }
        static bool Replaced(JsonElement preset) => preset.ValueKind == JsonValueKind.Object
            && preset.TryGetProperty("edited", out var edited) && edited.ValueKind == JsonValueKind.True
            && preset.TryGetProperty("compatible", out var compatible) && compatible.ValueKind == JsonValueKind.False;
        var editedReplaced = data.TryGetProperty("process", out var process) && Replaced(process)
            || data.TryGetProperty("filaments", out var filaments) && filaments.ValueKind == JsonValueKind.Array && filaments.EnumerateArray().Any(Replaced);
        var choice = editedReplaced ? await AskKeepEditsAsync(LocalText.Get(SwitchPrinterTitle), editor.Document.Snapshot()) : HeadChangeChoice.Discard;
        if (choice == HeadChangeChoice.Cancel || busy || closing) { RefreshScene(); return; }
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await (ProjectPrinterCommitter ?? ((p, transfer) => editor.SetProjectPrinterAsync(p, transfer)))(printer, choice == HeadChangeChoice.Keep); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        RefreshScene();
        if (!result.IsSuccess) { status.Text = result.ErrorCode + ": " + result.Message; await ShowError(result.ErrorCode, result.Message); return; }
        status.Text = string.IsNullOrWhiteSpace(result.Message) ? printer : FilamentText("{0}\n{1}", printer, LocalText.Get(result.Message));
        ShowNozzleFollowNotice(data, keptEdits: choice == HeadChangeChoice.Keep, printer);
    }

    private async Task SwitchWithEditsAsync(string title, SceneSnapshot snapshot, Func<bool, Task> commit)
    {
        var choice = await AskKeepEditsAsync(title, snapshot);
        if (choice == HeadChangeChoice.Cancel) { RefreshScene(); return; }
        await commit(choice == HeadChangeChoice.Keep);
    }

    private async Task<bool> CommitFilamentSlotsAsync(FilamentSlotEdit edit, bool carryEdits, string done)
    {
        if (busy || closing) { RefreshScene(); return false; }
        busy = true; UpdateAvailability();
        KernelResult<FilamentSlotsOutcome> result;
        try { result = await (FilamentSlotsCommitter ?? ((e, carry) => editor.ChangeFilamentSlotsAsync(e, carry)))(edit, carryEdits); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        finally { busy = false; }
        if (closing) return false;
        RefreshScene();
        if (!result.IsSuccess)
        {
            status.Text = result.ErrorCode + ": " + result.Message;
            if (DialogOwner.IsVisible) await ShowError(result.ErrorCode, result.Message);
            return false;
        }
        var outcome = result.Value!;
        var moved = outcome.Reassigned.Where(x => x.FromRemovedSlot).ToArray();
        var text = done;
        if (moved.Length != 0)
        {
            var objects = moved.Count(x => x.VolumeIndex < 0); var parts = moved.Length - objects;
            text = FilamentText("{0}\n{1}", text, FilamentText("Objects now using filament 1: {0}. Parts now following their object: {1}.", objects, parts));
        }
        if (outcome.Warning is { } warning) text = FilamentText("{0}\n{1}", text, LocalText.Get(warning));
        status.Text = text;
        return true;
    }

    internal static (Window Window, Task<bool> Accepted) BuildFilamentRemoveDialog(int slot, Color color, IReadOnlyList<FilamentUser> users)
    {
        var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var number = slot.ToString(CultureInfo.InvariantCulture);
        var window = new Window { Title = FilamentText("Remove filament {0}", number), Name = "FilamentRemoveDialog", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = ShellStyles.Surface };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(ShellStyles.FilamentBadge(color, number, 22, 12));
        title.Children.Add(new TextBlock { Text = FilamentText("Objects or parts using filament {0}: {1}", number, users.Count), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(title);
        var list = new StackPanel { Spacing = 2, Name = "FilamentRemoveUsers" };
        foreach (var user in users)
            list.Children.Add(new TextBlock { Text = FilamentText(user.VolumeIndex < 0 ? "• {0} (object → filament 1)" : "• {0} (part → follow object)", user.Name), TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(new Border { BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 6),
            Child = new ScrollViewer { MaxHeight = 180, Content = list } });
        panel.Children.Add(new TextBlock { Text = LocalText.Get("After removal, objects using this filament use filament 1, and parts follow their object. Later filament numbers move down by one. You can undo this change."), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, FontSize = 11 });
        var buttons = ShellStyles.DialogButtonRow(8);
        var remove = new Button { Content = LocalText.Get(RemoveFilamentText), Name = "FilamentRemoveConfirm", Padding = new Thickness(14, 4), IsDefault = true };
        remove.Click += (_, _) => { accepted.TrySetResult(true); window.Close(); };
        var cancel = new Button { Content = LocalText.Get("Cancel"), Name = "FilamentRemoveCancel", Padding = new Thickness(14, 4), IsCancel = true };
        cancel.Click += (_, _) => { accepted.TrySetResult(false); window.Close(); };
        buttons.Children.Add(remove); buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        window.Closed += (_, _) => accepted.TrySetResult(false);
        window.Content = panel;
        return (window, accepted.Task);
    }
}
