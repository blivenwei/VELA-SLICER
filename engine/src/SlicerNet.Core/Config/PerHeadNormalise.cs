using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>
/// The original's normalisation of a process configuration's per-variant layout〔Lix `PerHeadProcess.cpp` `normalise`〕, as the original CLI
/// calls it with the system preset as parent and no printer: value keys wider than the layout are cut to it, narrower ones widened by the
/// column walk; a per-head layout without shared columns under a narrow parent takes them from the parent; line widths that differ between
/// flow columns take the Standard column; the override marker is tidied, and a wide layout without marked keys is narrowed.
/// Works on value texts; elements are compared as the original compares serialized elements (numbers by value).
/// </summary>
internal static class PerHeadNormalise
{
    private const string IdKey = "print_extruder_id";
    private const string VariantKey = "print_extruder_variant";
    private const string OverrideKey = "print_extruder_override";
    private const string NozzleKey = "print_extruder_value_nozzle";

    /// <summary>Line widths do not depend on the flow type〔Lix `PerHeadProcess.cpp`〕.</summary>
    private static readonly string[] FlowIndependentKeys =
    [
        "line_width", "initial_layer_line_width", "outer_wall_line_width", "inner_wall_line_width", "top_surface_line_width",
        "sparse_infill_line_width", "internal_solid_infill_line_width", "support_line_width", "bridge_line_width",
    ];

    /// <summary>Value keys that cannot be set per head〔Lix `PerHeadProcess.cpp`〕.</summary>
    private static readonly string[] UniformKeys = ["enable_overhang_speed", "slowdown_for_curled_perimeters", "small_perimeter_threshold"];

    private static readonly string[] StandardVariants = ["Direct Drive Standard", "Bowden Standard"];

    private static List<string>? valueKeys;

    private sealed record Layout(List<int> Ids, List<string> Variants)
    {
        public int Size => Variants.Count;
    }

    /// <summary>`normalise(config, parent, nullptr)`; <paramref name="parent"/> may be null.</summary>
    public static void Apply(Dictionary<string, ConfigValue> config, Dictionary<string, ConfigValue>? parent)
    {
        Layout layout = LayoutOf(config);
        if (layout.Size == 0)
        {
            return;
        }

        // 值键比布局宽：没有打印机可重建布局（命令行传 nullptr），截到布局宽度。
        foreach (string key in ValueKeys())
        {
            if (Vec(config, key) is { } el && el.Count > layout.Size)
            {
                config[key] = ConfigValue.Vector(el.GetRange(0, layout.Size));
            }
        }

        // 值键比布局窄：按所在布局走列补宽。
        Layout parentLayout = parent is null ? new Layout([], []) : LayoutOf(parent);
        foreach (string key in ValueKeys())
        {
            if (Vec(config, key) is not { Count: > 0 } el || el.Count >= layout.Size)
            {
                continue;
            }

            Layout from;
            if (el.Count == parentLayout.Size)
            {
                from = parentLayout;
            }
            else if (el.Count == SharedVariants(config).Count)
            {
                List<string> sv = SharedVariants(config);
                from = new Layout(Repeat(1, sv.Count), sv);
            }
            else
            {
                from = new Layout(Repeat(1, el.Count), RepeatText(layout.Variants[0], el.Count));
            }

            var out_ = new List<string>(layout.Size);
            for (int t = 0; t < layout.Size; t++)
            {
                int s = SourceColumnFor(from, layout.Ids[t], layout.Variants[t]);
                out_.Add(el[s < el.Count ? s : 0]);
            }

            config[key] = ConfigValue.Vector(out_);
        }

        MarkerOption(config, layout.Size);

        // 按头布局、没有共享列、父预设是窄布局：共享列取自父预设，标记取各头列与父预设同流量列不同的键。
        if (!IsWide(config) && IdsNameHeads(layout.Ids) && parent is not null && parentLayout.Size > 0 && !IdsNameHeads(parentLayout.Ids))
        {
            var target = new Layout([], []);
            foreach (string v in SharedVariants(parent))
            {
                target.Ids.Add(0);
                target.Variants.Add(v);
            }

            int sharedCount = target.Size;
            for (int c = 0; c < layout.Size; c++)
            {
                target.Ids.Add(layout.Ids[c]);
                target.Variants.Add(layout.Variants[c]);
            }

            Relayout(config, target);
            foreach (string key in ValueKeys())
            {
                if (Vec(config, key) is not { } option || Vec(parent, key) is not { Count: > 0 } theirs)
                {
                    continue;
                }

                for (int t = 0; t < sharedCount; t++)
                {
                    CopyColumn(option, theirs, t, SourceColumnFor(parentLayout, 1, target.Variants[t]));
                }

                config[key] = ConfigValue.Vector(option);
            }

            layout = LayoutOf(config);
            for (int column = sharedCount; column < layout.Size; column++)
            {
                var keys = new SortedSet<string>(StringComparer.Ordinal);
                int shared = SharedColumnOfVariant(layout, layout.Variants[column]);
                foreach (string key in HeadEditableKeys())
                {
                    if (Vec(config, key) is { } option && shared >= 0 && !ProjectPresetLoad.SameSerialized(key, Element(option, column), Element(option, shared)))
                    {
                        keys.Add(key);
                    }
                }

                WriteMarker(config, column, keys);
            }
        }

        // 线宽与流量无关：同一头的各流量列（或各共享列）不同时取 Standard 列。
        foreach (string key in FlowIndependentKeys)
        {
            if (Vec(config, key) is not { } option || option.Count < layout.Size)
            {
                continue;
            }

            var shared = new List<int>();
            for (int c = 0; c < layout.Size; c++)
            {
                if (IsWide(config) ? layout.Ids[c] == 0 : !IdsNameHeads(layout.Ids))
                {
                    shared.Add(c);
                }
            }

            Equalise(key, option, layout, shared);
            foreach (int head in DistinctHeads(layout))
            {
                Equalise(key, option, layout, HeadColumns(config, head));
            }

            config[key] = ConfigValue.Vector(option);
        }

        // 标记清理：只留可按头设置的键，共享列不带标记；头上标记的键在该头各列取第一个标记列的值。
        for (int column = 0; column < layout.Size; column++)
        {
            SortedSet<string> keys = MarkerKeys(config, column);
            var kept = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                if (layout.Ids[column] != 0 && Array.IndexOf(UniformKeys, key) < 0 && ValueKeys().Contains(key))
                {
                    kept.Add(key);
                }
            }

            if (!kept.SetEquals(keys))
            {
                WriteMarker(config, column, kept);
            }
        }

        foreach (int head in DistinctHeads(layout))
        {
            List<int> columns = HeadColumns(config, head);
            foreach (string key in HeadOverrideKeys(config, head))
            {
                int first = -1;
                foreach (int column in columns)
                {
                    if (MarkerKeys(config, column).Contains(key))
                    {
                        first = column;
                        break;
                    }
                }

                if (first >= 0)
                {
                    SetHeadValue(config, head, key, first);
                }
            }
        }

        // I1：有标记的键时才是宽布局。
        if (IsWide(config) && !MarkerNamesAny(config))
        {
            Narrow(config);
        }
        else if (!IsWide(config) && MarkerNamesAny(config))
        {
            config[OverrideKey] = ConfigValue.Vector(RepeatText(string.Empty, layout.Size));
        }

        TidyStamps(config);
    }

    /// <summary>按头设值：<paramref name="config"/> 先 <c>widen</c> 成宽布局〔Lix PerHeadProcess.cpp〕，第 <paramref name="head"/> 头（从 0 起）的
    /// <paramref name="key"/> 写入 <paramref name="value"/>：先写同变体的那一列（没有时该头第一列），再 <c>set_head_value</c> 抄到该头各列并标记。该头没有列时返回
    /// false。</summary>
    internal static bool SetHeadValue(Dictionary<string, ConfigValue> config, Dictionary<string, ConfigValue> printer, int head, string key, string variant, string value)
    {
        if (!IsWide(config))
        {
            Relayout(config, WideLayout(config, printer));
        }

        List<int> columns = HeadColumns(config, head);
        if (columns.Count == 0 || Vec(config, key) is not { } option)
        {
            return false;
        }

        Layout layout = LayoutOf(config);
        int written = columns[0];
        foreach (int c in columns)
        {
            if (layout.Variants[c] == variant)
            {
                written = c;
                break;
            }
        }

        CopyColumn(option, [value], written, 0);
        config[key] = ConfigValue.Vector(option);
        SetHeadValue(config, head, key, written);
        return true;
    }

    /// <summary>一个按工艺列给出的值存成头值布局（用户预设保存的 <c>headEdits</c>；行为对照 RC2 <c>store_per_head</c>）：先按变体分组并定出各组的共享值（<see
    /// cref="GroupByFlow"/>），<paramref name="saved"/> 按打印机列 widen 后逐组写入（<see cref="StoreFlowGroup"/>）。<paramref name="owners"/> 与
    /// <paramref name="variants"/> 是 <paramref name="items"/> 各列的头号（从 1 起）与变体。不能存时返回原因。</summary>
    internal static string? StorePerHead(Dictionary<string, ConfigValue> saved, IReadOnlyList<string> items, string key,
        IReadOnlyList<string> owners, IReadOnlyList<string> variants, Dictionary<string, ConfigValue> printer)
    {
        if (items.Count != variants.Count)
        {
            return key + ": " + Num(items.Count) + " values given; expected one per process column (" + Num(variants.Count) + ")";
        }

        if (!IsHeadEditable(key))
        {
            return key + ": the heads have different values, but this setting is the same for every tool head";
        }

        List<FlowGroup> groups = GroupByFlow(items, owners, variants);
        if (!IsWide(saved))
        {
            Relayout(saved, WideLayout(saved, printer));
        }

        Layout layout = LayoutOf(saved);
        if (Vec(saved, key) is not { } target || target.Count != layout.Size)
        {
            return key + ": the stored process layout has no column per head";
        }

        List<string> nozzles = Vec(printer, "nozzle_diameter") ?? [];
        foreach (FlowGroup group in groups)
        {
            if (StoreFlowGroup(saved, key, layout, group, nozzles) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }

    /// <summary>一个变体的各列：每列的列号、头（从 0 起，列不属于任何头时 −1）与值；<see cref="Shared"/> 是组里出现最多的值（同数取先出现的）。</summary>
    private sealed record FlowGroup(string Variant, string Shared, List<(int Column, int Head, string Value)> Members);

    /// <summary>各列按变体分组，组按变体名序。</summary>
    private static List<FlowGroup> GroupByFlow(IReadOnlyList<string> items, IReadOnlyList<string> owners, IReadOnlyList<string> variants)
    {
        var byVariant = new SortedDictionary<string, List<(int Column, int Head, string Value)>>(StringComparer.Ordinal);
        for (int column = 0; column < items.Count; column++)
        {
            if (!byVariant.TryGetValue(variants[column], out List<(int Column, int Head, string Value)>? members))
            {
                byVariant[variants[column]] = members = [];
            }

            int head = int.TryParse(owners[column], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int id) ? id - 1 : -1;
            members.Add((column, head, items[column]));
        }

        var groups = new List<FlowGroup>(byVariant.Count);
        foreach ((string variant, List<(int Column, int Head, string Value)> members) in byVariant)
        {
            var tally = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach ((_, _, string value) in members)
            {
                tally[value] = tally.GetValueOrDefault(value) + 1;
            }

            string shared = members[0].Value;
            foreach ((_, _, string value) in members)
            {
                if (tally[value] > tally[shared])
                {
                    shared = value;
                }
            }

            groups.Add(new FlowGroup(variant, shared, members));
        }

        return groups;
    }

    /// <summary>
    /// 一组写入宽布局：共享值进该变体的共享列；与共享值不同的头写进自己同变体的列（没有时该头第一列）、标记并打尺寸戳，
    /// 与共享值相同而标记了该键的头清掉头值；最后共享值抄到未标记的头列。
    /// </summary>
    private static string? StoreFlowGroup(Dictionary<string, ConfigValue> saved, string key, Layout layout, FlowGroup group, List<string> nozzles)
    {
        int shared = -1;
        for (int c = 0; c < layout.Size && shared < 0; c++)
        {
            shared = layout.Ids[c] == 0 && layout.Variants[c] == group.Variant ? c : -1;
        }

        if (shared < 0)
        {
            return key + ": the stored process has no shared column for " + group.Variant;
        }

        WriteItem(saved, key, shared, group.Shared);
        foreach ((int column, int head, string value) in group.Members)
        {
            if (head < 0)
            {
                return key + ": process column " + Num(column) + " names no tool head";
            }

            if (value == group.Shared)
            {
                if (HeadOverrideKeys(saved, head).Contains(key))
                {
                    ClearHeadValue(saved, head, key);
                }

                continue;
            }

            List<int> own = HeadColumns(saved, head);
            if (own.Count == 0)
            {
                return key + ": the stored process has no column for tool head " + Num(head + 1);
            }

            int at = own.FindIndex(c => layout.Variants[c] == group.Variant);
            int written = own[at < 0 ? 0 : at];
            WriteItem(saved, key, written, value);
            SetHeadValue(saved, head, key, written);
            StampHead(saved, head, head < nozzles.Count ? Microns(nozzles[head]) : 0);
        }

        SetSharedValue(saved, key, IsHighFlow(group.Variant));
        return null;
    }

    private static void WriteItem(Dictionary<string, ConfigValue> config, string key, int column, string value)
    {
        List<string> option = Vec(config, key)!;
        option[column] = value;
        config[key] = ConfigValue.Vector(option);
    }

    /// <summary>〔Lix PerHeadProcess.cpp <c>reference_in_layout_of</c>〕：<paramref name="child"/> 是比 <paramref name="reference"/>
    /// 宽的宽布局时，<paramref name="reference"/> 的副本按 <paramref name="child"/> 的布局重排；否则 <paramref name="reference"/> 本身。</summary>
    internal static Dictionary<string, ConfigValue> ReferenceInLayoutOf(Dictionary<string, ConfigValue> child, Dictionary<string, ConfigValue> reference)
    {
        if (!IsWide(child) || LayoutOf(child).Size <= LayoutOf(reference).Size)
        {
            return reference;
        }

        var storage = new Dictionary<string, ConfigValue>(reference, StringComparer.Ordinal);
        Relayout(storage, LayoutOf(child));
        return storage;
    }

    /// <summary>The layout has shared (id 0) columns: values set per head〔Lix <c>is_wide</c>〕.</summary>
    internal static bool Wide(Dictionary<string, ConfigValue> config) => IsWide(config);

    /// <summary>〔Lix <c>is_marked</c>〕</summary>
    internal static bool IsMarked(Dictionary<string, ConfigValue> config, int column, string key) => MarkerKeys(config, column).Contains(key);

    /// <summary>A key that can take a value of its own per tool head〔Lix <c>head_editable_keys</c>〕.</summary>
    internal static bool IsHeadEditable(string key)
    {
        foreach (string k in HeadEditableKeys())
        {
            if (k == key)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>〔Lix PerHeadProcess.cpp <c>clear_head_value</c>〕：该头各列取同变体共享列的值，键从标记中去掉。</summary>
    private static void ClearHeadValue(Dictionary<string, ConfigValue> config, int head, string key)
    {
        Layout layout = LayoutOf(config);
        List<string>? option = Vec(config, key);
        foreach (int column in HeadColumns(config, head))
        {
            int shared = SharedColumnOfVariant(layout, layout.Variants[column]);
            if (option is not null && shared >= 0)
            {
                CopyColumn(option, option, column, shared);
                config[key] = ConfigValue.Vector(option);
            }

            SortedSet<string> keys = MarkerKeys(config, column);
            keys.Remove(key);
            WriteMarker(config, column, keys);
        }

        TidyStamps(config);
    }

    /// <summary>〔Lix PerHeadProcess.cpp <c>set_shared_value</c>〕：写过的该流量共享列抄到同流量（只有一个共享列时所有）未标记该键的头列；线宽与流量无关，抄到其余共享列与所有未标记的头列。</summary>
    private static void SetSharedValue(Dictionary<string, ConfigValue> config, string key, bool highFlow)
    {
        if (!IsWide(config) || Vec(config, key) is not { } option)
        {
            return;
        }

        Layout layout = LayoutOf(config);
        // 宽布局总有共享列：该流量的第一个共享列，没有时第一个共享列。
        int source = -1;
        for (int c = 0; c < layout.Size; c++)
        {
            if (layout.Ids[c] != 0)
            {
                continue;
            }

            if (NamesFlow(layout.Variants[c], highFlow))
            {
                source = c;
                break;
            }

            if (source < 0)
            {
                source = c;
            }
        }

        bool single = SharedVariants(config).Count == 1;
        bool flowIndependent = Array.IndexOf(FlowIndependentKeys, key) >= 0;
        for (int column = 0; column < layout.Size; column++)
        {
            if (column == source)
            {
                continue;
            }

            if (layout.Ids[column] == 0)
            {
                if (flowIndependent)
                {
                    CopyColumn(option, option, column, source);
                }

                continue;
            }

            if ((!single && !flowIndependent && layout.Variants[column] != layout.Variants[source]) || IsMarked(config, column, key))
            {
                continue;
            }

            CopyColumn(option, option, column, source);
        }

        config[key] = ConfigValue.Vector(option);
    }

    private static bool IsHighFlow(string variant) => NamesFlow(variant, highFlow: true);

    // 〔Lix variant_names_type〕：两种驱动之一配该流量（Hybrid 按 Standard）。
    private static bool NamesFlow(string variant, bool highFlow) =>
        highFlow ? variant is "Direct Drive High Flow" or "Bowden High Flow" : Array.IndexOf(StandardVariants, variant) >= 0;

    // 原版 nozzle_of：喷嘴直径的微米数（lround，正数）。
    private static int Microns(string text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double mm) && mm > 0 ? (int)Math.Floor((mm * 1000) + 0.5) : 0;

    private static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>〔Lix PerHeadProcess.cpp <c>stamp_head</c>、<c>write_stamp</c>〕：该头有标记的键时，尺寸戳记为 <paramref name="microns"/>（喷嘴直径的微米数），否则只整理尺寸戳。</summary>
    internal static void StampHead(Dictionary<string, ConfigValue> config, int head, int microns)
    {
        if (HeadOverrideKeys(config, head).Count == 0 || microns <= 0)
        {
            TidyStamps(config);
            return;
        }

        List<string> stamps = Vec(config, NozzleKey) ?? [];
        while (stamps.Count <= head)
        {
            stamps.Add(string.Empty);
        }

        stamps[head] = microns.ToString(System.Globalization.CultureInfo.InvariantCulture);
        config[NozzleKey] = ConfigValue.Vector(stamps);
        TidyStamps(config);
    }

    /// <summary>〔Lix PerHeadProcess.cpp <c>stamp_unknown</c>〕：有标记的键而没有尺寸戳的头，按 <paramref
    /// name="nozzleMicrons"/>（各头喷嘴直径的微米数，工程自己的喷嘴）打戳。有头打了戳时返回 true。</summary>
    internal static bool StampUnknown(Dictionary<string, ConfigValue> config, IReadOnlyList<int> nozzleMicrons)
    {
        bool changed = false;
        foreach (int head in DistinctHeads(LayoutOf(config)))
        {
            int nozzle = head < nozzleMicrons.Count ? nozzleMicrons[head] : 0;
            if (HeadOverrideKeys(config, head).Count > 0 && StampOf(config, head) <= 0 && nozzle > 0)
            {
                StampHead(config, head, nozzle);
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>〔Lix PerHeadProcess.cpp <c>drop_inactive</c>〕：尺寸戳与当前喷嘴（<paramref
    /// name="nozzleMicrons"/>）不同的头，标过的键改回同变体的共享列、去掉标记；宽布局清完没有标记时收窄。有头被清时返回 true。</summary>
    internal static bool DropInactive(Dictionary<string, ConfigValue> config, IReadOnlyList<int> nozzleMicrons)
    {
        if (Vec(config, NozzleKey) is not { Count: > 0 })
        {
            return false;
        }

        bool changed = false;
        foreach (int head in DistinctHeads(LayoutOf(config)))
        {
            int stamp = StampOf(config, head);
            int nozzle = head < nozzleMicrons.Count ? nozzleMicrons[head] : 0;
            if (HeadOverrideKeys(config, head).Count == 0 || stamp <= 0 || nozzle <= 0 || nozzle == stamp)
            {
                continue;
            }

            foreach (string key in HeadOverrideKeys(config, head))
            {
                Layout layout = LayoutOf(config);
                List<string>? option = Vec(config, key);
                foreach (int column in HeadColumns(config, head))
                {
                    int shared = SharedColumnOfVariant(layout, layout.Variants[column]);
                    if (option is not null && shared >= 0)
                    {
                        CopyColumn(option, option, column, shared);
                    }

                    SortedSet<string> keys = MarkerKeys(config, column);
                    keys.Remove(key);
                    WriteMarker(config, column, keys);
                }

                if (option is not null)
                {
                    config[key] = ConfigValue.Vector(option);
                }
            }

            TidyStamps(config);
            changed = true;
        }

        if (changed && IsWide(config) && !MarkerNamesAny(config))
        {
            Narrow(config);
        }

        return changed;
    }

    /// <summary>去掉头值：宽布局时只留共享列〔Lix PerHeadProcess.cpp <c>narrow</c>〕，即所选工艺本身（不含用户在个别头上设的值）。读工程后的会话以此为"没改"的基准，再存时头值仍按头存。</summary>
    internal static void StripHeadValues(Dictionary<string, ConfigValue> config)
    {
        if (IsWide(config))
        {
            Narrow(config);
        }
    }

    private static int StampOf(Dictionary<string, ConfigValue> config, int head) =>
        Vec(config, NozzleKey) is { } stamps && head < stamps.Count
            && int.TryParse(stamps[head], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int v) ? Math.Max(0, v) : 0;

    /// <summary>
    /// 〔Lix PerHeadProcess.cpp <c>wide_layout</c>〕：<paramref name="sharedFrom"/> 的共享变体各一列（id 0），后接打印机的列：
    /// <c>printer_extruder_id/variant</c>（长度一致、不短于头数、多头与否与喷嘴数一致）；否则 <c>extruder_variant_list</c> 每头逗号分隔的变体
    /// （比共享列多时）；否则每头一列 Direct Drive Standard。
    /// </summary>
    private static Layout WideLayout(Dictionary<string, ConfigValue> sharedFrom, Dictionary<string, ConfigValue> printer)
    {
        var out_ = new Layout([], []);
        foreach (string v in SharedVariants(sharedFrom))
        {
            out_.Ids.Add(0);
            out_.Variants.Add(v);
        }

        int shared = out_.Size;
        int heads = Vec(printer, "nozzle_diameter")?.Count ?? 0;
        List<string>? ids = Vec(printer, "printer_extruder_id");
        List<string>? variants = Vec(printer, "printer_extruder_variant");
        if (ids is { Count: > 0 } && variants is not null && ids.Count == variants.Count && (heads == 0 || ids.Count >= heads))
        {
            List<int> parsed = ids.ConvertAll(t => int.TryParse(t, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int v) ? v : 0);
            if (IdsNameHeads(parsed) == (heads > 1))
            {
                out_.Ids.AddRange(parsed);
                out_.Variants.AddRange(variants);
                return out_;
            }
        }

        if (Vec(printer, "extruder_variant_list") is { } list && list.Count == heads && heads > 0)
        {
            for (int head = 0; head < heads; head++)
            {
                foreach (string token in list[head].Split(','))
                {
                    string t = token.Trim();
                    if (t.Length > 0)
                    {
                        out_.Ids.Add(head + 1);
                        out_.Variants.Add(t);
                    }
                }
            }

            if (out_.Size > shared)
            {
                return out_;
            }

            out_.Ids.RemoveRange(shared, out_.Size - shared);
            out_.Variants.RemoveRange(shared, out_.Variants.Count - shared);
        }

        for (int head = 0; head < heads; head++)
        {
            out_.Ids.Add(head + 1);
            out_.Variants.Add("Direct Drive Standard");
        }

        return out_;
    }

    private static List<string> ValueKeys()
    {
        if (valueKeys is null)
        {
            var keys = new List<string>();
            foreach (string key in LixDefaults.KeysOfPresetType(PresetCombiner.Print))
            {
                if (LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Load.Variant == "print" && key is not (IdKey or VariantKey or OverrideKey))
                {
                    keys.Add(key);
                }
            }

            valueKeys = keys;
        }

        return valueKeys;
    }

    private static IEnumerable<string> HeadEditableKeys()
    {
        foreach (string key in ValueKeys())
        {
            if (Array.IndexOf(UniformKeys, key) < 0)
            {
                yield return key;
            }
        }
    }

    private static Layout LayoutOf(Dictionary<string, ConfigValue> config)
    {
        if (Vec(config, VariantKey) is not { } variants)
        {
            return new Layout([], []);
        }

        var ids = new List<int>();
        if (Vec(config, IdKey) is { } idText && idText.Count == variants.Count)
        {
            foreach (string s in idText)
            {
                ids.Add(int.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int v) ? v : 0);
            }
        }
        else
        {
            ids = Repeat(1, variants.Count);
        }

        return new Layout(ids, variants);
    }

    private static bool IsWide(Dictionary<string, ConfigValue> config) => LayoutOf(config).Ids.Contains(0);

    private static bool IdsNameHeads(List<int> ids)
    {
        var distinct = new HashSet<int>();
        foreach (int id in ids)
        {
            if (id > 0)
            {
                distinct.Add(id);
            }
        }

        return distinct.Count > 1;
    }

    private static List<string> SharedVariants(Dictionary<string, ConfigValue> config)
    {
        Layout layout = LayoutOf(config);
        var out_ = new List<string>();
        if (layout.Ids.Contains(0))
        {
            for (int c = 0; c < layout.Size; c++)
            {
                if (layout.Ids[c] == 0)
                {
                    out_.Add(layout.Variants[c]);
                }
            }

            return out_;
        }

        if (IdsNameHeads(layout.Ids))
        {
            foreach (string v in layout.Variants)
            {
                if (!out_.Contains(v))
                {
                    out_.Add(v);
                }
            }

            return out_;
        }

        return layout.Variants;
    }

    /// <summary>The column walk〔Lix PerHeadProcess.cpp〕: the source column of <paramref name="from"/> for a target column (id, variant).</summary>
    private static int SourceColumnFor(Layout from, int id, string variant)
    {
        if (from.Size == 0)
        {
            return 0;
        }

        for (int c = 0; c < from.Size; c++)
        {
            if (from.Ids[c] == id && from.Variants[c] == variant)
            {
                return c;
            }
        }

        bool hasShared = false;
        for (int c = 0; c < from.Size; c++)
        {
            if (from.Ids[c] == 0)
            {
                hasShared = true;
                if (from.Variants[c] == variant)
                {
                    return c;
                }
            }
        }

        if (!hasShared)
        {
            for (int c = 0; c < from.Size; c++)
            {
                if (from.Variants[c] == variant)
                {
                    return c;
                }
            }
        }

        for (int c = 0; c < from.Size; c++)
        {
            if (from.Ids[c] == 0)
            {
                return c;
            }
        }

        return 0;
    }

    private static int SharedColumnOfVariant(Layout layout, string variant)
    {
        int first = -1;
        for (int c = 0; c < layout.Size; c++)
        {
            if (layout.Ids[c] == 0)
            {
                if (layout.Variants[c] == variant)
                {
                    return c;
                }

                if (first < 0)
                {
                    first = c;
                }
            }
        }

        return first;
    }

    /// <summary>Heads (0-based) named by the layout's non-zero ids, ascending.</summary>
    private static List<int> DistinctHeads(Layout layout)
    {
        var heads = new List<int>();
        foreach (int id in layout.Ids)
        {
            if (id > 0 && !heads.Contains(id - 1))
            {
                heads.Add(id - 1);
            }
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(heads), Comparer<int>.Default);
        return heads;
    }

    private static List<int> HeadColumns(Dictionary<string, ConfigValue> config, int head)
    {
        Layout layout = LayoutOf(config);
        var out_ = new List<int>();
        for (int c = 0; c < layout.Size; c++)
        {
            if (layout.Ids[c] == head + 1)
            {
                out_.Add(c);
            }
        }

        return out_;
    }

    private static void Equalise(string key, List<string> option, Layout layout, List<int> columns)
    {
        if (columns.Count < 2)
        {
            return;
        }

        int source = columns[0];
        foreach (int c in columns)
        {
            if (Array.IndexOf(StandardVariants, layout.Variants[c]) >= 0)
            {
                source = c;
                break;
            }
        }

        foreach (int c in columns)
        {
            if (c != source && !ProjectPresetLoad.SameSerialized(key, Element(option, c), Element(option, source)))
            {
                CopyColumn(option, option, c, source);
            }
        }
    }

    /// <summary>`relayout`〔Lix PerHeadProcess.cpp〕.</summary>
    private static void Relayout(Dictionary<string, ConfigValue> config, Layout to)
    {
        Layout from = LayoutOf(config);
        if (from.Size == 0 || to.Size == 0)
        {
            return;
        }

        var source = new int[to.Size];
        for (int t = 0; t < to.Size; t++)
        {
            source[t] = SourceColumnFor(from, to.Ids[t], to.Variants[t]);
        }

        foreach (string key in ValueKeys())
        {
            if (Vec(config, key) is not { Count: > 0 } el)
            {
                continue;
            }

            var out_ = new List<string>(to.Size);
            for (int t = 0; t < to.Size; t++)
            {
                out_.Add(el[source[t] < el.Count ? source[t] : 0]);
            }

            config[key] = ConfigValue.Vector(out_);
        }

        // 标记：共享列不带；取自共享列的头列也不带。
        var marker = RepeatText(string.Empty, to.Size);
        if (Vec(config, OverrideKey) is { } old)
        {
            for (int t = 0; t < to.Size; t++)
            {
                int s = source[t];
                if (to.Ids[t] != 0 && s < from.Size && from.Ids[s] != 0 && s < old.Count)
                {
                    marker[t] = old[s];
                }
            }
        }

        config[OverrideKey] = ConfigValue.Vector(marker);
        config[IdKey] = ConfigValue.Vector(to.Ids.ConvertAll(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        config[VariantKey] = ConfigValue.Vector(to.Variants);

        // I4：头保留了一列、另一列取自共享列时，保留列标记的键与值抄到新列。
        for (int t = 0; t < to.Size; t++)
        {
            if (to.Ids[t] == 0 || (source[t] < from.Size && from.Ids[source[t]] != 0))
            {
                continue;
            }

            for (int s = 0; s < to.Size; s++)
            {
                if (s == t || to.Ids[s] != to.Ids[t])
                {
                    continue;
                }

                SortedSet<string> keys = MarkerKeys(config, s);
                if (keys.Count == 0)
                {
                    continue;
                }

                foreach (string key in keys)
                {
                    if (Vec(config, key) is { } option && t < option.Count && s < option.Count)
                    {
                        CopyColumn(option, option, t, s);
                        config[key] = ConfigValue.Vector(option);
                    }
                }

                SortedSet<string> mine = MarkerKeys(config, t);
                mine.UnionWith(keys);
                WriteMarker(config, t, mine);
            }
        }

        TidyStamps(config);
    }

    /// <summary>`narrow`〔Lix PerHeadProcess.cpp〕: only the shared columns kept, ids all 1, marker empty.</summary>
    private static void Narrow(Dictionary<string, ConfigValue> config)
    {
        Layout from = LayoutOf(config);
        var shared = new List<int>();
        for (int c = 0; c < from.Size; c++)
        {
            if (from.Ids[c] == 0)
            {
                shared.Add(c);
            }
        }

        foreach (string key in ValueKeys())
        {
            if (Vec(config, key) is not { Count: > 0 } el)
            {
                continue;
            }

            var out_ = new List<string>(shared.Count);
            foreach (int s in shared)
            {
                out_.Add(el[s < el.Count ? s : 0]);
            }

            config[key] = ConfigValue.Vector(out_);
        }

        var variants = new List<string>();
        foreach (int c in shared)
        {
            variants.Add(from.Variants[c]);
        }

        config[OverrideKey] = ConfigValue.Vector(RepeatText(string.Empty, shared.Count));
        config[IdKey] = ConfigValue.Vector(RepeatText("1", shared.Count));
        config[VariantKey] = ConfigValue.Vector(variants);
        TidyStamps(config);
    }

    private static void SetHeadValue(Dictionary<string, ConfigValue> config, int head, string key, int writtenColumn)
    {
        List<int> columns = HeadColumns(config, head);
        if (columns.Count == 0)
        {
            return;
        }

        int source = columns.Contains(writtenColumn) ? writtenColumn : columns[0];
        List<string>? option = Vec(config, key);
        foreach (int column in columns)
        {
            if (option is not null && column != source)
            {
                CopyColumn(option, option, column, source);
                config[key] = ConfigValue.Vector(option);
            }

            SortedSet<string> keys = MarkerKeys(config, column);
            keys.Add(key);
            WriteMarker(config, column, keys);
        }
    }

    private static List<string> HeadOverrideKeys(Dictionary<string, ConfigValue> config, int head)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (int c in HeadColumns(config, head))
        {
            keys.UnionWith(MarkerKeys(config, c));
        }

        return [.. keys];
    }

    private static bool MarkerNamesAny(Dictionary<string, ConfigValue> config)
    {
        if (Vec(config, OverrideKey) is not { } marker)
        {
            return false;
        }

        foreach (string entry in marker)
        {
            if (SplitMarker(entry).Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The marker, created when absent, with one entry per layout column.</summary>
    private static List<string> MarkerOption(Dictionary<string, ConfigValue> config, int width)
    {
        List<string> marker = Vec(config, OverrideKey) ?? [];
        if (marker.Count != width)
        {
            marker = ResizeText(marker, width, string.Empty);
            config[OverrideKey] = ConfigValue.Vector(marker);
        }
        else if (!config.ContainsKey(OverrideKey))
        {
            config[OverrideKey] = ConfigValue.Vector(marker);
        }

        return marker;
    }

    private static SortedSet<string> MarkerKeys(Dictionary<string, ConfigValue> config, int column)
    {
        var out_ = new SortedSet<string>(StringComparer.Ordinal);
        if (Vec(config, OverrideKey) is { } marker && column < marker.Count)
        {
            out_.UnionWith(SplitMarker(marker[column]));
        }

        return out_;
    }

    private static void WriteMarker(Dictionary<string, ConfigValue> config, int column, SortedSet<string> keys)
    {
        List<string> marker = MarkerOption(config, LayoutOf(config).Size);
        if (column < marker.Count)
        {
            marker[column] = string.Join(",", keys);
            config[OverrideKey] = ConfigValue.Vector(marker);
        }
    }

    private static List<string> SplitMarker(string entry)
    {
        var out_ = new List<string>();
        var key = new System.Text.StringBuilder();
        foreach (char c in entry)
        {
            if (c == ',')
            {
                if (key.Length > 0)
                {
                    out_.Add(key.ToString());
                }

                key.Clear();
            }
            else if (c != ' ')
            {
                key.Append(c);
            }
        }

        if (key.Length > 0)
        {
            out_.Add(key.ToString());
        }

        return out_;
    }

    /// <summary>`tidy_stamps`: a head's nozzle stamp is cleared when the head has no marked key; trailing empties dropped.</summary>
    private static void TidyStamps(Dictionary<string, ConfigValue> config)
    {
        if (Vec(config, NozzleKey) is not { Count: > 0 } stamps)
        {
            return;
        }

        for (int head = 0; head < stamps.Count; head++)
        {
            if (stamps[head].Length > 0 && HeadOverrideKeys(config, head).Count == 0)
            {
                stamps[head] = string.Empty;
            }
        }

        while (stamps.Count > 0 && stamps[^1].Length == 0)
        {
            stamps.RemoveAt(stamps.Count - 1);
        }

        config[NozzleKey] = ConfigValue.Vector(stamps);
    }

    private static void CopyColumn(List<string> target, List<string> source, int to, int from)
    {
        if (source.Count == 0)
        {
            return;
        }

        string value = source[from < source.Count ? from : 0];
        if (to >= target.Count)
        {
            string fill = target.Count > 0 ? target[0] : value;
            while (target.Count <= to)
            {
                target.Add(fill);
            }
        }

        target[to] = value;
    }

    private static string Element(List<string> option, int column) => column < option.Count ? option[column] : string.Empty;

    private static List<string>? Vec(Dictionary<string, ConfigValue> config, string key) =>
        config.TryGetValue(key, out ConfigValue? v) ? (v.Shape == ValueShape.Vector ? [.. v.Elements] : [v.Text]) : null;

    private static List<int> Repeat(int v, int n)
    {
        var l = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            l.Add(v);
        }

        return l;
    }

    private static List<string> RepeatText(string v, int n)
    {
        var l = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            l.Add(v);
        }

        return l;
    }

    private static List<string> ResizeText(List<string> el, int n, string fill)
    {
        var r = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            r.Add(i < el.Count ? el[i] : fill);
        }

        return r;
    }
}
