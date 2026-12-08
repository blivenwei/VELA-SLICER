using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace SlicerNet.Core.Session;

/// <summary>会话配置的整体校验（configure 与 object-config 共用）：照原版在换入前对生效配置做的 <c>validate(true)</c>：只看 FullPrintConfig
/// 的键（缺键按缺省）；先过专门规则，再逐键查数值上下限，最后查混色参数。原版把各条错误收进按键名排序的表、同键先到者为准，回第一条；这里同样返回字节序最小的键的那条，形如 "&lt;key&gt;: &lt;message&gt;"。上下限数据
/// assets/config/lix_limits.json 由 scripts/gen-lix-limits.py 从 Lix 的 def->min / def->max 字面量生成。</summary>
internal static class SessionConfigValidation
{
    private const string LimitsResource = "SlicerNet.Core.Config.lix_limits.json";

    private const double MaxLineWidthMultiplier = 5;

    private static readonly string[] WidthKeys =
    [
        "outer_wall_line_width", "inner_wall_line_width", "sparse_infill_line_width", "internal_solid_infill_line_width", "bridge_line_width",
        "top_surface_line_width", "support_line_width", "initial_layer_line_width", "skin_infill_line_width", "skeleton_infill_line_width",
    ];

    private static readonly string[] FirmwareRetractionFlavors = ["klipper", "smoothie", "reprap", "reprapfirmware", "marlin", "marlin2", "machinekit", "repetier"];

    private static readonly (string Key, float Min, float Max)[] Limits = LoadLimits();

    /// <summary>
    /// 整体校验 <paramref name="map"/>（键 → 规范文本或读得成的原文；数值按原文读，不舍入）。通过时 null，否则为第一条错误 "&lt;key&gt;: &lt;message&gt;"。
    /// <paramref name="underCli"/> 为 false 时同原版 <c>validate(false)</c>：不查螺旋花瓶几条（原版 GUI 改为弹框修正；盘设置开螺旋花瓶时先这样查一遍）。
    /// </summary>
    public static string? FirstProblem(IReadOnlyDictionary<string, string> map, bool underCli = true)
    {
        ArgumentNullException.ThrowIfNull(map);
        var errors = new SortedDictionary<string, string>(StringComparer.Ordinal);
        SpecialRules(map, errors, underCli);
        LineWidths(map, errors);
        Ranges(map, errors);
        MixedFilaments(map, errors);
        using SortedDictionary<string, string>.Enumerator e = errors.GetEnumerator();
        return e.MoveNext() ? e.Current.Key + ": " + e.Current.Value : null;
    }

    /// <summary>
    /// 只做逐键上下限一项（<see cref="Ranges"/>），切片读入用（照原版拒切）：原版命令行在切片前对生效配置做 <c>validate(true)</c>，有一条即以 "Param values in 3mf/config error" 退出。
    /// 不通过时返回字节序最小的键的那条 "&lt;key&gt;: &lt;text&gt; not in range [min,max]"，否则 null。
    /// </summary>
    public static string? FirstRangeProblem(IReadOnlyDictionary<string, string> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var errors = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Ranges(map, errors);
        using SortedDictionary<string, string>.Enumerator e = errors.GetEnumerator();
        return e.MoveNext() ? e.Current.Key + ": " + e.Current.Value : null;
    }

    /// <summary>热床类型检查（照 RC2 orca_set_config_json 与 bed_type_plates）：板型、打印机型号或 support_multi_bed_types 变了时，新板型须为空、"Default Plate"
    /// 或该机所列板型之一；不变时旧文件的板型不挡别的编辑。不合时返回消息。</summary>
    public static string? BedTypeProblem(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        string plate = Present(after, "curr_bed_type");
        bool changed = !string.Equals(plate, Present(before, "curr_bed_type"), StringComparison.Ordinal)
            || !string.Equals(Present(after, "printer_model"), Present(before, "printer_model"), StringComparison.Ordinal)
            || !string.Equals(Present(after, "support_multi_bed_types"), Present(before, "support_multi_bed_types"), StringComparison.Ordinal);
        if (!changed || plate.Length == 0 || plate == "Default Plate" || Array.IndexOf(PlatesOf(after), plate) >= 0)
        {
            return null;
        }

        return "curr_bed_type: " + plate + " is not a plate of this printer";
    }

    /// <summary>打印机所列板型（照 Lix curr_bed_type 的 enum_values / enum_values_u1 / enum_values_ex，RC2 bed_type_plates）：型号含 Snapmaker 与
    /// U1（不分大小写）的为 U1，开了 support_multi_bed_types 时 7 种，否则 3 种；其他打印机为通用 6 种。</summary>
    internal static string[] PlatesOf(IReadOnlyDictionary<string, string> cfg)
    {
        string model = Present(cfg, "printer_model");
        bool u1 = model.Contains("snapmaker", StringComparison.OrdinalIgnoreCase) && model.Contains("u1", StringComparison.OrdinalIgnoreCase);
        if (!u1)
        {
            return ["Cool Plate", "Engineering Plate", "High Temp Plate", "Textured PEI Plate", "Textured Cool Plate", "Supertack Plate"];
        }

        return Present(cfg, "support_multi_bed_types") == "1"
            ? ["Cool Plate", "Engineering Plate", "High Temp Plate", "Textured PEI Plate", "Textured Cool Plate", "Supertack Plate", "Graphic Effect Plate"]
            : ["Textured PEI Plate", "High Temp Plate", "Graphic Effect Plate"];
    }

    private static string Present(IReadOnlyDictionary<string, string> cfg, string key) => cfg.TryGetValue(key, out string? v) ? v : string.Empty;

    // ---- 专门规则 ----

    private static void SpecialRules(IReadOnlyDictionary<string, string> cfg, SortedDictionary<string, string> errors, bool underCli)
    {
        // 层高须为正（原版另查层高对缩放单位取模，余数恒小于 1e-6，不会触发，不另做）。
        double layer = Scalar(cfg, "layer_height");
        if (layer <= 0)
        {
            errors.TryAdd("layer_height", "invalid value " + F(layer));
        }

        double first = Scalar(cfg, "initial_layer_print_height");
        if (first <= 0)
        {
            errors.TryAdd("initial_layer_print_height", "invalid value " + F(first));
        }

        if (Array.Exists(Vector(cfg, "filament_diameter"), d => d < 1))
        {
            errors.TryAdd("filament_diameter", "invalid value " + Text(cfg, "filament_diameter"));
        }

        if (Array.Exists(Vector(cfg, "nozzle_diameter"), d => d < 0.005))
        {
            errors.TryAdd("nozzle_diameter", "invalid value " + Text(cfg, "nozzle_diameter"));
        }

        foreach (string key in (string[])["wall_loops", "top_shell_layers", "bottom_shell_layers", "top_color_penetration_layers", "bottom_color_penetration_layers"])
        {
            double v = Scalar(cfg, key);
            if (v < 0)
            {
                errors.TryAdd(key, "invalid value " + I(v));
            }
        }

        bool firmwareRetraction = Scalar(cfg, "use_firmware_retraction") != 0;
        if (firmwareRetraction && Array.IndexOf(FirmwareRetractionFlavors, Text(cfg, "gcode_flavor")) < 0)
        {
            errors.TryAdd("use_firmware_retraction", "--use-firmware-retraction is only supported by Klipper, Marlin, Smoothie, RepRapFirmware, Repetier and Machinekit firmware");
        }

        if (firmwareRetraction && Array.Exists(Vector(cfg, "wipe"), w => w != 0))
        {
            errors.TryAdd("use_firmware_retraction", "--use-firmware-retraction is not compatible with --wipe");
        }

        // 枚举名（gcode_flavor 与各填充图案）在读入时已按原版名表严格检查，这里不再查。
        double skirt = Scalar(cfg, "skirt_height");
        if (skirt < 0)
        {
            errors.TryAdd("skirt_height", "invalid value " + I(skirt));
        }

        foreach (string key in (string[])["bridge_flow", "internal_bridge_flow", "extruder_clearance_radius", "extruder_clearance_height_to_rod",
                     "extruder_clearance_height_to_lid", "nozzle_height"])
        {
            double v = Scalar(cfg, key);
            if (v <= 0)
            {
                errors.TryAdd(key, "invalid value " + F(v));
            }
        }

        if (Array.Exists(Vector(cfg, "filament_flow_ratio"), r => r <= 0))
        {
            errors.TryAdd("filament_flow_ratio", "invalid value " + Text(cfg, "filament_flow_ratio"));
        }

        // 螺旋花瓶：原版 configure 以 under_cli = true 调用，这几条照查。
        if (underCli && Scalar(cfg, "spiral_mode") != 0)
        {
            const string Spiral = "Invalid value when spiral vase mode is enabled: ";
            double walls = Scalar(cfg, "wall_loops");
            if (walls != 1)
            {
                errors.TryAdd("wall_loops", Spiral + I(walls));
            }

            double density = Scalar(cfg, "sparse_infill_density");
            if (density > 0)
            {
                errors.TryAdd("sparse_infill_density", Spiral + F(density));
            }

            double top = Scalar(cfg, "top_shell_layers");
            if (top > 0)
            {
                errors.TryAdd("top_shell_layers", Spiral + I(top));
            }

            if (Scalar(cfg, "enable_support") != 0)
            {
                errors.TryAdd("enable_support", Spiral + "1");
            }

            double enforce = Scalar(cfg, "enforce_support_layers");
            if (enforce > 0)
            {
                errors.TryAdd("enforce_support_layers", Spiral + I(enforce));
            }
        }
    }

    /// <summary>线宽上限：逐头工艺列（print_extruder_id 有两个以上不同的正值）时每列对该列的喷嘴，否则对最大 / 最小喷嘴。桥接线宽为百分比时不超过所用喷嘴、为绝对值时不超过最小喷嘴；其余不超过最大喷嘴的 5 倍。每键只报第一列。</summary>
    private static void LineWidths(IReadOnlyDictionary<string, string> cfg, SortedDictionary<string, string> errors)
    {
        double[] nozzles = Vector(cfg, "nozzle_diameter");
        double maxNozzle = 0;
        double minNozzle = double.MaxValue;
        foreach (double d in nozzles)
        {
            maxNozzle = Math.Max(maxNozzle, d);
            minNozzle = Math.Min(minNozzle, d);
        }

        double[] columnIds = Vector(cfg, "print_extruder_id");
        var distinct = new SortedSet<double>();
        foreach (double id in columnIds)
        {
            if (id > 0)
            {
                distinct.Add(id);
            }
        }

        bool perHead = distinct.Count > 1;
        foreach (string key in WidthKeys)
        {
            if (!TryText(cfg, key, out string text) || !NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec)
                || !NativeOptionCodec.TryParseItems(spec, text, out string[] items, exact: true))
            {
                continue;
            }

            bool vector = spec.Kind == NativeKind.FloatsOrPercents;
            int columns = vector ? Math.Max(1, items.Length) : 1;
            for (int column = 0; column < columns; column++)
            {
                double nozzleMax = maxNozzle;
                double nozzleMin = minNozzle;
                if (perHead && vector && column < columnIds.Length && columnIds[column] >= 1 && (int)columnIds[column] - 1 < nozzles.Length)
                {
                    nozzleMax = nozzleMin = nozzles[(int)columnIds[column] - 1];
                }

                double value = 0;
                bool percent = false;
                if (items.Length > 0 && !string.Equals(items[column], NativeOptionCodec.Nil, StringComparison.Ordinal))
                {
                    NativeOptionCodec.TryNumber(items[column], true, out value, out percent);
                }

                // 百分比按所用喷嘴折算（与原版同一运算次序：喷嘴 × 值 / 100）。
                double abs = percent ? nozzleMax * value / 100 : value;
                bool bridge = key == "bridge_line_width";
                double allowed = bridge ? (percent ? nozzleMax : nozzleMin) : MaxLineWidthMultiplier * nozzleMax;
                if (abs > allowed)
                {
                    errors.TryAdd(key, (bridge ? "Bridge line width must not exceed nozzle diameter: " : "too large line width ") + F(abs));
                    break;
                }
            }
        }
    }

    /// <summary>逐键上下限（FullPrintConfig 的数值键；可空向量的 nil 在可空键上合法；逐头线宽的 nil 列不算值）。</summary>
    private static void Ranges(IReadOnlyDictionary<string, string> cfg, SortedDictionary<string, string> errors)
    {
        foreach ((string key, float min, float max) in Limits)
        {
            if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || !spec.InFullPrintConfig
                || spec.Kind is not (NativeKind.Float or NativeKind.Percent or NativeKind.FloatOrPercent or NativeKind.Floats or NativeKind.Percents
                    or NativeKind.FloatsOrPercents or NativeKind.Int or NativeKind.Ints)
                || !TryText(cfg, key, out string text) || !NativeOptionCodec.TryParseItems(spec, text, out string[] items, exact: true))
            {
                continue;
            }

            foreach (string item in items)
            {
                bool nil = string.Equals(item, NativeOptionCodec.Nil, StringComparison.Ordinal);
                if (nil && spec.Kind is NativeKind.FloatsOrPercents or NativeKind.Ints)
                {
                    continue;
                }

                double v = nil ? double.NaN : NativeOptionCodec.TryNumber(item, true, out double n, out _) ? n : double.NaN;
                if (!InRange(v, min, max, spec.Nullable))
                {
                    errors.TryAdd(key, text + " not in range [" + F(min) + "," + F(max) + "]");
                    break;
                }
            }
        }
    }

    /// <summary>照 Lix ConfigOptionDef::is_value_valid 的口径：nil 只在可空键上合法；下限 0 不收负数；与上下限差 1e-4 以内算合法。</summary>
    private static bool InRange(double v, float min, float max, bool nullable)
    {
        if (double.IsNaN(v))
        {
            return nullable;
        }

        if (min == 0f && v < 0)
        {
            return false;
        }

        const double Ep = 1e-4;
        if (Math.Abs(v - min) < Ep || Math.Abs(v - max) < Ep)
        {
            return true;
        }

        return min <= v && v <= max;
    }

    // ---- 混色参数 ----

    /// <summary>混色参数（照 Lix validate_mixed_filament_params）：有子参数而无混色槽时报 filament_is_mixed；有混色槽时各数组须覆盖每槽，每个混色槽的成分须为 ≥ 2
    /// 个不重复的物理槽号，比例个数与成分相同且为正，渐变须恰 2 个成分、范围为 (0,1) 内两个数，曲线至少 2 个有效控制点。同键多条以 "; " 相接。</summary>
    private static void MixedFilaments(IReadOnlyDictionary<string, string> cfg, SortedDictionary<string, string> errors)
    {
        double[] isMixed = Vector(cfg, "filament_is_mixed");
        string[] comps = Strings(cfg, "filament_mixed_components");
        string[] ratios = Strings(cfg, "filament_mixed_sublayer_ratios");
        double[] gradient = Vector(cfg, "filament_mixed_gradient");
        string[] ranges = Strings(cfg, "filament_mixed_gradient_range");
        string[] curves = Strings(cfg, "filament_mixed_gradient_curve");
        var mixed = new SortedDictionary<string, string>(StringComparer.Ordinal);
        bool anyMixed = Array.Exists(isMixed, m => m != 0);
        bool subParams = Array.Exists(comps, s => s.Length > 0) || Array.Exists(ratios, s => s.Length > 0) || Array.Exists(gradient, g => g != 0);
        if (!anyMixed)
        {
            if (subParams)
            {
                errors.TryAdd("filament_is_mixed", "must be set when mixed filament parameters are specified");
            }

            return;
        }

        int slots = isMixed.Length;
        SizeCheck(mixed, "filament_mixed_components", comps.Length, slots);
        SizeCheck(mixed, "filament_mixed_sublayer_ratios", ratios.Length, slots);
        bool gradientGiven = Array.Exists(gradient, g => g != 0);
        if (gradientGiven)
        {
            SizeCheck(mixed, "filament_mixed_gradient", gradient.Length, slots);
            SizeCheck(mixed, "filament_mixed_gradient_range", ranges.Length, slots);
        }

        bool curveGiven = Array.Exists(curves, s => s.Length > 0);
        if (curveGiven)
        {
            SizeCheck(mixed, "filament_mixed_gradient_curve", curves.Length, slots);
        }

        int physical = 0;
        foreach (double m in isMixed)
        {
            physical += m == 0 ? 1 : 0;
        }

        for (int i = 0; i < slots; i++)
        {
            if (isMixed[i] == 0)
            {
                continue;
            }

            string slot = "slot " + (i + 1).ToString(CultureInfo.InvariantCulture);
            if (!TryComponents(i < comps.Length ? comps[i] : string.Empty, out List<long> components, out string compError))
            {
                Append(mixed, "filament_mixed_components", slot + ": " + compError);
                continue;
            }

            foreach (long c in components)
            {
                string? problem = c > physical
                    ? "component " + c.ToString(CultureInfo.InvariantCulture) + " out of range (max physical filament index is " + physical.ToString(CultureInfo.InvariantCulture) + ")"
                    : c == i + 1 ? "cannot reference itself as a component"
                    : c - 1 < slots && isMixed[c - 1] != 0 ? "component " + c.ToString(CultureInfo.InvariantCulture) + " references a mixed filament slot"
                    : null;
                if (problem is not null)
                {
                    Append(mixed, "filament_mixed_components", slot + ": " + problem);
                    break;
                }
            }

            if (RatiosProblem(i < ratios.Length ? ratios[i] : string.Empty, components.Count) is { } ratioError)
            {
                Append(mixed, "filament_mixed_sublayer_ratios", slot + ": " + ratioError);
            }

            if (i < gradient.Length && gradient[i] != 0)
            {
                if (components.Count != 2)
                {
                    Append(mixed, "filament_mixed_gradient", slot + ": gradient requires exactly 2 components");
                }

                if (gradientGiven && RangeProblem(i < ranges.Length ? ranges[i] : string.Empty) is { } rangeError)
                {
                    Append(mixed, "filament_mixed_gradient_range", slot + ": " + rangeError);
                }

                if (curveGiven && i < curves.Length && curves[i].Length > 0 && CurvePoints(curves[i]) < 2)
                {
                    Append(mixed, "filament_mixed_gradient_curve", slot + ": invalid curve (need at least 2 valid control points)");
                }
            }
        }

        foreach (KeyValuePair<string, string> kv in mixed)
        {
            errors.TryAdd(kv.Key, kv.Value);
        }
    }

    private static void SizeCheck(SortedDictionary<string, string> errors, string key, int actual, int expected)
    {
        if (actual != expected)
        {
            Append(errors, key, "array size " + actual.ToString(CultureInfo.InvariantCulture) + " does not match filament slot count " + expected.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void Append(SortedDictionary<string, string> errors, string key, string message) =>
        errors[key] = errors.TryGetValue(key, out string? old) ? old + "; " + message : message;

    /// <summary>成分表：逗号分隔的槽号（≥ 1），至少 2 个且不重复。</summary>
    private static bool TryComponents(string text, out List<long> components, out string error)
    {
        components = [];
        error = string.Empty;
        if (text.Length == 0)
        {
            error = "empty component list";
            return false;
        }

        foreach (string token in Tokens(text, ','))
        {
            if (token.Length == 0)
            {
                error = "empty component index";
                return false;
            }

            if (!LeadingInteger(token, out long v))
            {
                error = "invalid component index \"" + token + "\"";
                return false;
            }

            if (v < 1)
            {
                error = "component index must be >= 1 (got " + token + ")";
                return false;
            }

            components.Add(v);
        }

        if (components.Count < 2)
        {
            error = "at least 2 components required (got " + components.Count.ToString(CultureInfo.InvariantCulture) + ")";
            return false;
        }

        var seen = new SortedSet<long>();
        foreach (long c in components)
        {
            if (!seen.Add(c))
            {
                error = "duplicate component index " + c.ToString(CultureInfo.InvariantCulture);
                return false;
            }
        }

        return true;
    }

    private static string? RatiosProblem(string text, int components)
    {
        if (text.Length == 0)
        {
            return null;
        }

        int count = 0;
        foreach (string token in Tokens(text, ','))
        {
            if (token.Length == 0)
            {
                return "empty ratio value";
            }

            if (!LeadingDouble(token, out double v))
            {
                return "invalid ratio \"" + token + "\"";
            }

            if (!(v > 0))
            {
                return "ratio must be positive (got " + token + ")";
            }

            count++;
        }

        return count == components
            ? null
            : "expected " + components.ToString(CultureInfo.InvariantCulture) + " ratio(s), got " + count.ToString(CultureInfo.InvariantCulture);
    }

    private static string? RangeProblem(string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        int comma = text.IndexOf(',', StringComparison.Ordinal);
        if (comma < 0 || !LeadingDouble(text[..comma], out double a) || !LeadingDouble(text[(comma + 1)..], out double b))
        {
            return "expected two comma-separated floats, e.g. \"0.10,0.90\"";
        }

        float v0 = (float)a;
        float v1 = (float)b;
        return v0 > 0f && v0 < 1f && v1 > 0f && v1 < 1f ? null : "start and end ratios must be in (0, 1)";
    }

    /// <summary>曲线的有效控制点数：以 '|' 分段，空段跳过，每段 2 或 4 个逗号字段且前两个读得成数。</summary>
    private static int CurvePoints(string text)
    {
        int n = 0;
        foreach (string segment in text.Split('|'))
        {
            if (segment.Length == 0)
            {
                continue;
            }

            string[] fields = segment.Split(',');
            if ((fields.Length == 2 || fields.Length == 4) && LeadingDouble(fields[0], out _) && LeadingDouble(fields[1], out _))
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>按分隔符拆分（getline 口径：末尾的分隔符不产生空段）。</summary>
    private static List<string> Tokens(string text, char sep)
    {
        var tokens = new List<string>(text.Split(sep));
        if (tokens.Count > 0 && tokens[^1].Length == 0)
        {
            tokens.RemoveAt(tokens.Count - 1);
        }

        return tokens;
    }

    /// <summary>前导空白后的十进制整数前缀（stol 口径：读得出数字即可，后随杂字不管）。</summary>
    private static bool LeadingInteger(string token, out long v)
    {
        v = 0;
        int i = 0;
        while (i < token.Length && char.IsWhiteSpace(token[i]))
        {
            i++;
        }

        int start = i;
        if (i < token.Length && (token[i] == '+' || token[i] == '-'))
        {
            i++;
        }

        int digits = i;
        while (i < token.Length && token[i] >= '0' && token[i] <= '9')
        {
            i++;
        }

        return i > digits && long.TryParse(token.AsSpan(start, i - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);
    }

    /// <summary>前导空白后的十进制浮点前缀（stod 口径）。</summary>
    private static bool LeadingDouble(string token, out double v)
    {
        v = 0;
        string t = token.TrimStart();
        for (int len = t.Length; len > 0; len--)
        {
            if (double.TryParse(t.AsSpan(0, len), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !double.IsInfinity(v))
            {
                return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------- 取值

    /// <summary>键的规范文本：配置里有就取，否则取 FullPrintConfig 缺省（原版 FullPrintConfig 由缺省起步再叠配置）。</summary>
    private static bool TryText(IReadOnlyDictionary<string, string> cfg, string key, out string text)
    {
        if (cfg.TryGetValue(key, out string? v))
        {
            text = v;
            return true;
        }

        if (NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) && spec.InFullPrintConfig)
        {
            text = spec.Default;
            return true;
        }

        text = string.Empty;
        return false;
    }

    private static string Text(IReadOnlyDictionary<string, string> cfg, string key) => TryText(cfg, key, out string t) ? t : string.Empty;

    /// <summary>数值 / 布尔标量（百分比取数值本身）；读不出为 0。</summary>
    private static double Scalar(IReadOnlyDictionary<string, string> cfg, string key)
    {
        string[] items = Items(cfg, key);
        return items.Length > 0 && NativeOptionCodec.TryNumber(items[0], true, out double v, out _) ? v : 0;
    }

    /// <summary>数值 / 布尔向量各元素（nil 为 NaN）。</summary>
    private static double[] Vector(IReadOnlyDictionary<string, string> cfg, string key)
    {
        string[] items = Items(cfg, key);
        var values = new double[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            values[i] = NativeOptionCodec.TryNumber(items[i], true, out double v, out _) ? v : double.NaN;
        }

        return values;
    }

    private static string[] Strings(IReadOnlyDictionary<string, string> cfg, string key) => Items(cfg, key);

    private static string[] Items(IReadOnlyDictionary<string, string> cfg, string key) =>
        TryText(cfg, key, out string text) && NativeOptionCodec.TryGetExactItems(key, text, out string[] items) ? items : [];

    /// <summary>std::to_string(double) 的写法（%f）。</summary>
    private static string F(double v)
    {
        if (!double.IsFinite(v))
        {
            return double.IsNaN(v) ? "nan" : v > 0 ? "inf" : "-inf";
        }

        Span<byte> buf = stackalloc byte[SlicerNet.Core.Numerics.NumberFormatter.MaxExactLength];
        int n = SlicerNet.Core.Numerics.NumberFormatter.FormatDoubleExact(v, 6, buf, new SlicerNet.Core.Numerics.NumberFormatOptions(trimTrailingZeros: false));
        return System.Text.Encoding.ASCII.GetString(buf[..n]);
    }

    /// <summary>std::to_string(int) 的写法。</summary>
    private static string I(double v) => ((long)v).ToString(CultureInfo.InvariantCulture);

    private static (string Key, float Min, float Max)[] LoadLimits()
    {
        using Stream s = typeof(SessionConfigValidation).Assembly.GetManifestResourceStream(LimitsResource)
            ?? throw new InvalidDataException("embedded resource missing: " + LimitsResource);
        using JsonDocument doc = JsonDocument.Parse(s);
        var list = new List<(string, float, float)>();
        foreach (JsonProperty p in doc.RootElement.GetProperty("keys").EnumerateObject())
        {
            float min = p.Value.TryGetProperty("min", out JsonElement mn) ? (float)mn.GetDouble() : -float.MaxValue;
            float max = p.Value.TryGetProperty("max", out JsonElement mx) ? (float)mx.GetDouble() : float.MaxValue;
            list.Add((p.Name, min, max));
        }

        // 数据文件的键已按字节序排好（生成器写出），逐条照读。
        return [.. list];
    }
}
