using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SlicerNet.Core.Config;

/// <summary>Vector layout of a key category: A = flow columns, B = (head, variant) slots.</summary>
public enum VectorLayout
{
    A,
    B,
}

/// <summary>One entry of a per-head table: element text and its source (layer, source slot or column).</summary>
public readonly record struct HeadEntry(string Text, SlotSource Source, int Element);

/// <summary>
/// Per-head effective table of one key: head e → element. Machine-limit keys have two
/// entries per head, ordered head-major (index = 2 × head + set).
/// </summary>
public sealed class PerHeadTable
{
    private readonly HeadEntry?[] entries;

    internal PerHeadTable(string key, VectorExpansion expansion, int perHead, HeadEntry?[] entries)
    {
        Key = key;
        Expansion = expansion;
        PerHead = perHead;
        this.entries = entries;
    }

    public string Key { get; }

    public VectorExpansion Expansion { get; }

    /// <summary>1, or 2 for machine limits.</summary>
    public int PerHead { get; }

    public int HeadCount => entries.Length / PerHead;

    /// <summary>Entry for (head, set); null when no slot corresponds (the region is then unsupported).</summary>
    public HeadEntry? Get(int head, int set = 0) => entries[(head * PerHead) + set];

    public IReadOnlyList<HeadEntry?> Entries => entries;

    /// <summary>Same entries (text, element, missing or not); the layer a text came from is not compared.</summary>
    internal bool SameAs(PerHeadTable other)
    {
        if (Expansion != other.Expansion || PerHead != other.PerHead || entries.Length != other.entries.Length)
        {
            return false;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            HeadEntry? a = entries[i], b = other.entries[i];
            if (a.HasValue != b.HasValue
                || (a is { } x && b is { } y && (!string.Equals(x.Text, y.Text, StringComparison.Ordinal) || x.Element != y.Element || x.Source.IsMissing != y.Source.IsMissing)))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Effective configuration expanded to heads and filaments.</summary>
public sealed class ExpandedConfig
{
    private readonly SortedDictionary<string, PerHeadTable> tables;
    private readonly string[] flowTypes;
    private readonly string?[] selectedVariants;
    private readonly int[] filamentHeads;
    private readonly Slots printerSlots;
    private readonly Slots processSlots;
    private readonly Slots filamentSlots;
    private readonly List<ConfigUnsupportedReason> pending;
    private IReadOnlyList<ConfigUnsupportedReason>? unsupported;

    internal ExpandedConfig(
        EffectiveConfig effective,
        int headCount,
        int filamentCount,
        VectorLayout printerLayout,
        VectorLayout processLayout,
        VectorLayout filamentLayout,
        string[] flowTypes,
        string?[] selectedVariants,
        int[] filamentHeads,
        Slots printerSlots,
        Slots processSlots,
        Slots filamentSlots,
        SortedDictionary<string, PerHeadTable> tables,
        ConfigDiagnostics diagnostics,
        List<ConfigUnsupportedReason> unsupported)
    {
        Effective = effective;
        HeadCount = headCount;
        FilamentCount = filamentCount;
        PrinterLayout = printerLayout;
        ProcessLayout = processLayout;
        FilamentLayout = filamentLayout;
        this.flowTypes = flowTypes;
        this.selectedVariants = selectedVariants;
        this.filamentHeads = filamentHeads;
        this.printerSlots = printerSlots;
        this.processSlots = processSlots;
        this.filamentSlots = filamentSlots;
        this.tables = tables;
        Diagnostics = diagnostics;
        pending = unsupported;
    }

    public EffectiveConfig Effective { get; }

    public int HeadCount { get; }

    /// <summary>Element count of filament_map; 0 when filament_map is missing or unparsed (N unknown).</summary>
    public int FilamentCount { get; }

    /// <summary>
    /// Both configurations pick the same element for every (key, head, filament): head and filament counts, layouts, flow types, selected variants,
    /// filament heads, slot tables and the flow columns (<see cref="GetFilamentEntry"/> reads them besides the key itself). With the same layout,
    /// a read through <see cref="ConfigView"/> depends only on the value of the key read (<see cref="SameValue"/>).
    /// </summary>
    internal bool SameLayout(ExpandedConfig other) =>
        HeadCount == other.HeadCount && FilamentCount == other.FilamentCount && PrinterLayout == other.PrinterLayout && ProcessLayout == other.ProcessLayout
        && FilamentLayout == other.FilamentLayout && flowTypes.AsSpan().SequenceEqual(other.flowTypes) && selectedVariants.AsSpan().SequenceEqual(other.selectedVariants)
        && filamentHeads.AsSpan().SequenceEqual(other.filamentHeads) && printerSlots.SameAs(other.printerSlots) && processSlots.SameAs(other.processSlots)
        && filamentSlots.SameAs(other.filamentSlots) && SameValue(ConfigTables.FilamentFlowSupport, other);

    /// <summary>The key reads the same in both configurations of the same layout: effective texts, missing slots, unparsed reason, the per-head table
    /// and the unrecognized text.</summary>
    internal bool SameValue(string key, ExpandedConfig other)
    {
        EffectiveValue? a = Effective.Get(key), b = other.Effective.Get(key);
        if ((a is null) != (b is null) || (a is not null && !a.SameAs(b!)) || !string.Equals(Effective.GetUnrecognizedText(key), other.Effective.GetUnrecognizedText(key), StringComparison.Ordinal))
        {
            return false;
        }

        PerHeadTable? s = GetHeadTable(key), t = other.GetHeadTable(key);
        return (s is null) == (t is null) && (s is null || s.SameAs(t!));
    }

    /// <summary>The key reads the same in both configurations, or every element is a number of at least 1 in both: the same answer for a reader that
    /// only asks whether it is zero, below one or at least one (<see cref="ConfigView.OnlySize"/>).</summary>
    internal bool SameSize(string key, ExpandedConfig other)
    {
        return SameValue(key, other) || (AtLeastOne(Effective.Get(key)) && AtLeastOne(other.Effective.Get(key)));

        static bool AtLeastOne(EffectiveValue? v)
        {
            if (v is null || v.IsUnparsed || v.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < v.Count; i++)
            {
                if (v.Sources[i].IsMissing || !Pipeline.Stages.SupportRuleEval.TryNumber(v.Texts[i].Trim(), out double x, out _) || !(x >= 1))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Every key reads the same in both configurations of the same layout.</summary>
    internal bool SameValues(ExpandedConfig other)
    {
        foreach (string key in KeysOf(this))
        {
            if (!SameValue(key, other))
            {
                return false;
            }
        }

        foreach (string key in KeysOf(other))
        {
            if (!SameValue(key, other))
            {
                return false;
            }
        }

        return true;

        static IEnumerable<string> KeysOf(ExpandedConfig x) => x.Effective.Values.Select(static v => v.Key).Concat(x.Effective.UnrecognizedTexts.Select(static kv => kv.Key));
    }

    public VectorLayout PrinterLayout { get; }

    public VectorLayout ProcessLayout { get; }

    public VectorLayout FilamentLayout { get; }

    public IReadOnlyList<string> FlowTypes => flowTypes;

    /// <summary>Selected variant of each head in layout B; null when none corresponds.</summary>
    public IReadOnlyList<string?> SelectedVariants => selectedVariants;

    /// <summary>Head (0-based) of each logical filament from filament_map; -1 when invalid.</summary>
    public IReadOnlyList<int> FilamentHeads => filamentHeads;

    /// <summary>布局 B 下第 <paramref name="head"/> 个头的工艺槽位（<see cref="Slots.ProcessSlotFor"/>）；没有对应槽位或不是布局 B 时为 −1。</summary>
    internal int ProcessSlotOf(int head) =>
        ProcessLayout == VectorLayout.B && head >= 0 && head < selectedVariants.Length ? processSlots.ProcessSlotFor(head, selectedVariants[head]) : -1;

    /// <summary>
    /// 工艺类按头表（<see cref="VectorExpansion.ProcessSlot"/>）在头 <paramref name="a"/> 与头 <paramref name="b"/> 上的元素文本全部相同：
    /// 相同时两头的写出设置相同，写出器不必按头分组。
    /// </summary>
    internal bool SameProcessValues(int a, int b)
    {
        foreach (PerHeadTable t in tables.Values)
        {
            if (t.Expansion == VectorExpansion.ProcessSlot && !string.Equals(t.Get(a)?.Text, t.Get(b)?.Text, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Diagnostics of the expansion (W-CFG-ASSUMED / W-CFG-UNPARSED), in processing order.</summary>
    public ConfigDiagnostics Diagnostics { get; }

    /// <summary>
    /// Reasons the region is unsupported (those of <see cref="Effective"/> included), de-duplicated by (key, clause,
    /// slot) and ordered by them (<see cref="ConfigUnsupportedReason.Merge"/>).
    /// </summary>
    public IReadOnlyList<ConfigUnsupportedReason> UnsupportedReasons => unsupported ?? ConfigUnsupportedReason.Merge(pending);

    public IEnumerable<PerHeadTable> Tables => tables.Values;

    public PerHeadTable? GetHeadTable(string key) => tables.TryGetValue(key, out PerHeadTable? t) ? t : null;

    /// <summary>
    /// Element of a per-filament key for logical filament <paramref name="filament"/> placed on head <paramref name="head"/>. The head is an input:
    /// with `Auto For Flush` it is known only after slicing decides the mapping. Returns null when the key is missing, unparsed or has no element
    /// for the filament; for the empty vector the entry has no source (<see cref="SlotSource.IsMissing"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="head"/> is not a head of this configuration.</exception>
    public HeadEntry? GetFilamentEntry(string key, int filament, int head, out bool assumed)
    {
        assumed = false;
        if (head < 0 || head >= HeadCount)
        {
            throw new ArgumentOutOfRangeException(nameof(head), "head " + head.ToString(CultureInfo.InvariantCulture) + " is not one of the " + HeadCount.ToString(CultureInfo.InvariantCulture) + " heads");
        }

        EffectiveValue? v = Effective.Get(key);
        if (v is null || v.IsUnparsed || v.Definition is null || filament < 0 || filament >= FilamentCount)
        {
            return null;
        }

        int n = v.Count;
        if (n == 0 && v.Definition.Expansion is VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot)
        {
            return new HeadEntry(string.Empty, SlotSource.None, -1);
        }

        switch (v.Definition.Expansion)
        {
            case VectorExpansion.PerFilament:
                return n == 1 ? Pick(v, 0) : PickOrFirst(v, filament, ref assumed);
            case VectorExpansion.PerFilamentSlot:
                if (n == 1)
                {
                    return Pick(v, 0);
                }

                if (FilamentLayout == VectorLayout.A)
                {
                    // N > 1 takes element i for filament i; N = 1 takes the column of the head's flow
                    // type in filament_flow_support, or the first column when the filament has none.
                    if (FilamentCount > 1)
                    {
                        return PickOrFirst(v, filament, ref assumed);
                    }

                    int column = FilamentColumn(head);
                    if (column < 0)
                    {
                        column = 0;
                        assumed = true;
                    }

                    return PickOrFirst(v, column, ref assumed);
                }

                string? variant = selectedVariants[head];
                int slot = variant is null ? -1 : filamentSlots.Find(filament + 1, variant);
                if (slot < 0)
                {
                    slot = filamentSlots.First(filament + 1);
                    assumed = slot >= 0;
                }

                // 每耗材一个值（元素数 = 耗材数 < 列数）时原版读入即铺到各列：列 c 取第 filament_self_index[c] 个耗材的值，
                // 所选列属于本耗材，即取本耗材的值〔Lix PrintConfig.cpp normalize_filament_values_to_variants，handle_legacy_composite 调用〕。
                if (slot >= 0 && n != filamentSlots.Count && n == filamentSlots.MaxId && filamentSlots.MaxId < filamentSlots.Count)
                {
                    return Pick(v, filament);
                }

                // 找不到槽位时无元素（槽位身份无法建立）；元素数与槽位表不符时照原版按下标取、越界取第 0 个。
                return slot < 0 || n == filamentSlots.Count ? Pick(v, slot) : PickOrFirst(v, slot, ref assumed);
            default:
                return null;
        }
    }

    /// <summary>
    /// 元素数与目标长度不符时照原版取值：下标在范围内取该元素，越界或无下标取第 0 个并标为假定
    /// 〔Lix Config.hpp <c>ConfigOptionVector::get_at</c>：越界返回 <c>values.front()</c>〕。
    /// </summary>
    private static HeadEntry? PickOrFirst(EffectiveValue v, int index, ref bool assumed)
    {
        if (index >= 0 && index < v.Count)
        {
            return Pick(v, index);
        }

        assumed = true;
        return Pick(v, 0);
    }

    /// <summary>Owner value of <see cref="FilamentOwnerOfElement"/>: one element serves every filament.</summary>
    public const int AllFilaments = -1;

    /// <summary>Owner value of <see cref="FilamentOwnerOfElement"/>: the element cannot be attributed to a filament.</summary>
    public const int NoOwner = -2;

    /// <summary>
    /// The logical filament (0-based) that element <paramref name="index"/> of a per-filament or per-filament-slot key belongs to, by the rules of
    /// <see cref="GetFilamentEntry"/>: <see cref="AllFilaments"/> when one element serves every filament; <see cref="NoOwner"/> when the key is
    /// missing, unparsed or not per filament, N is unknown, or the element count fits no layout rule. Used by P1 to relax unparsed
    /// elements of unused filaments.
    /// </summary>
    public int FilamentOwnerOfElement(string key, int index)
    {
        ArgumentNullException.ThrowIfNull(key);
        EffectiveValue? v = Effective.Get(key);
        if (v is null || v.IsUnparsed || v.Definition is null || FilamentCount == 0 || index < 0 || index >= v.Count)
        {
            return NoOwner;
        }

        int n = v.Count;
        switch (v.Definition.Expansion)
        {
            case VectorExpansion.PerFilament:
                return n == 1 ? AllFilaments : (n == FilamentCount ? index : NoOwner);
            case VectorExpansion.PerFilamentSlot:
                if (n == 1)
                {
                    return AllFilaments;
                }

                if (FilamentLayout == VectorLayout.A)
                {
                    if (FilamentCount > 1)
                    {
                        return n == FilamentCount ? index : NoOwner;
                    }

                    return n == FilamentColumnCount() ? 0 : NoOwner;
                }

                if (n != filamentSlots.Count)
                {
                    return NoOwner;
                }

                int id = filamentSlots.IdAt(index);
                return id >= 1 && id <= FilamentCount ? id - 1 : NoOwner;
            default:
                return NoOwner;
        }
    }

    /// <summary>
    /// The per-filament view of a per-filament or per-filament-slot key: one entry per logical filament, filament i read on head
    /// <paramref name="filamentHeads"/>[i] (default: the heads of filament_map, <see cref="FilamentHeads"/>; pass the mapping decided
    /// by slicing under
    /// `Auto For Flush`). One element valid for every filament yields N equal entries, the form the macro environment sees. An entry is null where
    /// the filament has no element (unsupported region) and has no source for the empty vector. Returns null when the key is missing, unparsed or
    /// not per filament, or N is unknown.
    /// </summary>
    public IReadOnlyList<HeadEntry?>? FilamentView(string key, IReadOnlyList<int>? filamentHeads = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        EffectiveValue? v = Effective.Get(key);
        if (v is null || v.IsUnparsed || FilamentCount == 0
            || v.Definition?.Expansion is not (VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot))
        {
            return null;
        }

        IReadOnlyList<int> heads = filamentHeads ?? this.filamentHeads;
        if (heads.Count != FilamentCount)
        {
            throw new ArgumentException("one head per logical filament is required", nameof(filamentHeads));
        }

        var view = new HeadEntry?[FilamentCount];
        for (int i = 0; i < view.Length; i++)
        {
            // An invalid filament_map entry (head -1) has no element; a caller-given mapping must name real heads.
            view[i] = filamentHeads is null && heads[i] < 0 ? null : GetFilamentEntry(key, i, heads[i], out _);
        }

        return view;
    }

    internal void SealReasons() => unsupported = ConfigUnsupportedReason.Merge(pending);

    private int FilamentColumn(int head)
    {
        EffectiveValue? fs = Effective.Get(ConfigTables.FilamentFlowSupport);
        string? column = head >= 0 && head < flowTypes.Length ? ConfigTables.FindByFlowType(flowTypes[head])?.FlowColumn : null;
        if (fs is null || fs.IsUnparsed || column is null)
        {
            return -1;
        }

        for (int i = 0; i < fs.Count; i++)
        {
            if (string.Equals(fs.Texts[i], column, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private int FilamentColumnCount() => Effective.Get(ConfigTables.FilamentFlowSupport) is { IsUnparsed: false } fs ? fs.Count : 1;

    private static HeadEntry? Pick(EffectiveValue v, int index) =>
        index < 0 || index >= v.Count ? null : new HeadEntry(v.Texts[index], v.Sources[index], index);
}

/// <summary>Slot identities of one category.</summary>
internal sealed class Slots
{
    private readonly int[] ids;
    private readonly string[] variants;

    public Slots(int[] ids, string[] variants)
    {
        this.ids = ids;
        this.variants = variants;
    }

    public static Slots Empty { get; } = new([], []);

    internal bool SameAs(Slots other) => ids.AsSpan().SequenceEqual(other.ids) && variants.AsSpan().SequenceEqual(other.variants);

    public int Count => ids.Length;

    public int MaxId
    {
        get
        {
            int m = 0;
            foreach (int id in ids)
            {
                m = Math.Max(m, id);
            }

            return m;
        }
    }

    public bool OnlyHeadOne
    {
        get
        {
            foreach (int id in ids)
            {
                if (id != 1)
                {
                    return false;
                }
            }

            return ids.Length > 0;
        }
    }

    /// <summary>
    /// 只按流量列〔Lix PrintConfig.cpp：各槽位 id 全相同、变体互不相同且多于一列时，每个头取自己流量类型那一列〕：
    /// 满足时为共同的 id，否则 null。只有头 1 一组（<see cref="OnlyHeadOne"/>）是其特例。
    /// </summary>
    public int? FlowOnlyId
    {
        get
        {
            if (ids.Length == 0)
            {
                return null;
            }

            for (int s = 1; s < ids.Length; s++)
            {
                if (ids[s] != ids[0])
                {
                    return null;
                }
            }

            return ids[0];   // (id, 变体) 不重复已由 ReadSlots 保证，id 全同即变体互不相同
        }
    }

    public int Find(int id, string variant)
    {
        for (int s = 0; s < ids.Length; s++)
        {
            if (ids[s] == id && string.Equals(variants[s], variant, StringComparison.Ordinal))
            {
                return s;
            }
        }

        return -1;
    }

    public int IdAt(int slot) => ids[slot];

    public int First(int id)
    {
        for (int s = 0; s < ids.Length; s++)
        {
            if (ids[s] == id)
            {
                return s;
            }
        }

        return -1;
    }

    /// <summary>宽布局：有 id 为 0 的共享列〔Lix PerHeadProcess.cpp is_wide〕。只有工艺槽位允许 id 0。</summary>
    public bool IsWide => Array.IndexOf(ids, 0) >= 0;

    /// <summary>
    /// 工艺槽位：第 <paramref name="head"/> 个头（0 起）取哪个槽位，头的变体为 <paramref name="variant"/>〔Lix PrintConfig.cpp
    /// get_index_for_extruder〕。次序：直接匹配（头号，变体）→ 只按流量列（<see cref="FlowOnlyId"/>）→
    /// 宽布局时该头的第一列、再同流量的共享列。都没有时为 −1（调用方照原版取第 0 个）。
    /// </summary>
    public int ProcessSlotFor(int head, string? variant)
    {
        if (variant is null)
        {
            return -1;
        }

        int s = Find(FlowOnlyId ?? (head + 1), variant);
        if (s >= 0 || !IsWide)
        {
            return s;
        }

        int own = First(head + 1);
        return own >= 0 ? own : SharedColumn(variant);
    }

    /// <summary>
    /// 头的流量对应的共享列：id 0 且变体与头的变体同流量（驱动方式不论）者，否则第一个 id 0 列〔Lix PerHeadProcess.cpp
    /// shared_column、variant_names_type〕。
    /// </summary>
    private int SharedColumn(string variant)
    {
        string flow = FlowOf(variant);
        int first = -1;
        for (int s = 0; s < ids.Length; s++)
        {
            if (ids[s] != 0)
            {
                continue;
            }

            if (string.Equals(FlowOf(variants[s]), flow, StringComparison.Ordinal))
            {
                return s;
            }

            first = first < 0 ? s : first;
        }

        return first;
    }

    private static string FlowOf(string variant) =>
        variant.StartsWith("Direct Drive ", StringComparison.Ordinal) ? variant[13..]
        : variant.StartsWith("Bowden ", StringComparison.Ordinal) ? variant[7..]
        : variant;
}

/// <summary>Builds per-head tables.</summary>
public static class ConfigExpansion
{
    private const string Clause314 = "S-CFG-001 3.1.4";

    /// <summary>The supported variant of flow type <paramref name="flowType"/> listed in one <c>extruder_variant_list</c> element; null when none.</summary>
    private static string? ListedVariant(string listed, string flowType)
    {
        foreach (string name in listed.Split(','))
        {
            if (ConfigTables.FindVariant(name) is { } r && r.Support != VariantSupport.Unsupported && string.Equals(r.FlowType, flowType, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }

    public static ExpandedConfig Build(EffectiveConfig effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        var diags = new ConfigDiagnostics();
        var unsupported = new List<ConfigUnsupportedReason>(effective.UnsupportedReasons);
        string scope = effective.Layers[0].Scope;

        EffectiveValue? nozzle = effective.Get(ConfigTables.NozzleDiameter);
        int heads = nozzle is { IsUnparsed: false, Shape: ValueShape.Vector } ? nozzle.Count : 0;
        if (heads == 0)
        {
            unsupported.Add(new ConfigUnsupportedReason(ConfigTables.NozzleDiameter, "S-CFG-001 3.1.4", WholeKey, "nozzle_diameter is missing, empty or unparsed: head count unknown"));
        }

        // Values whose element texts do not parse (diagnosed when their document was read).
        foreach (EffectiveValue v in effective.Values)
        {
            if (!v.IsUnparsed && v.Definition is not null && FirstInvalid(v, out int slot))
            {
                unsupported.Add(new ConfigUnsupportedReason(v.Key, "S-CFG-001 3.8.4(c)", slot, "'" + v.Texts[Math.Max(slot, 0)] + "' does not parse"));
            }
        }

        // 原版命令行切片前的逐键上下限（validate(true) 的 Out of range 一节）：越界照原版拒切，原因写原版的那条。
        // 原版只查全局配置（m_print_config），物体 / 零件设置不在内（零件 outer_wall_filament_id = -1 原版照切）：含物体 / 零件层的不查。
        if (!effective.Layers.Any(l => l.Level >= ConfigLevel.PerObject)
            && Session.SessionConfigValidation.FirstRangeProblem(RangeMap(effective)) is { } outOfRange)
        {
            int colon = outOfRange.IndexOf(": ", StringComparison.Ordinal);
            unsupported.Add(new ConfigUnsupportedReason(outOfRange[..colon], "Lix validate", WholeKey, "Param values in 3mf/config error: " + outOfRange));
        }

        unsupported.AddRange(ConfigImport.U1tcoUnsupported(effective));

        // Layouts. Only printer against process is a mismatch: the filament category may be layout B
        // under printer / process layout A, which is how combination writes it.
        VectorLayout printerLayout = effective.Contains(ConfigTables.PrinterExtruderId) ? VectorLayout.B : VectorLayout.A;
        VectorLayout processLayout = effective.Contains(ConfigTables.PrintExtruderId) ? VectorLayout.B : VectorLayout.A;
        VectorLayout filamentLayout = effective.Contains(ConfigTables.FilamentSelfIndex) ? VectorLayout.B : VectorLayout.A;
        if (printerLayout != processLayout)
        {
            unsupported.Add(new ConfigUnsupportedReason(string.Empty, "S-CFG-001 3.12.2", WholeKey, "printer keys use layout " + printerLayout.ToString() + ", process keys layout " + processLayout.ToString()));
        }

        // Layout A column identity: a present `*_flow_support` must name at least one
        // column and no column twice; layout keys do not get the empty-vector exception.
        if (printerLayout == VectorLayout.A)
        {
            CheckColumns(effective, ConfigTables.PrinterFlowSupport, scope, diags, unsupported);
        }

        if (processLayout == VectorLayout.A)
        {
            CheckColumns(effective, ConfigTables.ProcessFlowSupport, scope, diags, unsupported);
        }

        if (filamentLayout == VectorLayout.A)
        {
            CheckColumns(effective, ConfigTables.FilamentFlowSupport, scope, diags, unsupported);
        }

        Slots printerSlots = printerLayout == VectorLayout.B ? ReadSlots(effective, ConfigTables.PrinterExtruderId, ConfigTables.PrinterExtruderVariant, scope, diags, unsupported) : Slots.Empty;
        Slots processSlots = processLayout == VectorLayout.B ? ReadSlots(effective, ConfigTables.PrintExtruderId, ConfigTables.PrintExtruderVariant, scope, diags, unsupported, process: true) : Slots.Empty;
        Slots filamentSlots = filamentLayout == VectorLayout.B ? ReadSlots(effective, ConfigTables.FilamentSelfIndex, ConfigTables.FilamentExtruderVariant, scope, diags, unsupported) : Slots.Empty;

        string[] flowTypes = new string[heads];
        string?[] selected = new string?[heads];
        string?[] columns = new string?[heads];
        EffectiveValue? nvt = effective.Get(ConfigTables.NozzleVolumeType);
        EffectiveValue? dnvt = effective.Get(ConfigTables.DefaultNozzleVolumeType);
        EffectiveValue? variantList = effective.Get(ConfigTables.ExtruderVariantList);
        EffectiveValue? extruderType = effective.Get(ConfigTables.ExtruderType);
        if (printerLayout == VectorLayout.B && heads > 0 && (variantList is null || variantList.IsUnparsed || variantList.Count != heads))
        {
            unsupported.Add(new ConfigUnsupportedReason(ConfigTables.ExtruderVariantList, "S-CFG-001 3.6.4", WholeKey, "extruder_variant_list does not have one element per head (3.1.4 item 7, 3.6.4 item 4)"));
        }

        for (int e = 0; e < heads; e++)
        {
            string? ft = HeadText(nvt, e, heads) ?? HeadText(dnvt, e, heads);
            if (ft is null)
            {
                ft = ConfigTables.DefaultFlowType;
                diags.AddMessage("W-CFG-ASSUMED.flow_type", "S-CFG-001 3.6.4", ConfigTables.NozzleVolumeType, scope, e, ft, new Messages.MessageArg("head", Num(e)), new Messages.MessageArg("flow_type", ft));
            }

            flowTypes[e] = ft;
            VariantRow? row = ConfigTables.FindByFlowType(ft);
            if (row is null)
            {
                unsupported.Add(new ConfigUnsupportedReason(ConfigTables.NozzleVolumeType, "S-CFG-001 3.6.10", WholeKey, "flow type '" + ft + "' of head " + Num(e) + " is not in table 3-1"));
                continue;
            }

            columns[e] = row.FlowColumn;
            if (printerLayout == VectorLayout.B || filamentLayout == VectorLayout.B)
            {
                // The head's variant is the row of its extruder type and flow type, as the original builds it
                // (get_extruder_variant_string), without looking it up in
                // extruder_variant_list. A missing extruder_type takes the support-range default with W-CFG-ASSUMED.
                string? et = HeadText(extruderType, e, heads);
                if (et is null && extruderType is not null && printerLayout == VectorLayout.B && variantList is { IsUnparsed: false } && variantList.Count == heads)
                {
                    // Layout B with extruder_type written but unusable for head e (`nil`): keep the earlier selection from
                    // extruder_variant_list[e] (the variant of the flow type), so configurations supported before stay supported.
                    selected[e] = ListedVariant(variantList.Texts[e], ft);
                    if (selected[e] is null)
                    {
                        unsupported.Add(new ConfigUnsupportedReason(ConfigTables.ExtruderVariantList, "S-CFG-001 3.6.4", e, "head " + Num(e) + " has no variant for flow type '" + ft + "'"));
                    }

                    continue;
                }

                if (et is null && extruderType is not null)
                {
                    // The key is written but gives head e no usable element (`nil`, unparsed or a wrong count): the default
                    // is only for an absent key, so this is unsupported (conservative).
                    unsupported.Add(new ConfigUnsupportedReason(ConfigTables.ExtruderType, "S-CFG-001 3.6.12", WholeKey, "head " + Num(e) + " has no extruder type (nil or unreadable); the default applies only when the key is absent"));
                    continue;
                }

                if (et is null)
                {
                    et = ConfigTables.DefaultExtruderType;
                    diags.AddMessage("W-CFG-ASSUMED.extruder_type", "S-CFG-001 3.6.12", ConfigTables.ExtruderType, scope, e, et, new Messages.MessageArg("head", Num(e)));
                }

                VariantRow? byType = ConfigTables.FindByExtruderAndFlowType(et, ft);
                if (byType is null || byType.Support == VariantSupport.Unsupported)
                {
                    unsupported.Add(new ConfigUnsupportedReason(ConfigTables.ExtruderType, "S-CFG-001 3.6.12", WholeKey, "head " + Num(e) + " (" + et + ", " + ft + ") has no supported row in table 3-1"));
                }
                else
                {
                    selected[e] = byType.VariantName;
                    if (byType.Support == VariantSupport.Assumed)
                    {
                        diags.AddMessage("W-CFG-ASSUMED.unverified_variant", "S-CFG-001 3.6.10", ConfigTables.ExtruderType, scope, e, byType.VariantName, new Messages.MessageArg("variant", byType.VariantName), new Messages.MessageArg("head", Num(e)));
                    }
                }
            }
            else if (row.Support == VariantSupport.Unsupported)
            {
                // Layout A: the flow type's row is unsupported.
                unsupported.Add(new ConfigUnsupportedReason(ConfigTables.NozzleVolumeType, "S-CFG-001 3.6.10", WholeKey, "flow type '" + ft + "' of head " + Num(e) + ": table 3-1 row is unsupported"));
            }
            else if (row.Support == VariantSupport.Assumed)
            {
                diags.AddMessage("W-CFG-ASSUMED.unverified_flow_column", "S-CFG-001 3.6.10", ConfigTables.NozzleVolumeType, scope, e, row.FlowColumn, new Messages.MessageArg("column", row.FlowColumn), new Messages.MessageArg("head", Num(e)));
            }
        }

        // Filaments: head of each logical filament from filament_map (plate filament_maps already applied).
        EffectiveValue? fmap = effective.Get(ConfigTables.FilamentMap);
        int filaments = fmap is { IsUnparsed: false, Shape: ValueShape.Vector } ? fmap.Count : 0;
        int[] filamentHeads = new int[filaments];
        for (int i = 0; i < filaments; i++)
        {
            filamentHeads[i] = int.TryParse(fmap!.Texts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int h) && h >= 1 && h <= heads ? h - 1 : -1;
            if (filamentHeads[i] < 0)
            {
                unsupported.Add(new ConfigUnsupportedReason(ConfigTables.FilamentMap, "S-CFG-001 3.1.5", i, "'" + fmap.Texts[i] + "' is not a head number"));
            }
        }

        // Target lengths, shared with the layering's overlay check (ConfigLayering).
        var counts = new LayoutCounts(
            heads,
            printerLayout,
            processLayout,
            filamentLayout,
            ColumnCount(effective, ConfigTables.PrinterFlowSupport),
            ColumnCount(effective, ConfigTables.ProcessFlowSupport),
            printerSlots.Count,
            processSlots.Count,
            filamentSlots.Count,
            fmap is { IsUnparsed: false, Shape: ValueShape.Vector } ? filaments : null,
            ColumnCount(effective, ConfigTables.FilamentFlowSupport));

        var tables = new SortedDictionary<string, PerHeadTable>(StringComparer.Ordinal);
        var ctx = new Context(effective, heads, counts, printerLayout, processLayout, printerSlots, processSlots, selected, columns, scope, diags, unsupported);
        foreach (EffectiveValue v in effective.Values)
        {
            if (v.Definition is null || ConfigTables.IsLayoutKey(v.Key))
            {
                continue;
            }

            switch (v.Definition.Expansion)
            {
                case VectorExpansion.PerExtruder:
                case VectorExpansion.PerExtruderSlot:
                case VectorExpansion.PrinterSlot:
                case VectorExpansion.ProcessSlot:
                case VectorExpansion.MachineLimits:
                    if (heads > 0 && BuildTable(ctx, v) is { } t)
                    {
                        tables[v.Key] = t;
                    }

                    break;
            }
        }

        var expanded = new ExpandedConfig(effective, heads, filaments, printerLayout, processLayout, filamentLayout, flowTypes, selected, filamentHeads, printerSlots, processSlots, filamentSlots, tables, diags, unsupported);

        // Length checks of the per-filament and fixed-length classes and the default-slot fallback.
        // Without filament_map N is unknown: per-filament keys are only carried, so no check applies.
        foreach (EffectiveValue v in effective.Values)
        {
            if (v.Definition is null || v.IsUnparsed || ConfigTables.IsLayoutKey(v.Key) || v.Count == 0)
            {
                continue;
            }

            VectorExpansion x = v.Definition.Expansion;
            if (x is not (VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot or VectorExpansion.FilamentPair
                or VectorExpansion.FilamentMatrix or VectorExpansion.FixedPair))
            {
                continue;
            }

            if (counts.TargetLength(x) is not int target)
            {
                continue;
            }

            if (!LayoutCounts.LengthFits(v.Count, target, LayoutCounts.AcceptsOneElement(x)))
            {
                // 按耗材两类照原版按下标取、越界取第 0 个，只记假定；定长类（每耗材 2 元、矩阵、两元素）原版按下标直接取、
                // 越界无定义，保留不支持。温度键同样照原版：越界的耗材取第 0 个元素的温度，
                // 与原版相同（耗材不换，只是温度取值；温度仍受校验器 V-B 温度规则约束）。
                if (x is (VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot) || OneElementSetIndexed(v))
                {
                    LengthAssumed(diags, v, target, scope);
                }
                else
                {
                    LengthMismatch(diags, unsupported, v, target, scope);
                    continue;
                }
            }

            if (x == VectorExpansion.PerFilamentSlot && v.Count != 1)
            {
                for (int i = 0; i < filaments; i++)
                {
                    if (filamentHeads[i] < 0)
                    {
                        continue; // filament_map names no head for this filament: already unsupported
                    }

                    HeadEntry? entry = expanded.GetFilamentEntry(v.Key, i, filamentHeads[i], out bool assumed);
                    if (entry is null)
                    {
                        unsupported.Add(new ConfigUnsupportedReason(v.Key, "S-CFG-001 3.6.4", WholeKey, "filament " + Num(i) + " has no slot"));
                    }
                    else if (assumed)
                    {
                        diags.AddMessage("W-CFG-ASSUMED.filament_no_slot_or_column", "S-CFG-001 3.6.4", v.Key, scope, entry.Value.Element, entry.Value.Text, new Messages.MessageArg("filament", Num(i)));
                    }
                }
            }
        }

        expanded.SealReasons();
        return expanded;
    }

    private static PerHeadTable? BuildTable(Context c, EffectiveValue v)
    {
        if (v.IsUnparsed)
        {
            return null;
        }

        int n = v.Count;
        VectorExpansion x = v.Definition!.Expansion;
        int perHead = x == VectorExpansion.MachineLimits ? 2 : 1;
        Func<int, int, int> index;
        switch (x)
        {
            case VectorExpansion.PerExtruder:
                index = (e, _) => e;
                break;
            case VectorExpansion.PerExtruderSlot when c.PrinterLayout == VectorLayout.A:
                index = (e, _) => e;
                break;
            case VectorExpansion.PerExtruderSlot:
            case VectorExpansion.PrinterSlot when c.PrinterLayout == VectorLayout.B:
                index = (e, _) => c.PrinterSlot(e);
                break;
            case VectorExpansion.PrinterSlot:
                index = (e, _) => ColumnIndex(c, ConfigTables.PrinterFlowSupport, e);
                break;
            case VectorExpansion.ProcessSlot when c.ProcessLayout == VectorLayout.B:
                index = (e, _) => c.ProcessSlot(e);
                break;
            case VectorExpansion.ProcessSlot:
                index = (e, _) => ColumnIndex(c, ConfigTables.ProcessFlowSupport, e);
                break;
            default: // MachineLimits: A = 2 elements; B = 2 per printer slot, slot s owns 2s and 2s+1.
                if (c.PrinterLayout == VectorLayout.A)
                {
                    index = (_, set) => set;
                }
                else
                {
                    index = (e, set) => c.PrinterSlot(e) is int s and >= 0 ? (2 * s) + set : -1;
                }

                break;
        }

        int target = c.Counts.TargetLength(x)!.Value;
        if (!LayoutCounts.LengthFits(n, target, true))
        {
            // 照原版按下标取、越界取第 0 个（见 PickOrFirst），只记假定。
            LengthAssumed(c.Diagnostics, v, target, c.Scope);
        }

        var entries = new HeadEntry?[c.Heads * perHead];
        if (n == 0)
        {
            // The empty vector: every head reads "no element"; the stage handles it.
            Array.Fill(entries, new HeadEntry(string.Empty, SlotSource.None, -1));
            return new PerHeadTable(v.Key, x, perHead, entries);
        }

        for (int e = 0; e < c.Heads; e++)
        {
            for (int set = 0; set < perHead; set++)
            {
                int i = n == 1 ? 0 : index(e, set);
                if (i < 0 || i >= n)
                {
                    // 照原版越界取第 0 个〔Lix Config.hpp〕。
                    c.Diagnostics.AddMessage("W-CFG-ASSUMED.head_no_element", "S-CFG-001 3.6.4", v.Key, c.Scope, 0, v.Texts[0], new Messages.MessageArg("head", Num(e)));
                    i = 0;
                }

                entries[(e * perHead) + set] = new HeadEntry(v.Texts[i], v.Sources[i], i);
            }
        }

        return new PerHeadTable(v.Key, x, perHead, entries);
    }

    /// <summary>
    /// 两元素定长键 <c>machine_min_extruding_rate</c>、<c>machine_min_travel_rate</c> 只写 1 个元素：照原版越界取第 0 个元素〔2.5.2 Config.hpp get_at〕，
    /// 只记假定（黄色），不拒切。这两个键只作模板变量提供，不进运动；导入别家打印机预设时常见。
    /// </summary>
    internal static bool OneElementSetIndexed(EffectiveValue v) =>
        v.Count == 1 && v.Definition?.Expansion == VectorExpansion.FixedPair && v.Key is "machine_min_extruding_rate" or "machine_min_travel_rate";

    private static void LengthMismatch(ConfigDiagnostics diags, List<ConfigUnsupportedReason> unsupported, EffectiveValue v, int target, string scope)
    {
        bool one = LayoutCounts.AcceptsOneElement(v.Definition!.Expansion);
        string detail = diags.AddMessage(
            "W-CFG-UNPARSED.length_mismatch", "S-CFG-001 3.1.6", v.Key, scope, -1, v.LineText(),
            new Messages.MessageArg("count", Num(v.Count)), new Messages.MessageArg("one", one ? "1" : null), new Messages.MessageArg("expected", Num(target))).Detail;
        unsupported.Add(new ConfigUnsupportedReason(v.Key, "S-CFG-001 3.1.6", WholeKey, detail));
    }

    private static void LengthAssumed(ConfigDiagnostics diags, EffectiveValue v, int target, string scope)
    {
        bool one = LayoutCounts.AcceptsOneElement(v.Definition!.Expansion);
        diags.AddMessage(
            "W-CFG-ASSUMED.length_by_index", "S-CFG-001 3.1.6", v.Key, scope, -1, v.LineText(),
            new Messages.MessageArg("count", Num(v.Count)), new Messages.MessageArg("one", one ? "1" : null), new Messages.MessageArg("expected", Num(target)));
    }

    private static int ColumnCount(EffectiveConfig cfg, string flowSupportKey) =>
        cfg.Get(flowSupportKey) is { IsUnparsed: false } fs ? fs.Count : 1;

    private static int ColumnIndex(Context c, string flowSupportKey, int head)
    {
        string? column = c.Columns[head];
        EffectiveValue? fs = c.Effective.Get(flowSupportKey);
        if (column is null || fs is null || fs.IsUnparsed)
        {
            return -1;
        }

        for (int i = 0; i < fs.Count; i++)
        {
            if (string.Equals(fs.Texts[i], column, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static string? HeadText(EffectiveValue? v, int head, int heads)
    {
        if (v is null || v.IsUnparsed || v.Shape != ValueShape.Vector)
        {
            return null;
        }

        // 照原版按下标取、越界取第 0 个（与 BuildTable 同一口径，布局推导与逐头生效值表一致）。
        string? t = v.Count == 0 ? null : head < v.Count ? v.Texts[head] : v.Texts[0];
        return t is null || ConfigLayering.IsNil(t) ? null : t;
    }

    private static void CheckColumns(EffectiveConfig cfg, string flowSupportKey, string scope, ConfigDiagnostics diags, List<ConfigUnsupportedReason> unsupported)
    {
        EffectiveValue? fs = cfg.Get(flowSupportKey);
        if (fs is null || fs.IsUnparsed)
        {
            return;
        }

        if (fs.Count == 0)
        {
            diags.AddMessage("W-CFG-UNPARSED.no_column", "S-CFG-001 3.1.6", flowSupportKey, scope, -1, string.Empty, new Messages.MessageArg("option", flowSupportKey));
            unsupported.Add(new ConfigUnsupportedReason(flowSupportKey, "S-CFG-001 3.1.6", WholeKey, "empty column list (3.1.6 item 4 (d) does not apply to layout keys)"));
            return;
        }

        var seen = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < fs.Count; i++)
        {
            if (!seen.Add(fs.Texts[i]))
            {
                diags.AddMessage("W-CFG-UNPARSED.duplicate_column", "S-CFG-001 3.1.6", flowSupportKey, scope, i, fs.Texts[i], new Messages.MessageArg("column", fs.Texts[i]));
                unsupported.Add(new ConfigUnsupportedReason(flowSupportKey, "S-CFG-001 3.1.6", i, "duplicate column (3.1.6 item 3)"));
                return;
            }
        }
    }

    private static Slots ReadSlots(EffectiveConfig cfg, string idKey, string variantKey, string scope, ConfigDiagnostics diags, List<ConfigUnsupportedReason> unsupported, bool process = false)
    {
        EffectiveValue? ids = cfg.Get(idKey);
        EffectiveValue? vars = cfg.Get(variantKey);
        // id 多于变体时照原版只取前 n 个（n = 变体数）〔Lix PrintConfig.cpp：has_complete_id_map 时按 get_at(index)、index < v_size〕。
        int n = vars is null || vars.IsUnparsed ? 0 : vars.Count;
        // 只对工艺槽位放宽（打印机、耗材槽位的等长由校验器 FilamentSlotFold 等另行依赖）。
        if (ids is null || vars is null || ids.IsUnparsed || vars.IsUnparsed || ids.Count < vars.Count || (!process && ids.Count != vars.Count) || n == 0)
        {
            diags.AddMessage("W-CFG-UNPARSED.slots_differ", "S-CFG-001 3.1.6", idKey, scope, -1, ids?.LineText(), new Messages.MessageArg("option", idKey), new Messages.MessageArg("variant_option", variantKey));
            unsupported.Add(new ConfigUnsupportedReason(idKey, "S-CFG-001 3.1.6", WholeKey, idKey + " / " + variantKey + " inconsistent or empty (3.1.6 item 3)"));
            return Slots.Empty;
        }

        if (ids.Count > n)
        {
            diags.AddMessage("W-CFG-ASSUMED.extra_slot_ids", "S-CFG-001 3.1.6", idKey, scope, -1, ids.LineText(), new Messages.MessageArg("option", idKey), new Messages.MessageArg("count", Num(ids.Count)), new Messages.MessageArg("variants", Num(n)));
        }

        int[] idArr = new int[n];
        string[] varArr = new string[n];
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        for (int s = 0; s < n; s++)
        {
            // 工艺槽位的 id 0 为宽布局的共享列〔Lix PerHeadProcess.hpp〕；打印机、耗材槽位照旧从 1 起。
            if (!int.TryParse(ids.Texts[s], NumberStyles.None, CultureInfo.InvariantCulture, out idArr[s]) || idArr[s] < (process ? 0 : 1))
            {
                diags.AddMessage(process ? "W-CFG-UNPARSED.slot_id_negative" : "W-CFG-UNPARSED.slot_id_not_positive", "S-CFG-001 3.1.6", idKey, scope, s, ids.Texts[s], new Messages.MessageArg("id", ids.Texts[s]));
                unsupported.Add(new ConfigUnsupportedReason(idKey, "S-CFG-001 3.1.6", s, "invalid slot id"));
                return Slots.Empty;
            }

            varArr[s] = vars.Texts[s];
            if (!seen.Add(ids.Texts[s] + "\n" + varArr[s]))
            {
                diags.AddMessage("W-CFG-UNPARSED.duplicate_slot", "S-CFG-001 3.1.6", idKey, scope, s, ids.Texts[s], new Messages.MessageArg("id", ids.Texts[s]), new Messages.MessageArg("variant", varArr[s]));
                unsupported.Add(new ConfigUnsupportedReason(idKey, "S-CFG-001 3.1.6", s, "duplicate slot"));
                return Slots.Empty;
            }
        }

        return new Slots(idArr, varArr);
    }

    /// <summary>上下限检查用的键 → 生效值文本（读不出的值不收）。</summary>
    private static Dictionary<string, string> RangeMap(EffectiveConfig effective)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (EffectiveValue v in effective.Values)
        {
            if (!v.IsUnparsed && v.Definition is not null && v.Count > 0)
            {
                map[v.Key] = string.Join(",", v.Texts);
            }
        }

        return map;
    }

    private static bool FirstInvalid(EffectiveValue v, out int slot)
    {
        bool inVector = v.Shape == ValueShape.Vector;
        for (int i = 0; i < v.Count; i++)
        {
            if (!ConfigTypes.TryParseElement(v.Definition!, v.Texts[i], inVector, out _, out _))
            {
                slot = inVector ? i : -1;
                return true;
            }
        }

        slot = -1;
        return false;
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    private const int WholeKey = ConfigUnsupportedReason.WholeKey;

    private sealed class Context
    {
        public Context(EffectiveConfig effective, int heads, LayoutCounts counts, VectorLayout printerLayout, VectorLayout processLayout, Slots printerSlots, Slots processSlots, string?[] selected, string?[] columns, string scope, ConfigDiagnostics diagnostics, List<ConfigUnsupportedReason> unsupported)
        {
            Effective = effective;
            Heads = heads;
            Counts = counts;
            PrinterLayout = printerLayout;
            ProcessLayout = processLayout;
            PrinterSlots = printerSlots;
            ProcessSlots = processSlots;
            Selected = selected;
            Columns = columns;
            Scope = scope;
            Diagnostics = diagnostics;
            Unsupported = unsupported;
        }

        public EffectiveConfig Effective { get; }

        public int Heads { get; }

        public LayoutCounts Counts { get; }

        public VectorLayout PrinterLayout { get; }

        public VectorLayout ProcessLayout { get; }

        public Slots PrinterSlots { get; }

        public Slots ProcessSlots { get; }

        public string?[] Selected { get; }

        public string?[] Columns { get; }

        public string Scope { get; }

        public ConfigDiagnostics Diagnostics { get; }

        public List<ConfigUnsupportedReason> Unsupported { get; }

        /// <summary>
        /// Printer slot of head e: id e+1 and the head's selected variant. A printer table without a slot of that variant for the head
        /// (a High Flow head on a preset that lists only Standard slots) reads the head's Standard slot, as the original does
        /// (printer_extruder_id only).
        /// </summary>
        public int PrinterSlot(int e)
        {
            if (Selected[e] is not { } v)
            {
                return -1;
            }

            int slot = PrinterSlots.Find(e + 1, v);
            string? standard = ConfigTables.FindByFlowType(ConfigTables.DefaultFlowType)?.VariantName;
            return slot < 0 && standard is not null && !string.Equals(v, standard, StringComparison.Ordinal) ? PrinterSlots.Find(e + 1, standard) : slot;
        }

        /// <summary>Process slot of head e; when only head 1 appears, that group applies to every head.</summary>
        public int ProcessSlot(int e) => ProcessSlots.ProcessSlotFor(e, Selected[e]);
    }
}
