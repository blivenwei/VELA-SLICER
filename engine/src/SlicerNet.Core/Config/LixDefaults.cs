using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>原版键定义缺省值表（assets/config/lix_defaults.json，由 scripts/gen-lix-defaults.py 从〔Lix〕PrintConfig.cpp 的 set_default_value
/// 字面量生成，嵌入程序集）。用途：整键缺省的键取原版缺省（<see cref="FillMissing"/>），枚举键写了原版不认的值时换成原版缺省（<see cref="ReplaceUnknownEnums"/>）。</summary>
public static class LixDefaults
{
    public const string ResourceName = "SlicerNet.Core.Config.lix_defaults.json";

    /// <summary>条款（W-CFG-ASSUMED 与 compatibilityChanges 的 rule）。</summary>
    public const string Clause = "S-CFG-001 3.6.11";

    private const string EnumClause = "S-CFG-001 3.8.4(d)";

    /// <summary>
    /// 一个键：原版选项类型、缺省值文本（照原版序列化）、是否 FullPrintConfig 的成员（只有成员在缺省时取缺省、进配置块），枚举键另有原版认的全部取值名；
    /// <see cref="PresetTypes"/> 为选项表含该键的预设类型；<see cref="ProjectOption"/> 为工程级键；<see cref="Load"/> 为原版加载预设时用的键集；
    /// <see cref="ScalarWhenUniform"/> 为各元素相同（且无 nil）时写成单值的向量键；<see cref="Nullable"/> 为原版可空选项（向量元素可为 nil，浮点按 1e-4 近似比较）；
    /// <see cref="FloatLiteral"/> 为缺省字面量写成 float（<c>0.01f</c>）的浮点键，原版缺省值是 double(float(字面量))。
    /// </summary>
    public sealed record Entry(string Key, string Type, string Default, bool InFullPrintConfig, IReadOnlyList<string>? EnumValues, IReadOnlyList<string> PresetTypes, bool ProjectOption, LoadSets Load, bool ScalarWhenUniform, bool Nullable,
        bool FloatLiteral = false);

    /// <summary>原版加载预设时决定长度与缺省的键集：<see cref="Variant"/> 为按变体定长的类别（无则空串）；<see cref="ExtruderOption"/> 按头数补长；<see
    /// cref="FilamentOption"/> 按耗材数补长；<see cref="FilamentOverride"/> 为耗材覆盖键（缺省耗材预设中为 nil）；<see cref="FilamentDev"/> 为耗材开发键（normalize
    /// 跳过）。</summary>
    public sealed record LoadSets(string Variant, bool ExtruderOption, bool FilamentOption, bool FilamentOverride, bool FilamentDev);

    /// <summary>全部键，按键名字节序（Load 填写，须在 <see cref="ByKey"/> 之前初始化）。</summary>
    private static readonly List<string> SortedKeys = [];

    /// <summary>数据文件的 <c>project_options</c>（Load 填写，须在 <see cref="ByKey"/> 之前初始化）。</summary>
    private static readonly List<string> ProjectKeys = [];

    private static readonly Dictionary<string, Entry> ByKey = Load();

    /// <summary>
    /// 整键缺省时不取原版缺省、仍按缺键处理的键（红线）：喷嘴直径（定头数；实际为 0.2 时按 0.4 出件会过挤、堵头）、两个喷嘴温度（200 对高温耗材偏冷，
    /// 挤不动、堵头）、打印机型号（定停靠区，缺了按空串会选错机型数据）、打印范围（原版缺省 0–200 方不在 U1 的 0.5–270.5 × 1–271 之内，
    /// 床前沿 1 mm 以内会被当作可打印，校验器的出界检查读的也是这个值）、耗材温度上下限（冷挤出与过热检查的门槛，原版缺省 190 / 240
    /// 对高温或低温耗材不成立），以及 U1 校验器从配置块读取的全部键（<see cref="ValidatorReadKeys"/>）。另见 <see cref="KeepsMissing"/>。
    /// </summary>
    internal static readonly string[] RedLineKeys =
    [
        "nozzle_diameter", "nozzle_temperature", "nozzle_temperature_initial_layer", "nozzle_temperature_range_high", "nozzle_temperature_range_low",
        "printable_area", "printer_model",
    ];

    /// <summary>
    /// U1 校验器从配置块读取的键：校验器是红线的独立兜底，它的输入不得由缺省值代填——补上的缺省会同时放宽本引擎的限速与校验器的门槛
    /// （如耗材类型补成 PLA 跳过软料卸料限速与拦截，最大体积流量补成 2 抬高流量门槛）。与 <see cref="RedLineKeys"/>、<see cref="StructureKeys"/> 重复的不再列。
    /// 校验器新读一个键时同批加入。
    /// </summary>
    internal static readonly string[] ValidatorReadKeys =
    [
        "bed_exclude_area", "extruder_type", "filament_diameter", "filament_max_volumetric_speed", "filament_type", "max_layer_height", "printable_height",
    ];

    /// <summary>
    /// 缺着本身有含义、不补缺省的结构键：<c>filament_map</c> 与 <c>filament_colour</c>（缺 <c>filament_map</c> 时耗材数按 <c>filament_colour</c> 的元素个数，
    /// 补成 1 元会把耗材数变成 1）、<c>flush_volumes_matrix</c> 与 <c>flush_volumes_vector</c>（长度随头数、耗材数定）、<c>nozzle_volume_type</c>
    /// （缺键时逐头取 <c>default_nozzle_volume_type</c>，补成 1 元会让各头都选第 0 种流量类型）。布局键另按 <see cref="VectorExpansion.LayoutKey"/> 排除。
    /// </summary>
    internal static readonly string[] StructureKeys = ["filament_colour", "filament_map", "flush_volumes_matrix", "flush_volumes_vector", "nozzle_volume_type"];

    /// <summary>选项表含 <paramref name="presetType"/>（"print"、"filament"、"printer"）的全部键，按键名字节序。</summary>
    public static IReadOnlyList<string> KeysOfPresetType(string presetType)
    {
        var keys = new List<string>();
        foreach (string key in SortedKeys)
        {
            foreach (string t in ByKey[key].PresetTypes)
            {
                if (string.Equals(t, presetType, StringComparison.Ordinal))
                {
                    keys.Add(key);
                    break;
                }
            }
        }

        return keys;
    }

    /// <summary>全部键（缺省值可按字面量读出的），按键名字节序。</summary>
    public static IReadOnlyList<string> AllKeys() => SortedKeys;

    /// <summary>原版的全部工程级键（<c>s_project_options</c>，含缺省值读不出的键），按键名字节序。</summary>
    public static IReadOnlyList<string> ProjectOptionKeys => ProjectKeys;

    /// <summary>原版是否定义了 <paramref name="key"/>（且缺省值可按字面量读出）。</summary>
    public static bool TryGet(string key, out Entry entry) => ByKey.TryGetValue(key, out entry!);

    /// <summary>
    /// 整键缺省时是否不取原版缺省：<see cref="RedLineKeys"/>，全部 G 代码模板键（文本类型的 <c>*_gcode</c>：原版缺省的开打模板只有
    /// G28 与抬 Z，换料模板为空，按它出件会跳过 U1 的加热、等温、取放头宏），以及结构键（<see cref="StructureKeys"/> 与布局键）。
    /// </summary>
    public static bool KeepsMissing(string key) =>
        IsSafetyKey(key) || Array.IndexOf(StructureKeys, key) >= 0 || KeyRegistry.Find(key) is { Expansion: VectorExpansion.LayoutKey };

    /// <summary>
    /// 安全键：<see cref="RedLineKeys"/>、<see cref="ValidatorReadKeys"/> 与文本类型的 <c>*_gcode</c> 模板键。原版缺省按它们出件可能
    /// 冷挤出、堵头、撞头或跳过 U1 的宏，任何地方都不以原版缺省代填（预设组合同此）。
    /// </summary>
    public static bool IsSafetyKey(string key) =>
        Array.IndexOf(RedLineKeys, key) >= 0 || Array.IndexOf(ValidatorReadKeys, key) >= 0
        || KeyRegistry.Find(key) is { } def && key.EndsWith("_gcode", StringComparison.Ordinal) && def.Type == ConfigValueType.Text;

    /// <summary>
    /// 原版缺省值按本引擎的键定义读成的值；读不成（类型与附录 A 不一致、枚举值本引擎未编目等）时 null，该键照缺键处理。
    /// </summary>
    public static ConfigValue? DefaultValue(string key)
    {
        if (!ByKey.TryGetValue(key, out Entry? e) || KeyRegistry.Find(key) is not { } def)
        {
            return null;
        }

        var diags = new ConfigDiagnostics();
        ConfigValue v = ConfigLineFormat.ParseValue(key, e.Default, ParseMode.Import, "lix-default", diags);
        if (diags.HasErrors || v.Shape == ValueShape.Raw)
        {
            return null;
        }

        IReadOnlyList<string> items = v.Shape == ValueShape.Vector ? v.Elements : [v.Text];
        if (items.Count == 0 && def.Type != ConfigValueType.Text)
        {
            return null; // 空向量只对文本向量取（原版缺省即空表）；其余类型的空向量在展开时判元素不足，照缺键处理
        }

        foreach (string t in items)
        {
            if (!ConfigTypes.TryParseElement(def, t, v.Shape == ValueShape.Vector, out _, out _))
            {
                return null;
            }
        }

        return v;
    }

    /// <summary>
    /// 整键缺省取原版缺省（〔Lix〕 Snapmaker_Orca.cpp：各层叠完后仍缺的 FullPrintConfig 成员取其缺省）：给全局层（工程或 <c>--config</c> 基础层、
    /// <c>--set</c>、盘级）的基础层补上原版缺省，上层照常覆盖。不补的键照缺键处理：<see cref="KeepsMissing"/> 的键、原版没有或不是 FullPrintConfig
    /// 成员的键、缺省值读不成的键。全局各层都没写的键每补一个记一条 W-CFG-ASSUMED。逐物体、零件、修饰体、高度范围层的缺键照旧继承下层（原版这些层同样不取缺省）。
    /// </summary>
    public static ConfigDocument FillMissing(ConfigDocument baseDocument, IReadOnlyList<ConfigDocument> upper, string scope, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(baseDocument);
        ArgumentNullException.ThrowIfNull(upper);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ConfigDocument.Builder? b = null;
        foreach (KeyDefinition def in KeyRegistry.All)
        {
            string key = def.Name;
            if (baseDocument.Contains(key) || KeepsMissing(key) || !ByKey.TryGetValue(key, out Entry? entry) || !entry.InFullPrintConfig)
            {
                continue;
            }

            bool setAbove = false;
            foreach (ConfigDocument u in upper)
            {
                setAbove |= u.Contains(key);
            }

            if (DefaultValue(key) is not { } v)
            {
                continue;
            }

            b ??= baseDocument.ToBuilder();
            b.Set(key, v);
            if (!setAbove)
            {
                diagnostics.AddMessage("W-CFG-ASSUMED.reference_default", Clause, key, scope, -1, entry.Default);
            }
        }

        // U1-TCO 开关不在 Lix 表内：RC1 中为 FullPrintConfig 成员，缺键同样取其缺省（布尔全为 false，u1tco_prime_flow 0、u1tco_prime_first_speed 40）。
        // 我方宿主开关不补：Core 没有，缺键照约定 (absent)。
        foreach (U1tcoSwitches.Switch sw in U1tcoSwitches.All)
        {
            if (sw.Host || baseDocument.Contains(sw.Key) || ByKey.ContainsKey(sw.Key) || KeyRegistry.Find(sw.Key) is null)
            {
                continue;
            }

            bool setAbove = false;
            foreach (ConfigDocument u in upper)
            {
                setAbove |= u.Contains(sw.Key);
            }

            b ??= baseDocument.ToBuilder();
            b.Set(sw.Key, ConfigValue.Scalar(sw.Default));
            if (!setAbove)
            {
                diagnostics.AddMessage("W-CFG-ASSUMED.reference_default", Clause, sw.Key, scope, -1, sw.Default);
            }
        }

        // 以下几个键原本不补（模板键属安全键、nozzle_volume_type 属结构键），缺着即拒切；它们原版缺省都不会改变运动或温度——
        // 4 个模板键缺省空串（插入点照原版不写任何行），filament_volume_map 缺省按原版，nozzle_volume_type 取打印机的 default_nozzle_volume_type
        // （没有时 Standard）——照原版补上并出黄色提示。开打、换料、结束等会加热或换头的模板仍不补（红线）。
        foreach (string key in KeyDefaultOnMissing)
        {
            if (baseDocument.Contains(key) || (b is not null && b.Contains(key)) || SetAbove(upper, key))
            {
                continue;
            }

            ConfigValue? v = key switch
            {
                "nozzle_volume_type" => FirstValue(baseDocument, upper, "default_nozzle_volume_type") ?? ConfigValue.Scalar("Standard"),
                "filament_volume_map" => DefaultValue(key) ?? ConfigValue.Vector(["0"]), // 原版缺省 {nvtStandard}
                "flush_volumes_matrix" => DefaultFlushMatrix(FilamentCount(baseDocument, upper), HeadCount(baseDocument, upper)),
                _ => DefaultValue(key) ?? (key.EndsWith("_gcode", StringComparison.Ordinal) ? ConfigValue.Scalar(string.Empty) : null),
            };
            if (v is null)
            {
                continue;
            }

            b ??= baseDocument.ToBuilder();
            b.Set(key, v);
            diagnostics.AddMessage("W-CFG-ASSUMED.reference_default", Clause, key, scope, -1, v.Shape == ValueShape.Vector ? string.Join(",", v.Elements) : v.Text);
        }

        return b is null ? baseDocument : b.Build();
    }

    /// <summary>缺键时照原版缺省补上的键。</summary>
    internal static readonly string[] KeyDefaultOnMissing =
        ["change_extrusion_role_gcode", "printing_by_object_gcode", "template_custom_gcode", "time_lapse_gcode", "filament_volume_map", "nozzle_volume_type",
            "flush_volumes_matrix"];

    /// <summary>原版冲刷量矩阵缺省（对角 0、其余 280 mm³，4×4）按耗材数 n 重排成每头一张 n×n（长度 = 头数 × n²）：塔上冲刷量偏多、不会偏少。耗材数或头数读不出时 null（照旧缺键）。</summary>
    private static ConfigValue? DefaultFlushMatrix(int n, int heads)
    {
        if (n < 1 || heads < 1)
        {
            return null;
        }

        var items = new string[heads * n * n];
        for (int h = 0; h < heads; h++)
        {
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++)
                {
                    items[(h * n * n) + (i * n) + j] = i == j ? "0" : "280";
                }
            }
        }

        return ConfigValue.Vector(items);
    }

    private static int HeadCount(ConfigDocument baseDocument, IReadOnlyList<ConfigDocument> upper) =>
        FirstValue(baseDocument, upper, "nozzle_diameter") is { Shape: ValueShape.Vector } v ? v.Elements.Count : 0;

    private static int FilamentCount(ConfigDocument baseDocument, IReadOnlyList<ConfigDocument> upper) =>
        FirstValue(baseDocument, upper, "filament_settings_id") is { Shape: ValueShape.Vector } v ? v.Elements.Count
        : FirstValue(baseDocument, upper, "filament_type") is { Shape: ValueShape.Vector } t ? t.Elements.Count : 0;

    private static bool SetAbove(IReadOnlyList<ConfigDocument> upper, string key)
    {
        foreach (ConfigDocument u in upper)
        {
            if (u.Contains(key))
            {
                return true;
            }
        }

        return false;
    }

    private static ConfigValue? FirstValue(ConfigDocument baseDocument, IReadOnlyList<ConfigDocument> upper, string key)
    {
        for (int i = upper.Count - 1; i >= 0; i--)
        {
            if (upper[i].TryGet(key, out ConfigValue? v))
            {
                return v;
            }
        }

        return baseDocument.TryGet(key, out ConfigValue? bv) ? bv : null;
    }

    /// <summary>枚举键写了原版不认的值时照原版整键换成缺省（〔Lix〕 Config.cpp，CLI 的替换规则为 Enable）。不认 = 不在原版取值名表，也不在附录 A 的已知取值（附录 A 列出、原版不认的几个是原版读入前改写的旧值）。nil
    /// 元素不算。每换一个键记一条 compatibilityChanges；原版缺省读不成时不换。</summary>
    public static ConfigDocument ReplaceUnknownEnums(ConfigDocument document, string scope, ImportReport report)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(report);
        ConfigDocument.Builder? b = null;
        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            if (KeyRegistry.Find(kv.Key) is not { Type: ConfigValueType.Enum } def
                || !ByKey.TryGetValue(kv.Key, out Entry? e) || e.EnumValues is null)
            {
                continue;
            }

            ConfigValue value = kv.Value;
            if (value.Shape == ValueShape.Raw)
            {
                continue;
            }

            bool unknown = false;
            foreach (string t in value.Shape == ValueShape.Vector ? value.Elements : [value.Text])
            {
                bool nil = value.Shape == ValueShape.Vector && string.Equals(t, ConfigTypes.NilText, StringComparison.Ordinal);
                unknown |= !nil && !def.IsKnownEnumValue(t) && !Contains(e.EnumValues, t);
            }

            if (!unknown || DefaultValue(kv.Key) is not { } replacement)
            {
                continue;
            }

            b ??= document.ToBuilder();
            b.Set(kv.Key, replacement);
            string old = value.Shape != ValueShape.Vector ? value.Text
                : value.JsonStringOriginal ?? string.Join(value.Separator == '\0' ? "," : value.Separator.ToString(), value.Elements); // 原文的分隔符
            report.Add(new CompatibilityChange("Replaced", kv.Key, null, old, e.Default, scope, EnumClause + "; 〔Lix Config.cpp 698-712〕"));
        }

        // 其后仍读不出的已知键：一般键取原版缺省，安全键删去交下层预设（较新版本工程的兜底，D-CFG-015 第 3 节）。
        return NewerProjectSettings.ReplaceUnparsable(NormalizeNumbers(ReplaceInvalidBools(b is null ? document : b.Build(), scope, report), scope, report), scope, report);
    }

    /// <summary>原版按 C++ 流读数、读不成不报错的按耗材数值键：coInts / coFloats 逐元素 <c>istringstream &gt;&gt; v</c>，读不成取 0、整数只取前面的整数部分（<c>50.5</c> 取
    /// 50）〔Lix `Config.hpp`〕。只收冷却键与 <c>nozzle_temperature_range_low</c>；其余数值键读不出仍判不可解析（红线：不把读不出的温度当 0 用）。</summary>
    internal static readonly HashSet<string> StreamNumberKeys = new(StringComparer.Ordinal)
    {
        "nozzle_temperature_range_low", "full_fan_speed_layer", "additional_cooling_fan_speed", "close_fan_the_first_x_layers",
        "overhang_fan_speed", "initial_layer_fan_speed", "internal_bridge_fan_speed", "ironing_fan_speed",
        "support_material_interface_fan_speed", "fan_cooling_layer_time", "slow_down_min_speed",
    };

    /// <summary>原版 <c>normalize_fdm</c> 把 <c>resolution</c> 抬到至少 0.001（〔Lix `PrintConfig.cpp`〕，在区间校验之前）。</summary>
    private const string ResolutionKey = "resolution";

    /// <summary>严格读入（--config）中该键的数值文法错误原版照流读数、不报错（<see cref="StreamNumberKeys"/>、标量 <see cref="StreamScalar"/>），只告警，随后由读入替换。</summary>
    public static bool SubstitutesNumber(string key, ConfigValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return (StreamNumberKeys.Contains(key) && value.Shape != ValueShape.Raw && ByKey.TryGetValue(key, out Entry? e) && e.Type is "coInts" or "coFloats")
            || (value.Shape == ValueShape.Scalar && StreamScalar(key, value.Text) is not null);
    }

    /// <summary>标量 coInt / coFloat 键的原文按本引擎文法读不出、而原版 <c>deserialize</c>（<c>istringstream &gt;&gt; v; return
    /// !fail()</c>）读得出时，返回原版读到的值的写法（<c>2.5</c> 读作 2、<c>0.2mm</c> 读作 0.2）〔Lix `Config.hpp`〕；否则为
    /// null（本引擎本就读得出，或原版同样读不出，照旧判不可解析）。</summary>
    public static string? StreamScalar(string key, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!ByKey.TryGetValue(key, out Entry? e) || e.Type is not ("coInt" or "coFloat") || KeyRegistry.Find(key) is not { } def
            || ConfigTypes.TryParseElement(def, text, false, out _, out _))
        {
            return null;
        }

        string? n = e.Type == "coInt"
            ? StreamIntStrict(text)?.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : StreamDoubleStrict(text);
        return n is not null && ConfigTypes.TryParseElement(def, n, false, out _, out _) ? n : null;
    }

    /// <summary>
    /// 模型层（物体 / 零件 / 高度范围）键值对原文按 <see cref="StreamScalar"/> 换成原版读到的值（原版读入 3MF 时即 <c>set_deserialize</c> 成定型值，
    /// 之后各处读到的都是 2 而不是 <c>2.5</c>）〔Lix bbs_3mf.cpp〕；没有可换的返回原表。换过的表为 <see cref="StreamedSettings"/>，带原文与新值，供配置读入记 Replaced。
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> StreamSettings(IReadOnlyList<KeyValuePair<string, string>> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings is StreamedSettings)
        {
            return settings;
        }

        KeyValuePair<string, string>[]? copy = null;
        List<StreamedSettings.Change>? changes = null;
        for (int i = 0; i < settings.Count; i++)
        {
            KeyValuePair<string, string> kv = settings[i];
            if (kv.Value is not null && StreamScalar(kv.Key, kv.Value.Trim()) is { } n)
            {
                copy ??= [.. settings];
                copy[i] = new KeyValuePair<string, string>(kv.Key, n);
                (changes ??= []).Add(new StreamedSettings.Change(kv.Key, kv.Value, n));
            }
        }

        return copy is null ? settings : new StreamedSettings(copy, changes!);
    }

    /// <summary>
    /// 由 <paramref name="previous"/> 改写出的新表（滤去、改写某些键）：先照 <see cref="StreamSettings(IReadOnlyList{KeyValuePair{string, string}})"/> 换值，
    /// 再把 <paramref name="previous"/> 已换过、新表中仍是换后值的键的记录带过来，免得改写表时丢掉 Replaced 记录。
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> StreamSettings(IReadOnlyList<KeyValuePair<string, string>> settings, IReadOnlyList<KeyValuePair<string, string>>? previous)
    {
        IReadOnlyList<KeyValuePair<string, string>> now = StreamSettings(settings);
        if (previous is not StreamedSettings prev || ReferenceEquals(now, prev))
        {
            return now;
        }

        var changes = new List<StreamedSettings.Change>(now is StreamedSettings s ? s.Changes : []);
        foreach (StreamedSettings.Change c in prev.Changes)
        {
            string? value = null;
            foreach (KeyValuePair<string, string> kv in now)
            {
                if (kv.Key == c.Key)
                {
                    value = kv.Value;
                }
            }

            if (value == c.NewValue && !changes.Exists(x => x.Key == c.Key))
            {
                changes.Add(c);
            }
        }

        return changes.Count == 0 ? now : new StreamedSettings([.. now], changes);
    }

    /// <summary>按原版读数字前缀换过值的模型层键值对表（<see cref="StreamSettings"/>）；<see cref="Changes"/> 为换过的键、原文与新值。</summary>
    public sealed class StreamedSettings : System.Collections.ObjectModel.ReadOnlyCollection<KeyValuePair<string, string>>
    {
        internal StreamedSettings(KeyValuePair<string, string>[] items, IReadOnlyList<Change> changes)
            : base(items) => Changes = changes;

        public IReadOnlyList<Change> Changes { get; }

        public sealed record Change(string Key, string OldValue, string NewValue);
    }

    private static ConfigDocument NormalizeNumbers(ConfigDocument document, string scope, ImportReport report)
    {
        ConfigDocument.Builder? b = null;
        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            ConfigValue value = kv.Value;
            ConfigValue? replacement = null;
            string? scalar = value.Shape == ValueShape.Scalar ? StreamScalar(kv.Key, value.Text) : null;
            if (string.Equals(kv.Key, ResolutionKey, StringComparison.Ordinal) && value.Shape == ValueShape.Scalar
                && double.TryParse((scalar ?? value.Text).Trim().TrimEnd('%'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double res)
                && double.IsFinite(res) && res < 0.001)
            {
                replacement = ConfigValue.Scalar("0.001");
            }
            else if (scalar is not null)
            {
                replacement = ConfigValue.Scalar(scalar);
            }
            else if (SubstitutesNumber(kv.Key, value) && KeyRegistry.Find(kv.Key) is { } def)
            {
                bool isInt = ByKey[kv.Key].Type == "coInts";
                IReadOnlyList<string> elements = value.Shape == ValueShape.Vector ? value.Elements : [value.Text];
                string[]? items = null;
                for (int i = 0; i < elements.Count; i++)
                {
                    string t = elements[i].Trim();
                    if (string.Equals(t, ConfigTypes.NilText, StringComparison.Ordinal)
                        || ConfigTypes.TryParseElement(def, elements[i], value.Shape == ValueShape.Vector, out _, out _))
                    {
                        continue;
                    }

                    string? n = isInt ? StreamInt(t) : StreamDouble(t);
                    if (n is null || !ConfigTypes.TryParseElement(def, n, value.Shape == ValueShape.Vector, out _, out _))
                    {
                        items = null; // 十六进制浮点、nan / inf，或换出的写法本引擎读不成：不换，照旧判不可解析（不猜值）
                        break;
                    }

                    items ??= [.. elements];
                    items[i] = n;
                }

                if (items is not null)
                {
                    replacement = value.Shape == ValueShape.Vector ? ConfigValue.Vector(items) : ConfigValue.Scalar(items[0]);
                }
            }

            if (replacement is null)
            {
                continue;
            }

            b ??= document.ToBuilder();
            b.Set(kv.Key, replacement);
            string old = value.Shape != ValueShape.Vector ? value.Text
                : value.JsonStringOriginal ?? string.Join(value.Separator == '\0' ? "," : value.Separator.ToString(), value.Elements);
            string now = replacement.Shape == ValueShape.Vector ? string.Join(",", replacement.Elements) : replacement.Text;
            string clause = string.Equals(kv.Key, ResolutionKey, StringComparison.Ordinal)
                ? "S-CFG-001 3.8.4(f); 〔Lix PrintConfig.cpp 10688-10690〕"
                : "S-CFG-001 3.8.4(f); 〔Lix Config.hpp 915-941, 1095-1116〕";
            report.Add(new CompatibilityChange("Replaced", kv.Key, null, old, now, scope, clause));
        }

        return b is null ? document : b.Build();
    }

    /// <summary>标量 <c>ConfigOptionInt::deserialize</c>〔Lix `Config.hpp`〕：跳过前导空白，可选正负号加数字前缀（<c>2.5</c> 读作 2）；没有数字或溢出时返回 null（原版加载失败）。</summary>
    internal static int? StreamIntStrict(string text)
    {
        string t = text.TrimStart();
        int i = t.Length > 0 && t[0] is '+' or '-' ? 1 : 0;
        int start = i;
        while (i < t.Length && char.IsAsciiDigit(t[i]))
        {
            i++;
        }

        return i == start ? null : int.TryParse(t.AsSpan(0, i), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int v) ? v : null;
    }

    /// <summary>标量 <c>ConfigOptionFloat::deserialize</c>〔Lix `Config.hpp`〕：跳过前导空白，按 <see cref="StreamDouble"/> 的 libc++
    /// 前缀规则读（<c>0.2mm</c> 读作 0.2）；整段读不成数时返回 null。十六进制浮点与 inf / nan 也返回 null（不仿读，保留拒切）。</summary>
    internal static string? StreamDoubleStrict(string text)
    {
        string t = text.TrimStart();
        string? n = StreamDouble(t);
        return n is null || (n == "0" && !double.TryParse(StreamAtoms(t), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) ? null : n;
    }

    /// <summary>libc++ <c>istream &gt;&gt; int</c>（十进制）：可选正负号加数字前缀，没有数字取 0，溢出取 int 上下限。</summary>
    internal static string StreamInt(string t)
    {
        int i = 0;
        bool neg = false;
        if (i < t.Length && t[i] is '+' or '-')
        {
            neg = t[i] == '-';
            i++;
        }

        int start = i;
        while (i < t.Length && char.IsAsciiDigit(t[i]))
        {
            i++;
        }

        if (i == start)
        {
            return "0";
        }

        System.Numerics.BigInteger v = System.Numerics.BigInteger.Parse(t.AsSpan(start, i - start), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        if (neg)
        {
            v = -v;
        }

        v = System.Numerics.BigInteger.Max(int.MinValue, System.Numerics.BigInteger.Min(int.MaxValue, v));
        return ((int)v).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// libc++ <c>istream &gt;&gt; double</c>：收最长的数字原子前缀（数字、十六进制字母、<c>x p i n</c>、一个小数点、开头或指数后的正负号），
    /// 整段能读成数取之，否则取 0（<c>30%</c> 取 30，<c>1.5abc</c> 取 0）。读出 nan / inf 返回 null。
    /// </summary>
    private static readonly System.Buffers.SearchValues<char> NonDecimalAtoms = System.Buffers.SearchValues.Create("xXpPiInN");

    internal static string? StreamDouble(string t)
    {
        string s = StreamAtoms(t);
        if (s.AsSpan().IndexOfAny(NonDecimalAtoms) >= 0)
        {
            return null; // 十六进制浮点与 inf / nan：本引擎不仿读，保留拒切
        }

        return StreamDoubleFrom(s);
    }

    /// <summary>libc++ __stage2_float_loop 收下的原子前缀。</summary>
    private static string StreamAtoms(string t)
    {
        const string atoms = "0123456789abcdefABCDEFxXpPiInN";
        int i = 0;
        bool inUnits = true; // libc++ __stage2_float_loop：小数点只在尾数里收一次，进指数后再遇小数点即停
        while (i < t.Length)
        {
            char c = t[i];
            if (c == '.')
            {
                if (!inUnits)
                {
                    break;
                }

                inUnits = false;
            }
            else if (c is 'e' or 'E')
            {
                inUnits = false;
            }
            else if (c is '+' or '-')
            {
                if (!(i == 0 || t[i - 1] is 'e' or 'E' or 'p' or 'P'))
                {
                    break;
                }
            }
            else if (!atoms.Contains(c, StringComparison.Ordinal))
            {
                break;
            }

            i++;
        }

        return t[..i];
    }

    private static string? StreamDoubleFrom(string s)
    {
        if (s.Length == 0 || !double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
        {
            return "0";
        }

        if (!double.IsFinite(v))
        {
            return null;
        }

        // 取读出的那段原文（如 `30%` 的 `30`），数值与原版相同；尾数补成本引擎文法认的写法（`12.`、`.5`、`+3`、`1.e2`）。
        int ex = s.AsSpan().IndexOfAny('e', 'E');
        string mant = ex >= 0 ? s[..ex] : s;
        string exp = ex >= 0 ? s[ex..] : string.Empty;
        mant = mant.TrimStart('+');
        bool neg = mant.StartsWith('-');
        if (neg)
        {
            mant = mant[1..];
        }

        if (mant.StartsWith('.'))
        {
            mant = "0" + mant;
        }

        if (mant.EndsWith('.'))
        {
            mant += "0";
        }

        return (neg ? "-" : string.Empty) + mant + exp;
    }

    /// <summary>
    /// 布尔键写了 0 / 1 以外的值时照原版替换（〔Lix〕 Config.cpp / Config.hpp，命令行与工程读入的替换规则为 Enable）：
    /// coBool 取第一个逗号项（去首尾空白），为 0 / 1 即取之，否则为 <c>enabled</c> / <c>on</c>（不分大小写）时取 1、其余取 0；
    /// coBools 逐元素：0 / 1 / nil 不动，形如枚举名的取 1 或 0，其余（如 <c>2</c>）原版读入失败，不换，照旧由配置层判不可解析。每换一个键记一条 compatibilityChanges。
    /// </summary>
    private static ConfigDocument ReplaceInvalidBools(ConfigDocument document, string scope, ImportReport report)
    {
        ConfigDocument.Builder? b = null;
        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            if (!TryBoolType(kv.Key, out string type, out bool defaultTrue) || kv.Value.Shape == ValueShape.Raw)
            {
                continue;
            }

            ConfigValue value = kv.Value;
            ConfigValue? replacement = null;
            if (type == "coBool")
            {
                string text = value.Shape == ValueShape.Vector ? string.Join(",", value.Elements) : value.Text;
                int comma = text.IndexOf(',', StringComparison.Ordinal);
                string first = (comma >= 0 ? text[..comma] : text).Trim();
                string v = first is "0" or "1" ? first : LooksTrue(text) ? "1" : "0";
                if (value.Shape != ValueShape.Scalar || !string.Equals(value.Text, v, StringComparison.Ordinal))
                {
                    replacement = ConfigValue.Scalar(v);
                }
            }
            else if (value.Shape == ValueShape.Vector)
            {
                string[]? items = null;
                bool failed = false;
                for (int i = 0; i < value.Elements.Count; i++)
                {
                    string t = value.Elements[i].Trim();
                    if (t is "0" or "1" || string.Equals(t, ConfigTypes.NilText, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!LooksLikeEnumValue(t))
                    {
                        failed = true;
                        break;
                    }

                    items ??= [.. value.Elements];
                    items[i] = LooksTrue(t) || defaultTrue ? "1" : "0";
                }

                if (!failed && items is not null)
                {
                    replacement = ConfigValue.Vector(items);
                }
            }

            if (replacement is null)
            {
                continue;
            }

            b ??= document.ToBuilder();
            b.Set(kv.Key, replacement);
            string old = value.Shape != ValueShape.Vector ? value.Text
                : value.JsonStringOriginal ?? string.Join(value.Separator == '\0' ? "," : value.Separator.ToString(), value.Elements);
            string now = replacement.Shape == ValueShape.Vector ? string.Join(",", replacement.Elements) : replacement.Text;
            report.Add(new CompatibilityChange("Replaced", kv.Key, null, old, now, scope, EnumClause + "; 〔Lix Config.cpp 680-712〕"));
        }

        return b is null ? document : b.Build();
    }

    /// <summary>布尔键的值原版读入时替换而不报错（判定同 <see cref="ReplaceInvalidBools"/>）。严格读入（--config）据此把这类值记为告警而非 E-CFG-PARSE，留给读入替换。</summary>
    public static bool SubstitutesBool(string key, ConfigValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!TryBoolType(key, out string type, out _) || value.Shape == ValueShape.Raw)
        {
            return false;
        }

        if (type == "coBool")
        {
            return true;
        }

        if (type != "coBools" || value.Shape != ValueShape.Vector)
        {
            return false;
        }

        foreach (string el in value.Elements)
        {
            string t = el.Trim();
            if (!(t is "0" or "1" || string.Equals(t, ConfigTypes.NilText, StringComparison.Ordinal) || LooksLikeEnumValue(t)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>布尔键的原版类型（coBool / coBools）与缺省是否为真：原版缺省表（Lix）的布尔键，加上 U1-TCO 的布尔开关（不在 Lix 表内，缺省 false，非法值读作 0）。</summary>
    private static bool TryBoolType(string key, out string type, out bool defaultTrue)
    {
        if (ByKey.TryGetValue(key, out Entry? e))
        {
            type = e.Type;
            defaultTrue = e.Default.Trim() == "1";
            return type is "coBool" or "coBools";
        }

        foreach (U1tcoSwitches.Switch sw in U1tcoSwitches.All)
        {
            if (string.Equals(sw.Key, key, StringComparison.Ordinal) && sw.Type == "bool")
            {
                type = "coBool";
                defaultTrue = sw.Default.Trim() == "1";
                return true;
            }
        }

        type = string.Empty;
        defaultTrue = false;
        return false;
    }

    /// <summary>原版 <c>enum_looks_like_true_value</c>：去首尾空白后为 enabled 或 on（不分大小写）。</summary>
    private static bool LooksTrue(string text)
    {
        string t = text.Trim();
        return string.Equals(t, "enabled", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "on", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>原版 <c>looks_like_enum_value</c>：非空、至多 64 字符、字母起，只含字母数字、<c>_</c>、<c>-</c>。</summary>
    private static bool LooksLikeEnumValue(string t)
    {
        if (t.Length == 0 || t.Length > 64 || !char.IsAsciiLetter(t[0]))
        {
            return false;
        }

        foreach (char c in t)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Contains(IReadOnlyList<string> values, string text)
    {
        foreach (string v in values)
        {
            if (string.Equals(v, text, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, Entry> Load()
    {
        using Stream s = typeof(LixDefaults).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("embedded resource missing: " + ResourceName);
        using JsonDocument doc = JsonDocument.Parse(s);
        var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (JsonProperty p in doc.RootElement.GetProperty("keys").EnumerateObject())
        {
            List<string>? values = null;
            if (p.Value.TryGetProperty("enum_values", out JsonElement ev))
            {
                values = [];
                foreach (JsonElement x in ev.EnumerateArray())
                {
                    values.Add(x.GetString()!);
                }
            }

            var presetTypes = new List<string>();
            foreach (JsonElement x in p.Value.GetProperty("preset").EnumerateArray())
            {
                presetTypes.Add(x.GetString()!);
            }

            SortedKeys.Add(p.Name);
            map.Add(p.Name, new Entry(p.Name, p.Value.GetProperty("type").GetString()!, p.Value.GetProperty("default").GetString()!,
                p.Value.GetProperty("full_print_config").GetBoolean(), values, presetTypes, p.Value.GetProperty("project_option").GetBoolean(),
                new LoadSets(p.Value.GetProperty("variant").GetString()!, p.Value.GetProperty("extruder_option").GetBoolean(), p.Value.GetProperty("filament_option").GetBoolean(),
                    p.Value.GetProperty("filament_override").GetBoolean(), p.Value.GetProperty("filament_dev").GetBoolean()),
                p.Value.GetProperty("scalar_when_uniform").GetBoolean(), p.Value.GetProperty("nullable").GetBoolean(),
                p.Value.TryGetProperty("float_literal", out JsonElement fl) && fl.GetBoolean()));
        }

        // 宿主补登的原版选项（Lix 没有，照另一原版定义补进）。
        foreach (HostOptions.Option o in HostOptions.All)
        {
            if (map.TryAdd(o.Entry.Key, o.Entry))
            {
                SortedKeys.Add(o.Entry.Key);
            }
        }

        StableSort.Sort(CollectionsMarshal.AsSpan(SortedKeys), StringComparer.Ordinal);
        foreach (JsonElement x in doc.RootElement.GetProperty("project_options").EnumerateArray())
        {
            ProjectKeys.Add(x.GetString()!);
        }

        return map;
    }
}
