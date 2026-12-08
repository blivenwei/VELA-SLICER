using System;
using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>写出器共用的文本工具：XML 转义与数值记号。</summary>
public static class XmlText
{
    private static readonly SearchValues<char> Special = SearchValues.Create("&<>\"'\t\n\r");

    /// <summary>属性值 / 文本转义：<c>&amp; &lt; &gt; " '</c> 用实体，制表与换行用字符引用（属性值规范化不吃掉它们）〔Lix bbs_3mf.cpp：配置值按 XML 属性转义，含制表符〕。</summary>
    public static string Escape(string s)
    {
        // XML 1.0 不许的字符（如 Unix 文件名里的 U+0001）连字符引用也写不成：抛 XmlException，写出器整次失败、不发布坏文件。
        System.Xml.XmlConvert.VerifyXmlChars(s);
        if (s.AsSpan().IndexOfAny(Special) < 0)
        {
            return s;
        }

        var sb = new StringBuilder(s.Length + 16);
        foreach (char c in s)
        {
            string? entity = c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&apos;",
                '\t' => "&#x9;",
                '\n' => "&#xA;",
                '\r' => "&#xD;",
                _ => null,
            };
            if (entity is null)
            {
                sb.Append(c);
            }
            else
            {
                sb.Append(entity);
            }
        }

        return sb.ToString();
    }

    /// <summary>binary64 的往返记号：15–17 位中最少能往返的有效数字的定点写法，读回得到同一个值；|v| ≥ 2^53 时按整数精确写出。非有限值不得写入。</summary>
    public static string Number(double v)
    {
        if (!double.IsFinite(v))
        {
            throw new ArgumentOutOfRangeException(nameof(v), "non-finite value cannot be written to 3MF");
        }

        if (Math.Abs(v) >= 9007199254740992.0)
        {
            return new BigInteger(v).ToString(CultureInfo.InvariantCulture);
        }

        // 取能读回同一值的最少位数（15、16、17 依次试；17 位恒能往返）。
        Span<byte> buf = stackalloc byte[NumberFormatter.MaxSignificantLength];
        for (int digits = 15; ; digits++)
        {
            int n = NumberFormatter.FormatSignificant(v, digits, buf);
            if (digits == 17 || double.Parse(buf[..n], NumberStyles.Float, CultureInfo.InvariantCulture) == v)
            {
                return Encoding.ASCII.GetString(buf[..n]);
            }
        }
    }

    public static string Number(long v) => v.ToString(CultureInfo.InvariantCulture);

    public static string Number(ulong v) => v.ToString(CultureInfo.InvariantCulture);

    public static string Number(int v) => v.ToString(CultureInfo.InvariantCulture);
}
