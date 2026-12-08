using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace SlicerNet.Cli.Worker.Export24;

internal enum FilamentIdentityMode
{
    Original,
    Generic,
    Snapmaker,
}

internal sealed record Snapmaker24ExportOptions(bool AcceptAdjustments, FilamentIdentityMode FilamentIdentity);

internal sealed record Snapmaker24ExportAdjustment(string Setting, string Before, string After, string Scope);

internal sealed record Snapmaker24ExportReport(bool Exported, bool NeedsConfirmation, IReadOnlyList<Snapmaker24ExportAdjustment> Adjustments, IReadOnlyList<string> BlockingReasons)
{
    public void Write(Utf8JsonWriter w)
    {
        ArgumentNullException.ThrowIfNull(w);
        w.WriteStartObject();
        w.WriteBoolean("exported", Exported);
        w.WriteBoolean("needsConfirmation", NeedsConfirmation);
        w.WriteStartArray("adjustments");
        foreach (Snapmaker24ExportAdjustment a in Adjustments)
        {
            w.WriteStartObject();
            w.WriteString("setting", a.Setting);
            w.WriteString("before", a.Before);
            w.WriteString("after", a.After);
            w.WriteString("scope", a.Scope);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("blockingReasons");
        foreach (string r in BlockingReasons)
        {
            w.WriteStringValue(r);
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }
}

/// <summary>导出结局：错误码（<c>Success</c> 为成功）、报告（可为 null）与消息。</summary>
internal sealed record Snapmaker24ExportResult(string ErrorCode, Snapmaker24ExportReport? Report, string? Message);

/// <summary>读回结局：成功时为各盘的有效配置（按盘在文件中的次序）。</summary>
internal sealed record Snapmaker24Readback(string ErrorCode, string? Message, IReadOnlyList<JsonObject>? Plates)
{
    public bool IsSuccess => ErrorCode == "Success";
}

/// <summary>
/// 2.4 兼容导出：照应用 Worker <c>Snapmaker24ProjectExport</c> 翻译。
/// 只改写现行格式工程包中的预设 / 工程 JSON 与 model_settings 的作用域键，几何、涂色与其余条目逐字节照拷；不改会话、不改源包。
/// </summary>
internal static partial class Snapmaker24Export
{
    internal sealed record Capabilities(JsonArray Schema);

    private const string Success = "Success";
    private static readonly HashSet<string> LegacyOptions = ReadLegacyOptions();
    private static readonly HashSet<string> ConvertedLayoutKeys = new(StringComparer.Ordinal)
    {
        "filament_self_index", "filament_extruder_variant", "print_extruder_id", "print_extruder_variant", "print_extruder_override", "print_extruder_value_nozzle",
        "printer_extruder_id", "printer_extruder_variant", "extruder_variant_list", "default_nozzle_volume_type",
        "filament_map", "filament_nozzle_map", "filament_map_mode",
        "top_color_penetration_layers", "bottom_color_penetration_layers", "name", "version", "from",
    };

    private static readonly string[] FlowScalarKeys = ["ironing_speed", "slow_down_layers", "accel_to_decel_enable", "accel_to_decel_factor",
        "max_volumetric_extrusion_rate_slope", "max_volumetric_extrusion_rate_slope_segment_length", "extrusion_rate_smoothing_external_perimeter_only"];

    private static readonly HashSet<string> ComparisonRecords = new(StringComparer.Ordinal)
        { "different_settings_to_system", "inherits_group", "project_schema_version", "print_extruder_override", "print_extruder_value_nozzle" };

    private static readonly HashSet<string> StructuralMetadata = new(StringComparer.Ordinal)
    {
        "name", "module", "matrix", "modifier", "part_type", "merged_group_id", "source_file", "source_object_id", "source_volume_id",
        "source_offset_x", "source_offset_y", "source_offset_z", "source_in_inches", "source_in_meters", "object_id", "instance_id", "identify_id",
        "plater_id", "plater_name", "locked", "thumbnail_file", "thumbnail_no_light_file", "top_file", "pick_file", "gcode_file", "pattern_bbox_file",
        "printer_model_id", "nozzle_diameters", "plate_index",
    };

    private static readonly HashSet<string> PlateMapMetadata = new(StringComparer.Ordinal) { "filament_map_mode", "filament_maps" };

    private static XmlReaderSettings SafeXml => new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    internal static List<string> SchemaKeys(string source)
    {
        using ZipArchive zip = ZipFile.OpenRead(source);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (ZipArchiveEntry entry in zip.Entries.Where(x => x.FullName == "Metadata/project_settings.config" || x.FullName.StartsWith("Metadata/machine_settings_", StringComparison.Ordinal)
            || x.FullName.StartsWith("Metadata/process_settings_", StringComparison.Ordinal) || x.FullName.StartsWith("Metadata/filament_settings_", StringComparison.Ordinal)))
        {
            if (entry.Length > 16 * 1024 * 1024)
            {
                throw new InvalidDataException("Project configuration exceeds its budget.");
            }

            using Stream stream = entry.Open();
            using JsonDocument json = JsonDocument.Parse(stream);
            foreach (JsonProperty property in json.RootElement.EnumerateObject())
            {
                if (property.Name is not ("name" or "version" or "from") && keys.Add(property.Name))
                {
                    order.Add(property.Name);
                }
            }
        }

        if (zip.GetEntry("Metadata/model_settings.config") is { } scoped)
        {
            using Stream stream = scoped.Open();
            using var xml = XmlReader.Create(stream, SafeXml);
            while (xml.Read())
            {
                if (xml.NodeType == XmlNodeType.Element && xml.GetAttribute("key") is { } key && !StructuralMetadata.Contains(key) && !PlateMapMetadata.Contains(key) && keys.Add(key))
                {
                    order.Add(key);
                }
            }
        }

        return order;
    }

    internal static Snapmaker24ExportResult Export(string source, string target, bool overwrite, Snapmaker24ExportOptions options,
        Func<string, Snapmaker24Readback> read, Capabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(capabilities);
        var adjustments = new List<Snapmaker24ExportAdjustment>();
        var blockers = new List<string>();
        bool needsAuto = false;
        Snapmaker24ExportReport Report(bool published = false) => new(published, needsAuto && !options.AcceptAdjustments, adjustments.ToArray(), blockers.ToArray());
        string stage = Path.Combine(Path.GetDirectoryName(target)!, "." + Path.GetFileNameWithoutExtension(target) + ".export24-" + Guid.NewGuid().ToString("N") + ".3mf");
        try
        {
            using (ZipArchive archive = ZipFile.OpenRead(source))
            {
                if (archive.Entries.Count > 100000 || archive.Entries.Sum(x => x.Length) > 8L * 1024 * 1024 * 1024)
                {
                    throw new InvalidDataException("Project export archive exceeds its budget.");
                }

                var replacements = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                JsonObject? global = null;
                JsonObject? legacyGlobal = null;
                if (archive.GetEntry("Metadata/project_settings.config") is { } projectConfig)
                {
                    using Stream stream = projectConfig.Open();
                    global = JsonNode.Parse(stream)?.AsObject();
                }

                bool fuzzyPaint = false;
                foreach (ZipArchiveEntry entry in archive.Entries.Where(x => x.FullName.EndsWith(".model", StringComparison.OrdinalIgnoreCase)))
                {
                    // 流式扫描：几何原样照拷，含全部三角形标注。
                    using Stream stream = entry.Open();
                    using var reader = XmlReader.Create(stream, SafeXml);
                    while (reader.Read())
                    {
                        if (reader.NodeType == XmlNodeType.Element
                            && (!string.IsNullOrEmpty(reader.GetAttribute("paint_fuzzy_skin")) || !string.IsNullOrEmpty(reader.GetAttribute("paint_fuzzy"))))
                        {
                            fuzzyPaint = true;
                        }
                    }
                }

                if (fuzzyPaint)
                {
                    blockers.Add("Painted fuzzy-skin facets require the complete project format until 2.4 annotation interchange is verified.");
                }

                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.FullName.StartsWith("Metadata/", StringComparison.Ordinal) && entry.FullName.EndsWith(".config", StringComparison.Ordinal)
                        && entry.FullName != "Metadata/model_settings.config" && entry.FullName != "Metadata/slice_info.config")
                    {
                        // 只改预设 / 工程 JSON 条目，其余原生条目字节不变。
                        if (entry.FullName != "Metadata/project_settings.config" && !entry.FullName.StartsWith("Metadata/machine_settings_", StringComparison.Ordinal)
                            && !entry.FullName.StartsWith("Metadata/process_settings_", StringComparison.Ordinal) && !entry.FullName.StartsWith("Metadata/filament_settings_", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (entry.Length > 16 * 1024 * 1024)
                        {
                            throw new InvalidDataException("Project configuration exceeds its budget.");
                        }

                        JsonObject config;
                        using (Stream stream = entry.Open())
                        {
                            config = JsonNode.Parse(stream) as JsonObject ?? throw new InvalidDataException("Project configuration is not an object.");
                        }

                        CheckCapabilities(config, entry.FullName, capabilities, blockers);
                        ConvertConfig(config, entry.FullName, fuzzyPaint, options, adjustments, blockers, ref needsAuto);
                        PruneUnsupportedDefaults(config);
                        if (entry.FullName == "Metadata/project_settings.config")
                        {
                            legacyGlobal = config;
                        }

                        replacements[entry.FullName] = Encoding.UTF8.GetBytes(config.ToJsonString());
                    }
                    else if (entry.FullName == "Metadata/model_settings.config")
                    {
                        replacements[entry.FullName] = ConvertModelSettings(entry, global, fuzzyPaint, options, capabilities, adjustments, blockers, ref needsAuto);
                    }
                }

                if (legacyGlobal is not null)
                {
                    AddEmbeddedPresets(legacyGlobal, capabilities, ReadColourSource(archive), options.FilamentIdentity, replacements, blockers);
                    FreezePresetValues(legacyGlobal, capabilities);
                    replacements["Metadata/project_settings.config"] = Encoding.UTF8.GetBytes(legacyGlobal.ToJsonString());
                }

                if (!replacements.ContainsKey("Metadata/project_settings.config"))
                {
                    blockers.Add("A complete U1 project configuration is required.");
                }

                if (blockers.Count > 0 || (needsAuto && !options.AcceptAdjustments))
                {
                    return new("Unsupported", Report(), "Snapmaker Orca 2.4 export requires compatible settings or an explicit adjustment confirmation.");
                }

                WriteStage(archive, stage, replacements);
            }

            Snapmaker24Readback before = read(source);
            if (!before.IsSuccess)
            {
                return new(before.ErrorCode, Report(), before.Message);
            }

            Snapmaker24Readback after = read(stage);
            if (!after.IsSuccess)
            {
                return new(after.ErrorCode, Report(), after.Message);
            }

            string? difference = Difference(before.Plates!, after.Plates!, options.AcceptAdjustments, capabilities);
            if (difference is not null)
            {
                blockers.Add(difference);
                return new("Unsupported", Report(), "The 2.4 export would change another setting: " + difference);
            }

            File.Move(stage, target, overwrite);
            return new(Success, Report(true), null);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or XmlException or FormatException or OverflowException)
        {
            blockers.Add(ex.Message);
            return new("Unsupported", Report(), ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new("IoError", Report(), ex.Message);
        }
        finally
        {
            try
            {
                File.Delete(stage);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static byte[] ConvertModelSettings(ZipArchiveEntry entry, JsonObject? global, bool fuzzyPaint, Snapmaker24ExportOptions options, Capabilities capabilities,
        List<Snapmaker24ExportAdjustment> adjustments, List<string> blockers, ref bool needsAuto)
    {
        XDocument document;
        using (Stream stream = entry.Open())
        using (var xml = XmlReader.Create(stream, SafeXml))
        {
            document = XDocument.Load(xml, LoadOptions.PreserveWhitespace);
        }

        foreach (XElement node in document.Descendants().ToArray())
        {
            string? key = node.Attribute("key")?.Value;
            XAttribute? value = node.Attribute("value");
            if (key is null || value is null)
            {
                continue;
            }

            // 盘的耗材 → 喷头映射（本库超出原版）：2.4 没有这两个键，只有槽 i → 头 i 的隐含映射。
            // 恒等映射时去掉不丢信息，否则阻断；原版把 filament_maps 交选项表，回 "Unknown option"，原版生成的 U1 工程都导不出。
            if (PlateMapMetadata.Contains(key))
            {
                if (key == "filament_maps" && !value.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(["1", "2", "3", "4"], StringComparer.Ordinal))
                {
                    blockers.Add("A non-identity plate nozzle mapping cannot be exported to 2.4 without remapping model and painted material IDs.");
                }

                value.Parent?.Remove();
                continue;
            }

            if (!StructuralMetadata.Contains(key) && !LegacyOptions.Contains(key))
            {
                var scopedConfig = new JsonObject { [key] = value.Value };
                CheckCapabilities(scopedConfig, "scoped " + key, capabilities, blockers);
                // CheckCapabilities 已证明未知值等于引擎缺省，旧格式无从表达，不得留作作用域覆盖。
                value.Parent?.Remove();
            }

            if (key == "raft_first_layer_expansion" && Negative(value.Value))
            {
                needsAuto = true;
                adjustments.Add(new(key, value.Value, "2", "scoped"));
                if (options.AcceptAdjustments)
                {
                    value.Value = "2";
                }
            }

            if (key is "top_color_penetration_layers" or "bottom_color_penetration_layers")
            {
                blockers.Add(key + ": scoped paint penetration needs the complete format; 2.4 derives it from shell layers.");
            }

            if (key is "top_shell_layers" or "bottom_shell_layers" && (global is null || value.Value != Text(global, key)))
            {
                blockers.Add(key + ": a scoped shell layer count changes the paint penetration derived by 2.4; use the complete format.");
            }

            if (key == "fuzzy_skin" && value.Value == "disabled_fuzzy")
            {
                if (fuzzyPaint)
                {
                    blockers.Add("fuzzy_skin: disabled_fuzzy with painted facets cannot be represented by 2.4.");
                }
                else
                {
                    value.Value = "none";
                }
            }
            else if (key == "fuzzy_skin" && value.Value is not ("none" or "external" or "all" or "allwalls"))
            {
                blockers.Add("fuzzy_skin: " + value.Value + " is not supported by 2.4.");
            }
        }

        return Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting));
    }

    private static void WriteStage(ZipArchive archive, string stage, Dictionary<string, byte[]> replacements)
    {
        using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        using (var output = new ZipArchive(file, ZipArchiveMode.Create))
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                ZipArchiveEntry destination = output.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                destination.LastWriteTime = entry.LastWriteTime;
                using Stream written = destination.Open();
                if (replacements.TryGetValue(entry.FullName, out byte[]? bytes))
                {
                    written.Write(bytes);
                }
                else
                {
                    using Stream original = entry.Open();
                    original.CopyTo(written);
                }
            }

            foreach (KeyValuePair<string, byte[]> replacement in replacements.Where(x => archive.GetEntry(x.Key) is null))
            {
                using Stream written = output.CreateEntry(replacement.Key, CompressionLevel.Optimal).Open();
                written.Write(replacement.Value);
            }
        }

        // 生产保存已核过模型等价；适配层必须逐字节照拷模型、涂色与其余未改条目。
        using ZipArchive copied = ZipFile.OpenRead(stage);
        foreach (ZipArchiveEntry original in archive.Entries.Where(x => !replacements.ContainsKey(x.FullName)))
        {
            ZipArchiveEntry? entry = copied.GetEntry(original.FullName);
            if (entry is null || entry.Length != original.Length)
            {
                throw new InvalidDataException("Compatibility export lost an asset: " + original.FullName);
            }

            using Stream a = original.Open();
            using Stream b = entry.Open();
            if (!SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b)))
            {
                throw new InvalidDataException("Compatibility export changed an asset: " + original.FullName);
            }
        }
    }

    private static string Text(JsonObject config, string key) => config[key] is JsonValue value && value.TryGetValue(out string? text) ? text : string.Empty;

    private static string[] Items(JsonObject config, string key) =>
        config[key] is JsonArray array ? array.Select(x => x?.GetValue<string>() ?? string.Empty).ToArray()
        : Text(config, key) is { Length: > 0 } value ? [value] : [];

    private static JsonArray Array(IEnumerable<string> values) => new(values.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    private static bool Negative(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && number < 0;

    private static HashSet<string> ReadLegacyOptions()
    {
        using Stream stream = typeof(Snapmaker24Export).Assembly.GetManifestResourceStream("SlicerNet.Cli.Worker.Export24.snapmaker24_options.json")
            ?? throw new InvalidDataException("The pinned 2.4 option contract is missing.");
        using JsonDocument document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty("knownOptions").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
    }

    private static void CheckCapabilities(JsonObject config, string location, Capabilities capabilities, List<string> blockers)
    {
        foreach (KeyValuePair<string, JsonNode?> item in config)
        {
            if (LegacyOptions.Contains(item.Key) || ConvertedLayoutKeys.Contains(item.Key))
            {
                continue;
            }

            // 未知键只能以引擎缺省作前向元数据保留；明确写了较新行为的设置，不能因 2.5 重开成功就当作受支持。
            JsonObject? definition = capabilities.Schema.OfType<JsonObject>().FirstOrDefault(x => Text(x, "key") == item.Key);
            if (definition is null || definition["default_value"] is not JsonValue defaultValue || !defaultValue.TryGetValue(out string? baseline))
            {
                blockers.Add(location + ": " + item.Key + " has no verified 2.4 representation.");
                continue;
            }

            bool vector = definition["is_vector"]?.GetValue<bool>() == true;
            string type = Text(definition, "type");
            string[] values = item.Value is JsonArray array ? array.Select(x => x?.GetValue<string>() ?? string.Empty).ToArray()
                : vector ? SerializedItems(Text(config, item.Key), type) : [Text(config, item.Key)];
            string[] defaults = vector ? SerializedItems(baseline, type) : [baseline];

            // nil 的耗材覆盖不贡献值：对应的打印机选项另行检查，不得与明确的较新覆盖混淆。
            if (definition["nullable"]?.GetValue<bool>() == true && values.All(x => x == "nil"))
            {
                continue;
            }

            // 照原版 WipeTower.cpp 按类别相等分组。单一类别与 2.4 隐含的类别 0 分组相同；不同类别没有旧格式等价。
            if (item.Key == "filament_adhesiveness_category" && values.Length > 0 && values.Distinct(StringComparer.Ordinal).Count() == 1)
            {
                continue;
            }

            bool same = vector && defaults.Distinct(StringComparer.Ordinal).Count() == 1
                ? values.All(x => x == defaults[0])
                : values.SequenceEqual(defaults, StringComparer.Ordinal);
            if (!same)
            {
                blockers.Add(location + ": " + item.Key + " differs from its default and is unsupported by 2.4.");
            }
        }
    }

    private static string[] SerializedItems(string text, string type)
    {
        if (type != "string")
        {
            return text.Split(',');
        }

        var result = new List<string>();
        var value = new StringBuilder();
        bool quoted = false;
        bool escaped = false;
        foreach (char ch in text)
        {
            if (escaped)
            {
                value.Append(ch switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => ch });
                escaped = false;
            }
            else if (ch == '\\')
            {
                escaped = true;
            }
            else if (ch == '"')
            {
                quoted = !quoted;
            }
            else if (ch == ';' && !quoted)
            {
                result.Add(value.ToString());
                value.Clear();
            }
            else
            {
                value.Append(ch);
            }
        }

        if (escaped || quoted)
        {
            throw new InvalidDataException("Ambiguous native string-vector default.");
        }

        result.Add(value.ToString());
        return result.ToArray();
    }

    private static void FreezePresetValues(JsonObject config, Capabilities capabilities)
    {
        // 2.4 的厂商预设可能与较新的预设同名而缺省不同；加载时从系统父预设补回未列出的值，所以导出记下每个给出的预设值，不只是相对 2.5 父预设的改动。
        var groups = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal)
        {
            ["print"] = new(StringComparer.Ordinal),
            ["filament"] = new(StringComparer.Ordinal),
            ["printer"] = new(StringComparer.Ordinal),
        };
        foreach (JsonObject definition in capabilities.Schema.OfType<JsonObject>())
        {
            string key = Text(definition, "key");
            string owner = Text(definition, "preset");
            if (!config.ContainsKey(key) || key is "print_settings_id" or "filament_settings_id" or "printer_settings_id" or "inherits"
                || key.StartsWith("compatible_", StringComparison.Ordinal))
            {
                continue;
            }

            if (groups.TryGetValue(owner, out SortedSet<string>? keys))
            {
                keys.Add(key);
            }
        }

        groups["print"].Add("process_flow_support");
        groups["filament"].Add("filament_flow_support");
        groups["printer"].Add("printer_flow_support");
        var entries = new List<string> { string.Join(';', groups["print"]) };
        entries.AddRange(Enumerable.Repeat(string.Join(';', groups["filament"]), Items(config, "filament_colour").Length));
        entries.Add(string.Join(';', groups["printer"]));
        config["different_settings_to_system"] = Array(entries);
        if (Items(config, "inherits_group").Length != entries.Count)
        {
            config["inherits_group"] = Array(Enumerable.Repeat(string.Empty, entries.Count));
        }
    }

    private static string? Difference(IReadOnlyList<JsonObject> before, IReadOnlyList<JsonObject> after, bool allowAuto, Capabilities capabilities)
    {
        if (before.Count != after.Count)
        {
            return "plate count";
        }

        for (int plate = 0; plate < before.Count; plate++)
        {
            JsonObject a = before[plate];
            JsonObject b = after[plate];
            foreach (string key in a.Select(x => x.Key).Union(b.Select(x => x.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                if (ComparisonRecords.Contains(key))
                {
                    continue;
                }

                // 所选导出策略只改预设身份，不改材料物性。filament_map_mode：映射已核为恒等（ConvertConfig、盘映射），2.4 无此键（本库超出原版）。
                if (key is "filament_settings_id" or "filament_vendor" or "filament_map_mode")
                {
                    continue;
                }

                string left = Text(a, key);
                string right = Text(b, key);
                if (JsonNode.DeepEquals(a[key], b[key]))
                {
                    continue;
                }

                // 照原版 PrintConfig.cpp：Nozzle Manual 以外它是上次切片的分组输出，不是输入分配；物理映射另行核对。
                if (key == "filament_nozzle_map" && Text(a, "filament_map_mode") != "Nozzle Manual")
                {
                    continue;
                }

                if (!LegacyOptions.Contains(key) && !ConvertedLayoutKeys.Contains(key))
                {
                    var errors = new List<string>();
                    CheckCapabilities(new JsonObject { [key] = a[key]?.DeepClone() }, "before", capabilities, errors);
                    CheckCapabilities(new JsonObject { [key] = b[key]?.DeepClone() }, "after", capabilities, errors);
                    if (errors.Count == 0)
                    {
                        continue; // 两边都是核实过的引擎缺省
                    }
                }

                if (key == "fuzzy_skin" && left == "disabled_fuzzy" && right == "none")
                {
                    continue; // 没有放行带绒毛涂色的三角形
                }

                if (key == "raft_first_layer_expansion" && allowAuto && Negative(left) && right == "2")
                {
                    continue;
                }

                if (allowAuto && key == "top_color_penetration_layers" && right == Text(a, "top_shell_layers"))
                {
                    continue;
                }

                if (allowAuto && key == "bottom_color_penetration_layers" && right == Text(a, "bottom_shell_layers"))
                {
                    continue;
                }

                if (key is "compatible_printers" or "compatible_prints" or "compatible_printers_condition" or "compatible_prints_condition" or "inherits"
                    && left.Length == 0 && right.Length == 0)
                {
                    continue;
                }

                if (key == "filament_adhesiveness_category" && left.Split(',').Distinct(StringComparer.Ordinal).Count() == 1
                    && right.Split(',').Distinct(StringComparer.Ordinal).Count() == 1)
                {
                    continue;
                }

                return "plate " + (plate + 1).ToString(CultureInfo.InvariantCulture) + ", " + key + ": " + left + " != " + right;
            }
        }

        return null;
    }
}
