using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace SlicerNet.Cli.Worker.Export24;

/// <summary>2.4 导出：工程 / 预设 JSON 的表示转换。</summary>
internal static partial class Snapmaker24Export
{
    // 照 Lix SnapmakerFlowCompat.cpp：只有 2.4 能表达的两种流量可逆。
    private static string Flow(string variant) => variant switch
    {
        "Direct Drive Standard" => "standard",
        "Direct Drive High Flow" => "high_flow",
        _ => throw new InvalidDataException("2.4 cannot represent extruder variant: " + variant),
    };

    private static void ConvertConfig(JsonObject config, string location, bool fuzzyPaint, Snapmaker24ExportOptions options,
        List<Snapmaker24ExportAdjustment> adjustments, List<string> blockers, ref bool needsAuto)
    {
        bool whole = location == "Metadata/project_settings.config";
        if (whole && Text(config, "printer_model") != "Snapmaker U1")
        {
            blockers.Add("The compatibility export requires a Snapmaker U1 project.");
        }

        if (whole && (Items(config, "nozzle_diameter").Length != 4 || Items(config, "filament_colour").Length != 4))
        {
            blockers.Add("The compatibility export requires four physical U1 heads and four physical material slots.");
        }

        // 2.4 没有任意的材料 → 喷头映射，U1 四槽的物理布局是槽 i → 头 i。
        if (whole && !Items(config, "filament_map").SequenceEqual(["1", "2", "3", "4"], StringComparer.Ordinal))
        {
            blockers.Add("A non-identity physical nozzle mapping cannot be exported to 2.4 without remapping model and painted material IDs.");
        }

        foreach ((string penetration, string shell) in new[] { ("top_color_penetration_layers", "top_shell_layers"), ("bottom_color_penetration_layers", "bottom_shell_layers") })
        {
            if (!config.ContainsKey(penetration))
            {
                continue;
            }

            string before = Text(config, penetration);
            string shellLayers = Text(config, shell);
            if (shellLayers.Length == 0)
            {
                blockers.Add(location + ": paint penetration cannot be matched to the legacy shell layer count.");
                continue;
            }

            // 2.4 MultiMaterialSegmentation.cpp 由外壳层数推出涂色渗透层数。
            if (before != shellLayers)
            {
                needsAuto = true;
                adjustments.Add(new(penetration, before, shellLayers, location));
                if (options.AcceptAdjustments)
                {
                    config[penetration] = shellLayers;
                }
            }
        }

        if (Text(config, "mixed_filament_definitions").Length > 0)
        {
            blockers.Add("Mixed recipes require the complete 2.5 project format until 2.4 recipe interchange is verified.");
        }

        if (Text(config, "fuzzy_skin") == "disabled_fuzzy")
        {
            if (fuzzyPaint)
            {
                blockers.Add(location + ": disabled fuzzy skin with painted facets is not representable.");
            }
            else
            {
                config["fuzzy_skin"] = "none";
            }
        }
        else if (Text(config, "fuzzy_skin") is { Length: > 0 } fuzzy && fuzzy is not ("none" or "external" or "all" or "allwalls"))
        {
            blockers.Add(location + ": fuzzy_skin " + fuzzy + " is not supported by 2.4.");
        }

        if (Negative(Text(config, "raft_first_layer_expansion")))
        {
            needsAuto = true;
            adjustments.Add(new("raft_first_layer_expansion", Text(config, "raft_first_layer_expansion"), "2", location));
            if (options.AcceptAdjustments)
            {
                config["raft_first_layer_expansion"] = "2";
            }
        }

        foreach (string key in new[] { "nozzle_volume_type", "default_nozzle_volume_type" })
        {
            if (config[key] is not null)
            {
                config[key] = Array(Items(config, key).Select(x => x switch
                {
                    "Standard" or "standard" => "standard",
                    "High Flow" or "high_flow" => "high_flow",
                    _ => throw new InvalidDataException("2.4 cannot represent " + key + ": " + x),
                }).ToArray());
            }
        }

        string[] filamentVariants = Items(config, "filament_extruder_variant");
        if (filamentVariants.Length > 0)
        {
            string[] owners = Items(config, "filament_self_index");
            if (owners.Length == 0 && !whole)
            {
                owners = Enumerable.Repeat("1", filamentVariants.Length).ToArray();
            }

            if (owners.Length != filamentVariants.Length)
            {
                throw new InvalidDataException("Filament variant ownership is incomplete.");
            }

            int count = whole ? Items(config, "filament_colour").Length : 1;
            var steps = new List<string>();
            int at = 0;
            for (int slot = 1; slot <= count; slot++)
            {
                int start = at;
                while (at < owners.Length && owners[at] == slot.ToString(CultureInfo.InvariantCulture))
                {
                    at++;
                }

                if (at == start)
                {
                    throw new InvalidDataException("Filament variant owners must be contiguous and ordered.");
                }

                if (filamentVariants.Skip(start).Take(at - start).Select(Flow).Distinct(StringComparer.Ordinal).Count() != at - start)
                {
                    throw new InvalidDataException("A filament contains duplicate flow variants.");
                }

                steps.Add((at - start).ToString(CultureInfo.InvariantCulture));
            }

            if (at != owners.Length)
            {
                throw new InvalidDataException("Filament variant owner is outside the physical material list.");
            }

            config["filament_flow_support"] = Array(filamentVariants.Select(Flow).ToArray());
            if (whole)
            {
                config["filament_flow_step_size"] = Array(steps);
                string[] maps = Items(config, "filament_map");
                string[] nozzles = Items(config, "nozzle_volume_type");
                config["filament_volume_type"] = Array(Enumerable.Range(0, count).Select(i =>
                {
                    // 单值向量照原版配置约定作用于全部喷头（原版生成的 U1 工程 nozzle_volume_type 只写一项；原版此处按项数判，这类工程导不出，本库超出原版）。
                    if (i >= maps.Length || !int.TryParse(maps[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int head) || head < 1 || (nozzles.Length != 1 && head > nozzles.Length))
                    {
                        throw new InvalidDataException("Filament physical nozzle mapping is incomplete.");
                    }

                    return nozzles.Length == 1 ? nozzles[0] : nozzles[head - 1];
                }).ToArray());
            }

            config.Remove("filament_extruder_variant");
            config.Remove("filament_self_index");
        }

        string[] processVariants = Items(config, "print_extruder_variant");
        if (processVariants.Length > 0)
        {
            string[] ids = Items(config, "print_extruder_id");
            if (ids.Any(x => x != "1"))
            {
                blockers.Add(location + ": per-head process settings are not representable by 2.4 flow columns.");
            }

            string[] flows = processVariants.Select(Flow).ToArray();
            if (flows.Distinct(StringComparer.Ordinal).Count() != flows.Length)
            {
                blockers.Add(location + ": duplicated process flow columns are not representable.");
            }

            config["process_flow_support"] = Array(flows);
            config.Remove("print_extruder_variant");
            config.Remove("print_extruder_id");
            if (Items(config, "print_extruder_override").Any(x => x != "0" && x.Length != 0))
            {
                blockers.Add(location + ": per-head overrides require the complete format.");
            }

            config.Remove("print_extruder_override");
            config.Remove("print_extruder_value_nozzle");
        }

        CollapseMachineModes(config, location, blockers);
        CollapsePrinterFlows(config, location, blockers);
        string[] headVariants = Items(config, "extruder_variant_list");
        if (headVariants.Length > 0)
        {
            string[] layouts = headVariants.Select(x => string.Join(';', x.Split(',').Select(Flow))).ToArray();
            if (layouts.Distinct(StringComparer.Ordinal).Count() != 1)
            {
                blockers.Add(location + ": different per-head flow capabilities are not representable by 2.4.");
            }

            config["printer_flow_support"] = Array(layouts[0].Split(';'));
            config.Remove("extruder_variant_list");
            config.Remove("printer_extruder_id");
            config.Remove("printer_extruder_variant");
        }

        // 这些 2.4 选项原是标量：只收拢各列相同的值，不取不同向量的第一列。
        foreach (string key in new[] { "flush_multiplier", "nozzle_type", "nozzle_volume", "top_solid_infill_flow_ratio", "travel_speed_z" })
        {
            if (config[key] is JsonArray)
            {
                string[] values = Items(config, key);
                if (values.Length == 0 || values.Distinct(StringComparer.Ordinal).Count() != 1)
                {
                    blockers.Add(location + ": " + key + " has differing columns unsupported by 2.4.");
                }
                else
                {
                    config[key] = values[0];
                }
            }
        }

        // 照 Lix SnapmakerFlowCompat.cpp 列出后来改成标量的旧向量键。
        foreach (string key in FlowScalarKeys)
        {
            if (config[key] is JsonValue)
            {
                config[key] = Array([Text(config, key)]);
            }
        }

        if (whole)
        {
            config["project_schema_version"] = "1";
            config["filament_grouping_mode"] = "standard";
        }
    }
}
