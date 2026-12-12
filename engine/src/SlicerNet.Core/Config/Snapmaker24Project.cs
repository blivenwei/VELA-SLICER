using System;
using System.Collections.Generic;
using System.Linq;

namespace SlicerNet.Core.Config;

/// <summary>
/// 命令行读 Snapmaker Orca 2.4（2.4.1、2.4.2）存的工程配置（D-CFG-014）：
/// 1. 流量列改写成变体列（<see cref="SnapmakerFlowCompat"/>，照 Lix 命令行读入后即调 <c>normalize_snapmaker_flow_config</c>〔Lix 3bd21e04 <c>Snapmaker_Orca.cpp</c> 2035–2047〕）；
/// 2. 冲刷三键按耗材数、头数对齐（2.4 的冲刷倍数为标量、矩阵为一张 耗材数² 的表），照原版打开工程（<see cref="ProjectFlushArrays"/>），与本应用打开同一工程的结果一致；
/// 3. 2.4 没有、又不是 FullPrintConfig 成员的耗材覆盖键（<c>filament_retract_after_wipe</c>）每耗材补 nil：原版缺这些键即不覆盖，取打印机的值；
/// FullPrintConfig 成员（<c>filament_retract_length_nc</c> 等）照旧由 <see cref="LixDefaults.FillMissing"/> 取原版缺省。
/// 不是 2.4 工程（没有 2.4 流量键）时原样返回。
/// </summary>
public static class Snapmaker24Project
{
    /// <summary>是 2.4 工程时返回改写后的文档（元数据保留），否则返回 <paramref name="document"/> 本身。</summary>
    public static ConfigDocument Normalize(ConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var config = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            config[kv.Key] = kv.Value;
        }

        // 工程才有的两个 2.4 键；单独的预设（--config 给的 2.4 预设）不在此列。
        bool wholeProject = config.ContainsKey("filament_flow_step_size") || config.ContainsKey("filament_volume_type");
        if (!wholeProject || !SnapmakerFlowCompat.Normalize(config))
        {
            return document;
        }

        int filaments = Count(config, "filament_settings_id") is > 0 and var ids ? ids : Count(config, "filament_colour");
        int heads = Count(config, "nozzle_diameter");
        if (filaments > 0 && heads > 0)
        {
            ProjectFlushArrays.Align(config, filaments, heads);
        }

        if (filaments > 0)
        {
            ConfigValue nil = ConfigValue.Vector(Enumerable.Repeat(ConfigTypes.NilText, filaments).ToList());
            foreach (string key in LixDefaults.AllKeys())
            {
                if (!config.ContainsKey(key) && LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Load.FilamentOverride && !e.InFullPrintConfig && KeyRegistry.Find(key) is not null)
                {
                    config[key] = nil;
                }
            }
        }

        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        foreach (KeyValuePair<string, ConfigValue> kv in config)
        {
            b.Set(kv.Key, kv.Value);
        }

        foreach (KeyValuePair<string, ConfigValue> kv in document.MetaEntries)
        {
            b.SetMeta(kv.Key, kv.Value);
        }

        return b.Build();
    }

    private static int Count(Dictionary<string, ConfigValue> config, string key) =>
        config.TryGetValue(key, out ConfigValue? v) && v.Shape == ValueShape.Vector ? v.Elements.Count : 0;
}
