using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SlicerNet.Core.Config;

/// <summary>Which top-level JSON fields are meta fields rather than configuration keys.</summary>
public enum JsonDocumentKind
{
    /// <summary>Worker configuration JSON: no meta fields.</summary>
    Configuration,

    /// <summary>Preset file (meta fields, plus `include` / `includes`).</summary>
    Preset,

    /// <summary>3MF `project_settings.config` (`from`, `name`, `version`).</summary>
    Project,
}

/// <summary>
/// JSON carrier. Reads with <see cref="Utf8JsonReader"/>
/// (no DOM): BOM skipped, depth 64, no comments or trailing commas, duplicate keys detected here.
/// </summary>
public static class ConfigJsonFormat
{
    public static ConfigReadResult Read(ReadOnlySpan<byte> utf8, JsonDocumentKind kind, ParseMode mode, string scope)
    {
        var diagnostics = new ConfigDiagnostics();
        string jsonErrorCode = kind == JsonDocumentKind.Configuration ? ConfigCodes.Parse : ConfigCodes.PresetJson;
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8 = utf8[3..];
        }

        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var setBy = new Dictionary<string, string>(StringComparer.Ordinal); // 键 → 写入它的原名（旧键改写后同键按原名字节序，后者胜）
        bool infillFirst = false;
        bool treeHybrid = false;
        void Put(string key, string original, ConfigValue v)
        {
            if (setBy.TryGetValue(key, out string? earlier) && string.CompareOrdinal(earlier, original) > 0)
            {
                return;
            }

            setBy[key] = original;
            b.Set(key, v);
        }

        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 64,
        });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                diagnostics.AddMessage(jsonErrorCode + ".top_level", "S-CFG-001 3.2.1", string.Empty, scope, -1, null);
                return new ConfigReadResult(null, diagnostics);
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string name = reader.GetString()!;
                if (!seen.Add(name))
                {
                    diagnostics.AddMessage(jsonErrorCode + ".duplicate_key", "S-CFG-001 3.3.5(a)", name, scope, -1, null);
                    return new ConfigReadResult(null, diagnostics);
                }

                if (!reader.Read())
                {
                    break;
                }

                bool isMeta = kind switch
                {
                    JsonDocumentKind.Preset => ConfigTables.IsPresetMetaField(name) || ConfigTables.IsUnverifiedMetaField(name),
                    JsonDocumentKind.Project => ConfigTables.IsProjectMetaField(name),
                    _ => false,
                };

                // 读入改名的旧键按新键读入、按新键的类型解析；按值改写的旧键先按旧键读出原文，再按改写后的新值读入；
                // 原版丢弃的不写（本层缺键）。原版按键的字节序读 JSON、后读到的胜，所以旧键与新键同在时按两者原名的字节序定胜负，
                // 不论在文件中的位置（例：wall_filament 排在 outer_wall_filament_id 之后，旧键胜）。
                if (!isMeta && ConfigTables.RenamedKey(name) is { } renamed)
                {
                    Put(renamed, name, ReadValue(ref reader, utf8, renamed, false, scope, mode, diagnostics));
                    continue;
                }

                if (!isMeta && ConfigTables.LegacyValueRewrites.Contains(name) && reader.TokenType == JsonTokenType.StartArray)
                {
                    // 数组值照原版只按空值定新键（改名或丢弃），值不改写、不补 is_infill_first，数组按新键原样读入
                    // 〔Lix Config.cpp：以空串调 handle_legacy〕。
                    string arrayKey = ConfigTables.RewriteLegacy(name, string.Empty)!.Value.Key;
                    ConfigValue arrayValue = ReadValue(ref reader, utf8, arrayKey.Length > 0 ? arrayKey : name, false, scope, mode, diagnostics);
                    if (arrayKey.Length > 0)
                    {
                        // 原版折叠数组后按新键再走一次 handle_legacy（set_deserialize）：只有键名不变的值改写（图案键）在此生效。
                        string folded = ConfigValueFactory.ToLineText(arrayKey, arrayValue);
                        if (ConfigTables.RewriteLegacy(arrayKey, folded) is { } again && again.Key == arrayKey && again.Text != folded)
                        {
                            arrayValue = ConfigValueFactory.FromLine(arrayKey, again.Text, scope, diagnostics, mode);
                        }

                        Put(arrayKey, name, arrayValue);
                    }

                    continue;
                }

                if (!isMeta && ConfigTables.LegacyValueRewrites.Contains(name))
                {
                    string oldText = ConfigValueFactory.ToLineText(name, ReadValue(ref reader, utf8, name, false, scope, mode, diagnostics));
                    infillFirst |= ConfigTables.LegacyInfillFirst(name, oldText);
                    treeHybrid |= ConfigTables.LegacyTreeHybrid(name, oldText);
                    if (ConfigTables.RewriteLegacy(name, oldText) is { Key.Length: > 0 } rw)
                    {
                        Put(rw.Key, name, ConfigValueFactory.FromLine(rw.Key, rw.Text, scope, diagnostics, mode));
                    }

                    continue;
                }

                ConfigValue value = ReadValue(ref reader, utf8, name, isMeta, scope, mode, diagnostics);
                if (isMeta)
                {
                    b.SetMeta(name, value);
                }
                else if (!KeyRegistry.IsValidKeyName(name))
                {
                    if (mode == ParseMode.Strict)
                    {
                        diagnostics.AddMessage("E-CFG-UNKNOWN-OPTION.option", "S-CFG-001 3.8.2", name, scope, -1, null, ("option", name));
                    }
                    else
                    {
                        diagnostics.AddMessage("W-CFG-UNPARSED.key_syntax", "S-CFG-001 3.1.1", name, scope, -1, ConfigValueFactory.ToLineText(name, value));
                        b.Set(name, value);
                    }
                }
                else
                {
                    Put(name, name, value);
                }
            }

            if (infillFirst)
            {
                b.Set("is_infill_first", ConfigValue.Scalar("1")); // 整份读完后补写，胜过文件中的 is_infill_first〔Lix Config.cpp〕
            }

            if (treeHybrid)
            {
                b.Set("support_style", ConfigValue.Scalar("tree_hybrid")); // 同上，胜过文件中的 support_style〔Lix Config.cpp〕
            }

            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            {
                diagnostics.AddMessage(jsonErrorCode + ".trailing", "S-CFG-001 3.2.1", string.Empty, scope, -1, null);
                return new ConfigReadResult(null, diagnostics);
            }
        }
        catch (JsonException ex)
        {
            diagnostics.AddMessage(jsonErrorCode + ".invalid_json", "S-CFG-001 3.4.3", string.Empty, scope, -1, null, ("line", Num(ex.LineNumber ?? 0)), ("byte", Num(ex.BytePositionInLine ?? 0)));
            return new ConfigReadResult(null, diagnostics);
        }
        catch (InvalidOperationException)
        {
            diagnostics.AddMessage(jsonErrorCode + ".invalid_string", "S-CFG-001 3.4.3", string.Empty, scope, -1, null);
            return new ConfigReadResult(null, diagnostics);
        }

        ConfigDocument doc = b.Build();
        if (kind == JsonDocumentKind.Project && doc.GetMeta(ConfigTables.ProjectSchemaVersion) is { } schema)
        {
            // A meta field, kept apart from the configuration (no layer, no CONFIG_BLOCK; written back with the other meta fields so
            // the project file round-trips).
            // One information record with its value, whatever it is: the reference only warns in the GUI about a newer version and slices on.
            diagnostics.AddMessage("I-CFG-PROJECT-SCHEMA.version", "slicerpro-77 (project_schema_version)", ConfigTables.ProjectSchemaVersion, scope, -1, ConfigTables.ProjectSchemaVersionText(schema));
        }

        ConfigValidation.Validate(doc, mode, scope, diagnostics);
        return new ConfigReadResult(mode == ParseMode.Strict && diagnostics.HasErrors ? null : doc, diagnostics);
    }

    private static ConfigValue ReadValue(ref Utf8JsonReader reader, ReadOnlySpan<byte> utf8, string key, bool isMeta, string scope, ParseMode mode, ConfigDiagnostics diagnostics)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                {
                    string s = reader.GetString()!;
                    return isMeta ? ConfigValue.Scalar(s) : FromJsonString(key, s, scope, mode, diagnostics);
                }

            case JsonTokenType.StartArray:
                {
                    int start = checked((int)reader.TokenStartIndex);
                    var items = new List<string>();
                    bool allStrings = true;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            items.Add(reader.GetString()!);
                        }
                        else
                        {
                            allStrings = false;
                            reader.Skip();
                        }
                    }

                    if (allStrings)
                    {
                        return isMeta ? ConfigValue.Vector(items) : FromJsonArray(key, items.ToArray(), scope, mode, diagnostics);
                    }

                    int end = checked((int)reader.BytesConsumed);
                    return FromJsonToken(key, Encoding.UTF8.GetString(utf8[start..end]), isMeta, scope, mode, diagnostics);
                }

            case JsonTokenType.StartObject:
                {
                    int start = checked((int)reader.TokenStartIndex);
                    reader.Skip();
                    int end = checked((int)reader.BytesConsumed);
                    return FromJsonToken(key, Encoding.UTF8.GetString(utf8[start..end]), isMeta, scope, mode, diagnostics);
                }

            default:
                return FromJsonToken(key, Encoding.UTF8.GetString(reader.ValueSpan), isMeta, scope, mode, diagnostics);
        }
    }

    private static ConfigValue FromJsonString(string key, string s, string scope, ParseMode mode, ConfigDiagnostics diagnostics)
    {
        KeyDefinition? def = KeyRegistry.Find(key);
        if (def is { IsVector: false, IsStringTyped: true })
        {
            // 字符串标量照原版还原：三种 JSON 载体原版都经 set_deserialize 读入字符串值
            // 〔Lix Config.cpp load_from_json（预设、3MF 配置段）；Worker set_config_json 经 set_deserialize_strict；
            // ConfigOptionString::deserialize = unescape_string_cstyle〕。末尾孤立的反斜杠原版判读入失败。
            if (ConfigTextCodec.TryUnescapeCStyle(s, out string decoded))
            {
                // 原 JSON 字符串留作写回原文：同载体写回时还原转义形式，再读入结果不变。
                return ConfigValue.Create(ValueShape.Scalar, decoded, [], JsonForm.Text, null, s, '\0', false);
            }

            ConfigValue raw = ConfigValue.Create(ValueShape.Raw, s, [], JsonForm.Text, null, null, '\0', false);
            ConfigValueFactory.Report(diagnostics, mode, key, scope, "S-CFG-001 3.2.1", "E-CFG-PARSE.unpaired_backslash", "W-CFG-UNPARSED.unpaired_backslash", s);
            return raw;
        }

        if (def is null || !def.IsVector)
        {
            return ConfigValue.Create(ValueShape.Scalar, s, [], JsonForm.Text, null, null, '\0', false);
        }

        // A vector key written as a JSON string is read as a single-line vector.
        return ConfigValueFactory.VectorFromText(def, s, JsonForm.Text, s, scope, diagnostics, mode);
    }

    private static ConfigValue FromJsonArray(string key, string[] items, string scope, ParseMode mode, ConfigDiagnostics diagnostics)
    {
        KeyDefinition? def = KeyRegistry.Find(key);
        if (def is null || def.IsVector)
        {
            return ConfigValue.Create(ValueShape.Vector, string.Empty, items, JsonForm.Array, null, null, '\0', false);
        }

        // A string scalar written as [] is the empty string; the array form is kept for write-back.
        // Other scalar types fall through to the next case.
        if (items.Length == 0 && def.IsStringTyped)
        {
            return ConfigValue.Create(ValueShape.Scalar, string.Empty, [], JsonForm.Array, items, null, '\0', false);
        }

        // A scalar key written as an array folds when there is one element or all typed values are equal.
        if (items.Length > 0 && AllTypedEqual(def, items))
        {
            // 原版折叠成首元素后同样经 set_deserialize 读入〔Lix Config.cpp〕，字符串标量照上文还原。
            string folded = items[0];
            if (def.IsStringTyped && !ConfigTextCodec.TryUnescapeCStyle(folded, out folded))
            {
                ConfigValue raw = ConfigValue.Create(ValueShape.Raw, items[0], [], JsonForm.Array, items, null, '\0', false);
                ConfigValueFactory.Report(diagnostics, mode, key, scope, "S-CFG-001 3.2.1", "E-CFG-PARSE.unpaired_backslash", "W-CFG-UNPARSED.unpaired_backslash", items[0]);
                return raw;
            }

            return ConfigValue.Create(ValueShape.Scalar, folded, [], JsonForm.Array, items, null, '\0', false);
        }

        // 元素不同时照原版取首元素〔Lix Config.cpp：数组以 "," 连接后 set_deserialize；Config.hpp：浮点 / 整数 / 百分比经 istringstream 只读到首个数；
        // 流量标量七键 SnapmakerFlowCompat.cpp 明确取首元素〕。百分比或浮点写法的键（FloatOrPercent）：数取首元素，任一元素带 % 即为百分比。
        // 布尔、枚举、字符串、点的连接结果未核对，仍按下文判不可读。
        if (items.Length > 1 && FirstElementOnDiffer(def, items) is string first)
        {
            return ConfigValue.Create(ValueShape.Scalar, first, [], JsonForm.Array, items, null, '\0', false);
        }

        ConfigValue kept = ConfigValue.Create(ValueShape.Vector, string.Empty, items, JsonForm.Array, null, null, '\0', true);
        ConfigValueFactory.Report(diagnostics, mode, key, scope, "S-CFG-001 3.2.5(b)", "E-CFG-PARSE.scalar_array_differs", "W-CFG-UNPARSED.scalar_array_differs", ConfigValueFactory.ToLineText(key, kept));
        return kept;
    }

    private static ConfigValue FromJsonToken(string key, string raw, bool isMeta, string scope, ParseMode mode, ConfigDiagnostics diagnostics)
    {
        if (!isMeta && KeyRegistry.IsKnown(key))
        {
            ConfigValueFactory.Report(diagnostics, mode, key, scope, "S-CFG-001 3.3.5(b)", "E-CFG-PARSE.not_json_string", "W-CFG-UNPARSED.not_json_string", raw);
        }

        return ConfigValue.Create(ValueShape.Raw, raw, [], JsonForm.Token, null, null, '\0', false);
    }

    /// <summary>流量标量七键〔Lix SnapmakerFlowCompat.cpp <c>is_snapmaker_flow_scalar_key</c>〕。</summary>
    private static readonly HashSet<string> FlowScalarKeys = new(StringComparer.Ordinal)
    {
        "ironing_speed", "slow_down_layers", "accel_to_decel_enable", "accel_to_decel_factor",
        "max_volumetric_extrusion_rate_slope", "max_volumetric_extrusion_rate_slope_segment_length",
        "extrusion_rate_smoothing_external_perimeter_only",
    };

    /// <summary>
    /// 元素不全相同的标量数组照原版读出的值文本；不照原版读（类型未核对或首元素不可解析）时为 null。
    /// </summary>
    private static string? FirstElementOnDiffer(KeyDefinition def, string[] items)
    {
        string first = items[0];
        if (!ConfigTypes.TryParseElement(def, first, false, out _, out _))
        {
            return null;
        }

        if (FlowScalarKeys.Contains(def.Name))
        {
            return first;
        }

        switch (def.Type)
        {
            case ConfigValueType.FloatNumber:
            case ConfigValueType.IntNumber:
            case ConfigValueType.IntEnumCode:
            case ConfigValueType.Percent:
                return first;
            case ConfigValueType.FloatOrPercent:
                return !first.Contains('%', StringComparison.Ordinal) && Array.Exists(items, x => x.Contains('%', StringComparison.Ordinal)) ? first.TrimEnd() + "%" : first;
            default:
                return null;
        }
    }

    private static bool AllTypedEqual(KeyDefinition def, string[] items)
    {
        if (items.Length == 1)
        {
            return true;
        }

        bool firstOk = ConfigTypes.TryParseElement(def, items[0], false, out TypedElement first, out _);
        for (int i = 1; i < items.Length; i++)
        {
            if (firstOk && ConfigTypes.TryParseElement(def, items[i], false, out TypedElement t, out _))
            {
                if (t != first)
                {
                    return false;
                }
            }
            else if (!string.Equals(items[i], items[0], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Writes the document: keys and meta fields together in byte order, 4-space indent, one array
    /// element per line, `[]` for empty arrays, LF line ends; the original JSON form of each value is restored.
    /// </summary>
    public static byte[] Write(ConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var all = new SortedDictionary<string, ConfigValue>(StringComparer.Ordinal);
        var meta = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in document.MetaEntries)
        {
            all[kv.Key] = kv.Value;
            meta.Add(kv.Key);
        }

        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            all[kv.Key] = kv.Value;
            meta.Remove(kv.Key);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            IndentSize = 4,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.Default,
        }))
        {
            w.WriteStartObject();
            foreach (KeyValuePair<string, ConfigValue> kv in all)
            {
                w.WritePropertyName(kv.Key);
                WriteValue(w, kv.Key, kv.Value, isMeta: meta.Contains(kv.Key));
            }

            w.WriteEndObject();
        }

        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteValue(Utf8JsonWriter w, string key, ConfigValue v, bool isMeta)
    {
        switch (v.JsonForm)
        {
            case JsonForm.Token:
                w.WriteRawValue(v.Text, skipInputValidation: false);
                return;
            case JsonForm.Text when v.JsonStringOriginal is not null:
                w.WriteStringValue(v.JsonStringOriginal);
                return;
            case JsonForm.Array when v.JsonArrayOriginal is not null:
                WriteArray(w, v.JsonArrayOriginal);
                return;
        }

        switch (v.Shape)
        {
            case ValueShape.Vector:
                WriteArray(w, v.Elements);
                return;
            case ValueShape.Raw:
                // Raw single-line text (unrecognized key, unsplittable vector) is written as a JSON string.
                w.WriteStringValue(v.Text);
                return;
            default:
                if (v.JsonForm == JsonForm.None && KeyRegistry.Find(key) is { IsVector: true })
                {
                    WriteArray(w, [v.Text]);
                    return;
                }

                // 字符串标量没有原 JSON 文本（改过的值、逐行读入的值）时照原版 serialize 转义写出〔Lix Config.cpp escape_string_cstyle〕，
                // 与读入时的还原互逆；元字段照原文。
                w.WriteStringValue(!isMeta && KeyRegistry.Find(key) is { IsVector: false, IsStringTyped: true } ? ConfigTextCodec.EscapeCStyle(v.Text) : v.Text);
                return;
        }
    }

    private static void WriteArray(Utf8JsonWriter w, IReadOnlyList<string> items)
    {
        w.WriteStartArray();
        foreach (string s in items)
        {
            w.WriteStringValue(s);
        }

        w.WriteEndArray();
    }

    private static string Num(long n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
