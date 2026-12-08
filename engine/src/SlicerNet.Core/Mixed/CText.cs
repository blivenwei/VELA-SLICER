using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 混色模块用到的 C/C++ 标准库文本行为（strtoul / std::stoi / std::stoull / fast_float / sscanf %2x / printf %.4f / std::getline）的逐字节等价实现。
/// 只用于让 <see cref="MixedFilamentManager"/> 等与 Lix 原版逐字节相同；不依赖当前区域设置。
/// </summary>
internal static class CText
{
    /// <summary>C 区域 <c>std::isspace</c>：空格、\t \n \v \f \r。</summary>
    public static bool IsSpace(char c) => c == ' ' || (c >= '\t' && c <= '\r');

    /// <summary>
    /// <c>std::getline(stream, piece, delim)</c> 逐段读出：按分隔符切分，末段为空时不产出（"a,b," 得 a、b；"a,,b" 得 a、空、b）。
    /// </summary>
    public static List<string> GetlineSplit(string text, char delim)
    {
        var pieces = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int stop = text.IndexOf(delim, start);
            if (stop < 0)
            {
                pieces.Add(text[start..]);
                break;
            }

            pieces.Add(text[start..stop]);
            start = stop + 1;
        }

        return pieces;
    }

    public static string Trim(string s)
    {
        int lo = 0;
        int hi = s.Length;
        while (lo < hi && IsSpace(s[lo]))
        {
            ++lo;
        }

        while (hi > lo && IsSpace(s[hi - 1]))
        {
            --hi;
        }

        return s[lo..hi];
    }

    /// <summary>
    /// <c>strtoul(s, &amp;end, 10)</c>（64 位 unsigned long）：跳过前导空白、可选正负号、十进制数字；
    /// 溢出得 ULONG_MAX 并置 <paramref name="overflow"/>；负号对结果取模 2^64 求反；无数字时 end 指回开头、值为 0。
    /// <paramref name="end"/> 为第一个未读字符的下标。
    /// </summary>
    public static ulong StrToUl(string s, out int end, out bool overflow)
    {
        overflow = false;
        int i = 0;
        while (i < s.Length && IsSpace(s[i]))
        {
            ++i;
        }

        bool negative = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            negative = s[i] == '-';
            ++i;
        }

        int digitsStart = i;
        ulong value = 0;
        while (i < s.Length && s[i] >= '0' && s[i] <= '9')
        {
            ulong digit = (ulong)(s[i] - '0');
            if (!overflow)
            {
                if (value > (ulong.MaxValue - digit) / 10)
                {
                    overflow = true;
                }
                else
                {
                    value = (value * 10) + digit;
                }
            }

            ++i;
        }

        if (i == digitsStart)
        {
            end = 0;
            return 0;
        }

        end = i;
        if (overflow)
        {
            return ulong.MaxValue;
        }

        return negative ? unchecked(0UL - value) : value;
    }

    /// <summary>
    /// <c>std::stoi(t, &amp;consumed)</c> 且要求全部读完（Lix MixedFilament.cpp <c>parse_int_token</c>）：
    /// 先去两端空白，再 [+-]?数字+，值须落在 int 范围内。
    /// </summary>
    public static bool TryParseIntToken(string tok, out int value)
    {
        value = 0;
        string t = Trim(tok);
        if (t.Length == 0)
        {
            return false;
        }

        if (!TryStrtolPrefix(t, out long parsed, out int end) || end != t.Length || parsed < int.MinValue || parsed > int.MaxValue)
        {
            return false;
        }

        value = (int)parsed;
        return true;
    }

    /// <summary>
    /// <c>std::stoull(t, &amp;consumed)</c> 且要求全部读完（Lix MixedFilament.cpp <c>parse_uint64_token</c>）：
    /// 负号按 strtoull 取模求反；溢出失败。
    /// </summary>
    public static bool TryParseUInt64Token(string tok, out ulong value)
    {
        value = 0;
        string t = Trim(tok);
        if (t.Length == 0)
        {
            return false;
        }

        ulong v = StrToUl(t, out int end, out bool overflow);
        if (end == 0 || overflow || end != t.Length)
        {
            return false;
        }

        value = v;
        return true;
    }

    /// <summary>
    /// 浮点记号（Lix MixedFilament.cpp <c>parse_float_token</c>）：去空白；允许单个前导 '+'（其后不得再是符号）；
    /// 其余按 fast_float::from_chars（general 格式，deps_src 版本：上溢得 inf、下溢得 0，均报成功）解析为 float，须读完且有限。
    /// </summary>
    public static bool TryParseFloatToken(string tok, out float value)
    {
        value = 0f;
        string t = Trim(tok);
        if (t.Length == 0)
        {
            return false;
        }

        int first = 0;
        if (t[first] == '+')
        {
            if (++first == t.Length || t[first] == '-' || t[first] == '+')
            {
                return false;
            }
        }

        int end = FastFloatPrefix(t, first);
        if (end != t.Length)
        {
            // fast_float 未读完（或只认出 inf/nan 前缀）都算失败；inf/nan 读完时也因非有限而失败。
            return false;
        }

        float parsed = float.Parse(t.AsSpan(first), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture);
        if (!float.IsFinite(parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>
    /// 属性的浮点读法〔Lix bbs_3mf.cpp bbs_get_attribute_value_float：<c>fast_float::from_chars</c> 读前缀，读不出时为 0〕：
    /// 不跳空白、不认正号；缺省为 0。
    /// </summary>
    public static float FromCharsOrZero(string? s)
    {
        if (s is null)
        {
            return 0f;
        }

        int end = FastFloatPrefix(s, 0);
        return end > 0 && float.TryParse(s.AsSpan(0, end), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out float v) ? v : 0f;
    }

    /// <summary>
    /// fast_float 数字语法 [-]数字*[.数字*][(e|E)[+-]数字+]（至少一位数字；e 后无数字时不读 e）；返回读到的结束下标，不合语法返回 -1。
    /// inf/nan 形式一律返回 -1（调用方本就拒绝非有限值）。
    /// </summary>
    private static int FastFloatPrefix(string s, int p)
    {
        if (p < s.Length && s[p] == '-')
        {
            ++p;
            if (p == s.Length || (!IsDigit(s[p]) && s[p] != '.'))
            {
                return -1;
            }
        }

        int digits = 0;
        while (p < s.Length && IsDigit(s[p]))
        {
            ++p;
            ++digits;
        }

        if (p < s.Length && s[p] == '.')
        {
            ++p;
            while (p < s.Length && IsDigit(s[p]))
            {
                ++p;
                ++digits;
            }
        }

        if (digits == 0)
        {
            return -1;
        }

        if (p < s.Length && (s[p] == 'e' || s[p] == 'E'))
        {
            int e = p + 1;
            if (e < s.Length && (s[e] == '-' || s[e] == '+'))
            {
                ++e;
            }

            if (e < s.Length && IsDigit(s[e]))
            {
                while (e < s.Length && IsDigit(s[e]))
                {
                    ++e;
                }

                p = e;
            }
        }

        return p;
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    /// <summary><c>std::stoi(s)</c>（不要求读完）：空白、[+-]、数字；无数字或超出 int 范围时失败（原版抛异常）。</summary>
    public static bool TryStoiPrefix(string s, out int value)
    {
        value = 0;
        if (!TryStrtolPrefix(s, out long parsed, out _) || parsed < int.MinValue || parsed > int.MaxValue)
        {
            return false;
        }

        value = (int)parsed;
        return true;
    }

    /// <summary><c>std::stol(s)</c>（不要求读完）：空白、[+-]、数字；无数字或超出 long 范围时失败（原版抛异常）。</summary>
    public static bool TryStolPrefix(string s, out long value) => TryStrtolPrefix(s, out value, out _);

    /// <summary>strtol 十进制前缀：空白、[+-]、数字；溢出 long 视为失败（std::stoi 抛 out_of_range）。</summary>
    private static bool TryStrtolPrefix(string s, out long value, out int end)
    {
        value = 0;
        end = 0;
        int i = 0;
        while (i < s.Length && IsSpace(s[i]))
        {
            ++i;
        }

        bool negative = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            negative = s[i] == '-';
            ++i;
        }

        int digitsStart = i;
        BigInteger acc = BigInteger.Zero;
        while (i < s.Length && IsDigit(s[i]))
        {
            acc = (acc * 10) + (s[i] - '0');
            ++i;
        }

        if (i == digitsStart)
        {
            return false;
        }

        if (negative)
        {
            acc = -acc;
        }

        if (acc < long.MinValue || acc > long.MaxValue)
        {
            return false;
        }

        value = (long)acc;
        end = i;
        return true;
    }

    /// <summary>
    /// <c>std::stoi(t, nullptr, 16)</c>（Lix MixedFilament.cpp <c>parse_hex_color</c> 用于两位子串）：
    /// 空白、[+-]、可选 0x 前缀（其后须有十六进制位）、十六进制位；不要求读完；无数字时失败（原版抛异常）。
    /// </summary>
    public static bool TryStoiHex(string s, out int value)
    {
        value = 0;
        int i = 0;
        while (i < s.Length && IsSpace(s[i]))
        {
            ++i;
        }

        bool negative = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            negative = s[i] == '-';
            ++i;
        }

        if (i + 2 < s.Length && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X') && HexValue(s[i + 2]) >= 0)
        {
            i += 2;
        }

        int digitsStart = i;
        long acc = 0;
        while (i < s.Length && HexValue(s[i]) >= 0)
        {
            acc = (acc * 16) + HexValue(s[i]);
            ++i;
        }

        if (i == digitsStart)
        {
            return false;
        }

        value = (int)(negative ? -acc : acc);
        return true;
    }

    /// <summary>
    /// <c>sscanf(hex.c_str(), "#%02x%02x%02x", ...) == 3</c>（Lix ColorDecomposeRecipe.cpp <c>color_decompose_hex_to_rgb</c>、
    /// FilamentMixer.cpp <c>parse_hex</c>）。按 UTF-8 字节、遇 NUL 截止；每个 %2x：跳过空白（不计宽度），
    /// 宽度 2 内可含符号与 0x 前缀（FreeBSD vfscanf：以 x 结尾时退回 x）；值按 unsigned 取模。
    /// </summary>
    public static bool ScanHexTriplet(string hex, out uint r, out uint g, out uint b)
    {
        r = g = b = 0;
        byte[] bytes = Encoding.UTF8.GetBytes(hex);
        int len = Array.IndexOf(bytes, (byte)0);
        if (len < 0)
        {
            len = bytes.Length;
        }

        int p = 0;
        if (p >= len || bytes[p] != (byte)'#')
        {
            return false;
        }

        ++p;
        return ScanHex2(bytes, len, ref p, out r) && ScanHex2(bytes, len, ref p, out g) && ScanHex2(bytes, len, ref p, out b);
    }

    private static bool ScanHex2(byte[] s, int len, ref int p, out uint value)
    {
        value = 0;
        while (p < len && IsSpace((char)s[p]))
        {
            ++p;
        }

        int start = p;
        int width = 2;
        int q = p;
        bool negative = false;
        if (q < len && width > 0 && (s[q] == (byte)'+' || s[q] == (byte)'-'))
        {
            negative = s[q] == (byte)'-';
            ++q;
            --width;
        }

        int digitStart = q;
        uint acc = 0;
        bool sawDigit = false;
        bool prefixX = false;
        while (q < len && width > 0)
        {
            char c = (char)s[q];
            int hv = HexValue(c);
            if ((c == 'x' || c == 'X') && q == digitStart + 1 && s[digitStart] == (byte)'0' && !prefixX)
            {
                prefixX = true;
                ++q;
                --width;
                continue;
            }

            if (hv < 0)
            {
                break;
            }

            acc = unchecked((acc * 16) + (uint)hv);
            sawDigit = true;
            ++q;
            --width;
        }

        if (prefixX && q > 0 && (s[q - 1] == (byte)'x' || s[q - 1] == (byte)'X'))
        {
            // 以 x 结尾：退回 x，只读到前导 0。
            --q;
        }

        if (!sawDigit)
        {
            p = start;
            return false;
        }

        p = q;
        value = negative ? unchecked(0u - acc) : acc;
        return true;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    /// <summary>
    /// 非 Windows 版 <c>float_to_string_decimal_point(value, 4)</c>（Lix LocalesUtils.cpp：classic 区域 ostringstream、fixed、setprecision(4)），
    /// 即 printf "%.4f"：按二进制精确值舍入到 4 位小数，恰为一半时取偶；负值（含 -0）带负号。
    /// </summary>
    public static string FormatFixed4(double value) => FormatFixed(value, 4);

    /// <summary>
    /// <c>float_to_string_decimal_point(value, digits)</c> / printf "%.<paramref name="digits"/>f" 的通用版（<see cref="FormatFixed4"/> 的推广）：
    /// 按二进制精确值舍入，恰为一半时取偶；负值（含 -0）带负号。<c>std::to_string(float|double)</c> 即 <c>digits</c> = 6。
    /// </summary>
    public static string FormatFixed(double value, int digits)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(digits);
        int width = digits;
        long bits = BitConverter.DoubleToInt64Bits(value);
        bool negative = bits < 0;
        int exponentBits = (int)((bits >> 52) & 0x7FF);
        long fraction = bits & 0xFFFFFFFFFFFFFL;
        BigInteger mantissa;
        int exp2;
        if (exponentBits == 0)
        {
            mantissa = fraction;
            exp2 = -1074;
        }
        else
        {
            mantissa = fraction | (1L << 52);
            exp2 = exponentBits - 1075;
        }

        BigInteger scaled = mantissa * BigInteger.Pow(10, width);
        BigInteger q;
        if (exp2 >= 0)
        {
            q = scaled << exp2;
        }
        else
        {
            BigInteger den = BigInteger.One << -exp2;
            q = BigInteger.DivRem(scaled, den, out BigInteger rem);
            BigInteger twice = rem * 2;
            int cmp = twice.CompareTo(den);
            if (cmp > 0 || (cmp == 0 && !q.IsEven))
            {
                q += 1;
            }
        }

        string text = q.ToString(CultureInfo.InvariantCulture).PadLeft(width + 1, '0');
        var sb = new StringBuilder();
        if (negative)
        {
            sb.Append('-');
        }

        sb.Append(text, 0, text.Length - width).Append('.').Append(text, text.Length - width, width);
        return sb.ToString();
    }

    /// <summary>
    /// <c>std::lround</c> / <c>std::round</c>：恰为一半时远离零（精确：x − trunc(x) 无舍入误差）。结果按 double 返回，调用方再转整数。
    /// </summary>
    public static double RoundHalfAway(double x)
    {
        double t = Math.Truncate(x);
        double diff = x - t;
        if (diff >= 0.5)
        {
            return t + 1.0;
        }

        if (diff <= -0.5)
        {
            return t - 1.0;
        }

        return t;
    }

    /// <summary>
    /// <c>std::stod(s)</c>（FilamentMixer.cpp 的比例 / 曲线 / 切线读法）：按 C 区域 strtod 读前缀，不要求读完；
    /// 没有可转换的数字时失败（原版抛 invalid_argument），上溢或下溢（errno = ERANGE）时失败（原版抛 out_of_range）。
    /// </summary>
    public static bool TryStod(string s, out double value)
    {
        ArgumentNullException.ThrowIfNull(s);
        value = 0;
        if (!TryStrtod(s, 0, false, out double v, out _, out bool range) || range)
        {
            return false;
        }

        value = v;
        return true;
    }

    /// <summary>
    /// <c>sscanf(s, "%f,%f", &amp;a, &amp;b)</c> 的返回值与读到的值〔FilamentMixer.cpp、ToolOrdering.cpp〕：%f 先跳空白再按 strtof 读，
    /// 逗号须紧跟第一个数（格式里的普通字符不跳空白），第二个 %f 再跳空白。返回成功赋值的个数（0、1、2；空串为 −1，同 EOF）。
    /// </summary>
    public static int ScanFloatPair(string s, out float first, out float second)
    {
        ArgumentNullException.ThrowIfNull(s);
        first = 0f;
        second = 0f;
        int i = 0;
        while (i < s.Length && IsSpace(s[i]))
        {
            ++i;
        }

        if (i == s.Length)
        {
            return -1;
        }

        if (!TryStrtod(s, i, true, out double a, out int end, out _))
        {
            return 0;
        }

        first = (float)a;
        if (end >= s.Length || s[end] != ',')
        {
            return 1;
        }

        int j = end + 1;
        while (j < s.Length && IsSpace(s[j]))
        {
            ++j;
        }

        if (!TryStrtod(s, j, true, out double b, out _, out _))
        {
            return 1;
        }

        second = (float)b;
        return 2;
    }

    /// <summary>
    /// C 区域 strtod / strtof 前缀（<paramref name="asFloat"/> 为真时按 float 一次舍入，结果仍以 double 存放）：跳前导空白、可选符号，
    /// 再读 inf / infinity / nan / nan(…)（不区分大小写）、0x 十六进制浮点或十进制浮点。<paramref name="range"/> 为 ERANGE（有限字面量上溢为无穷，
    /// 或非零字面量下溢为 0 / 次正规数）。十六进制尾数超过 64 位的部分按截断计（配置里不会出现）。
    /// </summary>
    private static bool TryStrtod(string s, int start, bool asFloat, out double value, out int end, out bool range)
    {
        value = 0;
        end = start;
        range = false;
        int i = start;
        while (i < s.Length && IsSpace(s[i]))
        {
            ++i;
        }

        bool negative = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            negative = s[i] == '-';
            ++i;
        }

        if (MatchWord(s, i, "infinity") || MatchWord(s, i, "inf"))
        {
            end = i + (MatchWord(s, i, "infinity") ? 8 : 3);
            value = negative ? double.NegativeInfinity : double.PositiveInfinity;
            return true;
        }

        if (MatchWord(s, i, "nan"))
        {
            end = i + 3;
            if (end < s.Length && s[end] == '(')
            {
                int k = end + 1;
                while (k < s.Length && (IsDigit(s[k]) || (s[k] >= 'a' && s[k] <= 'z') || (s[k] >= 'A' && s[k] <= 'Z') || s[k] == '_'))
                {
                    ++k;
                }

                if (k < s.Length && s[k] == ')')
                {
                    end = k + 1;
                }
            }

            value = double.NaN;
            return true;
        }

        if (i + 1 < s.Length && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X') && HexFloat(s, i + 2, out double hv, out int hend))
        {
            end = hend;
            value = negative ? -hv : hv;
            if (asFloat)
            {
                value = (float)value;
            }

            range = double.IsInfinity(value) || (value != 0 && Math.Abs(value) < (asFloat ? 1.17549435e-38 : 2.2250738585072014e-308));
            return true;
        }

        int p = i;
        bool nonzero = false;
        int digits = 0;
        while (p < s.Length && IsDigit(s[p]))
        {
            nonzero |= s[p] != '0';
            ++p;
            ++digits;
        }

        if (p < s.Length && s[p] == '.')
        {
            ++p;
            while (p < s.Length && IsDigit(s[p]))
            {
                nonzero |= s[p] != '0';
                ++p;
                ++digits;
            }
        }

        if (digits == 0)
        {
            return false;
        }

        if (p < s.Length && (s[p] == 'e' || s[p] == 'E'))
        {
            int e = p + 1;
            if (e < s.Length && (s[e] == '-' || s[e] == '+'))
            {
                ++e;
            }

            if (e < s.Length && IsDigit(s[e]))
            {
                while (e < s.Length && IsDigit(s[e]))
                {
                    ++e;
                }

                p = e;
            }
        }

        ReadOnlySpan<char> literal = s.AsSpan(i, p - i);
        const NumberStyles Styles = NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        double parsed = asFloat ? float.Parse(literal, Styles, CultureInfo.InvariantCulture) : double.Parse(literal, Styles, CultureInfo.InvariantCulture);
        end = p;
        value = negative ? -parsed : parsed;
        range = double.IsInfinity(parsed) || (nonzero && Math.Abs(parsed) < (asFloat ? 1.17549435e-38 : 2.2250738585072014e-308));
        return true;
    }

    private static bool MatchWord(string s, int i, string word)
    {
        if (i + word.Length > s.Length)
        {
            return false;
        }

        for (int k = 0; k < word.Length; k++)
        {
            char c = s[i + k];
            if (c >= 'A' && c <= 'Z')
            {
                c = (char)(c + 32);
            }

            if (c != word[k])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>"0x" 之后的十六进制尾数 [. 尾数] [p[+-]十进制指数]；至少一位十六进制位。</summary>
    private static bool HexFloat(string s, int p, out double value, out int end)
    {
        value = 0;
        end = p;
        ulong mantissa = 0;
        int shift = 0;
        int digits = 0;
        bool dot = false;
        while (p < s.Length)
        {
            if (s[p] == '.' && !dot)
            {
                dot = true;
                ++p;
                continue;
            }

            int h = HexValue(s[p]);
            if (h < 0)
            {
                break;
            }

            if (mantissa >> 60 == 0)
            {
                mantissa = (mantissa << 4) | (uint)h;
                if (dot)
                {
                    shift -= 4;
                }
            }
            else if (!dot)
            {
                shift += 4;
            }

            ++digits;
            ++p;
        }

        if (digits == 0)
        {
            return false;
        }

        int exp = 0;
        if (p < s.Length && (s[p] == 'p' || s[p] == 'P'))
        {
            int e = p + 1;
            bool eneg = false;
            if (e < s.Length && (s[e] == '-' || s[e] == '+'))
            {
                eneg = s[e] == '-';
                ++e;
            }

            if (e < s.Length && IsDigit(s[e]))
            {
                while (e < s.Length && IsDigit(s[e]))
                {
                    exp = Math.Min(100000, (exp * 10) + (s[e] - '0'));
                    ++e;
                }

                exp = eneg ? -exp : exp;
                p = e;
            }
        }

        value = Math.ScaleB((double)mantissa, exp + shift);
        end = p;
        return true;
    }

    /// <summary>printf "#%02X%02X%02X"。</summary>
    public static string HexRgb(int r, int g, int b) =>
        string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");
}
