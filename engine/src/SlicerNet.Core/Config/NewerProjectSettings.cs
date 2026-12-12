using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>
/// 较新版本工程的兜底（负责人 2026-12-11，D-CFG-015 第 3 节，S-CFG-001 3.8.4(g)）：已知键的值本引擎读不出时不拒收——
/// 一般键换成原版缺省并记 Replaced；安全相关键（<see cref="LixDefaults.IsSafetyKey"/>：喷嘴直径、喷嘴温度、打印范围、耗材温度上下限、
/// 校验器读的键、G 代码模板）不以缺省代填，从该层删去并记 Discarded，由其下的预设层（应用打开工程时为所选系统预设，命令行为 <c>--printer</c> /
/// <c>--filament</c> 预设）补上；没有任何一层给值时照缺键拒切（无安全修正才拒绝）。不认识的键照旧丢弃（3.8.4(b)）。
/// </summary>
public static class NewerProjectSettings
{
    /// <summary>导入报告中本兜底各项的 <c>rule</c>。</summary>
    public const string Clause = "S-CFG-001 3.8.4(g)";

    /// <summary>
    /// 丢掉或按缺省处理后可能改变温度、Z、换头、挤出量、打印范围或运动的键（键名判断，用于提示更醒目；不改变处理方式）：
    /// 温度、Z 偏移与抬升、喷嘴 / 耗材直径、头偏移与避让、打印范围、回抽、G 代码模板与换料、流量与最大体积流量、机器限值。
    /// </summary>
    public static bool IsSafetyRelated(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (LixDefaults.IsSafetyKey(key))
        {
            return true;
        }

        string[] parts =
        [
            "temperature", "_temp", "temp_", "z_offset", "z_hop", "lift", "nozzle_diameter", "filament_diameter", "extruder_offset", "clearance",
            "printable", "bed_exclude", "retract", "_gcode", "change_filament", "toolchange", "tool_change", "flow_ratio", "volumetric", "machine_max",
            "machine_min", "nozzle_volume", "extruder_type", "chamber",
        ];
        foreach (string p in parts)
        {
            if (key.Contains(p, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 一层配置中读不出的已知键：一般键换原版缺省（Replaced），安全键删去（Discarded）。枚举、布尔与数字前缀先由 <see cref="LixDefaults.ReplaceUnknownEnums"/> 照原版换过，
    /// 这里只处理其后仍读不出的值。原版没有缺省（宿主键等）或缺省本身读不出的键不动，照旧按 3.8.4(c)。
    /// </summary>
    public static ConfigDocument ReplaceUnparsable(ConfigDocument document, string scope, ImportReport report)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(report);
        ConfigDocument.Builder? b = null;
        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            if (KeyRegistry.Find(kv.Key) is not { } def || !LixDefaults.TryGet(kv.Key, out _) || Parses(def, kv.Value))
            {
                continue;
            }

            string old = ConfigValueFactory.ToLineText(kv.Key, kv.Value);
            if (LixDefaults.IsSafetyKey(kv.Key))
            {
                b ??= document.ToBuilder();
                b.Remove(kv.Key);
                report.Add(new CompatibilityChange("Discarded", kv.Key, null, old, null, scope, Clause));
                continue;
            }

            if (LixDefaults.DefaultValue(kv.Key) is not { } replacement)
            {
                continue;
            }

            b ??= document.ToBuilder();
            b.Set(kv.Key, replacement);
            report.Add(new CompatibilityChange("Replaced", kv.Key, null, old, ConfigValueFactory.ToLineText(kv.Key, replacement), scope, Clause));
        }

        return b is null ? document : b.Build();
    }

    private static bool Parses(KeyDefinition def, ConfigValue value)
    {
        if (value.Shape == ValueShape.Raw)
        {
            return false;
        }

        bool vector = value.Shape == ValueShape.Vector;
        if (vector && !def.IsVector)
        {
            return false; // 标量键写成元素不同的数组（3.2.5(b)）
        }

        foreach (string t in vector ? value.Elements : [value.Text])
        {
            if (vector && string.Equals(t, ConfigTypes.NilText, StringComparison.Ordinal))
            {
                continue;
            }

            if (!ConfigTypes.TryParseElement(def, t, vector, out _, out _))
            {
                return false;
            }
        }

        return true;
    }
}
