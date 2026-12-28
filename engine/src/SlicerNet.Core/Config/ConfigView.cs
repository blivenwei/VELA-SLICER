using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Config;

/// <summary>The filtered configuration view a stage reads through. Only declared keys and task inputs are readable. There is no
/// unfiltered accessor.</summary>
public sealed class ConfigView
{
    private readonly ExpandedConfig config;
    private readonly ConfigReadDeclaration declaration;
    private readonly TaskInputs inputs;
    private readonly long zTranslationNm;
    private readonly ConfigReadLog.EntryReads? reads;
    private readonly bool sizeOnly;
    private ConfigView? sizeView;

    /// <param name="plate">
    /// 盘上下文：必填，没有缺省值、没有不带它的重载；漏传即 <see cref="ArgumentNullException"/>（内部错误 70），不会静默按盘 1 取盘向量键。
    /// </param>
    public ConfigView(ExpandedConfig config, ConfigReadDeclaration declaration, TaskInputs inputs, long zTranslationNm, PlateContext plate)
        : this(config, declaration, inputs, zTranslationNm, plate, null)
    {
    }

    /// <summary>同上；<paramref name="reads"/> 非 null 时记下经本视图读过的键（D-PERF-012 3.1），读到的值不变。</summary>
    internal ConfigView(ExpandedConfig config, ConfigReadDeclaration declaration, TaskInputs inputs, long zTranslationNm, PlateContext plate, ConfigReadLog.EntryReads? reads)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(plate);
        this.config = config;
        this.declaration = declaration;
        this.inputs = inputs;
        this.zTranslationNm = zTranslationNm;
        this.reads = reads;
        Plate = plate;
    }

    private ConfigView(ConfigView full)
        : this(full.config, full.declaration, full.inputs, full.zTranslationNm, full.Plate, full.reads) => sizeOnly = true;

    /// <summary>
    /// 同一份配置的视图，供只看一个数是 0、不到 1 还是至少 1 的读取用（例：填充率是否为 0、间隙填充速度是否为 0）：读到的值不变，
    /// 读取记录里记成"只看大小"，两次都至少为 1 时视为没变（<see cref="ExpandedConfig.SameSize"/>）。
    /// </summary>
    internal ConfigView OnlySize => reads is null || sizeOnly ? this : sizeView ??= new ConfigView(this);

    /// <summary>所选盘：盘向量键只经 <see cref="GetPlateElement"/> 按它取元素。</summary>
    public PlateContext Plate { get; }

    public int FilamentCount => config.FilamentCount;

    /// <summary>盘向量键（<see cref="VectorExpansion.PerPlate"/>）按所选盘取元素：越界照原版取第 0 个元素并标出；缺键为 0 个元素。非盘向量键为编程错误。取出的是元素原文，数值解析由使用方做。</summary>
    public PlateVectorElement GetPlateElement(string key)
    {
        KeyDefinition? def = KeyRegistry.Find(key);
        if (def is null || def.Expansion != VectorExpansion.PerPlate)
        {
            throw new ArgumentException(key + " is not a per-plate key (D-CFG-001 2.9 item 2)", nameof(key));
        }

        ConfigRead<string> text = GetText(key);
        return PlateVector.Select(key, text.IsOk ? text.Value : null, Plate);
    }

    public RunMode RunMode
    {
        get
        {
            if (!declaration.Declares(TaskInput.RunMode))
            {
                throw new UndeclaredConfigReadException(declaration.Owner + ": undeclared task input RunMode");
            }

            return inputs.RunMode;
        }
    }

    /// <summary>Effective value text in single-line form (any declared key). Under the whole-text declaration an unrecognized key
    /// reads its text as written.</summary>
    public ConfigRead<string> GetText(string key)
    {
        Declared(key);
        EffectiveValue? v = config.Effective.Get(key);
        if (v is not null)
        {
            return new ConfigRead<string>(ReadStatus.Ok, v.LineText());
        }

        string? raw = declaration.AllKeysText ? config.Effective.GetUnrecognizedText(key) : null;
        return raw is null ? ConfigRead<string>.Of(ReadStatus.Missing) : new ConfigRead<string>(ReadStatus.Ok, raw);
    }

    /// <summary>Every key the whole-text declaration covers, with its effective text, in key byte order (what P2 judges and P8 writes
    /// to CONFIG_BLOCK). Only for a stage with the whole-text declaration.</summary>
    public IReadOnlyList<ConfigTextEntry> AllTexts()
    {
        if (!declaration.AllKeysText)
        {
            throw new UndeclaredConfigReadException(declaration.Owner + ": AllTexts needs the whole-text declaration");
        }

        reads?.AddAll();

        var list = new List<ConfigTextEntry>();
        foreach (EffectiveValue v in config.Effective.Values)
        {
            if (!string.Equals(v.Key, ConfigTables.MachineCalibration, StringComparison.Ordinal))
            {
                list.Add(new ConfigTextEntry(v.Key, v.LineText(), false));
            }
        }

        foreach (KeyValuePair<string, string> kv in config.Effective.UnrecognizedTexts)
        {
            if (!string.Equals(kv.Key, ConfigTables.MachineCalibration, StringComparison.Ordinal))
            {
                list.Add(new ConfigTextEntry(kv.Key, kv.Value, true));
            }
        }

        ConfigTextEntry[] sorted = list.ToArray();
        StableSort.Sort(sorted, TextEntryOrder.Instance);
        return sorted;
    }

    /// <summary>工艺类按头表在头 <paramref name="a"/> 与头 <paramref name="b"/> 上全部同值（<see
    /// cref="ExpandedConfig.SameProcessValues"/>）。只给出是否同值，不给出任何键值，所以不受读取声明限制。</summary>
    internal bool SameProcessValues(int a, int b)
    {
        reads?.AddAll();
        return config.SameProcessValues(a, b);
    }

    /// <summary>
    /// The expanded configuration behind this view, for G-code template evaluation and the CONFIG_BLOCK exclusion rule only
    /// (templates may read any key). Only a view with the whole-text declaration (P8, <c>AllKeysAsText</c>) may call this.
    /// </summary>
    internal ExpandedConfig ConfigForTemplates()
    {
        if (!declaration.AllKeysText)
        {
            throw new UndeclaredConfigReadException(declaration.Owner + ": template evaluation needs the whole-text declaration");
        }

        reads?.AddAll();
        return config;
    }

    /// <summary>Number of physical heads the per-head tables are expanded to.</summary>
    public int HeadCount => config.HeadCount;

    /// <summary>Length key (dimension "长度") in nm: binary64(text) × 10^6, one HalfUp.</summary>
    public ConfigRead<long> GetLengthNm(string key, int head = -1) =>
        ToNm(Number(key, KeyDimension.Length, head, -1));

    /// <summary>Length key (dimension "长度") as the binary64 mm value before nm conversion, for threshold tests the reference makes in mm.</summary>
    public ConfigRead<ConfigNumberValue> GetLengthMm(string key, int head = -1) => Number(key, KeyDimension.Length, head, -1);

    /// <summary>Absolute Z key ("Z 向长度") in nm plus the view's Z translation.</summary>
    public ConfigRead<long> GetZNm(string key, int head = -1)
    {
        ConfigRead<long> r = ToNm(Number(key, KeyDimension.ZLength, head, -1));
        if (!r.IsOk)
        {
            return r;
        }

        long sum;
        try
        {
            sum = checked(r.Value + zTranslationNm);
        }
        catch (OverflowException)
        {
            return ConfigRead<long>.Of(ReadStatus.Unparsed);
        }

        return new ConfigRead<long>(ReadStatus.Ok, sum);
    }

    /// <summary>
    /// "长度或百分比" key in nm for the region's physical <paramref name="head"/>. A percentage is taken of the key's confirmed base
    /// key at the same head: the exact product of the two binary64 values divided by 100, rounded once with HalfUp. The base comes
    /// from the confirmation, never from the caller.
    /// </summary>
    /// <remarks>
    /// A chained row is resolved here (base first, then <see cref="LengthConversion.ScalePercentNm"/>). `infill_anchor` is read by P6 with
    /// <see cref="GetLengthOrPercent"/> instead: its percentage applies to a spacing P6 derives.
    /// </remarks>
    public ConfigRead<long> GetLengthOrPercentNm(string key, int head) => LengthOrPercentNm(key, head, 0);

    /// <summary>
    /// The percentage number as written (400 for "400%") of a "mm or a percentage" or plain percentage (`%`) key; any other confirmed
    /// dimension throws <see cref="ConfigAccessException"/>. A value written in mm → Unparsed; use <see cref="GetLengthOrPercentNm"/>
    /// or <see cref="GetLengthOrPercent"/> for either form.
    /// </summary>
    public ConfigRead<double> GetPercent(string key, int head = -1)
    {
        Declared(key, out ConfigAccess access, out KeyDimension dim);
        if (access != ConfigAccess.Typed)
        {
            throw new UndeclaredConfigReadException(declaration.Owner + ": " + key + " is declared for text access only");
        }

        if (dim is not (KeyDimension.LengthOrPercent or KeyDimension.NonLength))
        {
            throw new ConfigAccessException(declaration.Owner + ": " + key + " has confirmed dimension " + dim.ToString() + ", read as a percentage");
        }

        KeyDefinition def = KeyRegistry.Find(key)!;
        ConfigRead<ConfigNumberValue> v = Number(key, dim, def.Expansion == VectorExpansion.Scalar ? -1 : head, -1);
        if (!v.IsOk)
        {
            return ConfigRead<double>.Of(v.Status);
        }

        return v.Value.IsPercent ? new ConfigRead<double>(ReadStatus.Ok, v.Value.Value) : ConfigRead<double>.Of(ReadStatus.Unparsed);
    }

    /// <summary>
    /// The element text that applies to <paramref name="head"/> (0-based), under any declaration, selected by the same slot identity
    /// as the typed readers: a scalar key's single value; a per-extruder, printer-slot or process-slot key's entry for the head
    /// (layout B: the head's selected variant, not the head-th element); any other list key's single element. Missing / nil slots read
    /// Missing; a per-filament key throws. For P2 rules that classify the written form of a key along a percentage chain.
    /// </summary>
    public ConfigRead<string> GetHeadElementText(string key, int head)
    {
        Declared(key);
        KeyDefinition def = KeyRegistry.Find(key) ?? throw new ConfigAccessException(declaration.Owner + ": unknown key " + key);
        EffectiveValue? v = config.Effective.Get(key);
        if (v is null)
        {
            return ConfigRead<string>.Of(ReadStatus.Missing);
        }

        if (v.IsUnparsed)
        {
            return ConfigRead<string>.Of(ReadStatus.Unparsed);
        }

        switch (def.Expansion)
        {
            case VectorExpansion.Scalar:
                return new ConfigRead<string>(ReadStatus.Ok, v.Texts[0]);
            case VectorExpansion.PerExtruder:
            case VectorExpansion.PerExtruderSlot:
            case VectorExpansion.PrinterSlot:
            case VectorExpansion.ProcessSlot:
            {
                PerHeadTable? t = config.GetHeadTable(key);
                if (t is null)
                {
                    return ConfigRead<string>.Of(ReadStatus.Unparsed);
                }

                if (head < 0 || head >= t.HeadCount)
                {
                    throw new ConfigAccessException(declaration.Owner + ": head index out of range for " + key);
                }

                HeadEntry? entry = t.Get(head, 0);
                return entry is null ? ConfigRead<string>.Of(ReadStatus.Unparsed)
                    : entry.Value.Source.IsMissing ? ConfigRead<string>.Of(ReadStatus.Missing)
                    : new ConfigRead<string>(ReadStatus.Ok, entry.Value.Text);
            }

            case VectorExpansion.PerFilament:
            case VectorExpansion.PerFilamentSlot:
                throw new ConfigAccessException(declaration.Owner + ": " + key + " is per filament; use the filament accessor");
            case VectorExpansion.MachineLimits:
                // 机器限值每头有多组（set），只给头号无法确定取哪一组；不静默返回 Unparsed。
                throw new ConfigAccessException(declaration.Owner + ": " + key + " is a machine-limit key with several sets per head; use the typed machine-limit reader with a set index");
            default:
                return v.Count == 1 && !v.Sources[0].IsMissing ? new ConfigRead<string>(ReadStatus.Ok, v.Texts[0]) : ConfigRead<string>.Of(ReadStatus.Unparsed);
        }
    }

    /// <summary>
    /// The element text of a per-filament or per-filament-slot key for logical filament <paramref name="filament"/> placed on
    /// <paramref name="head"/>, under any declaration, selected like the typed filament readers. Missing key or slot without a source →
    /// Missing; unparsed value or no element → Unparsed; a written <c>nil</c> is returned as its text. For P2 rules that compare with the U1 default.
    /// </summary>
    public ConfigRead<string> GetFilamentElementText(string key, int filament, int head)
    {
        Declared(key);
        KeyDefinition def = KeyRegistry.Find(key) ?? throw new ConfigAccessException(declaration.Owner + ": unknown key " + key);
        if (def.Expansion is not (VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot))
        {
            throw new ConfigAccessException(declaration.Owner + ": " + key + " is not per filament");
        }

        if (filament < 0 || filament >= config.FilamentCount || head < 0 || head >= config.HeadCount)
        {
            throw new ConfigAccessException(declaration.Owner + ": filament or head index out of range for " + key);
        }

        EffectiveValue? v = config.Effective.Get(key);
        if (v is null)
        {
            return ConfigRead<string>.Of(ReadStatus.Missing);
        }

        HeadEntry? entry = config.GetFilamentEntry(key, filament, head, out _);
        return v.IsUnparsed || entry is null ? ConfigRead<string>.Of(ReadStatus.Unparsed)
            : entry.Value.Source.IsMissing ? ConfigRead<string>.Of(ReadStatus.Missing)
            : new ConfigRead<string>(ReadStatus.Ok, entry.Value.Text);
    }

    /// <summary>The element index (variant column) the per-filament readers select for <paramref name="filament"/> on <paramref
    /// name="head"/> (the original's <c>get_filament_config_index</c>), or null when the key is missing, unparsed or has no element
    /// for the filament.</summary>
    public int? GetFilamentElementIndex(string key, int filament, int head)
    {
        Declared(key);
        if (filament < 0 || filament >= config.FilamentCount || head < 0 || head >= config.HeadCount)
        {
            throw new ConfigAccessException(declaration.Owner + ": filament or head index out of range for " + key);
        }

        HeadEntry? entry = config.GetFilamentEntry(key, filament, head, out _);
        return entry is { Element: >= 0 } e ? e.Element : null;
    }

    /// <summary>A "mm or a percentage" key in raw form: a length in nm, or the percentage with its confirmed base key, for a stage
    /// that applies the percentage to a quantity it derives itself.</summary>
    public ConfigRead<LengthOrPercentValue> GetLengthOrPercent(string key, int head)
    {
        KeyDefinition def = TypedDeclared(key, KeyDimension.LengthOrPercent);
        ConfigRead<ConfigNumberValue> v = Number(key, KeyDimension.LengthOrPercent, def.Expansion == VectorExpansion.Scalar ? -1 : head, -1);
        if (!v.IsOk)
        {
            return ConfigRead<LengthOrPercentValue>.Of(v.Status);
        }

        if (v.Value.IsPercent)
        {
            string baseKey = declaration.PercentBaseOf(key) ?? throw new ConfigAccessException(declaration.Owner + ": " + key + " has no confirmed percentage base");
            return new ConfigRead<LengthOrPercentValue>(ReadStatus.Ok, new LengthOrPercentValue(true, 0, v.Value.Value, baseKey));
        }

        ConfigRead<long> nm = ToNm(v);
        return nm.IsOk ? new ConfigRead<LengthOrPercentValue>(ReadStatus.Ok, new LengthOrPercentValue(false, nm.Value, 0, null)) : ConfigRead<LengthOrPercentValue>.Of(nm.Status);
    }

    /// <summary>
    /// "mm or a percentage of the confirmed base" at <paramref name="head"/>. A length base: one rounding from the two exact binary64
    /// values. A chained base: resolved to nm at the same head first, then <see cref="LengthConversion.ScalePercentNm"/> — one rounding per level.
    /// </summary>
    private ConfigRead<long> LengthOrPercentNm(string key, int head, int depth)
    {
        KeyDefinition def = TypedDeclared(key, KeyDimension.LengthOrPercent);
        ConfigRead<ConfigNumberValue> v = Number(key, KeyDimension.LengthOrPercent, def.Expansion == VectorExpansion.Scalar ? -1 : head, -1);
        if (!v.IsOk)
        {
            return ConfigRead<long>.Of(v.Status);
        }

        if (!v.Value.IsPercent)
        {
            return ToNm(v);
        }

        string baseKey = declaration.PercentBaseOf(key) ?? throw new ConfigAccessException(declaration.Owner + ": " + key + " has no confirmed percentage base");
        Declared(baseKey, out ConfigAccess _, out KeyDimension baseDim);
        if (baseDim == KeyDimension.LengthOrPercent)
        {
            if (depth > 0)
            {
                throw new ConfigAccessException(declaration.Owner + ": percentage chain of " + key + " is longer than two levels");
            }

            ConfigRead<long> chained = LengthOrPercentNm(baseKey, head, depth + 1);
            if (!chained.IsOk)
            {
                return chained;
            }

            ConversionResult scaled = LengthConversion.ScalePercentNm(chained.Value, v.Value.Value);
            return scaled.IsOk ? new ConfigRead<long>(ReadStatus.Ok, scaled.Value) : ConfigRead<long>.Of(ReadStatus.Unparsed);
        }

        KeyDefinition baseDef = TypedDeclared(baseKey, KeyDimension.Length);
        ConfigRead<ConfigNumberValue> b = Number(baseKey, KeyDimension.Length, baseDef.Expansion == VectorExpansion.Scalar ? -1 : head, -1);
        if (!b.IsOk)
        {
            return ConfigRead<long>.Of(b.Status);
        }

        if (b.Value.IsPercent)
        {
            return ConfigRead<long>.Of(ReadStatus.Unparsed);
        }

        return PercentOfNm(b.Value.Value, v.Value.Value, out long nm) ? new ConfigRead<long>(ReadStatus.Ok, nm) : ConfigRead<long>.Of(ReadStatus.Unparsed);
    }

    /// <summary>Point element ("长度（XY 点）") in nm.</summary>
    public ConfigRead<(long X, long Y)> GetPointNm(string key, int element) => PointNm(key, -1, element);

    /// <summary>Per-head point key ("长度（XY 点）", one point per head, e.g. <c>extruder_offset</c>) at <paramref name="head"/>, in nm.</summary>
    public ConfigRead<(long X, long Y)> GetHeadPointNm(string key, int head) => PointNm(key, head, -1);

    private ConfigRead<(long X, long Y)> PointNm(string key, int head, int element)
    {
        ConfigRead<TypedElement> e = Element(key, KeyDimension.PointLength, head, element);
        if (!e.IsOk)
        {
            return ConfigRead<(long, long)>.Of(e.Status);
        }

        if (e.Value.Kind != TypedKind.Point)
        {
            return ConfigRead<(long, long)>.Of(ReadStatus.Unparsed);
        }

        ConversionResult x = LengthConversion.FromMm(e.Value.Points[0]);
        ConversionResult y = LengthConversion.FromMm(e.Value.Points[1]);
        return x.IsOk && y.IsOk ? new ConfigRead<(long, long)>(ReadStatus.Ok, (x.Value, y.Value)) : ConfigRead<(long, long)>.Of(ReadStatus.Unparsed);
    }

    /// <summary>填充区重叠量用的百分比换算：<paramref name="baseNm"/> × 百分比 / 100，照原版 binary64 逐步求值后向零截断。写成非百分比、结果越界时 Unparsed。</summary>
    public ConfigRead<long> GetPercentOfNmLix(string key, long baseNm, int head = -1)
    {
        ConfigRead<ConfigNumberValue> v = Number(key, KeyDimension.NonLength, head, -1);
        if (!v.IsOk)
        {
            return ConfigRead<long>.Of(v.Status);
        }

        if (!v.Value.IsPercent)
        {
            return ConfigRead<long>.Of(ReadStatus.Unparsed);
        }

        // 原版 coord_t(scale_(opt.get_abs_value(unscale<double>(base))))：binary64 逐步求值、向零截断〔Lix PerimeterGenerator.cpp〕。
        const double ScalingFactor = 0.000001;
        double r = baseNm * ScalingFactor * v.Value.Value / 100 / ScalingFactor;
        return double.IsFinite(r) && Math.Abs(r) < 9.2e18 ? new ConfigRead<long>(ReadStatus.Ok, (long)r) : ConfigRead<long>.Of(ReadStatus.Unparsed);
    }

    /// <summary>A percentage key (`%`, non-length) applied to a length the stage computed: HalfUp(<paramref name="baseNm"/> × percent
    /// / 100). A value written without `%` or a result outside ±(2^63 − 1) nm → Unparsed.</summary>
    public ConfigRead<long> GetPercentOfNm(string key, long baseNm, int head = -1)
    {
        ConfigRead<ConfigNumberValue> v = Number(key, KeyDimension.NonLength, head, -1);
        if (!v.IsOk)
        {
            return ConfigRead<long>.Of(v.Status);
        }

        if (!v.Value.IsPercent)
        {
            return ConfigRead<long>.Of(ReadStatus.Unparsed);
        }

        ConversionResult r = LengthConversion.ScalePercentNm(baseNm, v.Value.Value);
        return r.IsOk ? new ConfigRead<long>(ReadStatus.Ok, r.Value) : ConfigRead<long>.Of(ReadStatus.Unparsed);
    }

    /// <summary>
    /// A speed / acceleration that may be written as a percentage of its confirmed base: an absolute value reads as binary64; a
    /// percentage reads the base key at the same head and gives p × base / 100 correctly rounded to binary64 (ties to even). Unparsed when
    /// the base is itself a percentage, is 0 (acceleration 0 = "use the default"), or the result overflows.
    /// </summary>
    public ConfigRead<double> GetNonLengthOrPercent(string key, int head = -1) => GetNonLengthOrPercent(key, head, null);

    /// <summary>
    /// 同上；基准键缺键时以 <paramref name="baseIfMissing"/>（原版缺省）为基准换算百分比（原版缺键即取缺省值再 <c>get_abs_value</c>）。
    /// </summary>
    public ConfigRead<double> GetNonLengthOrPercent(string key, int head, double? baseIfMissing)
    {
        KeyDefinition def = TypedDeclared(key, KeyDimension.NonLengthOrPercent);
        ConfigRead<ConfigNumberValue> v = Number(key, KeyDimension.NonLengthOrPercent, def.Expansion == VectorExpansion.Scalar ? -1 : head, -1);
        if (!v.IsOk)
        {
            return ConfigRead<double>.Of(v.Status);
        }

        if (!v.Value.IsPercent)
        {
            return new ConfigRead<double>(ReadStatus.Ok, v.Value.Value);
        }

        if (declaration.IsPercentUnsupported(key))
        {
            return ConfigRead<double>.Of(ReadStatus.Unparsed); // the table rules this key's percentage form unsupported (wipe_speed)
        }

        string baseKey = declaration.PercentBaseOf(key) ?? throw new ConfigAccessException(declaration.Owner + ": " + key + " has no confirmed percentage base");
        KeyDefinition baseDef = TypedDeclared(baseKey, KeyDimension.NonLength);
        ConfigRead<ConfigNumberValue> b = Number(baseKey, KeyDimension.NonLength, baseDef.Expansion == VectorExpansion.Scalar ? -1 : head, -1);
        if (b.Status == ReadStatus.Missing && baseIfMissing is double d)
        {
            b = new ConfigRead<ConfigNumberValue>(ReadStatus.Ok, new ConfigNumberValue(d, false));
        }

        if (!b.IsOk)
        {
            return ConfigRead<double>.Of(b.Status);
        }

        if (b.Value.Value == 0 && !b.Value.IsPercent && ZeroBaseIsZero(key))
        {
            // 加速度：基准 0 时照原版按 百分比 × 0 = 0〔OrcaSlicer Config.cpp get_abs_value〕，0 即不控制该加速度。
            return new ConfigRead<double>(ReadStatus.Ok, 0);
        }

        if (b.Value.IsPercent || b.Value.Value == 0)
        {
            return ConfigRead<double>.Of(ReadStatus.Unparsed);
        }

        return PercentOfNumber.TryCompute(v.Value.Value, b.Value.Value, out double r) ? new ConfigRead<double>(ReadStatus.Ok, r) : ConfigRead<double>.Of(ReadStatus.Unparsed);
    }

    /// <summary>百分比键的基准为 0 时按 0 处理的键：基准为加速度的四个键（原版基准 0 即 0，加速度 0 即不写；速度类基准原版最小值为 1，范围检查先拒，不在此列）。</summary>
    internal static bool ZeroBaseIsZero(string key) => key.EndsWith("_acceleration", StringComparison.Ordinal);

    /// <summary>Non-length number (binary64); percent keys keep the number before '%'.</summary>
    public ConfigRead<ConfigNumberValue> GetNumber(string key, int head = -1) => Number(key, KeyDimension.NonLength, head, -1);

    /// <summary>Machine-limit key: set 0 or 1 of the head.</summary>
    public ConfigRead<ConfigNumberValue> GetMachineLimit(string key, int head, int set) => Number(key, KeyDimension.NonLength, head, set);

    public ConfigRead<int> GetInt(string key, int head = -1)
    {
        ConfigRead<TypedElement> e = Element(key, KeyDimension.WholeNumber, head, -1);
        if (!e.IsOk)
        {
            return ConfigRead<int>.Of(e.Status);
        }

        return e.Value.Kind == TypedKind.Whole ? new ConfigRead<int>(ReadStatus.Ok, (int)e.Value.IntegerValue) : ConfigRead<int>.Of(ReadStatus.Unparsed);
    }

    public ConfigRead<bool> GetBool(string key, int head = -1)
    {
        ConfigRead<TypedElement> e = Element(key, KeyDimension.Boolean, head, -1);
        if (!e.IsOk)
        {
            return ConfigRead<bool>.Of(e.Status);
        }

        return e.Value.Kind switch
        {
            TypedKind.Bool => new ConfigRead<bool>(ReadStatus.Ok, e.Value.IntegerValue != 0),
            TypedKind.Real => new ConfigRead<bool>(ReadStatus.Ok, e.Value.Number != 0), // "bool 或数值": non-zero is true
            _ => ConfigRead<bool>.Of(ReadStatus.Unparsed),
        };
    }

    public ConfigRead<string> GetEnum(string key, int head = -1)
    {
        ConfigRead<TypedElement> e = Element(key, KeyDimension.Enumeration, head, -1);
        return e.IsOk ? new ConfigRead<string>(ReadStatus.Ok, e.Value.Text!) : ConfigRead<string>.Of(e.Status);
    }

    public ConfigRead<ConfigNumberValue> GetFilamentNumber(string key, int filament, int head)
    {
        ConfigRead<TypedElement> e = FilamentElement(key, KeyDimension.NonLength, filament, head);
        return ToNumberRead(e) with { AssumedFirstSlot = e.AssumedFirstSlot };
    }

    /// <summary>Per-filament length in nm.</summary>
    public ConfigRead<long> GetFilamentLengthNm(string key, int filament, int head)
    {
        ConfigRead<TypedElement> e = FilamentElement(key, KeyDimension.Length, filament, head);
        return ToNm(ToNumberRead(e)) with { AssumedFirstSlot = e.AssumedFirstSlot };
    }

    /// <summary>Per-filament absolute Z in nm plus the view's Z translation.</summary>
    public ConfigRead<long> GetFilamentZNm(string key, int filament, int head)
    {
        ConfigRead<TypedElement> e = FilamentElement(key, KeyDimension.ZLength, filament, head);
        ConfigRead<long> r = ToNm(ToNumberRead(e));
        if (!r.IsOk)
        {
            return r with { AssumedFirstSlot = e.AssumedFirstSlot };
        }

        long sum;
        try
        {
            sum = checked(r.Value + zTranslationNm);
        }
        catch (OverflowException)
        {
            return ConfigRead<long>.Of(ReadStatus.Unparsed) with { AssumedFirstSlot = e.AssumedFirstSlot };
        }

        return new ConfigRead<long>(ReadStatus.Ok, sum) { AssumedFirstSlot = e.AssumedFirstSlot };
    }

    /// <summary>Per-filament integer ("整数").</summary>
    public ConfigRead<int> GetFilamentInt(string key, int filament, int head)
    {
        ConfigRead<TypedElement> e = FilamentElement(key, KeyDimension.WholeNumber, filament, head);
        if (!e.IsOk)
        {
            return ConfigRead<int>.Of(e.Status) with { AssumedFirstSlot = e.AssumedFirstSlot };
        }

        return (e.Value.Kind == TypedKind.Whole ? new ConfigRead<int>(ReadStatus.Ok, (int)e.Value.IntegerValue) : ConfigRead<int>.Of(ReadStatus.Unparsed)) with { AssumedFirstSlot = e.AssumedFirstSlot };
    }

    /// <summary>Per-filament bool; a "bool 或数值" key reads non-zero as true.</summary>
    public ConfigRead<bool> GetFilamentBool(string key, int filament, int head)
    {
        ConfigRead<TypedElement> e = FilamentElement(key, KeyDimension.Boolean, filament, head);
        if (!e.IsOk)
        {
            return ConfigRead<bool>.Of(e.Status) with { AssumedFirstSlot = e.AssumedFirstSlot };
        }

        ConfigRead<bool> r = e.Value.Kind switch
        {
            TypedKind.Bool => new ConfigRead<bool>(ReadStatus.Ok, e.Value.IntegerValue != 0),
            TypedKind.Real => new ConfigRead<bool>(ReadStatus.Ok, e.Value.Number != 0),
            _ => ConfigRead<bool>.Of(ReadStatus.Unparsed),
        };
        return r with { AssumedFirstSlot = e.AssumedFirstSlot };
    }

    /// <summary>Per-filament enum literal ("枚举").</summary>
    public ConfigRead<string> GetFilamentEnum(string key, int filament, int head)
    {
        ConfigRead<TypedElement> e = FilamentElement(key, KeyDimension.Enumeration, filament, head);
        return (e.IsOk ? new ConfigRead<string>(ReadStatus.Ok, e.Value.Text!) : ConfigRead<string>.Of(e.Status)) with { AssumedFirstSlot = e.AssumedFirstSlot };
    }

    /// <summary>
    /// Element of a per-filament or per-filament-slot key for <paramref name="filament"/> read on <paramref name="head"/>; the key must be
    /// typed-declared with dimension <paramref name="expected"/>. Missing key or slot without a source → Missing; a written `nil` → Nil;
    /// no element, an unparsed value or an element that does not parse → Unparsed.
    /// </summary>
    private ConfigRead<TypedElement> FilamentElement(string key, KeyDimension expected, int filament, int head)
    {
        KeyDefinition def = TypedDeclared(key, expected);
        if (def.Expansion is not (VectorExpansion.PerFilament or VectorExpansion.PerFilamentSlot))
        {
            throw new ConfigAccessException(declaration.Owner + ": " + key + " is not per filament");
        }

        if (filament < 0 || filament >= config.FilamentCount)
        {
            throw new ConfigAccessException(declaration.Owner + ": filament index out of range for " + key);
        }

        if (head < 0 || head >= config.HeadCount)
        {
            throw new ConfigAccessException(declaration.Owner + ": head index out of range for " + key + " (R-0040 F-2)");
        }

        EffectiveValue? v = config.Effective.Get(key);
        if (v is null)
        {
            return ConfigRead<TypedElement>.Of(ReadStatus.Missing);
        }

        HeadEntry? entry = config.GetFilamentEntry(key, filament, head, out bool assumed);
        if (v.IsUnparsed || entry is null)
        {
            return ConfigRead<TypedElement>.Of(ReadStatus.Unparsed);
        }

        if (entry.Value.Source.IsMissing)
        {
            return ConfigRead<TypedElement>.Of(ReadStatus.Missing) with { AssumedFirstSlot = assumed }; // no layer gives this slot a value
        }

        if (!ConfigTypes.TryParseElement(def, ConfigTypes.ReadType(def, expected), entry.Value.Text, def.IsVector, out TypedElement e, out _))
        {
            return ConfigRead<TypedElement>.Of(ReadStatus.Unparsed) with { AssumedFirstSlot = assumed };
        }

        return (e.Kind == TypedKind.Nil ? ConfigRead<TypedElement>.Of(ReadStatus.Nil) : new ConfigRead<TypedElement>(ReadStatus.Ok, e)) with { AssumedFirstSlot = assumed };
    }

    private static ConfigRead<ConfigNumberValue> ToNumberRead(ConfigRead<TypedElement> e)
    {
        if (!e.IsOk)
        {
            return ConfigRead<ConfigNumberValue>.Of(e.Status);
        }

        return e.Value.Kind switch
        {
            TypedKind.Real => new ConfigRead<ConfigNumberValue>(ReadStatus.Ok, new ConfigNumberValue(e.Value.Number, false)),
            TypedKind.Percent => new ConfigRead<ConfigNumberValue>(ReadStatus.Ok, new ConfigNumberValue(e.Value.Number, true)),
            TypedKind.Whole => new ConfigRead<ConfigNumberValue>(ReadStatus.Ok, new ConfigNumberValue(e.Value.IntegerValue, false)),
            _ => ConfigRead<ConfigNumberValue>.Of(ReadStatus.Unparsed),
        };
    }

    public void WriteCanonical(IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write("CFG"u8);
        writer.Write([(byte)1]);
        foreach (TaskInput t in declaration.Inputs)
        {
            WriteString(writer, t switch
            {
                TaskInput.RunMode => "run_mode",
                _ => throw new InvalidOperationException("task input without a canonical name"),
            });
            writer.Write([(byte)'R', (byte)inputs.RunMode]);
        }

        if (declaration.AllKeysText)
        {
            // Every effective key but u1tco_machine_calibration, u1tco_* switches and unrecognized keys included, in key byte order.
            // An unrecognized key carries the tag 'K' instead of 'T' so that it cannot collide with a known key's text.
            foreach (ConfigTextEntry e in AllTexts())
            {
                WriteString(writer, e.Key);
                writer.Write([e.IsUnrecognized ? (byte)'K' : (byte)'T']);
                WriteString(writer, e.Text);
            }

            return;
        }

        foreach (string key in declaration.Keys)
        {
            declaration.TryGet(key, out ConfigAccess access, out _);
            WriteString(writer, key);
            EffectiveValue? v = config.Effective.Get(key);
            if (access == ConfigAccess.Text)
            {
                writer.Write([(byte)'T']);
                if (v is null)
                {
                    writer.Write([(byte)0]);
                }
                else
                {
                    WriteString(writer, v.LineText());
                }

                continue;
            }

            writer.Write([(byte)'Y']);
            WriteTypedValue(writer, key, v);
        }
    }

    private void WriteTypedValue(IBufferWriter<byte> w, string key, EffectiveValue? v)
    {
        if (v is null)
        {
            w.Write([(byte)0]);
            return;
        }

        if (v.IsUnparsed || v.Definition is null)
        {
            w.Write([(byte)'U']);
            WriteString(w, v.LineText());
            return;
        }

        KeyDefinition def = v.Definition;
        declaration.TryGet(key, out _, out KeyDimension dim);
        ConfigValueType readType = ConfigTypes.ReadType(def, dim); // confirmed dimension wins over the appendix type
        switch (def.Expansion)
        {
            case VectorExpansion.Scalar:
                WriteElement(w, def, readType, v.Texts[0], false);
                return;
            case VectorExpansion.PerExtruder:
            case VectorExpansion.PerExtruderSlot:
            case VectorExpansion.PrinterSlot:
            case VectorExpansion.ProcessSlot:
            case VectorExpansion.MachineLimits:
                {
                    PerHeadTable? t = config.GetHeadTable(key);
                    if (t is null)
                    {
                        w.Write([(byte)'U']);
                        WriteString(w, v.LineText());
                        return;
                    }

                    w.Write([(byte)'H']);
                    WriteU32(w, t.Entries.Count);
                    foreach (HeadEntry? e in t.Entries)
                    {
                        WriteEntry(w, def, readType, e);
                    }

                    return;
                }

            case VectorExpansion.PerFilament:
            case VectorExpansion.PerFilamentSlot:
                w.Write([(byte)'L']);
                WriteU32(w, config.FilamentCount);
                for (int i = 0; i < config.FilamentCount; i++)
                {
                    WriteEntry(w, def, readType, config.FilamentHeads[i] < 0 ? null : config.GetFilamentEntry(key, i, config.FilamentHeads[i], out _)); // invalid filament_map entry: 'M'
                }

                return;
            default:
                w.Write([(byte)'V']);
                WriteU32(w, v.Count);
                for (int i = 0; i < v.Count; i++)
                {
                    WriteEntry(w, def, readType, new HeadEntry(v.Texts[i], v.Sources[i], i));
                }

                return;
        }
    }

    /// <summary>One element: 'M' when no slot corresponds, 'O' when no layer gives the slot a value, 'N' for a written nil, otherwise
    /// the typed element.</summary>
    private static void WriteEntry(IBufferWriter<byte> w, KeyDefinition def, ConfigValueType t, HeadEntry? e)
    {
        if (e is null)
        {
            w.Write([(byte)'M']);
        }
        else if (e.Value.Source.IsMissing)
        {
            w.Write([(byte)'O']);
        }
        else
        {
            WriteElement(w, def, t, e.Value.Text, true);
        }
    }

    private static void WriteElement(IBufferWriter<byte> w, KeyDefinition def, ConfigValueType t, string text, bool inVector)
    {
        if (!ConfigTypes.TryParseElement(def, t, text, inVector, out TypedElement e, out _))
        {
            w.Write([(byte)'U']);
            WriteString(w, text);
            return;
        }

        switch (e.Kind)
        {
            case TypedKind.Nil:
                w.Write([(byte)'N']);
                break;
            case TypedKind.Real:
                w.Write([(byte)'F']);
                WriteDouble(w, e.Number);
                break;
            case TypedKind.Percent:
                w.Write([(byte)'P']);
                WriteDouble(w, e.Number);
                break;
            case TypedKind.Whole:
                w.Write([(byte)'I']);
                WriteI64(w, e.IntegerValue);
                break;
            case TypedKind.Bool:
                w.Write([(byte)'B', (byte)e.IntegerValue]);
                break;
            case TypedKind.Text:
                w.Write([(byte)'S']);
                WriteString(w, e.Text!);
                break;
            case TypedKind.Point:
                w.Write([(byte)'X']);
                WriteDouble(w, e.Points[0]);
                WriteDouble(w, e.Points[1]);
                break;
            default:
                w.Write([(byte)'G']);
                WriteU32(w, e.Points.Length / 2);
                foreach (double d in e.Points)
                {
                    WriteDouble(w, d);
                }

                break;
        }
    }

    private static void WriteString(IBufferWriter<byte> w, string s)
    {
        int len = Encoding.UTF8.GetByteCount(s);
        WriteU32(w, len);
        Span<byte> dst = w.GetSpan(len);
        Encoding.UTF8.GetBytes(s, dst);
        w.Advance(len);
    }

    private static void WriteU32(IBufferWriter<byte> w, int value)
    {
        Span<byte> b = w.GetSpan(4);
        BinaryPrimitives.WriteUInt32LittleEndian(b, checked((uint)value));
        w.Advance(4);
    }

    private static void WriteI64(IBufferWriter<byte> w, long value)
    {
        Span<byte> b = w.GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        w.Advance(8);
    }

    private static void WriteDouble(IBufferWriter<byte> w, double value) =>
        WriteI64(w, BitConverter.DoubleToInt64Bits(value == 0 ? 0.0 : value));

    // ------------------------------------------------------------------ element resolution

    private void Declared(string key) => Declared(key, out _, out _);

    private void Declared(string key, out ConfigAccess access, out KeyDimension dimension)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!declaration.TryGet(key, out access, out dimension))
        {
            throw new UndeclaredConfigReadException(declaration.Owner + ": undeclared configuration key " + key);
        }

        if (sizeOnly)
        {
            reads?.AddSize(key);
        }
        else
        {
            reads?.Add(key);
        }
    }

    private KeyDefinition TypedDeclared(string key, KeyDimension expected)
    {
        Declared(key, out ConfigAccess access, out KeyDimension dim);
        if (access != ConfigAccess.Typed)
        {
            throw new UndeclaredConfigReadException(declaration.Owner + ": " + key + " is declared for text access only");
        }

        if (dim != expected)
        {
            throw new ConfigAccessException(declaration.Owner + ": " + key + " has confirmed dimension " + dim.ToString() + ", read as " + expected.ToString());
        }

        return KeyRegistry.Find(key)!;
    }

    private ConfigRead<TypedElement> Element(string key, KeyDimension expected, int head, int index)
    {
        KeyDefinition def = TypedDeclared(key, expected);
        EffectiveValue? v = config.Effective.Get(key);
        if (v is null)
        {
            return ConfigRead<TypedElement>.Of(ReadStatus.Missing);
        }

        if (v.IsUnparsed)
        {
            return ConfigRead<TypedElement>.Of(ReadStatus.Unparsed);
        }

        string? text;
        bool inVector = def.IsVector;
        switch (def.Expansion)
        {
            case VectorExpansion.Scalar:
                if (head >= 0)
                {
                    throw new ConfigAccessException(declaration.Owner + ": " + key + " is a scalar; no head index");
                }

                text = v.Texts[0];
                break;
            case VectorExpansion.PerExtruder:
            case VectorExpansion.PerExtruderSlot:
            case VectorExpansion.PrinterSlot:
            case VectorExpansion.ProcessSlot:
            case VectorExpansion.MachineLimits:
                {
                    PerHeadTable? t = config.GetHeadTable(key);
                    if (t is null)
                    {
                        return ConfigRead<TypedElement>.Of(ReadStatus.Unparsed);
                    }

                    if (head < 0 || head >= t.HeadCount)
                    {
                        throw new ConfigAccessException(declaration.Owner + ": head index out of range for " + key);
                    }

                    int set = def.Expansion == VectorExpansion.MachineLimits ? index : 0;
                    if (set < 0 || set >= t.PerHead)
                    {
                        throw new ConfigAccessException(declaration.Owner + ": set index out of range for " + key);
                    }

                    HeadEntry? entry = t.Get(head, set);
                    if (entry is { Source.IsMissing: true })
                    {
                        return ConfigRead<TypedElement>.Of(ReadStatus.Missing); // slot without a value
                    }

                    text = entry?.Text;
                    break;
                }

            case VectorExpansion.PerFilament:
            case VectorExpansion.PerFilamentSlot:
                throw new ConfigAccessException(declaration.Owner + ": " + key + " is per filament; use the filament accessor");
            case VectorExpansion.PerPlate:
                // 盘向量键只经 GetPlateElement 按所选盘取元素；类型化读取不静默取第 0 个元素，"单元素列表、确认为标量时取唯一元素"对它们不适用。
                throw new ConfigAccessException(declaration.Owner + ": " + key + " is per plate; use GetPlateElement");
            default:
                // A list key without an index reads its single element (appendix A one-element lists a functional spec reads
                // as a scalar). Per-plate keys never come here.
                if (index < 0 && v.Count == 1)
                {
                    index = 0;
                }

                if (index < 0 || index >= v.Count)
                {
                    return ConfigRead<TypedElement>.Of(ReadStatus.Unparsed);
                }

                if (v.Sources[index].IsMissing)
                {
                    return ConfigRead<TypedElement>.Of(ReadStatus.Missing);
                }

                text = v.Texts[index];
                break;
        }

        if (text is null)
        {
            return ConfigRead<TypedElement>.Of(ReadStatus.Unparsed);
        }

        if (!ConfigTypes.TryParseElement(def, ConfigTypes.ReadType(def, expected), text, inVector, out TypedElement e, out _))
        {
            return ConfigRead<TypedElement>.Of(ReadStatus.Unparsed);
        }

        return e.Kind == TypedKind.Nil ? ConfigRead<TypedElement>.Of(ReadStatus.Nil) : new ConfigRead<TypedElement>(ReadStatus.Ok, e);
    }

    private ConfigRead<ConfigNumberValue> Number(string key, KeyDimension expected, int head, int set)
    {
        ConfigRead<TypedElement> e = Element(key, expected, head, set);
        if (!e.IsOk)
        {
            return ConfigRead<ConfigNumberValue>.Of(e.Status);
        }

        return e.Value.Kind switch
        {
            TypedKind.Real => new ConfigRead<ConfigNumberValue>(ReadStatus.Ok, new ConfigNumberValue(e.Value.Number, false)),
            TypedKind.Percent => new ConfigRead<ConfigNumberValue>(ReadStatus.Ok, new ConfigNumberValue(e.Value.Number, true)),
            TypedKind.Whole => new ConfigRead<ConfigNumberValue>(ReadStatus.Ok, new ConfigNumberValue(e.Value.IntegerValue, false)),
            _ => ConfigRead<ConfigNumberValue>.Of(ReadStatus.Unparsed),
        };
    }

    private static ConfigRead<long> ToNm(ConfigRead<ConfigNumberValue> v)
    {
        if (!v.IsOk)
        {
            return ConfigRead<long>.Of(v.Status);
        }

        if (v.Value.IsPercent)
        {
            return ConfigRead<long>.Of(ReadStatus.Unparsed);
        }

        ConversionResult r = LengthConversion.FromMm(v.Value.Value);
        return r.IsOk ? new ConfigRead<long>(ReadStatus.Ok, r.Value) : ConfigRead<long>.Of(ReadStatus.Unparsed);
    }

    /// <summary>nm = HalfUp(exact(base) × exact(percent) × 10^6 / 100): <see cref="LengthConversion.FromMmPercentOf"/>, the one
    /// percent path.</summary>
    internal static bool PercentOfNm(double baseMm, double percent, out long nm)
    {
        ConversionResult r = LengthConversion.FromMmPercentOf(baseMm, percent);
        nm = r.Value;
        return r.IsOk;
    }

    /// <summary>The expanded configuration for the P2 macro support scan only: templates may reference any key. The view's owner must
    /// be a stage registered with <see cref="Pipeline.KeyReadScope.AllKeys"/>, otherwise this throws.</summary>
    internal ExpandedConfig ConfigForSupportScan()
    {
        foreach (Pipeline.StageDescriptor d in Pipeline.StageRegistry.M4.Stages)
        {
            if (string.Equals(d.Name, declaration.Owner, StringComparison.Ordinal) && d.Scope == Pipeline.KeyReadScope.AllKeys)
            {
                reads?.AddAll();
                return config;
            }
        }

        throw new UndeclaredConfigReadException(declaration.Owner + ": the support scan needs a view owned by a stage that reads all keys");
    }
}

/// <summary>One key of the whole-text declaration: key, effective text, and whether the key is unrecognized.</summary>
public readonly record struct ConfigTextEntry(string Key, string Text, bool IsUnrecognized);

/// <summary>Key byte order (UTF-8) for <see cref="ConfigView.AllTexts"/>.</summary>
internal sealed class TextEntryOrder : IComparer<ConfigTextEntry>
{
    public static readonly TextEntryOrder Instance = new();

    public int Compare(ConfigTextEntry x, ConfigTextEntry y) => Utf8Order.Instance.Compare(x.Key, y.Key);
}

/// <summary>
/// Raw form of a "mm or a percentage" value: <see cref="Nm"/> when <see cref="IsPercent"/> is false, otherwise
/// <see cref="Percent"/> (the number before '%') of the confirmed <see cref="BaseKey"/>.
/// </summary>
public readonly record struct LengthOrPercentValue(bool IsPercent, long Nm, double Percent, string? BaseKey);
