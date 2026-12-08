using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Vela.Application;
using Vela.Application.Tco.Switches;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>Groups param, preset, tco: read and change print settings the way the sidebar and the TCO panel do.</summary>
internal static class ParamCommands
{
    private static (ObjectParameterTarget? Target, CliReply? Error) Target(CliContext c, MainWindow window)
    {
        var obj = c.Int("object"); var part = c.Int("part"); var range = c.Int("range");
        if (!obj.IsSuccess) return (null, CliContext.Usage(obj.Message!));
        if (!part.IsSuccess) return (null, CliContext.Usage(part.Message!));
        if (!range.IsSuccess) return (null, CliContext.Usage(range.Message!));
        if (obj.Value is null) return part.Value is null && range.Value is null ? (null, null) : (null, CliContext.Usage("--part and --range need --object."));
        // a height range of the object (session order, as the "Layers" rows LayerRow_<object>_<range>)
        if (range.Value is { } r)
        {
            if (part.Value is not null) return (null, CliContext.Usage("Give --part or --range, not both."));
            var ranged = EditorSession.RangeParameterTarget(window.CliEditor.Document.Snapshot(), obj.Value.Value, r);
            return ranged is null ? (null, CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No object " + obj.Value + " height range " + r + ".")) : (ranged, null);
        }
        var target = EditorSession.ParameterTarget(window.CliEditor.Document.Snapshot(), obj.Value.Value, part.Value ?? -1);
        return target is null ? (null, CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No object " + obj.Value + (part.Value is { } p ? " part " + p : "") + "."))
            : (target, null);
    }

    private static async Task<(OptionDefinition? Definition, CliReply? Error)> DefinitionAsync(MainWindow window, string key)
    {
        if (window.CliParameterSchema?.TryGetValue(key, out var known) == true) return (known, null);
        var loaded = await window.CliOptionSchemaAsync([key]);
        if (!loaded.IsSuccess) return (null, CliContext.Failed(new KernelResult(loaded.ErrorCode, loaded.Message)));
        return loaded.Value!.FirstOrDefault(d => d.Key == key) is { } definition ? (definition, null)
            : (null, CliContext.Failed(ErrorCode.InvalidArgument, "unknown_key", "No setting " + key + "."));
    }

    private static string? Value(string json, string key)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(key, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText() : null;
    }

    [CliCommand("param", Description = "A setting's value: the project's, or an object's / part's with --object [--part]; with the preset value.", Tags = ["read"])]
    [CliArg("key", "Setting key, e.g. layer_height.", Positional = true, Required = true)]
    [CliArg("object", "Object index (object.list).")]
    [CliArg("part", "Part index within the object.")]
    [CliArg("range", "Height range of the object (its LayerRow_<object>_<range> index).")]
    private static Task<CliReply> Get(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var (target, bad) = Target(c, window!);
        if (bad is not null) return Task.FromResult(bad);
        var key = c.Arg("key")!;
        var snapshot = window!.CliEditor.Document.Snapshot();
        var current = target is null ? Value(snapshot.ConfigurationJson, key) : Value(EditorSession.ObjectParameterConfiguration(snapshot, target), key);
        if (current is null && target is null) return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "unknown_key", "The project has no setting " + key + "."));
        var preset = snapshot.PresetBaselineJson is { } baseline ? Value(baseline, key) : null;
        return Task.FromResult(CliContext.Ok(new JsonObject
        {
            ["key"] = key, ["value"] = current, ["preset"] = preset, ["modified"] = preset is not null && preset != current,
            ["object"] = target?.ObjectIndex, ["part"] = target is { VolumeIndex: >= 0 } t ? t.VolumeIndex : null,
        }));
    }

    [CliCommand("param", Description = "A setting's definition: type, range, choices, mode, whether objects/parts may override it.", Tags = ["read"])]
    [CliArg("key", "Setting key.", Positional = true, Required = true)]
    private static async Task<CliReply> Schema(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var (d, bad) = await DefinitionAsync(window!, c.Arg("key")!);
        if (bad is not null) return bad;
        return CliContext.Ok(new JsonObject
        {
            ["key"] = d!.Key, ["type"] = d.Type, ["label"] = d.Label, ["category"] = d.Category, ["mode"] = d.Mode, ["sidetext"] = d.Sidetext,
            ["min"] = d.Min, ["max"] = d.Max, ["vector"] = d.IsVector, ["vector_scope"] = d.VectorScope, ["nullable"] = d.Nullable, ["readonly"] = d.Readonly,
            ["object_editable"] = d.ObjectEditable, ["part_editable"] = d.PartEditable,
            ["choices"] = d.Enum is { Count: > 0 } e ? new JsonArray(e.Select(v => (JsonNode?)new JsonObject { ["value"] = v.Value, ["label"] = v.Label }).ToArray()) : null,
        });
    }

    [CliCommand("param", Description = "Project settings that differ from the selected presets.", Tags = ["read"])]
    private static Task<CliReply> Diff(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var snapshot = window!.CliEditor.Document.Snapshot();
        var changes = new JsonArray();
        if (snapshot.PresetBaselineJson is { } baseline)
        {
            using var now = JsonDocument.Parse(snapshot.ConfigurationJson);
            using var before = JsonDocument.Parse(baseline);
            foreach (var p in now.RootElement.EnumerateObject())
            {
                var old = before.RootElement.TryGetProperty(p.Name, out var b) ? b.GetRawText() : null;
                if (old != p.Value.GetRawText())
                    changes.Add(new JsonObject { ["key"] = p.Name, ["preset"] = old is null ? null : JsonNode.Parse(old), ["value"] = JsonNode.Parse(p.Value.GetRawText()) });
            }
        }
        return Task.FromResult(CliContext.Ok(new JsonObject { ["changes"] = changes }));
    }

    [CliCommand("param", Description = "Change a setting like its sidebar control: the project's, or an object's / part's with --object [--part]. "
        + "A vector item with --index. Choices and switches take one of their values.", Tags = ["mutating"])]
    [CliArg("key", "Setting key.", Positional = true, Required = true)]
    [CliArg("value", "New value (as the text box takes it; 0/1 for switches; a choice's value).", Positional = true, Required = true)]
    [CliArg("index", "Item of a vector setting (0-based), e.g. one extruder's value.")]
    [CliArg("object", "Object index (object.list).")]
    [CliArg("part", "Part index within the object.")]
    [CliArg("range", "Height range of the object (its LayerRow_<object>_<range> index).")]
    private static async Task<CliReply> Set(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var (target, bad) = Target(c, window!);
        if (bad is not null) return bad;
        var index = c.Int("index");
        if (!index.IsSuccess) return CliContext.Usage(index.Message!);
        var key = c.Arg("key")!; var value = c.Arg("value")!;
        var (d, unknown) = await DefinitionAsync(window!, key);
        if (unknown is not null) return unknown;
        if (d!.Readonly) return CliContext.Refused(ErrorCode.Unsupported, "readonly", key + " is read-only.");
        if (target is not null && !(target.RangeIndex >= 0 ? d.PartEditable || key == "layer_height" : target.VolumeIndex < 0 ? d.ObjectEditable : d.PartEditable))
            return CliContext.Refused(ErrorCode.Unsupported, "not_editable", key + " cannot be set on " + (target.RangeIndex >= 0 ? "a height range." : target.VolumeIndex < 0 ? "an object." : "a part."));
        if (index.Value is { } i && (!d.IsVector || i < 0)) return CliContext.Usage(key + " has no item " + i + ".");
        if (d.Type == "bool") value = value switch { "true" or "on" => "1", "false" or "off" => "0", _ => value };
        if (d.Type == "bool" && value is not ("0" or "1")) return CliContext.Usage(key + " is a switch: 0 or 1.");
        if (d.Enum is { Count: > 0 } choices && d.Type is "enum" or "string" && !choices.Any(e => e.Value == value))
            return CliContext.Usage(key + " takes one of: " + string.Join(", ", choices.Select(e => e.Value)) + ".");
        if (CliContext.Admit(window!) is { } refused) return refused;
        var before = window!.CliLiveParameterValue(key, target);
        var result = await window.SubmitParameterValueAsync(key, index.Value is { } item ? [item] : null, value, target);
        if (!result.IsSuccess) return CliContext.Failed(result);
        return CliContext.Ok(new JsonObject { ["key"] = key, ["previous"] = before, ["value"] = window.CliLiveParameterValue(key, target) });
    }

    private static ComboBox? Box(CliContext c, MainWindow window, string name) =>
        c.Host.CliRoots(window).Append(window).SelectMany(r => r.GetLogicalDescendants().OfType<ComboBox>()).FirstOrDefault(b => b.Name == name);

    private static IEnumerable<(object Item, string Name)> Choices(ComboBox box) => (box.ItemsSource ?? box.Items).Cast<object>().Select(item => item switch
    {
        ComboBoxItem { Tag: string name, IsEnabled: true } i => (i, name),
        ComboBoxItem { Tag: MainWindow.PrinterListItem { Kind: MainWindow.PrinterListKind.System or MainWindow.PrinterListKind.User
            or MainWindow.PrinterListKind.Preset } row, IsEnabled: true } i => (i, row.Key),
        string label => ((object)label, MainWindow.WithoutModifiedPrefix(label)),
        _ => (item, ""),
    }).Where(x => x.Item2.Length > 0);

    [CliCommand("preset", Description = "The printer, process and filament presets in use, and which presets each box offers.", Tags = ["read"])]
    private static Task<CliReply> List(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        JsonArray Offer(string name) => Box(c, window!, name) is { } box ? new JsonArray(Choices(box).Select(x => (JsonNode?)x.Name).Distinct().ToArray()) : new JsonArray();
        var request = window!.CliEditor.Document.Snapshot().Presets?.Request;
        var filaments = new JsonArray();
        for (var slot = 1; slot <= (request?.Filaments.Length ?? 0); slot++) filaments.Add(new JsonObject { ["slot"] = slot, ["choices"] = Offer("FilamentPreset_" + slot) });
        return Task.FromResult(CliContext.Ok(new JsonObject { ["printers"] = Offer("PrinterPreset"), ["processes"] = Offer("ProcessPreset"), ["filaments"] = filaments }));
    }

    [CliCommand("preset", Name = "get", Description = "The presets in use (printer, process, one filament per slot).", Tags = ["read"])]
    private static Task<CliReply> PresetGet(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var request = window!.CliEditor.Document.Snapshot().Presets?.Request;
        return Task.FromResult(CliContext.Ok(request is null ? new JsonObject { ["printer"] = null } : new JsonObject
        {
            ["vendor"] = request.Vendor, ["printer"] = request.Printer, ["process"] = request.Process,
            ["filaments"] = new JsonArray(request.Filaments.Select(f => (JsonNode?)f).ToArray()),
        }));
    }

    [CliCommand("preset", Description = "Choose a preset in the sidebar box (printer, process, or a slot's filament), as the user would. "
        + "A keep/discard-edits question needs --answer.", Tags = ["mutating"])]
    [CliArg("printer", "Printer preset name.")]
    [CliArg("process", "Process preset name.")]
    [CliArg("filament", "Filament preset name (with --slot).")]
    [CliArg("slot", "Filament slot, 1-based.")]
    [CliArg("timeout", "Seconds to wait for the switch (default 120).")]
    private static async Task<CliReply> Select(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var given = new[] { "printer", "process", "filament" }.Where(k => c.Arg(k) is not null).ToArray();
        if (given.Length != 1) return CliContext.Usage("Give one of --printer, --process, --filament.");
        var slot = c.Int("slot");
        if (!slot.IsSuccess) return CliContext.Usage(slot.Message!);
        if (given[0] == "filament" && slot.Value is null) return CliContext.Usage("--filament needs --slot <n>.");
        var boxName = given[0] switch { "printer" => "PrinterPreset", "process" => "ProcessPreset", _ => "FilamentPreset_" + slot.Value };
        var wanted = c.Arg(given[0])!;
        if (Box(c, window!, boxName) is not { } box) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "The sidebar has no " + boxName + " box.");
        if (CliContext.Admit(window!) is { } refused) return refused;
        // A box built while the project was busy is enabled again by the next sidebar refresh.
        if (!box.IsEffectivelyEnabled && await window!.CliSettleAsync(TimeSpan.FromSeconds(10)) && Box(c, window, boxName) is { } rebuilt) box = rebuilt;
        if (!box.IsEffectivelyEnabled) return CliContext.Refused(ErrorCode.Unsupported, "unavailable", boxName + " cannot be changed now.");
        var match = Choices(box).FirstOrDefault(x => x.Name == wanted);
        if (match.Item is null)
            return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No " + given[0] + " preset " + wanted + ".",
                new JsonObject { ["choices"] = new JsonArray(Choices(box).Select(x => (JsonNode?)x.Name).Distinct().ToArray()) });
        if (ReferenceEquals(box.SelectedItem, match.Item)) return await PresetGet(c);
        if (CliContext.Admit(window!) is { } late) return late;   // the wait above may have let the owner start something
        if (!box.IsEffectivelyEnabled) return CliContext.Refused(ErrorCode.Unsupported, "unavailable", boxName + " cannot be changed now.");
        box.SelectedItem = match.Item;
        var timeout = c.Number("timeout");
        if (!await window!.CliSettleAsync(TimeSpan.FromSeconds(timeout.Value ?? 120)))
            return CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "timeout", "The preset switch is still running.");
        return await PresetGet(c);
    }

    [CliCommand("tco", Name = "get", Description = "TCO switches: effective value, the project's value, this computer's default for new projects, the gate.", Tags = ["read"])]
    [CliArg("key", "One switch (u1tco_...).", Positional = true)]
    private static async Task<CliReply> TcoGet(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var snapshot = await window!.CliEditor.TcoSwitches.GetSnapshotAsync(CancellationToken.None);
        if (snapshot.Matrix is not { } matrix) return CliContext.Failed(snapshot.CatalogError ?? new KernelResult(ErrorCode.Unsupported, "No TCO switch list."));
        var key = c.Arg("key");
        // "project" is the value the open project carries (null: no scene configuration yet); "local_default" is the value new projects take on
        // this computer ("stored_default" the tco-switches.json entry behind it, null: none).
        var switches = matrix.Switches.Where(s => key is null || s.Info.Key == key).Select(s => (JsonNode?)new JsonObject
        {
            ["key"] = s.Info.Key, ["type"] = s.Info.Type, ["value"] = s.EffectiveValue, ["source"] = s.Source.ToString(), ["override"] = s.UserOverride,
            ["project"] = snapshot.ProjectValues is { } project && project.TryGetValue(s.Info.Key, out var carried) ? carried : null,
            ["local_default"] = Vela.Application.Tco.Switches.TcoSwitchMatrix.LocalDefault(s.Info, snapshot.Settings.Overrides.TryGetValue(s.Info.Key, out var stored) ? stored : null),
            ["stored_default"] = snapshot.Settings.Overrides.TryGetValue(s.Info.Key, out var storedText) ? storedText : null,
            ["default"] = s.Info.Default, ["gate"] = s.Gate.ToString(), ["gate_reason"] = s.GateReason,
        }).ToArray();
        if (key is not null && switches.Length == 0) return CliContext.Failed(ErrorCode.InvalidArgument, "unknown_key", "No TCO switch " + key + ".");
        return CliContext.Ok(new JsonObject { ["switches"] = new JsonArray(switches) });
    }

    [CliCommand("tco", Name = "set", Description = "Set a TCO switch of the open project (unsaved until the project is saved): on | off | auto (this computer's default) for switches, a number or auto otherwise. --default sets this computer's default for new projects instead.", Tags = ["mutating"])]
    [CliArg("key", "Switch key (u1tco_...).", Positional = true, Required = true)]
    [CliArg("value", "on | off | auto, or a number.", Positional = true, Required = true)]
    [CliArg("default", "Set this computer's default for new projects (tco-switches.json); the open project keeps its value.", Flag = true)]
    private static async Task<CliReply> TcoSet(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var service = window!.CliEditor.TcoSwitches;
        var snapshot = await service.GetSnapshotAsync(CancellationToken.None);
        var key = c.Arg("key")!; var value = c.Arg("value")!.Trim();
        if (snapshot.Matrix?.Find(key) is not { } state) return CliContext.Failed(ErrorCode.InvalidArgument, "unknown_key", "No TCO switch " + key + ".");
        string? stored;
        if (value is "auto" or "") stored = null;
        else if (state.Info.IsBool) stored = value switch { "on" or "1" or "true" => "1", "off" or "0" or "false" => "0", _ => "?" };
        else stored = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? value : "?";
        if (stored == "?") return CliContext.Usage(state.Info.IsBool ? key + " takes on, off or auto." : key + " takes a number or auto.");
        if (CliContext.Admit(window) is { } refused) return refused;
        if (c.Flag("default") || !service.EditsProject) service.SetOverride(key, stored);
        else
        {
            // a parameter edit of the open project
            var written = await service.SetProjectValueAsync(key, stored, CancellationToken.None);
            if (!written.IsSuccess) return CliContext.Failed(written);
        }
        return await TcoGet(c);
    }
}
