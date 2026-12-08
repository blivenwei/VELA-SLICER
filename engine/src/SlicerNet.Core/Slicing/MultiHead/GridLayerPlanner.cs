using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>一个被区域组用到的喷头的层高输入（全部为整数 nm）。</summary>
/// <param name="Head">物理头号（从 0 起）。</param>
/// <param name="PreferredNm">h_e：`extruder_layer_height[e]` 换算后的值；≤ 0 为"缺省"（负值按 0）。</param>
/// <param name="NozzleNm">d_e：`nozzle_diameter[e]`。</param>
/// <param name="MinLayerNm">a_e：`min_layer_height[e]`；null 表示缺失或不可解析（MTV-9）。</param>
/// <param name="MaxLayerNm">b_e：`max_layer_height[e]`；0（含缺失）时取 0.75 × d_e。</param>
public readonly record struct HeadLayerInput(int Head, long PreferredNm, long NozzleNm, long? MinLayerNm, long MaxLayerNm);

/// <summary>一个区域组的规划输入。</summary>
/// <param name="Key">区域组稳定键。</param>
/// <param name="Head">组的喷头 e(g)。</param>
/// <param name="RegionHeads">该组区域用到的全部耗材所在的头（含 <paramref name="Head"/>；按喷嘴否决）。</param>
/// <param name="LineWidths">区域的各线宽（键名，nm），供 MTV-8；调用方读不到时传空表（不判 MTV-8）。</param>
public sealed record GroupLayerInput(RegionGroupKey Key, int Head, IReadOnlyList<int> RegionHeads, IReadOnlyList<(string Key, long WidthNm)> LineWidths);

/// <summary>一个物体的规划输入。</summary>
/// <param name="Index">物体序号。</param>
/// <param name="Name">物体名（消息用）。</param>
/// <param name="LayerOverrideNm">物体自己的 `layer_height` 覆盖值 H_o；null 表示没有覆盖。</param>
/// <param name="Groups">该物体全部实例的区域组（网格按物体，实例共用）。</param>
public sealed record ObjectLayerInput(ObjectIndex Index, string Name, long? LayerOverrideNm, IReadOnlyList<GroupLayerInput> Groups);

/// <summary>全任务的规划输入。</summary>
/// <param name="LayerNm">H：工艺 `layer_height`。</param>
/// <param name="FirstLayerNm">H₀：`initial_layer_print_height`。</param>
/// <param name="Exact">`extruder_layer_height_exact` = 1。</param>
/// <param name="TowerEnabled">擦拭塔启用（MTV-10、MTV-11）。</param>
/// <param name="UsedHeads">被区域组用到的全部喷头，按头号去重。</param>
/// <param name="Objects">各物体，按物体序号。</param>
public sealed record GridPlanInput(long LayerNm, long FirstLayerNm, bool Exact, bool TowerEnabled, IReadOnlyList<HeadLayerInput> UsedHeads, IReadOnlyList<ObjectLayerInput> Objects)
{
    /// <summary>
    /// 机器的全部喷头（含不被区域组用到的；按头号去重）。非 null 时网格推导（直通、精确公约数、容差网格的缺省头、最小喷嘴径与最小层高下限）按全部头，同原版对整份配置规划；
    /// 启用判定、提示、塔层上限与各组倍数仍只看 <see cref="UsedHeads"/>。为 null 时按用到的头（旧口径，测试用）。
    /// </summary>
    public IReadOnlyList<HeadLayerInput>? AllHeads { get; init; }
}

public enum GridPlanMode
{
    /// <summary>未启用：按 S-SLC-001，与 M4 相同。</summary>
    Disabled,

    PassThrough,

    Exact,

    Tolerance,
}

/// <summary>N_g 被定为 1 的原因。</summary>
public enum MultipleVeto
{
    /// <summary>未否决。</summary>
    None,

    /// <summary>头为"缺省"且未钉住。</summary>
    DefaultHead,

    /// <summary>ĥ_e &gt; d_e。</summary>
    ExceedsNozzle,

    /// <summary>区域用到的某头喷嘴直径 &lt; N_g · G（W-MT-002）。</summary>
    RegionNozzle,
}

/// <summary>一条切片前校验结果。错误走场景校验（退出码 5），警告进入警告项。</summary>
/// <param name="Code">MTV-n 或 W-MT-00n。</param>
/// <param name="IsError">错误（true）或警告。</param>
/// <param name="ObjectOrder">物体序号；只与喷头有关的为 −1。</param>
/// <param name="ObjectName">物体名；ObjectOrder 为 −1 时为 null。</param>
/// <param name="OptKey">对应的 optKey。</param>
/// <param name="Text">消息表条目代入参数后的消息（英文为临时 msgid 文本）。</param>
public sealed record GridPlanIssue(string Code, bool IsError, int ObjectOrder, string? ObjectName, string OptKey, Messages.MessageText Text)
{
    public string Message => Text.Text;

    /// <summary>场景校验排序用的 RuleOrder：MTV-n = 1050 + n（MTV-12 = 1062，1063–1069 留给 MTV-13～19）；W-MT-00n = 1200 + n（1209 预留；
    /// W-MT-005 作废但编号保留）。</summary>
    public int RuleOrder => Code.StartsWith("MTV-", StringComparison.Ordinal)
        ? 1050 + int.Parse(Code.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture)
        : 1200 + int.Parse(Code.AsSpan(5), System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>一个区域组的规划结果；<paramref name="MaxMinLayerNm"/> 为 a_max（该组区域用到的头中最大的 `min_layer_height`）。</summary>
public sealed record GroupGridPlan(RegionGroupKey Key, int Head, int Multiple, MultipleVeto Veto, long MaxMinLayerNm = 0)
{
    /// <summary>本组头的 `outer_wall_line_width`（为 0 时取 `line_width`），nm；读不出时为 0（断段条件取喷嘴直径）。</summary>
    public long OuterWallWidthNm { get; init; }
}

/// <summary>一个物体的规划结果：网格 G_o 与各组的倍数。</summary>
public sealed record ObjectGridPlan(ObjectIndex Index, long GridNm, IReadOnlyList<GroupGridPlan> Groups);

public sealed class GridPlan
{
    internal GridPlan(GridPlanMode mode, long gridNm, IReadOnlyDictionary<int, long> effective, IReadOnlyList<int> rounded, IReadOnlyList<int> pinned, IReadOnlyList<ObjectGridPlan> objects, IReadOnlyList<GridPlanIssue> issues, long towerLimitNm)
    {
        Mode = mode;
        GridNm = gridNm;
        Effective = effective;
        Rounded = rounded;
        Pinned = pinned;
        Objects = objects;
        Issues = issues;
        TowerLimitNm = towerLimitNm;
    }

    public bool Enabled => Mode != GridPlanMode.Disabled;

    public GridPlanMode Mode { get; }

    /// <summary>全任务网格 G（没有逐物体覆盖的物体用它）。</summary>
    public long GridNm { get; }

    /// <summary>各用到的头的生效层高 ĥ_e（"缺省"且未钉住的头不在表中）。</summary>
    public IReadOnlyDictionary<int, long> Effective { get; }

    /// <summary>已取整的头（W-MT-003）。</summary>
    public IReadOnlyList<int> Rounded { get; }

    public IReadOnlyList<int> Pinned { get; }

    public IReadOnlyList<ObjectGridPlan> Objects { get; }

    public IReadOnlyList<GridPlanIssue> Issues { get; }

    /// <summary>T_max = min_{用到的头}(0.75 · d_e)（向下取整到 nm）。</summary>
    public long TowerLimitNm { get; }

    /// <summary>全部头（含不被区域组用到的）的规划值：原版规划后改写整份 <c>extruder_layer_height</c>，按区域合层的倍数按它求〔Lix apply_extruder_layer_height_plan〕。
    /// 不在表中的头规划值为 0（物体层高）。</summary>
    public IReadOnlyDictionary<int, long> AllEffective { get; internal init; } = new Dictionary<int, long>();

    /// <summary>全部头的输入（喷嘴径、最小层高；按头号），供按区域合层的倍数否决与 min_run。</summary>
    public IReadOnlyDictionary<int, HeadLayerInput> HeadInputs { get; internal init; } = new Dictionary<int, HeadLayerInput>();
}

/// <summary>网格规划与倍数 N_g。只读配置的纯函数，全部为整数 nm 运算；P2 与 P3 调用同一个函数（P2 判错误与警告，P3 据此成段并断言结果一致）。</summary>
public static class GridLayerPlanner
{
    public const long QuantumNm = 5_000;

    public const long ToleranceStartNm = 10_000;

    public const long FloorLowerBoundNm = 20_000;

    public static GridPlan Plan(GridPlanInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.LayerNm <= 0 || input.FirstLayerNm <= 0)
        {
            throw new ArgumentException("layer heights must be > 0 (S-SLC-001 3.2.1 is checked before planning)", nameof(input));
        }

        var heads = new SortedDictionary<int, HeadLayerInput>();
        foreach (HeadLayerInput h in input.UsedHeads)
        {
            if (h.NozzleNm <= 0)
            {
                throw new ArgumentException("nozzle diameter must be > 0", nameof(input));
            }

            if (!heads.TryAdd(h.Head, h with { PreferredNm = Math.Max(0, h.PreferredNm) }))
            {
                throw new ArgumentException("head listed twice: " + h.Head.ToString(System.Globalization.CultureInfo.InvariantCulture), nameof(input));
            }
        }

        var issues = new List<GridPlanIssue>();
        long towerLimit = long.MaxValue;
        foreach (HeadLayerInput h in heads.Values)
        {
            towerLimit = Math.Min(towerLimit, h.NozzleNm * 3 / 4);
        }

        bool enabled = false;
        foreach (HeadLayerInput h in heads.Values)
        {
            enabled |= h.PreferredNm > 0;
        }

        if (!enabled)
        {
            return new GridPlan(GridPlanMode.Disabled, input.LayerNm, new Dictionary<int, long>(), [], [], [], issues, towerLimit);
        }

        long h0 = input.LayerNm;
        long dMin = long.MaxValue;
        foreach (HeadLayerInput h in heads.Values)
        {
            dMin = Math.Min(dMin, h.NozzleNm);
        }

        // 预裁剪：h_e > d_e 时规划用 ⌊d_e / q⌋ · q，并报 MTV-2（错误，不放行）。
        var planning = new SortedDictionary<int, long>();
        foreach (HeadLayerInput h in heads.Values)
        {
            if (h.PreferredNm <= 0)
            {
                continue;
            }

            // 精确模式下不在 5 µm 量子上的 h_e 照原版就近取到量子（见下方精确网格），就位后报 W-MT-003。
            long v = h.PreferredNm;
            if (v > h.NozzleNm)
            {
                v = h.NozzleNm / QuantumNm * QuantumNm;
                issues.Add(new GridPlanIssue("MTV-2", true, -1, null, "extruder_layer_height", Msg("MTV-2", ("head", Head(h.Head)), ("preferred", Mm(h.PreferredNm)))));
            }

            planning[h.Head] = v;
        }

        // 网格推导用的头集合：全部头；用到的头取同一份输入。不用的头 h_e > d_e 时照原版就近取到喷嘴径以下的量子、不报。
        var gridHeads = new SortedDictionary<int, HeadLayerInput>(heads);
        foreach (HeadLayerInput h in input.AllHeads ?? [])
        {
            if (h.NozzleNm > 0)
            {
                gridHeads.TryAdd(h.Head, h with { PreferredNm = Math.Max(0, h.PreferredNm) });
            }
        }

        var gridPlanning = new SortedDictionary<int, long>(planning);
        foreach (HeadLayerInput h in gridHeads.Values)
        {
            if (h.PreferredNm > 0 && !gridPlanning.ContainsKey(h.Head))
            {
                gridPlanning[h.Head] = h.PreferredNm > h.NozzleNm ? h.NozzleNm / QuantumNm * QuantumNm : h.PreferredNm;
            }
        }

        long gridDMin = dMin;
        foreach (HeadLayerInput h in gridHeads.Values)
        {
            gridDMin = Math.Min(gridDMin, h.NozzleNm);
        }

        bool hasDefault = false;
        foreach (HeadLayerInput h in gridHeads.Values)
        {
            hasDefault |= h.PreferredNm <= 0;
        }

        GridPlanMode mode;
        long grid;
        bool searchFailed = false;
        if (PassThrough(h0, gridHeads.Values, gridPlanning))
        {
            mode = GridPlanMode.PassThrough;
            grid = h0;
        }
        else if (input.Exact)
        {
            mode = GridPlanMode.Exact;
            // 精确模式：c = gcd(round(h_e / q))，量子数四舍五入（半数远离零）〔Lix conforming_object_layer_height：lround(h / 0.005)〕。
            long c = 0;
            foreach (long v in gridPlanning.Values)
            {
                c = Gcd(c, Math.Max(1, (v + (QuantumNm / 2)) / QuantumNm));
            }

            if (gridPlanning.Count == 0)
            {
                c = Gcd(c, h0 / QuantumNm);
            }

            grid = LargestDivisorGrid(c, gridDMin) ?? QuantumNm;
        }
        else
        {
            mode = GridPlanMode.Tolerance;
            (grid, searchFailed) = ToleranceGrid(h0, gridHeads.Values, gridPlanning, hasDefault, gridDMin);
        }

        if (grid % QuantumNm != 0)
        {
            throw new InvalidOperationException("internal error: layer grid is not on the 5 µm quantum (S-MT-001 v0.5h 3.1.3)");
        }

        var effective = new SortedDictionary<int, long>();
        var rounded = new List<int>();
        var pinned = new List<int>();
        foreach (HeadLayerInput h in heads.Values)
        {
            if (h.PreferredNm > 0)
            {
                long e = mode == GridPlanMode.PassThrough ? planning[h.Head] : Place(planning[h.Head], grid, h.NozzleNm);
                effective[h.Head] = e;
                if (e != h.PreferredNm)
                {
                    rounded.Add(h.Head);
                }
            }
            else if (mode != GridPlanMode.PassThrough && grid < h0 && h.NozzleNm >= grid)
            {
                effective[h.Head] = Place(h0, grid, h.NozzleNm);
                pinned.Add(h.Head);
            }
        }

        foreach (KeyValuePair<int, long> kv in effective)
        {
            if (kv.Value % QuantumNm != 0)
            {
                throw new InvalidOperationException("internal error: effective layer height is not on the 5 µm quantum (S-MT-001 v0.5h 3.1.3)");
            }
        }

        // 全部头的规划值：不用的头同样就位、缺省头同样钉住（原版规划后改写整份 extruder_layer_height）。
        var allEffective = new SortedDictionary<int, long>();
        foreach (HeadLayerInput h in gridHeads.Values)
        {
            if (h.PreferredNm > 0)
            {
                allEffective[h.Head] = mode == GridPlanMode.PassThrough ? gridPlanning[h.Head] : Place(gridPlanning[h.Head], grid, h.NozzleNm);
            }
            else if (mode != GridPlanMode.PassThrough && grid < h0 && h.NozzleNm >= grid)
            {
                allEffective[h.Head] = Place(h0, grid, h.NozzleNm);
            }
        }

        foreach (int e in rounded)
        {
            issues.Add(new GridPlanIssue("W-MT-003", false, -1, null, "extruder_layer_height", Msg("W-MT-003", ("head", Head(e)), ("from", Mm(heads[e].PreferredNm)), ("to", Mm(effective[e])))));
        }

        if (searchFailed)
        {
            issues.Add(new GridPlanIssue("W-MT-006", false, -1, null, "extruder_layer_height", Msg("W-MT-006", ("grid", Mm(grid)))));
        }

        var objects = new List<ObjectGridPlan>();
        var mtv9 = new SortedSet<int>();
        foreach (ObjectLayerInput o in input.Objects)
        {
            long go = grid;
            if (o.LayerOverrideNm is long ho && ho > 0)
            {
                go = ObjectGrid(ho, allEffective, gridDMin);
            }

            var groups = new List<GroupGridPlan>();
            foreach (GroupLayerInput g in o.Groups)
            {
                if (!heads.TryGetValue(g.Head, out HeadLayerInput head))
                {
                    throw new ArgumentException("group head not among the used heads", nameof(input));
                }

                (int n, MultipleVeto veto) = Multiple(g, head, effective, heads, go);
                long aMax = 0;
                foreach (int rh in g.RegionHeads)
                {
                    if (heads.TryGetValue(rh, out HeadLayerInput rhInput) && rhInput.MinLayerNm is long am)
                    {
                        aMax = Math.Max(aMax, am);
                    }
                }

                long outer = 0;
                foreach ((string key, long width) in g.LineWidths)
                {
                    if (key == "outer_wall_line_width")
                    {
                        outer = width;
                    }
                }

                groups.Add(new GroupGridPlan(g.Key, g.Head, n, veto, aMax) { OuterWallWidthNm = outer > 0 ? outer : head.NozzleNm });
                if (veto == MultipleVeto.RegionNozzle)
                {
                    issues.Add(new GridPlanIssue("W-MT-002", false, o.Index.Value, o.Name, "extruder_layer_height", Msg("W-MT-002", ("head", Head(g.Head)), ("object", o.Name))));
                }

                if (effective.TryGetValue(g.Head, out long eh) && (eh % go) != 0)
                {
                    long suggest = Gcd(eh, go);
                    issues.Add(new GridPlanIssue("MTV-1", true, o.Index.Value, o.Name, "extruder_layer_height", Msg("MTV-1", ("head", Head(g.Head)), ("effective", Mm(eh)), ("grid", Mm(go)), ("suggested", Mm(suggest)))));
                }

                long segment = n * go;
                foreach ((string key, long width) in g.LineWidths)
                {
                    if (width <= segment)
                    {
                        issues.Add(new GridPlanIssue("MTV-8", true, o.Index.Value, o.Name, key, Msg("MTV-8", ("width", Mm(width)), ("segment", Mm(segment)))));
                    }
                }

                long maxLayer = MaxLayer(head);
                if (segment > maxLayer && n > 1)
                {
                    issues.Add(new GridPlanIssue("W-MT-001", false, o.Index.Value, o.Name, "extruder_layer_height", Msg("W-MT-001", ("segment", Mm(segment)), ("head", Head(g.Head)), ("object", o.Name), ("max", Mm(maxLayer)))));
                }

                if (input.TowerEnabled && segment > towerLimit)
                {
                    issues.Add(new GridPlanIssue("MTV-11", true, o.Index.Value, o.Name, "extruder_layer_height", Msg("MTV-11", ("segment", Mm(segment)), ("head", Head(g.Head)), ("object", o.Name), ("limit", Mm(towerLimit)))));
                }

                foreach (int rh in g.RegionHeads)
                {
                    if (heads.TryGetValue(rh, out HeadLayerInput r) && (r.MinLayerNm is not long a || a <= 0))
                    {
                        mtv9.Add(rh);
                    }
                }
            }

            if (input.TowerEnabled && go > towerLimit)
            {
                issues.Add(new GridPlanIssue("MTV-10", true, o.Index.Value, o.Name, "extruder_layer_height", Msg("MTV-10", ("grid", Mm(go)), ("object", o.Name), ("limit", Mm(towerLimit)))));
            }

            objects.Add(new ObjectGridPlan(o.Index, go, groups));
        }

        foreach (int e in mtv9)
        {
            HeadLayerInput h = heads[e];
            issues.Add(new GridPlanIssue("MTV-9", true, -1, null, "min_layer_height", Msg("MTV-9.missing", ("head", Head(e)))));
        }

        return new GridPlan(mode, grid, effective, rounded, pinned, objects, Ordered(issues), towerLimit) { AllEffective = allEffective, HeadInputs = gridHeads };
    }

    /// <summary>b_e：`max_layer_height` = 0（含缺失）时取 0.75 × d_e。</summary>
    public static long MaxLayer(HeadLayerInput head) => head.MaxLayerNm > 0 ? head.MaxLayerNm : head.NozzleNm * 3 / 4;

    private static bool PassThrough(long h, SortedDictionary<int, HeadLayerInput>.ValueCollection heads, SortedDictionary<int, long> planning)
    {
        if (h % QuantumNm != 0)
        {
            return false;
        }

        foreach (HeadLayerInput e in heads)
        {
            if (e.PreferredNm > 0)
            {
                if (e.PreferredNm % h != 0 || e.PreferredNm > e.NozzleNm || planning[e.Head] != e.PreferredNm)
                {
                    return false;
                }
            }
            else if (e.NozzleNm < h)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>容差模式；全部轮次都找不到时 G = top（第二项为 true）。</summary>
    private static (long Grid, bool Failed) ToleranceGrid(long h, SortedDictionary<int, HeadLayerInput>.ValueCollection heads, SortedDictionary<int, long> planning, bool hasDefault, long dMin)
    {
        long top = dMin;
        foreach (long v in planning.Values)
        {
            top = Math.Min(top, v);
        }

        long aMin = 0;
        foreach (HeadLayerInput e in heads)
        {
            if (e.MinLayerNm is long a && a > 0 && (aMin == 0 || a < aMin))
            {
                aMin = a;
            }
        }

        long floor = Math.Min(top, Math.Max(FloorLowerBoundNm, aMin / 2));
        var nozzles = new Dictionary<int, long>();
        foreach (HeadLayerInput e in heads)
        {
            nozzles[e.Head] = e.NozzleNm;
        }

        for (long tau = ToleranceStartNm; tau <= top; tau += Math.Max(ToleranceStartNm, QuantumNm))
        {
            // 候选网格 g 都在量子上（G mod q = 0）：从不大于 top 的最大量子值起扫。h_e 本身照原值参与 Fits 的比较，
            // 不先截断（容差模式下任何一步都不得先把原值截到量子）；top 不在量子上只因 h_e 或喷嘴直径不在量子上。
            for (long g = top / QuantumNm * QuantumNm; g >= floor && g > 0; g -= QuantumNm)
            {
                if (Fits(g, tau, planning, nozzles, hasDefault, h))
                {
                    return (g, false);
                }
            }
        }

        return (Math.Max(QuantumNm, top / QuantumNm * QuantumNm), true);
    }

    private static bool Fits(long g, long tau, SortedDictionary<int, long> planning, Dictionary<int, long> nozzles, bool hasDefault, long h)
    {
        foreach (KeyValuePair<int, long> kv in planning)
        {
            long n = RoundMultiple(kv.Value, g);
            if (Math.Abs((n * g) - kv.Value) > tau || n * g > nozzles[kv.Key])
            {
                return false;
            }
        }

        if (hasDefault)
        {
            long n = RoundMultiple(h, g);
            if (Math.Abs((n * g) - h) > Math.Max(tau, h / 10))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>n = max(1, ⌊x / g + 1/2⌋) = max(1, ⌊(2x + g) / (2g)⌋)（整数精确）。</summary>
    private static long RoundMultiple(long x, long g) => Math.Max(1, ((2 * x) + g) / (2 * g));

    /// <summary>n 取最近整数倍，n · G &gt; d_e 时递减到满足或 n = 1。</summary>
    private static long Place(long x, long g, long nozzle)
    {
        long n = RoundMultiple(x, g);
        while (n > 1 && n * g > nozzle)
        {
            n--;
        }

        return n * g;
    }

    /// <summary>物体网格〔Lix effective_object_layer_height〕：全部头的规划值中每个 &gt; 0 的都是 H_o 的整数倍时为 H_o；否则取它们（按量子四舍五入）
    /// 的最大公约数中不大于全部头最小喷嘴径的最大约数，不含 H_o；无解时为 H_o（MTV-1 由组检查给出）。</summary>
    private static long ObjectGrid(long ho, SortedDictionary<int, long> allEffective, long dMin)
    {
        bool allMultiples = true;
        long c = 0;
        foreach (long v in allEffective.Values)
        {
            if (v > 0)
            {
                allMultiples &= v >= ho && v % ho == 0;
                c = Gcd(c, (v + (QuantumNm / 2)) / QuantumNm);
            }
        }

        if (allMultiples)
        {
            return ho;
        }

        return LargestDivisorGrid(c, dMin) ?? ho;
    }

    /// <summary>G = max{k · q : k | c，k · q ≤ d_min}；不存在时为 null。</summary>
    private static long? LargestDivisorGrid(long c, long dMin)
    {
        long? best = null;
        for (long k = 1; k * k <= c; k++)
        {
            if (c % k != 0)
            {
                continue;
            }

            foreach (long d in (ReadOnlySpan<long>)[k, c / k])
            {
                if (d * QuantumNm <= dMin && (best is null || d * QuantumNm > best))
                {
                    best = d * QuantumNm;
                }
            }
        }

        return best;
    }

    private static (int Multiple, MultipleVeto Veto) Multiple(GroupLayerInput g, HeadLayerInput head, SortedDictionary<int, long> effective, SortedDictionary<int, HeadLayerInput> heads, long go)
    {
        if (!effective.TryGetValue(g.Head, out long e))
        {
            return (1, MultipleVeto.DefaultHead);
        }

        if (e > head.NozzleNm)
        {
            return (1, MultipleVeto.ExceedsNozzle);
        }

        long n = Math.Max(1, e / go);
        foreach (int rh in g.RegionHeads)
        {
            if (heads.TryGetValue(rh, out HeadLayerInput r) && r.NozzleNm < n * go)
            {
                return (1, MultipleVeto.RegionNozzle);
            }
        }

        return ((int)n, MultipleVeto.None);
    }

    private static List<GridPlanIssue> Ordered(List<GridPlanIssue> issues)
    {
        // 去重（同一物体、同一代码、同一消息只留一条），再按（物体序号，RuleOrder，消息）排序，与场景校验结果的排序一致。
        var seen = new HashSet<(int, string, string)>();
        var list = new List<GridPlanIssue>();
        foreach (GridPlanIssue i in issues)
        {
            if (seen.Add((i.ObjectOrder, i.Code, i.Message)))
            {
                list.Add(i);
            }
        }

        Collections.StableSort.Sort(list, Comparer<GridPlanIssue>.Create(static (x, y) =>
        {
            int c = x.ObjectOrder.CompareTo(y.ObjectOrder);
            c = c != 0 ? c : x.RuleOrder.CompareTo(y.RuleOrder);
            return c != 0 ? c : string.CompareOrdinal(x.Message, y.Message);
        }));
        return list;
    }

    private static long Gcd(long a, long b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    private static string Mm(long nm) => (nm / 1_000_000m).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    private static Messages.MessageText Msg(string code, params Messages.MessageArg[] args) => Messages.MessageTable.Text(code, args);

    /// <summary>喷头号（从 1 起）。</summary>
    private static string Head(int head) => (head + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
