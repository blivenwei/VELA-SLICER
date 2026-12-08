using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Config;

/// <summary>一个头为什么用这份工艺〔Lix PerHeadProcess.hpp <c>Reason</c>〕；整数值即 RC2 <c>processSources[].reason</c>。</summary>
internal enum PerHeadReason
{
    Off = 0,
    HomeSize = 1,
    Derived = 2,
    Explicit = 3,
    NoMachinePreset = 4,
    NoProcessPreset = 5,
    NoParent = 6,
    NotInstalled = 7,
    HighFlow = 8,
    Unfit = 9,
}

/// <summary>规则在哪一步定下该头的工艺〔Lix PerHeadProcess.hpp <c>Step</c>〕。</summary>
internal enum PerHeadStep
{
    SelectedPreset = 0,
    Chosen = 1,
    SameQuality = 2,
    ClassLadder = 3,
    SizeDefault = 4,
    FirstByName = 5,
    Pinned = 6,
}

/// <summary>一份工艺预设：名字、按原版装载的配置（<see cref="PresetCombiner.Loaded"/>）、是否系统预设。</summary>
internal sealed record PerHeadPreset(string Name, Dictionary<string, ConfigValue> Config, bool IsSystem)
{
    /// <summary>判兼容用的系统预设〔Lix PerHeadProcess.cpp <c>fits</c>：没有自己兼容名单的预设按其系统根判〕：系统预设为它自己，用户预设为其系统父预设；没有时 null。</summary>
    public ResolvedPreset? Root { get; init; }

    /// <summary>用户预设自己写了 <c>compatible_printers</c> 或条件：<see cref="Root"/> 为它自己，按它的名单与条件判。</summary>
    public bool OwnRestrictions { get; init; }
}

/// <summary>一个头的工艺来源〔Lix PerHeadProcess.hpp <c>Source</c>〕；选择器与 pinned 相关字段不在此（pinned 恒空）。</summary>
internal sealed class PerHeadSource
{
    public int Head { get; init; }

    public required PerHeadPreset Preset { get; set; }

    public bool Derived { get; set; }

    public PerHeadReason Reason { get; set; } = PerHeadReason.HomeSize;

    public PerHeadStep Step { get; set; } = PerHeadStep.SelectedPreset;

    public string ClassUsed { get; set; } = string.Empty;

    public List<string> ComposedKeys { get; } = [];

    public List<string> KeptKeys { get; } = [];

    /// <summary>该头哪些流量类型（NozzleVolumeType 整数）的列取自所选预设。</summary>
    public List<int> FallbackVariants { get; } = [];

    /// <summary>手选的预设没有该流量列、改用它自己 Standard 列的流量类型〔Lix <c>own_standard_variants</c>〕。</summary>
    public List<int> OwnStandardVariants { get; } = [];

    /// <summary>该头工程里手选的工艺名（<c>extruder_process_choice[h]</c>），没有时空。</summary>
    public string Chosen { get; init; } = string.Empty;

    /// <summary>该头读速度列的流量（NozzleVolumeType 整数，<c>effective_flow</c>）。</summary>
    public int Flow { get; init; }

    public bool FlowChosen { get; init; }

    /// <summary>High Flow 重选之前的同尺寸预设；线宽取它（<c>width_source</c>）。非派生时 null。</summary>
    public PerHeadPreset? SizePreset { get; set; }
}

/// <summary>各头的喷嘴尺寸与机器预设〔Lix NozzleFilamentPresets.cpp <c>head_state</c>〕。<see cref="HeadMachine"/> 的 null 表示该头用所选打印机（在编）。</summary>
internal sealed class PerHeadState
{
    public bool RuleOn { get; init; }

    public double[] HeadSize { get; init; } = [];

    public ResolvedPreset?[] HeadMachine { get; init; } = [];

    public double Home { get; init; }

    /// <summary>每槽的头（从 0 起），没有头时 -1。</summary>
    public int[] SlotHead { get; init; } = [];
}

/// <summary>逐头工艺组合的输入：相当于原版 PresetBundle 在 RC2 select-presets 里的那部分状态。</summary>
internal sealed class PerHeadInputs
{
    public required VendorPresets Vendor { get; init; }

    /// <summary>所选打印机预设（未覆盖）。</summary>
    public required ResolvedPreset PrinterPreset { get; init; }

    /// <summary>在编打印机配置（预设 + <c>printerOverrides</c>）。</summary>
    public required Dictionary<string, ConfigValue> Printer { get; init; }

    /// <summary>所选工艺（已保存的那份，不含 <c>processOverrides</c>）。</summary>
    public required PerHeadPreset Selected { get; init; }

    /// <summary>在编工艺配置（预设 + <c>processOverrides</c>）。</summary>
    public required Dictionary<string, ConfigValue> Edited { get; init; }

    /// <summary>所选工艺的系统父预设（系统预设即它自己）；没有时 null（NoParent）。</summary>
    public PerHeadPreset? Parent { get; init; }

    /// <summary>工程层（<c>nozzle_volume_type</c>、<c>filament_map</c>、<c>filament_map_mode</c> …）。</summary>
    public required IReadOnlyDictionary<string, ConfigValue> Project { get; init; }

    public required int Slots { get; init; }

    public bool FollowsNozzle { get; init; }

    public required ConfigDiagnostics Diagnostics { get; init; }

    /// <summary>键值按原版读入后的各元素文本（<c>vserialize</c>，比较编辑用）；由调用方注入（会话层的原版选项编解码）。</summary>
    public required Func<string, ConfigValue, string[]> CanonicalItems { get; init; }

    /// <summary>按名字找已装的工艺预设（系统或用户，可见与否）〔Lix PerHeadProcess.cpp <c>resolve_chosen</c>〕；没装时 null。未给时只认不出任何名字。</summary>
    public Func<string, PerHeadPreset?>? Resolve { get; init; }

    /// <summary>自带兼容名单或条件的用户预设与机器预设是否兼容（会话层的原版兼容判定）；未给时按不兼容。</summary>
    public Func<ResolvedPreset, ResolvedPreset, bool>? CompatibleOwn { get; init; }
}

/// <summary>工艺跟随喷嘴（原版 PerHeadProcess）：不同尺寸或 High Flow 的头从同尺寸的系统工艺取速度、加速度、jerk 与线宽，组合成每 (头 × 流量) 一列的工艺表。只做 RC2 select-presets 用得到的非 GUI
/// 部分；pinned（AppConfig）恒空。</summary>
internal static class PerHeadProcess
{
    private const string IdKey = "print_extruder_id";
    private const string VariantKey = "print_extruder_variant";
    private const string OverrideKey = "print_extruder_override";
    private const string SourceColumnKey = "print_extruder_source_column";
    private const string SourceFlowKey = "print_extruder_source_flow";
    private const string FlowCountKey = "print_extruder_flow_count";
    private const string ChoiceKey = "extruder_process_choice";
    private const string FlowChoiceKey = "extruder_process_flow";
    private const string DirectDrive = "Direct Drive";
    private const int Standard = 0;
    private const int HighFlow = 1;
    private const int Hybrid = 2;

    /// <summary>原版 EPSILON〔Lix libslic3r.h〕。</summary>
    internal const double Epsilon = 1e-4;

    /// <summary>不同尺寸的头从其尺寸的预设取的 41 个键〔Lix PerHeadProcess.cpp〕另加 Bambu 的 overhang_totally_speed，按字节序（原版 std::set 的次序）。</summary>
    internal static readonly string[] ComposedKeys = SortedOrdinal(
    [
        "initial_layer_speed", "initial_layer_infill_speed", "outer_wall_speed", "inner_wall_speed", "small_perimeter_speed",
        "sparse_infill_speed", "internal_solid_infill_speed", "top_surface_speed", "overhang_1_4_speed", "overhang_2_4_speed",
        "overhang_3_4_speed", "overhang_4_4_speed", "overhang_totally_speed", "bridge_speed", "internal_bridge_speed", "gap_infill_speed", "support_speed",
        "support_interface_speed",
        "default_acceleration", "bridge_acceleration", "initial_layer_acceleration", "outer_wall_acceleration",
        "inner_wall_acceleration", "sparse_infill_acceleration", "internal_solid_infill_acceleration", "top_surface_acceleration",
        "default_jerk", "outer_wall_jerk", "inner_wall_jerk", "infill_jerk", "top_surface_jerk", "initial_layer_jerk",
        "default_junction_deviation",
        "line_width", "initial_layer_line_width", "outer_wall_line_width", "inner_wall_line_width", "top_surface_line_width",
        "sparse_infill_line_width", "internal_solid_infill_line_width", "support_line_width", "bridge_line_width",
    ]);

    /// <summary>与流量无关的键（九个线宽）〔Lix PerHeadProcess.cpp <c>flow_independent_keys</c>〕。</summary>
    internal static readonly HashSet<string> FlowIndependentKeys = new(StringComparer.Ordinal)
    {
        "line_width", "initial_layer_line_width", "outer_wall_line_width", "inner_wall_line_width", "top_surface_line_width",
        "sparse_infill_line_width", "internal_solid_infill_line_width", "support_line_width", "bridge_line_width",
    };

    private static readonly HashSet<string> ComposedKeySet = new(ComposedKeys, StringComparer.Ordinal);

    private static List<string>? printVariantKeys;

    // ---------------------------------------------------------------- head_state

    /// <summary>
    /// 规则门与各头机器预设〔Lix NozzleFilamentPresets.cpp〕：FFF、多于一个喷嘴、不是单挤出机多材料、打印机厂商为 Snapmaker 时规则开。
    /// 头尺寸取在编打印机的 <c>nozzle_diameter</c>；与 home 尺寸（<c>printer_variant</c> 解析出的数）不同且同型号有该尺寸机器预设时取那份。
    /// 槽到头：<c>filament_map_mode</c> 为 Manual / Nozzle Manual 时按 <c>filament_map</c>，否则槽 i 对头 i；槽号不小于头数时没有头。
    /// </summary>
    internal static PerHeadState HeadState(PerHeadInputs inputs)
    {
        IReadOnlyList<string> diameters = Elements(inputs.Printer, "nozzle_diameter");
        if (diameters.Count <= 1 || Text(inputs.Printer, "single_extruder_multi_material") == "1"
            || !string.Equals(inputs.Vendor.Vendor, "Snapmaker", StringComparison.Ordinal))
        {
            return new PerHeadState();
        }

        var size = new double[diameters.Count];
        var machine = new ResolvedPreset?[diameters.Count];
        double home = ParseNozzleSize(Text(inputs.Printer, "printer_variant"));
        string model = Text(inputs.Printer, "printer_model");
        for (int h = 0; h < size.Length; h++)
        {
            size[h] = Number(diameters[h]);
            if (home <= 0 || SameSize(size[h], home) || size[h] <= 0 || model.Length == 0)
            {
                continue;
            }

            // 同型号、printer_variant 解析出该尺寸的机器预设：系统预设优先，取名字序第一个。叠进来的用户打印机不参与。
            foreach (ResolvedPreset p in inputs.Vendor.Printers)
            {
                if (!inputs.Vendor.IsUserPreset(p) && string.Equals(VendorPresets.RawString(p, "printer_model"), model, StringComparison.Ordinal)
                    && SameSize(ParseNozzleSize(VendorPresets.RawString(p, "printer_variant")), size[h]))
                {
                    if (!string.Equals(p.Name, inputs.PrinterPreset.Name, StringComparison.Ordinal))
                    {
                        machine[h] = p;
                    }

                    break;
                }
            }
        }

        var slotHead = new int[inputs.Slots];
        string mode = Text(inputs.Project, "filament_map_mode");
        bool binding = mode is "Manual" or "Nozzle Manual";
        IReadOnlyList<string> map = inputs.Project.TryGetValue("filament_map", out ConfigValue? fm) ? Elements(fm) : [];
        for (int s = 0; s < slotHead.Length; s++)
        {
            int head = s < size.Length ? s : 0;
            if (binding && s < map.Count && int.TryParse(map[s], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int m) && m >= 1 && m <= size.Length)
            {
                head = m - 1;
            }

            slotHead[s] = s >= size.Length ? -1 : head;
        }

        return new PerHeadState { RuleOn = true, HeadSize = size, HeadMachine = machine, Home = home, SlotHead = slotHead };
    }

    /// <summary>〔Lix NozzleFilamentPresets.cpp <c>parse_nozzle_size</c>〕：文本开头的数（"0.8HF" → 0.8），读不出或不大于 0 时 0。</summary>
    internal static double ParseNozzleSize(string text)
    {
        int end = 0;
        if (end < text.Length && text[end] is '+' or '-')
        {
            end++;
        }

        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.'))
        {
            end++;
        }

        return end > 0 && double.TryParse(text.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 ? v : 0;
    }

    internal static bool SameSize(double a, double b) => Math.Abs(a - b) < Epsilon;

    // ---------------------------------------------------------------- head_sources

    /// <summary>
    /// 每头的工艺来源〔Lix PerHeadProcess.cpp <c>compute_sources</c>，pinned 恒空〕：没有系统父预设 NoParent（手选也不生效）；
    /// 工程手选了已装、合该头尺寸（<see cref="Fits"/>）且不是所选的预设时 Explicit；偏好关 Off；该头用所选打印机时 HomeSize / NoMachinePreset；
    /// 手选即所选预设的异尺寸头 Explicit（不派生）；否则按规则（<see cref="SourceForHead"/>）取同尺寸的系统工艺，取不到 NoProcessPreset，
    /// 手选没装或不合时理由为 NotInstalled / Unfit。之后对 High Flow 头执行 High Flow 规则（手选的头不换）。规则关时为空。
    /// </summary>
    internal static List<PerHeadSource> HeadSources(PerHeadInputs inputs, PerHeadState state, Func<string, PerHeadPreset> load)
    {
        var out_ = new List<PerHeadSource>();
        if (!state.RuleOn)
        {
            return out_;
        }

        SortedSet<string> edited = AllEditedKeys(inputs);
        IReadOnlyList<string> heights = Elements(inputs.Printer, "extruder_layer_height");
        IReadOnlyList<string> choices = inputs.Project.TryGetValue(ChoiceKey, out ConfigValue? cv) ? Elements(cv) : [];
        for (int head = 0; head < state.HeadSize.Length; head++)
        {
            int flow = EffectiveFlow(inputs.Project, head);
            var source = new PerHeadSource
            {
                Head = head, Preset = inputs.Selected, Flow = flow, FlowChosen = flow != NozzleFlow(inputs.Project, head),
                Chosen = head < choices.Count ? choices[head] : string.Empty,
            };
            out_.Add(source);
            ResolvedPreset? machine = state.HeadMachine[head];
            bool homeSize = machine is null && (state.Home <= 0 || SameSize(state.HeadSize[head], state.Home));
            if (inputs.Parent is null)
            {
                source.Reason = PerHeadReason.NoParent;
                continue;
            }

            // 手选：没装或不合该头尺寸时留在工程里不生效，由规则出件（理由带过去）。
            PerHeadReason carried = PerHeadReason.Derived;
            bool sameAsSelected = false;
            if (source.Chosen.Length > 0)
            {
                PerHeadPreset? named = inputs.Resolve?.Invoke(source.Chosen);
                if (named is null)
                {
                    carried = PerHeadReason.NotInstalled;
                }
                else if (!Fits(inputs, state, named, head))
                {
                    carried = PerHeadReason.Unfit;
                }
                else if (string.Equals(named.Name, inputs.Selected.Name, StringComparison.Ordinal))
                {
                    source.Step = PerHeadStep.Chosen;
                    sameAsSelected = true;
                }
                else
                {
                    source.Step = PerHeadStep.Chosen;
                    source.Reason = PerHeadReason.Explicit;
                    source.Derived = true;
                    source.Preset = named;
                    SplitKeys(source, edited);
                    continue;
                }
            }

            if (!inputs.FollowsNozzle)
            {
                source.Reason = PerHeadReason.Off;
                continue;
            }

            if (machine is null)
            {
                source.Reason = homeSize ? PerHeadReason.HomeSize : PerHeadReason.NoMachinePreset;
                continue;
            }

            if (sameAsSelected)
            {
                // 手选即所选预设的异尺寸头（选定之后换了打印机）：手选生效，组合为空。
                source.Reason = PerHeadReason.Explicit;
                continue;
            }

            double preferred = head < heights.Count ? Number(heights[head]) : 0;
            PerHeadPreset? byRule = SourceForHead(inputs, machine, preferred, null, load, out PerHeadStep step, out string classUsed);
            if (byRule is null)
            {
                source.Reason = PerHeadReason.NoProcessPreset;
                continue;
            }

            source.Preset = byRule;
            source.Derived = true;
            source.Reason = carried;
            source.Step = step;
            source.ClassUsed = classUsed;
            SplitKeys(source, edited);
        }

        foreach (PerHeadSource source in out_)
        {
            source.SizePreset = source.Derived ? source.Preset : null;
        }

        // High Flow 规则：有效流量为 High Flow、来源没有 High Flow 列的头，改取同尺寸中有 High Flow 列的预设；线宽仍取 SizePreset。
        if (inputs.FollowsNozzle && inputs.Parent is not null)
        {
            foreach (PerHeadSource source in out_)
            {
                if (source.Flow != HighFlow || source.Step is PerHeadStep.Chosen or PerHeadStep.Pinned
                    || source.Reason is not (PerHeadReason.HomeSize or PerHeadReason.Derived or PerHeadReason.NotInstalled or PerHeadReason.Unfit))
                {
                    continue;
                }

                int head = source.Head;
                bool has = source.Derived
                    ? ColumnForHead(source.Preset.Config, head, HighFlow, inputs.Printer) >= 0
                    : HasHighFlowValues(inputs.Edited, head, inputs.Printer);
                if (has)
                {
                    continue;
                }

                double preferred = head < heights.Count ? Number(heights[head]) : 0;
                PerHeadPreset? byRule = SourceForHead(inputs, state.HeadMachine[head], preferred, p => ColumnForHead(p.Config, head, HighFlow, inputs.Printer) >= 0, load,
                    out PerHeadStep step, out string classUsed);
                if (byRule is null)
                {
                    continue;
                }

                source.Preset = byRule;
                source.Derived = true;
                source.Reason = PerHeadReason.HighFlow;
                source.Step = step;
                source.ClassUsed = classUsed;
                SplitKeys(source, edited);
            }
        }

        return out_;
    }

    /// <summary>逐头组合是否要算〔Lix PerHeadProcess.cpp <c>active</c>〕：偏好开，或工程有手选，或有生效的流量选择（<see cref="EffectiveFlow"/> 与喷嘴自身流量不同）。</summary>
    internal static bool Active(bool followsNozzle, IReadOnlyDictionary<string, ConfigValue> project)
    {
        if (followsNozzle)
        {
            return true;
        }

        if (project.TryGetValue(ChoiceKey, out ConfigValue? choices))
        {
            foreach (string c in Elements(choices))
            {
                if (c.Length > 0)
                {
                    return true;
                }
            }
        }

        IReadOnlyList<string> flows = project.TryGetValue(FlowChoiceKey, out ConfigValue? fv) ? Elements(fv) : [];
        for (int head = 0; head < flows.Count; head++)
        {
            if (flows[head].Length > 0 && EffectiveFlow(project, head) != NozzleFlow(project, head))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 该头读速度列的流量〔Lix PerHeadProcess.cpp <c>effective_flow</c>〕：<c>extruder_process_flow[h]</c> 为 "Standard" 或 "High Flow"、且该头喷嘴
    /// （按存的类型，Hybrid 也算）供得出该流量时取它，否则喷嘴自身的流量（<see cref="NozzleFlow"/>）。
    /// </summary>
    internal static int EffectiveFlow(IReadOnlyDictionary<string, ConfigValue> project, int head)
    {
        int own = NozzleFlow(project, head);
        IReadOnlyList<string> entries = project.TryGetValue(FlowChoiceKey, out ConfigValue? v) ? Elements(v) : [];
        if (head >= entries.Count || entries[head] is not ("Standard" or "High Flow"))
        {
            return own;
        }

        int wanted = entries[head] == "Standard" ? Standard : HighFlow;
        IReadOnlyList<string> stored = project.TryGetValue("nozzle_volume_type", out ConfigValue? t) ? Elements(t) : [];
        int nozzle = head < stored.Count ? VolumeTypeOf(stored[head]) : Standard;
        return wanted == Standard || nozzle is HighFlow or Hybrid ? wanted : own;
    }

    /// <summary>手选的预设是否合该头〔Lix PerHeadProcess.cpp <c>fits</c>〕：该头用所选打印机而尺寸不是 home 尺寸时不合；否则按预设的系统根（<see
    /// cref="PerHeadPreset.Root"/>）与该头机器预设（没有时所选打印机）判兼容。</summary>
    private static bool Fits(PerHeadInputs inputs, PerHeadState state, PerHeadPreset preset, int head)
    {
        if (head >= state.HeadSize.Length)
        {
            return false;
        }

        ResolvedPreset? machine = state.HeadMachine[head];
        if (machine is null && !(state.Home <= 0 || SameSize(state.HeadSize[head], state.Home)))
        {
            return false;
        }

        if (preset.Root is not { } root)
        {
            return false;
        }

        return preset.OwnRestrictions
            ? inputs.CompatibleOwn?.Invoke(root, machine ?? inputs.PrinterPreset) ?? false
            : Contains(inputs.Vendor.CompatiblePrinters(root), machine?.Name ?? inputs.PrinterPreset.Name);
    }

    private static void SplitKeys(PerHeadSource source, SortedSet<string> edited)
    {
        source.ComposedKeys.Clear();
        source.KeptKeys.Clear();
        foreach (string key in ComposedKeys)
        {
            (edited.Contains(key) ? source.KeptKeys : source.ComposedKeys).Add(key);
        }
    }

    /// <summary>在编工艺相对系统父预设改过的组合键〔Lix PerHeadProcess.cpp <c>all_edited_keys</c>〕：只比共享列（narrow
    /// 时全部列），一边缺键、长度不同且内容不等都算编辑；元素按原版读入后的写法比较。没有系统父预设时为空。</summary>
    internal static SortedSet<string> AllEditedKeys(PerHeadInputs inputs)
    {
        var out_ = new SortedSet<string>(StringComparer.Ordinal);
        if (inputs.Parent is not { } parent)
        {
            return out_;
        }

        Dictionary<string, ConfigValue> edited = inputs.Edited;
        Layout layout = LayoutOf(edited);
        bool wide = layout.Ids.Contains(0);
        var shared = new List<int>();
        for (int c = 0; c < layout.Ids.Count; c++)
        {
            if (!wide || layout.Ids[c] == 0)
            {
                shared.Add(c);
            }
        }

        foreach (string key in ComposedKeys)
        {
            bool hasMine = edited.TryGetValue(key, out ConfigValue? mine);
            bool hasTheirs = parent.Config.TryGetValue(key, out ConfigValue? theirs);
            if (!hasMine || !hasTheirs)
            {
                if (hasMine != hasTheirs)
                {
                    out_.Add(key);
                }

                continue;
            }

            string[] a = inputs.CanonicalItems(key, mine!);
            string[] b = inputs.CanonicalItems(key, theirs!);

            // 宽的在编工艺比窄的父预设：父预设按在编工艺的布局重排后比共享列〔reference_in_layout_of；relayout 的列遍历：
            // 父预设没有共享列时取同变体的第一列，没有时第 0 列〕。
            if (wide && a.Length == layout.Ids.Count && a.Length > b.Length && b.Length > 0)
            {
                Layout theirsLayout = LayoutOf(parent.Config);
                if (!theirsLayout.Ids.Contains(0) && theirsLayout.Size == b.Length)
                {
                    foreach (int c in shared)
                    {
                        int from = 0;
                        for (int k = 0; k < theirsLayout.Size; k++)
                        {
                            if (theirsLayout.Variants[k] == layout.Variants[c])
                            {
                                from = k;
                                break;
                            }
                        }

                        if (a[c] != b[from])
                        {
                            out_.Add(key);
                            break;
                        }
                    }

                    continue;
                }
            }

            if (shared.Count == 0 || a.Length != b.Length)
            {
                if (!a.AsSpan().SequenceEqual(b))
                {
                    out_.Add(key);
                }

                continue;
            }

            foreach (int c in shared)
            {
                if (c < a.Length && c < b.Length && a[c] != b[c])
                {
                    out_.Add(key);
                    break;
                }
            }
        }

        return out_;
    }

    /// <summary>
    /// 按规则为一个头取同尺寸的系统工艺〔Lix PerHeadProcess.cpp <c>source_for_head</c>，不带 explicit_name〕：候选为与该头机器预设兼容、
    /// 名字不同于所选的系统工艺（名字序）；先按质量类阶梯取层高最近者（相等取薄），有 <paramref name="accept"/> 时再在全部候选里取最近者，
    /// 然后机器预设的 <c>default_print_profile</c>，最后第一个候选。都没有时 null。
    /// </summary>
    private static PerHeadPreset? SourceForHead(PerHeadInputs inputs, ResolvedPreset? machine, double preferred, Func<PerHeadPreset, bool>? accept,
        Func<string, PerHeadPreset> load, out PerHeadStep step, out string classUsed)
    {
        step = PerHeadStep.SelectedPreset;
        classUsed = string.Empty;
        string machineName = machine?.Name ?? inputs.PrinterPreset.Name;
        var candidates = new List<PerHeadPreset>();
        foreach (ResolvedPreset p in inputs.Vendor.Processes)
        {
            if (string.Equals(p.Name, inputs.Selected.Name, StringComparison.Ordinal) || !Contains(inputs.Vendor.CompatiblePrinters(p), machineName))
            {
                continue;
            }

            PerHeadPreset candidate = load(p.Name);
            if (accept is null || accept(candidate))
            {
                candidates.Add(candidate);
            }
        }

        double target = preferred > 0 ? preferred : LayerHeight(inputs.Selected.Config);
        string quality = QualityClassOfSelected(inputs);
        foreach (string className in ClassLadder(quality))
        {
            var ofClass = new List<PerHeadPreset>();
            foreach (PerHeadPreset c in candidates)
            {
                if (QualityClass(c.Name) == className)
                {
                    ofClass.Add(c);
                }
            }

            if (NearestHeight(ofClass, target) is { } nearest)
            {
                step = className == quality ? PerHeadStep.SameQuality : PerHeadStep.ClassLadder;
                classUsed = className;
                return nearest;
            }
        }

        if (accept is not null && NearestHeight(candidates, target) is { } any)
        {
            step = PerHeadStep.ClassLadder;
            classUsed = QualityClass(any.Name);
            return any;
        }

        string defaultName = machine is null ? Text(inputs.Printer, "default_print_profile") : VendorPresets.RawString(machine, "default_print_profile");
        if (defaultName.Length > 0 && !string.Equals(defaultName, inputs.Selected.Name, StringComparison.Ordinal))
        {
            foreach (ResolvedPreset p in inputs.Vendor.Processes)
            {
                if (string.Equals(p.Name, defaultName, StringComparison.Ordinal))
                {
                    PerHeadPreset d = load(p.Name);
                    if (accept is null || accept(d))
                    {
                        step = PerHeadStep.SizeDefault;
                        return d;
                    }
                }
            }
        }

        if (candidates.Count > 0)
        {
            step = PerHeadStep.FirstByName;
            return candidates[0];
        }

        return null;
    }

    /// <summary>质量类〔Lix PerHeadProcess.cpp <c>quality_class</c>〕：" @" 之前的部分去掉开头的层高记号（数字和点，可带 "mm"，后接一个空格）；没有 " @" 时为空；不以数字开头时取整段。</summary>
    internal static string QualityClass(string name)
    {
        int at = name.IndexOf(" @", StringComparison.Ordinal);
        if (at < 0)
        {
            return string.Empty;
        }

        string head = name[..at];
        int pos = 0;
        while (pos < head.Length && (char.IsAsciiDigit(head[pos]) || head[pos] == '.'))
        {
            pos++;
        }

        if (pos == 0)
        {
            return head;
        }

        if (string.CompareOrdinal(head, pos, "mm", 0, 2) == 0 && pos + 2 <= head.Length)
        {
            pos += 2;
        }

        return pos >= head.Length || head[pos] != ' ' ? string.Empty : head[(pos + 1)..];
    }

    /// <summary>所选工艺的质量类；名字取不到类、又不是系统预设时取其系统父预设的。</summary>
    private static string QualityClassOfSelected(PerHeadInputs inputs)
    {
        string q = QualityClass(inputs.Selected.Name);
        if (q.Length > 0 || inputs.Selected.IsSystem)
        {
            return q;
        }

        return inputs.Parent is { } parent ? QualityClass(parent.Name) : string.Empty;
    }

    /// <summary>质量类阶梯：Standard 只试自己；High Quality 与 Color Mixing 试 High Quality、Standard；其他类试自己、Standard。</summary>
    private static string[] ClassLadder(string quality) => quality switch
    {
        "Standard" => ["Standard"],
        "High Quality" or "Color Mixing" => ["High Quality", "Standard"],
        _ => [quality, "Standard"],
    };

    /// <summary>层高最接近 <paramref name="target"/> 的候选，距离在 EPSILON 内算相等、取更薄的；没有时 null。</summary>
    private static PerHeadPreset? NearestHeight(List<PerHeadPreset> candidates, double target)
    {
        PerHeadPreset? nearest = null;
        foreach (PerHeadPreset c in candidates)
        {
            if (nearest is null)
            {
                nearest = c;
                continue;
            }

            double distance = Math.Abs(LayerHeight(c.Config) - target);
            double best = Math.Abs(LayerHeight(nearest.Config) - target);
            if (distance < best - Epsilon || (Math.Abs(distance - best) < Epsilon && LayerHeight(c.Config) < LayerHeight(nearest.Config)))
            {
                nearest = c;
            }
        }

        return nearest;
    }

    private static double LayerHeight(Dictionary<string, ConfigValue> config) => Number(Text(config, "layer_height"));

    /// <summary>该头喷嘴的流量〔<c>nozzle_flow</c>〕：工程 <c>nozzle_volume_type[h]</c>，Hybrid 按 Standard，越界时 Standard。</summary>
    private static int NozzleFlow(IReadOnlyDictionary<string, ConfigValue> project, int head)
    {
        IReadOnlyList<string> flows = project.TryGetValue("nozzle_volume_type", out ConfigValue? v) ? Elements(v) : [];
        int t = head < flows.Count ? VolumeTypeOf(flows[head]) : Standard;
        return t == Hybrid ? Standard : t;
    }

    // ---------------------------------------------------------------- compose

    /// <summary>
    /// 在未展开的配置 <paramref name="full"/> 上组合每 (头 × 流量) 一列的工艺表〔Lix PerHeadProcess.cpp <c>compose</c>〕。没有派生头或组合列为空时返回 false、
    /// <paramref name="full"/> 不变。组合键（不含 <paramref name="edited"/>）未被所选预设按头标记时：线宽取宽度来源的 Standard 共享列，其余取派生源对该头该流量的列
    /// （源没有该流量列时记入 FallbackVariants、改用所选预设的列）；其余键都按所选预设的列重排。写入 <c>print_extruder_id</c> / <c>print_extruder_variant</c> 与三个临时键。
    /// </summary>
    internal static bool Compose(Dictionary<string, ConfigValue> full, SortedSet<string> edited, List<PerHeadSource> sources)
    {
        bool any = false;
        foreach (PerHeadSource s in sources)
        {
            any = any || (s.Derived && s.ComposedKeys.Count > 0) || s.FlowChosen;
        }

        if (!any)
        {
            return false;
        }

        List<Column> columns = ComposedColumns(full);
        if (columns.Count == 0)
        {
            return false;
        }

        int heads = Math.Max(1, Elements(full, "nozzle_diameter").Count);
        int LookupFlow(Column column) => column.Head < sources.Count && sources[column.Head].FlowChosen ? sources[column.Head].Flow : column.VolumeType;

        // 所选预设中代替每个组合列的列：按改写之前的布局用列遍历同一套查找解析；wide 时没有该流量列取该头自己的第一列，仍没有时 0。
        bool wide = LayoutOf(full).Ids.Contains(0);
        var sourceColumns = new List<int>(columns.Count);
        foreach (Column column in columns)
        {
            int index = PresetCombiner.IndexForExtruder(full, column.Head + 1, IdKey, HeadExtruderType(full, column.Head, heads), TypeName(LookupFlow(column)), VariantKey);
            if (index < 0 && wide && HeadColumns(full, column.Head) is { Count: > 0 } own)
            {
                index = own[0];
            }

            sourceColumns.Add(index >= 0 ? index : 0);
        }

        // 派生头的源预设列：没有该流量的列时，手选的预设用它自己的 Standard 共享列（记入 OwnStandardVariants），自动来源记入
        // FallbackVariants、改用所选预设的列。
        var presetColumns = new int[columns.Count];
        for (int c = 0; c < columns.Count; c++)
        {
            presetColumns[c] = -1;
            Column column = columns[c];
            if (column.Head >= sources.Count || !sources[column.Head].Derived)
            {
                continue;
            }

            PerHeadSource source = sources[column.Head];
            int index = SourceColumn(source.Preset.Config, column.Head, LookupFlow(column), full);
            if (index < 0 && source.Step is PerHeadStep.Chosen or PerHeadStep.Pinned)
            {
                index = SharedColumn(source.Preset.Config, Standard);
                if (!source.OwnStandardVariants.Contains(column.VolumeType))
                {
                    source.OwnStandardVariants.Add(column.VolumeType);
                }
            }
            else if (index < 0 && !source.FallbackVariants.Contains(column.VolumeType))
            {
                source.FallbackVariants.Add(column.VolumeType);
            }

            presetColumns[c] = index;
        }

        // 所选预设的流量空间：每个组合列的源列在共享列中的位置。
        List<string> flowSpace = FlowSpaceVariants(full);
        var sourceFlow = new List<int>(columns.Count);
        Layout selectedLayout = LayoutOf(full);
        for (int c = 0; c < columns.Count; c++)
        {
            int s = sourceColumns[c];
            sourceFlow.Add(s < selectedLayout.Size ? flowSpace.IndexOf(selectedLayout.Variants[s]) : -1);
        }

        // 所选预设的 marker 另存：下面的循环连 marker 一起改写成组合布局。
        List<string> markerSnapshot = full.TryGetValue(OverrideKey, out ConfigValue? marker) ? [.. Elements(marker)] : [];
        var presetWidths = new SortedSet<string>[columns.Count];
        for (int c = 0; c < columns.Count; c++)
        {
            presetWidths[c] = new SortedSet<string>(StringComparer.Ordinal);
        }

        foreach (string key in PrintVariantKeys())
        {
            if (key is IdKey or VariantKey || !full.TryGetValue(key, out ConfigValue? original) || Elements(original).Count == 0)
            {
                continue;
            }

            IReadOnlyList<string> selected = Elements(original);
            bool composed = ComposedKeySet.Contains(key) && !edited.Contains(key);
            bool width = FlowIndependentKeys.Contains(key);
            var items = new List<string>(columns.Count);
            for (int c = 0; c < columns.Count; c++)
            {
                Column column = columns[c];
                IReadOnlyList<string> from = selected;
                int index = sourceColumns[c];
                bool marked = IsMarked(markerSnapshot, index, key);
                if (composed && !marked && width)
                {
                    if (column.Head < sources.Count && WidthSource(sources[column.Head]) is { } ws
                        && ws.Config.TryGetValue(key, out ConfigValue? wv) && Elements(wv).Count > 0)
                    {
                        from = Elements(wv);
                        index = SharedColumn(ws.Config, Standard);
                        if (!ws.IsSystem)
                        {
                            presetWidths[c].Add(key);
                        }
                    }
                }
                else if (composed && !marked && presetColumns[c] >= 0
                    && sources[column.Head].Preset.Config.TryGetValue(key, out ConfigValue? pv) && Elements(pv).Count > 0)
                {
                    from = Elements(pv);
                    index = presetColumns[c];
                }

                items.Add(index >= 0 && index < from.Count ? from[index] : from[0]);
            }

            full[key] = ConfigValue.Vector(items);
        }

        // 来自用户预设的线宽在该列 marker 里算作"为该头设的值"。
        if (full.TryGetValue(OverrideKey, out ConfigValue? composedMarker) && Elements(composedMarker).Count == columns.Count)
        {
            var entries = new List<string>(Elements(composedMarker));
            for (int c = 0; c < columns.Count; c++)
            {
                if (presetWidths[c].Count == 0)
                {
                    continue;
                }

                foreach (string k in SplitMarker(entries[c]))
                {
                    presetWidths[c].Add(k);
                }

                entries[c] = string.Join(',', presetWidths[c]);
            }

            full[OverrideKey] = ConfigValue.Vector(entries);
        }

        var ids = new List<string>(columns.Count);
        var variants = new List<string>(columns.Count);
        foreach (Column column in columns)
        {
            ids.Add((column.Head + 1).ToString(CultureInfo.InvariantCulture));
            variants.Add(column.Variant);
        }

        full[IdKey] = ConfigValue.Vector(ids);
        full[VariantKey] = ConfigValue.Vector(variants);
        full[SourceColumnKey] = ConfigValue.Vector(Texts(sourceColumns));
        full[SourceFlowKey] = ConfigValue.Vector(Texts(sourceFlow));
        full[FlowCountKey] = ConfigValue.Scalar(flowSpace.Count.ToString(CultureInfo.InvariantCulture));
        return true;
    }

    /// <summary>头的线宽来源〔<c>width_source</c>〕：非派生 null（所选预设）；手选的头取手选的预设；High Flow 重选的头取 SizePreset（home 头为 null）；其余取来源预设。</summary>
    private static PerHeadPreset? WidthSource(PerHeadSource source)
    {
        if (!source.Derived)
        {
            return null;
        }

        if (source.Step == PerHeadStep.Chosen)
        {
            return source.Preset;
        }

        return source.Reason == PerHeadReason.HighFlow ? source.SizePreset : source.Preset;
    }

    /// <summary>
    /// 组合列〔<c>composed_columns</c>〕：每头一列（流量取 <c>nozzle_volume_type[h]</c>），变体为 "&lt;驱动&gt; &lt;流量&gt;"；头数不超过 1 时为空。
    /// 每头多个子喷嘴（<c>extruder_nozzle_stats</c>）与 Hybrid 的每头多列不支持，抛 <see cref="PerHeadCompositionException"/>。
    /// </summary>
    private static List<Column> ComposedColumns(Dictionary<string, ConfigValue> full)
    {
        var columns = new List<Column>();
        int heads = Elements(full, "nozzle_diameter").Count;
        if (heads <= 1)
        {
            return columns;
        }

        IReadOnlyList<string> stats = Elements(full, "extruder_nozzle_stats");
        if (stats.Count == heads)
        {
            foreach (string s in stats)
            {
                if (s.Length > 0)
                {
                    throw new PerHeadCompositionException(SeveralNozzlesMessage);
                }
            }
        }

        IReadOnlyList<string> flows = Elements(full, "nozzle_volume_type");
        if (flows.Count == 0)
        {
            return columns;
        }

        for (int h = 0; h < heads; h++)
        {
            int flow = VolumeTypeOf(h < flows.Count ? flows[h] : flows[0]);
            if (flow == Hybrid)
            {
                throw new PerHeadCompositionException(SeveralNozzlesMessage);
            }

            columns.Add(new Column(h, flow, HeadExtruderType(full, h, heads) + " " + TypeName(flow)));
        }

        return columns;
    }

    /// <summary>每头多个子喷嘴（<c>extruder_nozzle_stats</c>、Hybrid）时的 Unsupported 消息。</summary>
    internal const string SeveralNozzlesMessage = "Tool heads with several nozzles (extruder_nozzle_stats or Hybrid nozzle volume type) are not supported by SliceCore yet.";

    /// <summary>头的驱动类型〔<c>head_extruder_type</c>〕：未展开的配置每个打印机变体列一项 <c>extruder_type</c>，按 <c>printer_extruder_id</c> 取该头第一列。</summary>
    private static string HeadExtruderType(Dictionary<string, ConfigValue> config, int head, int heads)
    {
        IReadOnlyList<string> types = Elements(config, "extruder_type");
        if (types.Count == 0)
        {
            return DirectDrive;
        }

        if (types.Count != heads && Elements(config, "printer_extruder_id") is { } ids && ids.Count == types.Count)
        {
            for (int c = 0; c < ids.Count; c++)
            {
                if (IntOf(ids[c]) == head + 1)
                {
                    return types[c];
                }
            }
        }

        return head < types.Count ? types[head] : types[0];
    }

    /// <summary>〔<c>column_for_head</c>〕：工艺 <paramref name="process"/> 中第 <paramref name="head"/> 头该流量的列；只有一列且流量对得上时取它；没有时 -1。</summary>
    private static int ColumnForHead(Dictionary<string, ConfigValue> process, int head, int type, Dictionary<string, ConfigValue> printer)
    {
        int heads = Math.Max(1, Elements(printer, "nozzle_diameter").Count);
        int index = PresetCombiner.IndexForExtruder(process, head + 1, IdKey, HeadExtruderType(printer, head, heads), TypeName(type), VariantKey);
        if (index < 0 && Elements(process, VariantKey) is { Count: 1 } variants && VariantNamesType(variants[0], type))
        {
            index = 0;
        }

        return index;
    }

    /// <summary>〔<c>source_column</c>〕：wide 的源只读流量对得上的共享列，否则同 <see cref="ColumnForHead"/>。</summary>
    private static int SourceColumn(Dictionary<string, ConfigValue> source, int head, int type, Dictionary<string, ConfigValue> printer)
    {
        Layout layout = LayoutOf(source);
        if (layout.Ids.Contains(0))
        {
            int shared = SharedColumn(source, type);
            return shared >= 0 && shared < layout.Size && VariantNamesType(layout.Variants[shared], type) ? shared : -1;
        }

        return ColumnForHead(source, head, type, printer);
    }

    private static bool HasHighFlowValues(Dictionary<string, ConfigValue> process, int head, Dictionary<string, ConfigValue> printer)
    {
        if (LayoutOf(process).Ids.Contains(0))
        {
            foreach (string v in SharedVariants(process))
            {
                if (VariantNamesType(v, HighFlow))
                {
                    return true;
                }
            }

            return false;
        }

        return ColumnForHead(process, head, HighFlow, printer) >= 0;
    }

    // ---------------------------------------------------------------- 布局

    private sealed record Column(int Head, int VolumeType, string Variant);

    private sealed record Layout(List<int> Ids, IReadOnlyList<string> Variants)
    {
        public int Size => Ids.Count;
    }

    /// <summary>〔<c>layout_of</c>〕：ids 长度与 variants 不同时全按 1。</summary>
    private static Layout LayoutOf(Dictionary<string, ConfigValue> config)
    {
        if (!config.TryGetValue(VariantKey, out ConfigValue? v))
        {
            return new Layout([], []);
        }

        IReadOnlyList<string> variants = Elements(v);
        var ids = new List<int>(variants.Count);
        IReadOnlyList<string> idText = Elements(config, IdKey);
        for (int c = 0; c < variants.Count; c++)
        {
            ids.Add(idText.Count == variants.Count ? IntOf(idText[c]) : 1);
        }

        return new Layout(ids, variants);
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

    private static bool IdsNameHeads(List<int> ids)
    {
        int first = 0;
        foreach (int id in ids)
        {
            if (id > 0)
            {
                if (first > 0 && id != first)
                {
                    return true;
                }

                first = id;
            }
        }

        return false;
    }

    private static List<string> SharedVariants(Dictionary<string, ConfigValue> config)
    {
        Layout layout = LayoutOf(config);
        var out_ = new List<string>();
        bool wide = layout.Ids.Contains(0);
        bool heads = IdsNameHeads(layout.Ids);
        for (int c = 0; c < layout.Size; c++)
        {
            if (wide ? layout.Ids[c] == 0 : !heads || !out_.Contains(layout.Variants[c]))
            {
                out_.Add(layout.Variants[c]);
            }
        }

        return out_;
    }

    /// <summary>〔<c>flow_space_variants</c>〕：wide 时共享变体；按头分列时为空；同一流量两列时为空。</summary>
    private static List<string> FlowSpaceVariants(Dictionary<string, ConfigValue> config)
    {
        Layout layout = LayoutOf(config);
        if (layout.Size == 0)
        {
            return [];
        }

        if (layout.Ids.Contains(0))
        {
            return SharedVariants(config);
        }

        if (IdsNameHeads(layout.Ids))
        {
            return [];
        }

        var out_ = new List<string>();
        foreach (string v in layout.Variants)
        {
            if (out_.Contains(v))
            {
                return [];
            }

            out_.Add(v);
        }

        return out_;
    }

    /// <summary>〔<c>shared_column</c>〕：同流量的 id 0 列，否则第一个 id 0 列；narrow 的流量布局取该流量的列；都没有时 0。</summary>
    private static int SharedColumn(Dictionary<string, ConfigValue> config, int type)
    {
        Layout layout = LayoutOf(config);
        if (layout.Size == 0)
        {
            return 0;
        }

        int firstShared = -1;
        for (int c = 0; c < layout.Size; c++)
        {
            if (layout.Ids[c] == 0)
            {
                if (VariantNamesType(layout.Variants[c], type))
                {
                    return c;
                }

                if (firstShared < 0)
                {
                    firstShared = c;
                }
            }
        }

        if (firstShared >= 0)
        {
            return firstShared;
        }

        if (!IdsNameHeads(layout.Ids))
        {
            for (int c = 0; c < layout.Size; c++)
            {
                if (VariantNamesType(layout.Variants[c], type))
                {
                    return c;
                }
            }
        }

        return 0;
    }

    /// <summary>〔<c>variant_names_type</c>〕：Direct Drive 或 Bowden 的该流量（Hybrid 按 Standard）。</summary>
    private static bool VariantNamesType(string variant, int type)
    {
        string name = TypeName(type == Hybrid ? Standard : type);
        return variant == DirectDrive + " " + name || variant == "Bowden " + name;
    }

    private static bool IsMarked(List<string> marker, int column, string key)
    {
        if (column < 0 || column >= marker.Count)
        {
            return false;
        }

        foreach (string k in SplitMarker(marker[column]))
        {
            if (k == key)
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> SplitMarker(string entry)
    {
        var out_ = new List<string>();
        foreach (string part in entry.Split(','))
        {
            string k = part.Replace(" ", string.Empty, StringComparison.Ordinal);
            if (k.Length > 0)
            {
                out_.Add(k);
            }
        }

        return out_;
    }

    /// <summary>工艺的变体键（原版 <c>print_options_with_variant</c>，55 个）。</summary>
    private static List<string> PrintVariantKeys()
    {
        if (printVariantKeys is null)
        {
            var keys = new List<string>();
            foreach (string key in LixDefaults.KeysOfPresetType(PresetCombiner.Print))
            {
                if (LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Load.Variant == "print")
                {
                    keys.Add(key);
                }
            }

            printVariantKeys = keys;
        }

        return printVariantKeys;
    }

    // ---------------------------------------------------------------- 文本与值

    /// <summary>流量名（"Standard"、"High Flow" …）→ NozzleVolumeType 整数；不认识时 Standard。</summary>
    internal static int VolumeTypeOf(string name)
    {
        for (int t = 0; PresetCombiner.VolumeTypeName(t) is not null || t == 4; t++)
        {
            if (string.Equals(PresetCombiner.VolumeTypeName(t), name, StringComparison.Ordinal))
            {
                return t;
            }
        }

        return Standard;
    }

    private static string TypeName(int type) => PresetCombiner.VolumeTypeName(type) ?? "Standard";

    private static IReadOnlyList<string> Elements(ConfigValue v) => v.Shape == ValueShape.Vector ? v.Elements : [v.Text];

    private static IReadOnlyList<string> Elements(Dictionary<string, ConfigValue> d, string key) => d.TryGetValue(key, out ConfigValue? v) ? Elements(v) : [];

    private static string Text(IReadOnlyDictionary<string, ConfigValue> d, string key) =>
        d.TryGetValue(key, out ConfigValue? v) ? (v.Shape == ValueShape.Vector ? (v.Elements.Count > 0 ? v.Elements[0] : string.Empty) : v.Text) : string.Empty;

    private static double Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    private static int IntOf(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : 0;

    private static List<string> Texts(List<int> values)
    {
        var out_ = new List<string>(values.Count);
        foreach (int v in values)
        {
            out_.Add(v.ToString(CultureInfo.InvariantCulture));
        }

        return out_;
    }

    private static bool Contains(IReadOnlyList<string> list, string s)
    {
        foreach (string x in list)
        {
            if (string.Equals(x, s, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] SortedOrdinal(string[] keys)
    {
        Collections.StableSort.Sort(keys.AsSpan(), Comparer<string>.Create(string.CompareOrdinal));
        return keys;
    }
}
