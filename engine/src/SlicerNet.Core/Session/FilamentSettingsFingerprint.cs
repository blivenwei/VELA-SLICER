using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Session;

/// <summary>材料设置指纹不成立的原因（码 <see cref="Code"/>、参数 <see cref="Args"/>；原版 <c>std::invalid_argument</c>，TCO_E_ARG → InvalidArgument）。
/// </summary>
public sealed class FilamentSettingsException : Exception
{
    public FilamentSettingsException(string code, params (string Name, string? Value)[] args)
        : base(code)
    {
        Code = code;
        Args = args;
    }

    public string Code { get; }

    public IReadOnlyList<(string Name, string? Value)> Args { get; }
}

/// <summary>
/// 材料设置指纹（S-TCO-001）：耗材 <c>filament</c>（0 起）在作业输入配置中的有效设置的规范字节 <c>tco.filament_settings/1</c> 与其 SHA-256（小写十六进制，标定表
/// <c>effective_profile_sha256</c>）。
/// 照 Core <c>U1TCO/Materials.cpp</c> 翻译：键集为 <c>Preset::filament_options()</c> 去掉元数据键、配置中有的键；JSON 按 nlohmann <c>dump(-1, ' ',
/// true)</c>（紧凑、只出 ASCII、对象键按字节序、
/// 浮点 Grisu2 最短往返写法，见 <see cref="NlohmannNumber"/>）。配置读会话的原值（<see cref="SessionConfig.TryGetExact"/>），点类元素照原版 serialize 的 6 位写法。
/// </summary>
public static class FilamentSettingsFingerprint
{
    /// <summary>规范形式的版本〔Core Materials.hpp FILAMENT_SETTINGS_CANON〕。</summary>
    public const string Canon = "tco.filament_settings/1";

    public const string IndexCode = "E-TCO-FILAMENT-INDEX";
    public const string LayoutCode = "E-TCO-FILAMENT-LAYOUT";
    public const string NumberCode = "E-TCO-FILAMENT-NUMBER";
    public const string ReadCode = "E-TCO-FILAMENT-READ";

    /// <summary>说明预设而不设定它的键〔Core Materials.cpp is_metadata〕。</summary>
    private static readonly HashSet<string> MetadataKeys = new(StringComparer.Ordinal)
    {
        "filament_settings_id", "inherits", "compatible_printers", "compatible_printers_condition", "compatible_prints", "compatible_prints_condition",
        "filament_notes", "filament_ids", "filament_vendor", "filament_colour", "default_filament_colour", "filament_cost",
    };

    /// <summary>参与指纹的键（<c>Preset::filament_options()</c> 去掉元数据键），按键名字节序（nlohmann 对象为 std::map）。</summary>
    private static readonly string[] Keys = BuildKeys();

    /// <summary>配置中的耗材数：<c>filament_diameter</c> 的元素个数，没有时 0〔Core Materials.cpp〕。</summary>
    public static int FilamentCount(SessionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.TryGetExact("filament_diameter", out string text) || !NativeOptionCodec.TryGetSpec("filament_diameter", out NativeOptionSpec spec)
            || spec.Kind != NativeKind.Floats || !NativeOptionCodec.TryParseItems(spec, text, out string[] items, exact: true))
        {
            return 0;
        }

        return items.Length;
    }

    /// <summary>规范字节（ASCII JSON）；不成立时抛 <see cref="FilamentSettingsException"/>〔Core Materials.cpp〕。</summary>
    public static string Canonical(SessionConfig config, int filament)
    {
        ArgumentNullException.ThrowIfNull(config);
        int filaments = FilamentCount(config);
        if (filament < 0 || filament >= filaments)
        {
            throw new FilamentSettingsException(IndexCode, ("index", filament.ToString(CultureInfo.InvariantCulture)));
        }

        int[] selfIndex = [];
        if (config.TryGetExact("filament_self_index", out string si) && NativeOptionCodec.TryGetSpec("filament_self_index", out NativeOptionSpec siSpec)
            && siSpec.Kind == NativeKind.Ints && NativeOptionCodec.TryParseItems(siSpec, si, out string[] siItems))
        {
            selfIndex = new int[siItems.Length];
            for (int i = 0; i < siItems.Length; i++)
            {
                // 非可空整数向量：元素恒为整数文本。
                selfIndex[i] = int.Parse(siItems[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            }
        }

        var sb = new StringBuilder(4096);
        sb.Append("{\"canon\":");
        AppendString(sb, Canon, "canon");
        sb.Append(",\"settings\":{");
        bool first = true;
        foreach (string key in Keys)
        {
            if (!config.TryGetExact(key, out string text) || !NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec))
            {
                continue;
            }

            // 浮点 / 百分比读原文（原版存读入的 double，不经 6 位写法）；点类按原版 serialize 的写法。
            bool exact = spec.Kind is not (NativeKind.Point or NativeKind.Points or NativeKind.PointsGroups);
            if (!NativeOptionCodec.TryParseItems(spec, text, out string[] items, exact))
            {
                throw new FilamentSettingsException(ReadCode, ("key", key));
            }

            string layout = "shared";
            var values = new List<string>();
            if (spec.IsVector)
            {
                int n = items.Length;
                if (string.Equals(spec.Load.Variant, "filament", StringComparison.Ordinal) && n == selfIndex.Length && n != 0)
                {
                    // 每个耗材变体一列：本耗材的各列，按配置次序。
                    layout = "variant";
                    for (int c = 0; c < n; c++)
                    {
                        if (selfIndex[c] == filament + 1)
                        {
                            values.Add(Element(spec, items[c], key));
                        }
                    }
                }
                else if (n == filaments)
                {
                    layout = "filament";
                    values.Add(Element(spec, items[filament], key));
                }
                else if (n == 1)
                {
                    values.Add(Element(spec, items[0], key)); // 各耗材共用一个值
                }
                else
                {
                    // 既不按耗材也不按变体：拒读，不混入别的耗材的值。
                    throw new FilamentSettingsException(LayoutCode, ("key", key), ("values", n.ToString(CultureInfo.InvariantCulture)),
                        ("filaments", filaments.ToString(CultureInfo.InvariantCulture)));
                }
            }
            else
            {
                values.Add(Element(spec, items.Length > 0 ? items[0] : string.Empty, key));
            }

            if (!first)
            {
                sb.Append(',');
            }

            first = false;
            AppendString(sb, key, key);
            sb.Append(":{\"layout\":");
            AppendString(sb, layout, key);
            sb.Append(",\"values\":[");
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(values[i]);
            }

            sb.Append("]}");
        }

        sb.Append("}}");
        return sb.ToString();
    }

    /// <summary>规范字节的 SHA-256，小写十六进制〔Core Materials.cpp〕。</summary>
    public static string Sha256(string canonical)
    {
        ArgumentNullException.ThrowIfNull(canonical);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(canonical)));
    }

    /// <summary>一个元素的 JSON〔Core Materials.cpp element〕：布尔、整数，浮点（-0 为 0，非有限拒收），百分比与浮点或百分比为 <c>{"percent":bool,"value":number}</c>，字符串，
    /// 可空向量的空元素 null，枚举与点为原版的元素文本。</summary>
    private static string Element(NativeOptionSpec spec, string item, string key)
    {
        if (spec.IsVector && spec.Nullable && spec.Kind != NativeKind.Strings && string.Equals(item, NativeOptionCodec.Nil, StringComparison.Ordinal))
        {
            return "null";
        }

        switch (spec.Kind)
        {
            case NativeKind.Bool:
            case NativeKind.Bools:
                return item == "1" ? "true" : "false";
            case NativeKind.Int:
            case NativeKind.Ints:
                return int.Parse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            case NativeKind.Float:
            case NativeKind.Floats:
                return Number(Parse(item, false, key, out _));
            case NativeKind.Percent:
            case NativeKind.Percents:
                return Percent(Parse(item, true, key, out _), true);
            case NativeKind.FloatOrPercent:
            case NativeKind.FloatsOrPercents:
                {
                    double v = Parse(item, true, key, out bool pct);
                    return Percent(v, pct);
                }

            case NativeKind.String:
            case NativeKind.Strings:
                {
                    var sb = new StringBuilder(item.Length + 2);
                    AppendString(sb, item, key);
                    return sb.ToString();
                }

            default:
                {
                    // 枚举（名）、点（"x,y" / "AxB"）、点组：原版 serialize 的单元素文本。
                    var sb = new StringBuilder(item.Length + 2);
                    AppendString(sb, item, key);
                    return sb.ToString();
                }
        }
    }

    private static double Parse(string item, bool allowPercent, string key, out bool percent)
    {
        if (!NativeOptionCodec.TryNumber(item, allowPercent, out double v, out percent))
        {
            throw new FilamentSettingsException(ReadCode, ("key", key));
        }

        return v;
    }

    private static string Number(double v)
    {
        if (!double.IsFinite(v))
        {
            throw new FilamentSettingsException(NumberCode);
        }

        return NlohmannNumber.Dump(v == 0.0 ? 0.0 : v); // -0 与 0 为同一个值
    }

    private static string Percent(double v, bool isPercent) =>
        "{\"percent\":" + (isPercent ? "true" : "false") + ",\"value\":" + Number(v) + "}";

    /// <summary>nlohmann <c>dump_escaped(s, ensure_ascii = true)</c>：<c>"</c>、<c>\</c>、\b \t \n \f \r 短转义，其余 0x1F 以下与 0x7F 及以上按
    /// <c>\u%04x</c>（小写；BMP 外为 UTF-16 代理对）。孤立代理原版抛异常，这里按读不成拒收。</summary>
    private static void AppendString(StringBuilder sb, string s, string key)
    {
        sb.Append('"');
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '\b': sb.Append("\\b"); continue;
                case '\t': sb.Append("\\t"); continue;
                case '\n': sb.Append("\\n"); continue;
                case '\f': sb.Append("\\f"); continue;
                case '\r': sb.Append("\\r"); continue;
                case '"': sb.Append("\\\""); continue;
                case '\\': sb.Append("\\\\"); continue;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                {
                    throw new FilamentSettingsException(ReadCode, ("key", key));
                }

                Hex4(sb, c);
                Hex4(sb, s[++i]);
                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                throw new FilamentSettingsException(ReadCode, ("key", key));
            }

            if (c <= 0x1F || c >= 0x7F)
            {
                Hex4(sb, c);
            }
            else
            {
                sb.Append(c);
            }
        }

        sb.Append('"');
    }

    private static void Hex4(StringBuilder sb, char c) => sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));

    private static string[] BuildKeys()
    {
        var keys = new List<string>();
        foreach (string key in LixDefaults.KeysOfPresetType("filament"))
        {
            if (!MetadataKeys.Contains(key))
            {
                keys.Add(key);
            }
        }

        return [.. keys]; // KeysOfPresetType 已按键名字节序
    }
}

/// <summary>nlohmann::json 的浮点写法〔to_chars.hpp（Grisu2，Loitsch 2010，MIT）〕：逐行翻译。0 写 "0.0"，整数值写 "200.0"，指数写法 "1e-05" / "1.5e+20"。只收有限值。
/// </summary>
internal static class NlohmannNumber
{
    private const int Alpha = -60;
    private const int Gamma = -32;

    private readonly record struct DiyFp(ulong F, int E)
    {
        public static DiyFp Sub(DiyFp x, DiyFp y) => new(x.F - y.F, x.E);

        public static DiyFp Mul(DiyFp x, DiyFp y)
        {
            ulong uLo = x.F & 0xFFFFFFFFu;
            ulong uHi = x.F >> 32;
            ulong vLo = y.F & 0xFFFFFFFFu;
            ulong vHi = y.F >> 32;
            ulong p0 = uLo * vLo;
            ulong p1 = uLo * vHi;
            ulong p2 = uHi * vLo;
            ulong p3 = uHi * vHi;
            ulong p0Hi = p0 >> 32;
            ulong p1Lo = p1 & 0xFFFFFFFFu;
            ulong p1Hi = p1 >> 32;
            ulong p2Lo = p2 & 0xFFFFFFFFu;
            ulong p2Hi = p2 >> 32;
            ulong q = p0Hi + p1Lo + p2Lo;
            q += 1UL << 31; // round, ties up
            ulong h = p3 + p2Hi + p1Hi + (q >> 32);
            return new(h, x.E + y.E + 64);
        }

        public static DiyFp Normalize(DiyFp x)
        {
            ulong f = x.F;
            int e = x.E;
            while ((f >> 63) == 0)
            {
                f <<= 1;
                e--;
            }

            return new(f, e);
        }

        public static DiyFp NormalizeTo(DiyFp x, int targetExponent)
        {
            int delta = x.E - targetExponent;
            return new(x.F << delta, targetExponent);
        }
    }

    private static readonly (ulong F, int E, int K)[] CachedPowers =
    [
        (0xAB70FE17C79AC6CA, -1060, -300), (0xFF77B1FCBEBCDC4F, -1034, -292), (0xBE5691EF416BD60C, -1007, -284), (0x8DD01FAD907FFC3C, -980, -276),
        (0xD3515C2831559A83, -954, -268), (0x9D71AC8FADA6C9B5, -927, -260), (0xEA9C227723EE8BCB, -901, -252), (0xAECC49914078536D, -874, -244),
        (0x823C12795DB6CE57, -847, -236), (0xC21094364DFB5637, -821, -228), (0x9096EA6F3848984F, -794, -220), (0xD77485CB25823AC7, -768, -212),
        (0xA086CFCD97BF97F4, -741, -204), (0xEF340A98172AACE5, -715, -196), (0xB23867FB2A35B28E, -688, -188), (0x84C8D4DFD2C63F3B, -661, -180),
        (0xC5DD44271AD3CDBA, -635, -172), (0x936B9FCEBB25C996, -608, -164), (0xDBAC6C247D62A584, -582, -156), (0xA3AB66580D5FDAF6, -555, -148),
        (0xF3E2F893DEC3F126, -529, -140), (0xB5B5ADA8AAFF80B8, -502, -132), (0x87625F056C7C4A8B, -475, -124), (0xC9BCFF6034C13053, -449, -116),
        (0x964E858C91BA2655, -422, -108), (0xDFF9772470297EBD, -396, -100), (0xA6DFBD9FB8E5B88F, -369, -92), (0xF8A95FCF88747D94, -343, -84),
        (0xB94470938FA89BCF, -316, -76), (0x8A08F0F8BF0F156B, -289, -68), (0xCDB02555653131B6, -263, -60), (0x993FE2C6D07B7FAC, -236, -52),
        (0xE45C10C42A2B3B06, -210, -44), (0xAA242499697392D3, -183, -36), (0xFD87B5F28300CA0E, -157, -28), (0xBCE5086492111AEB, -130, -20),
        (0x8CBCCC096F5088CC, -103, -12), (0xD1B71758E219652C, -77, -4), (0x9C40000000000000, -50, 4), (0xE8D4A51000000000, -24, 12),
        (0xAD78EBC5AC620000, 3, 20), (0x813F3978F8940984, 30, 28), (0xC097CE7BC90715B3, 56, 36), (0x8F7E32CE7BEA5C70, 83, 44),
        (0xD5D238A4ABE98068, 109, 52), (0x9F4F2726179A2245, 136, 60), (0xED63A231D4C4FB27, 162, 68), (0xB0DE65388CC8ADA8, 189, 76),
        (0x83C7088E1AAB65DB, 216, 84), (0xC45D1DF942711D9A, 242, 92), (0x924D692CA61BE758, 269, 100), (0xDA01EE641A708DEA, 295, 108),
        (0xA26DA3999AEF774A, 322, 116), (0xF209787BB47D6B85, 348, 124), (0xB454E4A179DD1877, 375, 132), (0x865B86925B9BC5C2, 402, 140),
        (0xC83553C5C8965D3D, 428, 148), (0x952AB45CFA97A0B3, 455, 156), (0xDE469FBD99A05FE3, 481, 164), (0xA59BC234DB398C25, 508, 172),
        (0xF6C69A72A3989F5C, 534, 180), (0xB7DCBF5354E9BECE, 561, 188), (0x88FCF317F22241E2, 588, 196), (0xCC20CE9BD35C78A5, 614, 204),
        (0x98165AF37B2153DF, 641, 212), (0xE2A0B5DC971F303A, 667, 220), (0xA8D9D1535CE3B396, 694, 228), (0xFB9B7CD9A4A7443C, 720, 236),
        (0xBB764C4CA7A44410, 747, 244), (0x8BAB8EEFB6409C1A, 774, 252), (0xD01FEF10A657842C, 800, 260), (0x9B10A4E5E9913129, 827, 268),
        (0xE7109BFBA19C0C9D, 853, 276), (0xAC2820D9623BF429, 880, 284), (0x80444B5E7AA7CF85, 907, 292), (0xBF21E44003ACDD2D, 933, 300),
        (0x8E679C2F5E44FF8F, 960, 308), (0xD433179D9C8CB841, 986, 316), (0x9E19DB92B4E31BA9, 1013, 324),
    ];

    /// <summary>nlohmann <c>to_chars</c>（有限值）。</summary>
    public static string Dump(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "not finite");
        }

        var sb = new StringBuilder(32);
        if (double.IsNegative(value))
        {
            value = -value;
            sb.Append('-');
        }

        if (value == 0)
        {
            return sb.Append("0.0").ToString();
        }

        char[] buf = new char[64];
        int len = 0;
        Grisu2(buf, ref len, out int decimalExponent, value);
        int end = FormatBuffer(buf, len, decimalExponent, -4, 15);
        return sb.Append(buf, 0, end).ToString();
    }

    private static void Grisu2(char[] buf, ref int len, out int decimalExponent, double value)
    {
        // compute_boundaries（double：p = 53，bias = 1075）
        const int precision = 53;
        const int bias = 1023 + (precision - 1);
        const int minExp = 1 - bias;
        const ulong hiddenBit = 1UL << (precision - 1);
        ulong bits = (ulong)BitConverter.DoubleToInt64Bits(value);
        ulong e = bits >> (precision - 1);
        ulong f = bits & (hiddenBit - 1);
        bool isDenormal = e == 0;
        DiyFp v = isDenormal ? new DiyFp(f, minExp) : new DiyFp(f + hiddenBit, (int)e - bias);
        bool lowerBoundaryIsCloser = f == 0 && e > 1;
        var mPlus = new DiyFp((2 * v.F) + 1, v.E - 1);
        DiyFp mMinus = lowerBoundaryIsCloser ? new DiyFp((4 * v.F) - 1, v.E - 2) : new DiyFp((2 * v.F) - 1, v.E - 1);
        DiyFp wPlus = DiyFp.Normalize(mPlus);
        DiyFp wMinus = DiyFp.NormalizeTo(mMinus, wPlus.E);
        DiyFp w = DiyFp.Normalize(v);

        // grisu2(buf, len, decimal_exponent, m_minus, v, m_plus)
        (ulong cf, int ce, int ck) = CachedPower(wPlus.E);
        var cMinusK = new DiyFp(cf, ce);
        DiyFp ww = DiyFp.Mul(w, cMinusK);
        DiyFp wwMinus = DiyFp.Mul(wMinus, cMinusK);
        DiyFp wwPlus = DiyFp.Mul(wPlus, cMinusK);
        var bigMinus = new DiyFp(wwMinus.F + 1, wwMinus.E);
        var bigPlus = new DiyFp(wwPlus.F - 1, wwPlus.E);
        decimalExponent = -ck;
        DigitGen(buf, ref len, ref decimalExponent, bigMinus, ww, bigPlus);
    }

    private static (ulong F, int E, int K) CachedPower(int e)
    {
        const int minDecExp = -300;
        const int decStep = 8;
        int f = Alpha - e - 1;
        int k = (f * 78913 / (1 << 18)) + (f > 0 ? 1 : 0);
        int index = (-minDecExp + k + (decStep - 1)) / decStep;
        return CachedPowers[index];
    }

    private static int FindLargestPow10(uint n, out uint pow10)
    {
        if (n >= 1000000000) { pow10 = 1000000000; return 10; }
        if (n >= 100000000) { pow10 = 100000000; return 9; }
        if (n >= 10000000) { pow10 = 10000000; return 8; }
        if (n >= 1000000) { pow10 = 1000000; return 7; }
        if (n >= 100000) { pow10 = 100000; return 6; }
        if (n >= 10000) { pow10 = 10000; return 5; }
        if (n >= 1000) { pow10 = 1000; return 4; }
        if (n >= 100) { pow10 = 100; return 3; }
        if (n >= 10) { pow10 = 10; return 2; }
        pow10 = 1;
        return 1;
    }

    private static void Round(char[] buf, int len, ulong dist, ulong delta, ulong rest, ulong tenK)
    {
        while (rest < dist && delta - rest >= tenK && (rest + tenK < dist || dist - rest > rest + tenK - dist))
        {
            buf[len - 1]--;
            rest += tenK;
        }
    }

    private static void DigitGen(char[] buffer, ref int length, ref int decimalExponent, DiyFp mMinus, DiyFp w, DiyFp mPlus)
    {
        ulong delta = DiyFp.Sub(mPlus, mMinus).F;
        ulong dist = DiyFp.Sub(mPlus, w).F;
        var one = new DiyFp(1UL << -mPlus.E, mPlus.E);
        uint p1 = (uint)(mPlus.F >> -one.E);
        ulong p2 = mPlus.F & (one.F - 1);
        int k = FindLargestPow10(p1, out uint pow10);
        int n = k;
        while (n > 0)
        {
            uint d = p1 / pow10;
            uint r = p1 % pow10;
            buffer[length++] = (char)('0' + d);
            p1 = r;
            n--;
            ulong rest = ((ulong)p1 << -one.E) + p2;
            if (rest <= delta)
            {
                decimalExponent += n;
                ulong tenN = (ulong)pow10 << -one.E;
                Round(buffer, length, dist, delta, rest, tenN);
                return;
            }

            pow10 /= 10;
        }

        int m = 0;
        for (;;)
        {
            p2 *= 10;
            ulong d = p2 >> -one.E;
            ulong r = p2 & (one.F - 1);
            buffer[length++] = (char)('0' + d);
            p2 = r;
            m++;
            delta *= 10;
            dist *= 10;
            if (p2 <= delta)
            {
                break;
            }
        }

        decimalExponent -= m;
        ulong tenM = one.F;
        Round(buffer, length, dist, delta, p2, tenM);
    }

    /// <summary>format_buffer：返回写出的字符数。</summary>
    private static int FormatBuffer(char[] buf, int len, int decimalExponent, int minExp, int maxExp)
    {
        int k = len;
        int n = len + decimalExponent;
        if (k <= n && n <= maxExp)
        {
            // digits[000].0
            for (int i = k; i < n; i++)
            {
                buf[i] = '0';
            }

            buf[n] = '.';
            buf[n + 1] = '0';
            return n + 2;
        }

        if (0 < n && n <= maxExp)
        {
            // dig.its
            Array.Copy(buf, n, buf, n + 1, k - n);
            buf[n] = '.';
            return k + 1;
        }

        if (minExp < n && n <= 0)
        {
            // 0.[000]digits
            Array.Copy(buf, 0, buf, 2 + (-n), k);
            buf[0] = '0';
            buf[1] = '.';
            for (int i = 0; i < -n; i++)
            {
                buf[2 + i] = '0';
            }

            return 2 + (-n) + k;
        }

        int pos;
        if (k == 1)
        {
            // dE+123
            pos = 1;
        }
        else
        {
            // d.igitsE+123
            Array.Copy(buf, 1, buf, 2, k - 1);
            buf[1] = '.';
            pos = 1 + k;
        }

        buf[pos++] = 'e';
        int ex = n - 1;
        if (ex < 0)
        {
            ex = -ex;
            buf[pos++] = '-';
        }
        else
        {
            buf[pos++] = '+';
        }

        if (ex < 10)
        {
            buf[pos++] = '0';
            buf[pos++] = (char)('0' + ex);
        }
        else if (ex < 100)
        {
            buf[pos++] = (char)('0' + (ex / 10));
            buf[pos++] = (char)('0' + (ex % 10));
        }
        else
        {
            buf[pos++] = (char)('0' + (ex / 100));
            ex %= 100;
            buf[pos++] = (char)('0' + (ex / 10));
            buf[pos++] = (char)('0' + (ex % 10));
        }

        return pos;
    }
}
