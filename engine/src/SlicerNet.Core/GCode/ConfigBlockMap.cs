using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 配置块中耗材映射行的解析与核对。P8 写完配置块后的自查、P9 与独立运行的复核都只用这里的 <see cref="Parse"/>。
/// </summary>
internal static class ConfigBlockMap
{
    internal const string Key = "filament_map";

    private static readonly byte[] LinePrefix = "; filament_map = "u8.ToArray();

    /// <summary>
    /// 严格文法：逗号分隔，每个元素为十进制正整数（不以 0 开头），不允许空白、空元素、符号。元素个数 ≠ <paramref name="filamentCount"/>、头号 &lt; 1 或 &gt; <paramref name="headCount"/> 时返回 null。
    /// 能解析时返回从 0 起的 <see cref="ToolId"/> 映射（头号 − 1）。缺键由调用方先判。
    /// </summary>
    internal static FilamentMap? Parse(string valueText, int filamentCount, int headCount)
    {
        ArgumentNullException.ThrowIfNull(valueText);
        if (filamentCount < 1 || headCount < 1)
        {
            return null;
        }

        string[] parts = valueText.Split(',');
        if (parts.Length != filamentCount)
        {
            return null;
        }

        var tools = new ToolId[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string e = parts[i];
            if (e.Length == 0 || e.Length > 9 || e[0] == '0')
            {
                return null;
            }

            int h = 0;
            foreach (char c in e)
            {
                if (c < '0' || c > '9')
                {
                    return null;
                }

                h = (h * 10) + (c - '0');
            }

            if (h > headCount)
            {
                return null;
            }

            tools[i] = new ToolId(h - 1);
        }

        return new FilamentMap(tools, headCount);
    }

    /// <summary>两份映射逐元素相同（元素个数也相同）。</summary>
    internal static bool SameAs(FilamentMap a, FilamentMap b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int f = 0; f < a.Count; f++)
        {
            if (a.ToolOf(new FilamentId(f)) != b.ToolOf(new FilamentId(f)))
            {
                return false;
            }
        }

        return true;
    }

    internal static string? FindInTrailer(GcStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string? found = null;
        foreach (GcStreamLine line in stream.Lines)
        {
            if (line.Section != StreamSection.Trailer || !line.Text.StartsWith(LinePrefix))
            {
                continue;
            }

            if (found is not null)
            {
                throw new InvalidOperationException("config block has more than one filament_map line");
            }

            found = System.Text.Encoding.UTF8.GetString(line.Text[LinePrefix.Length..]);
        }

        return found;
    }

    /// <summary>P8 自查：解析**写进配置块的文本**并与生效映射比较，不比较生成文本时用的变量。缺键：只用 1 种耗材时放过，否则内部错误；有键但不可解析或与生效映射不同：内部错误（不写出）。</summary>
    internal static void AssertWritten(GcStream stream, FilamentMap effective, int headCount, int usedFilamentCount)
    {
        ArgumentNullException.ThrowIfNull(effective);
        string? text = FindInTrailer(stream);
        if (text is null)
        {
            if (usedFilamentCount >= 2)
            {
                throw new InvalidOperationException("config block has no filament_map line but the job uses " + usedFilamentCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + " filaments");
            }

            return;
        }

        FilamentMap written = Parse(text, effective.Count, headCount)
            ?? throw new InvalidOperationException("config block filament_map '" + text + "' does not parse");
        if (!SameAs(written, effective))
        {
            throw new InvalidOperationException("config block filament_map '" + text + "' differs from the effective map used for slicing");
        }
    }
}
