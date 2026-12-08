using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 稀疏 / 实心填充的逐层角度模板，照原版逐行直译〔照 OrcaSlicer Fill.cpp <c>calculate_infill_rotation_angle</c>；Config.hpp <c>ConfigOptionFloats::deserialize</c>〕。
/// 原版每次调用从第 0 层重放到所求层，循环状态与所求层无关，故一次扫描得到全表。输出各层的度数 x 与弧度 r = π·x / 180（运算次序同原版，逐位一致）。
/// C 语义逐项照 MSVC：<c>strtod</c>、<c>strtol(…, 0)</c>（long 为 32 位）、<c>istringstream &gt;&gt; double</c>（指数标记后无数字整项失败取 0）、
/// <c>sregex_token_iterator(-1)</c>（开头分隔符产生空记号、结尾不产生）、double 转 int 越界得 int.MinValue（cvttsd2si）；<c>~</c> / <c>^</c> 的 <c>rand()</c> 按
/// MSVC 算法、每张表从种子 1 起。
/// 求出非有限角的层，或层数步数转 int 越界（原版随后越界取层、崩溃）起的层不可用（<see cref="Table.FailureAt"/>）；P6 只在该层真正用到这套模板时判 INFILL_CONFIG。
/// </summary>
internal static class RotationTemplate
{
    internal readonly record struct Layer(double BottomZ, double PrintZ, double SliceZ);

    /// <summary>物体层表与原版取自物体 / 全局配置的量。</summary>
    /// <param name="Layers">物体层（不含筏层）。</param>
    /// <param name="PrintZOffset">筏高（原版 <c>slicing_parameters().object_print_z_min</c>，无筏 0）。</param>
    /// <param name="ObjectHeightNm">物体全高（原版 <c>PrintObject::height()</c>，缩放坐标即 nm）。</param>
    /// <param name="LayerHeight">物体 <c>layer_height</c>（mm）。</param>
    /// <param name="BottomShellLayers">全局 <c>bottom_shell_layers</c>（原版 <c>default_region_config()</c>）。</param>
    /// <param name="TopShellLayers">全局 <c>top_shell_layers</c>。</param>
    internal sealed record ObjectLayers(IReadOnlyList<Layer> Layers, double PrintZOffset, long ObjectHeightNm, double LayerHeight, int BottomShellLayers, int TopShellLayers);

    /// <summary>
    /// 求值结果：各层度数与弧度（不是有限数的层原样留着）；<see cref="StopLayer"/> 起的层原版取层越界崩溃（层数步数转 int 越界，<see cref="StopToken"/> 为该记号），
    /// 没有时为 int.MaxValue。逐层是否可用由 <see cref="FailureAt"/> 判：原版逐层求值，只有真正用到的层出问题才出坏件或崩溃。
    /// </summary>
    internal sealed record Table(double[] Degrees, double[] Radians, int StopLayer, string? StopToken, string?[] TokenAt)
    {
        /// <summary>全部层都可用。</summary>
        internal bool IsOk => StopLayer == int.MaxValue && Array.TrueForAll(Radians, double.IsFinite);

        internal string? Error => FirstFailure()?.Error;

        /// <summary>第一处问题的记号。</summary>
        internal string? Token => FirstFailure()?.Token;

        internal (string Error, string Token)? FailureAt(int layer)
        {
            if (layer >= StopLayer)
            {
                return (ErrorLayers, StopToken ?? string.Empty);
            }

            return double.IsFinite(Radians[layer]) ? null : (ErrorAngle, TokenAt[layer] ?? string.Empty);
        }

        private (string Error, string Token)? FirstFailure()
        {
            for (int i = 0; i < Radians.Length; i++)
            {
                if (FailureAt(i) is { } f)
                {
                    return f;
                }
            }

            return StopLayer == int.MaxValue ? null : (ErrorLayers, StopToken ?? string.Empty);
        }
    }

    internal const string ErrorAngle = "angle is not finite";

    internal const string ErrorLayers = "layer count out of range";

    private const string SearchString = "/NnZz$LlUuQq~^|#";
    private static readonly System.Buffers.SearchValues<char> MetaValues = System.Buffers.SearchValues.Create("+-%*@'\"cm" + SearchString); // 原版正则字符类 [+\-%*@'"cm/NnZz$LlUuQq~^|#]
    private const double Pi = 3.141592653589793238;

    /// <summary>原版 <c>deg2rad</c>：T(PI) · x / T(180)。</summary>
    internal static double DegToRad(double x) => Pi * x / 180.0;

    /// <summary>整表求值。模板为空时各层取 <paramref name="fixedAngleDeg"/>。</summary>
    internal static Table Evaluate(string template, double fixedAngleDeg, ObjectLayers obj)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(obj);
        int n = obj.Layers.Count;
        var deg = new double[n];
        var rad = new double[n];
        if (template.Length == 0)
        {
            Array.Fill(deg, fixedAngleDeg);
            Array.Fill(rad, DegToRad(fixedAngleDeg));
            return new Table(deg, rad, int.MaxValue, null, new string?[n]);
        }

        if (template.AsSpan().IndexOfAny(MetaValues) < 0)
        {
            List<double> values = DeserializeFloats(template);
            for (int i = 0; i < n; i++)
            {
                deg[i] = values[i % values.Count];
                rad[i] = DegToRad(deg[i]);
            }

            var tokens = new string?[n];
            Array.Fill(tokens, template);
            return new Table(deg, rad, int.MaxValue, null, tokens);
        }

        return Metalanguage(template, obj, deg, rad);
    }

    private static Table Metalanguage(string template, ObjectLayers obj, double[] deg, double[] rad)
    {
        List<string> tk = Tokens(template);
        IReadOnlyList<Layer> layers = obj.Layers;
        int n = layers.Count;
        int t = 0;
        int repeats = 0;
        double angleAdd = 0;
        double angleSteps = 1;
        double angleStart = 0;
        double limitFillZ = layers[0].BottomZ;
        double startFillZ = limitFillZ;
        double printZOffset = obj.PrintZOffset;
        bool noop = false;
        int fillForm = -1;
        bool absolute = false;
        bool negative = false;
        var stop = new bool[tk.Count];
        uint seed = 1; // MSVC rand()：每张表从种子 1 起
        string? lastToken = null;
        var tokenAt = new string?[n];

        // 层数步数越界：原版从这一层起取层越界崩溃，其后各层不再求值。
        Table Stop(int layer, string token)
        {
            for (int k = layer; k < n; k++)
            {
                deg[k] = double.NaN;
                rad[k] = double.NaN;
            }

            return new Table(deg, rad, layer, token, tokenAt);
        }
        for (int i = 0; i < n; i++)
        {
            double fillZ = layers[i].BottomZ;
            if (limitFillZ < layers[i].SliceZ + printZOffset)
            {
                if (repeats != 0)
                {
                    limitFillZ += limitFillZ - startFillZ;
                    startFillZ = fillZ;
                    repeats--;
                }
                else
                {
                    startFillZ = fillZ;
                    limitFillZ = layers[i].PrintZ;
                    fillForm = -1;
                    do
                    {
                        if (!stop[t])
                        {
                            noop = false;
                            absolute = false;
                            negative = false;
                            angleStart += angleAdd;
                            angleAdd = 0;
                            angleSteps = 1;
                            repeats = 1;
                            string s = tk[t];
                            lastToken = s;
                            if (s.Contains('!', StringComparison.Ordinal))
                            {
                                stop[t] = true;
                            }

                            int cs = 0;
                            char C(int k) => k < s.Length ? s[k] : '\0';
                            if (C(cs) is >= '0' and <= '9')
                            {
                                absolute = true;
                            }

                            angleAdd = StrToD(s, cs, out cs);
                            if (C(cs) == '%')
                            {
                                angleAdd *= 3.6;
                                cs++;
                            }

                            int tit = s.IndexOf('*', StringComparison.Ordinal);
                            if (tit >= 0)
                            {
                                repeats = StrToL(s, tit + 1, out cs);
                            }

                            if (repeats != 0)
                            {
                                if (C(cs) == 'B')
                                {
                                    angleSteps = obj.BottomShellLayers;
                                }
                                else if (C(cs) == 'T')
                                {
                                    angleSteps = obj.TopShellLayers;
                                }
                                else
                                {
                                    fillForm = C(cs) == '\0' ? -1 : SearchString.IndexOf(C(cs), StringComparison.Ordinal);
                                    if (fillForm >= 0)
                                    {
                                        cs++;
                                    }

                                    negative = C(cs) == '-';
                                    angleSteps = Math.Abs(StrToD(s, cs, out cs));
                                    if (angleSteps != 0 && C(cs) != '\0' && C(cs) != '!')
                                    {
                                        switch (C(cs))
                                        {
                                            case '%':
                                                limitFillZ = angleSteps * obj.ObjectHeightNm * 1e-8;
                                                break;
                                            case '#':
                                                limitFillZ = angleSteps * obj.LayerHeight;
                                                break;
                                            case '\'':
                                                limitFillZ = angleSteps * 12 * 25.4;
                                                break;
                                            case '"':
                                                limitFillZ = angleSteps * 25.4;
                                                break;
                                            case 'c':
                                                limitFillZ = angleSteps * 10.0;
                                                break;
                                            case 'm':
                                                limitFillZ = C(cs + 1) == 'm' ? angleSteps * 1.0 : angleSteps * 1000.0;
                                                break;
                                        }

                                        limitFillZ += fillZ;
                                        angleSteps = 0;
                                    }
                                }

                                if (angleSteps != 0)
                                {
                                    if (fillForm < 0 && !absolute)
                                    {
                                        angleAdd *= Cvtt(angleSteps);
                                    }

                                    double idxD = i + Math.Max(angleSteps - 1, 0.0);
                                    if (!(idxD >= int.MinValue && idxD < 2147483648.0))
                                    {
                                        return Stop(i, s); // 原版 idx 溢出为负，越界取层
                                    }

                                    int idx = (int)idxD;
                                    int sdx = Math.Max(0, unchecked(idx - n));
                                    idx = Math.Min(idx, n - 1);
                                    if (idx < 0)
                                    {
                                        return Stop(i, s);
                                    }

                                    limitFillZ = layers[idx].PrintZ + (sdx * obj.LayerHeight);
                                }

                                repeats = Math.Max(unchecked(repeats - 1), 0);
                            }
                            else
                            {
                                noop = true;
                            }

                            if (absolute)
                            {
                                angleStart = angleAdd;
                                angleAdd = 0;
                            }
                        }

                        if (++t >= tk.Count)
                        {
                            t = 0;
                        }
                    }
                    while (!AllStopped(stop) && ((t != 0 && noop) || stop[t]));
                }
            }

            double topZ = layers[i].PrintZ;
            double negvalue = (negative ? limitFillZ - topZ : topZ - startFillZ) / (limitFillZ - startFillZ);
            switch (fillForm)
            {
                case 0: break;
                case 1: negvalue -= Math.Sin(negvalue * Pi * 2.0) / (Pi * 2.0); break;
                case 2: negvalue -= Math.Sin(negvalue * Pi * 2.0) / (Pi * 4.0); break;
                case 3: negvalue += Math.Sin(negvalue * Pi * 2.0) / (Pi * 2.0); break;
                case 4: negvalue += Math.Sin(negvalue * Pi * 2.0) / (Pi * 4.0); break;
                case 5: negvalue = (Math.Asin((negvalue * 2.0) - 1.0) / Pi) + 0.5; break;
                case 6: negvalue = Math.Sin(negvalue * Pi / 2.0); break;
                case 7: negvalue = 1.0 - Math.Cos(negvalue * Pi / 2.0); break;
                case 8: negvalue = 1.0 - Math.Pow(1.0 - negvalue, 2); break;
                case 9: negvalue = Math.Pow(1 - negvalue, 2); break;
                case 10: negvalue = 1.0 - Math.Pow(1.0 - negvalue, 3); break;
                case 11: negvalue = Math.Pow(1.0 - negvalue, 3); break;
                case 12: negvalue = (double)Rand(ref seed) / 0x7FFF; break;
                case 13: negvalue += ((double)Rand(ref seed) / 0x7FFF) - 0.5; break;
                case 14: negvalue = 0.5; break;
                case 15: negvalue = negative ? 0.0 : 1.0; break;
            }

            deg[i] = angleStart + (angleAdd * negvalue);
            rad[i] = DegToRad(deg[i]);
            tokenAt[i] = lastToken;
        }

        return new Table(deg, rad, int.MaxValue, null, tokenAt);
    }

    private static bool AllStopped(bool[] stop)
    {
        foreach (bool b in stop)
        {
            if (!b)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>MSVC rand()：x = x·214013 + 2531011，取 (x &gt;&gt; 16) &amp; 0x7FFF。</summary>
    private static int Rand(ref uint seed)
    {
        seed = unchecked((seed * 214013u) + 2531011u);
        return (int)((seed >> 16) & 0x7FFF);
    }

    /// <summary>double 转 int 的截断（x64 cvttsd2si）：越界与 NaN 得 int.MinValue。</summary>
    private static int Cvtt(double d) => d >= int.MinValue && d < 2147483648.0 ? (int)d : int.MinValue;

    /// <summary>std::sregex_token_iterator(s, regex("[\\s,]+"), -1)：开头的分隔符产生一个空记号，结尾的不产生；没有分隔符时整串为一个记号。</summary>
    internal static List<string> Tokens(string s)
    {
        var tk = new List<string>();
        int i = 0, start = 0;
        bool any = false;
        while (i < s.Length)
        {
            if (IsDelimiter(s[i]))
            {
                int j = i;
                while (j < s.Length && IsDelimiter(s[j]))
                {
                    j++;
                }

                tk.Add(s[start..i]);
                any = true;
                start = j;
                i = j;
            }
            else
            {
                i++;
            }
        }

        if (!any || start < s.Length)
        {
            tk.Add(s[start..]);
        }

        return tk;
    }

    private static bool IsDelimiter(char c) => c is ',' or ' ' or '\t' or '\n' or '\v' or '\f' or '\r';

    /// <summary>
    /// ConfigOptionFloats::deserialize（非空串）：按逗号切分（std::getline，末尾的空项不产生），逐项去首尾空白后 istringstream &gt;&gt; double。
    /// 空项原版读未初始化的 double（未定义行为），取 0。
    /// </summary>
    internal static List<double> DeserializeFloats(string s)
    {
        var values = new List<double>();
        int start = 0;
        while (start < s.Length)
        {
            int comma = s.IndexOf(',', start);
            string item = comma < 0 ? s[start..] : s[start..comma];
            values.Add(IStreamDouble(item.Trim(' ', '\t', '\n', '\v', '\f', '\r')));
            if (comma < 0)
            {
                break;
            }

            start = comma + 1;
        }

        if (values.Count == 0)
        {
            values.Add(0); // 只有一个逗号：getline 取到一个空项
        }

        return values;
    }

    /// <summary>
    /// MSVC istringstream &gt;&gt; double：按浮点文法取字段（可带十六进制、inf / nan），字段读到指数标记而其后没有数字、或开头不成数时整项失败，取 0。
    /// </summary>
    private static double IStreamDouble(string item)
    {
        if (item.Length == 0)
        {
            return 0;
        }

        double v = StrToD(item, 0, out int end, istream: true);
        return end < 0 ? 0 : v;
    }

    /// <summary>
    /// C strtod（MSVC）：可选正负号；inf / infinity / nan[(…)]（不分大小写）；0x 十六进制尾数与可选 p 指数；十进制尾数与可选 e 指数（标记后无数字时不吃标记）。
    /// 无数可读时值为 0、结束位置不前进。<paramref name="istream"/> 为真时照 istringstream：指数标记后无数字整项失败（结束位置为 −1）。
    /// </summary>
    internal static double StrToD(string s, int from, out int end, bool istream = false)
    {
        int i = from;
        char C(int k) => k < s.Length ? s[k] : '\0';
        bool neg = false;
        if (C(i) is '+' or '-')
        {
            neg = C(i) == '-';
            i++;
        }

        if (Starts(s, i, "inf"))
        {
            end = Starts(s, i, "infinity") ? i + 8 : i + 3;
            return neg ? double.NegativeInfinity : double.PositiveInfinity;
        }

        if (Starts(s, i, "nan"))
        {
            end = i + 3;
            if (C(end) == '(')
            {
                int close = s.IndexOf(')', end);
                if (close > 0)
                {
                    end = close + 1;
                }
            }

            return double.NaN;
        }

        if (C(i) == '0' && C(i + 1) is 'x' or 'X' && (IsHex(C(i + 2)) || (C(i + 2) == '.' && IsHex(C(i + 3)))))
        {
            return HexFloat(s, i + 2, neg, out end, istream);
        }

        int m = i;
        int digits = 0;
        while (char.IsAsciiDigit(C(m)))
        {
            m++;
            digits++;
        }

        if (C(m) == '.')
        {
            m++;
            while (char.IsAsciiDigit(C(m)))
            {
                m++;
                digits++;
            }
        }

        if (digits == 0)
        {
            end = istream ? -1 : from;
            return 0;
        }

        int mantissaEnd = m;
        if (C(m) is 'e' or 'E')
        {
            int e = m + 1;
            if (C(e) is '+' or '-')
            {
                e++;
            }

            if (char.IsAsciiDigit(C(e)))
            {
                while (char.IsAsciiDigit(C(e)))
                {
                    e++;
                }

                m = e;
            }
            else if (istream)
            {
                end = -1;
                return 0;
            }
        }

        end = m;
        string text = s[i..m];
        double v = double.Parse(text.Length > 0 && text[0] == '.' ? "0" + text : text, NumberStyles.Float, CultureInfo.InvariantCulture);
        _ = mantissaEnd;
        return neg ? -v : v;
    }

    private static bool Starts(string s, int i, string word) =>
        i + word.Length <= s.Length && string.Compare(s, i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0;

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);

    /// <summary>十六进制浮点（0x 之后）：尾数精确累加（至多 60 位有效位），p 指数为二进制。</summary>
    private static double HexFloat(string s, int i, bool neg, out int end, bool istream)
    {
        char C(int k) => k < s.Length ? s[k] : '\0';
        ulong mant = 0;
        int shift = 0;
        int bits = 0;
        bool sticky = false;
        while (IsHex(C(i)))
        {
            Accumulate(Convert.ToInt32(C(i).ToString(), 16), ref mant, ref bits, ref shift, ref sticky, fraction: false);
            i++;
        }

        if (C(i) == '.')
        {
            i++;
            while (IsHex(C(i)))
            {
                Accumulate(Convert.ToInt32(C(i).ToString(), 16), ref mant, ref bits, ref shift, ref sticky, fraction: true);
                i++;
            }
        }

        int exp = 0;
        if (C(i) is 'p' or 'P')
        {
            int e = i + 1;
            bool eneg = false;
            if (C(e) is '+' or '-')
            {
                eneg = C(e) == '-';
                e++;
            }

            if (char.IsAsciiDigit(C(e)))
            {
                while (char.IsAsciiDigit(C(e)))
                {
                    exp = Math.Min(100_000, (exp * 10) + (C(e) - '0'));
                    e++;
                }

                exp = eneg ? -exp : exp;
                i = e;
            }
            else if (istream)
            {
                end = -1;
                return 0;
            }
        }

        end = i;
        double v = Math.ScaleB(mant | (sticky ? 1UL : 0UL), exp + shift);
        return neg ? -v : v;
    }

    private static void Accumulate(int d, ref ulong mant, ref int bits, ref int shift, ref bool sticky, bool fraction)
    {
        if (bits < 60)
        {
            mant = (mant << 4) | (uint)d;
            if (mant != 0)
            {
                bits += 4;
            }

            if (fraction)
            {
                shift -= 4;
            }
        }
        else
        {
            sticky |= d != 0;
            if (!fraction)
            {
                shift += 4;
            }
        }
    }

    /// <summary>C strtol(…, 0)（MSVC，long 为 32 位）：可选正负号；0x 前缀十六进制、0 前缀八进制；越界取 long 边界；无数可读时为 0、结束位置回到起点。</summary>
    internal static int StrToL(string s, int from, out int end)
    {
        int i = from;
        char C(int k) => k < s.Length ? s[k] : '\0';
        while (C(i) is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
        {
            i++;
        }

        bool neg = false;
        if (C(i) is '+' or '-')
        {
            neg = C(i) == '-';
            i++;
        }

        int radix = 10;
        if (C(i) == '0' && C(i + 1) is 'x' or 'X' && IsHex(C(i + 2)))
        {
            radix = 16;
            i += 2;
        }
        else if (C(i) == '0')
        {
            radix = 8;
        }

        long acc = 0;
        bool over = false;
        int start = i;
        while (true)
        {
            int d = radix == 16 && IsHex(C(i)) ? Convert.ToInt32(C(i).ToString(), 16)
                : char.IsAsciiDigit(C(i)) && C(i) - '0' < radix ? C(i) - '0' : -1;
            if (d < 0)
            {
                break;
            }

            acc = (acc * radix) + d;
            if (acc > 2147483648L)
            {
                over = true;
                acc = 2147483648L;
            }

            i++;
        }

        if (i == start)
        {
            end = from;
            return 0;
        }

        end = i;
        if (over || (!neg && acc > int.MaxValue))
        {
            return neg ? int.MinValue : int.MaxValue;
        }

        return neg ? (int)-acc : (int)acc;
    }
}
