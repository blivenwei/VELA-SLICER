using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>读取时的一条问题（不抛异常，调用方记原因后继续判定）。</summary>
/// <param name="Key">配置键。</param>
/// <param name="Head">物理头号；标量键为 −1。</param>
/// <param name="Value">读取状态或值的文本。</param>
/// <param name="ParseError">不可解析（`E-CFG-PARSE`）；否则为缺失等其他读不出的情形。</param>
public sealed record MultiHeadReadIssue(string Key, int Head, string Value, bool ParseError);

/// <summary>一个区域组的描述（读取前已知：键与所用物理头，头来自 P1 的映射）。</summary>
public sealed record MultiHeadGroup(RegionGroupKey Key, int Head);

/// <summary>一个物体的描述。<paramref name="LayerOverrideNm"/> 为物体自己的 `layer_height` H_o（与工艺层高不同时；否则 null）。</summary>
public sealed record MultiHeadObject(ObjectIndex Index, string Name, IReadOnlyList<MultiHeadGroup> Groups, long? LayerOverrideNm = null);

/// <summary>从阶段声明的 <see cref="ConfigView"/> 构造 <see cref="GridPlanInput"/>。P2 与 P3 调用同一个函数，P2 带线宽（MTV-8），P3 不带。
/// 读不出时记一条 <see cref="MultiHeadReadIssue"/> 并继续，不抛异常吞掉其余原因。</summary>
public static class MultiHeadInputReader
{
    /// <summary>
    /// MTV-8 检查的线宽键。`initial_layer_line_width`（第 0 层永不合层）与 `bridge_line_width`（桥接截面）不查；`support_line_width`、`skin_infill_line_width`、
    /// `skeleton_infill_line_width` 只在生成支撑 / 用到对应填充图案时查，M4 两者都不用，所以第一批不查。
    /// </summary>
    public static readonly string[] LineWidthKeys =
        ["outer_wall_line_width", "inner_wall_line_width", "sparse_infill_line_width", "internal_solid_infill_line_width", "top_surface_line_width"];

    public const string FallbackLineWidthKey = "line_width";

    /// <summary>P2 / P3 的类型化读取键（声明用）。</summary>
    public static readonly string[] LayerKeys =
        ["extruder_layer_height", "extruder_layer_height_exact", "min_layer_height", "max_layer_height", "nozzle_diameter", "layer_height", "initial_layer_print_height", "enable_prime_tower"];

    /// <param name="objectViews">物体所在表项不是表项 0 时该表项的视图（键为物体序号）：MTV-8 的线宽按物体取。为 null 时全部取 <paramref name="view"/>。</param>
    /// <returns>未启用（没有用到的头 h_e &gt; 0）时为 null，其余键不读；启用时为规划输入。</returns>
    public static GridPlanInput? Read(ConfigView view, IReadOnlyList<MultiHeadObject> objects, bool lineWidths, List<MultiHeadReadIssue> issues, IReadOnlyDictionary<int, ConfigView>? objectViews = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(issues);
        var used = new SortedSet<int>();
        foreach (MultiHeadObject o in objects)
        {
            foreach (MultiHeadGroup g in o.Groups)
            {
                used.Add(g.Head);
            }
        }

        // extruder_layer_height 整键或任一元素为 nil、或不可解析，按 E-CFG-PARSE 报错，在启用判定之前、不论是否用到该头；只记第一个读不出的元素（每键一条）。
        // 检查范围为全部头与用到的头之并：nozzle_diameter 缺失时 P1 建不出按头表，用到的头读成不可解析，同样在此拦下（fail-closed）。
        var checkedHeads = new SortedSet<int>(used);
        for (int e = 0; e < view.HeadCount; e++)
        {
            checkedHeads.Add(e);
        }

        foreach (int e in checkedHeads)
        {
            ConfigRead<long> h = view.GetLengthNm("extruder_layer_height", e);
            if (h.Status is ReadStatus.Unparsed or ReadStatus.Nil)
            {
                issues.Add(new MultiHeadReadIssue("extruder_layer_height", e, Text(h), true));
                return null;
            }
        }

        var preferred = new SortedDictionary<int, long>();
        bool enabled = false;
        foreach (int e in used)
        {
            long h = Preferred(view, e);
            preferred[e] = h;
            enabled |= h > 0;
        }

        if (!enabled)
        {
            return null;
        }

        var heads = new List<HeadLayerInput>();
        foreach (int e in used)
        {
            ConfigRead<long> d = view.GetLengthNm("nozzle_diameter", e);
            if (!d.IsOk || d.Value <= 0)
            {
                issues.Add(new MultiHeadReadIssue("nozzle_diameter", e, Text(d), d.Status == ReadStatus.Unparsed));
                continue;
            }

            ConfigRead<long> a = view.GetLengthNm("min_layer_height", e);
            long? min = a.IsOk && a.Value > 0 ? a.Value : null; // 缺失、不可解析、≤ 0：MTV-9（不取缺省值）
            ConfigRead<long> b = view.GetLengthNm("max_layer_height", e);
            long max = 0; // 缺失按 0；= 0 由规划器取 0.75 × d_e
            if (b.IsOk)
            {
                max = Math.Max(0, b.Value);
            }
            else if (b.Status == ReadStatus.Unparsed)
            {
                issues.Add(new MultiHeadReadIssue("max_layer_height", e, Text(b), true));
            }

            heads.Add(new HeadLayerInput(e, preferred[e], d.Value, min, max));
        }

        ConfigRead<long> layer = view.GetLengthNm("layer_height");
        ConfigRead<long> first = view.GetLengthNm("initial_layer_print_height");
        if (!layer.IsOk || layer.Value <= 0 || !first.IsOk || first.Value <= 0)
        {
            // 层高检查已由 P2 以场景校验错误给出；这里只记一条，不规划。
            issues.Add(new MultiHeadReadIssue(!layer.IsOk || layer.Value <= 0 ? "layer_height" : "initial_layer_print_height", -1, Text(!layer.IsOk ? layer : first), false));
            return null;
        }

        bool exact = Bool(view, "extruder_layer_height_exact", issues);
        bool tower = Bool(view, "enable_prime_tower", issues);
        if (heads.Count != used.Count)
        {
            return null; // 喷嘴直径读不出：不规划（读不出的原因已记）
        }

        var objectInputs = new List<ObjectLayerInput>();
        foreach (MultiHeadObject o in objects)
        {
            var groups = new List<GroupLayerInput>();
            ConfigView widthView = objectViews is not null && objectViews.TryGetValue(o.Index.Value, out ConfigView? ov) ? ov : view;
            foreach (MultiHeadGroup g in o.Groups)
            {
                groups.Add(new GroupLayerInput(g.Key, g.Head, [g.Head], lineWidths ? Widths(widthView, g.Head, issues) : []));
            }

            objectInputs.Add(new ObjectLayerInput(o.Index, o.Name, o.LayerOverrideNm, groups));
        }

        // 全部头：只供网格推导；不用的头读不出喷嘴径或层高上下限时不计入、不报（用到的头已在上面拦下）。
        var all = new List<HeadLayerInput>(heads);
        for (int e = 0; e < view.HeadCount; e++)
        {
            if (used.Contains(e))
            {
                continue;
            }

            ConfigRead<long> d = view.GetLengthNm("nozzle_diameter", e);
            if (!d.IsOk || d.Value <= 0)
            {
                continue;
            }

            ConfigRead<long> a = view.GetLengthNm("min_layer_height", e);
            ConfigRead<long> b = view.GetLengthNm("max_layer_height", e);
            all.Add(new HeadLayerInput(e, Preferred(view, e), d.Value, a.IsOk && a.Value > 0 ? a.Value : null, b.IsOk ? Math.Max(0, b.Value) : 0));
        }

        return new GridPlanInput(layer.Value, first.Value, exact, tower, heads, objectInputs) { AllHeads = all };
    }

    /// <summary>h_e：按头取；向量短于头数时取最后一个元素，空向量视为 0，负值按 0。nil 与不可解析已在 <see cref="Read"/> 入口拦下，这里只会遇到数值或缺失。</summary>
    private static long Preferred(ConfigView view, int head)
    {
        for (int e = head; e >= 0; e--)
        {
            ConfigRead<long> r = view.GetLengthNm("extruder_layer_height", e);
            if (r.IsOk)
            {
                return Math.Max(0, r.Value);
            }

            if (r.Status != ReadStatus.Missing)
            {
                throw new InvalidOperationException("internal error: extruder_layer_height[" + head.ToString(System.Globalization.CultureInfo.InvariantCulture) + "] is " + r.Status + " after the parse check (S-MT-001 v0.5j 9)");
            }
        }

        return 0;
    }

    private static bool Bool(ConfigView view, string key, List<MultiHeadReadIssue> issues)
    {
        ConfigRead<bool> r = view.GetBool(key);
        if (r.IsOk)
        {
            return r.Value;
        }

        if (r.Status == ReadStatus.Unparsed)
        {
            issues.Add(new MultiHeadReadIssue(key, -1, Text(r), true));
        }

        return false; // 缺失按 0
    }

    /// <summary>区域生效线宽，百分比按该组物理头的喷嘴直径换算；为 0 时回落到 `line_width`，它也为 0 时该项不查。</summary>
    private static List<(string, long)> Widths(ConfigView view, int head, List<MultiHeadReadIssue> issues)
    {
        var list = new List<(string, long)>();
        ConfigRead<long> fallback = view.GetLengthOrPercentNm(FallbackLineWidthKey, head);
        foreach (string key in LineWidthKeys)
        {
            ConfigRead<long> w = view.GetLengthOrPercentNm(key, head);
            if (!w.IsOk)
            {
                // 缺键不判 MULTI_HEAD_INPUT：原版缺键取缺省 0，宽度 0 不查，与这里跳过等价；不可解析仍报（原版同样加载失败）。
                if (w.Status == ReadStatus.Unparsed)
                {
                    issues.Add(new MultiHeadReadIssue(key, head, Text(w), true));
                }

                continue;
            }

            long width = w.Value > 0 ? w.Value : fallback.IsOk ? fallback.Value : 0;
            if (width > 0)
            {
                list.Add((key, width));
            }
        }

        return list;
    }

    private static string Text<T>(ConfigRead<T> r) => r.IsOk ? Convert.ToString(r.Value, CultureInfo.InvariantCulture) ?? string.Empty : r.Status.ToString();
}
