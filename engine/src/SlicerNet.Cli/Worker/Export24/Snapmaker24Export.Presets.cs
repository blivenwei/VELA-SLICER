using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SlicerNet.Core.Mdl.ThreeMf.Write;

namespace SlicerNet.Cli.Worker.Export24;

/// <summary>2.4 导出：预设、机器模式 / 流量列折叠与颜色来源。</summary>
internal static partial class Snapmaker24Export
{
    private const string ColourSourceEntry = "Metadata/u1_colour_transfer.json";

    private static readonly HashSet<string> LegacyMetadata = new(StringComparer.Ordinal)
        { "name", "from", "version", "different_settings_to_system", "inherits_group", "project_schema_version" };

    private static readonly string[] PrinterFlowKeys = ["retraction_length", "z_hop", "travel_slope", "retract_lift_above",
        "retract_lift_below", "retract_lift_enforce", "z_hop_types", "retraction_speed", "deretraction_speed",
        "retraction_minimum_travel", "retract_when_changing_layer", "wipe", "wipe_distance", "retract_before_wipe",
        "retract_after_wipe", "retract_length_toolchange", "retract_restart_extra", "retract_restart_extra_toolchange",
        "long_retractions_when_cut", "retraction_distances_when_cut"];

    // 照原版 PrintConfig.cpp printer_options_with_variant_2：2.5 每个喷头 / 流量列两种机器模式，固定的 2.4 方案只有一对共用模式。
    private static readonly string[] MachineModeKeys = ["machine_max_acceleration_x", "machine_max_acceleration_y",
        "machine_max_acceleration_z", "machine_max_acceleration_e", "machine_max_acceleration_extruding",
        "machine_max_acceleration_retracting", "machine_max_acceleration_travel", "machine_max_speed_x",
        "machine_max_speed_y", "machine_max_speed_z", "machine_max_speed_e", "machine_max_jerk_x", "machine_max_jerk_y",
        "machine_max_jerk_z", "machine_max_jerk_e", "machine_max_junction_deviation"];

    /// <summary>旧版四槽 U1 工程（2.4 把耗材号当物理头号，没有 filament_map）：读回前在隔离的读回权威上把 filament_map 设为 1,2,3,4。</summary>
    internal static bool HasLegacyPhysicalSlots(string path)
    {
        using ZipArchive zip = ZipFile.OpenRead(path);
        if (zip.GetEntry("Metadata/project_settings.config") is not { Length: <= 16 * 1024 * 1024 } entry)
        {
            return false;
        }

        JsonObject config;
        using (Stream stream = entry.Open())
        {
            config = JsonNode.Parse(stream)!.AsObject();
        }

        return Text(config, "printer_model") == "Snapmaker U1" && config["filament_map"] is null
            && config["filament_flow_step_size"] is not null && Items(config, "nozzle_diameter").Length == 4
            && Items(config, "filament_colour").Length == 4;
    }

    private static void PruneUnsupportedDefaults(JsonObject config)
    {
        // 只在能力检查与显式表示转换之后调用：未知的非缺省行为已阻断发布，惰性的新缺省不写入。
        foreach (string key in config.Select(x => x.Key).Where(k => !LegacyOptions.Contains(k) && !LegacyMetadata.Contains(k)).ToArray())
        {
            config.Remove(key);
        }
    }

    private static void CollapseMachineModes(JsonObject config, string location, List<string> blockers)
    {
        foreach (string key in MachineModeKeys)
        {
            if (!config.ContainsKey(key))
            {
                continue;
            }

            string[] values = Items(config, key);
            if (values.Length == 2)
            {
                continue;
            }

            if (values.Length == 1)
            {
                config[key] = Array([values[0], values[0]]);
                continue;
            }

            if (values.Length == 0 || values.Length % 2 != 0)
            {
                blockers.Add(location + ": " + key + " has an invalid machine-mode column layout.");
                continue;
            }

            // 生产全量保存可能省掉继承的列归属元数据；这些键总按步长 2，逐对相等即证明可共用一对。
            // 普通与静音分开保留：不核每个头 / 流量对就取前两项，会悄悄改掉其他头的机器上限。
            int columns = values.Length / 2;
            if (Enumerable.Range(1, columns - 1).Any(i => values[i * 2] != values[0] || values[(i * 2) + 1] != values[1]))
            {
                blockers.Add(location + ": " + key + " has different per-head or per-flow machine limits unsupported by 2.4.");
                continue;
            }

            config[key] = Array(values.Take(2));
        }
    }

    private static void CollapsePrinterFlows(JsonObject config, string location, List<string> blockers)
    {
        int heads = Items(config, "nozzle_diameter").Length;
        if (heads == 0)
        {
            return;
        }

        foreach (string key in PrinterFlowKeys)
        {
            if (config[key] is not JsonArray)
            {
                continue;
            }

            string[] values = Items(config, key);
            if (values.Length == heads || values.Length == 1)
            {
                continue;
            }

            if (values.Length == 0 || values.Length % heads != 0)
            {
                blockers.Add(location + ": " + key + " has an invalid printer-flow layout.");
                continue;
            }

            int flows = values.Length / heads;
            if (Enumerable.Range(0, heads).Any(h => values.Skip(h * flows).Take(flows).Distinct(StringComparer.Ordinal).Count() != 1))
            {
                blockers.Add(location + ": " + key + " has different flow settings on one head, unsupported by 2.4.");
                continue;
            }

            config[key] = Array(Enumerable.Range(0, heads).Select(h => values[h * flows]));
        }
    }

    private static void AddEmbeddedPresets(JsonObject config, Capabilities capabilities, ColourSource? source,
        FilamentIdentityMode identity, Dictionary<string, byte[]> replacements, List<string> blockers)
    {
        if (!Enum.IsDefined(identity))
        {
            blockers.Add("Invalid filament identity policy.");
            return;
        }

        int count = Items(config, "filament_colour").Length;
        string[] names = Items(config, "filament_settings_id");
        string[] types = Items(config, "filament_type");
        string[] vendors = Items(config, "filament_vendor");
        if (names.Length == 0)
        {
            return;
        }

        if (names.Length != count || types.Length != count)
        {
            blockers.Add("Filament identities do not match the physical material slots.");
            return;
        }

        string[] inherited = Items(config, "inherits_group");
        string Parent(int index, string fallback) => index < inherited.Length && inherited[index].Length > 0 ? inherited[index] : fallback;
        string processParent = Parent(0, Text(config, "print_settings_id"));
        string printerParent = Parent(count + 1, Text(config, "printer_settings_id"));
        string[] filamentParents = Enumerable.Range(0, count).Select(i => Parent(i + 1, names[i])).ToArray();
        string[] selected = new string[count];
        string[] brands = new string[count];
        for (int i = 0; i < count; i++)
        {
            ColourSourceFilament? original = source?.Filaments is { } f && i < f.Count ? f[i] : null;
            if (identity == FilamentIdentityMode.Original && original is { Name.Length: > 0 })
            {
                if (original.Type.Length > 0 && !string.Equals(original.Type, types[i], StringComparison.OrdinalIgnoreCase))
                {
                    blockers.Add("Original filament " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " has another material type. Choose Generic or Snapmaker identity for the current materials.");
                    continue;
                }

                selected[i] = original.Name;
                brands[i] = original.Vendor;
            }
            else if (identity == FilamentIdentityMode.Generic)
            {
                selected[i] = "Generic " + types[i] + " @U1";
                brands[i] = "Generic";
            }
            else if (identity == FilamentIdentityMode.Snapmaker)
            {
                // 不凭空造出所选 U1 预设里没有的 Snapmaker 材料。
                if (!names[i].StartsWith("Snapmaker ", StringComparison.Ordinal))
                {
                    blockers.Add("Filament " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " has no selected Snapmaker preset. Choose Original or Generic identity.");
                    continue;
                }

                selected[i] = names[i];
                brands[i] = "Snapmaker";
            }
            else
            {
                selected[i] = names[i];
                brands[i] = i < vendors.Length ? vendors[i] : string.Empty;
            }
        }

        if (blockers.Count > 0)
        {
            return;
        }

        config["filament_settings_id"] = Array(selected);
        config["filament_vendor"] = Array(brands);

        JsonObject Preset(string owner)
        {
            var result = new JsonObject();
            foreach (JsonObject definition in capabilities.Schema.OfType<JsonObject>().Where(d => Text(d, "preset") == owner))
            {
                string key = Text(definition, "key");
                if (config[key] is { } value && LegacyOptions.Contains(key) && !key.StartsWith("compatible_", StringComparison.Ordinal))
                {
                    result[key] = value.DeepClone();
                }
            }

            result["inherits"] = string.Empty;
            result["from"] = "project";
            result["version"] = "2.4.0";
            return result;
        }

        void Store(string path, JsonObject preset) => replacements[path] = Encoding.UTF8.GetBytes(preset.ToJsonString());

        JsonObject machine = Preset("printer");
        machine["name"] = Text(config, "printer_settings_id");
        machine["inherits"] = printerParent;
        machine["printer_settings_id"] = Text(config, "printer_settings_id");
        if (config["printer_flow_support"] is { } printerFlows)
        {
            machine["printer_flow_support"] = printerFlows.DeepClone();
        }

        Store("Metadata/machine_settings_1.config", machine);
        JsonObject process = Preset("print");
        process["name"] = Text(config, "print_settings_id");
        process["print_settings_id"] = Text(config, "print_settings_id");
        process["inherits"] = processParent;
        if (config["process_flow_support"] is { } processFlows)
        {
            process["process_flow_support"] = processFlows.DeepClone();
        }

        Store("Metadata/process_settings_1.config", process);

        int[] steps = Items(config, "filament_flow_step_size")
            .Select(x => int.TryParse(x, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n) && n > 0 ? n : 1).ToArray();
        if (steps.Length != count)
        {
            steps = Enumerable.Repeat(1, count).ToArray();
        }

        var identities = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            JsonObject filament = Preset("filament");
            foreach (KeyValuePair<string, JsonNode?> item in filament.ToArray())
            {
                if (item.Value is not JsonArray array)
                {
                    continue;
                }

                if (array.Count == count)
                {
                    filament[item.Key] = new JsonArray(array[i]?.DeepClone());
                }
                else if (array.Count == steps.Sum())
                {
                    filament[item.Key] = new JsonArray(array.Skip(steps.Take(i).Sum()).Take(steps[i]).Select(x => x?.DeepClone()).ToArray());
                }
            }

            filament["filament_settings_id"] = Array([selected[i]]);
            filament["filament_vendor"] = Array([brands[i]]);

            // 同名可能带不同的调校物性：不让后一个嵌入预设悄悄覆盖另一槽的物性；只有颜色是工程覆盖。
            var physics = (JsonObject)filament.DeepClone();
            physics.Remove("filament_colour");
            if (identities.TryGetValue(selected[i], out JsonObject? previous) && !JsonNode.DeepEquals(previous, physics))
            {
                selected[i] += " (slot " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
            }

            identities[selected[i]] = physics;
            filament["name"] = selected[i];
            filament["filament_settings_id"] = Array([selected[i]]);
            filament["inherits"] = filamentParents[i];
            if (config["filament_flow_support"] is JsonArray flows)
            {
                filament["filament_flow_support"] = new JsonArray(flows.Skip(steps.Take(i).Sum()).Take(steps[i]).Select(x => x?.DeepClone()).ToArray());
            }

            Store("Metadata/filament_settings_" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".config", filament);
        }

        config["filament_settings_id"] = Array(selected);
        config["inherits_group"] = Array(new[] { processParent }.Concat(filamentParents).Append(printerParent));
    }

    /// <summary>
    /// 包内的颜色来源：有 <c>Metadata/u1_colour_transfer.json</c> 读它，否则由工程配置的耗材名、类型、颜色、厂商与打印机名生成；都没有为 null。
    /// 形状不合抛 <see cref="InvalidDataException"/>。
    /// </summary>
    private static ColourSource? ReadColourSource(ZipArchive archive)
    {
        if (archive.Entries.Count(e => e.FullName == ColourSourceEntry) > 1)
        {
            throw new InvalidDataException("Duplicate colour source metadata.");
        }

        if (archive.GetEntry(ColourSourceEntry) is { } provenance)
        {
            if (provenance.Length > 256 * 1024)
            {
                throw new InvalidDataException("Colour source metadata exceeds its budget.");
            }

            using Stream stream = provenance.Open();
            using JsonDocument doc = JsonDocument.Parse(stream);
            return ColourSource.Read(doc.RootElement) ?? throw new InvalidDataException("Invalid colour source metadata.");
        }

        if (archive.GetEntry("Metadata/project_settings.config") is not { } settings)
        {
            return null;
        }

        if (settings.Length > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("Source settings exceed their budget.");
        }

        using Stream input = settings.Open();
        using JsonDocument json = JsonDocument.Parse(input);
        JsonElement root = json.RootElement;
        string[] SourceItems(string key)
        {
            if (!root.TryGetProperty(key, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? string.Empty : throw new InvalidDataException("Invalid source material value.")).ToArray();
        }

        string[] names = SourceItems("filament_settings_id");
        string[] types = SourceItems("filament_type");
        string[] colours = SourceItems("filament_colour");
        string[] vendors = SourceItems("filament_vendor");
        if (names.Length == 0)
        {
            return null;
        }

        string printer = root.TryGetProperty("printer_settings_id", out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? string.Empty : string.Empty;
        var filaments = names.Select((name, i) => new ColourSourceFilament(name, i < types.Length ? types[i] : string.Empty,
            i < colours.Length ? colours[i] : string.Empty, i < vendors.Length ? vendors[i] : string.Empty)).ToArray();
        var source = new ColourSource(1, printer, filaments, root.TryGetProperty("machine_max_junction_deviation", out _));
        return source.Valid ? source : throw new InvalidDataException("Invalid source material references.");
    }
}
