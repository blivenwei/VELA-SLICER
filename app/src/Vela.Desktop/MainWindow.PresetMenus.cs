using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Device;
using Vela.Application.FilamentSync;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop;

/// <summary>
/// Grouped preset menus of the sidebar, as upstream OrcaSlicer 2.5 PlaterPresetComboBox::update. Filament slots: the filaments
/// loaded on the printer's heads, "User presets" in one "Custom" submenu, "System presets" in one submenu per filament_vendor,
/// "Unsupported presets" in one disabled "Unsupported" submenu, then "Add/Remove filaments". Process: "User presets" and
/// "System presets", flat. The ComboBox stays the selection model (tests, slicer-cli); opening it shows this menu instead of
/// the flat list.
/// </summary>
public sealed partial class MainWindow
{
    internal const string ToolheadFilamentsText = "Toolhead filaments";
    internal const string AddRemoveFilamentsText = "Add/Remove filaments";

    /// <summary>The system filaments listed in the filament menus (upstream AppConfig "filaments"); test seam.</summary>
    internal InstalledFilamentStore InstalledFilaments { get; set; } = new(Path.Combine(DataRoot.Root, "preferences.json"));
    internal Func<IReadOnlyList<FilamentSyncEntry>>? LoadedFilamentSource { get; set; }
    /// <summary>"Add/Remove filaments" (rows, ticked names) → the ticked names, null = cancelled. Default: <see cref="BuildFilamentVisibilityDialog"/>.</summary>
    internal Func<IReadOnlyList<FilamentChoiceRow>, IReadOnlySet<string>, Task<IReadOnlyList<string>?>>? FilamentVisibilityPrompt { get; set; }
    internal ContextMenu? LastPresetMenu { get; private set; }
    private readonly ConditionalWeakTable<ComboBox, Func<ContextMenu?>> presetMenus = new();

    internal enum PresetMenuKind { Header, Loaded, Preset, Unsupported, Submenu, AddRemove }
    internal sealed record PresetMenuEntry(PresetMenuKind Kind, string Label, string? Preset = null,
        IReadOnlyList<PresetMenuEntry>? Children = null, FilamentSyncEntry? Loaded = null);
    internal sealed record FilamentChoiceRow(string Name, string Vendor, string Type);

    // ---- grouping (pure) ----

    /// <summary>filament_vendor of a catalog filament; an older engine sends none: the name's first word.</summary>
    internal static string FilamentVendor(PresetEntry? entry, string name)
    {
        if (entry?.FilamentVendor is { } vendor) return vendor.Trim().Trim('"');
        var space = name.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? name[..space] : name;
    }

    private static readonly string[] FirstVendors = ["", "Bambu", "Generic"];
    private static readonly string[] FirstTypes = ["PLA", "PETG", "ABS", "TPU"];

    /// <summary>Upstream order of system / unsupported filaments: vendors "", Bambu, Generic first, then types PLA, PETG, ABS, TPU
    /// first, then the name (byte order). Bambu's hard-coded name list is left out (no Bambu printers here).</summary>
    internal static IEnumerable<string> UpstreamFilamentOrder(IEnumerable<string> names, Func<string, string> vendor, Func<string, string> type)
    {
        static int Rank(string[] first, string value) { var i = Array.IndexOf(first, value); return i < 0 ? first.Length : i; }
        return names.OrderBy(n => Rank(FirstVendors, vendor(n))).ThenBy(n => Rank(FirstTypes, type(n))).ThenBy(n => n, StringComparer.Ordinal);
    }

    /// <summary>
    /// A filament slot's menu. <paramref name="choosable"/>: the presets the slot may take; <paramref name="users"/>: the user
    /// filament names; <paramref name="installed"/>: the visible system filaments (null = all); <paramref name="loaded"/>: the heads'
    /// filaments (empty heads skipped; none offline).
    /// </summary>
    internal static IReadOnlyList<PresetMenuEntry> FilamentMenuEntries(PresetCatalog? catalog, IReadOnlyList<string> choosable, IReadOnlySet<string> users,
        IReadOnlySet<string>? installed, string current, IReadOnlyList<FilamentSyncEntry> loaded)
    {
        var rows = new List<PresetMenuEntry>();
        var entries = new Dictionary<string, PresetEntry>(StringComparer.Ordinal);
        foreach (var f in catalog?.Filaments ?? []) entries.TryAdd(f.Name, f);
        string Vendor(string n) => FilamentVendor(entries.GetValueOrDefault(n), n);
        string Type(string n) => entries.GetValueOrDefault(n)?.FilamentType?.Trim().Trim('"') ?? "";
        PresetMenuEntry Header(string text) => new(PresetMenuKind.Header, LocalText.Get(text));

        var heads = loaded.Where(m => !m.IsNone).ToArray();
        if (heads.Length != 0)
        {
            rows.Add(Header(ToolheadFilamentsText));
            rows.AddRange(heads.Select(h => new PresetMenuEntry(PresetMenuKind.Loaded, h.Name, Loaded: h)));
        }
        var user = choosable.Where(users.Contains).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (user.Length != 0)
        {
            rows.Add(Header("User presets"));
            rows.Add(new(PresetMenuKind.Submenu, LocalText.Get("Custom"), Children: user.Select(n => new PresetMenuEntry(PresetMenuKind.Preset, n, n)).ToArray()));
        }
        var system = UpstreamFilamentOrder(choosable.Where(n => !users.Contains(n) && (InstalledFilamentStore.IsVisible(installed, n) || n == current)), Vendor, Type).ToArray();
        if (system.Length != 0)
        {
            rows.Add(Header("System presets"));
            foreach (var group in system.GroupBy(Vendor, StringComparer.Ordinal))
                rows.Add(new(PresetMenuKind.Submenu, group.Key.Length == 0 ? LocalText.Get("Unspecified") : group.Key,
                    Children: group.Select(n => new PresetMenuEntry(PresetMenuKind.Preset, n, n)).ToArray()));
        }
        var choosableSet = choosable.ToHashSet(StringComparer.Ordinal);
        var unsupported = UpstreamFilamentOrder(entries.Keys.Where(n => !choosableSet.Contains(n) && !n.EndsWith(" template", StringComparison.Ordinal)
            && (users.Contains(n) || InstalledFilamentStore.IsVisible(installed, n))), Vendor, Type).ToArray();
        if (unsupported.Length != 0)
        {
            rows.Add(Header("Unsupported presets"));
            rows.Add(new(PresetMenuKind.Submenu, LocalText.Get("Unsupported"),
                Children: unsupported.Select(n => new PresetMenuEntry(PresetMenuKind.Unsupported, n, n)).ToArray()));
        }
        rows.Add(new(PresetMenuKind.AddRemove, LocalText.Get(AddRemoveFilamentsText)));
        return rows;
    }

    internal static IReadOnlyList<PresetMenuEntry> ProcessMenuEntries(IReadOnlyList<string> user, IReadOnlyList<string> system, string current)
    {
        var rows = new List<PresetMenuEntry>();
        var known = user.Concat(system).ToHashSet(StringComparer.Ordinal);
        if (!known.Contains(current) && current.Length != 0) rows.Add(new(PresetMenuKind.Preset, current, current));
        if (user.Count != 0) { rows.Add(new(PresetMenuKind.Header, LocalText.Get("User presets"))); rows.AddRange(user.Select(n => new PresetMenuEntry(PresetMenuKind.Preset, n, n))); }
        if (system.Count != 0) { rows.Add(new(PresetMenuKind.Header, LocalText.Get("System presets"))); rows.AddRange(system.Select(n => new PresetMenuEntry(PresetMenuKind.Preset, n, n))); }
        return rows;
    }

    // ---- menu (Avalonia) ----

    private void AttachPresetMenu(ComboBox box, Func<ContextMenu?> build)
    {
        presetMenus.AddOrUpdate(box, build);
        void Open()
        {
            if (!box.IsEnabled || busy || closing || build() is not { } menu) return;
            LastPresetMenu = menu;
            menu.PlacementTarget = box;
            menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
            menu.MinWidth = box.Bounds.Width;
            menu.Open(box);
        }
        // The menu opens on the release, as the list of a ComboBox does: opened inside the press, the box still holds the press's
        // pointer capture and the menu was not closed by a click elsewhere (only Esc closed it).
        var pressed = false;
        box.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(box).Properties.IsLeftButtonPressed) return;
            e.Handled = true; pressed = true; box.Focus();
        }, RoutingStrategies.Tunnel);
        box.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            e.Handled = true;
            if (!pressed) return;
            pressed = false;
            e.Pointer.Capture(null);
            Open();
        }, RoutingStrategies.Tunnel);
        box.AddHandler(PointerCaptureLostEvent, (_, _) => pressed = false);
        // Keyboard (F4, Alt+Down, Enter): the list's popup is closed after it finished opening (closing it inside its own Opened event
        // re-enters the popup's layout until the stack overflows), then the menu opens.
        box.DropDownOpened += (_, _) => Dispatcher.UIThread.Post(() => { box.IsDropDownOpen = false; Open(); });
    }

    internal ContextMenu? PresetMenuFor(ComboBox box) => presetMenus.TryGetValue(box, out var build) ? LastPresetMenu = build() : null;

    private static readonly IBrush MenuHeaderBrush = ThemePalette.Brush("#8A8A8A");

    private ContextMenu BuildPresetMenu(IReadOnlyList<PresetMenuEntry> entries, string current, Action<PresetMenuEntry> chosen, string name)
    {
        Control Tick() => new TextBlock { Text = "✓", Foreground = ShellStyles.Accent, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center };
        MenuItem Item(PresetMenuEntry e)
        {
            var item = new MenuItem { Header = e.Label, Tag = e, IsEnabled = e.Kind is not PresetMenuKind.Unsupported };
            if (e.Kind == PresetMenuKind.Submenu)
            {
                item.ItemsSource = e.Children!.Select(Item).ToArray();
                if (e.Children!.Any(c => c.Preset == current)) item.Icon = Tick();
                return item;
            }
            if (e.Kind == PresetMenuKind.Loaded && e.Loaded is { } head)
            {
                item.Icon = ShellStyles.FilamentBadge(Color.TryParse(head.Colour, out var c) ? c : Colors.Gray, (head.Index + 1).ToString(CultureInfo.InvariantCulture), 18, 10);
                ToolTip.SetTip(item, FilamentText("Toolhead {0}: {1} {2}", head.Index + 1, head.Name, head.Colour));
            }
            else if (e.Preset is not null && e.Preset == current) item.Icon = Tick();
            if (e.Kind == PresetMenuKind.Unsupported) ToolTip.SetTip(item, LocalText.Get("Not compatible with the current printer"));
            if (item.IsEnabled) item.Click += (_, args) => { args.Handled = true; chosen(e); };
            return item;
        }
        var items = new List<Control>();
        foreach (var e in entries)
        {
            if (e.Kind == PresetMenuKind.Header)
            {
                if (items.Count != 0) items.Add(new Separator());
                items.Add(new MenuItem { Header = new TextBlock { Text = e.Label, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = MenuHeaderBrush }, Tag = e, IsEnabled = false });
            }
            else if (e.Kind == PresetMenuKind.AddRemove)
            {
                items.Add(new Separator());
                var add = new MenuItem { Header = "-- " + e.Label + " --", Tag = e, Name = "FilamentAddRemove" };
                add.Click += (_, args) => { args.Handled = true; chosen(e); };
                items.Add(add);
            }
            else items.Add(Item(e));
        }
        return new ContextMenu { Name = name, ItemsSource = items, MaxHeight = 560 };
    }

    // ---- filament slot ----

    private IReadOnlyList<FilamentSyncEntry> LoadedFilaments()
    {
        if (LoadedFilamentSource is { } source) return source();
        return deviceMonitor?.Current is { Connection: DeviceConnectionState.Connected, Status: { } status } ? FilamentSyncService.MachineEntries(status) : [];
    }

    private IReadOnlySet<string> UserFilamentNames() => (userPresets?.Filaments ?? []).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);

    private void AttachFilamentMenu(ComboBox box, int slot, string preset, IReadOnlyList<string> choosable)
    {
        AttachPresetMenu(box, () => BuildPresetMenu(FilamentMenuEntries(presetCatalog, choosable, UserFilamentNames(), InstalledFilaments.Load(), preset, LoadedFilaments()),
            preset, e =>
            {
                switch (e.Kind)
                {
                    case PresetMenuKind.Preset:
                        var label = box.ItemsSource?.OfType<string>().FirstOrDefault(x => WithoutModifiedPrefix(x) == e.Preset);
                        if (label is not null) box.SelectedItem = label;
                        break;
                    case PresetMenuKind.Loaded:
                        ChooseLoadedFilament(slot, e.Loaded!);
                        break;
                    case PresetMenuKind.AddRemove:
                        FilamentListOperation = EditVisibleFilamentsAsync();
                        break;
                }
            }, "FilamentMenu_" + (slot + 1).ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>A head's filament for slot <paramref name="slot"/>: the slot takes the preset the sync would pick for it
    /// (<see cref="FilamentSyncService.ResolvePreset"/>; none found: the preset stays) and the head's colour, as one change. The head
    /// mapping is not changed (2.4.1 also writes filament_extruder_map).</summary>
    internal Task? ChooseLoadedFilament(int slot, FilamentSyncEntry head)
    {
        var latest = editor.Document.Snapshot();
        if (busy || closing) return null;
        var printer = latest.Presets?.Request.Printer ?? CurrentPrinterName(latest);
        var preset = FilamentSyncService.ResolvePreset(presetCatalog, printer, head.Name, head.Type);
        var colour = Hex(head.Colour);
        var done = FilamentText("Filament {0}: {1}", slot + 1, preset ?? head.Name);
        if (latest.ProjectAuthority is not null) return FilamentListOperation = ChooseLoadedProjectFilamentAsync(slot, preset, colour);
        if (latest.Presets is not { Request: var request } || slot >= request.Filaments.Length) return null;
        var filaments = request.Filaments.ToArray();
        if (preset is not null) filaments[slot] = preset;
        var colours = FilamentSyncService.DesignEntries(latest.ConfigurationJson).Select(d => d.Colour).ToArray();
        if (colours.Length != filaments.Length) return null;
        colours[slot] = colour;
        var edit = FilamentSlots.Replace(request, latest.ConfigurationJson, Enumerable.Range(0, filaments.Length).ToArray(), filaments, colours);
        return FilamentListOperation = filaments[slot] == request.Filaments[slot]
            ? CommitFilamentSlotsAsync(edit, true, done)
            : SwitchWithEditsAsync(LocalText.Get(SwitchFilamentTitle), latest, carry => CommitFilamentSlotsAsync(edit, carry, done));
    }

    private async Task ChooseLoadedProjectFilamentAsync(int slot, string? preset, string colour)
    {
        var names = Config("filament_settings_id").Split(';', StringSplitOptions.TrimEntries).Select(x => x.Trim('"')).ToArray();
        if (preset is not null && (slot >= names.Length || names[slot] != preset)) await CommitProjectSlotPresetAsync(slot, preset);
        if (closing || busy) return;
        CommitColour(slot, colour);
        if (ParameterOperation is { } colourChange) await colourChange;
    }

    // ---- Add/Remove filaments ----

    /// <summary>"Add/Remove filaments": the system filaments of the current printer with check boxes; the ticked ones are saved to
    /// the "filaments" section. Names of other printers keep their state (all visible while nothing was saved).</summary>
    internal async Task EditVisibleFilamentsAsync()
    {
        if (presetCatalog is not { } catalog || closing) return;
        var snapshot = editor.Document.Snapshot();
        var printer = snapshot.Presets?.Request.Printer ?? CurrentPrinterName(snapshot);
        var users = UserFilamentNames();
        var entries = catalog.Filaments.GroupBy(f => f.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var names = (catalog.Printers.FirstOrDefault(p => p.Name == printer)?.CompatibleFilaments ?? []).Where(n => !users.Contains(n)).Distinct(StringComparer.Ordinal);
        string Vendor(string n) => FilamentVendor(entries.GetValueOrDefault(n), n);
        string Type(string n) => entries.GetValueOrDefault(n)?.FilamentType?.Trim().Trim('"') ?? "";
        var rows = UpstreamFilamentOrder(names, Vendor, Type).Select(n => new FilamentChoiceRow(n, Vendor(n), Type(n))).ToArray();
        if (rows.Length == 0) return;
        var installed = InstalledFilaments.Load();
        var ticked = rows.Where(r => InstalledFilamentStore.IsVisible(installed, r.Name)).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var chosen = await (FilamentVisibilityPrompt ?? ((r, t) => ShowModal(BuildFilamentVisibilityDialog(r, t))))(rows, ticked);
        if (chosen is null || closing) return;
        var shown = rows.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var keep = installed ?? catalog.Filaments.Select(f => f.Name).Where(n => !users.Contains(n)).ToHashSet(StringComparer.Ordinal);
        var saved = InstalledFilaments.Save(keep.Where(n => !shown.Contains(n)).Concat(chosen));
        if (!saved.IsSuccess) { await ShowError(saved.ErrorCode, saved.Message); return; }
        RefreshScene();
    }

    /// <summary>The "Add/Remove filaments" window: vendor and type filters, select all / clear all (the filtered rows), one check box
    /// per filament grouped by vendor, OK (at least one ticked) and Cancel.</summary>
    internal static (Window Window, Task<IReadOnlyList<string>?> Result) BuildFilamentVisibilityDialog(IReadOnlyList<FilamentChoiceRow> rows, IReadOnlySet<string> ticked)
    {
        var result = new TaskCompletionSource<IReadOnlyList<string>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var all = LocalText.Get("All");
        var vendor = new ComboBox { Name = "FilamentVisibilityVendor", ItemsSource = rows.Select(r => r.Vendor).Distinct().Prepend(all).ToArray(), SelectedIndex = 0, MinWidth = 140 };
        var type = new ComboBox { Name = "FilamentVisibilityType", ItemsSource = rows.Select(r => r.Type).Where(t => t.Length != 0).Distinct().Order(StringComparer.Ordinal).Prepend(all).ToArray(), SelectedIndex = 0, MinWidth = 110 };
        var selectAll = new Button { Name = "FilamentVisibilityAll", Content = LocalText.Get("Select all"), Padding = new Thickness(10, 3) };
        var clearAll = new Button { Name = "FilamentVisibilityNone", Content = LocalText.Get("Clear all"), Padding = new Thickness(10, 3) };
        var filters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 10) };
        filters.Children.Add(new TextBlock { Text = LocalText.Get("Vendor"), VerticalAlignment = VerticalAlignment.Center });
        filters.Children.Add(vendor);
        filters.Children.Add(new TextBlock { Text = LocalText.Get("Type"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        filters.Children.Add(type);
        filters.Children.Add(selectAll); filters.Children.Add(clearAll);

        var boxes = new List<(CheckBox Box, FilamentChoiceRow Row, Control Group)>();
        var list = new StackPanel { Name = "FilamentVisibilityList", Spacing = 2 };
        var headers = new List<(TextBlock Header, string Vendor)>();
        foreach (var group in rows.GroupBy(r => r.Vendor))
        {
            var header = new TextBlock { Text = group.Key, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 2) };
            headers.Add((header, group.Key)); list.Children.Add(header);
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var row in group)
            {
                var box = new CheckBox { Content = row.Name, Tag = row.Name, IsChecked = ticked.Contains(row.Name), Width = 300, Margin = new Thickness(4, 1) };
                ToolTip.SetTip(box, row.Name);
                wrap.Children.Add(box); boxes.Add((box, row, wrap));
            }
            list.Children.Add(wrap);
        }
        var ok = new Button { Name = "FilamentVisibilityOk", Content = LocalText.Get("OK"), Padding = new Thickness(16, 4), IsDefault = true, Background = ShellStyles.Accent, Foreground = Brushes.White };
        var cancel = new Button { Name = "FilamentVisibilityCancel", Content = LocalText.Get("Cancel"), Padding = new Thickness(16, 4), IsCancel = true };
        var count = new TextBlock { Name = "FilamentVisibilityCount", Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center };
        void Update()
        {
            var n = boxes.Count(b => b.Box.IsChecked == true);
            ok.IsEnabled = n > 0;
            count.Text = string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} of {1} filaments selected"), n, boxes.Count);
        }
        void Filter()
        {
            var v = vendor.SelectedItem as string; var t = type.SelectedItem as string;
            foreach (var (box, row, _) in boxes) box.IsVisible = (v == all || row.Vendor == v) && (t == all || row.Type == t);
            foreach (var (header, name) in headers) header.IsVisible = boxes.Any(b => b.Row.Vendor == name && b.Box.IsVisible);
        }
        foreach (var b in boxes) b.Box.IsCheckedChanged += (_, _) => Update();
        vendor.SelectionChanged += (_, _) => Filter();
        type.SelectionChanged += (_, _) => Filter();
        selectAll.Click += (_, _) => { foreach (var b in boxes.Where(b => b.Box.IsVisible)) b.Box.IsChecked = true; };
        clearAll.Click += (_, _) => { foreach (var b in boxes.Where(b => b.Box.IsVisible)) b.Box.IsChecked = false; };
        Update();

        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right); bottom.Children.Add(buttons); bottom.Children.Add(count);
        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(filters, Dock.Top); root.Children.Add(filters);
        var hint = new TextBlock { Text = LocalText.Get("Ticked filaments are listed in the filament dropdowns. A filament in use stays listed."), Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        DockPanel.SetDock(hint, Dock.Bottom); root.Children.Add(hint);
        root.Children.Add(new Border { BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4),
            Child = new ScrollViewer { Content = list, MaxHeight = 460 } });
        var window = new Window { Name = "FilamentVisibilityWindow", Title = LocalText.Get(AddRemoveFilamentsText), Width = 720, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = ShellStyles.Surface, Content = root };
        ok.Click += (_, _) => { result.TrySetResult(boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Row.Name).ToArray()); window.Close(); };
        cancel.Click += (_, _) => { result.TrySetResult(null); window.Close(); };
        window.Closed += (_, _) => result.TrySetResult(null);
        return (window, result.Task);
    }

    // ---- process ----

    /// <summary>Complete project: Transfer / Discard / Cancel only when the project layer holds process edits, then
    /// project-process-preset. Test seams below.</summary>
    internal Func<string, bool, Task<KernelResult>>? ProjectProcessCommitter { get; set; }
    internal Func<Task<bool>>? ProjectProcessEditsSource { get; set; }

    private bool ProjectProcessEditable => ProjectProcessCommitter is not null || editor.ProjectProcessSupported;

    private async Task SelectProjectProcessAsync(string process)
    {
        var snapshot = editor.Document.Snapshot();
        var edited = await (ProjectProcessEditsSource ?? (() => editor.ProjectProcessHasEditsAsync()))();
        // "Automatically transfer modified value" keeps the edits of a process switch without asking; off, the question as before.
        var choice = !edited ? HeadChangeChoice.Discard
            : (AppPreferences.Loaded ?? AppPreferences.Current).AutoTransfer ? HeadChangeChoice.Keep
            : await AskKeepEditsAsync(LocalText.Get(SwitchProcessTitle), snapshot);
        if (choice == HeadChangeChoice.Cancel || busy || closing) { RefreshScene(); return; }
        await RunPresetStep(() => (ProjectProcessCommitter ?? ((p, transfer) => editor.SetProjectProcessPresetAsync(p, transfer)))(process, choice == HeadChangeChoice.Keep));
        if (!closing && string.IsNullOrEmpty(status.Text)) status.Text = process;
    }
}
