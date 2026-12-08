using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Infill;

/// <summary>支持判定规则的种类（行结构同墙的判定表，待两者合并为共用类型）。</summary>
public enum InfillRuleKind
{
    EnumIn,
    PercentRange,
    OverlapWithinWallWidth,
    WidthPositiveAndAtLeastH,
    NumberEquals,
    BoolEquals,
    TextEmpty,
    PercentEquals,
    LengthEquals,
    DefaultOnly,
    IntEquals,
    ChainedPercent,
    Dynamic,
}

/// <summary>判定表的一行：键或特征、规则、支持值（文本）、原因码、放开里程碑、条款。</summary>
public sealed record InfillSupportRule(string KeyOrFeature, InfillRuleKind Kind, string SupportedValues, string ReasonCode, string Release, string Clause);

/// <summary>填充的判定行，以数据交给 P2。原因码为开发侧暂定。
/// 带 <c>*</c> 的键名在静态构造时展开为 <see cref="KeyRegistry"/> 中的具体键（按序数排序）。
/// 特征行（不是配置键）的 <see cref="InfillSupportRule.KeyOrFeature"/> 以 <c>feature:</c> 开头。</summary>
public static class InfillSupportRules
{
    private const string C = "S-FIL-000 3.10";

    private static readonly InfillSupportRule[] RowsArray = Build();

    public static IReadOnlyList<InfillSupportRule> Rows => RowsArray;

    private static InfillSupportRule[] Build()
    {
        var rows = new List<InfillSupportRule>();
        void Add(string key, InfillRuleKind kind, string values, string code, string release) =>
            rows.Add(new InfillSupportRule(key, kind, values, code, release, C));
        void AddAll(IEnumerable<string> keys, InfillRuleKind kind, string values, string code, string release)
        {
            foreach (string k in keys)
            {
                Add(k, kind, values, code, release);
            }
        }

        Add("sparse_infill_pattern", InfillRuleKind.EnumIn, "grid|rectilinear|gyroid|triangles|tri-hexagon|cubic", "INFILL_PATTERN", "M5");
        Add("internal_solid_infill_pattern", InfillRuleKind.EnumIn, "monotonic|monotonicline|rectilinear|alignedrectilinear|concentric|spiralinset|hilbertcurve|archimedeanchords|octagramspiral", "INFILL_PATTERN", "M5");
        AddAll(["top_surface_pattern", "bottom_surface_pattern"], InfillRuleKind.EnumIn, "monotonicline|monotonic|rectilinear", "INFILL_PATTERN", "M5");
        Add("sparse_infill_density", InfillRuleKind.PercentRange, "[0,100]", "INFILL_DENSITY_FULL", "M5");
        AddAll(["infill_wall_overlap", "top_bottom_infill_wall_overlap"], InfillRuleKind.OverlapWithinWallWidth, "0<=o<=w_N", "INFILL_OVERLAP", "M5");
        AddAll(
            ["sparse_infill_line_width", "internal_solid_infill_line_width", "top_surface_line_width", "initial_layer_line_width"],
            InfillRuleKind.WidthPositiveAndAtLeastH, ">0 and >=h", "INFILL_WIDTH", "W-2a");
        // 以下键由 P5 / P6 照原版施加，不再判不支持：top_layer_direction、bottom_layer_direction、top_surface_density、bottom_surface_density、
        // align_infill_direction_to_model、symmetric_infill_y_axis、sparse_infill_rotate_template、solid_infill_rotate_template、top_surface_expansion、
        // infill_combination、enable_extra_bridge_layer、separated_infills、zaa_enabled、zaa_dont_alternate_fill_direction、sparse_infill_smooth_factor。
        AddAll(
            Expand([
                "infill_shift_step",
                "infill_lock_depth", "skin_*", "skeleton_*",
            ]),
            InfillRuleKind.DefaultOnly, "default", "INFILL_OPTION", "M5/M9");
        // top_surface_fill_order、bottom_surface_fill_order、interface_shells、extra_solid_infills 同样已照原版施加。

        // detect_narrow_internal_solid_infill 取 0、1 均支持，不进判定表；= 1 时 P6 拆窄内部实心（NarrowSolid）。
        // ensure_vertical_shell_thickness 四个取值、四个填充耗材键均已照原版实现；颜色渗透层数两键由 P4 涂色分割读取。
        Add("infill_anchor", InfillRuleKind.ChainedPercent, "mm, or % chain <= 2 levels ending in a length key", "INFILL_ANCHOR_CHAIN", "M5");
        Add("feature:bottom_above_first_layer", InfillRuleKind.Dynamic, "worker: fallback", "OVERHANG", "M5");
        return [.. rows];
    }

    /// <summary>展开 <c>prefix*</c> 为已知键（序数序）。</summary>
    internal static List<string> Expand(IReadOnlyList<string> patterns)
    {
        var result = new List<string>();
        foreach (string p in patterns)
        {
            if (!p.EndsWith('*'))
            {
                result.Add(p);
                continue;
            }

            string prefix = p[..^1];
            var matched = new List<string>();
            foreach (KeyDefinition d in KeyRegistry.All)
            {
                if (d.Name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    matched.Add(d.Name);
                }
            }

            StableSort.Sort(matched, StringComparer.Ordinal);
            result.AddRange(matched);
        }

        return result;
    }
}
