using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// Multi-head printers (Bambu-style): head cards in the printer area (diameter / flow per head, filaments mapped
// to the head) and a head selector over the process tabs. Diameter and flow are preset composition inputs
// (printerOverrides nozzle_diameter / projectOverrides nozzle_volume_type through orca_select_presets_json);
// they are never written through configure.
public sealed partial class MainWindow
{
    internal const string EditInPrinterPreset = "Edit this in the printer preset.";
    internal const string SyncToAllHeadsText = "Sync to all heads";
    private static string HeadText(string source, params object?[] args) => string.Format(CultureInfo.CurrentCulture, LocalText.Get(source), args);
    private const string HeadNozzleLead = "Changing the nozzle for {0} will use its preset values. You have {1} modified settings:",
        HeadNozzleHint = "Keep: keep your edits where the new nozzle supports them. Other settings use the new preset values.\nDiscard: use all values from the new preset.",
        HeadNozzleTitle = "Change nozzle for {0}";
    private static readonly IBrush CardBorder = ThemePalette.Brush("#DCDCDC");
    private int selectedHead;
    private IReadOnlyList<string>? nozzleDiameterOptions;
    private KernelResult? nozzleOptionsFailure;
    private Task? nozzleOptionsLoad;
    private bool skipNozzleRetryOnce;
    internal Func<Task<KernelResult<IReadOnlyList<string>>>>? NozzleDiameterSource { get; set; }
    internal Func<PresetSelection, Task<KernelResult>>? HeadPresetSelector { get; set; }
    internal Func<string, string, Task<bool>>? ConfirmAction { get; set; }
    internal Task? HeadOperation { get; private set; }
    internal Task? NozzleOptionsLoad => nozzleOptionsLoad;

    private string[] HeadDiameters() => Config("nozzle_diameter").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private string? PrintExtruderMap() => configuration.ValueKind == JsonValueKind.Object && configuration.TryGetProperty("print_extruder_id", out var ids) && ids.ValueKind == JsonValueKind.String ? ids.GetString() : null;
    // The extruder pages are named "Extruder %d"; the Chinese catalogs leave it untranslated, the supplements give the app's own "头 %1%".
    internal const string HeadNameText = "Extruder %1%";
    internal static string HeadName(int head) => LocalText.Get(HeadNameText).Replace("%1%", (head + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private string? HeadPresetReadOnlyReason(SceneSnapshot snapshot) =>
        snapshot.ProjectAuthority is not null || snapshot.Presets is null ? LocalText.Get(EditInPrinterPreset)
        : nozzleOptionsFailure is not null ? LocalText.Get("Nozzle choices could not be loaded. You can edit the nozzle in the printer preset.")
        : null;

    // ---- head cards ----

    private Control CreateHeadCards(SceneSnapshot snapshot)
    {
        var heads = HeadDiameters();
        if (heads.Length <= 1) return NozzlePresetSelector(snapshot) ?? ValueRow("Nozzle diameter", Config("nozzle_diameter"));
        EnsureNozzleOptions(snapshot);
        var volumes = Config("nozzle_volume_type").Split(',', StringSplitOptions.TrimEntries);
        var extruderTypes = Config("extruder_type").Split(',', StringSplitOptions.TrimEntries);
        var filamentMap = Config("filament_map").Split(',', StringSplitOptions.TrimEntries);
        var colours = Config("filament_colour").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var readOnly = HeadPresetReadOnlyReason(snapshot);
        var grid = new AdaptiveCardGrid(4, 96) { Margin = new Thickness(2, 2), Name = "HeadCards", ColumnSpacing = 6, RowSpacing = 6 };
        var columns = Math.Min(4, heads.Length);
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (var r = 0; r < (heads.Length + columns - 1) / columns; r++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var h = 0; h < heads.Length; h++)
        {
            var volume = h < volumes.Length && volumes[h].Length != 0 ? volumes[h] : "Standard";
            var flows = HeadSettings.FlowOptions(Config("extruder_variant_list"), h, Config("printer_extruder_variant"), h < extruderTypes.Length ? extruderTypes[h] : "Direct Drive");
            var chips = Enumerable.Range(0, filamentMap.Length).Where(f => filamentMap[f] == (h + 1).ToString(CultureInfo.InvariantCulture)).ToArray();
            AddAt(grid, HeadCard(snapshot, h, heads, volumes, heads[h], volume, flows, chips, colours, readOnly), row: h / columns, column: h % columns);
        }
        // Complete project: the head cards are read-only and the printer list shows one row per model, so the model's other nozzle
        // presets are chosen above the cards.
        if (readOnly is not null && snapshot.ProjectAuthority is not null && NozzlePresetSelector(snapshot) is { } selector)
            return new StackPanel { Spacing = 4, Children = { selector, grid } };
        return grid;
    }

    private Control HeadCard(SceneSnapshot snapshot, int head, string[] diameters, string[] volumes, string diameter, string volume,
        IReadOnlyList<string> flows, int[] chips, string[] colours, string? readOnly)
    {
        var selected = head == selectedHead;
        var body = new StackPanel { Spacing = 2, Margin = new Thickness(head == 0 ? 0 : 8, 0, 2, 0) };
        var colour = Colors.DimGray;
        if (chips.FirstOrDefault(-1) is var f && f >= 0 && f < colours.Length && Color.TryParse(colours[f], out var filamentColour)) colour = filamentColour;
        var number = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { ShellStyles.FilamentBadge(colour, (head + 1).ToString(CultureInfo.InvariantCulture), 22, ShellStyles.SidebarFontSize),
                    new TextBlock { Text = LocalText.Get("Head %1%").Replace("%1%", (head + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
                        Foreground = selected ? ShellStyles.AccentText : ShellStyles.Ink, VerticalAlignment = VerticalAlignment.Center } } },
            Name = "SelectHead_" + (head + 1), Padding = new Thickness(0), MinWidth = 28, MinHeight = 28,
            HorizontalAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(number, HeadName(head));
        AutomationProperties.SetName(number, HeadName(head));
        AutomationProperties.SetItemStatus(number, selected ? LocalText.Get("Selected") : "");
        number.Click += (_, _) => { if (selectedHead != head) { selectedHead = head; RefreshScene(); } };
        body.Children.Add(number);
        body.Children.Add(new TextBlock { Text = LocalText.Get("Diameter"), Foreground = ShellStyles.MutedInk, FontSize = ShellStyles.SidebarSecondaryFontSize });
        IReadOnlyList<string> diameterOptions = nozzleDiameterOptions is { } loaded && loaded.Contains(diameter) ? loaded : new[] { diameter };
        var diameterBox = HeadCombo("HeadDiameter_" + (head + 1), diameterOptions, diameter, v => v + " mm",
            readOnly is null && nozzleDiameterOptions is not null, readOnly ?? (nozzleDiameterOptions is null ? LocalText.Get(EditInPrinterPreset) : null),
            value => ChangeHeadPreset(snapshot, "nozzle_diameter", string.Join(",", diameters), diameters.Length, head, value));
        var flowOptions = flows.Contains(volume) ? flows : flows.Append(volume).ToArray();
        var flowBox = HeadCombo("HeadFlow_" + (head + 1), flowOptions, volume, v => LocalText.Get(v),
            readOnly is null && flowOptions.Count > 1, readOnly ?? (flowOptions.Count > 1 ? null : LocalText.Get(EditInPrinterPreset)),
            value => ChangeHeadPreset(snapshot, "nozzle_volume_type", string.Join(",", volumes), diameters.Length, head, value));
        AutomationProperties.SetName(diameterBox, HeadText("{0} nozzle diameter", HeadName(head)));
        AutomationProperties.SetName(flowBox, HeadText("{0} nozzle flow", HeadName(head)));
        diameterBox.FontSize = ShellStyles.SidebarFontSize;
        flowBox.FontSize = ShellStyles.SidebarFontSize;
        body.Children.Add(diameterBox); body.Children.Add(flowBox);
        return new Border { Child = body, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(head == 0 ? 0 : 1, 0, 0, 0),
            Background = ShellStyles.Surface, Name = "HeadCard_" + (head + 1) };
    }

    private ComboBox HeadCombo(string name, IReadOnlyList<string> values, string current, Func<string, string> display, bool enabled, string? tip, Action<string> changed)
    {
        var items = values.Select(v => new ComboBoxItem { Content = display(v), Tag = v }).ToList();
        var box = new ComboBox { Name = name, ItemsSource = items, SelectedItem = items.First(x => (string)x.Tag! == current), IsEnabled = enabled,
            MinWidth = 0, MinHeight = 26, Height = 26, Padding = new Thickness(6, 1), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        box.Styles.Add(new Style(x => x.OfType<TextBlock>()) { Setters = { new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis) } });
        ToolTip.SetTip(box, display(current) + (tip is null ? "" : "\n" + tip)); ToolTip.SetShowOnDisabled(box, true);
        box.SelectionChanged += (_, _) => { if (!rebuildingSidebar && box.SelectedItem is ComboBoxItem { Tag: string value } && value != current) changed(value); };
        return box;
    }

    private void EnsureNozzleOptions(SceneSnapshot snapshot)
    {
        if (nozzleDiameterOptions is not null || nozzleOptionsLoad is { IsCompleted: false } || closing || snapshot.Presets is null) return;
        if (nozzleOptionsFailure is not null && skipNozzleRetryOnce) { skipNozzleRetryOnce = false; return; }
        nozzleOptionsLoad = LoadNozzleOptionsAsync(snapshot.Presets.Request.Vendor);
    }

    private async Task LoadNozzleOptionsAsync(string vendor)
    {
        KernelResult<IReadOnlyList<string>> result;
        try
        {
            if (NozzleDiameterSource is { } source) result = await source();
            else
            {
                var catalog = await editor.GetPresetCatalogAsync(vendor);
                result = catalog.IsSuccess ? new(ErrorCode.Success, HeadSettings.NozzleDiameters(catalog.Value!, Config("printer_model"))) : new(catalog.ErrorCode, null, catalog.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, null, ex.Message); }
        if (closing) return;
        if (result.IsSuccess && result.Value is { Count: > 0 }) { nozzleDiameterOptions = result.Value; nozzleOptionsFailure = null; }
        else { nozzleOptionsFailure = result.IsSuccess ? new(ErrorCode.Unsupported, "No nozzle presets for this printer model.") : new(result.ErrorCode, result.Message); skipNozzleRetryOnce = true; }
        PostRefreshScene();
    }

    private void ChangeHeadPreset(SceneSnapshot snapshot, string key, string current, int heads, int head, string value)
    {
        if (busy || closing || snapshot.Presets is null) { RefreshScene(); return; }
        HeadOperation = ChangeHeadPresetAsync(snapshot, key, current, heads, head, value);
    }

    internal enum HeadChangeChoice { Keep, Discard, Cancel }
    internal const string KeepEditsText = "Keep edits", DiscardEditsText = "Discard edits", CancelText = "取消"; // legacy shared caption; this dialog localizes the English Cancel source below
    internal const string HeadChangeFilamentText = "Filament", HeadChangeColumnText = "Preset → current";
    internal const string KeepEditsLeadText = "The new preset may change your settings. You have {0} modified settings:",
        KeepEditsHintText = "Keep: keep your edits where the new preset supports them. Other settings use the new preset values.\nDiscard: use all values from the new preset.",
        SwitchPrinterTitle = "Switch printer", SwitchFilamentTitle = "Switch filament preset", SwitchProcessTitle = "Switch process preset";
    /// <summary>A modified key. Changes: one "owner: preset → current" line per head/filament whose items differ (per-extruder and
    /// per-filament vectors); null for scalars and vectors without a known layout.</summary>
    internal sealed record ModifiedParameter(string Key, string Label, string Preset, string Current, IReadOnlyList<string>? Changes = null)
    {
        public string ChangeText => Changes is { Count: > 0 } lines ? string.Join("\n", lines) : Preset + " → " + Current;
    }
    /// <summary>Keep / discard / cancel for a head change while parameters are modified (title, modified keys).</summary>
    internal Func<string, IReadOnlyList<ModifiedParameter>, Task<HeadChangeChoice>>? HeadChangeChoiceAction { get; set; }
    /// <summary>Keys native rejected while keeping edits (title, rejections).</summary>
    internal Func<string, IReadOnlyList<ParameterRejection>, Task>? NoticeAction { get; set; }

    /// <summary>Modified keys of a snapshot (configuration vs preset baseline), labelled from the option schema. Only keys a settings
    /// page shows; <paramref name="hidden"/> counts the others.</summary>
    private IReadOnlyList<ModifiedParameter> ModifiedParameters(SceneSnapshot snapshot) => ModifiedParameters(snapshot, out _);

    private IReadOnlyList<ModifiedParameter> ModifiedParameters(SceneSnapshot snapshot, out int hidden)
    {
        hidden = 0;
        if (snapshot.PresetBaselineJson is not { } baselineJson) return [];
        using var baseline = JsonDocument.Parse(baselineJson);
        using var current = JsonDocument.Parse(snapshot.ConfigurationJson);
        var result = new List<ModifiedParameter>();
        foreach (var property in current.RootElement.EnumerateObject())
        {
            if (property.Name.StartsWith("u1tco_", StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.String) continue;
            if (!baseline.RootElement.TryGetProperty(property.Name, out var preset) || preset.ValueKind != JsonValueKind.String || preset.GetString() == property.Value.GetString()) continue;
            if (!SettingsPageKeys.All.Contains(property.Name)) { hidden++; continue; }
            result.Add(new(property.Name, ParameterDisplayName(property.Name), preset.GetString()!, property.Value.GetString()!,
                VectorChanges(property.Name, preset.GetString()!, property.Value.GetString()!, current.RootElement)));
        }
        return result;
    }

    /// <summary>Per head or per filament lines for the owners whose items changed; null when the layout is unknown.</summary>
    private IReadOnlyList<string>? VectorChanges(string key, string preset, string current, JsonElement config)
    {
        if (parameterSchema is null || !parameterSchema.TryGetValue(key, out var definition) || !definition.IsVector) return null;
        var (mapKey, owner) = definition.VectorScope switch
        {
            "extruder" => ("print_extruder_id", (Func<int, string>)HeadName),
            "filament" => ("filament_self_index", (Func<int, string>)(f => HeadText("Filament {0}", f + 1))),
            _ => (null, null!)
        };
        if (mapKey is null) return null;
        var before = ParameterValues.Items(preset);
        var after = ParameterValues.Items(current);
        if (before.Length != after.Length || after.Length < 2) return null;
        var map = config.TryGetProperty(mapKey, out var ids) && ids.ValueKind == JsonValueKind.String ? ids.GetString() : null;
        var owners = definition.VectorScope == "extruder" ? Math.Max(1, Config("nozzle_diameter").Split(',').Length) : after.Length;
        var lines = new List<string>();
        var covered = new HashSet<int>();
        for (var o = 0; o < owners; o++)
        {
            var items = definition.VectorScope == "extruder" ? ParameterValues.HeadItemIndices(map, o, after.Length) : ParameterValues.FilamentItemIndices(map, o, after.Length);
            covered.UnionWith(items);
            string Shown(string[] values) => string.Join(",", items.Select(i => values[i].Trim()).Distinct());
            if (items.Any(i => before[i].Trim() != after[i].Trim())) lines.Add(HeadText("{0}: {1} → {2}", owner(o), Shown(before), Shown(after)));
        }
        // Items no owner claims (a layout this mapping does not know) fall back to the whole value.
        return covered.Count == after.Length && lines.Count != 0 ? lines : null;
    }

    // Outside the sidebar a label such as "Enable" (enable_prime_tower) says nothing, so these lists name the sidebar group first
    // ("Prime tower · Enable"), as the original's unsaved-changes tree shows page > group > option.
    internal string ParameterDisplayName(string key)
    {
        if (parameterSchema is null || !parameterSchema.TryGetValue(key, out var definition)) return key;
        var label = LocalText.Get(ParameterLabel(definition));
        var group = SidebarGroupOf(key) is { } title ? LocalText.Get(title) : null;
        if (group is null) return ConversionParameterName(definition);
        return group == label ? label : group + " · " + label;
    }

    private static string? SidebarGroupOf(string key) =>
        ParameterPages.SelectMany(p => p.Groups).FirstOrDefault(g => g.Lines.Any(l => l.Keys.Contains(key)))?.Title;

    internal static string RejectedText(IReadOnlyList<ParameterRejection> rejected) =>
        string.Join("\n", rejected.Select(r => r.Key + " — " + r.ErrorCode + (string.IsNullOrWhiteSpace(r.Message) ? "" : ": " + LocalText.Get(r.Message))));

    private Task ChangeHeadPresetAsync(SceneSnapshot snapshot, string key, string current, int heads, int head, string value)
    {
        PresetSelection selection;
        try { selection = HeadSettings.WithHeadValue(snapshot.Presets!.Request, key, current, heads, head, value); }
        catch (ArgumentException ex) { status.Text = HeadText("{0} — {1}: {2}", HeadName(head), ErrorCode.InvalidArgument, LocalText.Get(ex.Message)); RefreshScene(); return Task.CompletedTask; }
        return ReselectWithEditsAsync(HeadName(head), snapshot, selection,
            HeadText(HeadNozzleLead, HeadName(head), "{0}"), LocalText.Get(HeadNozzleHint), HeadText(HeadNozzleTitle, HeadName(head)));
    }

    /// <summary>Keep / discard / cancel before a preset change while parameters are modified; Discard (no question) without modifications.</summary>
    private async Task<HeadChangeChoice> AskKeepEditsAsync(string title, SceneSnapshot snapshot, string? lead = null, string? hint = null, string? windowTitle = null)
    {
        if (snapshot.PresetBaselineJson is not { } baseline || baseline == snapshot.ConfigurationJson) return HeadChangeChoice.Discard;
        var modified = ModifiedParameters(snapshot, out var hidden);
        // Only keys no settings page shows changed (the dragged tower position, ...): keep them without asking, rather than dropping them
        // silently with a Discard the user never saw.
        if (modified.Count == 0) return hidden > 0 ? HeadChangeChoice.Keep : HeadChangeChoice.Discard;
        return await (HeadChangeChoiceAction ?? ((t, keys) => ShowModal(BuildKeepEditsDialog(windowTitle ?? t,
            lead ?? LocalText.Get(KeepEditsLeadText), hint ?? LocalText.Get(KeepEditsHintText), keys))))(title, modified);
    }

    /// <summary>Selects <paramref name="next"/> through native preset composition: with modified parameters the user keeps them
    /// (reapplied on the recomposed configuration; keys native rejects are listed), discards them, or cancels. Shared by the head cards
    /// and the process preset drop-down.</summary>
    internal async Task ReselectWithEditsAsync(string title, SceneSnapshot snapshot, PresetSelection next,
        string? lead = null, string? hint = null, string? windowTitle = null)
    {
        var choice = await AskKeepEditsAsync(title, snapshot, lead, hint, windowTitle);
        if (choice == HeadChangeChoice.Cancel) { RefreshScene(); return; }
        busy = true; UpdateAvailability();
        KernelResult result;
        IReadOnlyList<ParameterRejection> rejected = [];
        try
        {
            result = await (HeadPresetSelector ?? (s => editor.SelectPresetsAsync(s)))(next);
            if (result.IsSuccess && choice == HeadChangeChoice.Keep)
            {
                var edits = ParameterReapply.UserEdits(snapshot.PresetBaselineJson!, snapshot.ConfigurationJson, editor.Document.Snapshot().ConfigurationJson);
                var reapplied = await ParameterReapply.RunAsync(edits, ParameterCommitter ?? (changes => editor.SetParametersAsync(changes)));
                if (reapplied.IsSuccess) rejected = reapplied.Value!.Rejected;
                else result = new(reapplied.ErrorCode, HeadText("The preset was changed, but your edited settings could not be restored: {0}", LocalText.Get(reapplied.Message ?? "")));
            }
        }
        catch (ArgumentException ex) { result = new(ErrorCode.InvalidArgument, ex.Message); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        if (closing) return;
        busy = false;
        status.Text = result.IsSuccess ? "" : HeadText("{0} — {1}: {2}", title, result.ErrorCode, LocalText.Get(result.Message ?? ""));
        RefreshScene();
        if (rejected.Count != 0)
        {
            status.Text = HeadText("{0} settings could not be kept. The remaining edits were kept.", rejected.Count);
            await (NoticeAction ?? ((t, list) => ShowModal(BuildRejectedNotice(t, list, ParameterDisplayName))))(title, rejected);
        }
    }

    private async Task<T> ShowModal<T>((Window Window, Task<T> Result) built)
    {
        await ShowWorkspaceDialogAsync(built.Window);
        return await built.Result;
    }
    private async Task ShowModal(Window window) => await ShowWorkspaceDialogAsync(window);

    private static Grid ValueTable(string[] headers, IEnumerable<string[]> rows, string name)
    {
        var table = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", headers.Select((_, i) => i == 0 ? "Auto" : "*"))), Name = name };
        void Cell(string text, int row, int column, bool header)
        {
            while (table.RowDefinitions.Count <= row) table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var block = new TextBlock { Text = text, Margin = new Thickness(0, 3, 14, 3), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Foreground = header ? Brushes.Gray : ShellStyles.Ink, FontSize = header ? 11 : 12 };
            Grid.SetRow(block, row); Grid.SetColumn(block, column); table.Children.Add(block);
        }
        for (var c = 0; c < headers.Length; c++) Cell(headers[c], 0, c, true);
        var r = 1;
        foreach (var row in rows) { for (var c = 0; c < row.Length; c++) Cell(row[c], r, c, false); r++; }
        return table;
    }

    internal static (Window Window, Task<HeadChangeChoice> Choice) BuildHeadChangeDialog(string head, IReadOnlyList<ModifiedParameter> modified) =>
        BuildKeepEditsDialog(HeadText(HeadNozzleTitle, head), HeadText(HeadNozzleLead, head, "{0}"), LocalText.Get(HeadNozzleHint), modified);

    internal static (Window Window, Task<HeadChangeChoice> Choice) BuildKeepEditsDialog(string title, string lead, string hint, IReadOnlyList<ModifiedParameter> modified)
    {
        var choice = new TaskCompletionSource<HeadChangeChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = title, Name = "HeadChangeDialog", Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = ShellStyles.Surface };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = string.Format(CultureInfo.InvariantCulture, lead, modified.Count),
            TextWrapping = TextWrapping.Wrap, Name = "HeadChangeMessage" });
        panel.Children.Add(new Border { BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 6),
            Child = new ScrollViewer { MaxHeight = 220, Content = ValueTable([LocalText.Get("Setting"), LocalText.Get(HeadChangeColumnText)], modified.Select(m => new[] { m.Label, m.ChangeText }), "HeadChangeKeys") } });
        panel.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, FontSize = 11 });
        var buttons = ShellStyles.DialogButtonRow(8);
        Button Choice(string text, HeadChangeChoice value, bool accent = false)
        {
            var button = new Button { Content = LocalText.Get(text), Padding = new Thickness(14, 4), MinHeight = 32, Name = "HeadChange" + value };
            if (accent) button.IsDefault = true;
            if (value == HeadChangeChoice.Cancel) button.IsCancel = true;
            button.Click += (_, _) => { choice.TrySetResult(value); window.Close(); };
            return button;
        }
        buttons.Children.Add(Choice(KeepEditsText, HeadChangeChoice.Keep, accent: true));
        buttons.Children.Add(Choice(DiscardEditsText, HeadChangeChoice.Discard));
        buttons.Children.Add(Choice("Cancel", HeadChangeChoice.Cancel));
        panel.Children.Add(buttons);
        window.Closed += (_, _) => choice.TrySetResult(HeadChangeChoice.Cancel);
        window.Content = panel;
        return (window, choice.Task);
    }

    internal static Window BuildRejectedNotice(string head, IReadOnlyList<ParameterRejection> rejected, Func<string, string> label)
    {
        var window = new Window { Title = HeadText("{0}: some settings could not be kept", head), Name = "HeadChangeRejected", Width = 520, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = ShellStyles.Surface };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = HeadText("The new preset does not support {0} of your edited settings. Those settings use the new preset values; your other edits were kept.", rejected.Count),
            TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new Border { BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 6),
            Child = new ScrollViewer { MaxHeight = 220, Content = ValueTable([LocalText.Get("Setting"), LocalText.Get("Details")],
                rejected.Select(r => new[] { label(r.Key) == r.Key ? r.Key : label(r.Key) + "\n" + r.Key, r.ErrorCode + (string.IsNullOrWhiteSpace(r.Message) ? "" : ": " + LocalText.Get(r.Message)) }), "HeadChangeRejectedKeys") } });
        var ok = new Button { Content = LocalText.Get("OK"), MinHeight = 32, Padding = new Thickness(14, 4), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true, Name = "HeadChangeRejectedOk" };
        ok.Click += (_, _) => window.Close();
        panel.Children.Add(ok);
        window.Content = panel;
        return window;
    }

    private Task<bool> Confirm(string title, string message) => ConfirmAction is { } confirm ? confirm(title, message) : ConfirmDialog(title, message);

    private async Task<bool> ConfirmDialog(string title, string message)
    {
        var accepted = false;
        // Named for slicer-cli (ui dialog_answer ConfirmDialog ConfirmOk), e.g. the filament settings window's discard.
        var dialog = new Window { Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false, Name = "ConfirmDialog",
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = TextButton("OK", () => { accepted = true; dialog.Close(); return Task.CompletedTask; }); ok.IsDefault = true; ok.Name = "ConfirmOk";
        var cancel = TextButton("Cancel", () => { dialog.Close(); return Task.CompletedTask; }); cancel.IsCancel = true; cancel.Name = "ConfirmCancel";
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        content.Children.Add(buttons); dialog.Content = content;
        await ShowWorkspaceDialogAsync(dialog);
        return accepted;
    }

    // ---- process area: head selector ----

    private IEnumerable<OptionDefinition> ExtruderScopeDefinitions() => parameterSchema is null ? []
        : ParameterSchemaKeys.Where(k => configuration.TryGetProperty(k, out _)).Select(k => parameterSchema.TryGetValue(k, out var d) ? d : null)
            .Where(d => d is { IsVector: true, VectorScope: "extruder" }).Select(d => d!);

    private Control? CreateHeadSelector(SceneSnapshot snapshot)
    {
        var heads = HeadDiameters();
        if (heads.Length <= 1 || parameterSchema is null || ParameterReadOnlyReason(snapshot) is not null) return null;
        selectedHead = Math.Clamp(selectedHead, 0, heads.Length - 1);
        var map = PrintExtruderMap();
        var extruderKeys = ExtruderScopeDefinitions().ToArray();
        var row = new StackPanel { Margin = new Thickness(12, 2), Name = "HeadSelector", Spacing = 6 };
        var segments = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        for (var h = 0; h < heads.Length; h++) segments.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (var h = 0; h < heads.Length; h++)
        {
            var head = h;
            var differs = h > 0 && extruderKeys.Any(d => HeadSettings.HeadsDiffer(Config(d.Key), map, h, 0));
            var label = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            label.Children.Add(new TextBlock { Text = HeadName(h), VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.BodyFontSize,
                Foreground = h == selectedHead ? Brushes.White : Brushes.Black });
            if (differs)
            {
                var dot = new Ellipse { Width = 6, Height = 6, Fill = ModifiedBrush, Margin = new Thickness(3, 0, 0, 8), Name = "HeadDot_" + (h + 1) };
                ToolTip.SetTip(dot, HeadText("These settings differ from {0}.", HeadName(0)));
                AddAt(label, dot, column: 1);
            }
            var selected = h == selectedHead;
            var button = new Button { Content = label, Name = "HeadSelect_" + (h + 1), MinWidth = 0, MinHeight = 32, Padding = new Thickness(5, 4),
                Background = selected ? ShellStyles.Accent : ShellStyles.Surface, BorderBrush = ShellStyles.Accent, BorderThickness = new Thickness(1),
                CornerRadius = h == 0 ? new CornerRadius(4, 0, 0, 4) : h == heads.Length - 1 ? new CornerRadius(0, 4, 4, 0) : new CornerRadius(0),
                Margin = new Thickness(h == 0 ? 0 : -1, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var description = HeadText("{0} ({1} mm)", HeadName(h), heads[h]);
            ToolTip.SetTip(button, description); AutomationProperties.SetName(button, description);
            AutomationProperties.SetItemStatus(button, selected ? LocalText.Get("Selected") : "");
            button.Click += (_, _) => { if (selectedHead != head) { selectedHead = head; RefreshScene(); } };
            AddAt(segments, button, column: h);
        }
        row.Children.Add(segments);
        var sync = new Button { Content = new TextBlock { Text = LocalText.Get(SyncToAllHeadsText), TextWrapping = TextWrapping.Wrap },
            Name = "SyncHeads", MinHeight = 32, Padding = new Thickness(8, 2), FontSize = ShellStyles.SmallFontSize,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(sync, HeadText("Copy the settings from {0} to all heads.", HeadName(selectedHead)));
        AutomationProperties.SetName(sync, LocalText.Get(SyncToAllHeadsText));
        sync.Click += (_, _) => { if (!busy && !closing) HeadOperation = SyncToAllHeadsAsync(extruderKeys); };
        row.Children.Add(sync);
        return row;
    }

    private async Task SyncToAllHeadsAsync(OptionDefinition[] extruderKeys)
    {
        var sourceHead = HeadName(selectedHead);
        var map = PrintExtruderMap();
        var edits = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in extruderKeys)
            if (HeadSettings.SyncToAllHeads(Config(d.Key), map, selectedHead) is { } synced) edits[d.Key] = synced;
        if (edits.Count == 0) { status.Text = LocalText.Get("All heads already have the same values."); return; }
        var names = string.Join(Environment.NewLine, extruderKeys.Where(d => edits.ContainsKey(d.Key)).Select(d => LocalText.Get(ParameterLabel(d))));
        if (!await Confirm(LocalText.Get(SyncToAllHeadsText), HeadText("Copy these settings from {0} to all heads?\n{1}", sourceHead, names))) return;
        var commit = CommitParametersAsync("sync", edits);
        ParameterOperation = commit;
        var result = await commit;
        if (closing) return;
        status.Text = result.IsSuccess ? HeadText("Settings from {0} were copied to all heads.", sourceHead)
            : LocalText.Get("Settings could not be copied to all heads.");
        if (!result.IsSuccess) await ShowError(result.ErrorCode, result.Message);
    }
}
