using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>User process presets ("save as preset"): Orca-format files in the user data folder, written and read by the
/// native bridge.</summary>
public sealed partial class EditorSession
{
    public string UserPresetDirectory { get; internal set; } = Path.Combine(DataRoot.Root, "user", "default");

    public async Task<KernelResult<UserPresetList>> GetUserPresetsAsync(string vendor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vendor)) return new(ErrorCode.InvalidArgument, null, "A vendor is required.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        try { await sceneGate.WaitAsync(linked.Token); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        try
        {
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var response = await worker.RequestAsync("user-presets", new { vendor, directory = UserPresetDirectory }, linked.Token);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            var list = response.Data?.Deserialize<UserPresetList>(WorkerProtocol.JsonOptions);
            return list is { SchemaVersion: 1, Processes: not null, Rejected: not null } ? new(ErrorCode.Success, list)
                : new(ErrorCode.ProtocolMismatch, null, "Unsupported user preset list.");
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally { sceneGate.Release(); }
    }

    /// <summary>Saves the current configuration as user process preset <paramref name="name"/>: native stores the process values
    /// that differ from the system parent. With <paramref name="standaloneParent"/> (the selected process is a standalone user
    /// preset) a standalone preset is stored from it: its full configuration with the current process values, its compatibility
    /// kept.</summary>
    public async Task<KernelResult> SaveUserPresetAsync(string name, bool overwrite, string? standaloneParent = null, CancellationToken ct = default)
    {
        if (standaloneParent is not null)
            return await UserPresetCommandAsync(snapshot =>
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(snapshot.ConfigurationJson) as System.Text.Json.Nodes.JsonObject;
                if (node is null || node.Count == 0) return new(ErrorCode.InvalidArgument, null, "No configuration is loaded.");
                // The parent's compatibility and identity stay (the composed configuration carries the selection's own).
                foreach (var key in new[] { "inherits", "compatible_printers", "compatible_printers_condition", "compatible_prints", "compatible_prints_condition" }) node.Remove(key);
                return new(ErrorCode.Success, new { op = "save", vendor = PresetVendor(snapshot), directory = UserPresetDirectory, type = "process",
                    name, parent = standaloneParent, configuration = JsonDocument.Parse(node.ToJsonString()).RootElement.Clone(), overwrite, detach = true });
            }, ct);
        // Values set on a derived head are kept as per-head overrides (headEdits); native accepts only its per-head process keys
        // (head_editable_keys), read once and whole so the save's own snapshot decides. An older bridge gives an empty set; a failed
        // read is asked again next time. Either way: no headEdits.
        if (headEditableKeys is null && HeadEdits(Document.Snapshot(), _ => true) is not null)
        {
            var schema = await GetOptionSchemaAsync(null, ct);
            if (schema.IsSuccess) headEditableKeys = schema.Value!.Where(d => d.HeadEditable == true).Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        }
        var headEditable = headEditableKeys;
        return await UserPresetCommandAsync(snapshot =>
        {
            var config = JsonDocument.Parse(snapshot.ConfigurationJson).RootElement.Clone();
            if (config.ValueKind != JsonValueKind.Object || !config.EnumerateObject().Any())
                return new(ErrorCode.InvalidArgument, null, "No configuration is loaded.");
            if (ProcessParent(config) is not { } parent) return new(ErrorCode.ConfigurationInvalid, null, "The configuration names no process preset.");
            if (SourceHeads(snapshot) is not { } heads)
                return new(ErrorCode.Success, new { op = "save", vendor = PresetVendor(snapshot), directory = UserPresetDirectory, type = "process",
                    name, parent, configuration = config, overwrite });
            return headEditable is not null && HeadEdits(snapshot, headEditable.Contains) is { } headEdits
                ? new(ErrorCode.Success, new { op = "save", vendor = PresetVendor(snapshot), directory = UserPresetDirectory, type = "process",
                    name, parent, configuration = PerColumn(config, headEdits.Values.SelectMany(x => x)), overwrite, sourceHeads = heads, headEdits })
                : new(ErrorCode.Success, new { op = "save", vendor = PresetVendor(snapshot), directory = UserPresetDirectory, type = "process",
                    name, parent, configuration = config, overwrite, sourceHeads = heads });
        }, ct);
    }

    private IReadOnlySet<string>? headEditableKeys;

    /// <summary>Saves one slot's filament values as user filament preset <paramref name="name"/>: a standalone preset (detach) from
    /// <paramref name="parent"/> with <paramref name="configuration"/> (<see cref="FilamentPresetValues.SlotConfiguration"/>)
    /// applied. <paramref name="vendor"/>: the vendor the parent belongs to (default: the current project's).</summary>
    public Task<KernelResult> SaveUserFilamentPresetAsync(string name, string parent, IReadOnlyDictionary<string, string> configuration, bool overwrite,
        CancellationToken ct = default, string? vendor = null) =>
        UserPresetCommandAsync(snapshot => new(ErrorCode.Success, new
        {
            op = "save", vendor = vendor ?? PresetVendor(snapshot), directory = UserPresetDirectory, type = "filament",
            name, parent, configuration, overwrite, detach = true,
        }), ct);

    internal static int[]? SourceHeads(SceneSnapshot snapshot) =>
        ProcessSources(snapshot) is { } sources && sources.Any(s => s.Derived) && sources.Any(s => !s.Derived)
            ? sources.Where(s => !s.Derived).Select(s => s.Head).Distinct().Order().ToArray() : null;

    /// <summary>headEdits {"&lt;0-based head&gt;": [keys]}: per derived head, the keys <paramref name="include"/> takes whose
    /// head items (print_extruder_id columns) differ from the preset baseline's. A key the baseline lacks (a complete
    /// project's global layer) names no head and is left out. Null when nothing differs or no head is derived.</summary>
    internal static Dictionary<string, string[]>? HeadEdits(SceneSnapshot snapshot, Func<string, bool> include)
    {
        if (snapshot.PresetBaselineJson is null || SourceHeads(snapshot) is null) return null;
        var derived = ProcessSources(snapshot)!.Where(s => s.Derived).Select(s => s.Head).Distinct().Order().ToArray();
        using var current = JsonDocument.Parse(snapshot.ConfigurationJson);
        using var baseline = JsonDocument.Parse(snapshot.PresetBaselineJson);
        if (current.RootElement.ValueKind != JsonValueKind.Object || baseline.RootElement.ValueKind != JsonValueKind.Object) return null;
        static string? Text(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var map = Text(current.RootElement, "print_extruder_id");
        var baseMap = Text(baseline.RootElement, "print_extruder_id");
        // One item stands for every column (native scalar_when_uniform): spread over the print_extruder_id columns first.
        static string[] Columns(string serialized, string? owners)
        {
            var items = ParameterValues.Items(serialized);
            var count = owners is null ? 0 : ParameterValues.Items(owners).Length;
            return items.Length == 1 && count > 1 ? Enumerable.Repeat(items[0], count).ToArray() : items;
        }
        var edits = new SortedDictionary<int, SortedSet<string>>();
        foreach (var property in current.RootElement.EnumerateObject())
        {
            var key = property.Name;
            if (property.Value.ValueKind != JsonValueKind.String || key.StartsWith("u1tco_", StringComparison.Ordinal) || !include(key)) continue;
            var now = property.Value.GetString()!;
            if (Text(baseline.RootElement, key) is not { } before || before == now) continue;
            // Single on both sides: every head follows the stored value, nothing per head (and no per-head key at all).
            if (ParameterValues.Items(now).Length < 2 && ParameterValues.Items(before).Length < 2) continue;
            var nowItems = Columns(now, map);
            var beforeItems = Columns(before, baseMap);
            foreach (var head in derived)
            {
                var a = ParameterValues.HeadItemIndices(map, head, nowItems.Length).Select(i => nowItems[i].Trim());
                var b = ParameterValues.HeadItemIndices(baseMap, head, beforeItems.Length).Select(i => beforeItems[i].Trim());
                if (a.SequenceEqual(b, StringComparer.Ordinal)) continue;
                if (!edits.TryGetValue(head, out var keys)) edits[head] = keys = new(StringComparer.Ordinal);
                keys.Add(key);
            }
        }
        return edits.Count == 0 ? null : edits.ToDictionary(x => x.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), x => x.Value.ToArray());
    }

    /// <summary>The configuration with <paramref name="keys"/> one item per print_extruder_id column: native stores
    /// headEdits per column and refuses a single value standing for all of them.</summary>
    private static JsonElement PerColumn(JsonElement config, IEnumerable<string> keys)
    {
        if (!config.TryGetProperty("print_extruder_id", out var owners) || owners.ValueKind != JsonValueKind.String) return config;
        var count = ParameterValues.Items(owners.GetString()!).Length;
        var node = System.Text.Json.Nodes.JsonNode.Parse(config.GetRawText())!.AsObject();
        var changed = false;
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
            if (node[key]?.GetValueKind() == JsonValueKind.String && ParameterValues.Items(node[key]!.GetValue<string>()) is { Length: 1 } items && count > 1)
            { node[key] = string.Join(',', Enumerable.Repeat(items[0], count)); changed = true; }
        return changed ? JsonDocument.Parse(node.ToJsonString()).RootElement.Clone() : config;
    }

    /// <summary>processSources (head, derived) of the selection readback or the shown plate's summary; null when absent or unreadable.</summary>
    private static IReadOnlyList<(int Head, bool Derived)>? ProcessSources(SceneSnapshot snapshot)
    {
        JsonElement sources = default;
        if (snapshot.ProjectAuthority is { } authority)
        {
            if (authority.Summary.TryGetProperty("plates", out var plates) && plates.ValueKind == JsonValueKind.Array)
                foreach (var plate in plates.EnumerateArray())
                    if (plate.TryGetProperty("id", out var id) && id.TryGetUInt64(out var value) && value == authority.ActivePlateId)
                        plate.TryGetProperty("processSources", out sources);
        }
        else if (snapshot.Presets?.Resolved is { ValueKind: JsonValueKind.Object } resolved) resolved.TryGetProperty("processSources", out sources);
        if (sources.ValueKind != JsonValueKind.Array) return null;
        var list = new List<(int, bool)>();
        foreach (var source in sources.EnumerateArray())
        {
            if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty("head", out var head) || !head.TryGetInt32(out var index) || index < 0) return null;
            list.Add((index, source.TryGetProperty("derived", out var flag) && flag.ValueKind == JsonValueKind.True));
        }
        return list;
    }

    /// <summary>Creates a printer as the original Create Printer/Nozzle dialog: the standalone user printer
    /// <paramref name="request"/>.Name from the system printer BasePrinter with the given printer keys, then each template process /
    /// filament cloned for it (name "&lt;prefix before ' @'&gt; @&lt;printer&gt;" with '/' as '-', compatible_printers = [printer]).
    /// Stops at the first failure; what was written stays (as the original).</summary>
    public async Task<KernelResult> CreatePrinterAsync(CreatePrinterRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var printer = await UserPresetCommandAsync(_ => new(ErrorCode.Success, new { op = "save", vendor = request.Vendor, directory = UserPresetDirectory,
            type = "printer", name = request.Name, parent = request.BasePrinter, configuration = request.PrinterKeys, overwrite = request.Overwrite, detach = true }), ct);
        if (!printer.IsSuccess) return printer;
        var compatible = new Dictionary<string, string> { ["compatible_printers"] = SerializeStrings([request.Name]) };
        foreach (var (type, templates) in new[] { ("filament", request.Filaments), ("process", request.Processes) })
            foreach (var template in templates)
            {
                var cloned = await UserPresetCommandAsync(_ => new(ErrorCode.Success, new { op = "save", vendor = request.Vendor, directory = UserPresetDirectory,
                    type, name = ClonedPresetName(template, request.Name), parent = template, configuration = compatible, overwrite = request.Overwrite, detach = true }), ct);
                if (!cloned.IsSuccess) return new(cloned.ErrorCode, ClonedPresetName(template, request.Name) + ": " + cloned.Message);
            }
        return new(ErrorCode.Success);
    }

    /// <summary>The cloned preset name: the template name before " @" ('/' replaced by '-'), " @", the printer.</summary>
    public static string ClonedPresetName(string template, string printer)
    {
        var at = template.IndexOf(" @", StringComparison.Ordinal);
        return (at < 0 ? template : template[..at]).Replace('/', '-') + " @" + printer;
    }

    public static string SerializeStrings(IEnumerable<string> items) =>
        string.Join(";", items.Select(x => "\"" + x.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""));

    public Task<KernelResult> RenameUserPresetAsync(string name, string newName, CancellationToken ct = default) =>
        UserPresetCommandAsync(snapshot => InUse(snapshot, name) ?? new(ErrorCode.Success,
            new { op = "rename", vendor = PresetVendor(snapshot), directory = UserPresetDirectory, type = "process", name, newName }), ct);

    public Task<KernelResult> DeleteUserPresetAsync(string name, CancellationToken ct = default) =>
        UserPresetCommandAsync(snapshot => InUse(snapshot, name) ?? new(ErrorCode.Success,
            new { op = "delete", directory = UserPresetDirectory, type = "process", name }), ct);

    private static KernelResult<object>? InUse(SceneSnapshot snapshot, string name) =>
        snapshot.Presets?.Request is { UserPresetDirectory: not null } request && request.Process == name
            ? new(ErrorCode.InvalidArgument, null, "Select another process preset before renaming or deleting \"" + name + "\".") : null;

    private static string PresetVendor(SceneSnapshot snapshot) => snapshot.Presets?.Request.Vendor ?? "Snapmaker";

    private async Task<KernelResult> UserPresetCommandAsync(Func<SceneSnapshot, KernelResult<object>> build, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        try { await sceneGate.WaitAsync(linked.Token); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        try
        {
            if (IsSlicing) return new(ErrorCode.Busy);
            var payload = build(Document.Snapshot());
            if (!payload.IsSuccess) return new(payload.ErrorCode, payload.Message);
            // Not cancellable once sent: the reply alone says whether the files changed.
            var response = await worker.RequestAsync("user-preset-command", payload.Value!, lifetime.Token);
            return new(response.ErrorCode, response.Message);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { return new(ErrorCode.ProtocolMismatch, ex.Message); }
        finally { sceneGate.Release(); }
    }

    public static string? ProcessParent(JsonElement config)
    {
        if (config.TryGetProperty("inherits_group", out var group) && group.ValueKind == JsonValueKind.String
            && SerializedStrings(group.GetString()!).FirstOrDefault() is { Length: > 0 } parent) return parent;
        return config.TryGetProperty("print_settings_id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } name ? name : null;
    }

    public static IReadOnlyList<string> SerializedStrings(string serialized)
    {
        var items = new List<string>();
        var i = 0;
        while (i < serialized.Length)
        {
            var item = new System.Text.StringBuilder();
            if (serialized[i] == '"')
            {
                for (i++; i < serialized.Length && serialized[i] != '"'; i++)
                    item.Append(serialized[i] == '\\' && i + 1 < serialized.Length ? serialized[++i] : serialized[i]);
                i++;
            }
            else for (; i < serialized.Length && serialized[i] != ';'; i++) item.Append(serialized[i]);
            items.Add(item.ToString());
            while (i < serialized.Length && serialized[i] != ';') i++;
            i++;
        }
        return items;
    }
}
