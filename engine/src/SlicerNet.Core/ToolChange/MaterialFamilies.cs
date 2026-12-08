using System;

namespace SlicerNet.Core.ToolChange;

/// <summary>暂行材料族注册表（`interim-1`；原件到位后以原件为准）。供软料塔路径限速与异材高塔判定使用。</summary>
internal static class MaterialFamilies
{
    /// <summary>注册表版本（作业数据 <c>material_families_version</c>）。</summary>
    public const string Version = "interim-1";

    /// <summary>
    /// <c>RegisterFamily(filament_type) → (family, is_soft)</c>：原文去首尾空白、按 ASCII 大写后整串比较（不做前缀或子串匹配）。
    /// 表外的任何值（含空串、复合材料写法）为 <c>UNKNOWN:{原文}</c>，自成一族并按软料处理（fail-closed）。
    /// </summary>
    public static (string Family, bool IsSoft) Register(string? filamentType)
    {
        string raw = filamentType ?? string.Empty;
        string key = AsciiUpper(raw.Trim());
        return key switch
        {
            "PLA" => ("PLA", false),
            "PETG" or "PET" or "PCTG" => ("PETG", false),
            "TPU" or "TPE" or "TPU-AMS" or "PEBA" => ("TPU", true),
            _ => ("UNKNOWN:" + raw, true),
        };
    }

    private static string AsciiUpper(string s)
    {
        Span<char> buf = s.Length <= 256 ? stackalloc char[s.Length] : new char[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            buf[i] = c is >= 'a' and <= 'z' ? (char)(c - 32) : c;
        }

        return new string(buf);
    }
}
