using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 3MF 往返写出时 <c>Metadata/project_settings.config</c> 照原版回写。原版读 3MF 后由配置重写这一条目，与读入原文的差别只有三处，其余键值照原文：
/// <list type="number">
/// <item><c>different_settings_to_system</c>：每个键名跑 handle_legacy，改了名或被删的键用整串替换写成新名或空串〔Lix 3bd21e04 PrintConfig.cpp〕；该列补齐 / 截到 N + 2
/// 项（N 为 filament_diameter 的个数）〔PresetBundle.cpp〕。<c>u1tco_*</c> 键照 Core 保留，不像 Lix 发布版那样当未知键删去。</item>
/// <item><c>print_extruder_id</c>：照原版按 <c>print_extruder_variant</c> 的列写成全 1；只有个数相同且含 0（逐头工艺）时照原文〔Lix 3bd21e04 PerHeadProcess.cpp；发布版 CLI 实测〕。</item>
/// <item>写法照原版 nlohmann <c>dump(1, '\t')</c>：键按字节序，制表符缩进，非 ASCII 照写，末尾换行。</item>
/// </list>
/// 读不成 JSON 对象（含重复键）时照原文写出。
/// </summary>
public static class ProjectSettingsWriteback
{
    private const string DiffKey = "different_settings_to_system";

    /// <summary>handle_legacy 在值为空时对键名的改写〔Lix 3bd21e04 PrintConfig.cpp〕；值相关的分支按空值取。</summary>
    private static readonly Dictionary<string, string> Renames = new(StringComparer.Ordinal)
    {
        ["enable_wipe_tower"] = "enable_prime_tower",
        ["wipe_tower_width"] = "prime_tower_width",
        ["wiping_volume"] = "prime_volume",
        ["wipe_tower_brim_width"] = "prime_tower_brim_width",
        ["tool_change_gcode"] = "change_filament_gcode",
        ["bridge_fan_speed"] = "overhang_fan_speed",
        ["infill_extruder"] = "sparse_infill_filament_id",
        ["sparse_infill_filament"] = "sparse_infill_filament_id",
        ["solid_infill_extruder"] = "internal_solid_filament_id",
        ["solid_infill_filament"] = "internal_solid_filament_id",
        ["top_solid_infill_filament"] = "top_surface_filament_id",
        ["bottom_solid_infill_filament"] = "bottom_surface_filament_id",
        ["perimeter_extruder"] = "outer_wall_filament_id",
        ["wall_filament"] = "outer_wall_filament_id",
        ["wall_filament_id"] = "outer_wall_filament_id",
        ["inner_wall_filament"] = "inner_wall_filament_id",
        ["outer_wall_filament"] = "outer_wall_filament_id",
        ["wipe_tower_extruder"] = "wipe_tower_filament",
        ["support_material_extruder"] = "support_filament",
        ["support_material_interface_extruder"] = "support_interface_filament",
        ["support_material_angle"] = "support_angle",
        ["support_material_enforce_layers"] = "enforce_support_layers",
        ["inherits_cummulative"] = "inherits_group",
        ["compatible_printers_condition_cummulative"] = "compatible_machine_expression_group",
        ["compatible_prints_condition_cummulative"] = "compatible_process_expression_group",
        ["cooling"] = "slow_down_for_layer_cooling",
        ["timelapse_no_toolhead"] = "timelapse_type",
        ["wall_infill_order"] = "wall_sequence",
        ["rotate_solid_infill_direction"] = "solid_infill_rotate_template",
        ["sparse_infill_anchor"] = "infill_anchor",
        ["sparse_infill_anchor_max"] = "infill_anchor_max",
        ["first_layer_travel_acceleration"] = "initial_layer_travel_acceleration",
        ["first_layer_travel_jerk"] = "initial_layer_travel_jerk",
        ["chamber_temperatures"] = "chamber_temperature",
        ["thumbnail_size"] = "thumbnails",
        ["top_one_wall_type"] = "only_one_wall_top",
        ["initial_layer_flow_ratio"] = "bottom_solid_infill_flow_ratio",
        ["ironing_direction"] = "ironing_angle",
        ["counterbole_hole_bridging"] = "counterbore_hole_bridging",
        ["prime_tower_rib_wall"] = string.Empty,
        ["prime_tower_extra_rib_length"] = "wipe_tower_extra_rib_length",
        ["prime_tower_rib_width"] = "wipe_tower_rib_width",
        ["prime_tower_fillet_wall"] = "wipe_tower_fillet_wall",
        ["extruder_clearance_max_radius"] = "extruder_clearance_radius",
        ["machine_switch_extruder_time"] = "machine_tool_change_time",
    };

    /// <summary>handle_legacy 的废弃键表〔Lix 3bd21e04 PrintConfig.cpp〕；去掉 <c>overhang_totally_speed</c>（照 Bambu 成为参数）。</summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
    {
        "acceleration", "scale", "rotate", "duplicate", "duplicate_grid", "bed_size", "print_center", "g0", "wipe_tower_per_color_wipe",
        "support_sharp_tails", "support_remove_small_overhangs", "support_with_sheath", "tree_support_collision_resolution", "tree_support_with_infill",
        "max_volumetric_speed", "max_print_speed", "support_closing_radius", "remove_freq_sweep", "remove_bed_leveling", "remove_extrusion_calibration",
        "support_transition_line_width", "bed_temperature", "bed_temperature_initial_layer", "can_switch_nozzle_type", "can_add_auxiliary_fan",
        "extra_flush_volume", "spaghetti_detector", "adaptive_layer_height", "z_hop_type", "z_lift_type", "bed_temperature_difference",
        "long_retraction_when_cut", "retraction_distance_when_cut", "internal_bridge_support_thickness", "top_area_threshold",
        "reduce_wall_solid_infill", "filament_load_time", "filament_unload_time", "smooth_coefficient", "silent_mode",
        "overhang_speed_classic", "anisotropic_surfaces",
    };

    public static byte[] Apply(byte[] source)
    {
        ArgumentNullException.ThrowIfNull(source);
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(source, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false }) as JsonObject;
        }
        catch (JsonException)
        {
            return source;
        }

        if (root is null)
        {
            return source;
        }

        try
        {
            RewriteDifferentSettings(root);
            RewritePrintExtruderId(root);
            return Write(root);
        }
        catch (ArgumentException)
        {
            // 重复键：JsonObject 延迟建表时才抛，照原文写出。
            return source;
        }
    }

    /// <summary>handle_legacy 对键名的结果：原名不变、新名或空串（删去）。</summary>
    internal static string LegacyKey(string key)
    {
        string k = Renames.TryGetValue(key, out string? renamed) ? renamed : key;
        bool known = OptionSchema.IsKnown(k) || k.StartsWith("u1tco_", StringComparison.Ordinal);
        return k.Length == 0 || Ignored.Contains(k) || !known ? string.Empty : k;
    }

    /// <summary>handle_legacy 把该键整个丢掉（改名为空或在废弃键表里）：原版读入时记为未认的键（Discarded）〔Lix 3bd21e04 Config.cpp〕。</summary>
    internal static bool LegacyDropped(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string k = Renames.TryGetValue(key, out string? renamed) ? renamed : key;
        return k.Length == 0 || Ignored.Contains(k);
    }

    /// <summary>
    /// <c>different_settings_to_system</c> 的序列化值照原版 handle_legacy 改写〔Lix 3bd21e04 PrintConfig.cpp〕：去引号后以 <c>;</c> 拆开、去重、
    /// 按字节序，逐键跑 handle_legacy，改了名或被删的键在整串中替换（所有出现处，含作为别的键的一部分）。
    /// </summary>
    internal static string RewriteDifferentSettingsValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var keys = new SortedSet<string>(value.Replace("\"", string.Empty, StringComparison.Ordinal).Split(';'), StringComparer.Ordinal);
        foreach (string key in keys)
        {
            if (key.Length == 0)
            {
                continue;
            }

            string to = LegacyKey(key);
            if (to != key)
            {
                value = value.Replace(key, to, StringComparison.Ordinal);
            }
        }

        return value;
    }

    private static void RewriteDifferentSettings(JsonObject root)
    {
        if (!root.ContainsKey(DiffKey))
        {
            root[DiffKey] = new JsonArray();
        }

        if (root[DiffKey] is not JsonArray diffs)
        {
            return;
        }

        if (Items(root["filament_diameter"], ',') is { } diameters) // 两种向量写法都认
        {
            int want = diameters.Count + 2;
            while (diffs.Count > want)
            {
                diffs.RemoveAt(diffs.Count - 1);
            }

            while (diffs.Count < want)
            {
                diffs.Add((JsonNode?)JsonValue.Create(string.Empty));
            }
        }

        var texts = new string[diffs.Count];
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < diffs.Count; i++)
        {
            if (diffs[i] is not JsonValue v || !v.TryGetValue(out string? s))
            {
                return;
            }

            texts[i] = s;
            foreach (string k in s.Replace("\"", string.Empty, StringComparison.Ordinal).Split(';'))
            {
                keys.Add(k);
            }
        }

        foreach (string key in keys)
        {
            if (key.Length == 0)
            {
                continue;
            }

            string to = LegacyKey(key);
            if (to == key)
            {
                continue;
            }

            for (int i = 0; i < texts.Length; i++)
            {
                texts[i] = texts[i].Replace(key, to, StringComparison.Ordinal);
            }
        }

        for (int i = 0; i < texts.Length; i++)
        {
            diffs[i] = JsonValue.Create(texts[i]);
        }
    }

    private static void RewritePrintExtruderId(JsonObject root)
    {
        if (Items(root["print_extruder_variant"], ';') is not { Count: > 0 } variants)
        {
            return;
        }

        if (Items(root["print_extruder_id"], ',') is { } ids && ids.Count == variants.Count && ids.Any(x => x.Trim() == "0"))
        {
            return;
        }

        root["print_extruder_id"] = new JsonArray([.. Enumerable.Range(0, variants.Count).Select(_ => (JsonNode?)JsonValue.Create("1"))]);
    }

    private static List<string>? Items(JsonNode? node, char separator)
    {
        if (node is JsonArray a)
        {
            var list = new List<string>(a.Count);
            foreach (JsonNode? x in a)
            {
                list.Add(x is JsonValue v && v.TryGetValue(out string? t) ? t : string.Empty);
            }

            return list;
        }

        return node is JsonValue sv && sv.TryGetValue(out string? text) && text.Length > 0
            ? [.. text.Split(separator)]
            : null;
    }

    private static byte[] Write(JsonObject root)
    {
        using var ms = new MemoryStream();
        var options = new JsonWriterOptions
        {
            Indented = true,
            IndentCharacter = '\t',
            IndentSize = 1,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        using (var w = new Utf8JsonWriter(ms, options))
        {
            WriteNode(w, root);
        }

        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    private static void WriteNode(Utf8JsonWriter w, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                w.WriteStartObject();
                foreach (KeyValuePair<string, JsonNode?> kv in o.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(kv.Key);
                    WriteNode(w, kv.Value);
                }

                w.WriteEndObject();
                break;
            case JsonArray a:
                w.WriteStartArray();
                foreach (JsonNode? x in a)
                {
                    WriteNode(w, x);
                }

                w.WriteEndArray();
                break;
            case null:
                w.WriteNullValue();
                break;
            default:
                node.WriteTo(w);
                break;
        }
    }
}
