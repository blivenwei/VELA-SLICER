using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SlicerNet.Core.Config;

/// <summary>
/// 选项定义导出（<c>option-schema</c>）：每个键一个对象，字段与原版相同。文字、模式、只读、枚举标签、逐头 / 对象 / 部件可编辑来自
/// assets/config/lix_schema.json（由 scripts/gen-lix-schema.py 生成，嵌入程序集）；类型、缺省值、可空、预设归属、变体集来自 <see cref="LixDefaults"/>；
/// 上下限来自 lix_limits.json。生成器读不出的字段输出 null，并在该项的 <c>unverified</c> 中列出。
/// </summary>
public static class OptionSchema
{
    private const string SchemaResource = "SlicerNet.Core.Config.lix_schema.json";
    private const string LimitsResource = "SlicerNet.Core.Config.lix_limits.json";

    private static readonly string[] TextFields = ["label", "full_label", "tooltip", "sidetext", "category"];

    private static readonly Dictionary<string, Def> Defs = Load();

    private sealed class Def
    {
        public required string Type { get; init; }
        public string? Default { get; init; }
        public Dictionary<string, string?> Texts { get; } = new(StringComparer.Ordinal);
        public string Mode { get; set; } = "simple";
        public bool Readonly { get; set; }

        /// <summary>原版 <c>ConfigOptionDef::nullable</c>（定义用 add_nullable）；数据表没有该字段时为 null。</summary>
        public bool? Nullable { get; set; }
        public List<(string Value, string Label)>? Enum { get; set; }
        public List<(string Value, string Label)>? EnumU1 { get; set; }
        public List<(string Value, string Label)>? EnumEx { get; set; }
        public bool HeadEditable { get; set; }
        public bool ObjectEditable { get; set; }
        public bool PartEditable { get; set; }
        public double? Min { get; set; }
        public double? Max { get; set; }
        public SortedSet<string> Unverified { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>该键是否有定义（不认的键整条请求失败，原版 "Unknown option: &lt;key&gt;"）。</summary>
    public static bool IsKnown(string key) => Defs.ContainsKey(key);

    /// <summary>
    /// 全量模式的键：输入配置（键 → 原版序列化文本）中有定义、非只读、不以 <c>u1tco_</c> 开头的键，按键名字节序；
    /// 输入配置为空时取 FullPrintConfig 的全部键（原版上下文的初值 full_print_config()）。
    /// </summary>
    public static List<string> AllKeys(IReadOnlyDictionary<string, string> input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var keys = new List<string>();
        IEnumerable<string> source = input.Count > 0 ? input.Keys : FullPrintConfigKeys();
        foreach (string key in source)
        {
            if (Defs.TryGetValue(key, out Def? d) && !d.Readonly && !key.StartsWith("u1tco_", StringComparison.Ordinal))
            {
                keys.Add(key);
            }
        }

        string[] sorted = [.. keys];
        Collections.StableSort.Sort(sorted.AsSpan(), Comparer<string>.Create(string.CompareOrdinal));
        return [.. sorted];
    }

    private static IEnumerable<string> FullPrintConfigKeys()
    {
        foreach (string key in LixDefaults.AllKeys())
        {
            if (LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.InFullPrintConfig)
            {
                yield return key;
            }
        }
    }

    /// <summary>按 <paramref name="keys"/> 的次序写出数组（重复的键重复写出）；键须都已知（<see cref="IsKnown"/>）。</summary>
    public static void Write(Utf8JsonWriter w, IReadOnlyList<string> keys, IReadOnlyDictionary<string, string> input)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(input);
        w.WriteStartArray();
        foreach (string key in keys)
        {
            WriteEntry(w, key, Defs[key], input);
        }

        w.WriteEndArray();
    }

    private static void WriteEntry(Utf8JsonWriter w, string key, Def d, IReadOnlyDictionary<string, string> input)
    {
        bool hasEntry = LixDefaults.TryGet(key, out LixDefaults.Entry e);
        bool vector = d.Type.EndsWith('s');
        w.WriteStartObject();
        w.WriteString("key", key);
        w.WriteString("type", BaseType(d.Type));
        // 缺省值表 unresolved 的键（extruder_printable_area 等）按读写规格补的定义取缺省与预设归属（〔Lix〕 PrintConfig.cpp 的定义）。
        Session.NativeOptionSpec? fallback = !hasEntry && Session.NativeOptionCodec.TryGetSpec(key, out Session.NativeOptionSpec sp) ? sp : null;
        string? defaultText = hasEntry ? e.Default : fallback?.Default ?? d.Default;
        if (defaultText is not null)
        {
            w.WriteString("default_value", defaultText);
        }
        else
        {
            w.WriteNull("default_value");
        }

        foreach (string f in TextFields[..4])
        {
            WriteText(w, f, d);
        }

        WriteBound(w, "min", d.Min);
        WriteBound(w, "max", d.Max);
        List<(string Value, string Label)>? plates = d.Enum;
        if (key == "curr_bed_type")
        {
            plates = BedPlates(d, input);
        }

        if (plates is null)
        {
            w.WriteNull("enum");
        }
        else
        {
            w.WriteStartArray("enum");
            foreach ((string value, string label) in plates)
            {
                w.WriteStartObject();
                w.WriteString("value", value);
                w.WriteString("label", label);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        w.WriteString("mode", d.Mode);
        WriteText(w, "category", d);
        // 原版输出定义的 nullable（add_nullable），不是缺省值的类：small_support_perimeter_speed 等用 add 定义、缺省为 Nullable 类，输出 false。
        w.WriteBoolean("nullable", d.Nullable ?? (hasEntry && e.Nullable));
        w.WriteBoolean("is_vector", vector);
        string? scope = null;
        string? preset = null;
        if (hasEntry)
        {
            if (vector)
            {
                scope = e.Load.Variant is "print" or "printer" or "printer2" ? "extruder" : Contains(e.PresetTypes, "filament") ? "filament" : null;
            }

            if (!e.ProjectOption)
            {
                preset = Contains(e.PresetTypes, "print") ? "print" : Contains(e.PresetTypes, "filament") ? "filament" : Contains(e.PresetTypes, "printer") ? "printer" : null;
            }
        }

        else if (fallback is not null)
        {
            preset = Contains(fallback.PresetTypes, "print") ? "print" : Contains(fallback.PresetTypes, "filament") ? "filament" : Contains(fallback.PresetTypes, "printer") ? "printer" : null;
        }

        WriteNullable(w, "vector_scope", scope);
        w.WriteBoolean("readonly", d.Readonly);
        WriteNullable(w, "preset", preset);
        w.WriteBoolean("headEditable", d.HeadEditable);
        w.WriteBoolean("objectEditable", d.ObjectEditable);
        w.WriteBoolean("partEditable", d.PartEditable);
        if (key == "curr_bed_type")
        {
            bool listed = false;
            if (input.TryGetValue("curr_bed_type", out string? plate) && plates is not null)
            {
                listed = plates.Exists(p => p.Value == plate);
            }

            w.WriteBoolean("current_supported", listed);
        }

        if (d.Unverified.Count > 0 || defaultText is null)
        {
            w.WriteStartArray("unverified");
            if (defaultText is null)
            {
                w.WriteStringValue("default_value");
            }

            foreach (string f in d.Unverified)
            {
                w.WriteStringValue(f);
            }

            w.WriteEndArray();
        }

        w.WriteEndObject();
    }

    /// <summary>
    /// 热床类型取输入配置所述打印机的板型表（原版 curr_bed_type 的 enum_values / enum_values_u1 / enum_values_ex）：型号同时含 Snapmaker 与 U1
    /// （不分大小写）时用 U1 表，开了 support_multi_bed_types 时用扩展表，否则通用表。
    /// </summary>
    private static List<(string Value, string Label)>? BedPlates(Def d, IReadOnlyDictionary<string, string> input)
    {
        string model = input.TryGetValue("printer_model", out string? m) ? m : string.Empty;
        bool u1 = model.Contains("snapmaker", StringComparison.OrdinalIgnoreCase) && model.Contains("u1", StringComparison.OrdinalIgnoreCase);
        if (!u1)
        {
            return d.Enum;
        }

        return input.TryGetValue("support_multi_bed_types", out string? multi) && multi == "1" ? d.EnumEx : d.EnumU1;
    }

    private static void WriteText(Utf8JsonWriter w, string field, Def d)
    {
        if (d.Texts.TryGetValue(field, out string? text) && text is not null)
        {
            w.WriteString(field, text);
        }
        else if (d.Unverified.Contains(field))
        {
            w.WriteNull(field);
        }
        else
        {
            w.WriteString(field, string.Empty);
        }
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, value);
        }
    }

    private static void WriteBound(Utf8JsonWriter w, string name, double? v)
    {
        if (v is { } x)
        {
            w.WriteNumber(name, x);
        }
        else
        {
            w.WriteNull(name);
        }
    }

    private static bool Contains(IReadOnlyList<string> list, string value)
    {
        foreach (string s in list)
        {
            if (s == value)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>原版选项类型去掉向量标志后的名字（coPointsGroups、coIntsGroups 另名，其余未知类型为 "none"）。</summary>
    private static string BaseType(string type) => type switch
    {
        "coPointsGroups" => "points_groups",
        "coIntsGroups" => "ints_groups",
        "coFloat" or "coFloats" => "float",
        "coInt" or "coInts" => "int",
        "coString" or "coStrings" => "string",
        "coPercent" or "coPercents" => "percent",
        "coFloatOrPercent" or "coFloatsOrPercents" => "float_or_percent",
        "coPoint" or "coPoints" => "point",
        "coPoint3" => "point3",
        "coBool" or "coBools" => "bool",
        "coEnum" or "coEnums" => "enum",
        _ => "none",
    };

    private static Dictionary<string, Def> Load()
    {
        var defs = new Dictionary<string, Def>(StringComparer.Ordinal);
        using (JsonDocument doc = Resource(SchemaResource))
        {
            foreach (JsonProperty p in doc.RootElement.GetProperty("keys").EnumerateObject())
            {
                JsonElement v = p.Value;
                var d = new Def { Type = v.GetProperty("type").GetString()!, Default = v.TryGetProperty("default", out JsonElement df) ? df.GetString() : null };
                foreach (string f in TextFields)
                {
                    if (v.TryGetProperty(f, out JsonElement t))
                    {
                        d.Texts[f] = t.GetString();
                    }
                }

                d.Mode = v.GetProperty("mode").GetString()!;
                d.Readonly = v.GetProperty("readonly").GetBoolean();
                d.Nullable = v.TryGetProperty("nullable", out JsonElement nb) ? nb.GetBoolean() : null;
                d.Enum = Pairs(v, "enum");
                d.EnumU1 = Pairs(v, "enum_u1");
                d.EnumEx = Pairs(v, "enum_ex");
                d.HeadEditable = v.GetProperty("head_editable").GetBoolean();
                d.ObjectEditable = v.GetProperty("object_editable").GetBoolean();
                d.PartEditable = v.GetProperty("part_editable").GetBoolean();
                defs[p.Name] = d;
            }

            // "<key>.<field>: <reason>"：生成器读不出的字段。
            foreach (JsonElement u in doc.RootElement.GetProperty("unresolved").EnumerateArray())
            {
                string line = u.GetString()!;
                int dot = line.IndexOf('.', StringComparison.Ordinal);
                int colon = line.IndexOf(':', StringComparison.Ordinal);
                if (dot <= 0 || colon <= dot || !defs.TryGetValue(line[..dot], out Def? d))
                {
                    continue;
                }

                string field = line[(dot + 1)..colon];
                d.Unverified.Add(field.StartsWith("enum_", StringComparison.Ordinal) ? "enum" : field);
            }
        }

        // 宿主补登的原版选项（Lix 没有，照另一原版定义补进）；下限随定义给出。
        foreach (HostOptions.Option o in HostOptions.All)
        {
            if (defs.ContainsKey(o.Entry.Key))
            {
                continue;
            }

            var d = new Def
            {
                Type = o.Entry.Type, Mode = o.Mode, Readonly = false, Nullable = o.Entry.Nullable, HeadEditable = o.HeadEditable,
                ObjectEditable = o.ObjectEditable, PartEditable = o.PartEditable, Min = o.Min,
            };
            d.Texts["label"] = o.Label;
            d.Texts["full_label"] = o.FullLabel;
            d.Texts["tooltip"] = o.Tooltip;
            d.Texts["sidetext"] = o.Sidetext;
            d.Texts["category"] = o.Category;
            defs[o.Entry.Key] = d;
        }

        using (JsonDocument doc = Resource(LimitsResource))
        {
            foreach (JsonProperty p in doc.RootElement.GetProperty("keys").EnumerateObject())
            {
                if (defs.TryGetValue(p.Name, out Def? d))
                {
                    d.Min = Bound(p.Value, "min");
                    d.Max = Bound(p.Value, "max");
                }
            }
        }

        return defs;
    }

    /// <summary>原版 min / max 是 float：取 float 后转 double；±FLT_MAX 及以外为无界（null）。</summary>
    private static double? Bound(JsonElement v, string name)
    {
        if (!v.TryGetProperty(name, out JsonElement x))
        {
            return null;
        }

        float f = (float)x.GetDouble();
        return f <= -float.MaxValue || f >= float.MaxValue ? null : f;
    }

    private static List<(string, string)>? Pairs(JsonElement v, string name)
    {
        if (!v.TryGetProperty(name, out JsonElement a))
        {
            return null;
        }

        var list = new List<(string, string)>();
        foreach (JsonElement pair in a.EnumerateArray())
        {
            list.Add((pair[0].GetString()!, pair[1].GetString()!));
        }

        return list;
    }

    private static JsonDocument Resource(string name)
    {
        using Stream s = typeof(OptionSchema).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("embedded resource missing: " + name);
        return JsonDocument.Parse(s);
    }
}
