using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Validation.FileStructure;

/// <summary>
/// 校验器自己的"耗材槽位 → 逐耗材视图"折叠（X-STRUCTURE.17）。与写出器、配置模块完全独立（不引用其代码），以免共模错误。
/// <list type="number">
/// <item>耗材数 N = <c>filament_type</c>（<c>;</c> 分隔）的元素个数；<c>filament_map</c> 必须恰有 N 个元素，给出耗材 i 所在的头（从 1 起）。</item>
/// <item>槽位身份取自 <c>filament_self_index</c>（槽位 s 所属耗材，从 1 起）与 <c>filament_extruder_variant</c>（槽位 s 的变体名），二者等长 M。</item>
/// <item>头 e 所选变体：挤出类型 <c>extruder_type[e]</c>（1 个元素对全部头有效）× 流量类型（<c>nozzle_volume_type</c>，1 个元素对全部头有效；
/// 缺省时 <c>default_nozzle_volume_type[e]</c>）按表查变体名。只认"支持"的两行：Direct Drive × Standard →
/// <c>Direct Drive Standard</c>，Direct Drive × High Flow → <c>Direct Drive High Flow</c>（照原版放开）；
/// 其余（其他流量类型、其他挤出类型）判为无法确定。打印机类为布局 B（有 <c>printer_extruder_id</c>）且有
/// <c>extruder_variant_list</c> 时，所选变体还必须出现在 <c>extruder_variant_list[e]</c> 中。</item>
/// <item>耗材 i 取（i，所在头所选变体）的槽位。规格允许"耗材没有该变体时取第一个槽位"（记 W-CFG-ASSUMED）；
/// 作为安全关，本实现不采用这一推定，判为无法确定（fail-closed）。</item>
/// <item>槽位键的值：1 个元素对全部槽位有效；M 个元素时取所选槽位的元素（元素文本照原文，含 <c>nil</c>）；其他个数判为无法确定。</item>
/// </list>
/// 任何一步无法确定都返回错误，由 X-STRUCTURE.17 拦截（fail-closed）。
/// </summary>
public static class FilamentSlotFold
{
    /// <summary>
    /// <c>rules.commands.per_filament_keys</c> 中属"按耗材 × 流量列（布局 A）/ 耗材 × 变体槽位（布局 B）"的键。
    /// 其余几个（<c>filament_diameter</c>、<c>nozzle_temperature_range_low/high</c>、<c>filament_map</c>）为每耗材 1 元，不折叠。
    /// </summary>
    public static readonly string[] SlotKeys =
    [
        "filament_max_volumetric_speed",
        "filament_retract_length_toolchange",
        "filament_retraction_length",
    ];

    private const string SupportedExtruderType = "Direct Drive";

    /// <summary>
    /// 表中"支持"的行：Direct Drive 下流量类型 → 打印机类所读的变体（布局 B 时须出现在 <c>extruder_variant_list</c> 中）。TPU / E3D / Extra High Flow
    /// 在 U1 表中没有自己的列，照原版读打印机的 Standard 槽〔Lix 3bd21e04 PrintConfig.cpp〕；耗材槽另按真实变体名匹配，见 TryFold。
    /// </summary>
    private static string? VariantOf(string flow) => flow switch
    {
        "Standard" or "TPU High Flow" or "E3D High Flow" or "Extra High Flow" => "Direct Drive Standard",
        "High Flow" => "Direct Drive High Flow",
        _ => null,
    };

    /// <summary>
    /// 把 <paramref name="config"/> 中的槽位键 <paramref name="slotKeys"/>（缺省的键跳过）折成每耗材 1 元的向量。
    /// 成功时返回各键的逐耗材值文本（元素以 <c>,</c> 连接）与每个耗材所选的槽位；失败时返回 false 与原因。
    /// </summary>
    /// <param name="headCountDefault">无 <c>nozzle_diameter</c> 时的头数（<c>machine.head_count_default</c>）。</param>
    public static bool TryFold(ConfigValues config, IReadOnlyList<string> slotKeys, out Dictionary<string, string> folded, out int[] chosenSlots, out string error, int headCountDefault = 4)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(slotKeys);
        folded = new Dictionary<string, string>(StringComparer.Ordinal);
        chosenSlots = [];
        if (!config.TryGet("filament_type", out string typeText))
        {
            return Fail("filament_type missing, filament count unknown", out error);
        }

        int n = StringVector(typeText).Count;
        if (!TryInts(config, "filament_map", out int[] map) || map.Length != n)
        {
            return Fail("filament_map missing, unparsable, or its element count differs from the filament count " + Int(n), out error);
        }

        if (!TryInts(config, "filament_self_index", out int[] self))
        {
            return Fail("filament_self_index unparsable", out error);
        }

        if (!config.TryGet("filament_extruder_variant", out string variantText))
        {
            return Fail("filament_extruder_variant missing, slot variants unknown", out error);
        }

        var variants = StringVector(variantText);
        int m = self.Length;
        if (variants.Count != m)
        {
            return Fail("filament_extruder_variant has " + Int(variants.Count) + " elements, filament_self_index has " + Int(m), out error);
        }

        foreach (int i in self)
        {
            if (i < 1 || i > n)
            {
                return Fail("filament number " + Int(i) + " in filament_self_index is outside 1…" + Int(n), out error);
            }
        }

        if (!config.TryGet("extruder_type", out string extruderTypeText))
        {
            return Fail("extruder_type missing, the variant of each head cannot be determined from table 3-1", out error);
        }

        var extruderTypes = EnumVector(extruderTypeText);
        IReadOnlyList<string>? flows = config.TryGet("nozzle_volume_type", out string nvt) ? EnumVector(nvt)
            : config.TryGet("default_nozzle_volume_type", out string dnvt) ? EnumVector(dnvt) : null;
        if (flows is null)
        {
            return Fail("nozzle_volume_type and default_nozzle_volume_type missing, flow type unknown", out error);
        }

        // filament_map 的头号不得超过头数。
        int heads = HeadCount(config, headCountDefault);

        // 打印机类为布局 B（有 printer_extruder_id）时，头 e 所选变体取自 extruder_variant_list[e]；缺该键即无法确定。
        bool printerLayoutB = config.Contains("printer_extruder_id");
        IReadOnlyList<string>? variantLists = config.TryGet("extruder_variant_list", out string evl) ? StringVector(evl) : null;
        if (printerLayoutB && variantLists is null)
        {
            return Fail("the printer section uses the slot layout (printer_extruder_id present) but extruder_variant_list is missing, so the variant chosen for each head cannot be determined", out error);
        }

        chosenSlots = new int[n];
        for (int i = 1; i <= n; i++)
        {
            int e = map[i - 1] - 1;
            if (e < 0 || e >= heads)
            {
                return Fail("head " + Int(e + 1) + " of filament " + Int(i) + " in filament_map is outside 1…" + Int(heads), out error);
            }

            if (!TryPerHead(extruderTypes, e, out string extruderType) || !TryPerHead(flows, e, out string flow))
            {
                return Fail("extruder_type or flow type of head " + Int(e + 1) + " missing", out error);
            }

            string? variant = VariantOf(flow);
            if (!string.Equals(extruderType, SupportedExtruderType, StringComparison.Ordinal) || variant is null)
            {
                return Fail("head " + Int(e + 1) + " is " + extruderType + " × " + flow + ": table 3-1 has no variant supported by M4", out error);
            }

            if (printerLayoutB && variantLists is not null)
            {
                // 布局 B 中 extruder_variant_list 与头数等长（单元素对全部头有效）。
                // TPU / E3D / Extra High Flow：打印机表有该变体自己的槽就读它，没有才读 Standard 槽（与配置展开 PrinterSlot 同规则〔Lix 3bd21e04 PrintConfig.cpp〕），
                // 所以两者有其一即可。
                string exactVariant = SupportedExtruderType + " " + flow;
                bool exactFlow = string.Equals(variant, exactVariant, StringComparison.Ordinal);
                if (!TryPerHead(variantLists, e, out string list)
                    || (Array.IndexOf(list.Split(','), variant) < 0 && (exactFlow || Array.IndexOf(list.Split(','), exactVariant) < 0)))
                {
                    return Fail("extruder_variant_list of head " + Int(e + 1) + " has no " + variant, out error);
                }
            }

            // 耗材槽按头的真实变体名匹配（TPU / E3D / Extra High Flow 为"Direct Drive " + 流量类型）；这三种 U1 耗材通常没有自己的槽，
            // 照原版退回该耗材的第一个槽〔Lix 3bd21e04 PrintConfig.cpp〕，与配置展开、写出器同一规则。
            // Standard / High Flow 仍不采用第一个槽的推定（fail-closed，见类注释第 4 条）。
            bool fallsBackToFirst = !string.Equals(flow, "Standard", StringComparison.Ordinal) && !string.Equals(flow, "High Flow", StringComparison.Ordinal);
            string filamentVariant = fallsBackToFirst ? SupportedExtruderType + " " + flow : variant;
            int slot = -1;
            int firstSlot = -1;
            for (int s = 0; s < m; s++)
            {
                if (self[s] == i && firstSlot < 0)
                {
                    firstSlot = s;
                }

                if (self[s] == i && string.Equals(variants[s], filamentVariant, StringComparison.Ordinal))
                {
                    if (slot >= 0)
                    {
                        return Fail("filament " + Int(i) + " has duplicate " + filamentVariant + " slots", out error);
                    }

                    slot = s;
                }
            }

            if (slot < 0 && fallsBackToFirst)
            {
                slot = firstSlot;
            }

            if (slot < 0)
            {
                return Fail("filament " + Int(i) + " has no " + filamentVariant + " slot", out error);
            }

            chosenSlots[i - 1] = slot;
        }

        foreach (string key in slotKeys)
        {
            if (!config.TryGet(key, out string text))
            {
                continue;
            }

            string[] parts = text.Split(',');
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++)
            {
                string v;
                if (parts.Length == 1)
                {
                    v = parts[0];
                }
                else if (parts.Length == m)
                {
                    v = parts[chosenSlots[i]];
                }
                else
                {
                    return Fail("slot key " + key + " has " + Int(parts.Length) + " elements, neither 1 nor the slot count " + Int(m), out error);
                }

                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(v.Trim());
            }

            folded[key] = sb.ToString();
        }

        error = string.Empty;
        return true;
    }

    /// <summary>字符串向量：以引号外的 <c>;</c> 分隔，元素两侧的引号去掉。</summary>
    public static IReadOnlyList<string> StringVector(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var list = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        foreach (char c in text)
        {
            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (c == ';' && !quoted)
            {
                list.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }

            sb.Append(c);
        }

        list.Add(sb.ToString().Trim());
        return list;
    }

    private static string[] EnumVector(string text)
    {
        var parts = text.Split(',');
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i].Trim();
        }

        return parts;
    }

    private static bool TryPerHead(IReadOnlyList<string> v, int head, out string value)
    {
        if (v.Count == 1)
        {
            value = v[0];
            return value.Length > 0;
        }

        value = head < v.Count ? v[head] : string.Empty;
        return value.Length > 0;
    }

    /// <summary>头数 = <c>nozzle_diameter</c> 的元素个数；没有配置或缺该键时取 <paramref name="headCountDefault"/>（<c>machine.head_count_default</c>）。</summary>
    public static int HeadCount(ConfigValues? config, int headCountDefault) =>
        config is not null && config.TryGet("nozzle_diameter", out string nd) && nd.Trim().Length > 0 ? nd.Split(',').Length : headCountDefault;

    private static bool TryInts(ConfigValues config, string key, out int[] values)
    {
        values = [];
        if (!config.TryGet(key, out string text) || text.Trim().Length == 0)
        {
            return false;
        }

        var parts = text.Split(',');
        values = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string Int(int v) => v.ToString(CultureInfo.InvariantCulture);

    private static bool Fail(string why, out string error)
    {
        error = why;
        return false;
    }
}
