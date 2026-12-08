using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 层高曲线条目 <c>Metadata/layer_heights_profile.txt</c>。
/// 首行可为 <c>layer_heights_profile_format_version=V</c>（V ≥ 2 时键为 3MF 对象 id，否则为物体序号，从 1 起）；其后每行 <c>object_id=N|z0;h0;z1;h1;…</c>（mm）。
/// 〔Lix：<c>bbs_3mf.cpp</c>〕
/// </summary>
internal static class LayerHeightsProfile
{
    internal const string EntryName = "metadata/layer_heights_profile.txt";

    private const string VersionKey = "layer_heights_profile_format_version=";
    private const string IdKey = "object_id";
    private const int ObjectIdVersion = 2;

    /// <summary>读出的曲线（按物体序号，0 起；nm，(z, h) 平铺）与不能使用的数据（按出现顺序）。</summary>
    internal sealed record Result(Dictionary<int, long[]> ByObject, List<string> Unusable);

    /// <summary>
    /// 读条目。原版丢弃并照常导入的行（分段不对、id 不是正整数、id 重复、数值个数小于 6 或为奇数），数值不是十进制长度，
    /// 以及首点 z 不为 0、z 递减、h 小于 0.01 mm 的曲线（硬件安全），都记为不能使用，不出曲线：该物体按无曲线切。
    /// id 对不上任何物体的行不生效（同原版）。
    /// </summary>
    internal static Result Read(Stream entry, IReadOnlyList<ModelObject> objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var byObject = new Dictionary<int, long[]>();
        var unusable = new List<string>();
        string text;
        try
        {
            using var reader = new StreamReader(entry, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            unusable.Add("not UTF-8");
            return new Result(byObject, unusable);
        }

        if (text.Length == 0)
        {
            return new Result(byObject, unusable);
        }

        if (text[^1] == '\n')
        {
            text = text[..^1];
        }

        string[] lines = text.Split('\n');
        int first = 0;
        bool byObjectId = false;
        if (lines[0].StartsWith(VersionKey, StringComparison.Ordinal))
        {
            if (!int.TryParse(lines[0].AsSpan(VersionKey.Length), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int version))
            {
                unusable.Add("line 1: format version is not an integer");
                return new Result(byObject, unusable);
            }

            byObjectId = version >= ObjectIdVersion;
            first = 1;
        }

        var seen = new HashSet<int>();
        for (int i = first; i < lines.Length; i++)
        {
            string where = "line " + (i + 1).ToString(CultureInfo.InvariantCulture) + ": ";
            string[] halves = lines[i].Split('|');
            string[] key = halves[0].Split('=');
            if (halves.Length != 2 || key.Length != 2 || key[0] != IdKey || !StNumber.TryParseIndex(key[1], out int id, out _) || id < 1)
            {
                unusable.Add(where + "not object_id=N|profile with N a positive integer");
                continue;
            }

            if (!seen.Add(id))
            {
                unusable.Add(where + "object_id " + key[1] + " appears twice");
                continue;
            }

            if (ParseProfile(halves[1], out string? why) is not long[] profile)
            {
                unusable.Add(where + why);
                continue;
            }

            if (ObjectIndex(objects, id, byObjectId) is int index)
            {
                byObject[index] = profile;
            }
        }

        return new Result(byObject, unusable);
    }

    private static long[]? ParseProfile(string text, out string? why)
    {
        string[] values = text.Split(';');
        if (values.Length < 6 || (values.Length & 1) != 0)
        {
            why = "a profile needs an even number of at least 6 values";
            return null;
        }

        var profile = new long[values.Length];
        for (int k = 0; k < values.Length; k++)
        {
            ConversionResult c;
            try
            {
                c = LengthConversion.ParseMm(values[k], "layer_heights_profile");
            }
            catch (FormatException)
            {
                why = "value " + (k + 1).ToString(CultureInfo.InvariantCulture) + " is not a decimal length";
                return null;
            }

            if (!c.IsOk)
            {
                why = "value " + (k + 1).ToString(CultureInfo.InvariantCulture) + " is out of range";
                return null;
            }

            profile[k] = c.Value;
        }

        // 硬件安全与可终止性：首点 z > 0 时原版外推，层高可趋于 0 或为负；h 过小时层数暴涨。
        if (profile[0] != 0)
        {
            why = "the first point is not at z = 0";
            return null;
        }

        for (int k = 0; k < profile.Length; k += 2)
        {
            if (k > 0 && profile[k] < profile[k - 2])
            {
                why = "z decreases at point " + (k / 2 + 1).ToString(CultureInfo.InvariantCulture);
                return null;
            }

            if (profile[k + 1] < Slicing.ObjectLayering.MinLayerNm)
            {
                why = "layer height below 0.01 mm at point " + (k / 2 + 1).ToString(CultureInfo.InvariantCulture);
                return null;
            }
        }

        why = null;
        return profile;
    }

    // 第 2 版起键为构建项引用的 3MF 对象 id，否则为物体序号（从 1 起，与高度范围条目相同）〔Lix bbs_3mf.cpp〕。
    // 不同模型部件中的对象可以同号：原版按（部件路径，id）的次序把曲线给第一个，本实现给物体次序中的第一个。
    private static int? ObjectIndex(IReadOnlyList<ModelObject> objects, int id, bool byObjectId)
    {
        if (!byObjectId)
        {
            return id <= objects.Count ? id - 1 : null;
        }

        for (int o = 0; o < objects.Count; o++)
        {
            if (StNumber.TryParseIndex(objects[o].Id, out int oid, out _) && oid == id)
            {
                return o;
            }
        }

        return null;
    }
}
