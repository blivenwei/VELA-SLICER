using System;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 对象标签名的唯一定义，写出器（<see cref="FileFrame.ExcludeName"/>、片段注释）与验收工具共用，不另抄字符集。对象名部分：<see cref="Sanitize"/> 的结果，每个码位满足 <see cref="FileFrame.IsKept"/>
/// （ASCII 为 <c>[A-Za-z0-9_.-]</c>；非 ASCII 照官方 2.4.1 保留，控制、格式、空白 / 分隔符、孤立代理项与 Python 大写展开字符除外），可以为空。
/// <c>NAME</c> = <c>{名}_id_{i}_copy_{c}</c>；名为空时照原版第二次 <c>sanitize_instance_name</c> 去掉开头的 <c>_</c>，得 <c>id_{i}_copy_{c}</c>
/// 〔照 Snapmaker-Orca 2.4.1 GCode.cpp get_instance_name〕。<c>{i}</c>、<c>{c}</c> 为不带前导零的十进制数。
/// </summary>
public static class ObjectLabelNames
{
    /// <summary>对象名部分（同 <c>; printing object {名}</c> 注释中的名字）。</summary>
    public static string Sanitize(string objectName) => FileFrame.ExcludeObjectName(objectName);

    /// <summary><c>NAME</c> 的值：<paramref name="sanitizedName"/> 必须是 <see cref="Sanitize"/> 的结果。</summary>
    public static string Label(string sanitizedName, int objectIndex, int instanceIndex)
    {
        ArgumentNullException.ThrowIfNull(sanitizedName);
        string suffix = "id_" + objectIndex.ToString(CultureInfo.InvariantCulture) + "_copy_" + instanceIndex.ToString(CultureInfo.InvariantCulture);
        return sanitizedName.Length == 0 ? suffix : sanitizedName + "_" + suffix;
    }

    /// <summary><paramref name="name"/> 是否可能是 <see cref="Sanitize"/> 的结果（空串可以）：每个码位都满足 <see cref="FileFrame.IsKept"/>，没有孤立代理项。</summary>
    public static bool IsWritableName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        int i = 0;
        while (i < name.Length)
        {
            if (Rune.DecodeFromUtf16(name.AsSpan(i), out Rune r, out int used) != OperationStatus.Done || !FileFrame.IsKept(r))
            {
                return false;
            }

            i += used;
        }

        return true;
    }

    /// <summary>
    /// <paramref name="label"/> 是否可能是 <see cref="Label"/> 的结果：从右端读出 <c>_copy_{c}</c> 与 <c>id_{i}</c>，其前要么为空，要么是
    /// 非空的可写名字加 <c>_</c>。成功时给出名字部分与两个序号。
    /// </summary>
    public static bool TryParseLabel(string label, out string sanitizedName, out int objectIndex, out int instanceIndex)
    {
        ArgumentNullException.ThrowIfNull(label);
        sanitizedName = string.Empty;
        objectIndex = instanceIndex = -1;
        int copy = label.LastIndexOf("_copy_", StringComparison.Ordinal);
        if (copy < 0 || !TryIndex(label.AsSpan(copy + 6), out instanceIndex))
        {
            return false;
        }

        string head = label[..copy];
        int id = head.LastIndexOf("id_", StringComparison.Ordinal);
        if (id < 0 || !TryIndex(head.AsSpan(id + 3), out objectIndex))
        {
            return false;
        }

        if (id == 0)
        {
            return true;
        }

        if (id < 2 || head[id - 1] != '_')
        {
            return false;
        }

        sanitizedName = head[..(id - 1)];
        return IsWritableName(sanitizedName);
    }

    /// <summary>不带前导零的十进制数（写出器按 <see cref="int.ToString(IFormatProvider)"/> 写）。</summary>
    private static bool TryIndex(ReadOnlySpan<char> s, out int value)
    {
        value = -1;
        if (s.Length == 0 || s.Length > 9 || (s.Length > 1 && s[0] == '0'))
        {
            return false;
        }

        foreach (char c in s)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        value = int.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture);
        return true;
    }
}
