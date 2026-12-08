using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>手绘 brim 耳朵点条目 <c>Metadata/brim_ear_points.txt</c>。首行可为 <c>brim_points_format_version=V</c>；其后每行 <c>object_id=N|x y z r x y
/// z r …</c>（N 从 1 起；x y z 为物体坐标 mm，r 为耳朵半径 mm）。只认第 0 版。〔Lix：<c>bbs_3mf.cpp</c>〕</summary>
internal static class BrimEarPoints
{
    internal const string EntryName = "metadata/brim_ear_points.txt";

    private const string VersionKey = "brim_points_format_version=";

    /// <summary>
    /// 读条目，返回按物体序号（0 起）的点表。照原版丢弃的行（分段不对、id 为 0、id 重复）跳过，其余行照常读〔Lix：<c>bbs_3mf.cpp</c> add_error 后 continue〕；
    /// 版本号读不成整数时整条目不读（原版 std::stoi 抛异常）；id 对不上任何物体的行不生效（同原版按物体序号查找）。
    /// </summary>
    internal static Dictionary<int, BrimPoint[]> Read(Stream entry, int objectCount)
    {
        var byObject = new Dictionary<int, BrimPoint[]>();
        string text;
        try
        {
            using var reader = new StreamReader(entry, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            return byObject;
        }

        if (text.Length == 0)
        {
            return byObject;
        }

        if (text[^1] == '\n')
        {
            text = text[..^1];
        }

        string[] objects = text.Split('\n');
        int first = 0;
        int version = 0;
        if (objects[0].Contains(VersionKey, StringComparison.Ordinal))
        {
            string rest = objects[0].Length > VersionKey.Length ? objects[0][VersionKey.Length..] : string.Empty;
            if (!TryStoi(rest, out version))
            {
                return byObject;
            }

            first = 1;
        }

        var seen = new HashSet<int>();
        for (int i = first; i < objects.Length; i++)
        {
            string[] objectData = objects[i].Split('|');
            if (objectData.Length != 2)
            {
                continue;
            }

            string[] objectDataId = objectData[0].Split('=');
            if (objectDataId.Length != 2)
            {
                continue;
            }

            int objectId = (int)Atol(objectDataId[1]);
            if (objectId == 0 || !seen.Add(objectId))
            {
                continue;
            }

            string[] values = objectData[1].Split(' ');
            var points = new List<BrimPoint>();
            if (version == 0)
            {
                // 〔Lix〕：四个一组 (float)atof；原版不查个数（不足四个时越界读），本实现不读末尾不足四个的一组。
                for (int k = 0; k + 3 < values.Length; k += 4)
                {
                    points.Add(new BrimPoint((float)Atof(values[k]), (float)Atof(values[k + 1]), (float)Atof(values[k + 2]), (float)Atof(values[k + 3])));
                }
            }

            if (points.Count > 0 && objectId >= 1 && objectId <= objectCount)
            {
                byObject[objectId - 1] = [.. points];
            }
        }

        return byObject;
    }

    /// <summary>C 的 atof：跳过前导空白，取最长的十进制浮点前缀，没有时为 0。</summary>
    internal static double Atof(string s)
    {
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }

        int start = i;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            i++;
        }

        int digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
            digits++;
        }

        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
                digits++;
            }
        }

        if (digits == 0)
        {
            return 0;
        }

        int end = i;
        if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
        {
            int j = i + 1;
            if (j < s.Length && (s[j] == '+' || s[j] == '-'))
            {
                j++;
            }

            int expDigits = 0;
            while (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                j++;
                expDigits++;
            }

            if (expDigits > 0)
            {
                end = j;
            }
        }

        return double.TryParse(s.AsSpan(start, end - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
    }

    /// <summary>C 的 atol（atoi）：跳过前导空白，可带符号的十进制数字前缀，没有时为 0（超出 int 范围时按 0 处理）。</summary>
    private static long Atol(string s)
    {
        return TryStoi(s, out int v) ? v : 0;
    }

    /// <summary>std::stoi：跳过前导空白，可带符号的十进制数字前缀；没有数字或超出 int 范围时失败。</summary>
    private static bool TryStoi(string s, out int value)
    {
        value = 0;
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }

        int start = i;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            i++;
        }

        int digitStart = i;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
        }

        return i > digitStart && int.TryParse(s.AsSpan(start, i - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }
}
