using System;
using System.Globalization;

namespace SlicerNet.Core.Validation.FileStructure;

/// <summary>
/// 头号换算用的 <c>filament_map</c>。配置块写的是切片实际所用的生效映射（含盘级），<c>config.ini</c> 只有工程级：配置块中有 <c>filament_map</c> 时一律以它为准，
/// 由 <see cref="Apply"/> 换进作业配置，折叠、X-STRUCTURE.17 与解释器读到的是同一份映射。
/// </summary>
public static class FilamentMapSelection
{
    public const string Key = "filament_map";

    /// <summary>
    /// 作业配置：<paramref name="ini"/> 为 null 时即 <paramref name="block"/>；否则为 <paramref name="ini"/>，其中的
    /// <c>filament_map</c> 只取配置块的原文：配置块有该键就换成配置块的值；配置块没有该键、或 G-code 根本没有
    /// 配置块时，从作业配置中去掉 <c>config.ini</c> 的值，按缺键处理（工程级映射在原版中不生效，不可信）。
    /// 两者不同时应报 X-STRUCTURE.19（警告），尚未实现，这里只取配置块的值。
    /// </summary>
    public static ConfigValues? Apply(ConfigValues? ini, ConfigValues? block)
    {
        if (ini is null)
        {
            return block;
        }

        if (block is not null && block.TryGet(Key, out string text))
        {
            return ini.WithValue(Key, text);
        }

        return ini.Contains(Key) ? ini.Without([Key]) : ini;
    }

    /// <summary>
    /// 解析 <c>filament_map</c> 原文为逻辑号 → 物理头（0 起）：每个元素必须是十进制正整数（不带符号、小数点或指数），
    /// 且不超过头数 <paramref name="heads"/>；否则返回 false 与原因（X-STRUCTURE.18）。元素个数与耗材数不符归 X-STRUCTURE.17，不在这里判。
    /// </summary>
    public static bool TryParse(string text, int heads, out int[] map, out string error)
    {
        ArgumentNullException.ThrowIfNull(text);
        map = [];
        if (text.Trim().Length == 0)
        {
            error = "filament_map is empty";
            return false;
        }

        var parts = text.Split(',');
        var r = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].Trim();
            if (!int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out int head) || head < 1)
            {
                error = "element " + Int(i + 1) + " of filament_map '" + p + "' is not a positive integer head number";
                return false;
            }

            if (head > heads)
            {
                error = "head number " + Int(head) + " of element " + Int(i + 1) + " of filament_map is outside 1…" + Int(heads);
                return false;
            }

            r[i] = head - 1;
        }

        map = r;
        error = string.Empty;
        return true;
    }

    private static string Int(int v) => v.ToString(CultureInfo.InvariantCulture);
}
