using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.ParamTips;
namespace Vela.Desktop;

// Schema-driven sidebar parameter editors. Native owns every value rule: the editors only serialize text and show the native
// ErrorCode/message of a rejected edit.
public sealed partial class MainWindow
{
    internal static readonly IBrush ModifiedBrush = ShellStyles.Accent;
    private const string BedTemperatureKey = "\u0001bed", BedInitialLayerKey = "\u0001bed_initial";
    private static readonly string[] BedTypes = ["Cool Plate", "Engineering Plate", "High Temp Plate", "Textured PEI Plate", "Textured Cool Plate", "Supertack Plate", "Graphic Effect Plate"];
    /// <summary>Every key the sidebar can show. Lazy: ParameterPages lives in another part, whose static initializer order is not
    /// defined relative to this one.</summary>
    internal static IReadOnlyList<string> ParameterSchemaKeys => parameterSchemaKeys.Value;
    private static readonly Lazy<string[]> parameterSchemaKeys = new(() => ParameterPages.Concat(FilamentParameterPages).SelectMany(p => p.Groups).SelectMany(g => g.Lines)
        .SelectMany(l => l.Keys).Where(k => k[0] != '\u0001')
        .Concat(BedTypes.SelectMany(t => ParameterValues.BedTemperatureKeys(t) is { } keys ? new[] { keys.Temperature, keys.InitialLayer } : [])).Distinct().ToArray());

    private IReadOnlyDictionary<string, OptionDefinition>? parameterSchema;
    private KernelResult? parameterSchemaFailure;
    private Task? parameterSchemaLoad;
    private (string RowId, string Text)? parameterError;
    private bool rebuildingSidebar;
    private int selectedParameterTab;
    /// <summary>Schema source; tests and screenshots substitute a fixture. Default: the Worker option-schema command.</summary>
    internal Func<IReadOnlyList<string>, Task<KernelResult<IReadOnlyList<OptionDefinition>>>>? OptionSchemaSource { get; set; }
    internal Func<IReadOnlyDictionary<string, string>, Task<KernelResult>>? ParameterCommitter { get; set; }
    internal Func<ObjectParameterTarget, IReadOnlyDictionary<string, string?>, CancellationToken, Task<KernelResult>>? ObjectParameterCommitter { get; set; }
    internal Task? ParameterOperation { get; private set; }
    internal Task? ParameterSchemaLoad => parameterSchemaLoad;
    internal void RefreshSidebar() => RefreshScene();

    // Outside its page group (head change dialogs, conversion report) line_width's def label "Default" says nothing.
    private static string ParameterLabel(OptionDefinition definition) => definition.Key == "line_width" ? "Line width"
        : definition.FullLabel.Length != 0 ? definition.FullLabel : definition.Label;

    // Inside a group a row shows the def label like Lix.
    private static string RowLabel(OptionDefinition definition) => definition.Label.Length != 0 ? definition.Label : definition.FullLabel;

    private string? ParameterReadOnlyReason(SceneSnapshot snapshot)
    {
        if (parameterSchemaFailure is { } failure) return LocalText.Get("Read Only") + ": " + failure.ErrorCode + (string.IsNullOrWhiteSpace(failure.Message) ? "" : " " + failure.Message);
        return null;
    }

    // A failed schema read keeps the sidebar read-only (with the failure as hint) only while it keeps failing: every later sidebar
    // rebuild retries it. The rebuild posted by the failure itself does not, so a failing source cannot loop.
    private bool skipSchemaRetryOnce;
    private void EnsureParameterSchema()
    {
        // A source that completed synchronously leaves its finished task here; only a pending load blocks.
        if (parameterSchema is not null || parameterSchemaLoad is { IsCompleted: false } || closing) return;
        if (configuration.ValueKind != JsonValueKind.Object || !configuration.EnumerateObject().Any()) return;
        if (parameterSchemaFailure is not null && skipSchemaRetryOnce) { skipSchemaRetryOnce = false; return; }
        parameterSchemaLoad = LoadParameterSchemaAsync();
    }

    internal static IReadOnlyDictionary<string, OptionDefinition> ListedSchema(IEnumerable<OptionDefinition> definitions)
    {
        var listed = parameterSchemaKeys.Value.ToHashSet(StringComparer.Ordinal);
        return definitions.Where(d => listed.Contains(d.Key)).GroupBy(d => d.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    private async Task LoadParameterSchemaAsync()
    {
        KernelResult<IReadOnlyList<OptionDefinition>> result;
        // The Worker fails a whole request over one unknown key, and the Lix pages list keys the U1 schema may lack: the default source
        // reads the full schema (null keys) and keeps the listed ones. A test source gets the list.
        try { result = await (OptionSchemaSource is { } source ? source(ParameterSchemaKeys) : editor.GetOptionSchemaAsync(null)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, null, ex.Message); }
        // The full read lists the keys of the engine's own input; the filament overrides (filament_retraction_length, ...) are not among
        // them when it holds no configuration yet. The filament page's keys it left out are asked by name.
        if (result.IsSuccess && OptionSchemaSource is null && !closing)
        {
            var have = result.Value!.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
            var missing = FilamentParameterPages.SelectMany(p => p.Groups).SelectMany(g => g.Lines).SelectMany(l => l.Keys)
                .Where(k => !have.Contains(k) && !FilamentHiddenKeys.Contains(k)).Distinct().ToArray();
            if (missing.Length != 0)
            {
                try
                {
                    var found = new List<OptionDefinition>();
                    var extra = await editor.GetOptionSchemaAsync(missing);
                    if (extra.IsSuccess) found.AddRange(extra.Value!);
                    else foreach (var key in missing)
                            if (!closing && await editor.GetOptionSchemaAsync([key]) is { IsSuccess: true } one) found.AddRange(one.Value!);
                    if (found.Count != 0) result = new(ErrorCode.Success, result.Value!.Concat(found).ToArray());
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { /* the rows stay out, as before */ }
            }
        }
        if (closing) return;
        var hadFailure = parameterSchemaFailure is not null;
        if (result.IsSuccess) { parameterSchema = ListedSchema(result.Value!); parameterSchemaFailure = null; }
        else
        {
            if (result.ErrorCode is not (ErrorCode.Busy or ErrorCode.Cancelled)) parameterSchemaFailure = new(result.ErrorCode, result.Message);
            skipSchemaRetryOnce = true;
        }
        parameterSchemaLoad = null;
        // Posted: a source that completes synchronously must not rebuild the sidebar from inside CreateProcess.
        if (result.IsSuccess || parameterSchemaFailure is not null || hadFailure) PostRefreshScene();
    }

    // Vector rows (native vector_scope):
    // - "extruder": edits the head picked in the head selector (a single head edits every element). Head h owns the elements whose
    //   print_extruder_id is h+1; without a matching print_extruder_id, element h.
    // - "filament": a filament owns the elements whose filament_self_index is its 1-based index, otherwise element f.
    private void AddParameterRows(StackPanel rows, string page, string[] keys, SceneSnapshot snapshot, JsonElement? baseline)
    {
        if (keys is [LaneTowerRowKey]) { if (processParameterTarget is null) rows.Children.Add(LaneTowerRow()); return; }
        // A U1 switch is a project parameter, never an object or part setting. The three trial switches are advanced options: shown in
        // "advanced" and "show all" only.
        if (keys is [var switchRow] && IsSwitchRowKey(switchRow))
        {
            var switchKey = switchRow[1..];
            if (processParameterTarget is null && ModeLevel(SwitchRowMode(switchKey)) <= ParameterMode) rows.Children.Add(TcoSwitchRow(switchKey));
            return;
        }
        var readOnly = ParameterReadOnlyReason(snapshot) is not null || parameterSchema is null;
        var resolved = ResolveParameterKeys(keys);
        if (!readOnly && page == TemperaturePage) { if (resolved.Length != 0) rows.Children.Add(TemperatureTable(resolved, baseline)); return; }
        var heads = Config("nozzle_diameter").Split(',', StringSplitOptions.TrimEntries);
        var headMap = configuration.TryGetProperty("print_extruder_id", out var ids) && ids.ValueKind == JsonValueKind.String ? ids.GetString() : null;
        var plateScoped = snapshot.ProjectAuthority?.PlateScopedKeys;
        foreach (var key in resolved)
        {
            OptionDefinition? definition = null;
            if (parameterSchema?.TryGetValue(key, out definition) != true || readOnly)
            { rows.Children.Add(ParameterValueRow(key, definition, ParameterConfig(key))); continue; }
            if (processParameterTarget is null && plateScoped?.Contains(key) == true)
            {
                var scoped = ParameterValueRow(key, definition, Config(key));
                scoped.Name = "PlateScoped_" + key;
                ToolTip.SetTip(scoped, LocalText.Get("%1% : read only").Replace("%1%", LocalText.Get("Plate Settings")));
                rows.Children.Add(scoped); continue;
            }
            var length = ParameterValues.Items(ParameterConfig(key)).Length;
            var all = Enumerable.Range(0, length).ToArray();
            if (!definition!.IsVector) rows.Children.Add(ParameterRow(definition, key, null, null, baseline));
            else if (definition.VectorScope == "extruder" && heads.Length > 1)
            {
                var indices = ParameterValues.HeadItemIndices(headMap, Math.Min(selectedHead, heads.Length - 1), length);
                rows.Children.Add(ParameterRow(definition, key, indices.Count == 0 ? all : indices, null, baseline));
            }
            else rows.Children.Add(ParameterRow(definition, key, all, null, baseline));
        }
    }

    // Page availability and editor construction use the same key/mode/scope rules. Checking an unvisited category must not
    // allocate its controls just to find out whether it is enabled.
    private string[] ResolveParameterKeys(string[] keys)
    {
        var resolved = keys.Select(listed => listed switch
        {
            BedTemperatureKey => ParameterValues.BedTemperatureKeys(Config("curr_bed_type"))?.Temperature,
            BedInitialLayerKey => ParameterValues.BedTemperatureKeys(Config("curr_bed_type"))?.InitialLayer,
            _ => listed
        }).Where(key => key is not null && !key.StartsWith("u1tco_", StringComparison.Ordinal) && configuration.TryGetProperty(key, out _))
            .Where(key => parameterSchema is null || parameterSchema.TryGetValue(key!, out var d) && Visible(d)).Select(k => k!).ToArray();
        if (processParameterTarget is { } target)
            resolved = resolved.Where(key => parameterSchema?.TryGetValue(key, out var d) == true
                && !d.Readonly && (target.RangeIndex >= 0 ? d.PartEditable || key == "layer_height" : target.VolumeIndex < 0 ? d.ObjectEditable : d.PartEditable)).ToArray();
        return resolved;
    }

    internal const string AutoWhenZeroNote = "0 = 自动";
    private static readonly string[] TemperatureColumns = ["喷嘴", "首层喷嘴", "热床", "首层热床"];
    private static readonly HashSet<string> AutoWhenZero = new(StringComparer.Ordinal) { "line_width" };

    private sealed record ParameterEditor(Control Editor, Button? Restore, bool Modified, string Shown);

    /// <summary>How a filament page row reads and writes its items: string vectors item by item as native writes them, a single
    /// value standing for every slot spread over <paramref name="Spread"/> columns first. Null (the process pages): comma items.</summary>
    internal sealed record ItemCodec(bool Strings, int Spread, bool Multiline = false)
    {
        public string Item(string serialized, int index) => ParameterValues.SlotItem(serialized, index, Strings, Spread);
        public string With(string serialized, IReadOnlyList<int> indices, string value) => ParameterValues.WithSlotItems(serialized, indices, value, Strings, Spread);
        public string Restore(string serialized, string preset, IReadOnlyList<int> indices) => ParameterValues.RestoreSlotItems(serialized, preset, indices, Strings, Spread);
        public string Value(string typed) => Strings ? typed : typed.Trim();
    }

    private static string ItemOf(ItemCodec? codec, string serialized, int index) => codec?.Item(serialized, index) ?? ParameterValues.VectorItem(serialized, index);

    /// <summary>Filament-index options shown as filament selectors. true: physical slots only; false: every slot, mixed filaments
    /// included.</summary>
    internal static readonly IReadOnlyDictionary<string, bool> FilamentIndexKeys = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["support_filament"] = true, ["support_interface_filament"] = true, ["wipe_tower_filament"] = true,
        ["outer_wall_filament_id"] = false, ["inner_wall_filament_id"] = false, ["sparse_infill_filament_id"] = false,
        ["internal_solid_filament_id"] = false, ["top_surface_filament_id"] = false, ["bottom_surface_filament_id"] = false,
    };

    private int FilamentCount() => Config("filament_colour").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;

    internal static List<FilamentChoice> FilamentIndexChoices(IReadOnlyList<FilamentChoice> filaments, int physicalCount, bool physicalOnly, int current)
    {
        var choices = new List<FilamentChoice> { new(0, Colors.Transparent, LocalText.Get("Default")) };
        choices.AddRange(filaments.Where(x => x.Index > 0 && (!physicalOnly || x.Index <= physicalCount)));
        if (!choices.Any(x => x.Index == current)) choices.Add(new(current, Colors.Gray, "不可用"));
        return choices;
    }

    private ParameterEditor BuildParameterEditor(OptionDefinition definition, string rowId, IReadOnlyList<int>? indices, JsonElement? baseline, bool compact,
        ItemCodec? codec = null)
    {
        var key = definition.Key;
        var current = ParameterConfig(key);
        var scopedTarget = processParameterTarget;
        var shown = indices is null ? current : ItemOf(codec, current, indices[0]);
        var draftId = ParameterDraftId(rowId, indices);
        parameterRowDraftIds[rowId] = draftId;
        string? preset = null, presetShown = null;
        if (baseline is { } presetConfig && presetConfig.TryGetProperty(key, out var presetValue) && presetValue.ValueKind == JsonValueKind.String)
        {
            preset = presetValue.GetString()!;
            presetShown = indices is null ? preset : string.Join(",", indices.Select(i => ItemOf(codec, preset, i)).Distinct());
        }
        var currentShown = indices is null ? current : string.Join(",", indices.Select(i => ItemOf(codec, current, i)).Distinct());
        var modified = presetShown is not null && presetShown != currentShown;
        Control editorControl;
        string Serialize(string item) => indices is null ? item : codec?.With(current, indices, item) ?? ParameterValues.WithItems(current, indices, item);
        if (definition.Type == "bool")
        {
            var box = new CheckBox { IsChecked = shown == "1", MinHeight = ResponsiveParameterRow.BoxHeight, Name = "Parameter_" + rowId };
            box.IsCheckedChanged += (_, _) => SubmitParameter(rowId, key, codec is null ? processParameterTarget : null, () => Serialize(box.IsChecked == true ? "1" : "0"));
            editorControl = box;
        }
        else if (definition.Type == "enum" && definition.Enum is { Count: > 0 } values)
        {
            var items = values.Select(v => new ComboBoxItem { Content = LocalText.Get(v.Label.Length != 0 ? v.Label : v.Value), Tag = v.Value }).ToList();
            foreach (var item in items) if (ParamTipCatalog.ItemTip(key, (string)item.Tag!) is { } itemTip) ToolTip.SetTip(item, itemTip);
            if (!values.Any(v => v.Value == shown)) items.Add(new ComboBoxItem { Content = shown, Tag = shown });
            var combo = new ComboBox { ItemsSource = items, SelectedItem = items.First(x => (string)x.Tag! == shown), MinHeight = ResponsiveParameterRow.BoxHeight, HorizontalAlignment = HorizontalAlignment.Stretch,
                Name = "Parameter_" + rowId };
            combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is ComboBoxItem { Tag: string value }) SubmitParameter(rowId, key, codec is null ? processParameterTarget : null, () => Serialize(value)); };
            editorControl = combo;
        }
        else if (indices is null && definition.Type == "int" && FilamentIndexKeys.TryGetValue(key, out var physicalOnly)
            && int.TryParse(shown, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot))
        {
            var choices = FilamentIndexChoices(FilamentChoices(), FilamentCount(), physicalOnly, slot);
            var combo = new ComboBox { ItemsSource = choices, ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<FilamentChoice>((c, _) => FilamentChip(c), true),
                SelectedItem = choices.First(x => x.Index == slot), MinHeight = ResponsiveParameterRow.BoxHeight, HorizontalAlignment = HorizontalAlignment.Stretch, Name = "Parameter_" + rowId };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is FilamentChoice selected && selected.Index != slot)
                    SubmitParameter(rowId, key, codec is null ? processParameterTarget : null, () => Serialize(selected.Index.ToString(CultureInfo.InvariantCulture)));
            };
            editorControl = combo;
        }
        else if ((indices is null || codec is not null) && definition.Type == "string" && definition.Enum is { Count: > 0 } materials)
        {
            // A read-only list of enum_values; an empty value shows a blank box. The blank first entry lets the value go back to "" (no restriction).
            var items = materials.Select(v => new ComboBoxItem { Content = LocalText.Get(v.Label.Length != 0 ? v.Label : v.Value), Tag = v.Value }).ToList();
            if (!materials.Any(v => v.Value.Length == 0)) items.Insert(0, new ComboBoxItem { Content = "", Tag = "", MinHeight = 24 });
            if (!items.Any(x => (string)x.Tag! == shown)) items.Add(new ComboBoxItem { Content = shown, Tag = shown });
            var combo = new ComboBox { ItemsSource = items, SelectedItem = items.First(x => (string)x.Tag! == shown), MinHeight = ResponsiveParameterRow.BoxHeight, HorizontalAlignment = HorizontalAlignment.Stretch,
                Name = "Parameter_" + rowId };
            combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is ComboBoxItem { Tag: string value } && value != shown) SubmitParameter(rowId, key, codec is null ? processParameterTarget : null, () => Serialize(value)); };
            editorControl = combo;
        }
        else
        {
            // Percent fields: the box holds the number only and the unit sits beside it; a plain number keeps the field's current unit, so
            // "%" is never typed. Drafts and commits keep the stored form ("40%"). A parameter Bambu keeps in one unit shows that unit,
            // converted over its base.
            var fixedUnit = codec is null ? ParameterUnits.For(key) : null;
            var baseValue = fixedUnit is null ? null : fixedUnit.BaseKey == ParameterUnits.Nozzle
                ? ParameterUnits.Base(Config(ParameterUnits.Nozzle), Config(ParameterUnits.Nozzle).Split(',').Length > 1 ? selectedHead : null)
                : ParameterUnits.Base(ParameterConfig(fixedUnit.BaseKey), indices?[0]);
            if (baseValue is null) fixedUnit = null;
            var absoluteUnit = OrPercentUnit(definition.Sidetext) ?? definition.Sidetext;
            var percentAware = codec is null && (fixedUnit is not null || definition.Type == "percent" || OrPercentUnit(definition.Sidetext) is not null);
            string Display(string stored) => fixedUnit is not null ? ParameterUnits.Display(stored, fixedUnit, baseValue!.Value)
                : percentAware ? DisplayPercentText(stored) : stored;
            // The box still showing the value is the value itself: a converted display ("0.4" for "100%") is not an edit.
            string Stored(string? text) => !percentAware ? text ?? "" : (text ?? "").Trim() == Display(shown) ? shown
                : fixedUnit is not null ? ParameterUnits.Stored(text ?? "", fixedUnit, absoluteUnit) : StoredPercentText(definition, text ?? "", shown);
            var box = new TextBox { Text = Display(parameterTextDrafts.TryGetValue(draftId, out var savedDraft) ? savedDraft.Text : shown), MinHeight = ResponsiveParameterRow.BoxHeight, Name = "Parameter_" + rowId };
            box.Padding = new Thickness(6, 1);
            if (compact) { box.MinWidth = 0; box.Padding = new Thickness(4, 1); }
            // G-code and notes: Enter is a line break, leaving the box submits.
            else if (codec is { Multiline: true }) { box.AcceptsReturn = true; box.TextWrapping = TextWrapping.Wrap; box.MinHeight = 72; box.MaxHeight = 220; box.Margin = new Thickness(0, 3); box.Padding = new Thickness(8, 2); }
            else if (definition.Sidetext.Length != 0)
            {
                // "mm or %" fields show the unit of the value typed.
                var unit = new TextBlock { Foreground = Brushes.Gray, FontSize = ShellStyles.SidebarSecondaryFontSize, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0) };
                void ShowUnit() => unit.Text = fixedUnit is not null ? (fixedUnit.Percent ? "%" : LocalText.Get(absoluteUnit))
                    : LocalText.Get(ShownUnit(definition.Sidetext, Stored(box.Text)));
                ShowUnit();
                box.TextChanged += (_, _) => ShowUnit();
                AppTextMetrics.ShareBaseline(unit, box);
                box.InnerRightContent = unit;
            }
            var hint = BoundsHint(definition);
            if (percentAware && fixedUnit is null && OrPercentUnit(definition.Sidetext) is { } absolute)
            {
                var accepts = LocalText.Get("A plain number keeps the unit shown; end it with %2% or %1% to switch").Replace("%1%", LocalText.Get(absolute)).Replace("%2%", "%");
                hint = hint is null ? accepts : hint + "\n" + accepts;
            }
            if (AutoWhenZero.Contains(key)) { box.Watermark = AutoWhenZeroNote; hint = hint is null ? AutoWhenZeroNote : hint + "\n" + AutoWhenZeroNote; }
            if (hint is not null) ToolTip.SetTip(box, hint);
            box.TextChanged += (_, _) => RememberParameterText(draftId, rowId, key, indices, shown, Stored(box.Text), scopedTarget, codec);
            void Commit()
            {
                if (rebuildingSidebar || closing) return;
                RememberParameterText(draftId, rowId, key, indices, shown, Stored(box.Text), scopedTarget, codec);
                if (parameterTextDrafts.ContainsKey(draftId) && ParameterOperation is not { IsCompleted: false })
                    ParameterOperation = SubmitTextDraftAsync(draftId);
            }
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter && !box.AcceptsReturn) { e.Handled = true; Commit(); } };
            box.LostFocus += (_, _) => Commit();
            editorControl = box;
        }
        Button? restore = null;
        if (modified)
        {
            editorControl.Classes.Add("modified");
            if (editorControl is TemplatedControl styled) { styled.Foreground = ModifiedBrush; styled.BorderBrush = ModifiedBrush; }
            ToolTip.SetTip(editorControl, LocalText.Get(scopedTarget is null ? "Preset" : "Inherited value") + ": " + presetShown
                + (AutoWhenZero.Contains(key) ? "\n" + AutoWhenZeroNote : ""));
            restore = new Button { Content = ShellStyles.Icon("undo", 14), Name = "Restore_" + rowId, Padding = new Thickness(2), MinWidth = compact ? 16 : 20,
                VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
            restore.Classes.Add("tool");
            ToolTip.SetTip(restore, LocalText.Get("Click to reset current value and attach to the global value.") + " (" + presetShown + ")");
            restore.Click += (_, _) =>
            {
                parameterTextDrafts.Remove(draftId);
                SubmitParameter(rowId, key, codec is null ? processParameterTarget : null, () => indices is null ? preset! : codec?.Restore(current, preset!, indices) ?? ParameterValues.RestoreItems(current, preset!, indices));
            };
        }
        return new(editorControl, restore, modified, shown);
    }

    private Control ParameterRow(OptionDefinition definition, string rowId, IReadOnlyList<int>? indices, string? suffix, JsonElement? baseline,
        ItemCodec? codec = null)
    {
        var built = BuildParameterEditor(definition, rowId, indices, baseline, compact: false, codec);
        var label = Label(RowLabel(definition), built.Modified ? ModifiedBrush : null);
        label.TextWrapping = TextWrapping.Wrap;
        ParamTipCard.Attach(label, definition.Key, RowLabel(definition), definition.Tooltip);
        Control labelContent = label;
        if (suffix is not null)
        {
            var labelled = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Name = "HeadRow_" + rowId };
            labelled.Children.Add(label);
            AddAt(labelled, new TextBlock { Text = " · " + suffix, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center }, column: 1);
            labelContent = labelled;
        }
        var notes = new StackPanel { Spacing = 2 };
        if (parameterError?.RowId == rowId && BoundsHint(definition) is { } bounds) notes.Children.Add(new TextBlock { Text = bounds, Foreground = Brushes.Gray,
            FontSize = ShellStyles.SidebarSecondaryFontSize, Name = "ParameterBounds_" + rowId });
        AddError(notes, rowId);
        if (DimensionCalibrationNote(definition.Key) is { } calibrated)
            notes.Children.Add(new TextBlock { Text = calibrated, Foreground = ShellStyles.Accent, TextWrapping = TextWrapping.Wrap,
                FontSize = ShellStyles.SidebarSecondaryFontSize, Name = "DimCalNote_" + rowId });
        if (SupportStepTowerNote(definition.Key) is { } stepNote)
            notes.Children.Add(new TextBlock { Text = stepNote, Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap,
                FontSize = ShellStyles.SidebarSecondaryFontSize, Name = "SupportStepTowerNote_" + rowId });
        return new ResponsiveParameterRow(labelContent, built.Editor, built.Restore, notes.Children.Count > 0 ? notes : null);
    }

    internal const string SupportStepTowerNoteText = "When a prime tower is printed (several filaments), support layers only merge whole model layers; this setting then works as 100% (whole layers)";

    /// <summary>The note under <c>support_layer_height_step</c>: with the prime tower and independent support layer height on, the engine
    /// pins the step to whole layers whenever the tower is actually printed (support only merges whole model layers, no support-only half
    /// layers; D-SUP-004 4q in the engine repository). The engine drops the tower for a single-filament plate, which the sidebar does not
    /// know, so the note names that condition instead of claiming the pin. Nothing when the step is already whole or the tower is off.</summary>
    internal string? SupportStepTowerNote(string key)
    {
        if (key != "support_layer_height_step") return null;
        // An object or part target holds only the keys it overrides; the rest come from the project.
        string Value(string k) => ParameterConfig(k) is { Length: > 0 } own ? own : Config(k);
        static bool On(string text) => text.Trim() is "1" or "true";
        return Value(key).Trim() != "whole" && On(Config("enable_prime_tower")) && On(Value("independent_support_layer_height"))
            ? LocalText.Get(SupportStepTowerNoteText) : null;
    }

    /// <summary>A read-only parameter row (<see cref="ValueRow"/>) whose label carries the hover card like an editable row.</summary>
    private Control ParameterValueRow(string key, OptionDefinition? definition, string value)
    {
        var row = ValueRow(definition is null ? key : RowLabel(definition), value);
        if (row is Panel { Children.Count: > 0 } panel && panel.Children[0] is TextBlock label)
            ParamTipCard.Attach(label, key, definition is null ? "" : RowLabel(definition), definition?.Tooltip ?? "");
        return row;
    }

    private void AddError(Panel notes, string rowId)
    {
        if (parameterRowDraftIds.TryGetValue(rowId, out var id) && parameterTextDrafts.TryGetValue(id, out var draft))
        {
            var affected = draft.Target is not null ? LocalText.Get("Object/part settings") : draft.Indices is null ? LocalText.Get("Whole project")
                : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Items {0}"), string.Join(", ", draft.Indices.Select(i => i + 1)));
            notes.Children.Add(new TextBlock { Text = WorkspaceTabTitle + " · " + affected, Foreground = ShellStyles.MutedInk,
                TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SidebarSecondaryFontSize });
            if (draft.Error is { } text) notes.Children.Add(new TextBlock { Text = text, Foreground = ShellStyles.ErrorText,
                TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SidebarSecondaryFontSize, Name = "ParameterError_" + rowId });
            var restore = new Button { Content = LocalText.Get("Reset") + " (" + draft.Original + ")", Name = "RestoreDraft_" + rowId,
                HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4), MinHeight = 32 };
            restore.Click += (_, _) => { parameterTextDrafts.Remove(id); parameterError = null; RefreshScene(); };
            notes.Children.Add(restore);
        }
        else if (parameterError is { } error && error.RowId == rowId)
            notes.Children.Add(new TextBlock { Text = error.Text, Foreground = ShellStyles.ErrorText, TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SidebarSecondaryFontSize, Name = "ParameterError_" + rowId });
    }

    /// <summary>Temperature tab: one row per filament in the filament list (badge + type), with its nozzle,
    /// first-layer nozzle, bed and first-layer bed values side by side. Each cell edits that filament's items.</summary>
    private Control TemperatureTable(string[] keys, JsonElement? baseline)
    {
        var filaments = FilamentSlots.SplitColours(Config("filament_colour"));
        var types = Config("filament_type").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var selfIndex = configuration.TryGetProperty("filament_self_index", out var mapped) && mapped.ValueKind == JsonValueKind.String ? mapped.GetString() : null;
        var columns = keys.Select(k => parameterSchema!.TryGetValue(k, out var d) ? d : null).ToArray();
        var table = new StackPanel { Spacing = 4, Name = "TemperatureTable" };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("92,*,*,*,*"), Margin = new Thickness(6, 0) };
        header.Children.Add(new TextBlock { Text = "℃", Foreground = Brushes.Gray, FontSize = ShellStyles.SmallFontSize });
        for (var c = 0; c < keys.Length && c < 4; c++)
        {
            var name = keys[c].EndsWith("_initial_layer", StringComparison.Ordinal) ? (keys[c].StartsWith("nozzle", StringComparison.Ordinal) ? TemperatureColumns[1] : TemperatureColumns[3])
                : keys[c].StartsWith("nozzle", StringComparison.Ordinal) ? TemperatureColumns[0] : TemperatureColumns[2];
            var title = new TextBlock { Text = name, Foreground = Brushes.Gray, FontSize = ShellStyles.SmallFontSize, HorizontalAlignment = HorizontalAlignment.Center };
            if (columns[c] is { } d) ToolTip.SetTip(title, LocalText.Get(ParameterLabel(d)));
            AddAt(header, title, column: c + 1);
        }
        table.Children.Add(header);
        for (var f = 0; f < Math.Max(1, filaments.Length); f++)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("92,*,*,*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Thickness(6, 0), Name = "FilamentRow_" + (f + 1) };
            Color color;
            if (f >= filaments.Length || !Color.TryParse(filaments[f], out color)) color = Colors.Gray;
            var badge = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var chip = ShellStyles.FilamentBadge(color, (f + 1).ToString(CultureInfo.InvariantCulture));
            chip.Margin = new Thickness(0, 0, 6, 0);
            badge.Children.Add(chip);
            badge.Children.Add(new TextBlock { Text = f < types.Length ? types[f] : "", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 64 });
            row.Children.Add(badge);
            var notes = new StackPanel { Spacing = 2 };
            for (var c = 0; c < keys.Length && c < 4; c++)
            {
                if (columns[c] is not { } definition) continue;
                var length = ParameterValues.Items(Config(keys[c])).Length;
                IReadOnlyList<int>? indices = definition.IsVector ? ParameterValues.FilamentItemIndices(selfIndex, f, length) : null;
                if (indices is { Count: 0 }) continue;
                var rowId = keys[c] + "_" + (f + 1);
                var built = BuildParameterEditor(definition, rowId, indices, baseline, compact: true);
                var cell = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16"), Margin = new Thickness(2, 0) };
                cell.Children.Add(built.Editor);
                if (built.Restore is not null) AddAt(cell, built.Restore, column: 1);
                AddAt(row, cell, column: c + 1);
                AddError(notes, rowId);
            }
            if (notes.Children.Count != 0) { Grid.SetColumnSpan(notes, 5); AddAt(row, notes, row: 1); }
            table.Children.Add(row);
        }
        return table;
    }

    internal static string? OrPercentUnit(string sidetext) => sidetext.EndsWith(" or %", StringComparison.Ordinal) ? sidetext[..^5] : null;

    internal static string DisplayPercentText(string stored)
    {
        var items = stored.Split(',');
        return items.All(x => x.TrimEnd().EndsWith('%')) ? string.Join(",", items.Select(x => x.TrimEnd()[..^1])) : stored;
    }

    /// <summary>Box text → stored value. A plain number takes "%" when the field is a percent, or an "x or %" field whose
    /// current value is a percentage; "50%" stays; "0.5mm" (the absolute unit typed) drops the unit. Non-numbers pass through
    /// for the engine to refuse.</summary>
    internal static string StoredPercentText(OptionDefinition definition, string text, string current)
    {
        var absolute = OrPercentUnit(definition.Sidetext);
        var percent = definition.Type == "percent" || DisplayPercentText(current) != current;
        return string.Join(",", text.Split(',').Select(item =>
        {
            var t = item.Trim();
            if (t.EndsWith('%')) return t;
            if (absolute is not null && t.EndsWith(absolute, StringComparison.OrdinalIgnoreCase)) return t[..^absolute.Length].TrimEnd();
            return percent && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? t + "%" : t;
        }));
    }

    internal static string ShownUnit(string sidetext, string? text) =>
        OrPercentUnit(sidetext) is { } absolute ? (text?.TrimEnd().EndsWith('%') == true ? "%" : absolute) : sidetext;

    private static string? BoundsHint(OptionDefinition definition)
    {
        static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        return (definition.Min, definition.Max) switch
        {
            ({ } min, { } max) => Number(min) + " – " + Number(max),
            ({ } min, null) => "≥ " + Number(min),
            (null, { } max) => "≤ " + Number(max),
            _ => null
        };
    }

    private void SubmitParameter(string rowId, string key, Func<string> serialize) => SubmitParameter(rowId, key, processParameterTarget, serialize);

    /// <summary>Commits one row to <paramref name="target"/> (null: the whole project). The filament page always commits globally,
    /// even while an object's settings are open in the process card.</summary>
    private void SubmitParameter(string rowId, string key, ObjectParameterTarget? target, Func<string> serialize)
    {
        if (rebuildingSidebar || closing) return;
        if (busy) { status.Text = ErrorCode.Busy.ToString(); RefreshScene(); return; }
        string value;
        try { value = serialize(); }
        catch (ArgumentException ex) { parameterError = (rowId, ErrorCode.InvalidArgument + ": " + ex.Message); RefreshScene(); return; }
        ParameterOperation = CommitParametersAsync(rowId, new Dictionary<string, string> { [key] = value }, target: target);
    }

    private async Task<KernelResult> CommitParametersAsync(string rowId, IReadOnlyDictionary<string, string> edits, bool refresh = true, ObjectParameterTarget? target = null)
    {
        busy = true; UpdateAvailability();
        KernelResult result;
        try
        {
            if (target is null) result = await (ParameterCommitter ?? (changes => editor.SetParametersAsync(changes)))(edits);
            else
            {
                // A height range's layer height goes through the layer height check first.
                if (target.RangeIndex >= 0 && edits.TryGetValue("layer_height", out var rangeHeight))
                    edits = new Dictionary<string, string>(edits, StringComparer.Ordinal) { ["layer_height"] = await CheckRangeLayerHeightAsync(rangeHeight) };
                using var inherited = JsonDocument.Parse(EditorSession.ObjectParameterConfiguration(editor.Document.Snapshot(), target, inherited: true));
                var patch = edits.ToDictionary(x => x.Key, x => inherited.RootElement.TryGetProperty(x.Key, out var value)
                    && value.ValueKind == JsonValueKind.String && value.GetString() == x.Value ? null : (string?)x.Value, StringComparer.Ordinal);
                result = await (ObjectParameterCommitter ?? editor.SetObjectParametersAsync)(target, patch, CancellationToken.None);
                if (result.IsSuccess)
                {
                    foreach (var draft in parameterTextDrafts.Values.Where(x => x.Target == target)) RebindDraftTarget(draft);
                }
            }
        }
        catch (OperationCanceledException) { result = new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        lastParameterResult = result;
        if (closing) return result;
        busy = false;
        parameterError = result.IsSuccess ? null : (rowId, result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
        status.Text = result.IsSuccess ? (string.IsNullOrWhiteSpace(result.Message) ? "" : LocalText.Get(result.Message)) : parameterError!.Value.Text;
        if (refresh) RefreshScene();
        return result;
    }
}
