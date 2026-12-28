using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Config;

/// <summary>Override levels, bottom to top.</summary>
public enum ConfigLevel
{
    /// <summary>Printer + process + N filaments combined from presets.</summary>
    Combined = 0,
    PrinterOverrides = 1,
    ProcessOverrides = 2,

    /// <summary>Project level: a complete 3MF project configuration used as the base, or `projectOverrides`.</summary>
    Project = 3,
    Plate = 4,
    PerObject = 5,
    PerPart = 6,

    /// <summary>Modifier / height range; applied in the given order.</summary>
    Range = 7,
}

/// <summary>
/// Where a layer comes from. A layout-key change is `E-CMB-OVERRIDE` in a combination request and W-CFG-UNPARSED in an import. The
/// project level carries either:
/// a complete 3MF project configuration is an import, `projectOverrides` is a combination request.
/// </summary>
public enum LayerOrigin
{
    /// <summary>Built from a combination request: the combined configuration and `printer/process/projectOverrides`.</summary>
    CombineRequest,

    /// <summary>Read from a project / 3MF: a complete project configuration, plate, object, part and range layers.</summary>
    Import,
}

/// <summary>One layer of the stack: level, report scope, its configuration and origin.</summary>
public sealed record ConfigLayer(ConfigLevel Level, string Scope, ConfigDocument Document, LayerOrigin Origin);

/// <summary>Source of one effective slot: the layer index in the stack and the source slot, or none when missing.</summary>
public readonly record struct SlotSource(int Layer, int Slot)
{
    public static SlotSource None => new(-1, -1);

    public bool IsMissing => Layer < 0;
}

/// <summary>An unrecognized key with the scope it was found in.</summary>
public readonly record struct UnrecognizedKey(string Key, string Scope);

/// <summary>Effective value of one key for one region, per slot with its source.</summary>
public sealed class EffectiveValue
{
    private readonly string[] texts;
    private readonly SlotSource[] sources;

    internal EffectiveValue(string key, KeyDefinition? definition, ValueShape shape, string[] texts, SlotSource[] sources, ConfigValue top, string? unparsedReason)
    {
        Key = key;
        Definition = definition;
        Shape = shape;
        this.texts = texts;
        this.sources = sources;
        Top = top;
        UnparsedReason = unparsedReason;
    }

    public string Key { get; }

    public KeyDefinition? Definition { get; }

    /// <summary>Scalar: one slot; vector: one slot per element; raw: one slot holding the raw text.</summary>
    public ValueShape Shape { get; }

    public int Count => texts.Length;

    public IReadOnlyList<string> Texts => texts;

    public IReadOnlyList<SlotSource> Sources => sources;

    /// <summary>The topmost layer's value (used when the value is unparsed).</summary>
    public ConfigValue Top { get; }

    /// <summary>Non-null when the value cannot be interpreted (W-CFG-UNPARSED).</summary>
    public string? UnparsedReason { get; }

    public bool IsUnparsed => UnparsedReason is not null;

    /// <summary>True when some slot has no value in any layer (nil override over a missing key).</summary>
    public bool HasMissingSlots
    {
        get
        {
            foreach (SlotSource s in sources)
            {
                if (s.IsMissing)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Effective value text in single-line form (vectors joined by the key's separator rule).</summary>
    public string LineText()
    {
        if (Shape == ValueShape.Vector)
        {
            return ConfigValueFactory.ToLineText(Key, ConfigValue.Create(ValueShape.Vector, string.Empty, texts, JsonForm.None, null, null, Top.Separator, false));
        }

        return ConfigValueFactory.ToLineText(Key, Shape == ValueShape.Raw ? ConfigValue.RawText(texts[0]) : ConfigValue.Scalar(texts[0]));
    }

    /// <summary>Same value as read: shape, texts, missing slots, unparsed reason and the separator of the text form; the layers it came from are not compared.</summary>
    internal bool SameAs(EffectiveValue other)
    {
        if (Shape != other.Shape || Top.Separator != other.Top.Separator || !string.Equals(UnparsedReason, other.UnparsedReason, StringComparison.Ordinal)
            || !texts.AsSpan().SequenceEqual(other.texts) || sources.Length != other.sources.Length)
        {
            return false;
        }

        for (int i = 0; i < sources.Length; i++)
        {
            if (sources[i].IsMissing != other.sources[i].IsMissing)
            {
                return false;
            }
        }

        return true;
    }

    internal static EffectiveValue Unparsed(string key, KeyDefinition? def, ConfigValue top, int layer, string reason)
    {
        string text = ConfigValueFactory.ToLineText(key, top);
        return new EffectiveValue(key, def, ValueShape.Raw, [text], [new SlotSource(layer, -1)], top, reason);
    }
}

/// <summary>Effective configuration of one region: per key, per slot values with sources.</summary>
public sealed class EffectiveConfig
{
    private readonly SortedDictionary<string, EffectiveValue> values;

    private readonly SortedDictionary<string, string> unrecognizedTexts;

    internal EffectiveConfig(IReadOnlyList<ConfigLayer> layers, SortedDictionary<string, EffectiveValue> values, IReadOnlyList<UnrecognizedKey> unrecognized, SortedDictionary<string, string> unrecognizedTexts, ConfigDiagnostics diagnostics, IEnumerable<ConfigUnsupportedReason> unsupported)
    {
        Layers = layers;
        this.values = values;
        this.unrecognizedTexts = unrecognizedTexts;
        Unrecognized = unrecognized;
        Diagnostics = diagnostics;
        UnsupportedReasons = ConfigUnsupportedReason.Merge(unsupported);
    }

    public IReadOnlyList<ConfigLayer> Layers { get; }

    /// <summary>Effective keys in byte order (unrecognized keys excluded).</summary>
    public IEnumerable<EffectiveValue> Values => values.Values;

    public int Count => values.Count;

    public IReadOnlyList<UnrecognizedKey> Unrecognized { get; }

    /// <summary>
    /// Value text (single-line form, as read) of each unrecognized key that has no effective value, from the topmost layer that writes
    /// it; in key byte order.
    /// Only the whole-text declaration exposes them to stages (P2 must see them, P8 writes them to CONFIG_BLOCK).
    /// </summary>
    public IEnumerable<KeyValuePair<string, string>> UnrecognizedTexts => unrecognizedTexts;

    /// <summary>Text of an unrecognized key (see <see cref="UnrecognizedTexts"/>); null when it has none.</summary>
    public string? GetUnrecognizedText(string key) => unrecognizedTexts.TryGetValue(key, out string? t) ? t : null;

    public ConfigDiagnostics Diagnostics { get; }

    /// <summary>
    /// Reasons the region is unsupported (unrecognized keys, unparsed values, protected-key changes …), de-duplicated by
    /// (key, clause, slot) and ordered by them (<see cref="ConfigUnsupportedReason.Merge"/>).
    /// </summary>
    public IReadOnlyList<ConfigUnsupportedReason> UnsupportedReasons { get; }

    public EffectiveValue? Get(string key) => values.TryGetValue(key, out EffectiveValue? v) ? v : null;

    public bool Contains(string key) => values.ContainsKey(key);

    public string ScopeOf(SlotSource s) => s.IsMissing ? "missing" : Layers[s.Layer].Scope;
}

/// <summary>
/// A command-line usage error found while building the configuration layers (`--set`
/// names a key the chosen plate also gives). The CLI reports it with exit code 2; the message names the key and the plate.
/// </summary>
public sealed class ConfigUsageException : Exception
{
    public ConfigUsageException()
    {
        Key = string.Empty;
    }

    public ConfigUsageException(string message)
        : base(message)
    {
        Key = string.Empty;
    }

    public ConfigUsageException(string message, Exception inner)
        : base(message, inner)
    {
        Key = string.Empty;
    }

    public ConfigUsageException(string key, int plate)
        : base("--set " + key + " conflicts with plate " + plate.ToString(CultureInfo.InvariantCulture) + ", which also sets it (S-CLI-001 3.2.5a)")
    {
        Key = key;
        Plate = plate;
    }

    /// <summary>The configuration key both `--set` and the plate give (after mapping filament_maps to filament_map).</summary>
    public string Key { get; }

    /// <summary>The plate number given with `--plate`.</summary>
    public int Plate { get; }
}

/// <summary>The override stack.</summary>
public static class ConfigLayering
{
    /// <summary>Plate-level metadata keys that become configuration.</summary>
    /// <summary>Plate structure keys that never become configuration (the member list is not a metadata key).</summary>
    private const string PlateFilamentVolumeMaps = "filament_volume_maps";

    private const string FilamentMapModeKey = "filament_map_mode";
    private const string FilamentVolumeMap = "filament_volume_map";
    private const string CurrBedTypeKey = "curr_bed_type";

    /// <summary>原版床型枚举的名称〔Lix PrintConfig.cpp〕。</summary>
    private static readonly SortedSet<string> BedTypeNames = new(StringComparer.Ordinal)
    {
        "Default Plate", "Supertack Plate", "Cool Plate", "Engineering Plate", "High Temp Plate", "Textured PEI Plate", "Textured Cool Plate", "Graphic Effect Plate",
    };

    /// <summary>
    /// 原版 <c>istringstream &gt;&gt; std::boolalpha &gt;&gt; bool</c>：跳过前导空白后以 <c>true</c> 开头为真，其余（含 <c>1</c>）为假。
    /// </summary>
    private static bool StreamBoolAlpha(string text) => text.AsSpan().TrimStart(" \t\n\v\f\r").StartsWith("true", StringComparison.Ordinal);

    private static readonly SortedSet<string> PlateStructureKeys =new(StringComparer.Ordinal) { "locked", "plater_id", "plater_name", "thumbnail_file", "thumbnail_no_light_file", "top_file", "pick_file", "gcode_file" };   // 后五个是盘的缩略图 / 结果文件路径，不是配置

    /// <summary>
    /// The plate layer of a 3MF input: the chosen plate's key/value metadata as text, above the base layer (including `--config`) and `--set`,
    /// below per-object / per-part layers. `filament_maps` is split on spaces and rewritten as `filament_map`; plate structure keys
    /// (`plater_id`, `plater_name`, `locked`) are skipped; of the other plate keys only the original's list enters the layer, the rest is dropped.
    /// Keys are visited in ordinal order. Returns null when the plate carries only structure keys.
    /// </summary>
    /// <param name="plate">The plate number given with `--plate` (used in the scope `plate:&lt;n&gt;` and in messages).</param>
    /// <param name="plateMetadata">The chosen plate's metadata, key → value text.</param>
    /// <param name="setOverrides">The `--set` overrides (project level), or null; a key both give is a usage error.</param>
    /// <param name="diagnostics">Receives W-CFG-UNPARSED for plate values that do not parse.</param>
    /// <exception cref="ConfigUsageException">`--set` gives a key the plate also gives (exit code 2).</exception>
    public static ConfigLayer? PlateLayer(int plate, IReadOnlyDictionary<string, string> plateMetadata, ConfigDocument? setOverrides, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(plateMetadata);
        ArgumentNullException.ThrowIfNull(diagnostics);
        string scope = "plate:" + plate.ToString(CultureInfo.InvariantCulture);
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();

        // Every plate key except the structure keys enters the layer as is, and layer admission (Resolve)
        // judges it like any other layer: an unknown key is unrecognized and ignored. Keys are taken in
        // ordinal order, never in dictionary order.
        bool plateMode = false;
        foreach (string key in new SortedSet<string>(plateMetadata.Keys, StringComparer.Ordinal))
        {
            if (PlateStructureKeys.Contains(key))
            {
                continue;
            }

            string text = plateMetadata[key];
            if (key == FilamentMapModeKey && text == "Auto")
            {
                // 旧版本写的 "Auto" 照原版不读，盘级模式保持盘的缺省值（下文）〔Lix bbs_3mf.cpp〕。
                continue;
            }

            if (key == ConfigTables.PlateFilamentMaps)
            {
                // 照原版用整数流读（同 filament_volume_maps），小于 1 的元素改为 1；读出 0 个元素时为空向量，由 P1 补齐层按 1 补足
                // 〔Lix bbs_3mf.cpp；Snapmaker_Orca.cpp〕。
                var heads = new List<string>();
                foreach (int v in StreamInts(text))
                {
                    heads.Add((v < 1 ? 1 : v).ToString(CultureInfo.InvariantCulture));
                }

                b.Set(ConfigTables.FilamentMap, ConfigValue.Vector([.. heads]));
                continue;
            }

            if (key == PlateFilamentVolumeMaps)
            {
                // Rewritten as filament_volume_map like filament_maps; a value above 1 (Hybrid, TPU High Flow) is taken back to 0
                // (Standard) on load. P2 judges a non-Standard used filament.
                // 原版用字符串流连续读整数（stream >> int）：跳过空白，读可选符号加十进制数字，读不出（含越界）即停，数字之后不要求空白
                // （"0+1" 读作 0、1；"1.5" 读作 1 后停）；> 1 收回 0；写成规范十进制（"+0"、"00"、"-0" 都是 0）。
                var elements = new List<string>();
                foreach (int v in StreamInts(text))
                {
                    elements.Add((v > 1 ? 0 : v).ToString(CultureInfo.InvariantCulture));
                }

                b.Set(FilamentVolumeMap, ConfigValue.Vector([.. elements]));
                continue;
            }

            // 其余盘键照原版只收白名单，名单外的键（printer_model_id、nozzle_volume_type、nozzle_diameters、字面 filament_map 等）不进配置
            // 〔Lix bbs_3mf.cpp〕。
            switch (key)
            {
                case "bed_type":
                    // 盘的 bed_type 写到 curr_bed_type（不是耗材键 bed_type）；"SuperTack Plate" 改作 "Supertack Plate"，读不出的名称取 Cool Plate。
                    string bed = text == "SuperTack Plate" ? "Supertack Plate" : text;
                    b.Set(CurrBedTypeKey, ConfigLineFormat.ParseValue(CurrBedTypeKey, BedTypeNames.Contains(bed) ? bed : "Cool Plate", ParseMode.Import, scope, diagnostics));
                    break;
                case "print_sequence":
                    b.Set(key, ConfigLineFormat.ParseValue(key, text is "by layer" or "by object" ? text : "by layer", ParseMode.Import, scope, diagnostics));
                    break;
                case "spiral_mode":
                case "enable_filament_dynamic_map":
                case "has_filament_switcher":
                    b.Set(key, ConfigLineFormat.ParseValue(key, StreamBoolAlpha(text) ? "1" : "0", ParseMode.Import, scope, diagnostics));
                    break;
                case FilamentMapModeKey:
                case "first_layer_print_sequence":
                case "other_layers_print_sequence":
                case "other_layers_print_sequence_nums":
                    b.Set(key, ConfigLineFormat.ParseValue(key, text, ParseMode.Import, scope, diagnostics));
                    plateMode |= key == FilamentMapModeKey;
                    break;
            }
        }

        // 盘的缺省模式：原版每个盘创建时把盘配置的 filament_map_mode 设为 Auto For Flush，盘上写了模式才覆盖；
        // 切片配置按"整份配置 → 盘配置 → 命令行附加配置"叠加，所以盘上没写模式时生效模式为 Auto For Flush，不落回工程级
        // 〔Lix PartPlate.cpp；Snapmaker_Orca.cpp〕。--set 给了模式时 --set 胜（原版命令行附加配置在盘配置之上）。
        if (!plateMode && (setOverrides is null || !setOverrides.Contains(FilamentMapModeKey)))
        {
            b.Set(FilamentMapModeKey, ConfigLineFormat.ParseValue(FilamentMapModeKey, "Auto For Flush", ParseMode.Import, scope, diagnostics));
        }

        if (b.Count == 0)
        {
            return null;
        }

        ConfigDocument document = b.Build();
        if (setOverrides is not null)
        {
            foreach (string key in document.Keys)
            {
                if (setOverrides.Contains(key))
                {
                    throw new ConfigUsageException(key, plate);
                }
            }
        }

        ConfigValidation.Validate(document, ParseMode.Import, scope, diagnostics);
        return new ConfigLayer(ConfigLevel.Plate, scope, document, LayerOrigin.Import);
    }

    /// <summary>
    /// 盘元数据的整数流读法（原版 <c>stream &gt;&gt; int</c>）：跳过空白，读可选符号加十进制数字，读不出（含越界）即停，数字之后不要求空白
    /// （"0+1" 读作 0、1；"1.5" 读作 1 后停）〔Lix bbs_3mf.cpp〕。<c>filament_maps</c> 与 <c>filament_volume_maps</c> 共用。
    /// </summary>
    private static List<int> StreamInts(string text)
    {
        var values = new List<int>();
        int pos = 0;
        while (true)
        {
            while (pos < text.Length && text[pos] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
            {
                pos++;
            }

            int start = pos;
            if (pos < text.Length && text[pos] is '+' or '-')
            {
                pos++;
            }

            int digits = pos;
            while (pos < text.Length && char.IsAsciiDigit(text[pos]))
            {
                pos++;
            }

            if (pos == digits || !int.TryParse(text.AsSpan(start, pos - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v))
            {
                return values;
            }

            values.Add(v);
        }
    }

    public static EffectiveConfig Resolve(IReadOnlyList<ConfigLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (layers.Count == 0 || (layers[0].Level != ConfigLevel.Combined && layers[0].Level != ConfigLevel.Project))
        {
            throw new ArgumentException("the stack starts with a combined or a complete project configuration", nameof(layers));
        }

        for (int i = 1; i < layers.Count; i++)
        {
            if (layers[i].Level < layers[i - 1].Level || layers[i].Level == ConfigLevel.Combined)
            {
                throw new ArgumentException("layers must be ordered bottom to top (S-CFG-001 3.1.3)", nameof(layers));
            }
        }

        for (int i = 0; i < layers.Count; i++)
        {
            if (!OriginFits(layers[i], i == 0))
            {
                throw new ArgumentException("layer " + layers[i].Scope + " at level " + layers[i].Level.ToString() + " cannot have origin " + layers[i].Origin.ToString() + " (ADR-010 6.3)", nameof(layers));
            }
        }

        var diagnostics = new ConfigDiagnostics();
        var unsupported = new List<ConfigUnsupportedReason>();
        var unrecognized = new List<UnrecognizedKey>();
        var unrecognizedTexts = new SortedDictionary<string, string>(StringComparer.Ordinal);

        // Admission: unknown keys and project-only keys below project level become unrecognized and are ignored,
        // as the reference drops keys it does not know or that do not belong to the preset type〔Lix PrintConfig.cpp, Config.cpp〕.
        var admitted = new List<SortedDictionary<string, ConfigValue>>(layers.Count);
        for (int li = 0; li < layers.Count; li++)
        {
            ConfigLayer layer = layers[li];
            var map = new SortedDictionary<string, ConfigValue>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, ConfigValue> kv in layer.Document.Entries)
            {
                string key = kv.Key;
                ConfigValue value = kv.Value;
                if (layer.Level == ConfigLevel.Plate && key == ConfigTables.PlateFilamentMaps)
                {
                    // Plate filament_maps overrides project filament_map (same element count). In the 3MF it is space-separated (`1 2
                    // 3 4`), so it is split on spaces and carried as
                    // filament_map (written with ','); the 3MF bytes stay with MDL.
                    key = ConfigTables.FilamentMap;
                    if (value.Shape != ValueShape.Vector)
                    {
                        value = value.Text.Contains(' ', StringComparison.Ordinal)
                            ? ConfigValue.Vector(value.Text.Split(' '))
                            : ConfigValueFactory.FromLine(key, value.Text, layer.Scope, diagnostics, ParseMode.Import);
                    }
                }

                KeyDefinition? def = KeyRegistry.Find(key);

                // "工程级 / 未定" keys are refused only in printerOverrides / processOverrides; in presets they are taken by the preset's
                // category (W-CFG-ASSUMED), so the combined
                // base admits them. The per-part category (`extruder`) is admitted only at project level and above.
                bool refused = def is not null && layer.Level < ConfigLevel.Project
                    && ((def.Category == KeyCategory.ProjectOnly && layer.Level != ConfigLevel.Combined) || def.Category == KeyCategory.ObjectLevel);
                if (def is null || refused)
                {
                    unrecognized.Add(new UnrecognizedKey(kv.Key, layer.Scope));
                    unrecognizedTexts[kv.Key] = ConfigValueFactory.ToLineText(kv.Key, kv.Value); // higher layers replace lower
                    continue;
                }

                map[key] = value;
            }

            admitted.Add(map);
        }

        var allKeys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (SortedDictionary<string, ConfigValue> m in admitted)
        {
            foreach (string k in m.Keys)
            {
                allKeys.Add(k);
            }
        }

        // Layout keys may not be changed by any overlay, so the base layer fixes the target lengths.
        LayoutCounts counts = LayoutCounts.FromBase(admitted[0]);
        var values = new SortedDictionary<string, EffectiveValue>(StringComparer.Ordinal);
        foreach (string key in allKeys)
        {
            EffectiveValue? v = ResolveKey(key, layers, admitted, counts, diagnostics, unsupported);
            if (v is not null)
            {
                values[key] = v;
            }
        }

        // A known key refused below project level but admitted above it has an effective value and is not listed twice.
        foreach (string key in values.Keys)
        {
            unrecognizedTexts.Remove(key);
        }

        return new EffectiveConfig(layers, values, unrecognized, unrecognizedTexts, diagnostics, unsupported);
    }

    private static EffectiveValue? ResolveKey(string key, IReadOnlyList<ConfigLayer> layers, List<SortedDictionary<string, ConfigValue>> admitted, LayoutCounts counts, ConfigDiagnostics diagnostics, List<ConfigUnsupportedReason> unsupported)
    {
        KeyDefinition def = KeyRegistry.Find(key)!;
        string[]? texts = null;
        SlotSource[]? sources = null;
        ConfigValue? top = null;
        bool isVector = def.IsVector;

        // An overlay has the target length of the layout it inherits, 1 element where the class accepts
        // it, or no element. Null when the key has no target (lists, pending, layout keys) or the base lacks the
        // layout key that defines it.
        int? target = ConfigTables.IsLayoutKey(key) ? null : counts.TargetLength(def.Expansion);
        // filament_volume_map 照原版整键替换、不按单元素广播：盘级值长度不等于耗材数时原版不用
        // 〔Lix bbs_3mf.cpp 盘级整键写入；PrintConfig.cpp 长度等于耗材数才用〕。
        // filament_map 同样整键替换：盘级 [2] 原版读作 [2]，再按 1 补齐为 2,1,…（P1 补齐层）
        // 〔Lix Snapmaker_Orca.cpp apply 整键、补齐〕。
        bool acceptsOne = LayoutCounts.AcceptsOneElement(def.Expansion) && key != FilamentVolumeMap && key != ConfigTables.FilamentMap;
        bool isList = def.Expansion is VectorExpansion.List or VectorExpansion.Undetermined or VectorExpansion.PerPlate or VectorExpansion.LayoutKey;
        for (int li = 0; li < layers.Count; li++)
        {
            if (!admitted[li].TryGetValue(key, out ConfigValue? v))
            {
                continue;
            }

            ConfigLayer layer = layers[li];
            bool overlay = li > 0;
            if (v.Shape == ValueShape.Raw || v.ShapeUnparsed || (v.Shape == ValueShape.Vector) != isVector)
            {
                return Unparsed(key, def, v, li, layer, "S-CFG-001 3.8.4(c)", diagnostics, unsupported);
            }

            // Judged by value text. Any written element that differs from the layer
            // below — a one-element override equal to every element, a `nil` element — and any overlay that brings in
            // a layout key the layers below lack are violations.
            if (overlay && ConfigTables.IsProtectedKey(key) && (texts is null || ChangesProtected(texts, v)))
            {
                string written = ConfigValueFactory.ToLineText(key, v);
                string detail;
                if (layer.Origin == LayerOrigin.CombineRequest)
                {
                    detail = diagnostics.AddMessage(
                        texts is null ? "E-CMB-OVERRIDE.introduces" : "E-CMB-OVERRIDE.changes", "S-CFG-001 3.6.7", key, layer.Scope, -1, written,
                        new Messages.MessageArg("option", key)).Detail;
                }
                else
                {
                    detail = diagnostics.AddMessage(
                        texts is null ? "W-CFG-UNPARSED.layout_key_introduced" : "W-CFG-UNPARSED.layout_key_changed", "S-CFG-001 3.1.6", key, layer.Scope, -1, written,
                        new Messages.MessageArg("option", key)).Detail;
                }

                unsupported.Add(new ConfigUnsupportedReason(key, "S-CFG-001 3.1.6", ConfigUnsupportedReason.WholeKey, detail + " at " + layer.Scope));
                continue;
            }

            if (!isVector)
            {
                top = v;
                texts = [v.Text];
                sources = [new SlotSource(li, -1)];
                continue;
            }

            string[] el = v.ElementArray;

            // The base layer's own length is checked by the expansion; overlays are checked here.
            // 长度不符照原版不拒绝、照常叠加（叠加见下文长度不等一支），只记假定。
            if (overlay && target is int t && !LayoutCounts.LengthFits(el.Length, t, acceptsOne))
            {
                diagnostics.AddMessage(
                    "W-CFG-ASSUMED.override_length", "S-CFG-001 3.1.6", key, layer.Scope, -1, ConfigValueFactory.ToLineText(key, v),
                    new Messages.MessageArg("count", Num(el.Length)), new Messages.MessageArg("one", acceptsOne ? "1" : null), new Messages.MessageArg("expected", Num(t)));
            }

            top = v;
            if (texts is null || texts.Length == 0 || el.Length == 0)
            {
                // First layer with the key, or a value below / above that is the empty vector: an empty vector is a
                // written value that replaces the layers below; over an empty vector nothing is
                // inherited, so nil in an overlay leaves the slot missing.
                texts = new string[el.Length];
                sources = new SlotSource[el.Length];
                for (int s = 0; s < el.Length; s++)
                {
                    texts[s] = el[s];
                    sources[s] = overlay && IsNil(el[s]) ? SlotSource.None : new SlotSource(li, s);
                }

                continue;
            }

            if (!overlay)
            {
                continue;
            }

            if (isList && el.Length != texts.Length)
            {
                // Lists are not expanded: the override replaces the whole vector; nil keeps the element below.
                var lt = new string[el.Length];
                var ls = new SlotSource[el.Length];
                for (int s = 0; s < el.Length; s++)
                {
                    bool below = IsNil(el[s]) && s < texts.Length;
                    lt[s] = below ? texts[s] : el[s];
                    ls[s] = below ? sources![s] : (IsNil(el[s]) ? SlotSource.None : new SlotSource(li, s));
                }

                texts = lt;
                sources = ls;
                continue;
            }

            if (el.Length == 1 && acceptsOne)
            {
                // One element applies to every slot.
                if (!IsNil(el[0]))
                {
                    for (int s = 0; s < texts.Length; s++)
                    {
                        texts[s] = el[0];
                        sources![s] = new SlotSource(li, 0);
                    }
                }

                continue;
            }

            if (texts.Length == 1 && acceptsOne && target == el.Length)
            {
                // The value below has 1 element valid for every slot: spread it to the target length
                // before the per-slot overlay; every spread slot keeps the source of that element.
                texts = Spread(texts[0], el.Length);
                sources = Spread(sources![0], el.Length);
            }

            if (el.Length != texts.Length)
            {
                // 照原版：结果长度取覆盖层；非 nil 元素取覆盖值，nil 取下层同位元素，下层不够长时取其末位
                // 〔Lix Config.hpp <c>ConfigOptionVector::apply_override</c>，无变体下标时的取值〕。
                diagnostics.AddMessage(
                    "W-CFG-ASSUMED.override_length_below", "S-CFG-001 3.1.6", key, layer.Scope, -1, ConfigValueFactory.ToLineText(key, v),
                    new Messages.MessageArg("count", Num(el.Length)), new Messages.MessageArg("below", Num(texts.Length)));
                var mt = new string[el.Length];
                var ms = new SlotSource[el.Length];
                for (int s = 0; s < el.Length; s++)
                {
                    int b = Math.Min(s, texts.Length - 1);
                    mt[s] = IsNil(el[s]) ? texts[b] : el[s];
                    ms[s] = IsNil(el[s]) ? sources![b] : new SlotSource(li, s);
                }

                texts = mt;
                sources = ms;
                continue;
            }

            for (int s = 0; s < el.Length; s++)
            {
                if (!IsNil(el[s]))
                {
                    texts[s] = el[s];
                    sources![s] = new SlotSource(li, s);
                }
            }
        }

        if (texts is null || top is null)
        {
            return null;
        }

        return new EffectiveValue(key, def, isVector ? ValueShape.Vector : ValueShape.Scalar, SerializedNumbers(key, texts), sources!, top, null);
    }

    /// <summary>
    /// 按 float 读的键（<see cref="Pipeline.Stages.SupportRuleEval.PercentReadsAsNumber"/>）元素尾随的 <c>%</c> 照原版去掉：原版读入时 `%` 留在流里不读，
    /// 之后各处用的、配置块写出的都是读到的数（`22%` 写 `22`）〔Lix Config.hpp〕。这里让按原文自读的读者与配置块（U1 校验器从中读数）看到同一个数；其余元素照原文。
    /// 原版为"数值或百分数"而本表按 float 登记的键（<see cref="OriginalFloatOrPercentKeys"/>）% 有意义，不去。
    /// </summary>
    private static string[] SerializedNumbers(string key, string[] texts)
    {
        if (!Array.Exists(texts, t => t.EndsWith('%')))
        {
            return texts;
        }

        // 整数键同样照原版：`30%` 以整数流读作 30，配置块写 30〔Lix Config.hpp〕；
        // 耗材号 / 头号类键不在内（见 IntPercentReadsAsNumber）。只去"整数字面量 + 一个 %"的 %，其余照原文（照旧判不合法）。
        if (Pipeline.Stages.SupportRuleEval.IntPercentReadsAsNumber(key))
        {
            var ints = new string[texts.Length];
            for (int i = 0; i < texts.Length; i++)
            {
                string x = texts[i];
                ints[i] = x.Length > 1 && x[^1] == '%' && ConfigNumber.TryParseInt(x.AsSpan(0, x.Length - 1), out _) ? x[..^1] : x;
            }

            return ints;
        }

        if (!Pipeline.Stages.SupportRuleEval.PercentReadsAsNumber(key) || OriginalFloatOrPercentKeys.Contains(key))
        {
            return texts;
        }

        var result = new string[texts.Length];
        for (int i = 0; i < texts.Length; i++)
        {
            string x = texts[i];
            result[i] = x.Length > 1 && x[^1] == '%' && ConfigNumber.IsLiteral(x.AsSpan(0, x.Length - 1)) ? x[..^1] : x;
        }

        return result;
    }

    /// <summary>
    /// 原版类型为 <c>coFloatOrPercent</c>、键表按 float 登记的键：读者自己按"mm 或百分比"读原文（如绕行上限按直线长度的百分比），配置块也照原文写出
    /// 〔Lix PrintConfig.cpp <c>infill_anchor_max</c>、<c>max_travel_detour_distance</c>、<c>support_transition_flow_ratio</c>〕。
    /// </summary>
    private static readonly HashSet<string> OriginalFloatOrPercentKeys = new(StringComparer.Ordinal)
    {
        "infill_anchor_max", "max_travel_detour_distance", "support_transition_flow_ratio",
    };

    private static EffectiveValue Unparsed(string key, KeyDefinition def, ConfigValue v, int li, ConfigLayer layer, string clause, ConfigDiagnostics diagnostics, List<ConfigUnsupportedReason> unsupported)
    {
        string reason = diagnostics.AddMessage("W-CFG-UNPARSED.type_mismatch", "S-CFG-001 3.9.3(b)", key, layer.Scope, -1, ConfigValueFactory.ToLineText(key, v)).Detail;
        unsupported.Add(new ConfigUnsupportedReason(key, clause, ConfigUnsupportedReason.WholeKey, reason + " at " + layer.Scope));
        return EffectiveValue.Unparsed(key, def, v, li, reason);
    }

    private static bool ChangesProtected(string[] below, ConfigValue v)
    {
        if (v.Shape != ValueShape.Vector)
        {
            return below.Length != 1 || !string.Equals(below[0], v.Text, StringComparison.Ordinal);
        }

        string[] el = v.ElementArray;
        if (el.Length != below.Length)
        {
            return true;
        }

        for (int s = 0; s < el.Length; s++)
        {
            if (!string.Equals(el[s], below[s], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsNil(string text) => string.Equals(text, ConfigTypes.NilText, StringComparison.Ordinal);

    /// <summary>
    /// Levels with a fixed origin: printer / process overrides come from the combination request; the combined base is built from one;
    /// plate and above
    /// come from a 3MF. The project level carries either, except that a project base is a complete configuration and so an import.
    /// </summary>
    private static bool OriginFits(ConfigLayer layer, bool isBase) => layer.Level switch
    {
        ConfigLevel.Combined or ConfigLevel.PrinterOverrides or ConfigLevel.ProcessOverrides => layer.Origin == LayerOrigin.CombineRequest,
        ConfigLevel.Project => !isBase || layer.Origin == LayerOrigin.Import,
        _ => layer.Origin == LayerOrigin.Import,
    };

    private static T[] Spread<T>(T value, int count)
    {
        var a = new T[count];
        Array.Fill(a, value);
        return a;
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Element counts that fix the target length of each expansion class. A null
/// count is unknown (the defining layout key is absent or unreadable); the target is then unknown too.
/// </summary>
internal readonly record struct LayoutCounts(
    int? Heads,
    VectorLayout Printer,
    VectorLayout Process,
    VectorLayout Filament,
    int? PrinterColumns,
    int? ProcessColumns,
    int? PrinterSlots,
    int? ProcessSlots,
    int? FilamentSlots,
    int? Filaments,
    int? FilamentColumns)
{
    /// <summary>Counts from the base layer's layout keys (the layout is a property of the whole base).</summary>
    public static LayoutCounts FromBase(IReadOnlyDictionary<string, ConfigValue> layer)
    {
        int? Count(string key) =>
            layer.TryGetValue(key, out ConfigValue? v) && v.Shape == ValueShape.Vector && !v.ShapeUnparsed ? v.ElementArray.Length : null;

        VectorLayout printer = layer.ContainsKey(ConfigTables.PrinterExtruderId) ? VectorLayout.B : VectorLayout.A;
        VectorLayout process = layer.ContainsKey(ConfigTables.PrintExtruderId) ? VectorLayout.B : VectorLayout.A;
        VectorLayout filament = layer.ContainsKey(ConfigTables.FilamentSelfIndex) ? VectorLayout.B : VectorLayout.A;
        return new LayoutCounts(
            Count(ConfigTables.NozzleDiameter),
            printer,
            process,
            filament,
            Count(ConfigTables.PrinterFlowSupport),
            Count(ConfigTables.ProcessFlowSupport),
            printer == VectorLayout.B ? Count(ConfigTables.PrinterExtruderId) : null,
            process == VectorLayout.B ? Count(ConfigTables.PrintExtruderId) : null,
            filament == VectorLayout.B ? Count(ConfigTables.FilamentSelfIndex) : null,
            Count(ConfigTables.FilamentMap) ?? Count("filament_colour"), // 缺 filament_map 时照原版按 filament_colour 计耗材数
            Count(ConfigTables.FilamentFlowSupport));
    }

    /// <summary>
    /// Target length of an expansion class; null for scalars, lists, pending classes and layout
    /// keys, and whenever a count it depends on is unknown (for example N without `filament_map`).
    /// </summary>
    public int? TargetLength(VectorExpansion x) => x switch
    {
        VectorExpansion.PerExtruder => Heads,
        VectorExpansion.PerExtruderSlot => Printer == VectorLayout.A ? Heads : PrinterSlots,
        VectorExpansion.PrinterSlot => Printer == VectorLayout.A ? PrinterColumns : PrinterSlots,
        VectorExpansion.ProcessSlot => Process == VectorLayout.A ? ProcessColumns : ProcessSlots,
        VectorExpansion.MachineLimits => Printer == VectorLayout.A ? 2 : 2 * PrinterSlots,
        VectorExpansion.PerFilament => Filaments,

        // Layout B: filament slots. A read layout-A configuration: C columns when N = 1, N when N > 1.
        VectorExpansion.PerFilamentSlot => Filament == VectorLayout.B ? FilamentSlots : (Filaments == 1 ? FilamentColumns : Filaments),
        VectorExpansion.FilamentPair => 2 * Filaments,
        VectorExpansion.FilamentMatrix => Filaments * Filaments * Heads,
        VectorExpansion.FixedPair => 2,
        _ => null,
    };

    /// <summary>
    /// Classes for which one element is valid for every head / filament / slot; not the fixed-length
    /// classes, and not "按盘": one element belongs to plate 1 only, it is never broadcast.
    /// </summary>
    public static bool AcceptsOneElement(VectorExpansion x) =>
        x is not (VectorExpansion.FilamentPair or VectorExpansion.FilamentMatrix or VectorExpansion.FixedPair or VectorExpansion.PerPlate);

    /// <summary>The target length, 1 where accepted, or the empty vector.</summary>
    public static bool LengthFits(int count, int target, bool acceptsOne) =>
        count == 0 || count == target || (acceptsOne && count == 1);
}
