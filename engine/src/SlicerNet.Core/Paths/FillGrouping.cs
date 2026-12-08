using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 填充分组的区域配置签名〔照 Lix `Fill/Fill.cpp` group_fills 的 SurfaceFillParams〕：
/// 两个区域在某填充角色上签名相同、且路径的层厚 / 图案 / 截面相同时，原版把两区域该角色的面并成同一组，归第一个区域出线与打印。
/// 签名只取本引擎声明了的填充键（P6 声明）与该角色的速度（写出器声明）；原版另有的分组键（侧格角、悬垂角、分开填充、锁边深度、对称轴）不计入。
/// 面填充次序、旋转模板与按模型对齐照原版计入（按键原文，比原版逐层比较角度更严）；外部桥照原版走底面分支，另计 bottom_layer_direction。
/// 稀疏另计圆角系数的生效值（图案不可圆角时为 0，同原版 smooth_factor）。
/// 桥（外部 / 内部）照原版也归组：签名为桥接流量与图案相关的键加该角色速度，路径另带桥向（<see cref="Infill.InfillPath.BridgeAngleDeg"/>，原版 params.bridge_angle）由 P7 计入分组键。
/// 墙间间隙、熨烫不给签名，各区域打自己的。
/// </summary>
internal static class FillGrouping
{
    // 各角色在原版 SurfaceFillParams 里由区域配置决定的键。流量取名义线宽（原版 params.flow 是出线前的流量，实心类出线时按面调整的间距
    // 不进分组键〔照 Lix `Fill/Fill.cpp`、`FillBase.cpp`〕），所以计入线宽键（含首层线宽与缺省线宽）；层厚由路径给出，耗材与喷嘴由块给出。
    private static readonly string[] SparseKeys =
        ["sparse_infill_pattern", "sparse_infill_density", "center_of_surface_pattern", "fill_multiline", "gyroid_optimized", "infill_direction", "infill_anchor", "infill_anchor_max",
         "sparse_infill_line_width", "line_width", "initial_layer_line_width", "sparse_infill_rotate_template", "align_infill_direction_to_model"];

    private static readonly string[] SolidKeys =
        ["internal_solid_infill_pattern", "solid_infill_direction", "center_of_surface_pattern", "internal_solid_infill_line_width", "line_width", "initial_layer_line_width",
         "solid_infill_rotate_template", "align_infill_direction_to_model"];

    private static readonly string[] TopKeys =
        ["top_surface_pattern", "top_surface_density", "top_layer_direction", "solid_infill_direction", "center_of_surface_pattern", "top_surface_line_width", "line_width", "initial_layer_line_width",
         "top_surface_fill_order", "solid_infill_rotate_template", "align_infill_direction_to_model"];

    private static readonly string[] BottomKeys =
        ["bottom_surface_pattern", "bottom_surface_density", "bottom_layer_direction", "solid_infill_direction", "center_of_surface_pattern", "internal_solid_infill_line_width", "line_width", "initial_layer_line_width",
         "bottom_surface_fill_order", "solid_infill_rotate_template", "align_infill_direction_to_model"];

    // 桥：桥向设置（bridge_angle / internal_bridge_angle / relative_bridge_angle）也计入，区域间不同时不归组（保守，不靠出线后的桥向相等去推断）。
    private static readonly string[] BridgeKeys =
        ["top_surface_pattern", "solid_infill_direction", "center_of_surface_pattern", "bridge_line_width", "bridge_flow", "bridge_density", "thick_bridges", "bridge_angle", "relative_bridge_angle",
         "internal_solid_infill_line_width", "line_width", "initial_layer_line_width", "solid_infill_rotate_template", "bottom_layer_direction", "align_infill_direction_to_model"];

    private static readonly string[] InternalBridgeKeys =
        ["top_surface_pattern", "solid_infill_direction", "center_of_surface_pattern", "bridge_line_width", "bridge_flow", "thick_internal_bridges", "internal_bridge_angle",
         "relative_bridge_angle", "internal_bridge_density", "internal_solid_infill_line_width", "line_width", "initial_layer_line_width", "solid_infill_rotate_template", "align_infill_direction_to_model"];

    private static readonly ExtrusionRole[] Roles =
        [ExtrusionRole.SparseInfill, ExtrusionRole.InternalSolidInfill, ExtrusionRole.TopSurface, ExtrusionRole.BottomSurface, ExtrusionRole.Bridge, ExtrusionRole.InternalBridge];

    /// <summary>
    /// 按区域配置表项预先求好各角色的签名（只读表，逐层并行时共用）。<paramref name="infill"/> 为 P6 的区域视图，<paramref name="writer"/> 给出表项的写出器视图（速度键）。
    /// 原版底面的 role_speed 不赋值（恒 0），底面签名不含速度〔照 Lix `Fill/Fill.cpp`〕。
    /// </summary>
    internal static Func<RegionConfigRef, ExtrusionRole, string?> Signatures(IReadOnlyList<ConfigView> infill, Func<int, ConfigView> writer)
    {
        ArgumentNullException.ThrowIfNull(infill);
        ArgumentNullException.ThrowIfNull(writer);
        var table = new string?[infill.Count, Roles.Length];
        for (int e = 0; e < infill.Count; e++)
        {
            ConfigView w = writer(e);
            table[e, 0] = Join(infill[e], SparseKeys, w, "sparse_infill_speed") + '\u001f' + (Infill.InfillConfig.SmoothSignature(infill[e]) ?? "\u0000"); // 圆角系数生效值
            table[e, 1] = Join(infill[e], SolidKeys, w, "internal_solid_infill_speed");
            table[e, 2] = Join(infill[e], TopKeys, w, "top_surface_speed");
            table[e, 3] = Join(infill[e], BottomKeys, null, null);
            table[e, 4] = Join(infill[e], BridgeKeys, w, "bridge_speed");
            table[e, 5] = Join(infill[e], InternalBridgeKeys, w, "internal_bridge_speed") + '\u001f' + Text(w, "bridge_speed"); // 百分数时以 bridge_speed 为基数（原版 get_abs_value_at）
        }

        return (config, role) =>
        {
            int r = Array.IndexOf(Roles, role);
            return r < 0 || (uint)config.Index >= (uint)table.GetLength(0) ? null : table[config.Index, r];
        };
    }

    private static string Join(ConfigView view, string[] keys, ConfigView? speedView, string? speedKey)
    {
        var parts = new List<string>(keys.Length + 1);
        foreach (string k in keys)
        {
            parts.Add(Text(view, k));
        }

        if (speedView is not null && speedKey is not null)
        {
            parts.Add(Text(speedView, speedKey));
        }

        return string.Join('\u001f', parts);
    }

    private static string Text(ConfigView view, string key)
    {
        ConfigRead<string> r = view.GetText(key);
        return r.IsOk ? Normalize(r.Value) : "\u0000";
    }

    /// <summary>数值按值比较（原版 SurfaceFillParams 比较解析后的数）："15%" 与 "15.0%"、"0.40" 与 "0.4" 同签名；非数值原样。</summary>
    private static string Normalize(string text)
    {
        string t = text.Trim();
        bool percent = t.EndsWith('%');
        string body = percent ? t[..^1] : t;
        return double.TryParse(body, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
            ? "#" + BitConverter.DoubleToInt64Bits(v + 0.0).ToString(System.Globalization.CultureInfo.InvariantCulture) + (percent ? "%" : string.Empty)
            : text;
    }
}
