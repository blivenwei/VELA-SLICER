using System;

namespace SlicerNet.Core.Mdl.Zip;

/// <summary>zip 条目名 / OPC 部件名的校验与折叠。</summary>
public static class PartNames
{
    /// <summary>
    /// 条目名（zip 中不带前导 <c>/</c>）是否合法：段非空；无 <c>.</c>、<c>..</c> 段；段不以 <c>.</c> 结尾；
    /// 无反斜杠、盘符、<c>%2F</c>/<c>%5C</c>（不区分大小写）、NUL 与控制字符。目录条目去掉末尾 <c>/</c> 后同样校验。
    /// </summary>
    public static bool IsValidZipName(string name, bool isDirectory)
    {
        ArgumentNullException.ThrowIfNull(name);
        ReadOnlySpan<char> s = name;
        if (isDirectory)
        {
            s = s[..^1];
        }

        if (s.Length == 0)
        {
            return false;
        }

        if (s.Length >= 2 && s[1] == ':' && IsAsciiLetter(s[0]))
        {
            return false;
        }

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20 || c == 0x7F || c == '\\')
            {
                return false;
            }

            if (c == '%' && i + 2 < s.Length && s[i + 1] == '2' && (s[i + 2] | 0x20) == 'f')
            {
                return false;
            }

            if (c == '%' && i + 2 < s.Length && s[i + 1] == '5' && (s[i + 2] | 0x20) == 'c')
            {
                return false;
            }
        }

        foreach (Range r in s.Split('/'))
        {
            ReadOnlySpan<char> seg = s[r];
            if (seg.Length == 0 || seg[^1] == '.')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>ASCII 大写字母转小写，其余不变。</summary>
    public static string FoldAscii(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return string.Create(name.Length, name, static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                char c = src[i];
                dst[i] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            }
        });
    }

    private static bool IsAsciiLetter(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');
}
