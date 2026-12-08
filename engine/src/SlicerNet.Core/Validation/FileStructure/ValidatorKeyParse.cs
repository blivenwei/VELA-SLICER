using System;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Validation.FileStructure;

/// <summary>
/// 配置块中原版校验器读入的 16 个键：任一出现的值按原版的读法读不出时，文件按损坏处理、不予校验（输入错误）。
/// 〔RC1 <c>U1TCO/GCodeValidator.cpp</c> <c>load_validator_keys_from_gcode</c>：逐行 <c>set_deserialize</c>，异常即 TCO_E_ARG；
/// 读法见 <c>Config.hpp</c>（coFloat；coFloats、coInts：逐元素读，不报错，只有非可空项写 <c>nil</c> 时抛出；coPoints：任何文本都读得出）、
/// <c>Config.cpp</c>（coStrings 的 <c>unescape_strings_cstyle</c>）〕。
/// </summary>
internal static class ValidatorKeyParse
{
    private enum Kind
    {
        Float,
        Vector,
        Points,
        Strings,
    }

    // 键与选项类型照原版 PrintConfig.cpp（全部非可空）。
    private static readonly (string Key, Kind Kind)[] Keys =
    [
        ("printable_area", Kind.Points),
        ("printable_height", Kind.Float),
        ("filament_diameter", Kind.Vector),
        ("filament_max_volumetric_speed", Kind.Vector),
        ("nozzle_temperature_range_high", Kind.Vector),
        ("retract_length_toolchange", Kind.Vector),
        ("filament_map", Kind.Vector),
        ("prime_volume", Kind.Float),
        ("extruder_clearance_radius", Kind.Float),
        ("extruder_clearance_height_to_rod", Kind.Float),
        ("extruder_clearance_dist_to_rod", Kind.Float),
        ("extruder_clearance_height_to_lid", Kind.Float),
        ("nozzle_height", Kind.Float),
        ("z_hop", Kind.Vector),
        ("travel_slope", Kind.Vector),
        ("filament_type", Kind.Strings),
    ];

    /// <summary>
    /// 配置块一行（已去掉行首的 <c>"; "</c>）：键为第一个 <c> = </c> 之前的原文（不去空白，同原版），是 16 键之一且值读不出时返回该键，否则 null。
    /// </summary>
    public static string? Unreadable(ReadOnlySpan<byte> line)
    {
        int eq = line.IndexOf(" = "u8);
        if (eq < 0)
        {
            return null;
        }

        string key = Encoding.UTF8.GetString(line[..eq]);
        foreach ((string k, Kind kind) in Keys)
        {
            if (string.Equals(k, key, StringComparison.Ordinal))
            {
                string value = Encoding.UTF8.GetString(line[(eq + 3)..]);
                bool ok = kind switch
                {
                    Kind.Float => FloatOk(value),
                    Kind.Vector => VectorOk(value),
                    Kind.Points => true,
                    _ => StringsOk(value),
                };
                return ok ? null : key;
            }
        }

        return null;
    }

    // coFloat：流读一个 double（跳过前导空白）。整段须为一个十进制数（前后空白除外）：原版尾随的非数字字符在不同标准库上结论不一，此处一律判读不出（只会更严）。
    private static bool FloatOk(string value)
    {
        string t = value.Trim(' ', '\t', '\n', '\v', '\f', '\r');
        if (t.Length == 0)
        {
            return false;
        }

        foreach (char c in t)
        {
            if (!(char.IsAsciiDigit(c) || c is '.' or '+' or '-' or 'e' or 'E'))
            {
                return false;
            }
        }

        return double.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out double v)
            && double.IsFinite(v);
    }

    // coFloats / coInts：逐元素读，元素读不出时为 0，不报错；非可空选项的元素写 nil（去首尾空白后）时抛出。
    private static bool VectorOk(string value)
    {
        foreach (string item in value.Split(','))
        {
            if (string.Equals(item.Trim(' ', '\t', '\n', '\v', '\f', '\r'), "nil", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // coStrings：unescape_strings_cstyle——以 ; 分隔，元素可加双引号（其中 \ 转义下一字符）；引号未闭合、转义在末尾、
    // 闭引号后（跳过空格、制表符）不是 ; 或行尾时读不出。
    private static bool StringsOk(string s)
    {
        int i = 0;
        if (s.Length == 0)
        {
            return true;
        }

        while (true)
        {
            while (s[i] is ' ' or '\t')
            {
                if (++i == s.Length)
                {
                    return true;
                }
            }

            if (s[i] == '"')
            {
                for (++i; i < s.Length && s[i] != '"'; ++i)
                {
                    if (s[i] == '\\' && ++i == s.Length)
                    {
                        return false;
                    }
                }

                if (i == s.Length)
                {
                    return false;
                }

                ++i;
            }
            else
            {
                while (i < s.Length && s[i] != ';')
                {
                    ++i;
                }
            }

            if (i == s.Length)
            {
                return true;
            }

            while (s[i] is ' ' or '\t')
            {
                if (++i == s.Length)
                {
                    return true;
                }
            }

            if (s[i] != ';')
            {
                return false;
            }

            if (++i == s.Length)
            {
                return true;
            }
        }
    }
}
