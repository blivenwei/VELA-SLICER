using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>
/// U1-TCO 开关目录〔源码 U1-TCO Core `U1TCO/Switches.cpp` <c>switches()</c>〕：13 个开关的次序、类别、阶段与类型；缺省值见 <see cref="ConfigTables.U1tcoDefault"/>。
/// 其后是我方宿主开关（<see cref="Switch.Host"/>）：同样随工程保存，但 Core 没有，缺键不补缺省。
/// </summary>
public static class U1tcoSwitches
{
    /// <summary>一个开关：<paramref name="Category"/> 为 A / B / C；<paramref name="Stage"/> 为 <c>wipe_tower</c> 或 <c>gcode_export</c>；<paramref name="Type"/> 为 <c>bool</c> 或 <c>float</c>。</summary>
    public sealed record Switch(string Key, char Category, string Stage, string Type)
    {
        public string Default => ConfigTables.U1tcoDefault(Key)!;

        /// <summary>我方宿主开关：Core 没有；缺键时组合不补缺省、配置补缺省（<c>LixDefaults.FillMissing</c>）也不补。</summary>
        public bool Host { get; init; }

        /// <summary>新工程的默认值：<c>tco-switches.json</c> 没给就用它；null 为照类别规则（A 类布尔开、其余关）。只经应用发来的 <c>switchDefaults</c> 起作用。</summary>
        public string? NewProjectDefault { get; init; }
    }

    private const string Tower = "wipe_tower";
    private const string Export = "gcode_export";

    public static IReadOnlyList<Switch> All { get; } =
    [
        new("u1tco_heater_planner", 'B', Export, "bool"),
        new("u1tco_prime_flow", 'B', Tower, "float"),
        new("u1tco_prime_first_speed", 'B', Tower, "float"),
        new("u1tco_unload_flow_cap", 'B', Tower, "bool"),
        new("u1tco_lane_tower", 'C', Tower, "bool"),
        new("u1tco_prime_by_material", 'B', Tower, "bool") { NewProjectDefault = "1" },   // 新工程默认开
        new("u1tco_purge_exact", 'B', Tower, "bool") { NewProjectDefault = "1" },
        new("u1tco_tower_change_layers_only", 'C', Tower, "bool"),
        new("u1tco_hidden_prime", 'C', Tower, "bool"),
        new("u1tco_dock_prime", 'B', Tower, "bool"),
        new("u1tco_adaptive_mesh", 'C', Export, "bool"),
        new("u1tco_progress_markers", 'A', Export, "bool"),
        new("u1tco_time_model", 'A', Export, "bool"),

        // 我方宿主开关（试验，缺省关；应用在工艺页高级模式显示，名字后标"实验性"，值本身决定行为）。
        new(SkipTowerIroningKey, 'C', Tower, "bool") { Host = true },

        // 有机树照 Bambu：新工程默认开，缺键 = 关（Orca 版）。
        new(BambuTreeSupportKey, 'C', Export, "bool") { Host = true, NewProjectDefault = "1" },

        // 塔宽线快起步：负责人 2026-12-18 定为恒开、不做开关（照 Bambu 固定行为），已移出清单，见 IsRetired 与 ToolChange.TowerWideFastPurge。

        // 普通塔照官方 Snapmaker Orca 2.4.1 写法：新工程默认开；缺键照进程内部开关（缺省 Lix 写法）。
        new(TowerOfficial241Key, 'C', Tower, "bool") { Host = true, NewProjectDefault = "1" },

        // 塔墙全塔统一耗材（试验，缺省关；照 Bambu 2.9.2.62；应用只在调试模式显示，值本身决定行为；D-TCO-041 B）。
        new(TowerUnifiedWallFilamentKey, 'C', Tower, "bool") { Host = true },
    ];

    /// <summary>塔墙全塔统一耗材（照 Bambu 2.9.2.62 <c>get_wall_filament_for_all_layer</c> / <c>get_wall_filament_for_layer</c>，D-TCO-041 B）。</summary>
    public const string TowerUnifiedWallFilamentKey = "u1tco_tower_unified_wall_filament";

    /// <summary>普通塔生成器：1 = 官方 Snapmaker Orca 2.4.1 写法，0 = Lix 写法；缺键照环境变量 <c>SLICERNET_TOWER_GENERATOR</c>（<see
    /// cref="ToolChange.TowerGeneratorSwitch"/>，未设为 Lix）。</summary>
    public const string TowerOfficial241Key = "u1tco_tower_official_241";

    /// <summary>退役的宿主开关"塔宽线快起步"（D-TCO-038 第 8 节）：行为已恒开（<see cref="ToolChange.TowerWideFastPurge"/>），键不在 <see cref="All"/> 里、不再写进工程；
    /// 旧工程、旧本机默认与旧应用发来的值照常读入并丢弃，0 或 1 都不决定行为。键仍登记为已知键（读入不报未认键），校验器照旧认开关行里的它（旧出件）。</summary>
    public const string TowerWideFastPurgeKey = "u1tco_tower_wide_fast_purge";

    /// <summary>
    /// 退役的宿主开关。塔宽线快起步见上（恒开）；以下负责人 2026-12-18 批准删除，连同功能代码：塔首层填满墙内空隙（D-TCO-041 第 4 节）、换头回抽改短（D-TCO-037 第 3 节）、
    /// 顶面填充线重排（D-FIL-002）。键不在 <see cref="All"/> 里，仍登记为已知键（读入不报未认键）；旧工程、旧本机默认、旧应用发来的值接受并丢弃，
    /// 0 或 1 都不决定行为（存的是 1 的旧工程现在按缺省切），不写回。
    /// </summary>
    private static readonly HashSet<string> Retired = new(StringComparer.Ordinal)
    {
        TowerWideFastPurgeKey, "u1tco_tower_first_layer_fill", "u1tco_short_toolchange_retract", "u1tco_top_infill_reorder",
    };

    /// <summary><paramref name="key"/> 是退役的开关：读到时接受并丢弃，不报错、不决定行为、不写回。</summary>
    public static bool IsRetired(string key) => key is not null && Retired.Contains(key);

    /// <summary>退役的开关键（无序）。</summary>
    public static IReadOnlyCollection<string> RetiredKeys => Retired;

    /// <summary>换上头后冲刷首行不做起擦（照 Bambu H3C <c>prime_tower_line_ironing = 0</c>）。</summary>
    public const string SkipTowerIroningKey = "u1tco_skip_tower_ironing";

    /// <summary>有机树照 Bambu Studio 生成；缺键或 0 为现行 Orca 版。</summary>
    public const string BambuTreeSupportKey = "u1tco_bambu_tree_support";

    /// <summary><paramref name="key"/> 是开关清单之一（13 个 Core 开关与我方宿主开关；随工程存的工程级参数）。</summary>
    public static bool IsSwitch(string key)
    {
        foreach (Switch sw in All)
        {
            if (string.Equals(sw.Key, key, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>开关值的规范写法（原版序列化文本）；读不出时 null。</summary>
    public static string? Canonical(string key, string? text) =>
        text is not null && Session.NativeOptionCodec.TryCanonicalize(key, text, out string canonical, out _) ? canonical : null;
}
