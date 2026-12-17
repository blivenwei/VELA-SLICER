using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Session;

internal enum NativeKind
{
    Float,
    Floats,
    Int,
    Ints,
    Bool,
    Bools,
    Enum,
    Enums,
    String,
    Strings,
    Percent,
    Percents,
    FloatOrPercent,
    FloatsOrPercents,
    Point,
    Points,
    PointsGroups,
}

/// <summary>一个键的读写规格：种类、可空、单值写法、枚举名表、缺省文本与加载键集。</summary>
internal sealed record NativeOptionSpec(
    string Key,
    NativeKind Kind,
    bool Nullable,
    bool ScalarWhenUniform,
    HashSet<string>? EnumNames,
    string Default,
    bool InFullPrintConfig,
    IReadOnlyList<string> PresetTypes,
    LixDefaults.LoadSets Load)
{
    public bool IsVector => Kind is NativeKind.Floats or NativeKind.Ints or NativeKind.Bools or NativeKind.Enums or NativeKind.Strings
        or NativeKind.Percents or NativeKind.FloatsOrPercents or NativeKind.Points or NativeKind.PointsGroups;
}

/// <summary>
/// 原版序列化文本的读入与规范写出（Worker <c>configure</c> / <c>configuration</c> 的值形态）。
/// 写出与原版 <c>ConfigBase::opt_serialize</c> 逐字节相同：浮点按 ostream 缺省（%g，6 位有效数字，指数至少两位），
/// 字符串按 <c>escape_string_cstyle</c> / <c>escape_strings_cstyle</c>，<c>scalar_when_uniform</c> 键各元素相同时写单值。
/// 读入接受原版对良构输入接受的写法（〔Lix〕 Config.hpp 各 deserialize），原版宽松吞掉的残缺写法（尾随杂字、空元素读成 0 等）一律拒绝。
/// 元素表示：非字符串类型为各元素的规范文本（"0.2"、"nil"、"15%"、"1x2"），字符串类型为反转义后的原值。
/// </summary>
internal static class NativeOptionCodec
{
    /// <summary>可空向量的空元素。</summary>
    public const string Nil = "nil";

    private static readonly System.Buffers.SearchValues<char> QuoteTriggers = System.Buffers.SearchValues.Create(" \t;\\\"\r\n");

    private static readonly LixDefaults.LoadSets NoLoad = new(string.Empty, false, false, false, false);

    /// <summary>U1TCO 布尔开关（Core U1TCO/Switches.cpp，缺省 false）。须在 Specs 之前初始化。</summary>
    private static readonly string[] UtcoBoolSwitches =
    [
        "u1tco_adaptive_mesh", "u1tco_dock_prime", "u1tco_heater_planner", "u1tco_hidden_prime", "u1tco_lane_tower", "u1tco_prime_by_material",
        "u1tco_progress_markers", "u1tco_purge_exact", "u1tco_time_model", "u1tco_tower_change_layers_only", "u1tco_unload_flow_cap",
    ];

    private static readonly Dictionary<string, NativeOptionSpec> Specs = BuildSpecs();

    private static readonly List<string> SortedSpecKeys = BuildSortedKeys();

    public static bool IsKnown(string key) => key is not null && Specs.ContainsKey(key);

    public static bool TryGetSpec(string key, out NativeOptionSpec spec) => Specs.TryGetValue(key, out spec!);

    /// <summary>全部已知键，按键名字节序。</summary>
    public static IReadOnlyList<string> AllKeys => SortedSpecKeys;

    public static bool TryCanonicalize(string key, string text, out string canonical, out string? error)
    {
        canonical = string.Empty;
        if (!Specs.TryGetValue(key, out NativeOptionSpec? spec))
        {
            error = "Unknown option: " + key;
            return false;
        }

        if (text is null || !TryParseItems(spec, text, out string[] items))
        {
            error = key + ": invalid value";
            return false;
        }

        canonical = Serialize(spec, items);
        error = null;
        return true;
    }

    /// <summary>
    /// 原文值得另存（会话原文表）：原文与规范写法不同，且规范写法会丢信息，即数值按 %g 取 6 位有效数字（浮点、百分比、点类），或 <c>scalar_when_uniform</c> 把等值向量折成一个值。字符串、枚举、整数、布尔的规范写法不丢值，不另
    /// 存。
    /// </summary>
    public static bool KeepsExact(string key, string raw, string canonical)
    {
        if (string.Equals(raw, canonical, StringComparison.Ordinal) || !Specs.TryGetValue(key, out NativeOptionSpec? spec))
        {
            return false;
        }

        return spec.ScalarWhenUniform || spec.Kind is NativeKind.Float or NativeKind.Floats or NativeKind.Percent or NativeKind.Percents
            or NativeKind.FloatOrPercent or NativeKind.FloatsOrPercents or NativeKind.Point or NativeKind.Points or NativeKind.PointsGroups;
    }

    /// <summary>原文 <paramref name="raw"/> 仍代表规范值 <paramref name="canonical"/>（规范写法相同）；规范值后来被改过时为假，原文作废。</summary>
    public static bool ExactMatches(string key, string raw, string canonical) =>
        TryCanonicalize(key, raw, out string c, out _) && string.Equals(c, canonical, StringComparison.Ordinal);

    /// <summary>
    /// 规范值表 <paramref name="canonical"/> 叠上仍有效的原文（<paramref name="exact"/> 中 <see cref="ExactMatches"/> 成立的项）：内部计算读原值用；
    /// 对外读出（configuration、工程写出等）仍用规范值表，照原版 serialize。
    /// </summary>
    public static ImmutableSortedDictionary<string, string> WithExact(ImmutableSortedDictionary<string, string> canonical, ImmutableSortedDictionary<string, string> exact)
    {
        if (exact.IsEmpty)
        {
            return canonical;
        }

        ImmutableSortedDictionary<string, string>.Builder b = canonical.ToBuilder();
        foreach (KeyValuePair<string, string> kv in exact)
        {
            if (canonical.TryGetValue(kv.Key, out string? c) && ExactMatches(kv.Key, kv.Value, c))
            {
                b[kv.Key] = kv.Value;
            }
        }

        return b.ToImmutable();
    }

    /// <summary>向量键的元素个数（按读入后计），标量键与读不成时 null。</summary>
    public static int? VectorLength(string key, string canonical)
    {
        if (!Specs.TryGetValue(key, out NativeOptionSpec? spec) || !spec.IsVector || !TryParseItems(spec, canonical, out string[] items))
        {
            return null;
        }

        return items.Length;
    }

    /// <summary>读出各元素（标量为一个元素）。</summary>
    public static bool TryGetItems(string key, string text, out string[] items)
    {
        items = [];
        return Specs.TryGetValue(key, out NativeOptionSpec? spec) && TryParseItems(spec, text, out items);
    }

    /// <summary>同 <see cref="TryGetItems"/>，浮点 / 百分比元素保留原文、不舍入（整体校验用）。</summary>
    public static bool TryGetExactItems(string key, string text, out string[] items)
    {
        items = [];
        return Specs.TryGetValue(key, out NativeOptionSpec? spec) && TryParseItems(spec, text, out items, exact: true);
    }

    /// <summary>由元素（非字符串类型须为规范元素文本，字符串类型为原值）写出规范文本。</summary>
    public static string BuildVector(string key, IReadOnlyList<string> items)
    {
        if (!Specs.TryGetValue(key, out NativeOptionSpec? spec))
        {
            throw new ArgumentException("unknown option " + key, nameof(key));
        }

        return Serialize(spec, items);
    }

    /// <summary>向量改长：变短截断，变长重复末元素（原版 ConfigOptionVector::resize）；空向量变长时用缺省的首元素。</summary>
    public static string[] Resize(NativeOptionSpec spec, string[] items, int n)
    {
        if (n == items.Length)
        {
            return items;
        }

        var result = new string[n];
        string fill;
        if (items.Length > 0)
        {
            fill = items[^1];
        }
        else
        {
            fill = TryParseItems(spec, spec.Default, out string[] d) && d.Length > 0 ? d[0] : string.Empty;
        }

        for (int i = 0; i < n; i++)
        {
            result[i] = i < items.Length ? items[i] : fill;
        }

        return result;
    }

    // ---------------------------------------------------------------- 读入

    /// <summary>
    /// 读出各元素。<paramref name="exact"/> 为真时浮点 / 百分比元素保留原文（去首尾空白），不按 %g 取 6 位有效数字：
    /// 整体校验要看读入后的原值（原版 <c>set_deserialize</c> 存 double，校验不经序列化）。
    /// </summary>
    internal static bool TryParseItems(NativeOptionSpec spec, string text, out string[] items, bool exact = false)
    {
        items = [];
        switch (spec.Kind)
        {
            case NativeKind.Float:
                return One(TryNumber(text, false, out double f, out _) ? (exact ? TrimC(text) : FormatG(f)) : null, out items);
            case NativeKind.Percent:
                return One(TryNumber(text, true, out double p, out _) ? (exact ? TrimC(text) : FormatG(p) + "%") : null, out items);
            case NativeKind.FloatOrPercent:
                return One(TryNumber(text, true, out double fp, out bool pct) ? (exact ? TrimC(text) : FormatG(fp) + (pct ? "%" : string.Empty)) : null, out items);
            case NativeKind.Int:
                return One(TryInt(TrimC(text), out int iv) ? iv.ToString(CultureInfo.InvariantCulture) : null, out items);
            case NativeKind.Bool:
                {
                    // 原版取逗号前第一项（Orca：数组取首值）
                    List<string> parts = SplitLines(text, ',');
                    string first = parts.Count > 0 ? TrimC(parts[0]) : string.Empty;
                    return One(first is "0" or "1" ? first : null, out items);
                }

            case NativeKind.Enum:
                return One(spec.EnumNames is { } names && names.Contains(text) ? text : null, out items);
            case NativeKind.String:
                return One(ConfigTextCodec.TryUnescapeCStyle(text, out string s) ? s : null, out items);
            case NativeKind.Point:
                return One(TryPointScalar(text, out string pt) ? pt : null, out items);
            case NativeKind.Strings:
                {
                    if (!TryUnescapeStrings(text, out List<string> list))
                    {
                        return false;
                    }

                    items = list.ToArray();
                    return true;
                }

            case NativeKind.PointsGroups:
                {
                    List<string> groups = SplitLines(text, '#');
                    var outGroups = new string[groups.Count];
                    for (int g = 0; g < groups.Count; g++)
                    {
                        List<string> pts = SplitLines(groups[g], ',');
                        var sb = new StringBuilder();
                        for (int i = 0; i < pts.Count; i++)
                        {
                            sb.Append(i > 0 ? "," : string.Empty).Append(LenientPointX(pts[i]));
                        }

                        outGroups[g] = sb.ToString();
                    }

                    items = outGroups;
                    return true;
                }

            default:
                return TryParseVector(spec, text, out items, exact);
        }
    }

    private static bool TryParseVector(NativeOptionSpec spec, string text, out string[] items, bool exact)
    {
        items = [];
        List<string> parts = SplitLines(text, ',');
        if (parts.Count == 0 && spec.Kind is NativeKind.Floats or NativeKind.Percents)
        {
            // 原版浮点向量读空串得一个 0
            items = [spec.Kind == NativeKind.Floats ? "0" : "0%"];
            return true;
        }

        var result = new string[parts.Count];
        for (int i = 0; i < parts.Count; i++)
        {
            string raw = parts[i];
            if (spec.Kind == NativeKind.Points)
            {
                if (!TryPointX(raw, out result[i]))
                {
                    return false;
                }

                if (exact)
                {
                    result[i] = TrimC(raw); // 原文点（AxB），不按 %g 舍入
                }

                continue;
            }

            string t = TrimC(raw);
            if (string.Equals(t, Nil, StringComparison.Ordinal))
            {
                if (!spec.Nullable)
                {
                    return false;
                }

                result[i] = Nil;
                continue;
            }

            switch (spec.Kind)
            {
                case NativeKind.Floats:
                    if (!TryNumber(t, false, out double f, out _))
                    {
                        return false;
                    }

                    result[i] = exact ? t : FormatG(f);
                    break;
                case NativeKind.Percents:
                    if (!TryNumber(t, true, out double p, out _))
                    {
                        return false;
                    }

                    result[i] = exact ? t : FormatG(p) + "%";
                    break;
                case NativeKind.FloatsOrPercents:
                    if (!TryNumber(t, true, out double fp, out bool pct))
                    {
                        return false;
                    }

                    result[i] = exact ? t : FormatG(fp) + (pct ? "%" : string.Empty);
                    break;
                case NativeKind.Ints:
                    if (!TryInt(t, out int iv))
                    {
                        return false;
                    }

                    // 可空整数以 INT_MAX 为 nil
                    result[i] = spec.Nullable && iv == int.MaxValue ? Nil : iv.ToString(CultureInfo.InvariantCulture);
                    break;
                case NativeKind.Bools:
                    if (t is not ("0" or "1"))
                    {
                        return false;
                    }

                    result[i] = t;
                    break;
                case NativeKind.Enums:
                    if (spec.EnumNames is null || !spec.EnumNames.Contains(t))
                    {
                        return false;
                    }

                    result[i] = t;
                    break;
                default:
                    return false;
            }
        }

        items = result;
        return true;
    }

    private static bool One(string? value, out string[] items)
    {
        items = value is null ? [] : [value];
        return value is not null;
    }

    private static List<string> SplitLines(string text, char sep)
    {
        var list = new List<string>();
        if (text.Length == 0)
        {
            return list;
        }

        int start = 0;
        while (start < text.Length)
        {
            int j = text.IndexOf(sep, start);
            if (j < 0)
            {
                list.Add(text[start..]);
                break;
            }

            list.Add(text[start..j]);
            start = j + 1;
        }

        return list;
    }

    /// <summary>C 区域 isspace 的去首尾空白（boost::trim）。</summary>
    internal static string TrimC(string s) => s.Trim(' ', '\t', '\n', '\v', '\f', '\r');

    /// <summary>"AxB" 一点（各坐标可带空白），写成规范 "AxB"。</summary>
    private static bool TryPointX(string text, out string canonical)
    {
        canonical = string.Empty;
        int x = text.IndexOf('x', StringComparison.Ordinal);
        if (x < 0 || text.IndexOf('x', x + 1) >= 0)
        {
            return false;
        }

        if (!TryNumber(text[..x], false, out double a, out _) || !TryNumber(text[(x + 1)..], false, out double b, out _))
        {
            return false;
        }

        canonical = FormatG(a) + "x" + FormatG(b);
        return true;
    }

    /// <summary>
    /// 点组里的一点，照原版 <c>ConfigOptionPointsGroups::deserialize</c>：按 'x' 取前两段，各段用 <c>istringstream &gt;&gt; double</c>读数（读不出为 0），因此不会失败——
    /// "0x270;0x0" 读作 (0, 270)。写成 "XxY"。
    /// </summary>
    private static string LenientPointX(string text)
    {
        int x = text.IndexOf('x', StringComparison.Ordinal);
        string a = x < 0 ? text : text[..x];
        string b = string.Empty;
        if (x >= 0)
        {
            int y = text.IndexOf('x', x + 1);
            b = y < 0 ? text[(x + 1)..] : text[(x + 1)..y];
        }

        return FormatG(StreamDouble(a)) + "x" + FormatG(StreamDouble(b));
    }

    // istream >> double（libc++ num_get）：跳过空白后逐字符收入缓冲，遇到收不下的字符即停，再要求 strtod 吃完整串，否则读数失败、值为 0（C++11）；溢出取 ±DBL_MAX。收字规则：数字与十六进制字母、x / X（
    // 之后指数符为 p）、p / P、小数点只收一次且须在指数符之前、正负号只在开头或紧跟指数符时收。i / I / n / N 不收（原版实测 "1N" 读作 1、"INF" 读作 0）。
    private static double StreamDouble(string s)
    {
        int i = 0;
        while (i < s.Length && s[i] is ' ' or '\t' or '\n' or '\r' or '\v' or '\f')
        {
            i++;
        }

        int start = i;
        char exp = 'E';
        bool inUnits = true;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '.')
            {
                if (!inUnits)
                {
                    break;
                }

                inUnits = false;
                continue;
            }

            if (c is '+' or '-')
            {
                if (i == start || char.ToUpperInvariant(s[i - 1]) == char.ToUpperInvariant(exp))
                {
                    continue;
                }

                break;
            }

            if (c is 'x' or 'X')
            {
                exp = 'P';
                continue;
            }

            if (!char.IsAsciiHexDigit(c) && c is not ('p' or 'P'))
            {
                break;
            }

            if (char.ToUpperInvariant(c) == exp)
            {
                exp = char.ToLowerInvariant(exp);
                inUnits = false;
            }
        }

        ReadOnlySpan<char> run = s.AsSpan(start, i - start);
        double v;
        if (DecimalLiteral(run))
        {
            v = double.Parse(run, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        else if (HexLiteral(run) is double h)
        {
            v = h;
        }
        else
        {
            return 0;
        }

        return double.IsInfinity(v) ? Math.CopySign(double.MaxValue, v) : v;
    }

    // [+-]（数字[.数字] | .数字）[e[+-]数字]，整串。
    private static bool DecimalLiteral(ReadOnlySpan<char> r)
    {
        int i = 0;
        if (i < r.Length && r[i] is '+' or '-')
        {
            i++;
        }

        int digits = 0;
        while (i < r.Length && char.IsAsciiDigit(r[i]))
        {
            i++;
            digits++;
        }

        if (i < r.Length && r[i] == '.')
        {
            i++;
            while (i < r.Length && char.IsAsciiDigit(r[i]))
            {
                i++;
                digits++;
            }
        }

        if (digits == 0)
        {
            return false;
        }

        if (i < r.Length && r[i] is 'e' or 'E')
        {
            i++;
            if (i < r.Length && r[i] is '+' or '-')
            {
                i++;
            }

            int e = i;
            while (i < r.Length && char.IsAsciiDigit(r[i]))
            {
                i++;
            }

            if (i == e)
            {
                return false;
            }
        }

        return i == r.Length;
    }

    // strtod 的十六进制浮点，整串：[+-]0x（十六进制数字[.十六进制数字] | .十六进制数字）[p[+-]数字]；不合为 null。
    private static double? HexLiteral(ReadOnlySpan<char> r)
    {
        int i = 0;
        bool negative = false;
        if (i < r.Length && r[i] is '+' or '-')
        {
            negative = r[i] == '-';
            i++;
        }

        if (i + 1 >= r.Length || r[i] != '0' || r[i + 1] is not ('x' or 'X'))
        {
            return null;
        }

        i += 2;
        double mantissa = 0;
        int digits = 0, scale = 0;
        bool point = false;
        for (; i < r.Length; i++)
        {
            if (r[i] == '.' && !point)
            {
                point = true;
                continue;
            }

            if (!char.IsAsciiHexDigit(r[i]))
            {
                break;
            }

            mantissa = (mantissa * 16) + Convert.ToInt32(r[i].ToString(), 16);
            digits++;
            if (point)
            {
                scale -= 4;
            }
        }

        if (digits == 0)
        {
            return null;
        }

        if (i < r.Length && r[i] is 'p' or 'P')
        {
            i++;
            bool minus = false;
            if (i < r.Length && r[i] is '+' or '-')
            {
                minus = r[i] == '-';
                i++;
            }

            int e = i, value = 0;
            while (i < r.Length && char.IsAsciiDigit(r[i]))
            {
                value = Math.Min(100_000, (value * 10) + (r[i] - '0'));
                i++;
            }

            if (i == e)
            {
                return null;
            }

            scale += minus ? -value : value;
        }

        if (i != r.Length)
        {
            return null;
        }

        double v = Math.ScaleB(mantissa, scale);
        return negative ? -v : v;
    }

    /// <summary>单点：" x , y " 或 " x x y "，写成 "x,y"。</summary>
    private static bool TryPointScalar(string text, out string canonical)
    {
        canonical = string.Empty;
        foreach (char sep in ",x")
        {
            int i = text.IndexOf(sep, StringComparison.Ordinal);
            if (i < 0 || text.IndexOf(sep, i + 1) >= 0)
            {
                continue;
            }

            if (TryNumber(text[..i], false, out double a, out _) && TryNumber(text[(i + 1)..], false, out double b, out _))
            {
                canonical = FormatG(a) + "," + FormatG(b);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 一个十进制数（可带首尾空白，<paramref name="allowPercent"/> 时可带一个尾随 %）：可选符号、数字与小数点、可选指数。
    /// 不收 inf / nan / 十六进制，溢出为失败（libstdc++ 置 failbit）。
    /// </summary>
    internal static bool TryNumber(string text, bool allowPercent, out double value, out bool percent)
    {
        value = 0;
        string t = TrimC(text);
        percent = false;
        if (allowPercent && t.EndsWith('%'))
        {
            percent = true;
            t = TrimC(t[..^1]);
        }

        if (!IsDecimalLiteral(t))
        {
            return false;
        }

        value = double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(value);
    }

    private static bool IsDecimalLiteral(string t)
    {
        int i = 0;
        int n = t.Length;
        if (i < n && t[i] is '+' or '-')
        {
            i++;
        }

        int digits = 0;
        while (i < n && char.IsAsciiDigit(t[i]))
        {
            i++;
            digits++;
        }

        if (i < n && t[i] == '.')
        {
            i++;
            while (i < n && char.IsAsciiDigit(t[i]))
            {
                i++;
                digits++;
            }
        }

        if (digits == 0)
        {
            return false;
        }

        if (i < n && t[i] is 'e' or 'E')
        {
            i++;
            if (i < n && t[i] is '+' or '-')
            {
                i++;
            }

            int ed = 0;
            while (i < n && char.IsAsciiDigit(t[i]))
            {
                i++;
                ed++;
            }

            if (ed == 0)
            {
                return false;
            }
        }

        return i == n;
    }

    private static bool TryInt(string t, out int value)
    {
        value = 0;
        int i = t.Length > 0 && t[0] is '+' or '-' ? 1 : 0;
        if (i == t.Length)
        {
            return false;
        }

        for (int k = i; k < t.Length; k++)
        {
            if (!char.IsAsciiDigit(t[k]))
            {
                return false;
            }
        }

        return int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    // ---------------------------------------------------------------- 写出

    internal static string Serialize(NativeOptionSpec spec, IReadOnlyList<string> items)
    {
        if (!spec.IsVector)
        {
            string v = items.Count > 0 ? items[0] : string.Empty;
            return spec.Kind == NativeKind.String ? ConfigTextCodec.EscapeCStyle(v) : v;
        }

        if (spec.ScalarWhenUniform && items.Count > 0 && IsUniform(items))
        {
            // opt_serialize：各元素写法相同且无 nil 时写首元素（vserialize 对字符串不转义）
            return items[0];
        }

        return spec.Kind switch
        {
            NativeKind.Strings => EscapeStrings(items),
            NativeKind.PointsGroups => string.Join('#', items),
            _ => string.Join(',', items),
        };
    }

    private static bool IsUniform(IReadOnlyList<string> items)
    {
        foreach (string s in items)
        {
            if (string.Equals(s, Nil, StringComparison.Ordinal) || !string.Equals(s, items[0], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>原版 escape_strings_cstyle 的写法：';' 分隔；含空白、';'、'\'、'"'、CR、LF 的元素加引号并转义；唯一的空元素写 "\"\""。</summary>
    internal static string EscapeStrings(IReadOnlyList<string> items)
    {
        var sb = new StringBuilder();
        for (int j = 0; j < items.Count; j++)
        {
            if (j > 0)
            {
                sb.Append(';');
            }

            string s = items[j];
            bool quote = (items.Count == 1 && s.Length == 0) || s.AsSpan().IndexOfAny(QuoteTriggers) >= 0;
            if (!quote)
            {
                sb.Append(s);
                continue;
            }

            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    default: sb.Append(c); break;
                }
            }

            sb.Append('"');
        }

        return sb.ToString();
    }

    /// <summary>原版 unescape_strings_cstyle 的读法：元素前后的空格 / 制表跳过，引号内 \r \n 与 \x → x；引号未闭合或引号后不是 ';' 为失败。</summary>
    internal static bool TryUnescapeStrings(string str, out List<string> result)
    {
        result = [];
        int n = str.Length;
        if (n == 0)
        {
            return true;
        }

        int i = 0;
        while (true)
        {
            while (str[i] is ' ' or '\t')
            {
                if (++i == n)
                {
                    return true;
                }
            }

            var buf = new StringBuilder();
            if (str[i] == '"')
            {
                bool closed = false;
                for (i++; i < n; i++)
                {
                    char c = str[i];
                    if (c == '"')
                    {
                        closed = true;
                        break;
                    }

                    if (c == '\\')
                    {
                        if (++i == n)
                        {
                            return false;
                        }

                        c = str[i] switch
                        {
                            'r' => '\r',
                            'n' => '\n',
                            char other => other,
                        };
                    }

                    buf.Append(c);
                }

                if (!closed)
                {
                    return false;
                }

                i++;
            }
            else
            {
                int j = str.IndexOf(';', i);
                int end = j < 0 ? n : j;
                buf.Append(str, i, end - i);
                i = end;
            }

            result.Add(buf.ToString());
            if (i == n)
            {
                return true;
            }

            while (str[i] is ' ' or '\t')
            {
                if (++i == n)
                {
                    return true;
                }
            }

            if (str[i] != ';')
            {
                return false;
            }

            if (++i == n)
            {
                result.Add(string.Empty);
                return true;
            }
        }
    }

    /// <summary>
    /// C++ <c>ostream &lt;&lt; double</c> 缺省写法（printf %g，6 位有效数字）：精确值按就近偶数取整到 6 位，
    /// 量级 X 满足 −4 ≤ X &lt; 6 时定点，否则指数（"1e-05"、"1.5e+06"）；去尾零与尾随小数点；负零为 "-0"。
    /// </summary>
    internal static string FormatG(double v)
    {
        if (!double.IsFinite(v))
        {
            throw new ArgumentOutOfRangeException(nameof(v), "non-finite value");
        }

        if (v == 0)
        {
            return double.IsNegative(v) ? "-0" : "0";
        }

        bool negative = v < 0;
        double a = Math.Abs(v);
        long bits = BitConverter.DoubleToInt64Bits(a);
        int exp = (int)((bits >> 52) & 0x7FF);
        long mant = bits & 0xFFFFFFFFFFFFFL;
        if (exp == 0)
        {
            exp = 1;
        }
        else
        {
            mant |= 1L << 52;
        }

        exp -= 1075;
        BigInteger num = mant;
        BigInteger den = BigInteger.One;
        if (exp > 0)
        {
            num <<= exp;
        }
        else
        {
            den <<= -exp;
        }

        int x = (int)Math.Floor(Math.Log10(a));
        while (ComparePow10(num, den, x) < 0)
        {
            x--;
        }

        while (ComparePow10(num, den, x + 1) >= 0)
        {
            x++;
        }

        int k = 5 - x;
        BigInteger n2 = k >= 0 ? num * BigInteger.Pow(10, k) : num;
        BigInteger d2 = k >= 0 ? den : den * BigInteger.Pow(10, -k);
        BigInteger q = BigInteger.DivRem(n2, d2, out BigInteger r);
        int c = (r * 2).CompareTo(d2);
        if (c > 0 || (c == 0 && !q.IsEven))
        {
            q += 1;
        }

        if (q == 1_000_000)
        {
            q = 100_000;
            x++;
        }

        string digits = ((long)q).ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder(16);
        if (negative)
        {
            sb.Append('-');
        }

        if (x < -4 || x >= 6)
        {
            string frac = digits[1..].TrimEnd('0');
            sb.Append(digits[0]);
            if (frac.Length > 0)
            {
                sb.Append('.').Append(frac);
            }

            int ax = Math.Abs(x);
            sb.Append('e').Append(x < 0 ? '-' : '+');
            if (ax < 10)
            {
                sb.Append('0');
            }

            sb.Append(ax.ToString(CultureInfo.InvariantCulture));
        }
        else if (x >= 0)
        {
            sb.Append(digits, 0, x + 1);
            string frac = digits[(x + 1)..].TrimEnd('0');
            if (frac.Length > 0)
            {
                sb.Append('.').Append(frac);
            }
        }
        else
        {
            sb.Append("0.").Append('0', -x - 1).Append(digits.TrimEnd('0'));
        }

        return sb.ToString();
    }

    /// <summary>比较 num/den 与 10^p。</summary>
    private static int ComparePow10(BigInteger num, BigInteger den, int p) =>
        p >= 0 ? num.CompareTo(den * BigInteger.Pow(10, p)) : (num * BigInteger.Pow(10, -p)).CompareTo(den);

    // ---- 规格表 ----

    private static NativeKind? KindOf(string type) => type switch
    {
        "coFloat" => NativeKind.Float,
        "coFloats" => NativeKind.Floats,
        "coInt" => NativeKind.Int,
        "coInts" => NativeKind.Ints,
        "coBool" => NativeKind.Bool,
        "coBools" => NativeKind.Bools,
        "coEnum" => NativeKind.Enum,
        "coEnums" => NativeKind.Enums,
        "coString" => NativeKind.String,
        "coStrings" => NativeKind.Strings,
        "coPercent" => NativeKind.Percent,
        "coPercents" => NativeKind.Percents,
        "coFloatOrPercent" => NativeKind.FloatOrPercent,
        "coFloatsOrPercents" => NativeKind.FloatsOrPercents,
        "coPoint" => NativeKind.Point,
        "coPoints" => NativeKind.Points,
        "coPointsGroups" => NativeKind.PointsGroups,
        _ => null,
    };

    private static Dictionary<string, NativeOptionSpec> BuildSpecs()
    {
        var map = new Dictionary<string, NativeOptionSpec>(StringComparer.Ordinal);
        foreach (string key in LixDefaults.AllKeys())
        {
            if (!LixDefaults.TryGet(key, out LixDefaults.Entry e) || KindOf(e.Type) is not { } kind)
            {
                continue;
            }

            HashSet<string>? names = e.EnumValues is null ? null : new HashSet<string>(e.EnumValues, StringComparer.Ordinal);
            map.Add(key, new NativeOptionSpec(key, kind, e.Nullable, e.ScalarWhenUniform, names, e.Default, e.InFullPrintConfig, e.PresetTypes, e.Load));
        }

        // 数据表 unresolved 的键（缺省值不是字面量，生成器未收）：按 〔Lix〕 PrintConfig.cpp 的定义补上filament_volume_map（coInts，缺省 0）、extruder_printable_area（
        // coPointsGroups，缺省空）、thumb0 / thumb1（coStrings，不在 FullPrintConfig）；project_schema_version 见下。
        map.TryAdd("filament_volume_map", new NativeOptionSpec("filament_volume_map", NativeKind.Ints, false, false, null, "0", true, [], NoLoad));
        map.TryAdd("extruder_printable_area", new NativeOptionSpec("extruder_printable_area", NativeKind.PointsGroups, false, false, null, string.Empty, true, ["printer"], NoLoad));
        map.TryAdd("thumb0", new NativeOptionSpec("thumb0", NativeKind.Strings, false, false, null, string.Empty, false, [], NoLoad));
        map.TryAdd("thumb1", new NativeOptionSpec("thumb1", NativeKind.Strings, false, false, null, string.Empty, false, [], NoLoad));

        // project_schema_version（coInt，缺省 1，不在 FullPrintConfig）：键名是表达式，生成器未收；读工程 3MF 时进入配置（原版导入后 configuration 带此键）。
        map.TryAdd("project_schema_version", new NativeOptionSpec("project_schema_version", NativeKind.Int, false, false, null, "1", false, [], NoLoad));

        // U1TCO 开关（Core U1TCO/Switches.cpp define_options 注册，为 FullPrintConfig 成员；Lix 没有）：作为已知键接受与保存，往返不变；进缺省集合（原版文档会话初始 configuration 带这
        // 13 个键，缺省 0 / 40）。标定键 u1tco_machine_calibration 由 configure 单独拒收。
        foreach (string b in UtcoBoolSwitches)
        {
            map.TryAdd(b, new NativeOptionSpec(b, NativeKind.Bool, false, false, null, "0", true, [], NoLoad));
        }

        map.TryAdd("u1tco_prime_flow", new NativeOptionSpec("u1tco_prime_flow", NativeKind.Float, false, false, null, "0", true, [], NoLoad));
        map.TryAdd("u1tco_prime_first_speed", new NativeOptionSpec("u1tco_prime_first_speed", NativeKind.Float, false, false, null, "40", true, [], NoLoad));

        // 自动生成混色渐变的宿主开关：原版是 GUI 偏好〔Lix AppConfig.cpp〕，不在 FullPrintConfig，所以不进缺省集合；作为已知键接受（应用切片时叠入、命令行 --set）。
        map.TryAdd(Mixed.MixedFilamentManager.AutoGenerateKey,
            new NativeOptionSpec(Mixed.MixedFilamentManager.AutoGenerateKey, NativeKind.Bool, false, false, null, "0", false, [], NoLoad));

        // 顶面填充线重排的宿主开关：我方自加（官方无此键、恒开），不进缺省集合；作为已知键接受（应用调试模式下切片时叠入、命令行 --set）。
        map.TryAdd(Infill.TopInfillReorder.Key, new NativeOptionSpec(Infill.TopInfillReorder.Key, NativeKind.Bool, false, false, null, "0", false, [], NoLoad));

        // 擦拭塔避让物体的宿主开关：我方自加（官方 2.4.1 不避让、无此键），不进缺省集合；作为已知键接受（应用调试模式下切片时叠入、命令行 --set）。
        map.TryAdd(Pipeline.Stages.TowerPreCheck.ObjectAvoidKey, new NativeOptionSpec(Pipeline.Stages.TowerPreCheck.ObjectAvoidKey, NativeKind.Bool, false, false, null, "0", false, [], NoLoad));

        // 转换工程一次性挪塔的宿主开关（D-TWC-008 0.2 第 3 节）：我方自加，不进缺省集合；作为已知键接受（应用对转换工程的切片叠入、命令行 --set）。
        map.TryAdd(Pipeline.Stages.TowerPreCheck.AvoidOnceKey, new NativeOptionSpec(Pipeline.Stages.TowerPreCheck.AvoidOnceKey, NativeKind.Bool, false, false, null, "0", false, [], NoLoad));

        // 换头省时两个试验开关：我方自加，不进缺省集合；作为已知键接受与保存（随工程）。
        foreach (string k in (string[])[Config.U1tcoSwitches.SkipTowerIroningKey, Config.U1tcoSwitches.ShortToolchangeRetractKey, Config.U1tcoSwitches.BambuTreeSupportKey,
            Config.U1tcoSwitches.TowerWideFastPurgeKey, Config.U1tcoSwitches.TowerOfficial241Key,
            Config.U1tcoSwitches.TowerUnifiedWallFilamentKey, Config.U1tcoSwitches.TowerFirstLayerFillKey])
        {
            map.TryAdd(k, new NativeOptionSpec(k, NativeKind.Bool, false, false, null, "0", false, [], NoLoad));
        }

        // 校准件参数的宿主键：我方自加，不进缺省集合；作为已知键接受（应用为校准工程每次切片叠入、命令行 --set），不随工程保存。
        map.TryAdd(GCode.CalibParams.Key, new NativeOptionSpec(GCode.CalibParams.Key, NativeKind.String, false, false, null, string.Empty, false, [], NoLoad));

        return map;
    }

    private static List<string> BuildSortedKeys()
    {
        var keys = new List<string>(Specs.Count);
        foreach (string k in LixDefaults.AllKeys())
        {
            if (Specs.ContainsKey(k))
            {
                keys.Add(k);
            }
        }

        foreach (string extra in (string[])["extruder_printable_area", "filament_volume_map", "thumb0", "thumb1", .. UtcoBoolSwitches, "u1tco_prime_flow", "u1tco_prime_first_speed",
            Mixed.MixedFilamentManager.AutoGenerateKey, Infill.TopInfillReorder.Key, Pipeline.Stages.TowerPreCheck.ObjectAvoidKey, Pipeline.Stages.TowerPreCheck.AvoidOnceKey, GCode.CalibParams.Key,
            Config.U1tcoSwitches.SkipTowerIroningKey, Config.U1tcoSwitches.ShortToolchangeRetractKey, Config.U1tcoSwitches.BambuTreeSupportKey,
            Config.U1tcoSwitches.TowerWideFastPurgeKey, Config.U1tcoSwitches.TowerOfficial241Key,
            Config.U1tcoSwitches.TowerUnifiedWallFilamentKey, Config.U1tcoSwitches.TowerFirstLayerFillKey])
        {
            if (!keys.Contains(extra))
            {
                keys.Add(extra);
            }
        }

        SlicerNet.Core.Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(keys), StringComparer.Ordinal);
        return keys;
    }
}
