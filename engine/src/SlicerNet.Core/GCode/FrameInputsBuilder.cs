using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 从全键文本视图构造 <see cref="FrameInputs"/>。只读 P8 的全键文本声明视图（<c>AllKeysAsText</c>）；数值键按文本解析，长度一次取整。
/// </summary>
internal static class FrameInputsBuilder
{
    /// <param name="allKeys">全键文本声明视图。</param>
    /// <param name="productName">产品名（生成信息行）。</param>
    /// <param name="version">版本文本（生成信息行）。</param>
    /// <param name="generatedUtc">生成时刻（UTC）。</param>
    /// <param name="layers">输出层（非空）。</param>
    /// <param name="filamentLine">头块 <c>; filament:</c> 的逻辑耗材（已排好，从 0 起；写出时加 1）。</param>
    /// <param name="initialFilament">初始耗材（别名键 <c>first_layer_bed_temperature</c>）。</param>
    /// <param name="configBlockView">配置块（主体与别名键）用的全键文本视图，不含盘级层；null 时同 <paramref name="allKeys"/>。头块文本仍取 <paramref name="allKeys"/>。</param>
    /// <param name="effectiveMap">
    /// 生效映射。给出时 <c>filament_map</c>、<c>filament_map_2</c>、<c>filament_nozzle_map</c> 由它写出，依赖"耗材所在头"的键按它选头、从 <paramref name="allKeys"/> 取值；
    /// null 时只用于单元测试的构造路径。
    /// </param>
    public static FrameInputs Build(
        ConfigView allKeys,
        string productName,
        string version,
        DateTime generatedUtc,
        IReadOnlyList<Paths.OutputLayer> layers,
        IReadOnlyList<FilamentId> filamentLine,
        FilamentId initialFilament,
        ConfigView? configBlockView = null,
        FilamentMap? effectiveMap = null,
        IReadOnlyList<FilamentId>? firstLayerFilaments = null,
        WidthSources? widths = null,
        BlockExtras? extras = null,
        IReadOnlyList<bool>? used = null)
    {
        ArgumentNullException.ThrowIfNull(allKeys);
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(filamentLine);
        if (layers.Count == 0)
        {
            throw new ArgumentException("at least one output layer is required", nameof(layers));
        }

        var line = new int[filamentLine.Count];
        for (int i = 0; i < line.Length; i++)
        {
            line[i] = filamentLine[i].Value + 1;
        }

        // 配置块与头块写生效向量（每耗材 / 每头一个元素），不是输入的槽位排列原文。
        int[]? heads = effectiveMap is null ? null : HeadsOf(effectiveMap);
        Dictionary<string, string> text = EffectiveTexts(allKeys, out ExpandedConfig allConfig, out IReadOnlyList<ConfigTextEntry> blockAll, heads);
        ExpandedConfig blockConfig = allConfig;
        Dictionary<string, string> blockText = text;
        if (configBlockView is not null && !ReferenceEquals(configBlockView, allKeys))
        {
            blockText = EffectiveTexts(configBlockView, out blockConfig, out blockAll, null);
        }

        var mapping = effectiveMap is null ? null : new BlockMapping(effectiveMap, heads!, allConfig, text);

        return new FrameInputs
        {
            ProductName = productName,
            Version = version,
            GeneratedUtc = generatedUtc,
            TotalLayers = layers.Count,
            FilamentDensityText = Get(text, "filament_density"),
            FilamentDiameterText = Get(text, "filament_diameter"),
            MaxZNm = layers[^1].ZNm,
            FilamentLine = line,
            HeadWidths = widths is null || effectiveMap is null ? Widths(text, filamentLine) : RegionWidths(text, widths, effectiveMap, heads),
            ConfigBody = Body(blockConfig, blockAll, blockText, (configBlockView ?? allKeys).Plate, mapping, extras, used),
            ConfigAliases = Aliases(blockText, initialFilament, firstLayerFilaments),
            Switches = TcoHeader.SwitchesOf(text),
        };
    }

    /// <summary>全键文本按生效向量（<see cref="EffectiveText"/>）；未识别键照原文。</summary>
    private static Dictionary<string, string> EffectiveTexts(ConfigView view, out ExpandedConfig config, out IReadOnlyList<ConfigTextEntry> all, IReadOnlyList<int>? heads)
    {
        config = view.ConfigForTemplates();
        all = view.AllTexts();
        var text = new Dictionary<string, string>(all.Count, StringComparer.Ordinal);
        foreach (ConfigTextEntry e in all)
        {
            text[e.Key] = e.IsUnrecognized ? e.Text : EffectiveText(config, e.Key, e.Text, heads);
        }

        return text;
    }

    /// <summary><c>1,2,…,n</c>。</summary>
    private static string OneToN(int n)
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= n; i++)
        {
            sb.Append(i > 1 ? "," : "").Append(i.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>生效映射的头（从 0 起，每个逻辑耗材一个）。</summary>
    internal static int[] HeadsOf(FilamentMap map)
    {
        var heads = new int[map.Count];
        for (int f = 0; f < heads.Length; f++)
        {
            heads[f] = map.ToolOf(new FilamentId(f)).Value;
        }

        return heads;
    }

    /// <summary>生效映射文本：<paramref name="minusOne"/> 为 false 时写头号（从 1 起，<c>filament_map</c>），为 true 时写从 0 起（<c>filament_map_2</c>、<c>filament_nozzle_map</c>）。</summary>
    internal static string MapText(IReadOnlyList<int> heads, bool minusOne)
    {
        var sb = new StringBuilder();
        for (int f = 0; f < heads.Count; f++)
        {
            if (f > 0)
            {
                sb.Append(',');
            }

            sb.Append((heads[f] + (minusOne ? 0 : 1)).ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>配置块中依赖生效映射的部分：映射键由 <see cref="Map"/> 写出；依赖"耗材所在头"的键按 <see cref="Heads"/> 选头、取含盘级层的 <see cref="AllConfig"/> / <see
    /// cref="AllText"/>。</summary>
    internal sealed record BlockMapping(FilamentMap Map, int[] Heads, ExpandedConfig AllConfig, IReadOnlyDictionary<string, string> AllText)
    {
        /// <summary>键的值是否依赖"耗材所在头"（逐耗材 / 逐耗材槽位展开）。</summary>
        public bool HeadDependent(string key) =>
            AllConfig.Effective.Get(key)?.Definition?.Expansion is VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot;
    }

    /// <summary>配置块中原版在切片过程里补写或改写、不在全键文本里的部分。</summary>
    /// <param name="ProjectSchemaVersion">工程配置的 <c>project_schema_version</c>（只给工程配置时取 3MF 原值）：原版把它注册成配置键，照写入配置块；--config
    /// 与预设组合不带它，原版同样不写。null 为不写。</param>
    /// <param name="HasScarfJointSeam">任一物体（物体值、零件、层高范围）的 <c>seam_slope_type</c> 不为 none 时原版置 <c>has_scarf_joint_seam</c> = 1，否则保持输入值。</param>
    /// <param name="SequentialStaticMaps">多物体逐件打印：原版只在自动映射模式下写回映射，手动模式时 <c>filament_nozzle_map</c>、<c>filament_volume_map</c> 照输入原文写，不按耗材数展开。</param>
    internal sealed record BlockExtras(string? ProjectSchemaVersion, bool HasScarfJointSeam, bool SequentialStaticMaps);

    /// <summary>
    /// 按 <c>; filament:</c> 所列耗材经 <c>filament_map</c>（从 1 起）得到头，去重保序，每头一组。
    /// 百分比以该头 <c>nozzle_diameter</c> 为基准；support 行不写（支撑不在支持范围）。
    /// </summary>
    internal static IReadOnlyList<HeadWidths> Widths(IReadOnlyDictionary<string, string> text, IReadOnlyList<FilamentId> filamentLine)
    {
        string[] map = Split(Get(text, "filament_map"));
        string[] nozzle = Split(Get(text, "nozzle_diameter"));
        var heads = new List<int>();
        foreach (FilamentId f in filamentLine)
        {
            if (f.Value >= map.Length || !ConfigNumber.TryParseInt(map[f.Value], out int h1) || h1 < 1 || h1 > nozzle.Length)
            {
                throw Unsupported("filament_map", f.Value < map.Length ? map[f.Value] : string.Empty, "filament_map must name a configured head from 1");
            }

            if (!heads.Contains(h1 - 1))
            {
                heads.Add(h1 - 1);
            }
        }

        var result = new List<HeadWidths>(heads.Count);
        foreach (int h in heads)
        {
            double d = Number(nozzle[h], "nozzle_diameter");
            // 区域流量的线宽（照 Lix GCode.cpp）：角色键 0 → line_width → 自动；首层行只在首层线宽值 > 0 时写，取首层线宽。
            result.Add(new HeadWidths(
                RegionWidth(text, "outer_wall_line_width", LineWidthRole.ExternalPerimeter, h, d),
                RegionWidth(text, "inner_wall_line_width", LineWidthRole.Perimeter, h, d),
                RegionWidth(text, "sparse_infill_line_width", LineWidthRole.Infill, h, d),
                RegionWidth(text, "internal_solid_infill_line_width", LineWidthRole.SolidInfill, h, d),
                RegionWidth(text, "top_surface_line_width", LineWidthRole.TopSolidInfill, h, d),
                null,
                RawNumber(text, "initial_layer_line_width", h) > 0 ? Width(text, "initial_layer_line_width", h, d) : null));
        }

        return result;
    }

    /// <summary>
    /// 区域线宽注释取列的头：映射覆盖的耗材取其头；超出映射的号（混色虚拟号）照原版取第 0 列（Lix Print.hpp <c>width_slot</c>，超过喷嘴数取第一项）。
    /// </summary>
    private static int WidthSlot(FilamentMap map, FilamentId f) => f.Value < map.Count ? map.ToolOf(f).Value : 0;

    /// <summary>线宽注释逐区域一组（照 Lix GCode.cpp，不跨物体去重）：按物体次序、物体内按原版区域号。各角色取该区域的线宽键、按该角色耗材所在头取元素与喷嘴；键为 0 时回落第一个物体的 <c>line_width</c>，再为 0
    /// 取自动。首层行照原版取内墙耗材的头，只在首层线宽值 &gt; 0 时写；支撑行（有支撑或筏时）每组相同。</summary>
    internal static IReadOnlyList<HeadWidths> RegionWidths(IReadOnlyDictionary<string, string> text, WidthSources widths, FilamentMap map, int[]? heads)
    {
        IReadOnlyDictionary<string, string> first = EffectiveTexts(widths.FirstObject, out _, out _, heads);
        string[] nozzle = Split(Get(text, "nozzle_diameter"));
        var texts = new Dictionary<ConfigView, Dictionary<string, string>>(ReferenceEqualityComparer.Instance);
        var result = new List<HeadWidths>(widths.Regions.Count);
        foreach ((ConfigView view, RoleFilaments roles) in widths.Regions)
        {
            if (!texts.TryGetValue(view, out Dictionary<string, string>? rt))
            {
                rt = EffectiveTexts(view, out _, out _, heads);
                texts.Add(view, rt);
            }

            long W(string key, LineWidthRole role, FilamentId f)
            {
                int h = WidthSlot(map, f);
                double d = Number(h < nozzle.Length ? nozzle[h] : nozzle[^1], "nozzle_diameter");
                return RegionWidth(rt, first, key, role, h, d);
            }

            int hp = WidthSlot(map, roles.InnerWall);
            double dp = Number(hp < nozzle.Length ? nozzle[hp] : nozzle[^1], "nozzle_diameter");
            result.Add(new HeadWidths(
                W("outer_wall_line_width", LineWidthRole.ExternalPerimeter, roles.OuterWall),
                W("inner_wall_line_width", LineWidthRole.Perimeter, roles.InnerWall),
                W("sparse_infill_line_width", LineWidthRole.Infill, roles.Sparse),
                W("internal_solid_infill_line_width", LineWidthRole.SolidInfill, roles.Solid),
                W("top_surface_line_width", LineWidthRole.TopSolidInfill, roles.Top),
                widths.SupportNm,
                RawNumber(text, "initial_layer_line_width", hp) > 0 ? Width(text, "initial_layer_line_width", hp, dp) : null));
        }

        return result;
    }

    /// <summary>
    /// 主体按键字节序（<see cref="ConfigView.AllTexts"/> 已排好）；凭据键经 <see cref="ConfigBlockExclusion"/> 排除；
    /// <c>wipe_tower_x/y</c> 各写两行（f3、去尾零）。<paramref name="text"/> 已是生效向量文本（<see cref="EffectiveText"/>）。
    /// </summary>
    internal static List<KeyValuePair<string, string>> Body(
        ExpandedConfig config, IReadOnlyList<ConfigTextEntry> all, IReadOnlyDictionary<string, string> text, PlateContext plate, BlockMapping? mapping = null, BlockExtras? extras = null,
        IReadOnlyList<bool>? used = null)
    {
        ArgumentNullException.ThrowIfNull(plate);
        var body = new List<KeyValuePair<string, string>>(all.Count + 2);
        // 原版 normalize_fdm_1 在写配置块前删去打印级 extruder，非 0 时填进为 0 的六个用途耗材键（配置块照归一后的完整配置写）（Lix PrintConfig.cpp、PrintApply.cpp）。
        int processExtruder = text.TryGetValue(RegionKeyClasses.ExtruderKey, out string? extruderText)
            && int.TryParse(extruderText.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int pe) ? pe : 0;
        foreach (ConfigTextEntry e in all)
        {
            if (e.Key == RegionKeyClasses.ExtruderKey)
            {
                continue;
            }

            if (processExtruder != 0 && Array.IndexOf(RoleFilaments.Keys, e.Key) >= 0
                && int.TryParse(e.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int role) && role == 0)
            {
                body.Add(new(e.Key, processExtruder.ToString(CultureInfo.InvariantCulture)));
                continue;
            }

            bool write;
            if (e.IsUnrecognized)
            {
                write = ConfigBlockExclusion.Classify(e.Key) != ConfigBlockRule.Exclude;
            }
            else
            {
                // 逐耗材生效值判断（自动映射在此不出现，filamentHeads 取 filament_map）。
                write = mapping is not null && mapping.HeadDependent(e.Key)
                    ? ConfigBlockExclusion.ShouldWrite(mapping.AllConfig, e.Key, mapping.Heads)
                    : ConfigBlockExclusion.ShouldWrite(config, e.Key);
            }

            if (!write)
            {
                continue;
            }

            bool staticMaps = extras is { SequentialStaticMaps: true } && mapping is not null && IsManualMapMode(Get(mapping.AllText, "filament_map_mode"));
            switch (e.Key)
            {
                case "has_scarf_joint_seam" when extras is { HasScarfJointSeam: true }:
                    body.Add(new(e.Key, "1"));
                    break;
                case "filament_nozzle_map" when staticMaps:
                case "filament_volume_map" when staticMaps:
                    body.Add(new(e.Key, e.Text));
                    break;
                case "extruder_colour":
                    body.Add(new(e.Key, mapping is not null && mapping.HeadDependent("filament_colour") ? Get(mapping.AllText, "filament_colour") : Get(text, "filament_colour")));
                    break;
                case "filament_map" when mapping is not null:
                    body.Add(new(e.Key, MapText(mapping.Heads, minusOne: false)));
                    break;
                case "filament_volume_map" when mapping is not null && used is not null:
                    body.Add(new(e.Key, VolumeMapText(Get(text, e.Key), Get(text, "nozzle_volume_type"), mapping.Heads, used)));
                    break;
                case "filament_map_mode" when mapping is not null:
                    body.Add(new(e.Key, Get(mapping.AllText, e.Key)));
                    break;
                case "filament_map_2" when mapping is not null:
                case "filament_nozzle_map" when mapping is not null:
                    body.Add(new(e.Key, MapText(mapping.Heads, minusOne: true)));
                    break;
                case "filament_map_2":
                case "filament_nozzle_map":
                    body.Add(new(e.Key, MapMinusOne(Get(text, "filament_map"))));
                    break;
                case "flush_volumes_matrix":
                    body.Add(new(e.Key, FlushMatrixText(k => mapping is not null && mapping.HeadDependent(k) && mapping.AllText.TryGetValue(k, out string? ht) ? ht : Get(text, k))));
                    break;
                case "print_extruder_id":
                    // 固定写 1,2,…,H（H = 头数），与映射、耗材数和该键的输入值无关。工艺变体键每头一个槽位
                    // （Lix PresetBundle.cpp update_values_to_printer_extruders(print_options_with_variant, "print_extruder_id")；2 耗材
                    // U1 工程原版写 1,2,3,4）。
                    body.Add(new(e.Key, OneToN(config.HeadCount)));
                    break;
                case "wipe_tower_x":
                case "wipe_tower_y":
                    (string f3, string trimmed) = TowerTexts(e.Key, e.Text, plate);
                    body.Add(new(e.Key, f3));
                    body.Add(new(e.Key, trimmed));
                    break;
                default:
                    body.Add(new(e.Key, FloatText(e.Key, mapping is not null && mapping.HeadDependent(e.Key) && mapping.AllText.TryGetValue(e.Key, out string? headText) ? headText : text[e.Key])));
                    break;
            }
        }

        if (extras?.ProjectSchemaVersion is { } schema)
        {
            Upsert(body, ConfigTables.ProjectSchemaVersion, schema);
        }

        // 命令行在多头机自动映射模式下补写每头一组 AMS 计数 "1#0|4#1"（覆盖输入值），供自动分组用（Lix Snapmaker_Orca.cpp：
        // map_mode < fmmManual 时 extruder_ams_count = new_extruder_count 个 "1#0|4#1"）。模式取写入配置块的 filament_map_mode。
        if (mapping is not null && config.HeadCount > 1 && IsAutoMapMode(Get(mapping.AllText, "filament_map_mode")))
        {
            Upsert(body, "extruder_ams_count", string.Join(';', System.Linq.Enumerable.Repeat("1#0|4#1", config.HeadCount)));
        }

        return body;
    }

    /// <summary>原版 FilamentMapMode 的 fmmAutoForFlush / fmmAutoForMatch（&lt; fmmManual）；缺键按 Auto For Flush。</summary>
    private static bool IsAutoMapMode(string mode) => mode.Trim() is "" or "Auto For Flush" or "Auto For Match";

    /// <summary>fmmManual 与 fmmNozzleManual。</summary>
    private static bool IsManualMapMode(string mode) => mode.Trim() is "Manual" or "Nozzle Manual";

    /// <summary>按键字节序插入（已有则替换，保留其位置）。</summary>
    private static void Upsert(List<KeyValuePair<string, string>> body, string key, string value)
    {
        int at = body.FindIndex(kv => kv.Key == key);
        if (at >= 0)
        {
            body[at] = new(key, value);
            return;
        }

        at = body.FindIndex(kv => string.CompareOrdinal(kv.Key, key) > 0);
        body.Insert(at < 0 ? body.Count : at, new(key, value));
    }

    /// <summary>
    /// 浮点类键（float、percent、float-or-percent 及其向量）的写法照原版先解析再序列化：每个元素按 <c>ss &lt;&lt; v</c>（%g、6 位有效数字、去尾零，
    /// <see cref="StreamG6(double)"/>），百分数补写 %（Lix Config.hpp）。解析不出的元素（nil、空串等）照原文。输入 "5.0" 写 "5"。
    /// </summary>
    internal static string FloatText(string key, string value)
    {
        if (value.Length == 0 || KeyRegistry.Find(key) is not { } d
            || d.Type is not (ConfigValueType.FloatNumber or ConfigValueType.Percent or ConfigValueType.FloatOrPercent))
        {
            return value;
        }

        string[] parts = value.Split(',');
        bool changed = false;
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            bool pct = p.EndsWith('%');
            if (!ConfigNumber.TryParseDouble(pct ? p.AsSpan(0, p.Length - 1) : p, out double x))
            {
                continue;
            }

            string t = StreamG6(x) + (pct || d.Type == ConfigValueType.Percent ? "%" : string.Empty);
            if (t != p)
            {
                parts[i] = t;
                changed = true;
            }
        }

        return changed ? string.Join(',', parts) : value;
    }

    /// <summary>
    /// "生效向量"：逐耗材键每个逻辑耗材取一个元素（耗材 i 读在 <c>filament_map</c> 所映射的头上，取 <c>filament_self_index</c> = i + 1 且变体为该头当前变体的槽，
    /// 无此变体取该耗材的第一个槽；单元素值展开为 N 个），槽位键每头取一个元素（机器限值每头两个，头优先），布局键写所选槽的标识。
    /// 标量、列表、矩阵、未解析值和取不到元素的值（该区域已判不支持）照原文。头级键（<see cref="VectorExpansion.PerExtruder"/>）照原文。
    /// 只有 1 个元素的向量照原文写 1 个元素，逐耗材键（<see cref="VectorExpansion.PerFilament"/>）除外。
    /// </summary>
    private static readonly HashSet<string> ValidatorCountedKeys =
        new(Validation.Data.ValRulesData.LoadEmbedded().PerFilamentKeys, StringComparer.Ordinal);

    internal static string EffectiveText(ExpandedConfig config, string key, string original, IReadOnlyList<int>? heads = null)
    {
        EffectiveValue? v = config.Effective.Get(key);
        if (v is null || v.IsUnparsed || v.Definition is null || v.Shape != ValueShape.Vector || v.Count == 0)
        {
            return original;
        }

        // 逐耗材键（不分变体列）原版不按耗材数改写，照输入原文；filament_volume_map 除外，原版切片后按映射写回、补到耗材数。
        // 分变体列的键（PerFilamentSlot）原版逐耗材取所在列，1 个元素时各耗材都取它（越界取第一个）。
        // 元素多于耗材数（混色工程的虚拟耗材）仍截到耗材数：照原文写会与 filament_type 等键长度不一，校验器 X-STRUCTURE.17 拒切。
        // 校验器按耗材数查元素个数的键（val_rules.json per_filament_keys）照旧补到耗材数：原版校验器对只有 1 个元素的这类键
        // 只建 1 个工具头的限值，其余头的温度指令判"不存在的工具头"拒切，原样写 1 个元素会把原先放行的作业变成拒切。
        if (v.Definition.Expansion == VectorExpansion.PerFilament && key != "filament_volume_map" && v.Count <= config.FilamentCount && !ValidatorCountedKeys.Contains(key))
        {
            return original;
        }

        // 单元素例外：其余展开类（头级槽位等）只有 1 个元素时照原文写 1 个元素。
        if (v.Count == 1 && v.Definition.Expansion is not (VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot))
        {
            return original;
        }

        string[]? elements = v.Definition.Expansion switch
        {
            VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot => FromEntries(config.FilamentView(key, heads)),
            VectorExpansion.PerExtruderSlot or VectorExpansion.PrinterSlot or VectorExpansion.ProcessSlot or VectorExpansion.MachineLimits => FromEntries(config.GetHeadTable(key)?.Entries),
            VectorExpansion.LayoutKey => LayoutElements(config, key),
            _ => null,
        };

        if (elements is null)
        {
            return original;
        }

        // 原版 scalar_when_uniform：九个线宽键各列序列化后相同、且没有 nil 列时只写一个值（Lix Config.cpp）。
        // 原版先解析再序列化，比较按数值与百分号（0.4 与 0.40 算相同），写出第一列原文。
        if (ConfigTables.ScalarWhenUniformKeys.Contains(key) && elements.Length > 0 && elements[0] != ConfigTypes.NilText && Array.TrueForAll(elements, x => SameWidth(x, elements[0])))
        {
            elements = [elements[0]];
        }

        return ConfigValueFactory.ToLineText(key, ConfigValue.Create(ValueShape.Vector, string.Empty, elements, JsonForm.None, null, null, v.Top.Separator, false));
    }

    private static bool SameWidth(string a, string b)
    {
        if (a == b)
        {
            return true;
        }

        bool pa = a.EndsWith('%'), pb = b.EndsWith('%');
        return pa == pb
            && double.TryParse(pa ? a[..^1] : a, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
            && double.TryParse(pb ? b[..^1] : b, NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
            && x == y;
    }

    private static string[]? FromEntries(IReadOnlyList<HeadEntry?>? entries)
    {
        if (entries is null || entries.Count == 0)
        {
            return null;
        }

        var result = new string[entries.Count];
        for (int i = 0; i < result.Length; i++)
        {
            if (entries[i] is not HeadEntry e || e.Source.IsMissing)
            {
                return null;
            }

            result[i] = e.Text;
        }

        return result;
    }

    private static string[]? LayoutElements(ExpandedConfig config, string key)
    {
        switch (key)
        {
            case "filament_self_index":
            case "filament_extruder_variant":
                {
                    var owners = new int[config.FilamentCount];
                    for (int i = 0; i < owners.Length; i++)
                    {
                        owners[i] = config.FilamentHeads[i];
                    }

                    return SelectSlots(config, key, "filament_self_index", "filament_extruder_variant", owners, false);
                }

            case "printer_extruder_id":
            case "printer_extruder_variant":
                return SelectSlots(config, key, "printer_extruder_id", "printer_extruder_variant", HeadsInOrder(config.HeadCount), true);
            case "print_extruder_id":
            case "print_extruder_variant":
                return SelectProcessSlots(config, key);
            default:
                return null;
        }
    }

    /// <summary>
    /// 工艺槽位键按头写出：各头取配置展开同一个槽位（<see cref="ExpandedConfig.ProcessSlotOf"/>：直接匹配、只按流量列、
    /// 宽布局补位），没有时照原版取第 0 个（Lix PrintConfig.cpp；rewrite_slot_ids 不改补位头的 id）。
    /// 标识键与变体键读不出、目标键长度不等于变体数时返回 null（照原文）。
    /// </summary>
    private static string[]? SelectProcessSlots(ExpandedConfig config, string key)
    {
        EffectiveValue? ids = config.Effective.Get("print_extruder_id");
        EffectiveValue? variants = config.Effective.Get("print_extruder_variant");
        EffectiveValue? target = config.Effective.Get(key);
        // id 多于变体时只取前 n 个（n = 变体数）。
        int n = variants?.Count ?? 0;
        if (config.HeadCount == 0 || ids is null || variants is null || target is null || ids.IsUnparsed || variants.IsUnparsed
            || n == 0 || ids.Count < n || target.Count != n)
        {
            return null;
        }

        var result = new string[config.HeadCount];
        for (int h = 0; h < config.HeadCount; h++)
        {
            int slot = config.ProcessSlotOf(h);
            result[h] = target.Texts[slot is >= 0 and var v && v < n ? v : 0];
        }

        return result;
    }

    private static int[] HeadsInOrder(int count)
    {
        var heads = new int[count];
        for (int h = 0; h < count; h++)
        {
            heads[h] = h;
        }

        return heads;
    }

    /// <summary>
    /// 对第 j 个对象（标识 j + 1，读在头 <paramref name="heads"/>[j] 上）选槽：标识相等且变体等于该头当前变体者优先，否则取该标识的第一个槽。
    /// 头侧（<paramref name="perHead"/>）的槽只有头 1 时，各头都读头 1 的槽（与 Config 的头表一致）。
    /// 标识键与变体键长度不一致、某对象无槽或头无效时返回 null（照原文）。
    /// </summary>
    private static string[]? SelectSlots(ExpandedConfig config, string key, string idKey, string variantKey, int[] heads, bool perHead)
    {
        EffectiveValue? ids = config.Effective.Get(idKey);
        EffectiveValue? variants = config.Effective.Get(variantKey);
        EffectiveValue? target = config.Effective.Get(key);
        int n = variants?.Count ?? 0;
        if (heads.Length == 0 || ids is null || variants is null || target is null || ids.IsUnparsed || variants.IsUnparsed
            || n == 0 || ids.Count != n || target.Count != n)
        {
            return null;
        }

        // 打印机槽位只认全为 1（同 ConfigExpansion.PrinterSlot）。
        bool flowOnly = perHead && string.Equals(ids.Texts[0], "1", StringComparison.Ordinal);
        for (int s = 1; s < n; s++)
        {
            flowOnly &= string.Equals(ids.Texts[s], ids.Texts[0], StringComparison.Ordinal);
        }

        var result = new string[heads.Length];
        for (int j = 0; j < heads.Length; j++)
        {
            int h = heads[j];
            if (h < 0 || h >= config.SelectedVariants.Count)
            {
                return null;
            }

            string id = flowOnly ? ids.Texts[0] : (j + 1).ToString(CultureInfo.InvariantCulture);
            string? variant = config.SelectedVariants[h];
            int first = -1;
            int chosen = -1;
            for (int s = 0; s < n && chosen < 0; s++)
            {
                if (!string.Equals(ids.Texts[s], id, StringComparison.Ordinal))
                {
                    continue;
                }

                if (first < 0)
                {
                    first = s;
                }

                if (variant is not null && string.Equals(variants.Texts[s], variant, StringComparison.Ordinal))
                {
                    chosen = s;
                }
            }

            bool fellBack = chosen < 0;
            chosen = chosen >= 0 ? chosen : first;
            if (chosen < 0)
            {
                return null;
            }

            // 打印机槽位退回到别的列（如 TPU High Flow 头读 Standard 槽）时，该槽的 printer_extruder_variant 写成头所打的变体名，
            // 与声明了该列时相同（Lix PrintConfig.cpp slot_variants）。
            result[j] = perHead && fellBack && variant is not null && string.Equals(key, variantKey, StringComparison.Ordinal) ? variant : target.Texts[chosen];
        }

        return result;
    }

    /// <summary>末尾 4 个别名键，按固定顺序。</summary>
    /// <param name="firstLayerFilaments">首层用到的耗材；省略时只取初始耗材（单元测试）。</param>
    internal static List<KeyValuePair<string, string>> Aliases(IReadOnlyDictionary<string, string> text, FilamentId initialFilament, IReadOnlyList<FilamentId>? firstLayerFilaments = null)
    {
        // 首层热床温度取当前床型的首层键（床型表 BedTypeTable 唯一一份，别名键不得代用）。
        // 表外床型 WriterSettingsBuilder 已判不支持，这里再遇到即内部错误。
        string bedType = Get(text, "curr_bed_type");
        if (!Macro.BedTypeTable.TryGetKeys(bedType, out _, out string initialLayerKey))
        {
            throw new InvalidOperationException("curr_bed_type '" + bedType + "' is not in the bed table (should have been rejected as unsupported)");
        }

        string[] bed = Split(Get(text, initialLayerKey));
        if (initialFilament.Value >= bed.Length)
        {
            throw new InvalidOperationException(initialLayerKey + " has no element for the initial filament");
        }

        // 照原版 bed_temperature_formula = by_highest_temp（唯一支持的取值）：首层用到的耗材中首层床温的最大值，%d。没有首层耗材时为 0，同原版。
        long bedMax = 0;
        foreach (FilamentId f in firstLayerFilaments ?? [initialFilament])
        {
            if (f.Value >= bed.Length || !ConfigNumber.TryParseDouble(bed[f.Value], out double t) || !double.IsFinite(t))
            {
                throw new InvalidOperationException(initialLayerKey + " has no numeric element for first-layer filament " + f.Value.ToString(CultureInfo.InvariantCulture));
            }

            bedMax = Math.Max(bedMax, (long)t); // 原版 ConfigOptionInts，取整截断
        }

        long heightNm = Nm(Number(Get(text, "initial_layer_print_height"), "initial_layer_print_height"), "initial_layer_print_height");
        Span<byte> buf = stackalloc byte[48];
        return
        [
            new("first_layer_bed_temperature", bedMax.ToString(CultureInfo.InvariantCulture)),
            new("bed_shape", Get(text, "printable_area")),
            new("first_layer_temperature", Split(Get(text, "nozzle_temperature_initial_layer"))[0]),
            new("first_layer_height", Encoding.ASCII.GetString(buf[..NumberFormatter.FormatNm(heightNm, 3, buf, NumberFormatOptions.TokenF)])),
        ];
    }

    /// <summary>
    /// <c>wipe_tower_x/y</c> 的两行：第一行为所选盘的元素（下标 <c>plater_id</c> − 1，越界照原版取第 0 个元素）按原版解析结果写 f3
    /// （<see cref="WipeTowerPosition.BlockValueMm"/>：空串、<c>nil</c>、解析不出为 0，前缀写法取前缀值）；
    /// 第二行原样写输入向量的全部元素（可解析的元素照原版 `ss << v` 写 6 位有效数字、去尾零，其余照原文），以 <c>,</c> 连接，不按盘数补齐、不截断。
    /// 越界时的 W-TC-014 / I-TC-WTPOS-FALLBACK 由 P2 / P1 发出，这里不重复。
    /// </summary>
    private static (string F3, string Trimmed) TowerTexts(string key, string value, PlateContext plate)
    {
        Span<byte> buf = stackalloc byte[48];
        long current = Nm(WipeTowerPosition.BlockValueMm(key, value, plate), key);
        string f3 = Encoding.ASCII.GetString(buf[..NumberFormatter.FormatNm(current, 3, buf, NumberFormatOptions.TokenF)]);
        IReadOnlyList<string> parts = PlateVector.Elements(value);
        var trimmed = new string[parts.Count];
        for (int i = 0; i < parts.Count; i++)
        {
            if (!ConfigNumber.TryParseDouble(parts[i], out double mm) || !LengthConversion.FromMm(mm).IsOk)
            {
                trimmed[i] = parts[i];
                continue;
            }

            // 原版 ConfigOptionFloats 的序列化 `ss << v`：6 位有效数字、去尾零、定点（夹取值可能有 3 位以上小数）。
            trimmed[i] = StreamG6(mm);
        }

        return (f3, string.Join(',', trimmed));
    }

    /// <summary>
    /// C++ 流的缺省数值写法（<c>ss &lt;&lt; v</c>，即 %g、6 位有效数字）：精确值按有效数字取整，恰在中点时向偶数（printf 对精确中点的取整），去尾零；
    /// 取整后量级 X &lt; −4 或 X ≥ 6 时写指数形式（尾数去尾零，指数至少两位，如 <c>1e-05</c>）。<paramref name="buf"/> 为调用方的暂存区。
    /// </summary>
    internal static string StreamG6(double v)
    {
        Span<byte> buf = stackalloc byte[NumberFormatter.MaxSignificantLength];
        return StreamG6(v, buf);
    }

    private static string StreamG6(double v, Span<byte> buf)
    {
        if (v == 0)
        {
            return "0";
        }

        double a = Math.Abs(v);
        string up = Sig(a, 6, buf); // 中点向 +∞
        string seven = Sig(a, 7, buf);
        string digits7 = seven.Replace(".", string.Empty, StringComparison.Ordinal).TrimStart('0');
        string exact = digits7.Length == 7 && digits7[6] == '5' ? Exact(a) : string.Empty;
        int below = exact.Trim('0', '.').Length > 0 ? CompareDecimal(exact, seven) : 1;   // 精确展开位数不够（极小值）时照旧
        if (below < 0 || (below == 0 && (digits7[5] - '0') % 2 == 0))
        {
            // 7 位写法以 5 结尾时按二进制精确值定向（原版 printf 对精确值取整）：精确值小于该中点（如 112.8905 的二进制略小）舍去，恰为中点且第 6 位为偶数也舍去。
            int cut = seven.Length - 1;
            string t = seven[..cut];
            if (t.Contains('.', StringComparison.Ordinal))
            {
                t = t.TrimEnd('0').TrimEnd('.');
            }
            else
            {
                t += "0"; // 整数部分的第 7 位：补回该位为 0
            }

            up = t;
        }

        // 量级与指数写法：按取整后的值。
        int dot = up.IndexOf('.', StringComparison.Ordinal);
        string intPart = dot < 0 ? up : up[..dot];
        string frac = dot < 0 ? string.Empty : up[(dot + 1)..];
        int x;
        string mantissaDigits;
        if (intPart != "0")
        {
            x = intPart.Length - 1;
            mantissaDigits = (intPart + frac).TrimEnd('0');
        }
        else
        {
            int lead = 0;
            while (lead < frac.Length && frac[lead] == '0')
            {
                lead++;
            }

            x = -(lead + 1);
            mantissaDigits = frac[lead..].TrimEnd('0');
        }

        string sign = v < 0 ? "-" : string.Empty;
        if (x >= -4 && x < 6)
        {
            return sign + up;
        }

        string m = mantissaDigits.Length <= 1 ? mantissaDigits : mantissaDigits[..1] + "." + mantissaDigits[1..];
        int e = Math.Abs(x);
        return sign + m + "e" + (x < 0 ? "-" : "+") + (e < 10 ? "0" : string.Empty) + e.ToString(CultureInfo.InvariantCulture);
    }

    // 两个非负十进制写法（无指数）的大小：负为 a < b。
    private static int CompareDecimal(string a, string b)
    {
        int da = a.IndexOf('.', StringComparison.Ordinal), db = b.IndexOf('.', StringComparison.Ordinal);
        string ia = da < 0 ? a : a[..da], ib = db < 0 ? b : b[..db];
        string fa = da < 0 ? string.Empty : a[(da + 1)..], fb = db < 0 ? string.Empty : b[(db + 1)..];
        ia = ia.TrimStart('0');
        ib = ib.TrimStart('0');
        if (ia.Length != ib.Length)
        {
            return ia.Length < ib.Length ? -1 : 1;
        }

        int n = Math.Max(fa.Length, fb.Length);
        int c = string.CompareOrdinal(ia + fa.PadRight(n, '0'), ib + fb.PadRight(n, '0'));
        return Math.Sign(c);
    }

    // 精确十进制展开（去尾零）：只在判断"恰为中点"时用，取整前与 7 位有效数字的写法逐字相等即为精确中点。
    private static string Exact(double x)
    {
        Span<byte> e = stackalloc byte[NumberFormatter.MaxExactLength];
        return Encoding.ASCII.GetString(e[..NumberFormatter.FormatDoubleExact(x, NumberFormatter.MaxExactDecimals, e)]);
    }

    private static string Sig(double x, int p, Span<byte> buf) => Encoding.ASCII.GetString(buf[..NumberFormatter.FormatSignificant(x, p, buf)]);

    /// <summary>
    /// 配置块的 <c>flush_volumes_matrix</c> 照原版写成各头分块乘该头倍率后取整（std::round，半数远离 0）：元素数 = 耗材数² × 头数时逐块换算，
    /// 只有 1 个耗材时原样，其余元素数本库判不支持；倍率取 <c>prime_volume_mode</c> = Fast 时的 <c>flush_multiplier_fast</c>，否则 <c>flush_multiplier</c>。数值按
    /// <c>ss &lt;&lt; v</c> 写出。
    /// </summary>
    private static string FlushMatrixText(Func<string, string> value)
    {
        string matrixText = value("flush_volumes_matrix");
        string[] matrix = Split(matrixText);
        string[] multipliers = Split(value(value("prime_volume_mode") == "Fast" ? "flush_multiplier_fast" : "flush_multiplier"));
        int filaments = value("filament_colour").Split(';').Length;   // 字符串向量以 ; 分隔（原版 ConfigOptionStrings）；按 , 数恒为 1，矩阵从未换算
        int heads = multipliers.Length;
        if ((long)filaments * filaments * heads != matrix.Length)
        {
            return filaments == 1 ? matrixText : throw Unsupported("flush_volumes_matrix", matrixText, "flush volumes matrix does not match the filament and head counts");
        }

        int block = matrix.Length / heads;
        var result = new string[matrix.Length];
        for (int i = 0; i < matrix.Length; i++)
        {
            double x = Number(matrix[i], "flush_volumes_matrix") * Number(multipliers[i / block], "flush_multiplier");
            double r = Math.Truncate(x);
            if (Math.Abs(x - r) >= 0.5)
            {
                r += Math.Sign(x);
            }

            result[i] = StreamG6(r);
        }

        return string.Join(',', result);
    }

    private static string MapMinusOne(string filamentMap)
    {
        string[] parts = Split(filamentMap);
        var outParts = new string[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!ConfigNumber.TryParseInt(parts[i], out int v) || v < 1)
            {
                throw Unsupported("filament_map", parts[i], "filament_map must name a head from 1");
            }

            outParts[i] = (v - 1).ToString(CultureInfo.InvariantCulture);
        }

        return string.Join(',', outParts);
    }

    /// <summary>线宽键原版每头一列：生效文本各头相同时只有 1 个元素（<see cref="EffectiveText"/>），否则每头一个元素，取头 <paramref name="head"/> 的元素。</summary>
    /// <summary>区域线宽（同 <see cref="LineWidthResolver.RegionNm"/> 非首层的规则，按文本）：角色键值为 0（含 <c>0%</c>）取 <c>line_width</c>；不是百分数且 ≤ 0
    /// 取自动线宽，否则按 <see cref="Width"/> 换算。</summary>
    private static long RegionWidth(IReadOnlyDictionary<string, string> text, string key, LineWidthRole role, int head, double nozzleMm) =>
        RegionWidth(text, text, key, role, head, nozzleMm);

    /// <summary><paramref name="key"/> 为 0 时回落 <paramref name="fallback"/> 的 <c>line_width</c>（原版取物体配置），再为 0 取自动。</summary>
    private static long RegionWidth(IReadOnlyDictionary<string, string> text, IReadOnlyDictionary<string, string> fallback, string key, LineWidthRole role, int head, double nozzleMm)
    {
        bool useFallback = RawNumber(text, key, head) == 0;
        IReadOnlyDictionary<string, string> src = useFallback ? fallback : text;
        string k = useFallback ? LineWidthResolver.LineWidthKey : key;
        string v = Element(src, k, head);
        if (!v.EndsWith('%') && Number(v, k) <= 0)
        {
            return LineWidthResolver.AutoOfNozzleMm(role, nozzleMm) is long a ? a : throw Unsupported(k, v, "line width out of range");
        }

        return Width(src, k, head, nozzleMm);
    }

    private static double RawNumber(IReadOnlyDictionary<string, string> text, string key, int head) => Number(Element(text, key, head), key);

    private static string Element(IReadOnlyDictionary<string, string> text, string key, int head)
    {
        string[] elements = Split(Get(text, key));
        return elements.Length > 1 ? elements[Math.Min(head, elements.Length - 1)] : Get(text, key);
    }

    private static long Width(IReadOnlyDictionary<string, string> text, string key, int head, double nozzleMm)
    {
        string v = Element(text, key, head);
        long nm;
        if (v.EndsWith('%'))
        {
            ConversionResult r = LengthConversion.FromMmPercentOf(nozzleMm, Number(v[..^1], key));
            nm = r.IsOk ? r.Value : throw Unsupported(key, v, "line width out of range");
        }
        else
        {
            nm = Nm(Number(v, key), key);
        }

        // 回落后仍 ≤ 0（如 line_width = 0%）原版抛负线距，判不支持（P2 应已拦下，此处兜底）。
        return nm > 0 ? nm : throw Unsupported(key, v, "line width must be positive (S-WAL-000 3.1.3)");
    }

    private static long Nm(double mm, string key)
    {
        ConversionResult r = LengthConversion.FromMm(mm);
        return r.IsOk ? r.Value : throw Unsupported(key, string.Empty, "length out of range");
    }

    // 尾随一个 % 照原版略去、按数读（浮点键以 istringstream 读数，Lix Config.hpp），与 TypedValue 一致。
    private static double Number(string s, string key) =>
        ConfigNumber.TryParseDouble(s.EndsWith('%') ? s.AsSpan(0, s.Length - 1) : s, out double v) ? v : throw new InvalidOperationException("unparsed number in " + key);

    /// <summary>
    /// 配置块的 <c>filament_volume_map</c>：照原版切片后的映射回写，用到的耗材取所在头的 <c>nozzle_volume_type</c> 编码
    /// （Standard 0、High Flow 1、Hybrid 2、TPU High Flow 3、E3D High Flow 5、Extra High Flow 6；1 个元素对全部头有效，越界取第 0 个），
    /// 没用到的保留输入值；输入长度不等于耗材数时先按 0（Standard）补成耗材数。
    /// </summary>
    internal static string VolumeMapText(string input, string nozzleVolumeType, IReadOnlyList<int> heads, IReadOnlyList<bool> used)
    {
        string[] baseValues = input.Length == 0 ? [] : Split(input);
        if (baseValues.Length != heads.Count)
        {
            baseValues = new string[heads.Count];
            Array.Fill(baseValues, "0");
        }

        string[] types = Split(nozzleVolumeType);
        for (int f = 0; f < heads.Count; f++)
        {
            if (f >= used.Count || !used[f] || types.Length == 0)
            {
                continue;
            }

            string t = heads[f] >= 0 && heads[f] < types.Length ? types[heads[f]] : types[0];
            string? code = t.Trim().Trim('"') switch
            {
                "Standard" => "0",
                "High Flow" => "1",
                "Hybrid" => "2",
                "TPU High Flow" => "3",
                "E3D High Flow" => "5",
                "Extra High Flow" => "6",
                _ => null,
            };
            if (code is not null)
            {
                baseValues[f] = code;
            }
        }

        return string.Join(",", baseValues);
    }

    private static string Get(IReadOnlyDictionary<string, string> text, string key) =>
        text.TryGetValue(key, out string? v) ? v : throw new InvalidOperationException("configuration key missing: " + key);

    private static string[] Split(string value) => value.Split(',');

    private static PipelineFailureException Unsupported(string key, string value, string message)
    {
        SupportReason reason = SupportReason.Of("config", key, value, "E-SUP-CONFIG.key", ("problem", message));
        return PipelineFailureException.Unsupported("E-SUP-CONFIG", reason);
    }
}
