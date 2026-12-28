using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

public sealed record OptionEnumValue(string Value, string Label);
/// <summary>One native option definition. Text is the native English source. VectorScope: "extruder", "filament" or null.
/// CurrentSupported: curr_bed_type only, whether the configured plate is in the printer's plate set. Preset: the preset type owning the
/// key ("print", "filament", "printer"; null: a project option or an older bridge).</summary>
public sealed record OptionDefinition(string Key, string Type, string Label, string FullLabel, string Tooltip, string Sidetext,
    double? Min, double? Max, IReadOnlyList<OptionEnumValue>? Enum, string Mode, string Category, bool Nullable, bool IsVector, bool Readonly,
    string? VectorScope = null, bool? CurrentSupported = null, string? Preset = null, bool? HeadEditable = null,
    bool ObjectEditable = false, bool PartEditable = false)
{
    public static OptionDefinition Parse(JsonElement e)
    {
        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        static double? Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        IReadOnlyList<OptionEnumValue>? values = null;
        if (e.TryGetProperty("enum", out var list) && list.ValueKind == JsonValueKind.Array)
            values = list.EnumerateArray().Select(x => new OptionEnumValue(Text(x, "value"), Text(x, "label"))).ToArray();
        var key = Text(e, "key");
        if (key.Length == 0) throw new JsonException("Option definition without key.");
        return new(key, Text(e, "type"), Text(e, "label"), Text(e, "full_label"), Text(e, "tooltip"), Text(e, "sidetext"),
            Number(e, "min"), Number(e, "max"), values, Text(e, "mode"), Text(e, "category"), Flag(e, "nullable"), Flag(e, "is_vector"), Flag(e, "readonly"),
            Text(e, "vector_scope") is { Length: > 0 } scope ? scope : null,
            e.TryGetProperty("current_supported", out var supported) && supported.ValueKind is JsonValueKind.True or JsonValueKind.False ? supported.GetBoolean() : null,
            Text(e, "preset") is { Length: > 0 } owner ? owner : null,
            e.TryGetProperty("headEditable", out var head) && head.ValueKind is JsonValueKind.True or JsonValueKind.False ? head.GetBoolean() : null,
            Flag(e, "objectEditable"), Flag(e, "partEditable"));
    }
}

public sealed partial class EditorSession
{
    /// <summary>Budget of one edited configuration (UTF-8 JSON bytes and key count), checked before configure.</summary>
    public const int MaximumEditedConfigurationBytes = 1024 * 1024;
    public const int MaximumEditedConfigurationKeys = 5000;
    private const string MachineCalibrationKey = "u1tco_machine_calibration";

    /// <summary>Native option definitions for <paramref name="keys"/> (null: every editable key except u1tco_*). An engine without the
    /// export returns Unsupported; the sidebar then stays read-only.</summary>
    /// <summary>The flushing volumes dialog's defaults for the current configuration (native).</summary>
    public async Task<KernelResult<FlushDefaults>> GetFlushDefaultsAsync(string? configurationJson = null, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        try { await sceneGate.WaitAsync(linked.Token); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        try
        {
            if (IsSlicing) return new(ErrorCode.Busy, null);
            // The caller's snapshot: the document may move on while this waits.
            using var config = JsonDocument.Parse(configurationJson ?? Document.Snapshot().ConfigurationJson);
            var response = await worker.RequestAsync("flush-defaults", new { configuration = config.RootElement }, linked.Token);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            return response.Data is { } data ? FlushDefaults.FromNativeJson(data.GetRawText()) : new(ErrorCode.ProtocolMismatch, null, "Missing flush defaults.");
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        finally { sceneGate.Release(); }
    }

    public async Task<KernelResult<IReadOnlyList<OptionDefinition>>> GetOptionSchemaAsync(IReadOnlyList<string>? keys, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        try { await sceneGate.WaitAsync(linked.Token); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        try
        {
            if (IsSlicing) return new(ErrorCode.Busy, null);
            // The bed type list depends on the printer (D-BED-001): pass the shown configuration's printer keys, since a complete project's
            // configuration is not the Worker's document session. Older engines ignore the member.
            object payload = keys is null ? new { } : keys.Contains("curr_bed_type") ? new { keys, configuration = BedTypeSchemaInput(Document.Snapshot()) } : new { keys };
            var response = await worker.RequestAsync("option-schema", payload, linked.Token);
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, null, response.Message);
            if (response.Data is not { ValueKind: JsonValueKind.Array } data) return new(ErrorCode.ProtocolMismatch, null, "Missing native option schema.");
            return new(ErrorCode.Success, data.EnumerateArray().Select(OptionDefinition.Parse).ToArray());
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally { sceneGate.Release(); }
    }

    private static readonly string[] BedTypeSchemaKeys = ["printer_model", "support_multi_bed_types", "curr_bed_type"];

    /// <summary>The keys the native plate list of curr_bed_type reads, from the global plate configuration shown in the sidebar. A U1 always
    /// lists all 7 plates (support_multi_bed_types read as on; it follows the chosen plates, D-BED-001 0.3).</summary>
    internal static Dictionary<string, string> BedTypeSchemaInput(SceneSnapshot snapshot)
    {
        var input = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var json = JsonDocument.Parse(GlobalPlateConfiguration(snapshot));
            if (json.RootElement.ValueKind != JsonValueKind.Object) return input;
            foreach (var key in BedTypeSchemaKeys)
                if (json.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String) input[key] = value.GetString()!;
            input[MultiBedTypesKey] = "1";
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or KeyNotFoundException or InvalidOperationException) { input.Clear(); }
        return input;
    }

    /// <summary>Merges <paramref name="edits"/> (native serialized strings) into the document configuration and submits it through the Worker
    /// configure command (complete project: the global parameter layer). Native validation is the only value check. Success publishes the
    /// native readback (new revision: older slices and retained jobs are stale); any failure returns the native error and leaves the
    /// document unchanged.</summary>
    public Task<KernelResult> SetParametersAsync(IReadOnlyDictionary<string, string> edits, CancellationToken ct = default) => SetParametersCoreAsync(edits, null, ct);

    /// <summary>Writes U1-TCO switch values into the current project (global layer / scene configuration) like any parameter edit. Only the
    /// switch keys the switch service checked.</summary>
    internal Task<KernelResult> SetTcoSwitchValuesAsync(IReadOnlyDictionary<string, string> edits, CancellationToken ct = default) =>
        SetParametersCoreAsync(edits, null, ct, tcoSwitches: true);

    /// <summary>As above with the edits built from the document once the edit holds the scene (null or empty: nothing to change, Success), so
    /// an edit derived from values another edit may change meanwhile does not overwrite it.</summary>
    internal Task<KernelResult> SetParametersAsync(Func<SceneSnapshot, IReadOnlyDictionary<string, string>?> build, CancellationToken ct = default) =>
        SetParametersCoreAsync(null, build, ct);

    /// <param name="tower">Set when the edit is a prime tower's place (<see cref="TowerWrite"/>).</param>
    private async Task<KernelResult> SetParametersCoreAsync(IReadOnlyDictionary<string, string>? edits, Func<SceneSnapshot, IReadOnlyDictionary<string, string>?>? build,
        CancellationToken ct, bool tcoSwitches = false, TowerWrite? tower = null)
    {
        var admission = RegisterPresetOperation(ct, out var operation); if (!admission.IsSuccess) return admission;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        var entered = false;
        var refreshMixed = false;
        var nativeConfigurationChanged = false;
        var publishedConfiguration = false;
        try
        {
            if (build is null)
            {
                if (edits is null || edits.Count == 0) return new(ErrorCode.InvalidArgument, "No parameter edits.");
                var guard = CheckEditedKeys(edits, tcoSwitches);
                if (!guard.IsSuccess) return guard;
            }
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, "Parameters cannot change while slicing.");
            var previous = Document.Snapshot();
            if (build is not null)
            {
                edits = build(previous);
                if (edits is null || edits.Count == 0) return new(ErrorCode.Success);
                var guard = CheckEditedKeys(edits);
                if (!guard.IsSuccess) return guard;
            }
            if (edits is null) return new(ErrorCode.InvalidArgument, "No parameter edits.");
            // A bed type edit carries the support_multi_bed_types value its plates need (D-BED-001 0.3).
            edits = WithMultiBedTypes(edits, previous);
            // Complete project: the edit becomes the project's global layer (every plate); per-plate keys stay read-only.
            if (previous.ProjectAuthority is { } authority)
            {
                var result = await SetProjectParametersAsync(previous, authority, edits, tower);
                refreshMixed = result.IsSuccess && edits.ContainsKey("filament_colour");
                return result;
            }
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return resynced;
            if (JsonNode.Parse(previous.ConfigurationJson) is not JsonObject config || config.Count == 0)
                return new(ErrorCode.InvalidArgument, "No configuration is loaded.");
            var merged = MergeEdits(config, edits);
            if (!merged.IsSuccess) return new(merged.ErrorCode, merged.Message);
            if (merged.Value is null) return new(ErrorCode.Success);
            var json = merged.Value;
            // A colour edit lets native recalculate the recoloured slots' flushing volumes from its own matrix: the full configuration must not
            // carry the old matrix along, and native first gets the document's own configuration (an undo changes only the document).
            var recolour = edits.ContainsKey("filament_colour") && !edits.ContainsKey("flush_volumes_matrix");
            if (recolour && JsonNode.Parse(json) is JsonObject withoutMatrix)
            { withoutMatrix.Remove("flush_volumes_matrix"); json = withoutMatrix.ToJsonString(); }
            using var candidate = JsonDocument.Parse(json);
            linked.Token.ThrowIfCancellationRequested();
            if (recolour)
            {
                using var current = JsonDocument.Parse(previous.ConfigurationJson);
                var synced = await worker.RequestAsync("configure", new { configuration = current.RootElement }, lifetime.Token);
                if (synced.ErrorCode != ErrorCode.Success) return new(synced.ErrorCode, synced.Message);
            }
            // Not cancellable once sent: the Worker reply alone says whether native published the candidate.
            var configured = await worker.RequestAsync("configure", new { configuration = candidate.RootElement }, lifetime.Token);
            if (configured.ErrorCode != ErrorCode.Success) return new(configured.ErrorCode, configured.Message);
            nativeConfigurationChanged = true;
            // Native published the candidate; the document follows only with the native readback.
            var readback = await worker.RequestAsync("configuration", new { }, lifetime.Token);
            if (readback.ErrorCode != ErrorCode.Success || readback.Data is not { ValueKind: JsonValueKind.Object } accepted)
            {
                return readback.ErrorCode != ErrorCode.Success ? new(readback.ErrorCode, readback.Message)
                    : new(ErrorCode.ProtocolMismatch, "Missing native configuration readback.");
            }
            var published = accepted.GetRawText();
            SceneGeometry? geometry = null;
            if (edits.ContainsKey("filament_colour") && previous.Geometry is not null)
            {
                var sceneReadback = await worker.RequestAsync("scene", new { }, lifetime.Token);
                if (sceneReadback.ErrorCode != ErrorCode.Success || sceneReadback.Data is not { ValueKind: JsonValueKind.Object } sceneSummary)
                {
                    return new(sceneReadback.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : sceneReadback.ErrorCode,
                        "Missing native material colour readback.");
                }
                geometry = RecolorGeometry(previous.Geometry, sceneSummary, published);
            }
            if (!Document.TryPublish(previous.Revision, () =>
            {
                if (Document.Snapshot().ContentKey != previous.ContentKey) throw new OperationCanceledException("Scene identity changed before publication.");
                if (tower is { Amend: true }) Document.AmendConfiguration(published);
                else Document.SetConfiguration(published, geometry);
                if (tower is not null) Document.MarkTowersPlaced(tower.Placed);
            })) return new(ErrorCode.Cancelled, "Scene changed while applying parameters.");
            publishedConfiguration = true;
            refreshMixed = edits.ContainsKey("filament_colour");
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { return new(Document.Snapshot().ProjectAuthority is null ? ErrorCode.ConfigurationInvalid : ErrorCode.ProtocolMismatch, ex.Message); }
        finally
        {
            if (entered && nativeConfigurationChanged && !publishedConfiguration)
                await RestoreWorkerConfigurationAsync(Document.Snapshot().ConfigurationJson);
            if (entered) sceneGate.Release();
            CompletePresetOperation(operation!);
            if (refreshMixed) await GetMixedFilamentsAsync(CancellationToken.None);
        }
    }

    private async Task RestoreWorkerConfigurationAsync(string configurationJson)
    {
        // Best effort: every slice sends the document configuration again, so a failed restore cannot leak into output.
        try { using var old = JsonDocument.Parse(configurationJson); await worker.RequestAsync("configure", new { configuration = old.RootElement }, lifetime.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidOperationException)
        { System.Diagnostics.Trace.WriteLine(ErrorCode.ConfigurationInvalid + ": parameter readback restore: " + ex.Message); }
    }

    /// <summary>Key rules of the sidebar: calibration is application-injected only and u1tco_* switches are edited in the switch panel.</summary>
    internal static KernelResult CheckEditedKeys(IReadOnlyDictionary<string, string> edits, bool tcoSwitches = false)
    {
        foreach (var (key, value) in edits)
        {
            if (string.IsNullOrEmpty(key) || value is null) return new(ErrorCode.InvalidArgument, "Parameter edits need a key and a serialized value.");
            if (key == "mixed_filament_definitions" || key == "filament_is_mixed" || key.StartsWith("filament_mixed_", StringComparison.Ordinal))
                return new(ErrorCode.ConfigurationInvalid, "Mixed filament recipes must be changed through the mixed filament editor.");
            if (key == MachineCalibrationKey) return new(ErrorCode.ConfigurationInvalid, MachineCalibrationKey + " is injected by the application and cannot be edited.");
            if (key.StartsWith("u1tco_", StringComparison.Ordinal) && !(tcoSwitches && TcoProjectSwitchKeys.Contains(key)))
                return new(ErrorCode.ConfigurationInvalid, key + " is a multi-color switch; change it in the switch panel.");
        }
        return new(ErrorCode.Success);
    }

    /// <summary>Applies edits to a copy of the document configuration and checks the budget. Unknown keys reject the whole edit. Null
    /// value: nothing changes.</summary>
    internal static KernelResult<string> MergeEdits(JsonObject config, IReadOnlyDictionary<string, string> edits)
    {
        var unknown = edits.Keys.Where(k => !config.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length != 0) return new(ErrorCode.ConfigurationInvalid, null, "Unknown options: " + string.Join(", ", unknown));
        if (config.ContainsKey(MachineCalibrationKey)) return new(ErrorCode.ConfigurationInvalid, null, MachineCalibrationKey + " must not be part of the configuration.");
        var changed = false;
        foreach (var (key, value) in edits)
            if (!(config[key] is JsonValue v && v.TryGetValue<string>(out var text) && text == value)) { config[key] = value; changed = true; }
        if (!changed) return new(ErrorCode.Success, null);
        if (config.Count > MaximumEditedConfigurationKeys)
            return new(ErrorCode.Unsupported, null, $"Configuration has {config.Count} keys; the limit is {MaximumEditedConfigurationKeys}.");
        var json = config.ToJsonString();
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > MaximumEditedConfigurationBytes)
            return new(ErrorCode.Unsupported, null, $"Configuration is {bytes.ToString(CultureInfo.InvariantCulture)} bytes; the limit is {MaximumEditedConfigurationBytes} bytes.");
        return new(ErrorCode.Success, json);
    }
}

public static class ParameterValues
{
    /// <summary>Item <paramref name="index"/> of a native comma-serialized vector; the last item when the vector is shorter (native extends
    /// short filament vectors the same way).</summary>
    public static string VectorItem(string serialized, int index)
    {
        var items = serialized.Split(',');
        return items[Math.Clamp(index, 0, items.Length - 1)].Trim();
    }
    public static string[] Items(string serialized) => serialized.Split(',');

    /// <summary>Sets every listed item to <paramref name="value"/>; the other items stay byte-identical.</summary>
    public static string WithItems(string serialized, IReadOnlyList<int> indices, string value)
    {
        if (value.Contains(',')) throw new ArgumentException("A vector item cannot contain a comma.", nameof(value));
        var items = Items(serialized);
        foreach (var index in indices)
        {
            if (index < 0 || index >= items.Length) throw new ArgumentOutOfRangeException(nameof(indices));
            items[index] = value;
        }
        return string.Join(',', items);
    }

    /// <summary>Copies the listed items back from the preset vector (same length), or its single value otherwise.</summary>
    public static string RestoreItems(string serialized, string preset, IReadOnlyList<int> indices)
    {
        var items = Items(serialized);
        var source = Items(preset);
        foreach (var index in indices) items[index] = (source.Length == items.Length ? source[index] : VectorItem(preset, index)).Trim();
        return string.Join(',', items);
    }

    public static bool ItemsDiffer(string serialized, IReadOnlyList<int> indices)
    {
        var items = Items(serialized);
        return indices.Select(i => items[i].Trim()).Distinct(StringComparer.Ordinal).Skip(1).Any();
    }

    // ---- per-slot items of a filament option ----

    /// <summary>The raw items of a native string vector (';'-separated, quoted items kept as written, quote-aware).</summary>
    public static string[] RawStringItems(string serialized) => PresetEdits.Items(serialized, strings: true);

    /// <summary>The value of one raw string item as native unescape_strings_cstyle: blanks before the item skipped, inside quotes \r \n and
    /// \x -> x; an unquoted item is taken as written.</summary>
    public static string StringValue(string raw)
    {
        var text = raw.TrimStart(' ', '\t');
        if (text.Length == 0 || text[0] != '"') return text;
        var value = new StringBuilder(text.Length);
        for (var i = 1; i < text.Length && text[i] != '"'; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length) c = text[++i] switch { 'r' => '\r', 'n' => '\n', var other => other };
            value.Append(c);
        }
        return value.ToString();
    }

    /// <summary>One string item as native escape_strings_cstyle writes it: quoted and escaped when it holds a blank, tab, ';', '\', '"', CR or
    /// LF, or is the only item and empty.</summary>
    public static string StringItemText(string value, bool only)
    {
        if (!(only && value.Length == 0) && value.AsSpan().IndexOfAny(" \t;\\\"\r\n") < 0) return value;
        var text = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
            text.Append(c switch { '\\' => "\\\\", '"' => "\\\"", '\r' => "\\r", '\n' => "\\n", _ => c.ToString() });
        return text.Append('"').ToString();
    }

    /// <summary>The items of <paramref name="serialized"/> (string vectors raw, others split on ','); one item standing for every
    /// slot (<paramref name="expand"/> &gt; 1) is spread over <paramref name="expand"/> items first.</summary>
    public static string[] SlotItems(string serialized, bool strings, int expand)
    {
        var items = strings ? RawStringItems(serialized) : Items(serialized);
        return items.Length == 1 && expand > 1 ? Enumerable.Repeat(items[0], expand).ToArray() : items;
    }

    /// <summary>Item <paramref name="index"/> as shown (string items unescaped); the last item when the vector is shorter.</summary>
    public static string SlotItem(string serialized, int index, bool strings, int expand)
    {
        var items = SlotItems(serialized, strings, expand);
        var item = items[Math.Clamp(index, 0, items.Length - 1)];
        return strings ? StringValue(item) : item.Trim();
    }

    /// <summary>Sets the listed items to <paramref name="value"/> after spreading a single item; the other items stay byte-identical.</summary>
    public static string WithSlotItems(string serialized, IReadOnlyList<int> indices, string value, bool strings, int expand)
    {
        if (!strings && value.Contains(',')) throw new ArgumentException("A vector item cannot contain a comma.", nameof(value));
        var items = SlotItems(serialized, strings, expand);
        foreach (var index in indices)
        {
            if (index < 0 || index >= items.Length) throw new ArgumentOutOfRangeException(nameof(indices));
            items[index] = strings ? StringItemText(value, items.Length == 1) : value;
        }
        return string.Join(strings ? ';' : ',', items);
    }

    /// <summary>Copies the listed items back from <paramref name="preset"/> (both spread first); a preset of another length gives its
    /// last item.</summary>
    public static string RestoreSlotItems(string serialized, string preset, IReadOnlyList<int> indices, bool strings, int expand)
    {
        var items = SlotItems(serialized, strings, expand);
        var source = SlotItems(preset, strings, expand);
        foreach (var index in indices)
        {
            var item = source.Length == items.Length ? source[index] : source[Math.Clamp(index, 0, source.Length - 1)];
            items[index] = strings ? item : item.Trim();
        }
        return string.Join(strings ? ';' : ',', items);
    }

    /// <summary>Vector items of filament <paramref name="filament"/> (0-based): filament_self_index lists the 1-based filament of each variant
    /// when laid out per variant; otherwise one item per filament.</summary>
    public static IReadOnlyList<int> FilamentItemIndices(string? filamentSelfIndex, int filament, int length) => OwnedItemIndices(filamentSelfIndex, filament, length);

    /// <summary>Vector items of head <paramref name="head"/> (0-based) for a per-extruder print option: laid out per print_extruder_variant
    /// entry, print_extruder_id naming each entry's 1-based extruder; without it, one item per head.</summary>
    public static IReadOnlyList<int> HeadItemIndices(string? printExtruderId, int head, int length) => OwnedItemIndices(printExtruderId, head, length);

    private static IReadOnlyList<int> OwnedItemIndices(string? ownerMap, int filament, int length)
    {
        if (ownerMap is not null)
        {
            var map = Items(ownerMap);
            if (map.Length == length)
            {
                var mapped = Enumerable.Range(0, length).Where(i => int.TryParse(map[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var owner) && owner == filament + 1).ToArray();
                if (mapped.Length != 0) return mapped;
            }
        }
        return filament >= 0 && filament < length ? [filament] : [];
    }

    /// <summary>Bed temperature keys of a serialized curr_bed_type; null for an unknown plate.</summary>
    public static (string Temperature, string InitialLayer)? BedTemperatureKeys(string bedType)
    {
        var prefix = bedType switch
        {
            "Cool Plate" => "cool_plate", "Engineering Plate" => "eng_plate", "High Temp Plate" => "hot_plate",
            "Textured PEI Plate" => "textured_plate", "Textured Cool Plate" => "textured_cool_plate",
            "Supertack Plate" => "supertack_plate", "Graphic Effect Plate" => "graphic_effect_plate", _ => null
        };
        return prefix is null ? null : (prefix + "_temp", prefix + "_temp_initial_layer");
    }
}
