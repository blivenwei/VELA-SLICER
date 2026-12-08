using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SlicerNet.Core.Config;

/// <summary>
/// 读 Snapmaker Orca 2.4 配置的流量列：照 Lix <c>SnapmakerFlowCompat.cpp</c> 翻译。2.4 的 <c>*_flow_support</c> / <c>filament_flow_step_size</c> 改写成变体列，
/// <c>filament_volume_type</c> 并入 <c>nozzle_volume_type</c>，然后删去六个 2.4 键。流量导入报告原版 RC2 不外报，这里不产出。
/// </summary>
public static class SnapmakerFlowCompat
{
    private const string FlowHighFlow = "high_flow";
    private const string FlowStandard = "standard";

    // project_schema_version 不在其中：它不是 2.4 文件的标志，本应用也写它。
    private static readonly string[] SnapmakerFlowKeys =
        ["filament_flow_support", "process_flow_support", "printer_flow_support", "filament_flow_step_size", "filament_volume_type", "filament_grouping_mode"];

    private static readonly Lazy<Dictionary<string, List<string>>> VariantKeys = new(BuildVariantKeys);

    /// <summary>配置里有任一 2.4 流量键〔has_snapmaker_flow_keys〕。</summary>
    public static bool HasFlowKeys(IReadOnlyDictionary<string, ConfigValue> config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return SnapmakerFlowKeys.Any(config.ContainsKey);
    }

    /// <summary>〔normalize_snapmaker_flow_config〕：有 2.4 流量键时改写并返回 true，否则不动、返回 false。</summary>
    public static bool Normalize(Dictionary<string, ConfigValue> config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!HasFlowKeys(config))
        {
            return false;
        }

        // 工程带打印机；用户预设是耗材、工艺或打印机预设之一。
        bool wholeProject = config.ContainsKey("filament_flow_step_size") || config.ContainsKey("filament_volume_type");
        int numFilaments = CountFilaments(config);
        string drive = DriveOf(config, 0);

        // 已写出列名的配置（保留 2.4 键作标记的本应用预设）不改写。
        if (!config.ContainsKey("filament_extruder_variant") || wholeProject)
        {
            NormalizeFilamentColumns(config, numFilaments, drive);
        }

        if (!config.ContainsKey("print_extruder_variant") || wholeProject)
        {
            NormalizeProcessColumns(config, drive);
        }

        if (wholeProject || config.ContainsKey("printer_flow_support"))
        {
            NormalizePrinterColumns(config, wholeProject);
        }

        if (wholeProject)
        {
            ReconcileFlowTypes(config, numFilaments);
        }

        foreach (string key in SnapmakerFlowKeys)
        {
            config.Remove(key);
        }

        return true;
    }

    private static Dictionary<string, List<string>> BuildVariantKeys()
    {
        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["filament"] = [],
            ["print"] = [],
            ["printer"] = [],
            ["printer2"] = [],
        };
        foreach (string key in LixDefaults.AllKeys())
        {
            if (LixDefaults.TryGet(key, out LixDefaults.Entry e) && groups.TryGetValue(e.Load.Variant, out List<string>? list))
            {
                list.Add(key);
            }
        }

        return groups;
    }

    private static IReadOnlyList<string> Items(Dictionary<string, ConfigValue> config, string key) =>
        config.TryGetValue(key, out ConfigValue? v) ? (v.Shape == ValueShape.Vector ? v.Elements : [v.Text]) : [];

    /// <summary>向量键（Lix 中 dynamic_cast 到 ConfigOptionVectorBase 成功）：只认 <see cref="ValueShape.Vector"/>。</summary>
    private static bool TryVector(Dictionary<string, ConfigValue> config, string key, out List<string> values)
    {
        if (config.TryGetValue(key, out ConfigValue? v) && v.Shape == ValueShape.Vector)
        {
            values = [.. v.Elements];
            return true;
        }

        values = [];
        return false;
    }

    private static int Int(string text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;

    private static string Text(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static bool IsHighFlow(string flow) => flow == FlowHighFlow;

    /// <summary>
    /// 〔drive_of〕：变体名的驱动。2.4 的流量类型不含驱动，取打印机第 <paramref name="extruder"/> 个挤出机（get_at：越界取首项）；
    /// 单独的耗材或工艺预设属于直驱打印机。
    /// </summary>
    private static string DriveOf(Dictionary<string, ConfigValue> config, int extruder)
    {
        IReadOnlyList<string> types = Items(config, "extruder_type");
        if (types.Count == 0)
        {
            return "Direct Drive";
        }

        return extruder < types.Count ? types[extruder] : types[0];
    }

    /// <summary>〔variant_name / get_extruder_variant_string〕："Direct Drive Standard"、"Bowden High Flow" 等。</summary>
    private static string VariantName(string drive, string flow) => drive + (IsHighFlow(flow) ? " High Flow" : " Standard");

    /// <summary>〔broadcast_over_columns〕：每个所有者一项的向量按列重复。</summary>
    private static List<string> BroadcastOverColumns(List<string> perOwner, List<int> ownerOfColumn) =>
        ownerOfColumn.Select(owner => perOwner[owner - 1]).ToList();

    private static int CountFilaments(Dictionary<string, ConfigValue> config)
    {
        if (TryVector(config, "filament_flow_step_size", out List<string> steps) && steps.Count > 0)
        {
            return steps.Count;
        }

        foreach (string key in (ReadOnlySpan<string>)["filament_colour", "filament_settings_id"])
        {
            if (TryVector(config, key, out List<string> values) && values.Count > 0)
            {
                return values.Count;
            }
        }

        return 1;
    }

    private static void NormalizeFilamentColumns(Dictionary<string, ConfigValue> config, int numFilaments, string drive)
    {
        if (!TryVector(config, "filament_flow_support", out List<string> support) || support.Count == 0)
        {
            return;
        }

        // 每耗材的列数：工程给出；单独的预设有几项就几列。
        var steps = Enumerable.Repeat(1, numFilaments).ToList();
        if (TryVector(config, "filament_flow_step_size", out List<string> stored) && stored.Count == numFilaments)
        {
            for (int i = 0; i < numFilaments; i++)
            {
                steps[i] = Math.Max(1, Int(stored[i]));
            }
        }
        else if (numFilaments == 1)
        {
            steps[0] = support.Count;
        }

        int numColumns = steps.Sum();
        if (support.Count != numColumns)
        {
            // 原版只记警告，耗材列不改。
            return;
        }

        var ownerOfColumn = new List<int>();
        var variants = new List<string>();
        for (int filament = 0; filament < numFilaments; filament++)
        {
            for (int k = 0; k < steps[filament]; k++)
            {
                ownerOfColumn.Add(filament + 1);
                variants.Add(VariantName(drive, support[variants.Count]));
            }
        }

        if (numColumns != numFilaments)
        {
            foreach (string key in VariantKeys.Value["filament"])
            {
                if (key == "filament_extruder_variant")
                {
                    continue;
                }

                // 2.4 按流量类型存的键已经每列一项。
                if (TryVector(config, key, out List<string> values) && values.Count == numFilaments)
                {
                    config[key] = ConfigValue.Vector(BroadcastOverColumns(values, ownerOfColumn));
                }
            }
        }

        config["filament_extruder_variant"] = ConfigValue.Vector(variants);
        config["filament_self_index"] = ConfigValue.Vector(ownerOfColumn.Select(Text).ToList());
    }

    private static void NormalizeProcessColumns(Dictionary<string, ConfigValue> config, string drive)
    {
        if (!TryVector(config, "process_flow_support", out List<string> support) || support.Count == 0)
        {
            return;
        }

        int numColumns = support.Count;
        var variants = support.Select(flow => VariantName(drive, flow)).ToList();

        // 每列同一个 id：各列只差流量类型，服务每个喷头。
        config["print_extruder_id"] = ConfigValue.Vector(Enumerable.Repeat("1", numColumns).ToList());
        config["print_extruder_variant"] = ConfigValue.Vector(variants);
        foreach (string key in VariantKeys.Value["print"])
        {
            if (TryVector(config, key, out List<string> values) && values.Count > 0 && values.Count != numColumns)
            {
                // 首项即 Standard 的值，同系统预设的补长〔ConfigOptionVector::resize：截短，或复制首项补长〕。
                config[key] = ConfigValue.Vector(values.Count > numColumns ? values.Take(numColumns).ToList()
                    : values.Concat(Enumerable.Repeat(values[0], numColumns - values.Count)).ToList());
            }
        }
    }

    private static int CountHeads(Dictionary<string, ConfigValue> config)
    {
        if (TryVector(config, "nozzle_diameter", out List<string> diameters))
        {
            return diameters.Count;
        }

        int heads = 0;
        foreach (string key in VariantKeys.Value["printer"])
        {
            if (TryVector(config, key, out List<string> values))
            {
                heads = Math.Max(heads, values.Count);
            }
        }

        return heads;
    }

    private static void NormalizePrinterColumns(Dictionary<string, ConfigValue> config, bool wholeProject)
    {
        int numHeads = CountHeads(config);
        if (numHeads == 0)
        {
            return;
        }

        // 读工程前 Preset::normalize() 给没有变体的打印机每头一个 Standard 列。2.4 文件只会是这种布局或没有；其余是本应用写的，不动。
        if (TryVector(config, "extruder_variant_list", out List<string> declared) && declared.Any(v => v.Contains(',', StringComparison.Ordinal)))
        {
            return;
        }

        if (TryVector(config, "printer_extruder_variant", out List<string> columns) && columns.Count != numHeads)
        {
            return;
        }

        List<string> flows = TryVector(config, "printer_flow_support", out List<string> support) && support.Count > 0 ? support : [FlowStandard];

        // 用户预设记的是相对父预设的差异、每头一项：那些是 Standard 列，父预设的其他列由打印机预设的规则补。
        if (!wholeProject)
        {
            flows = [FlowStandard];
        }

        var ids = new List<string>();
        var variants = new List<string>();
        var variantList = new List<string>();
        for (int head = 0; head < numHeads; head++)
        {
            var names = new List<string>();
            foreach (string flow in flows)
            {
                ids.Add(Text(head + 1));
                variants.Add(VariantName(DriveOf(config, head), flow));
                names.Add(variants[^1]);
            }

            variantList.Add(string.Join(',', names));
        }

        int numFlows = flows.Count;
        void Widen(IReadOnlyList<string> keys, int stride)
        {
            foreach (string key in keys)
            {
                if (!TryVector(config, key, out List<string> perHead) || perHead.Count != numHeads * stride)
                {
                    continue;
                }

                var widened = new string[numHeads * numFlows * stride];
                for (int head = 0; head < numHeads; head++)
                {
                    for (int flow = 0; flow < numFlows; flow++)
                    {
                        for (int k = 0; k < stride; k++)
                        {
                            widened[((head * numFlows) + flow) * stride + k] = perHead[(head * stride) + k];
                        }
                    }
                }

                config[key] = ConfigValue.Vector(widened);
            }
        }

        if (numFlows > 1)
        {
            Widen(VariantKeys.Value["printer"], 1);
            Widen(VariantKeys.Value["printer2"], 2);
        }

        config["printer_extruder_id"] = ConfigValue.Vector(ids);
        config["printer_extruder_variant"] = ConfigValue.Vector(variants);
        if (wholeProject)
        {
            config["extruder_variant_list"] = ConfigValue.Vector(variantList);
        }
    }

    /// <summary>
    /// 〔heads_of_filaments〕：每个耗材由哪个喷头（从 0 起）打，同每头一个喷嘴的打印机的换刀次序：手动映射有约束力，
    /// 其余模式耗材 i 由喷头 i 打，超出喷头数的耗材由主挤出机打。
    /// </summary>
    private static List<int> HeadsOfFilaments(Dictionary<string, ConfigValue> config, int numFilaments, int numHeads)
    {
        var heads = new List<int>(numFilaments);
        string mode = config.TryGetValue("filament_map_mode", out ConfigValue? m) ? m.Text : string.Empty;
        bool hasMap = TryVector(config, "filament_map", out List<string> map);
        int master = config.TryGetValue("master_extruder_id", out ConfigValue? me) ? Int(me.Text) : 0;

        // fmmManual 及其后（Manual、Nozzle Manual）。
        bool binding = mode is "Manual" or "Nozzle Manual" && hasMap && map.Count == numFilaments;
        int fallback = master >= 1 && master <= numHeads ? master - 1 : 0;
        for (int filament = 0; filament < numFilaments; filament++)
        {
            int head = filament < numHeads ? filament : fallback;
            if (binding)
            {
                int wanted = Int(map[filament]);
                if (wanted >= 1 && wanted <= numHeads)
                {
                    head = wanted - 1;
                }
            }

            heads.Add(head);
        }

        return heads;
    }

    private static void ReconcileFlowTypes(Dictionary<string, ConfigValue> config, int numFilaments)
    {
        if (!TryVector(config, "filament_volume_type", out List<string> filamentTypes) || !TryVector(config, "nozzle_volume_type", out List<string> headTypes) || headTypes.Count == 0)
        {
            return;
        }

        int numHeads = headTypes.Count;
        List<int> heads = HeadsOfFilaments(config, numFilaments, numHeads);
        bool changed = false;
        for (int head = 0; head < numHeads; head++)
        {
            var printed = new List<int>();
            for (int filament = 0; filament < numFilaments && filament < filamentTypes.Count; filament++)
            {
                if (heads[filament] == head)
                {
                    printed.Add(filament);
                }
            }

            if (printed.Count == 0)
            {
                continue;
            }

            bool headHighFlow = headTypes[head] == "High Flow";
            bool firstHighFlow = IsHighFlow(filamentTypes[printed[0]]);
            bool agree = printed.All(f => IsHighFlow(filamentTypes[f]) == firstHighFlow);

            // 一致时喷头随耗材；不一致时喷头不变，原版只把不合的耗材记入报告。
            if (agree && firstHighFlow != headHighFlow)
            {
                headTypes[head] = firstHighFlow ? "High Flow" : "Standard";
                changed = true;
            }
        }

        if (changed)
        {
            config["nozzle_volume_type"] = ConfigValue.Vector(headTypes);
        }
    }
}
