using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Macro;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 最远点延时摄影行内拍照的模板运动：行内拍照插在挤出路径中间、不回抽、不出对象片段，
/// 展开后的模板含带 X 或 Y 的 <c>G0</c> / <c>G1</c> / <c>G2</c> / <c>G3</c> 时为 R2 安全拒绝 <c>TIMELAPSE_INLINE_MOTION</c>（<c>E-SAFETY-REJECT</c>，退出码 3，不回退）；
/// 模板展开不出时按命中处理。原版照写（下一条挤出带料从模板终点直线回到路径上）〔照 Lix GCode.cpp〕。原地拍照的模板照常放行。
/// </summary>
internal static class TimelapseInlineCheck
{
    public const string Code = "TIMELAPSE_INLINE_MOTION";

    private static readonly SearchValues<char> Xy = SearchValues.Create("XxYy");
    private static readonly SearchValues<char> Xyz = SearchValues.Create("XxYyZz");

    /// <summary>
    /// 展开后的文本中第一条不能证明喷嘴留在原处的行（原文，去掉注释与首尾空白）；没有时为 null。从宽判定（宁拒勿漏）。
    /// 每行取 <c>;</c> 之前、去掉行首空格 / 制表符与可选的行号字 <c>N</c>{数字}，然后：
    /// <list type="bullet">
    /// <item><c>G</c> / <c>g</c> 加数字（其后不必空格，<c>G1X0Y0</c> 照算；<c>G01</c> = <c>G1</c>）：<c>G0</c> / <c>G1</c> 带 X / Y 命中（只带 Z、E、F 的放行，Z 由写出器另判）；
    /// <c>G2</c> / <c>G3</c>（只带 I / J 时固件走整圆）、<c>G28</c>、<c>G91</c> 一律命中；<c>G92</c> 带 X / Y / Z 或不带 E（裸 <c>G92</c> 全轴清零）命中，只带 E 放行；
    /// <c>G90</c>、<c>G21</c> 放行；其余 G 码在不动轴清单内放行、否则命中。</item>
    /// <item><c>T</c> 类命令（换刀）与 <c>M82</c>（之后的挤出按绝对 E）命中；<c>M83</c> 放行。</item>
    /// <item>其余 M 码与扩展命令（固件宏）：在不动轴清单内放行（<c>TIMELAPSE_TAKE_FRAME</c> 在内：U1 固件只发一次拍照请求、不动轴〔u1-klipper klippy/extras/timelapse.py〕），
    /// 否则命中（固件里有会动轴的宏，如 <c>M600</c>、<c>SHAKE_Z</c>、<c>SENSORLESS_HOME_X</c>〔u1-klipper lava 配置〕）。</item>
    /// </list>
    /// </summary>
    public static string? FirstUnsafeLine(string expanded)
    {
        ArgumentNullException.ThrowIfNull(expanded);
        foreach (Range r in expanded.AsSpan().SplitAny('\n', '\r'))
        {
            ReadOnlySpan<char> line = expanded.AsSpan()[r];
            int semicolon = line.IndexOf(';');
            if (semicolon >= 0)
            {
                line = line[..semicolon];
            }

            line = line.Trim(" \t");
            ReadOnlySpan<char> rest = line;
            if (rest.Length > 1 && rest[0] is 'N' or 'n' && char.IsAsciiDigit(rest[1]))
            {
                int k = 1;
                while (k < rest.Length && char.IsAsciiDigit(rest[k]))
                {
                    k++;
                }

                rest = rest[k..].TrimStart(" \t");
            }

            if (rest.IsEmpty)
            {
                continue;
            }

            if (!Safe(rest))
            {
                return line.ToString();
            }
        }

        return null;
    }

    private static bool Safe(ReadOnlySpan<char> rest)
    {
        if (rest[0] is 'G' or 'g' && rest.Length > 1 && char.IsAsciiDigit(rest[1]))
        {
            int d = 1;
            while (d < rest.Length && char.IsAsciiDigit(rest[d]))
            {
                d++;
            }

            if (!int.TryParse(rest[1..d], NumberStyles.None, CultureInfo.InvariantCulture, out int code))
            {
                return false;
            }

            ReadOnlySpan<char> args = rest[d..];
            return code switch
            {
                0 or 1 => args.IndexOfAny(Xy) < 0,
                2 or 3 or 28 or 91 => false,
                92 => args.IndexOfAny(Xyz) < 0 && args.IndexOfAny('E', 'e') >= 0,
                90 or 21 => true,
                _ => args.IsEmpty || args[0] is ' ' or '\t' ? CommandScan.IsNonMoving("G" + code.ToString(CultureInfo.InvariantCulture)) : false,
            };
        }

        int space = rest.IndexOfAny(' ', '\t');
        string word = (space < 0 ? rest : rest[..space]).ToString();
        if (word[0] is 'T' or 't' && (word.Length == 1 || IsDigits(word.AsSpan(1))))
        {
            return false;
        }

        if (string.Equals(word, "M82", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(word, "M83", StringComparison.OrdinalIgnoreCase) || CommandScan.IsNonMoving(word);
    }

    private static bool IsDigits(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    public const long ZToleranceNm = 1000;

    public static SupportReason ZReason(string templateKey, long? exitZ, long entryZ)
    {
        string entry = Um(entryZ);
        string value = exitZ is long e ? "Z" + Um(e) + "um < Z" + entry + "um" : "Z? (entry Z" + entry + "um)";
        return Reason(templateKey, value);

        static string Um(long nm) => (nm / 1000).ToString(CultureInfo.InvariantCulture);
    }

    public static SupportReason Reason(string templateKey, string? line)
    {
        bool unexpanded = line is null;
        return SupportReason.Of("config", templateKey, line ?? string.Empty, unexpanded ? Code + ".unexpanded" : Code) with
        {
            Hint = SafetyHints.Build(SafetyHints.TimelapseInlineMotion, new Dictionary<string, string>()),
        };
    }
}
