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

        // 我方宿主开关（试验，缺省关；应用只在调试模式显示，值本身决定行为）。
        new(SkipTowerIroningKey, 'C', Tower, "bool") { Host = true },
        new(ShortToolchangeRetractKey, 'B', Export, "bool") { Host = true },

        // 有机树照 Bambu：新工程默认开，缺键 = 关（Orca 版）。
        new(BambuTreeSupportKey, 'C', Export, "bool") { Host = true, NewProjectDefault = "1" },

        // 塔宽线快起步（试验，缺省关；照 Bambu H3C；应用只在调试模式显示，值本身决定行为）。
        new(TowerWideFastPurgeKey, 'C', Tower, "bool") { Host = true },

        // 普通塔照官方 Snapmaker Orca 2.4.1 写法：新工程默认开；缺键照进程内部开关（缺省 Lix 写法）。
        new(TowerOfficial241Key, 'C', Tower, "bool") { Host = true, NewProjectDefault = "1" },

        // 塔墙全塔统一耗材、塔首层填满墙内空隙（试验，缺省关；照 Bambu 2.9.2.62；应用只在调试模式显示，值本身决定行为；D-TCO-041 B、D）。
        new(TowerUnifiedWallFilamentKey, 'C', Tower, "bool") { Host = true },
        new(TowerFirstLayerFillKey, 'C', Tower, "bool") { Host = true },
    ];

    /// <summary>塔墙全塔统一耗材（照 Bambu 2.9.2.62 <c>get_wall_filament_for_all_layer</c> / <c>get_wall_filament_for_layer</c>，D-TCO-041 B）。</summary>
    public const string TowerUnifiedWallFilamentKey = "u1tco_tower_unified_wall_filament";

    /// <summary>塔首层把墙内（补挤区以外）的空隙用同心圈填满（照 Bambu 2.9.2.62 <c>finish_layer_new</c> 首层一支，D-TCO-041 D）。</summary>
    public const string TowerFirstLayerFillKey = "u1tco_tower_first_layer_fill";

    /// <summary>普通塔生成器：1 = 官方 Snapmaker Orca 2.4.1 写法，0 = Lix 写法；缺键照环境变量 <c>SLICERNET_TOWER_GENERATOR</c>（<see
    /// cref="ToolChange.TowerGeneratorSwitch"/>，未设为 Lix）。</summary>
    public const string TowerOfficial241Key = "u1tco_tower_official_241";

    /// <summary>塔宽线快起步（照 Bambu H3C）：塔线宽按规则表（0.4 喷嘴 0.8）、冲刷起步曲线 "0.5,1"、非首层冲刷目标速度只受流量上限与机器最高速限制。</summary>
    public const string TowerWideFastPurgeKey = "u1tco_tower_wide_fast_purge";

    /// <summary>换上头后冲刷首行不做起擦（照 Bambu H3C <c>prime_tower_line_ironing = 0</c>）。</summary>
    public const string SkipTowerIroningKey = "u1tco_skip_tower_ironing";

    /// <summary>换头回抽生效值封顶 <see cref="ShortToolchangeRetractNm"/>。</summary>
    public const string ShortToolchangeRetractKey = "u1tco_short_toolchange_retract";

    /// <summary>有机树照 Bambu Studio 生成；缺键或 0 为现行 Orca 版。</summary>
    public const string BambuTreeSupportKey = "u1tco_bambu_tree_support";

    /// <summary>换头回抽封顶 5 mm：Snapmaker 2.4.1 自家 U1 耗材预设的取值。</summary>
    public const long ShortToolchangeRetractNm = 5_000_000;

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
