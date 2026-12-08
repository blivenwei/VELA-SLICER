using System;
using System.Collections.Generic;
using System.IO;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>A loaded user preset: its effective preset, the system parent name (empty without one), its file and its differences from the parent.</summary>
/// <remarks>
/// <see cref="NeedsColumnMapping"/>: the file has Snapmaker 2.4 flow keys, other variant columns than the parent, a vector of another
/// width or (process) different values per column,
/// omits the layout of a multi-column parent, or writes a number or bool not in its plain form. The original then matches columns by
/// (variant, extruder id)
/// 〔<c>update_diff_values_to_child_config</c>〕, not done here, so <see cref="Preset"/> and <see cref="Values"/> are by position and
/// callers that report values must not rely on them.
/// </remarks>
public sealed record UserPreset(ResolvedPreset Preset, string Inherits, string File, IReadOnlyList<KeyValuePair<string, string>> Values, bool NeedsColumnMapping);

/// <summary>A <c>.json</c> file of a user preset directory that was not loaded, and why.</summary>
public sealed record UserPresetRejection(string File, string Message);

/// <summary>The user presets of one directory, per category, in name order.</summary>
public sealed record UserPresetSet(IReadOnlyList<UserPreset> Processes, IReadOnlyList<UserPreset> Filaments, IReadOnlyList<UserPreset> Printers, IReadOnlyList<UserPresetRejection> Rejected)
{
    public IReadOnlyList<UserPreset> Of(PresetCategory category) => category switch
    {
        PresetCategory.Process => Processes,
        PresetCategory.Filament => Filaments,
        _ => Printers,
    };
}

/// <summary>
/// User presets: the original's layout <c>&lt;directory&gt;/{process,filament,machine}/&lt;name&gt;.json</c>, each file a difference
/// from the system preset named by <c>inherits</c>
/// 〔Lix <c>PresetCollection::load_presets</c>、<c>resolve_user_preset</c>〕. Read only; an unusable file is listed as rejected and never
/// fails the directory.
/// </summary>
public static class UserPresets
{
    /// <summary>The original's fixed text for a file that was skipped without a loader message.</summary>
    public const string NotLoaded = "Not loaded: invalid JSON, another preset type, a missing system parent, or a name already used by a system preset";

    private static readonly string[] ColumnKeys = ["print_extruder_variant", "print_extruder_id", "filament_extruder_variant", "printer_extruder_variant", "printer_extruder_id"];

    /// <summary>Snapmaker Orca 2.4 flow keys: the original turns them into variant columns before the parent merge 〔<c>normalize_snapmaker_flow_preset</c>〕.</summary>
    private static readonly string[] FlowKeys = ["filament_flow_support", "process_flow_support", "printer_flow_support", "filament_flow_step_size", "filament_volume_type", "filament_grouping_mode"];

    private static readonly (PresetCategory Category, string Dir, string Type, string SettingsId)[] Kinds =
    [
        (PresetCategory.Process, "process", "process", "print_settings_id"),
        (PresetCategory.Filament, "filament", "filament", "filament_settings_id"),
        (PresetCategory.Machine, "machine", "machine", "printer_settings_id"),
    ];

    /// <summary>The subdirectory of a category (<c>process</c>, <c>filament</c>, <c>machine</c>).</summary>
    public static string Subdirectory(PresetCategory category) => Kind(category).Dir;

    /// <summary>The key naming a preset of the category (<c>print_settings_id</c> etc.).</summary>
    public static string SettingsIdKey(PresetCategory category) => Kind(category).SettingsId;

    /// <summary>Loads every category; a missing subdirectory is empty. Throws <see cref="IOException"/> only when a subdirectory cannot be listed.</summary>
    public static UserPresetSet Load(VendorPresets vendor, string directory)
    {
        ArgumentNullException.ThrowIfNull(vendor);
        ArgumentNullException.ThrowIfNull(directory);
        var rejected = new List<UserPresetRejection>();
        var lists = new List<UserPreset>[3];
        for (int k = 0; k < Kinds.Length; k++)
        {
            lists[k] = LoadKind(vendor, directory, Kinds[k], rejected);
        }

        return new UserPresetSet(lists[0], lists[1], lists[2], rejected);
    }

    /// <summary>The preset name of <paramref name="file"/> when it passes the checks of <see cref="Load(VendorPresets, string)"/> that
    /// need no vendor; null otherwise.</summary>
    public static string? NameIfLoadable(PresetCategory category, string file)
    {
        var kind = Kind(category);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (ConfigJsonFormat.Read(bytes, JsonDocumentKind.Preset, ParseMode.Import, "user-preset:" + file).Document is not { } doc
            || (Meta(doc, "type") is { } type && type != kind.Type) || !IsVersion(Meta(doc, "version")))
        {
            return null;
        }

        return Meta(doc, "name") is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(file);
    }

    private static (PresetCategory Category, string Dir, string Type, string SettingsId) Kind(PresetCategory category)
    {
        foreach (var k in Kinds)
        {
            if (k.Category == category)
            {
                return k;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(category));
    }

    private static List<UserPreset> LoadKind(VendorPresets vendor, string directory, (PresetCategory Category, string Dir, string Type, string SettingsId) kind, List<UserPresetRejection> rejected)
    {
        var loaded = new List<UserPreset>();
        string dir = Path.Combine(directory, kind.Dir);
        if (!Directory.Exists(dir))
        {
            return loaded;
        }

        string[] files = Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly);
        StableSort.Sort(files, StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in files)
        {
            if (Load(vendor, kind, file, out string? message) is { } preset && names.Add(preset.Preset.Name))
            {
                loaded.Add(preset);
            }
            else
            {
                rejected.Add(new UserPresetRejection(file, message ?? NotLoaded));
            }
        }

        UserPreset[] sorted = [.. loaded];
        StableSort.Sort(sorted, Comparer<UserPreset>.Create((a, b) => Utf8Order.Instance.Compare(a.Preset.Name, b.Preset.Name)));
        return [.. sorted];
    }

    private static UserPreset? Load(VendorPresets vendor, (PresetCategory Category, string Dir, string Type, string SettingsId) kind, string file, out string? message)
    {
        message = null;
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            message = "User preset file cannot be read: " + file;
            return null;
        }

        ConfigReadResult r = ConfigJsonFormat.Read(bytes, JsonDocumentKind.Preset, ParseMode.Import, "user-preset:" + file);
        if (r.Document is not { } read)
        {
            message = "parse config " + file + " failed";
            return null;
        }

        // 原版读用户预设时不认的枚举值换成该项缺省（替换规则 EnableSilent），再与父预设合并。
        ConfigDocument doc = LixDefaults.ReplaceUnknownEnums(read, "user-preset:" + file, new ImportReport());

        // 原版：type 与集合不符、与系统预设同名、版本读不出时跳过（无消息）；父预设找不到时报 "can not find parent"。
        if (Meta(doc, "type") is { } type && type != kind.Type)
        {
            return null;
        }

        // 原版先按文件名（去 .json）查系统预设同名，再按 json name 查。
        string stem = Path.GetFileNameWithoutExtension(file);
        if (vendor.Tree.Find(kind.Category, stem) is { } stemClash && stemClash.Name == stem)
        {
            return null;
        }

        string name = Meta(doc, "name") is { Length: > 0 } n ? n : stem;
        if (vendor.Tree.Find(kind.Category, name) is { } clash && clash.Name == name)
        {
            return null;
        }

        if (!IsVersion(Meta(doc, "version")))
        {
            return null;
        }

        string inherits = Meta(doc, "inherits") ?? string.Empty;
        ResolvedPreset? parent = null;
        if (inherits.Length != 0)
        {
            parent = vendor.Tree.Find(kind.Category, inherits);
            if (parent is null)
            {
                message = "can not find parent " + inherits + " for config " + file + "!";
                return null;
            }
        }

        // 头值布局（共享列 id 0）比父预设宽的工艺预设：父预设先按它的布局重排，列按 (变体, id) 对上；合并后照原版 normalise
        // 〔Lix PerHeadProcess::normalise〕。父预设取补上缺省值的整份配置（原版的父配置总有列布局键与各值键）。
        Dictionary<string, ConfigValue>? parentConfig = parent is null ? null : ToDictionary(parent.Document);
        Dictionary<string, ConfigValue>? parentLayout = null;
        if (kind.Category == PresetCategory.Process && parent is not null)
        {
            Dictionary<string, ConfigValue> child = ToDictionary(doc);
            if (PerHeadNormalise.Wide(child))
            {
                Dictionary<string, ConfigValue> full = PresetCombiner.Loaded(parent, PresetCombiner.Print, new ConfigDiagnostics());
                if (PerHeadNormalise.ReferenceInLayoutOf(child, full) is { } relaid && !ReferenceEquals(relaid, full))
                {
                    parentConfig = full;
                    parentLayout = relaid;
                }
            }
        }

        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        var chain = new List<string>();
        if (parent is not null)
        {
            foreach (KeyValuePair<string, ConfigValue> kv in (IEnumerable<KeyValuePair<string, ConfigValue>>?)parentLayout ?? parent.Document.Entries)
            {
                b.Set(kv.Key, kv.Value);
            }

            chain.AddRange(parent.Chain);
        }

        IReadOnlyList<string> typeKeys = LixDefaults.KeysOfPresetType(TypeOf(kind.Category));
        var allowed = new HashSet<string>(typeKeys, StringComparer.Ordinal);
        if (parent is null)
        {
            // 无父预设（自定义根预设）叠在本类默认值上〔原版 resolve_user_preset：default_preset.config.apply〕；默认值的长度补齐未做。
            foreach (string key in typeKeys)
            {
                if (LixDefaults.DefaultValue(key) is { } d)
                {
                    b.Set(key, d);
                }
            }
        }

        foreach (KeyValuePair<string, ConfigValue> kv in doc.Entries)
        {
            if (allowed.Contains(kv.Key) || (parent is not null && parent.Document.Contains(kv.Key)))
            {
                ConfigValue? pv = null;
                bool inParent = parentLayout?.TryGetValue(kv.Key, out pv) ?? (parent is not null && parent.Document.TryGet(kv.Key, out pv));
                b.Set(kv.Key, parent is not null && (inParent ? pv : LixDefaults.DefaultValue(kv.Key)) is { } pd ? FillNil(kv.Key, kv.Value, pd) : kv.Value);
            }
        }

        foreach (KeyValuePair<string, ConfigValue> kv in doc.MetaEntries)
        {
            b.SetMeta(kv.Key, kv.Value);
        }

        if (parent is not null && parent.Name != inherits)
        {
            // 父预设经 renamed_from 旧名找到时 inherits 改写为现名〔原版 Preset::normalize_inherits〕。
            inherits = parent.Name;
            b.SetMeta("inherits", ConfigValue.Scalar(inherits));
        }

        // 无父耗材预设、compatible_printers 为空：取文件名 '@' 之后作兼容打印机〔原版 resolve_user_preset〕。
        if (kind.Category == PresetCategory.Filament && parent is null)
        {
            int at = stem.IndexOf('@', StringComparison.Ordinal);
            ConfigValue? cp = b.Build().TryGet(PresetCompatibility.CompatiblePrinters, out ConfigValue? v) ? v : null;
            if (at >= 0 && at + 1 < stem.Length && (cp is null || cp.Elements.Count == 0))
            {
                b.Set(PresetCompatibility.CompatiblePrinters, ConfigValue.Vector([stem[(at + 1)..]]));
            }
        }

        chain.Add(name);
        ConfigDocument effective = b.Build();
        if (parent is null)
        {
            // 自定义根预设：原版为本类默认预设叠文件，再 extend_default_config_length 按文件自己的变体列数补齐 / 截断、全 nil 换缺省，然后 Preset::normalize，
            // 与系统预设的加载相同（PresetCombiner.Loaded）。
            Dictionary<string, ConfigValue> rooted = PresetCombiner.Loaded(
                new ResolvedPreset(kind.Category, name, instantiable: true, effective, chain, []), TypeOf(kind.Category), new ConfigDiagnostics());
            ConfigDocument.Builder rb = ConfigDocument.CreateBuilder();
            foreach (KeyValuePair<string, ConfigValue> kv in rooted)
            {
                rb.Set(kv.Key, kv.Value);
            }

            foreach (KeyValuePair<string, ConfigValue> kv in effective.MetaEntries)
            {
                rb.SetMeta(kv.Key, kv.Value);
            }

            effective = rb.Build();
        }

        if (parentLayout is not null)
        {
            Dictionary<string, ConfigValue> merged = ToDictionary(effective);
            PerHeadNormalise.Apply(merged, parentConfig);
            ConfigDocument.Builder nb = ConfigDocument.CreateBuilder();
            foreach (KeyValuePair<string, ConfigValue> kv in merged)
            {
                nb.Set(kv.Key, kv.Value);
            }

            foreach (KeyValuePair<string, ConfigValue> kv in effective.MetaEntries)
            {
                nb.SetMeta(kv.Key, kv.Value);
            }

            effective = nb.Build();
        }

        var preset = new ResolvedPreset(kind.Category, name, instantiable: true, effective, chain, parent?.UnsupportedReasons ?? [])
        {
            UserOrigin = new UserPresetOrigin(parent is null ? string.Empty : inherits, parent),
        };
        bool columns = false;
        foreach (string key in FlowKeys)
        {
            columns |= doc.Contains(key);
        }

        // 写出的向量与父预设宽度不同：原版按列对位后补齐其余列，按位置合并会丢列。宽度相同且未写列布局时两者结果相同。
        foreach (KeyValuePair<string, ConfigValue> kv in doc.Entries)
        {
            ConfigValue? own = null;
            ConfigValue? pw = (parentLayout?.TryGetValue(kv.Key, out own) ?? (parent is not null && parent.Document.TryGet(kv.Key, out own))) ? own : LixDefaults.DefaultValue(kv.Key);
            // 头值布局：只有按变体列的键按列对位，其余键（尺寸戳等）整个取文件的值〔update_diff_values_to_child_config〕。
            bool byColumn = parentLayout is null || (LixDefaults.TryGet(kv.Key, out LixDefaults.Entry? ve) && ve.Load.Variant == "print");
            if (parent is not null && kv.Value.Shape == ValueShape.Vector && byColumn
                && pw is { Shape: ValueShape.Vector } && pw.Elements.Count != kv.Value.Elements.Count)
            {
                columns = true;
            }

            // 工艺预设按列不同的线宽：原版 PerHeadProcess::normalise 把与流量无关的九个线宽统一到 Standard 列，未做，转原版。
            // 列布局与宽度都同父预设时，其他键按位置合并（nil 取父值）与原版相同。
            if (parentLayout is null && kind.Category == PresetCategory.Process && kv.Value.Shape == ValueShape.Vector && !ColumnKeys.Contains(kv.Key)
                && PerHeadProcess.FlowIndependentKeys.Contains(kv.Key) && !AllSame(effective.TryGet(kv.Key, out ConfigValue? merged) ? merged : kv.Value))
            {
                columns = true;
            }
        }

        // 不是本类型规整写法的数值（整数项写小数、带尾随文字、读不出）与布尔（enabled、on 等）：原版按类型截取或按 EnableSilent
        // 换成缺省，这里不换算，转原版。
        foreach (KeyValuePair<string, ConfigValue> kv in doc.Entries)
        {
            if (LixDefaults.TryGet(kv.Key, out LixDefaults.Entry? ce)
                && (!CleanNumbers(ce.Type, ConfigLineFormat.ToLineText(kv.Key, kv.Value)) || !FlushVolumes.NativeTypeAccepts(ce.Type, ConfigLineFormat.ToLineText(kv.Key, kv.Value))))
            {
                columns = true;
            }
        }

        if (parent is not null)
        {
            // 父预设多列而文件未写列布局：原版把文件的向量按单列对位到第一列，其余列留父值。
            string variantKey = kind.Category switch
            {
                PresetCategory.Process => "print_extruder_variant",
                PresetCategory.Filament => "filament_extruder_variant",
                _ => "printer_extruder_variant",
            };
            if (!doc.Contains(variantKey) && parent.Document.TryGet(variantKey, out ConfigValue? pl) && pl.Elements.Count > 1)
            {
                foreach (KeyValuePair<string, ConfigValue> kv in doc.Entries)
                {
                    columns |= kv.Value.Shape == ValueShape.Vector;
                }
            }

            foreach (string key in ColumnKeys)
            {
                ConfigValue? pv = null;
                if (doc.TryGet(key, out ConfigValue? own)
                    && ConfigLineFormat.ToLineText(key, own) != ((parentLayout?.TryGetValue(key, out pv) ?? parent.Document.TryGet(key, out pv)) ? ConfigLineFormat.ToLineText(key, pv!)
                        : LixDefaults.DefaultValue(key) is { } d ? ConfigLineFormat.ToLineText(key, d) : string.Empty))
                {
                    columns = true;
                }
            }
        }

        return new UserPreset(preset, inherits, Path.GetFullPath(file), Differences(effective, parentLayout ?? parentConfig, kind.SettingsId), columns);
    }

    private static string TypeOf(PresetCategory category) => category switch
    {
        PresetCategory.Process => PresetCombiner.Print,
        PresetCategory.Filament => PresetCombiner.Filament,
        _ => PresetCombiner.Printer,
    };

    private static Dictionary<string, ConfigValue> ToDictionary(ConfigDocument document)
    {
        var d = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            d[kv.Key] = kv.Value;
        }

        return d;
    }

    /// <summary>A nullable option's <c>nil</c> slots keep the parent's value (slot i from the parent's slot i, or its last): 〔原版
    /// <c>apply_override</c>〕; matching by variant column is not done.</summary>
    private static ConfigValue FillNil(string key, ConfigValue child, ConfigValue parent)
    {
        if (!LixDefaults.TryGet(key, out LixDefaults.Entry? entry) || !entry.Nullable || child.Shape != ValueShape.Vector || parent.Shape != ValueShape.Vector || parent.Elements.Count == 0 || !HasNil(child))
        {
            return child;
        }

        var items = new string[child.Elements.Count];
        for (int i = 0; i < items.Length; i++)
        {
            items[i] = child.Elements[i] == "nil" ? parent.Elements[Math.Min(i, parent.Elements.Count - 1)] : child.Elements[i];
        }

        return ConfigValue.Vector(items);
    }

    /// <summary>Numeric options: same count and each element the same number exactly (<c>0.20</c> = <c>0.2</c>), as the original
    /// compares typed options. Other types compare as unequal.</summary>
    private static bool SameNumbers(string key, string a, string b)
    {
        if (!LixDefaults.TryGet(key, out LixDefaults.Entry? entry)
            || entry.Type is not ("coFloat" or "coInt" or "coPercent" or "coFloatOrPercent" or "coFloats" or "coInts" or "coPercents" or "coFloatsOrPercents"))
        {
            return false;
        }

        string[] x = a.Split(',');
        string[] y = b.Split(',');
        if (x.Length != y.Length)
        {
            return false;
        }

        for (int i = 0; i < x.Length; i++)
        {
            string p = x[i].Trim();
            string q = y[i].Trim();
            if (p == q)
            {
                continue;
            }

            bool pp = p.EndsWith('%'), qp = q.EndsWith('%');
            if (pp != qp
                || !double.TryParse(pp ? p[..^1] : p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double u)
                || !double.TryParse(qp ? q[..^1] : q, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
                || u != v)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Plain form of numeric and bool types: bools <c>0</c>/<c>1</c>; numbers (nil and empty aside) whole for integer types, a full number (optional <c>%</c> for percent types) otherwise.</summary>
    private static bool CleanNumbers(string type, string text)
    {
        if (type is "coBool" or "coBools")
        {
            foreach (string raw in text.Split(','))
            {
                if (raw.Trim() is not ("0" or "1" or "nil"))
                {
                    return false;
                }
            }

            return true;
        }

        bool integer = type is "coInt" or "coInts";
        bool percent = type is "coPercent" or "coPercents" or "coFloatOrPercent" or "coFloatsOrPercents";
        if (!integer && !percent && type is not ("coFloat" or "coFloats"))
        {
            return true;
        }

        foreach (string raw in text.Split(','))
        {
            string e = raw.Trim();
            if (e.Length == 0 || e == "nil")
            {
                continue;
            }

            if (percent && e.EndsWith('%'))
            {
                e = e[..^1];
            }

            bool ok = integer
                ? int.TryParse(e, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _)
                : double.TryParse(e, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool AllSame(ConfigValue v)
    {
        for (int i = 1; i < v.Elements.Count; i++)
        {
            if (v.Elements[i] != v.Elements[0])
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasNil(ConfigValue v)
    {
        foreach (string e in v.Elements)
        {
            if (e == "nil")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Keys whose serialized value differs from the parent's (all keys without a parent), without <c>inherits</c> and the settings id; key order.</summary>
    // parent：父预设的配置（头值布局的预设为按其布局重排后的），无父预设时 null。
    private static List<KeyValuePair<string, string>> Differences(ConfigDocument effective, Dictionary<string, ConfigValue>? parent, string settingsId)
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (KeyValuePair<string, ConfigValue> kv in effective.Entries)
        {
            if (kv.Key == "inherits" || kv.Key == settingsId)
            {
                continue;
            }

            string text = ConfigLineFormat.ToLineText(kv.Key, kv.Value);
            // 父预设链未写的键取原版默认值比较（同 VendorPresets.Text）。
            ConfigValue? p = parent is null ? null : parent.TryGetValue(kv.Key, out ConfigValue? own) ? own : LixDefaults.DefaultValue(kv.Key);
            if (p is null || (ConfigLineFormat.ToLineText(kv.Key, p) is var pt && pt != text && !SameNumbers(kv.Key, pt, text)))
            {
                result.Add(new KeyValuePair<string, string>(kv.Key, text));
            }
        }

        return result;
    }

    private static string? Meta(ConfigDocument d, string field) =>
        d.GetMeta(field) is { } v ? (v.Shape == ValueShape.Vector ? (v.Elements.Count > 0 ? v.Elements[0] : string.Empty) : v.Text) : null;

    /// <summary>The original's version check (semver with the BBS 4-part form): 2 to 4 numeric parts, then an optional pre-release / build suffix.</summary>
    private static bool IsVersion(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        int end = text.IndexOfAny(['-', '+']);
        string[] parts = (end < 0 ? text : text[..end]).Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        foreach (string p in parts)
        {
            if (p.Length == 0 || p.AsSpan().ContainsAnyExceptInRange('0', '9'))
            {
                return false;
            }
        }

        // 后缀：'-' 预发布与 '+' 构建，各为 '.' 分隔的非空标识符，字符限 [0-9A-Za-z-]（semver 语法）。
        if (end >= 0)
        {
            string suffix = text[(end + 1)..];
            int plus = text[end] == '-' ? suffix.IndexOf('+', StringComparison.Ordinal) : -1;
            foreach (string part in plus < 0 ? [suffix] : new[] { suffix[..plus], suffix[(plus + 1)..] })
            {
                foreach (string id in part.Split('.'))
                {
                    if (id.Length == 0)
                    {
                        return false;
                    }

                    foreach (char c in id)
                    {
                        if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                        {
                            return false;
                        }
                    }
                }
            }
        }

        return true;
    }
}
