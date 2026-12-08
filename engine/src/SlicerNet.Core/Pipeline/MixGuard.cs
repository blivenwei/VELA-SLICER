using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mixed;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 混色的暂行判定 `MIX_UNSUPPORTED_INTERIM`（安全类），按成员收窄：
/// 格式 A（<c>mixed_filament_definitions</c>）只放开每层解析成一个物理耗材的自定义行（按比例 / 层循环、无逗号手动图案、三色以上权重序列、有序抖动），
/// 并放开分量表面偏置与表面内缩；其余特性（自动行、按墙分组图案、高度加权、Z 渐变、Local-Z、表面浮雕指定混色、不收缩、抖动步距、按头层高、支撑耗材指到虚拟号、
/// 超过 64 个耗材，照原版上限）各按成员判不支持；
/// 格式 B（<c>filament_is_mixed</c> 槽位式）：键读不出判 <c>.setup</c>，参数校验不过判 <c>.slot_params</c>（原版不切），
/// 混色槽被用到时照原版逐层解析并输出（与支撑、逐件、逐层 G-code、冲刷改派、Local-Z 同开均照原版）；只定义未用到的混色槽照原版切片。
/// 本引擎原生 <c>mix_*</c> 键照旧整件判不支持。全部放行且有启用行时建 <see cref="MixedSlicing"/>，P1 起按 N + 启用行数收虚拟号。
/// 在 P1 静态判定，原因经 <c>SupportInputs.ConfigReasons</c> 交 P2 写入（与配置层原因同一通道）。
/// </summary>
internal static class MixGuard
{
    internal const string Code = "MIX_UNSUPPORTED_INTERIM";

    /// <summary>
    /// 判定并在全部放行时建切片期的虚拟号解析。<paramref name="numPhysical"/> 为物理耗材数 N（filament_colour 元素数）；
    /// 有原因时 <paramref name="mixed"/> 为 null，P1 照无混色处理（虚拟号照旧收回、涂色状态照旧丢弃），由 P2 按原因回退。
    /// 没有启用的混色行时同样为 null（定义串不产生虚拟号，原版同）。
    /// </summary>
    internal static List<SupportReason> Check(EffectiveConfig effective, int numPhysical, Scene? scene, out MixedSlicing? mixed) =>
        Check(effective, numPhysical, scene, out mixed, out _);

    internal static List<SupportReason> Check(EffectiveConfig effective, int numPhysical, Scene? scene, out MixedSlicing? mixed, out MixedSlotSetup? slots)
    {
        mixed = null;
        slots = null;
        var reasons = new List<SupportReason>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string key, string value, string row)
        {
            if (seen.Add(row))
            {
                reasons.Add(SupportReason.Of("config", key, value, row));
            }
        }

        // 格式 A：只放开每层解析成一个物理耗材的行；其余特性按成员判不支持。
        MixedFilamentSetup? setup = null;
        string? defs = Text(effective, "mixed_filament_definitions");
        // 宿主开关 u1tco_auto_generate_gradients 开时，原版 auto_generate 在定义串为空时同样生成 C(N, 2) 配对行（Lix 3bd21e04 MixedFilament.cpp、PrintApply.cpp），
        // 所以物理耗材 ≥ 2 时照样建表。
        bool autoGenerate = MixedFilamentSetup.AutoGenerateOn(effective);
        if ((defs is not null && Unquote(defs).Length > 0) || (autoGenerate && numPhysical >= 2))
        {
            setup = CheckDefinitions(effective, numPhysical, scene, Unquote(defs ?? string.Empty), defs ?? string.Empty, autoGenerate, Add);
        }

        // 格式 B（槽位式）〔Lix 3bd21e04：PrintConfig.cpp 读键与校验〕：
        // 键读不出按 .setup（原版读不进配置即不切）；校验不过按 .slot_params（原版 validate 报错不切，无混色槽而写了子参数也算）。
        // 校验通过且有混色槽时照原版切：只定义、没用到的混色槽原版不展开、不出子层；用到时与其他特性同开不再拒。
        if (MixedSlotSetup.FromConfig(effective, out string? badSlotKey) is not { } slotSetup)
        {
            Add(badSlotKey!, Text(effective, badSlotKey!) ?? string.Empty, Code + ".setup");
        }
        else if (slotSetup.Validate().Count > 0)
        {
            Add("filament_is_mixed", Text(effective, "filament_is_mixed") ?? string.Empty, Code + ".slot_params");
        }
        else if (slotSetup.AnyMixed)
        {
            slots = slotSetup;
        }

        // 本引擎自设计的 mix_* 键已删：原版没有这些键，不认得的键忽略后照切。

        if (reasons.Count == 0 && setup is not null && setup.Manager.EnabledCount() > 0)
        {
            // 偏置开关与喷嘴直径（偏置上限按分量喷嘴均值，PrintObjectSlice.cpp）。两键读不出时 CheckDefinitions 已判 .setup。
            // Local-Z 设置（读不出时 CheckDefinitions 已判 .setup）；是否建计划由计划按开关与 Z 渐变行判定（LocalZPlanner.Wanted）。
            mixed = new MixedSlicing(setup, Numbers(effective, "nozzle_diameter"), Flag(effective, "mixed_filament_component_bias_enabled", false) == true,
                MixedFilamentSetup.ReadLocalZ(effective, out _));
        }

        return reasons;
    }

    /// <summary>耗材号上限：物理槽数 + 启用的混色行数（各虚拟号接在物理号之后），与 <see cref="Check"/> 建 <see cref="MixedSlicing"/> 时同一口径。用于对象 / 零件
    /// <c>extruder</c> 改动的范围检查；官方 2.4.1 与 Lix 同（PrintApply.cpp <c>total_filaments</c>），超出的原版按 1 处理、我们拒绝。定义串读不出时只计物理槽，随后由
    /// <see cref="Check"/> 按 <c>.setup</c> 拒。</summary>
    internal static int FilamentIdLimit(EffectiveConfig effective, int numPhysical)
    {
        string? defs = Text(effective, "mixed_filament_definitions");
        bool build = (defs is not null && Unquote(defs).Length > 0) || (MixedFilamentSetup.AutoGenerateOn(effective) && numPhysical >= 2);
        return build && MixedFilamentSetup.FromConfig(effective, numPhysical, out _) is { } setup ? setup.TotalFilaments : numPhysical;
    }

    private static List<string> ObjectSettings(Scene scene, string key)
    {
        var values = new List<string>();
        foreach (ModelObject obj in scene.Objects)
        {
            foreach (KeyValuePair<string, string> kv in obj.Settings)
            {
                if (kv.Key == key)
                {
                    values.Add(kv.Value);
                }
            }
        }

        return values;
    }

    private static bool IsOn(string? text) => text is not null && (Unquote(text) == "1" || string.Equals(Unquote(text), "true", StringComparison.OrdinalIgnoreCase));

    private static bool Positive(string? text) =>
        text is not null && long.TryParse(Unquote(text), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) && v > 0;

    /// <summary>
    /// 格式 A 的逐项判定；返回建好的设置（有原因时调用方不用）。成员：
    /// <c>.auto_rows</c> 含 custom = 0 的行而宿主开关 <c>u1tco_auto_generate_gradients</c> 关（同 RC2 应用；开时照原版 GUI 载入）；<c>.setup</c>
    /// 混色键读不出；<c>.too_many</c> 总耗材数超过 64（照原版 MAXIMUM_FILAMENT_NUMBER）；
    /// 启用行的 <c>.grouped_pattern</c>（手动图案含逗号，按墙圈分组）；
    /// 有启用行时的 <c>.support_filament</c>（支撑耗材指到虚拟号）。表面浮雕零件指到虚拟号照原版切。
    /// 分量偏置（<c>mixed_filament_component_bias_enabled</c> + 行字段 xa / xb）与表面内缩（<c>mixed_filament_surface_indentation</c>）照原版实现，不再判；
    /// 两键读不出时判 <c>.setup</c>（原版读不进配置即不切）。<c>mixed_filament_region_collapse</c> 关时照原版切，读不出判 <c>.setup</c>。
    /// 高度加权（gradient_mode = 1）与抖动 Z 步长照原版实现（<see cref="Slicing.MixedLayerHeights"/>），不再判。
    /// 按头首选层高（<c>extruder_layer_height</c> 任一 &gt; 0）照原版与混色同切，不再判：虚拟号的区域不合层
    /// 〔Lix 3bd21e04 PrintObject.cpp〕，区域身份按解析之前的耗材（<see cref="Slicing.RegionDescriptor.Configured"/>）。
    /// </summary>
    private static MixedFilamentSetup? CheckDefinitions(EffectiveConfig effective, int numPhysical, Scene? scene, string definitions, string rawText, bool autoGenerate,
        Action<string, string, string> add)
    {
        const string DefsKey = "mixed_filament_definitions";
        // 持久化的自动行：宿主开关开时照原版 GUI 按 auto_generate 的配对行载入、照常编号；关时照旧拒（不学命令行丢行前移虚拟号）。
        if (!autoGenerate && MixedFilamentManager.HasNonCustomRows(definitions))
        {
            add(DefsKey, rawText, Code + ".auto_rows");
        }

        MixedFilamentSetup? setup = MixedFilamentSetup.FromConfig(effective, numPhysical, out string? badKey);
        if (setup is null)
        {
            string key = badKey ?? DefsKey;
            add(key, Text(effective, key) ?? string.Empty, Code + ".setup");
            return null;
        }

        int enabled = setup.Manager.EnabledCount();
        if (enabled == 0)
        {
            return setup;
        }

        if (setup.TotalFilaments > FilamentId.MaxCount)
        {
            add(DefsKey, rawText, Code + ".too_many");
        }

        // Z 渐变行建 Local-Z 计划（LocalZPlanner.Wanted）：与分组图案同开时不放开。
        bool zGradient = setup.Manager.MixedFilaments.Exists(m => m.Enabled && !m.Deleted && m.GradientEnabled && m.ComponentA != m.ComponentB);
        foreach (MixedFilament mf in setup.Manager.MixedFilaments)
        {
            if (!mf.Enabled || mf.Deleted)
            {
                continue;
            }

            // 按墙圈分组的手动图案照原版按墙圈拆分；只在下列与之同开、未逐项照原版核对的情形仍判不支持（GroupedBlocked）。
            if (MixedFilamentManager.NormalizeManualPattern(mf.ManualPattern).Contains(',', StringComparison.Ordinal)
                && (zGradient || GroupedBlocked(effective, scene)))
            {
                add(DefsKey, rawText, Code + ".grouped_pattern");
            }

        }

        // Local-Z 与 Z 渐变行照原版放开（计划、子层输出、塔换刀）；Local-Z 键读不出按 .setup（原版读不进配置即不切）。
        // 逐件打印同样照原版（逐件扁平层序列按实例只留本实例的子层路径，SequentialFlatten）。
        if (MixedFilamentSetup.ReadLocalZ(effective, out string? badLocalZ) is null)
        {
            string key = badLocalZ ?? "dithering_local_z_mode";
            add(key, Text(effective, key) ?? string.Empty, Code + ".setup");
        }

        // 偏置开关（缺省 false，PrintConfig.cpp）与喷嘴直径（偏置上限）；读不出按 .setup。
        if (Flag(effective, "mixed_filament_component_bias_enabled", false) is null)
        {
            add("mixed_filament_component_bias_enabled", Text(effective, "mixed_filament_component_bias_enabled") ?? string.Empty, Code + ".setup");
        }

        if (Numbers(effective, "nozzle_diameter") is null)
        {
            add("nozzle_diameter", Text(effective, "nozzle_diameter") ?? string.Empty, Code + ".setup");
        }

        // 高度加权与抖动 Z 步长照原版放开（层高改写见 MixedLayerHeights，解析见 MixedFilamentManager.Resolve）；步长与开关键写坏由 P2 判不可读。
        // 原版缺省：mixed_filament_region_collapse true〔Lix PrintConfig.cpp〕；关时照原版不收缩涂色虚拟通道（MixedFilamentSetup.RegionCollapse）。读不出按不支持。
        if (Flag(effective, "mixed_filament_region_collapse", true) is null)
        {
            add("mixed_filament_region_collapse", Text(effective, "mixed_filament_region_collapse") ?? string.Empty, Code + ".setup");
        }

        // 支撑耗材指到虚拟号（原版按支撑层所在的 LayerTools 层号解析，ToolOrdering.cpp）：不支持。工艺层与各物体都查。
        int total = setup.TotalFilaments;
        foreach (string key in (ReadOnlySpan<string>)["support_filament", "support_interface_filament"])
        {
            if (IsVirtualId(Text(effective, key), numPhysical, total))
            {
                add(key, Text(effective, key)!, Code + ".support_filament");
            }

            if (scene is null)
            {
                continue;
            }

            foreach (ModelObject obj in scene.Objects)
            {
                foreach (KeyValuePair<string, string> kv in obj.Settings)
                {
                    if (kv.Key == key && IsVirtualId(kv.Value, numPhysical, total))
                    {
                        add(key, kv.Value, Code + ".support_filament");
                    }
                }
            }
        }

        // 表面浮雕（use_surface）零件的耗材为虚拟号：照原版切（P4 夺取，见 SurfaceEmbossObjects）。

        return setup;
    }

    /// <summary>
    /// 表面浮雕混色夺取的物体〔Lix 3bd21e04 `PrintObjectSlice.cpp`：物体中有 use_surface 零件、其耗材
    /// （<c>ModelVolume::extruder_id()</c>：零件 extruder，为 0 或缺时取物体的）为混色虚拟号时整物体进入〕。
    /// 返回物体下标 → 该物体全部 use_surface 可打印零件（零件下标，投影深度 mm，按零件次序）；没有时为 null。
    /// </summary>
    internal static IReadOnlyDictionary<int, (int Part, double DepthMm)[]>? SurfaceEmbossObjects(Scene scene, int numPhysical, int total)
    {
        ArgumentNullException.ThrowIfNull(scene);
        Dictionary<int, (int Part, double DepthMm)[]>? result = null;
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            string? objectExtruder = LastSetting(obj.Settings, "extruder");
            bool trigger = false;
            var parts = new List<(int Part, double DepthMm)>();
            for (int p = 0; p < obj.Parts.Count; p++)
            {
                Part part = obj.Parts[p];
                if (!part.SurfaceEmboss || part.Kind != PartKind.Printable)
                {
                    continue;
                }

                parts.Add((p, part.SurfaceEmbossDepthMm));
                string? extruder = LastSetting(part.Settings, "extruder");
                if (extruder is null || IsZero(extruder))
                {
                    extruder = objectExtruder;
                }

                trigger |= IsVirtualId(extruder, numPhysical, total);
            }

            if (trigger)
            {
                result ??= [];
                result[o] = [.. parts];
            }
        }

        return result;
    }

    /// <summary>
    /// 按墙圈分组的图案仍判不支持的同开情形：涂色（涂色区按虚拟号不收缩）、Local-Z / Z 渐变（原版整物体形式崩溃）、冲刷进填充 / 进物体
    /// （本库改派表未接分组；进物体时原版多物体崩溃）、支撑与强制支撑层（原版崩溃）、逐层换料与自定 G-code 同开。
    /// 槽位式混色、筏、分割墙层高、各头喷嘴直径或流量类型不同已照原版核对后放开（喷嘴直径不同时墙线宽按头取，已知差异）。键读不出按同开（不放开）。
    /// </summary>
    private static bool GroupedBlocked(EffectiveConfig effective, Scene? scene)
    {
        if (MixedFilamentSetup.ReadLocalZ(effective, out _) is not { Mode: false })
        {
            return true;
        }

        if (MixedSlotSetup.FromConfig(effective, out _) is null)
        {
            return true;
        }

        // 冲刷进填充、进物体照原版放开；进物体与内墙分组、塔同开时原版崩溃，由 P7 判不支持（PathOrderStage）。
        string[] onKeys = ["enable_support"];
        foreach (string key in onKeys)
        {
            if (Flag(effective, key, false) != false)
            {
                return true;
            }
        }

        if (Text(effective, "enforce_support_layers") is string esl && Unquote(esl).Length > 0 && !IsZero(esl))
        {
            return true;
        }

        // 逐件打印照原版切（逐物体收集次序、空换刀；原版写出器耗材表缺项不照抄）。

        if (scene is null)
        {
            return false;
        }

        if (scene.CustomGcodes.Count > 0)
        {
            foreach (CustomGcodeInfo info in scene.CustomGcodes.Values)
            {
                if (info.Items.Count > 0)
                {
                    return true;
                }
            }
        }

        foreach (ModelObject obj in scene.Objects)
        {
            foreach (KeyValuePair<string, string> kv in obj.Settings)
            {
                if (Array.IndexOf(onKeys, kv.Key) >= 0 && Unquote(kv.Value) is not ("0" or "false" or ""))
                {
                    return true;
                }

                if (kv.Key is "enforce_support_layers" && !IsZero(kv.Value))
                {
                    return true;
                }
            }

            foreach (Part part in obj.Parts)
            {
                if (part.Mesh.PaintColor is { } paint && Array.Exists(paint, c => !string.IsNullOrEmpty(c)))
                {
                    return true;
                }

                foreach (KeyValuePair<string, string> kv in part.Settings)
                {
                    if (Array.IndexOf(onKeys, kv.Key) >= 0 && Unquote(kv.Value) is not ("0" or "false" or ""))
                    {
                        return true;
                    }
                }
            }

            foreach (HeightRange range in obj.HeightRanges)
            {
                foreach (KeyValuePair<string, string> kv in range.Settings)
                {
                    if (Array.IndexOf(onKeys, kv.Key) >= 0 && Unquote(kv.Value) is not ("0" or "false" or ""))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static string? LastSetting(IReadOnlyList<KeyValuePair<string, string>> settings, string key)
    {
        string? value = null;
        foreach (KeyValuePair<string, string> kv in settings)
        {
            if (kv.Key == key)
            {
                value = kv.Value;
            }
        }

        return value;
    }

    private static bool IsZero(string text) =>
        long.TryParse(Unquote(text), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) && v == 0;

    /// <summary>取值为 N + 1 … 总数的整数（1 起的虚拟号）。</summary>
    private static bool IsVirtualId(string? text, int numPhysical, int total) =>
        text is not null && long.TryParse(Unquote(text), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) && v > numPhysical && v <= total;

    private static bool? Flag(EffectiveConfig effective, string key, bool absent)
    {
        EffectiveValue? v = effective.Get(key);
        if (v is null || v.Count == 0)
        {
            return effective.GetUnrecognizedText(key) is null ? absent : null;
        }

        if (v.IsUnparsed)
        {
            return null;
        }

        string t = Unquote(v.Texts[0]);
        if (t == "1" || string.Equals(t, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return t == "0" || string.Equals(t, "false", StringComparison.OrdinalIgnoreCase) ? false : null;
    }

    /// <summary>数值键（标量或按头数组）的各元素；缺键为空表；任一元素读不出为 null（调用方按不支持）。</summary>
    private static List<double>? Numbers(EffectiveConfig effective, string key)
    {
        EffectiveValue? v = effective.Get(key);
        if (v is null || v.Count == 0)
        {
            return effective.GetUnrecognizedText(key) is null ? [] : null;
        }

        if (v.IsUnparsed)
        {
            return null;
        }

        var output = new List<double>(v.Count);
        foreach (string text in v.Texts)
        {
            string t = Unquote(text);
            if (t.Length == 0 || string.Equals(t, "nil", StringComparison.Ordinal))
            {
                continue;
            }

            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                return null;
            }

            output.Add(d);
        }

        return output;
    }

    /// <summary>只取显式写出的值：未登记键取写出它的层的文本；已登记键要求至少一个元素有层级来源（不是缺省）。</summary>
    private static string? ExplicitText(EffectiveConfig effective, string key)
    {
        EffectiveValue? v = effective.Get(key);
        if (v is null)
        {
            return effective.GetUnrecognizedText(key);
        }

        foreach (SlotSource src in v.Sources)
        {
            if (!src.IsMissing)
            {
                return v.LineText();
            }
        }

        return null;
    }

    private static string? Text(EffectiveConfig effective, string key)
    {
        EffectiveValue? v = effective.Get(key);
        if (v is null)
        {
            return effective.GetUnrecognizedText(key);
        }

        return v.LineText();
    }

    private static string Unquote(string s)
    {
        string t = s.Trim();
        return t.Length >= 2 && t[0] == '"' && t[^1] == '"' ? t[1..^1].Trim() : t;
    }
}
