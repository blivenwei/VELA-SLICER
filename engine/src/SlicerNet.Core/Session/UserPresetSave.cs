using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Session;

/// <summary>
/// <c>user-preset-command</c> 的 <c>save</c>：把应用的生效配置存成用户工艺预设。起点是父系统预设；只取父预设有的工艺键，预设身份、兼容条件与两个布局键保留父预设的；生效列按变体归到父预设的存储列（与工程保存同一套 <see
/// cref="ProjectSave.StoreColumn"/>），
/// <c>sourceHeads</c> 以外的头（派生工艺）的列不参与。写出与父预设不同的键加两个布局键：可空的按变体工艺向量里与父预设相同的列写 <c>nil</c>，<c>scalar_when_uniform</c> 的向量整列写、各列相同时写成单值。
/// 派生头上的逐头编辑（<c>headEdits</c>）按原版头值布局存（<see cref="PerHeadNormalise.StorePerHead"/>），写出时父预设先按其布局重排。
/// </summary>
public static class UserPresetSave
{
    /// <summary>一个原版键的文字按原版读入再写出（<c>user-preset-command</c> 的 <c>patch</c> 核对 <c>filament_shrink</c>）：读不成时返回假、<paramref name="error"/>
    /// 为原因；<paramref name="count"/> 为读入后的元素个数（标量为 1）。</summary>
    public static bool TryCanonicalizeOption(string key, string text, out string canonical, out int count, out string? error)
    {
        count = 0;
        if (!NativeOptionCodec.TryCanonicalize(key, text, out canonical, out error))
        {
            return false;
        }

        count = NativeOptionCodec.TryGetItems(key, canonical, out string[] items) ? items.Length : 0;
        return true;
    }

    private const string Nil = "nil";

    /// <summary>派生头列的变体占位：不可能与真实变体同名。</summary>
    private const string DerivedHead = "\0derived";

    /// <summary>不取请求值、保留父预设的键。</summary>
    private static readonly HashSet<string> Kept = new(StringComparer.Ordinal)
    {
        "inherits", "print_settings_id", "compatible_printers", "compatible_printers_condition", "compatible_prints",
        "compatible_prints_condition", "print_extruder_id", "print_extruder_variant",
    };

    /// <summary>
    /// 存储内容（键 → 字符串或字符串数组，含 <c>version</c>、<c>name</c>、<c>from</c>）；不能存时 null，<paramref name="errorCode"/> 与 <paramref name="message"/> 为应答。
    /// <paramref name="configuration"/> 为请求的 <c>configuration</c>（值已确认是字符串）；<paramref name="sourceHeads"/> 为从 0 起的非派生头，null 为全部；
    /// <paramref name="headEdits"/> 为请求的 <c>headEdits</c>（未给为 null）。
    /// </summary>
    public static JsonObject? Build(ResolvedPreset parent, string version, string name, IReadOnlyDictionary<string, string> configuration,
        IReadOnlyCollection<int>? sourceHeads, JsonElement? headEdits, out string? errorCode, out string? message)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(configuration);
        errorCode = null;
        message = null;
        var diagnostics = new ConfigDiagnostics();
        Dictionary<string, ConfigValue> reference = PresetCombiner.Loaded(parent, PresetCombiner.Print, diagnostics);
        var saved = new Dictionary<string, ConfigValue>(reference, StringComparer.Ordinal);
        var effectiveText = new Dictionary<string, string>(configuration, StringComparer.Ordinal);
        // 两个布局键也须按原版类型读得出（set_deserialize_strict）。
        foreach (string layoutKey in (string[])["print_extruder_id", "print_extruder_variant"])
        {
            if (configuration.TryGetValue(layoutKey, out string? layoutText) && !NativeOptionCodec.TryCanonicalize(layoutKey, layoutText, out _, out string? why))
            {
                errorCode = "ConfigurationInvalid";
                message = why ?? (layoutKey + ": invalid value \"" + layoutText + "\"");
                return null;
            }
        }

        ProjectSave.Columns effective = ProjectSave.ColumnsOf(effectiveText, "print_extruder_id", "print_extruder_variant");
        ProjectSave.Columns allColumns = effective;
        if (headEdits is not null && sourceHeads is null)
        {
            errorCode = "InvalidArgument";
            message = "headEdits needs sourceHeads";
            return null;
        }

        if (sourceHeads is not null)
        {
            // 派生头的列不归任何存储列（变体名不可能相同）。
            string[] variants = [.. effective.Variants];
            for (int k = 0; k < variants.Length; k++)
            {
                // 只排除明确属于某头（id ≥ 1）且不在 sourceHeads 里的列；共享列（id 0）与无主列照常参与。
                if (int.TryParse(effective.Owners[k], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int owner)
                    && owner >= 1 && !sourceHeads.Contains(owner - 1))
                {
                    variants[k] = DerivedHead;
                }
            }

            effective = effective with { Variants = variants };
        }

        ProjectSave.Columns stored = ProjectSave.ColumnsOf(saved, "print_extruder_id", "print_extruder_variant");
        var printKeys = new HashSet<string>(LixDefaults.KeysOfPresetType(PresetCombiner.Print), StringComparer.Ordinal);
        string[] keys = [.. configuration.Keys];
        StableSort.Sort(keys, StringComparer.Ordinal);
        foreach (string key in keys)
        {
            if (!printKeys.Contains(key) || Kept.Contains(key) || !saved.ContainsKey(key))
            {
                continue;
            }

            // 按原版类型读值（数值、布尔、枚举），读不出的不存；存读入后再写出的规范文本，同值不同写法（100 与 100.0）算相同。
            if (!NativeOptionCodec.TryCanonicalize(key, configuration[key], out string canonical, out string? invalid) || PresetSelection.Parse(key, canonical) is not { } value)
            {
                errorCode = "ConfigurationInvalid";
                message = invalid ?? (key + ": invalid value \"" + configuration[key] + "\"");
                return null;
            }

            bool perColumn = LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Load.Variant == "print";
            if (ProjectSave.StoreColumn(saved, value, key, effective, stored, perColumn, byOwner: false) is { } problem)
            {
                errorCode = "ConfigurationInvalid";
                message = problem;
                return null;
            }
        }

        if (headEdits is { } he && StoreHeadEdits(saved, configuration, he, effective, allColumns, out errorCode, out message) is false)
        {
            return null;
        }

        saved["inherits"] = ConfigValue.Scalar(parent.Name);
        saved["print_settings_id"] = ConfigValue.Scalar(name);
        // 头值布局比父预设宽：父预设按其布局重排后再比（照 Preset.cpp save_reference → reference_in_layout_of）。
        Dictionary<string, ConfigValue> layoutReference = PerHeadNormalise.ReferenceInLayoutOf(saved, reference);
        var json = new JsonObject { ["version"] = version, ["name"] = name, ["from"] = "User" };
        foreach ((string key, ConfigValue value) in new SortedDictionary<string, ConfigValue>(saved, StringComparer.Ordinal))
        {
            bool layout = key is "print_extruder_id" or "print_extruder_variant";
            if (!layout && layoutReference.TryGetValue(key, out ConfigValue? before) && Same(key, value, before))
            {
                continue;
            }

            json[key] = Written(key, value, layoutReference.GetValueOrDefault(key), saved);
        }

        return json;
    }

    /// <summary>
    /// A standalone user preset (Lix <c>save_current_preset(name, detach = true)</c>; the cloned filament / process presets of "Create printer"):
    /// the parent system preset's complete configuration (<see cref="PresetCombiner.Loaded"/>) with <paramref name="configuration"/> applied,
    /// <c>inherits</c> empty and the type's settings id set to <paramref name="name"/>; every key is written (no parent to differ from).
    /// Keys of another preset type are ignored; a value that does not read as the option's type is <c>ConfigurationInvalid</c>.
    /// </summary>
    public static JsonObject? BuildDetached(ResolvedPreset parent, string type, string settingsIdKey, string version, string name,
        IReadOnlyDictionary<string, string> configuration, out string? errorCode, out string? message)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(configuration);
        errorCode = null;
        message = null;
        Dictionary<string, ConfigValue> saved = PresetCombiner.Loaded(parent, type, new ConfigDiagnostics());
        var typeKeys = new HashSet<string>(LixDefaults.KeysOfPresetType(type), StringComparer.Ordinal);
        string[] keys = [.. configuration.Keys];
        StableSort.Sort(keys, StringComparer.Ordinal);
        foreach (string key in keys)
        {
            if (!typeKeys.Contains(key) || key is "inherits" || key == settingsIdKey)
            {
                continue;
            }

            if (!NativeOptionCodec.TryCanonicalize(key, configuration[key], out string canonical, out string? invalid) || PresetSelection.Parse(key, canonical) is not { } value)
            {
                errorCode = "ConfigurationInvalid";
                message = invalid ?? (key + ": invalid value \"" + configuration[key] + "\"");
                return null;
            }

            saved[key] = value;
        }

        saved["inherits"] = ConfigValue.Scalar(string.Empty);
        saved[settingsIdKey] = settingsIdKey == "filament_settings_id" ? ConfigValue.Vector([name]) : ConfigValue.Scalar(name);
        var json = new JsonObject { ["version"] = version, ["name"] = name, ["from"] = "User" };
        foreach ((string key, ConfigValue value) in new SortedDictionary<string, ConfigValue>(saved, StringComparer.Ordinal))
        {
            json[key] = Written(key, value, null, saved);
        }

        return json;
    }

    /// <summary>
    /// <c>headEdits</c>（行为对照 RC2 user_presets.inc）：<c>{"&lt;从 0 起的头&gt;": [键]}</c>，派生头上用户设的值。每个键须是 <c>configuration</c> 里能按头设的工艺键、
    /// 每个工艺列一个值；没编辑的派生列先取同变体的源列，再按头值布局存。形状不对回 <c>InvalidArgument</c>，存不了回 <c>ConfigurationInvalid</c>。
    /// </summary>
    private static bool StoreHeadEdits(Dictionary<string, ConfigValue> saved, IReadOnlyDictionary<string, string> configuration, JsonElement headEdits,
        ProjectSave.Columns effective, ProjectSave.Columns allColumns, out string? errorCode, out string? message)
    {
        errorCode = "InvalidArgument";
        if (EditedKeys(headEdits, configuration, out message) is not { } edited)
        {
            return false;
        }

        errorCode = "ConfigurationInvalid";
        if (PrinterColumns(configuration, out message) is not { } printer)
        {
            return false;
        }

        // 每个变体的第一个源列：没编辑的派生列取它的值（派生列的变体是占位，不会被取作源列）。
        var sourceOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int k = 0; k < effective.Variants.Length; k++)
        {
            sourceOf.TryAdd(effective.Variants[k], k);
        }

        foreach ((string key, HashSet<string> editedBy) in edited)
        {
            if (!NativeOptionCodec.TryCanonicalize(key, configuration[key], out string canonical, out string? invalid) || !NativeOptionCodec.TryGetItems(key, canonical, out string[] items))
            {
                message = invalid ?? (key + ": invalid value \"" + configuration[key] + "\"");
                return false;
            }

            if (items.Length != allColumns.Variants.Length)
            {
                errorCode = "InvalidArgument";
                message = key + ": one value per process column required for headEdits";
                return false;
            }

            for (int k = 0; k < items.Length; k++)
            {
                if (effective.Variants[k] == DerivedHead && !editedBy.Contains(allColumns.Owners[k]) && sourceOf.TryGetValue(allColumns.Variants[k], out int source))
                {
                    items[k] = items[source];
                }
            }

            if (PerHeadNormalise.StorePerHead(saved, items, key, allColumns.Owners, allColumns.Variants, printer) is { } problem)
            {
                message = problem;
                return false;
            }
        }

        errorCode = null;
        message = null;
        return true;
    }

    /// <summary><c>headEdits</c> 读成 键 → 编辑过它的头（从 1 起的头号文本，与 <c>print_extruder_id</c> 同写法），按键名序；形状不对为 null，<paramref name="problem"/> 为原因。</summary>
    private static SortedDictionary<string, HashSet<string>>? EditedKeys(JsonElement headEdits, IReadOnlyDictionary<string, string> configuration, out string? problem)
    {
        problem = "headEdits must map 0-based tool heads to option keys";
        if (headEdits.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var edited = new SortedDictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (JsonProperty entry in headEdits.EnumerateObject())
        {
            if (!int.TryParse(entry.Name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int head) || head == int.MaxValue)
            {
                problem = "headEdits keys must be 0-based tool heads";
                return null;
            }

            if (entry.Value.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string owner = (head + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (JsonElement item in entry.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } key || !configuration.ContainsKey(key) || !PerHeadNormalise.IsHeadEditable(key))
                {
                    problem = "headEdits names a key that is not a per-head process value of the configuration";
                    return null;
                }

                if (!edited.TryGetValue(key, out HashSet<string>? heads))
                {
                    edited[key] = heads = new HashSet<string>(StringComparer.Ordinal);
                }

                heads.Add(owner);
            }
        }

        problem = null;
        return edited;
    }

    /// <summary>widen 与尺寸戳要的打印机列，取自请求的生效配置；读不出时 null，<paramref name="problem"/> 为原因。</summary>
    private static Dictionary<string, ConfigValue>? PrinterColumns(IReadOnlyDictionary<string, string> configuration, out string? problem)
    {
        problem = null;
        var printer = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (string key in (string[])["nozzle_diameter", "printer_extruder_id", "printer_extruder_variant", "extruder_variant_list"])
        {
            if (!configuration.TryGetValue(key, out string? text))
            {
                continue;
            }

            if (!NativeOptionCodec.TryCanonicalize(key, text, out string canonical, out string? invalid) || PresetSelection.Parse(key, canonical) is not { } value)
            {
                problem = invalid ?? (key + ": invalid value \"" + text + "\"");
                return null;
            }

            printer[key] = value;
        }

        return printer;
    }

    /// <summary>The <c>.info</c> beside a new user preset: a new preset's sync fields are empty.</summary>
    public static string Info => "sync_info = \nuser_id = \nsetting_id = \nbase_id = \nupdated_time = 0\n";

    private static JsonNode Written(string key, ConfigValue value, ConfigValue? parent, Dictionary<string, ConfigValue> saved)
    {
        if (value.Shape != ValueShape.Vector)
        {
            return JsonValue.Create(value.Text);
        }

        var items = new List<string>(value.Elements);
        LixDefaults.TryGet(key, out LixDefaults.Entry e);
        bool uniform = e is { ScalarWhenUniform: true };
        if (e is { Nullable: true, Load.Variant: "print" } && !uniform && items.Count > 1 && parent is { Shape: ValueShape.Vector })
        {
            for (int j = 0; j < items.Count && j < parent.Elements.Count; j++)
            {
                // 标记过的头列照写（照 Preset.cpp keep_marked_columns）。
                if (SameItem(key, items[j], parent.Elements[j]) && (key == "print_extruder_override" || !PerHeadNormalise.IsMarked(saved, j, key)))
                {
                    items[j] = Nil;
                }
            }
        }

        if (uniform && items.Count > 0 && items.All(x => x == items[0]))
        {
            return JsonValue.Create(items[0]);
        }

        var array = new JsonArray();
        foreach (string item in items)
        {
            array.Add((JsonNode?)JsonValue.Create(item));
        }

        return array;
    }

    /// <summary>读入后的值相同（原版 <c>ConfigOption ==</c>）：按原版编解码比较规范元素，读不出时比原文。</summary>
    private static bool Same(string key, ConfigValue a, ConfigValue b)
    {
        string ta = PresetSelection.Text(key, a);
        string tb = PresetSelection.Text(key, b);
        if (ta == tb)
        {
            return true;
        }

        return NativeOptionCodec.TryGetItems(key, ta, out string[] ia) && NativeOptionCodec.TryGetItems(key, tb, out string[] ib) && ia.SequenceEqual(ib, StringComparer.Ordinal);
    }

    private static bool SameItem(string key, string a, string b) =>
        a == b || (NativeOptionCodec.TryGetItems(key, a, out string[] ia) && NativeOptionCodec.TryGetItems(key, b, out string[] ib) && ia.SequenceEqual(ib, StringComparer.Ordinal));
}
