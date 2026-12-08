using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 小面积流量补偿的区域门〔照 Lix GCode.cpp _needSAFC〕：区域开关 <c>small_area_infill_flow_compensation</c>，
/// 以及该区域 <c>bottom_surface_pattern</c>、<c>internal_solid_infill_pattern</c>、<c>top_surface_pattern</c> 是否为 rectilinear、
/// alignedrectilinear、monotonic、monotonicline 之一（旧写法 <c>zig-zag</c> 原版读入时改为 rectilinear〔照 Lix PrintConfig.cpp〕）。
/// </summary>
internal readonly record struct SmallAreaFlowGate(bool On, bool Bottom, bool Solid, bool Top)
{
    private static readonly string[] Patterns = ["rectilinear", "zig-zag", "alignedrectilinear", "monotonic", "monotonicline"];

    public static bool Supported(string pattern) => Array.IndexOf(Patterns, pattern.Trim()) >= 0;
}

/// <summary>
/// 小面积流量补偿〔照 Lix SmallAreaInfillFlowCompensator.cpp〕：
/// 按每段长度 L 取 PCHIP 插值系数，L = 0 或 L 大于表中最大长度时为 1。
/// </summary>
internal sealed class SmallAreaFlowCompensator
{
    private readonly PchipInterpolator _model;
    private readonly double _maxLength;

    private SmallAreaFlowCompensator(PchipInterpolator model, double maxLength)
    {
        _model = model;
        _maxLength = maxLength;
    }

    /// <summary>
    /// 解析模型（字符串向量的各元素，已去引号、还原转义）〔照 Lix SmallAreaInfillFlowCompensator.cpp〕；校验不过时 <paramref name="error"/> 为原因、返回 null。
    /// 原版各项校验之外加收窄：首点系数 ≥ 0、其余系数在 (0, 1]。
    /// </summary>
    public static SmallAreaFlowCompensator? Parse(IReadOnlyList<string> lines, out string? error)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var eLengths = new List<double>();
        var flowComps = new List<double>();
        foreach (string line in lines)
        {
            // std::getline(iss, value_str, ',')：一个字符都没取到（连分隔符也没有）时失败。
            if (line.Length == 0)
            {
                continue;
            }

            int comma = line.IndexOf(',', StringComparison.Ordinal);
            string first = (comma < 0 ? line : line[..comma]).Trim(RegexSpace);
            if (first.Length == 0)
            {
                continue;
            }

            if (!Stod(first, out double eLength))
            {
                error = "error parsing data point in small area infill compensation model: " + line;
                return null;
            }

            // 第二段：分隔符之后没有任何字符时 getline 失败，该元素不加入。
            if (comma < 0 || comma + 1 >= line.Length)
            {
                continue;
            }

            int next = line.IndexOf(',', comma + 1);
            string second = next < 0 ? line[(comma + 1)..] : line[(comma + 1)..next];
            if (!Stod(second, out double flowComp))
            {
                error = "error parsing data point in small area infill compensation model: " + line;
                return null;
            }

            eLengths.Add(eLength);
            flowComps.Add(flowComp);
        }

        for (int i = 0; i < eLengths.Count; i++)
        {
            if (i == 0)
            {
                if (!NearlyEqual(eLengths[i], 0.0))
                {
                    error = "first extrusion length for small area infill compensation model must be 0";
                    return null;
                }
            }
            else
            {
                if (NearlyEqual(eLengths[i], 0.0))
                {
                    error = "only the first extrusion length for small area infill compensation model can be 0";
                    return null;
                }

                if (eLengths[i] <= eLengths[i - 1])
                {
                    error = "extrusion lengths for subsequent points must be increasing";
                    return null;
                }
            }
        }

        for (int i = 1; i < flowComps.Count; i++)
        {
            if (flowComps[i] <= flowComps[i - 1])
            {
                error = "flow compensation factors must strictly increase with extrusion length";
                return null;
            }
        }

        if (flowComps.Count > 0 && !NearlyEqual(flowComps[^1], 1.0))
        {
            error = "final compensation factor for small area infill flow compensation model must be 1.0";
            return null;
        }

        if (eLengths.Count < 2)
        {
            error = "small area infill compensation model must contain at least two points";
            return null;
        }

        // 收窄（红线方向）：首点系数 ≥ 0、其余在 (0, 1]，L > 0 时系数恒 > 0，不出零或负的挤出量（原版接受）。
        if (!(flowComps[0] >= 0) || !(flowComps[1] > 0) || !(flowComps[^1] <= 1))
        {
            error = "the first compensation factor must be at least 0 and the others in (0, 1] (K-FIL3-02)";
            return null;
        }

        error = null;
        return new SmallAreaFlowCompensator(new PchipInterpolator(eLengths, flowComps), eLengths[^1]);
    }

    /// <summary>
    /// 段长 <paramref name="lengthMm"/> 的系数〔<c>flow_comp_model</c>〕：L = 0 或 L 大于表中最大长度时为 1，否则为插值。
    /// </summary>
    public double Factor(double lengthMm) => lengthMm == 0 || lengthMm > _maxLength ? 1.0 : _model.Interpolate(lengthMm);

    /// <summary>
    /// 一段挤出的补偿系数（<c>_needSAFC</c> 与 <c>modify_flow</c>）：补偿器存在且区域开关为 1；第一层且底面图案合格、或内部实心 / 顶面各自图案合格；
    /// 角色为内部实心、顶面、底面之一。否则为 1。<paramref name="firstLayer"/> 为物理第一层（输出层号 0）。
    /// </summary>
    public static double FactorFor(WriterSettings s, ExtrusionRole role, bool firstLayer, double lengthMm)
    {
        if (s.SmallAreaFlow is not { } c || !s.SmallAreaFlowGate.On)
        {
            return 1.0;
        }

        SmallAreaFlowGate g = s.SmallAreaFlowGate;
        bool need = (firstLayer && g.Bottom) || (role == ExtrusionRole.InternalSolidInfill && g.Solid) || (role == ExtrusionRole.TopSurface && g.Top);
        return need && role is ExtrusionRole.InternalSolidInfill or ExtrusionRole.TopSurface or ExtrusionRole.BottomSurface ? c.Factor(lengthMm) : 1.0;
    }

    /// <summary>
    /// 被改动的段的注释后缀〔照 Lix GCode.cpp：<c>gcode_comments</c> 且原 dE &gt; 0 且新旧不等〕；
    /// 写出器按段的行尾说明用（<c>GcodeWriter.SmallAreaFlowComment</c>）。
    /// </summary>
    public static string CommentSuffix(double oldE, double lengthMm) =>
        string.Format(CultureInfo.InvariantCulture, " | Old Flow Value: {0:F5} Length: {1:F5}", oldE, lengthMm);

    /// <summary>C++ <c>std::regex("^\\s+|\\s+$")</c> 的空白（ECMAScript <c>\s</c> 的 ASCII 部分）。</summary>
    private static readonly char[] RegexSpace = [' ', '\t', '\n', '\v', '\f', '\r'];

    /// <summary>
    /// <c>std::stod</c>（<c>strtod</c>）：跳过前导空白，读最长的数值前缀（十进制、<c>0x</c> 十六进制、<c>inf</c> / <c>infinity</c> / <c>nan</c>，不分大小写；尾随字符不管）。
    /// 没有可读的数，或结果溢出 / 下溢（<c>ERANGE</c>，含非规格化数；<c>stod</c> 此时抛 <c>out_of_range</c>）时失败。
    /// </summary>
    private static bool Stod(string s, out double value)
    {
        value = 0;
        int i = 0;
        while (i < s.Length && Array.IndexOf(RegexSpace, s[i]) >= 0)
        {
            i++;
        }

        bool negative = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            negative = s[i] == '-';
            i++;
        }

        ReadOnlySpan<char> rest = s.AsSpan(i);
        if (rest.StartsWith("inf", StringComparison.OrdinalIgnoreCase))
        {
            value = negative ? double.NegativeInfinity : double.PositiveInfinity;
            return true;
        }

        if (rest.StartsWith("nan", StringComparison.OrdinalIgnoreCase))
        {
            value = double.NaN;
            return true;
        }

        bool nonZero;
        if (rest.Length >= 3 && rest[0] == '0' && (rest[1] == 'x' || rest[1] == 'X') && (char.IsAsciiHexDigit(rest[2]) || (rest[2] == '.' && rest.Length >= 4 && char.IsAsciiHexDigit(rest[3]))))
        {
            value = HexPrefix(rest[2..], out nonZero);
        }
        else
        {
            int start = i;
            int digits = 0;
            nonZero = false;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                nonZero |= s[i] != '0';
                i++;
                digits++;
            }

            if (i < s.Length && s[i] == '.')
            {
                i++;
                while (i < s.Length && char.IsAsciiDigit(s[i]))
                {
                    nonZero |= s[i] != '0';
                    i++;
                    digits++;
                }
            }

            if (digits == 0)
            {
                return false;
            }

            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                int j = i + 1;
                if (j < s.Length && (s[j] == '+' || s[j] == '-'))
                {
                    j++;
                }

                int expStart = j;
                while (j < s.Length && char.IsAsciiDigit(s[j]))
                {
                    j++;
                }

                if (j > expStart)
                {
                    i = j;
                }
            }

            value = double.Parse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        value = negative ? -value : value;
        double magnitude = Math.Abs(value);
        return !double.IsInfinity(value) && !(nonZero && magnitude < MinNormal);
    }

    private const double MinNormal = 2.2250738585072014E-308;

    private static double HexPrefix(ReadOnlySpan<char> s, out bool nonZero)
    {
        double mantissa = 0;
        int exp2 = 0;
        int i = 0;
        nonZero = false;
        while (i < s.Length && char.IsAsciiHexDigit(s[i]))
        {
            int d = Convert.ToInt32(s[i].ToString(), 16);
            nonZero |= d != 0;
            mantissa = (mantissa * 16) + d;
            i++;
        }

        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiHexDigit(s[i]))
            {
                int d = Convert.ToInt32(s[i].ToString(), 16);
                nonZero |= d != 0;
                mantissa = (mantissa * 16) + d;
                exp2 -= 4;
                i++;
            }
        }

        if (i < s.Length && (s[i] == 'p' || s[i] == 'P'))
        {
            int j = i + 1;
            bool negativeExp = false;
            if (j < s.Length && (s[j] == '+' || s[j] == '-'))
            {
                negativeExp = s[j] == '-';
                j++;
            }

            int expStart = j;
            int e = 0;
            while (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                e = Math.Min(e * 10 + (s[j] - '0'), 100_000);
                j++;
            }

            if (j > expStart)
            {
                exp2 += negativeExp ? -e : e;
            }
        }

        return Math.ScaleB(mantissa, exp2);
    }

    private static bool NearlyEqual(double a, double b) => Math.BitDecrement(a) <= b && Math.BitIncrement(a) >= b;
}
