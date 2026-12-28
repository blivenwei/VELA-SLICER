using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 悬垂可打印化（<c>make_overhang_printable</c>）〔照 Lix PrintObjectSlice.cpp <c>apply_conical_overhang</c>〕：
/// P4 单元运行之前，按实例自顶向下求每个区域组每层的锥体增量与扣减；P4 在零件归属之后、XY 补偿之前施加（区域 = (区域 − 扣减) ∪ 增量）。
/// </summary>
internal static class ConicalOverhang
{
    private const long EpsNm = 100;

    /// <summary>原版 ClipperSafetyOffset（10 nm）：从其他区域扣除时减数外扩。</summary>
    private const long SafetyNm = 10;

    /// <summary>一个 P4 槽位的锥体改动；<see cref="Parts"/> 为本组本层没有截面时借用的贡献零件（取自上方最近一层），有截面时为 null。</summary>
    internal sealed record Delta(PolygonSet Add, PolygonSet Remove, PartIndex[]? Parts)
    {
        /// <summary>
        /// 有组合的物体：本（实例，层）各打印区域改写后的截面，存在编号最小同伴的槽位上；此时 <see cref="Add"/> 为本层锥体增量之并
        /// （锥体这一步本层的直接输出，涂色输入与组合路径断言的 U_0 放宽都取它），<see cref="Remove"/> 为空。
        /// </summary>
        public Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>? Regions { get; init; }

        /// <summary>
        /// 多头独立层高的组合物体：本（实例，层区间）各区域被锥体扣去、又不在本区间任何区域内的部分（分给了层序不同的组的区域）；
        /// 组合路径断言的 U_0 减去它（同让出域不计入本单元）。其余情形为空。
        /// </summary>
        public PolygonSet GivenAway { get; init; } = PolygonSet.Empty;
    }

    /// <summary>
    /// 本层锥体一次逐区域处理成为区域边界的运算深度：上一层并 merged（2）、孔保留差（1）、内缩（1）、
    /// 与本区域求交（1）、并入本区域（1），被其他区域扣减（减数外扩 1、差 1），取 8。不逐层递推。
    /// </summary>
    internal const int ConeOpDepth = 8;

    /// <summary>
    /// 求全部实例的锥体改动（按 P4 槽位）。没有实例开启时返回 null。同一实例各组层序不同时取 P3 规划在细层上求出的结果（<see cref="SlicePlan.PlannedCones"/>、<see
    /// cref="SlicePlan.PlannedComboCones"/>），没有时判不支持（<see cref="SliceErrorCode.UnsupportedConicalOverhang"/>，防御）。
    /// 有组合的物体按打印区域求：<paramref name="comboOf"/> 求一个（实例，层）墙组合并之前的各区域，开关按各区域表项的视图 <paramref name="entryView"/>（为空时按区域组），角度、孔面积与层高按
    /// <paramref name="regionView"/>。
    /// </summary>
    public static Dictionary<int, Delta>? Compute(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf, int maxParallel, CancellationToken ct,
        Action<int, Interlocking.InterlockingStep.ComboSink>? comboOf = null, Func<RegionConfigRef, ConfigView>? entryView = null, Func<RegionGroupKey, ConfigView>? regionView = null,
        int entryCount = 0)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(parametersOf);
        var instances = new SortedDictionary<(int Obj, int Inst), List<GroupPlan>>();
        foreach (GroupPlan g in plan.Groups)
        {
            if (g.Planned is not null || plan.IsCopy(g))
            {
                continue; // 按区域合层的实例已在细层影子规划上做过；副本取来源的结果
            }

            var key = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
            if (!instances.TryGetValue(key, out List<GroupPlan>? list))
            {
                list = [];
                instances[key] = list;
            }

            list.Add(g);
        }

        bool anyEntry = false; // 某个区域表项开了开关（修饰体 / 高度范围上单独开）
        for (int e = 0; entryView is not null && e < entryCount && !anyEntry; e++)
        {
            anyEntry = SwitchOf(entryView(new RegionConfigRef(e)));
        }

        var jobs = new List<(List<GroupPlan> Groups, RegionParameters[] Params)>();
        var comboJobs = new List<(List<GroupPlan> Groups, RegionParameters Params)>();
        var plannedJobs = new List<Dictionary<int, Delta>>();
        var comboPlanned = new List<Dictionary<int, Dictionary<Interlocking.ComboKey, ComboDelta>>>();
        foreach (List<GroupPlan> groups in instances.Values)
        {
            var ps = new RegionParameters[groups.Count];
            bool any = false;
            for (int j = 0; j < groups.Count; j++)
            {
                ps[j] = parametersOf(groups[j].Key);
                any |= ps[j].ConicalOverhang;
            }

            ObjectIndex objOf = groups[0].Key.ObjectIndex;
            if (comboOf is not null && SlicingStages.UsesCombos(plan.Settings, objOf) && (any || anyEntry))
            {
                // 组合物体按打印区域（7.3）：角度、孔面积与层高为物体类，按区域组 0 的视图读（开关关着时也读）。
                RegionParameters p0 = regionView is null ? ps[0] : RegionParameters.WithConicalKeys(ps[0], regionView(groups[0].Key));
                if (p0.ConicalAngleDeg == 90.0)
                {
                    continue;
                }

                // 多头独立层高下有合层的组（N > 1）：P3 规划已在细层上按打印区域求出锥体、换算到各（实例，层区间）的槽位
                // 〔照 Lix：apply_conical_overhang 在 slices_to_regions 之后、slice() 合层之前，对每个细层的各区域做〕；
                // 这里只把增量与扣减施加到 P4 组合剖分的各区域上。规划没有结果（各表项开关都关、或锥体没有改动）时不做。
                if (plan.Settings.MultiHead is { Enabled: true } && groups.Exists(g => g.LayerMultiple > 1))
                {
                    if (plan.PlannedComboCones is not null && plan.PlannedComboCones.TryGetValue((objOf.Value, groups[0].Key.Instance.Value), out Dictionary<int, Dictionary<Interlocking.ComboKey, ComboDelta>>? plannedCombo))
                    {
                        comboPlanned.Add(plannedCombo);
                    }

                    continue;
                }

                for (int j = 1; j < groups.Count; j++)
                {
                    if (!SameLayers(groups[0], groups[j]))
                    {
                        throw Unsupported(objOf, "layers");
                    }
                }

                comboJobs.Add((groups, p0));
                continue;
            }

            // 角度与孔面积为物体类键，取组 0（同一物体各组相同）；90° 时整步不做。
            // 各组同一表项且为减料体时原版 Layer::merged 为空、锥体不改任何区域〔照 Lix Layer.cpp、PrintObjectSlice.cpp〕。
            if (!any || ps[0].ConicalAngleDeg == 90.0 || SlicingStages.UniformMergeMask(plan.Settings, groups[0].Key, [], 1) is not null)
            {
                continue;
            }

            ObjectIndex obj = groups[0].Key.ObjectIndex;
            if (plan.PlannedCones is not null && plan.PlannedCones.TryGetValue((obj.Value, groups[0].Key.Instance.Value), out Dictionary<int, Delta>? planned))
            {
                // 多头独立层高：P3 规划已在细层上、成段之前求出锥体，并换算到各槽位〔照 Lix：早于 slice() 合层〕。
                plannedJobs.Add(planned);
                continue;
            }

            for (int j = 1; j < groups.Count; j++)
            {
                if (!SameLayers(groups[0], groups[j]))
                {
                    throw Unsupported(obj, "layers");
                }
            }

            jobs.Add((groups, ps));
        }

        if (jobs.Count == 0 && comboJobs.Count == 0 && plannedJobs.Count == 0 && comboPlanned.Count == 0)
        {
            return null;
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
        var captured = new IReadOnlyList<Interlocking.ComboSlice>[plan.Layers.UnitCount];
        var slots = new List<int>();
        foreach ((List<GroupPlan> groups, _) in comboJobs)
        {
            for (int l = 0; l < groups[0].Layers.Count; l++)
            {
                slots.Add(plan.Layers.Slot(new RegionGroupId(groups[0].Id), l));
            }
        }

        foreach (Dictionary<int, Dictionary<Interlocking.ComboKey, ComboDelta>> planned in comboPlanned)
        {
            foreach (KeyValuePair<int, Dictionary<Interlocking.ComboKey, ComboDelta>> kv in planned)
            {
                slots.Add(kv.Key); // 各槽位并行捕获、互不依赖，次序无关
            }
        }

        Parallel.For(0, slots.Count, options, k => comboOf!(slots[k], (slot, regions) => captured[slot] = regions));
        var results = new Dictionary<int, Delta>[jobs.Count + comboJobs.Count];
        Parallel.For(0, results.Length, options, j => results[j] = j < jobs.Count
            ? Instance(plan, p3, jobs[j].Groups, jobs[j].Params, ct)
            : ComboInstance(plan, comboJobs[j - jobs.Count].Groups, comboJobs[j - jobs.Count].Params, captured, entryView, ct));
        var all = new Dictionary<int, Delta>();
        foreach (Dictionary<int, Delta> r in results.Concat(plannedJobs))
        {
            foreach (KeyValuePair<int, Delta> kv in r)
            {
                all[kv.Key] = kv.Value;
            }
        }

        foreach (Dictionary<int, Dictionary<Interlocking.ComboKey, ComboDelta>> planned in comboPlanned)
        {
            foreach (KeyValuePair<int, Dictionary<Interlocking.ComboKey, ComboDelta>> kv in planned)
            {
                all[kv.Key] = ApplyComboDeltas(captured[kv.Key], kv.Value, ct);
            }
        }

        return all;
    }

    internal static SlicingException Unsupported(ObjectIndex obj, string variant) =>
        SlicingException.Unsupported("E-SLC-UNSUPPORTED-CONICAL-OVERHANG." + variant, "make_overhang_printable", "1", ("object", obj.Value.ToString(CultureInfo.InvariantCulture)));

    private static bool SameLayers(GroupPlan a, GroupPlan b)
    {
        if (a.Layers.Count != b.Layers.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Layers.Count; i++)
        {
            if (a.Layers[i].TopNm != b.Layers[i].TopNm || a.Layers[i].BottomNm != b.Layers[i].BottomNm)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>一个实例自顶向下的锥体传递。各组按组序，即原版的区域序。</summary>
    private static Dictionary<int, Delta> Instance(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, List<GroupPlan> groups, RegionParameters[] ps, CancellationToken ct)
    {
        var geo = new Infill.InfillGeometry(null, ct);
        IRegionBoolean boolean = plan.Settings.Boolean;
        int n = groups[0].Layers.Count;
        int m = groups.Count;
        var cur = new PolygonSet[m][];
        var add = new PolygonSet[m][];
        var rem = new PolygonSet[m][];
        var parts = new PartIndex[]?[m][];
        var hasOwn = new bool[m][];
        for (int g = 0; g < m; g++)
        {
            cur[g] = new PolygonSet[n];
            add[g] = new PolygonSet[n];
            rem[g] = new PolygonSet[n];
            parts[g] = new PartIndex[]?[n];
            hasOwn[g] = new bool[n];
        }

        // 起点：各组各层的 O = ⋃可打印 − ⋃负体积；同层按组序减去序号更小的组（近似 P4 的零件归属）。
        for (int i = 0; i < n; i++)
        {
            var prior = new List<PolygonSet>();
            for (int g = 0; g < m; g++)
            {
                SliceRawResult raw = p3[plan.Layers.Slot(new RegionGroupId(groups[g].Id), i)];
                (PolygonSet own, PartIndex[] contributing) = SlicingStages.OwnOf(boolean, raw.Parts.ToArray());
                hasOwn[g][i] = own.Count > 0;
                parts[g][i] = contributing.Length > 0 ? contributing : null;
                cur[g][i] = prior.Count == 0 ? own : geo.Diff(own, geo.Union(prior));
                add[g][i] = PolygonSet.Empty;
                rem[g][i] = PolygonSet.Empty;
                prior.Add(own);
            }
        }

        var on = new bool[m];
        for (int g = 0; g < m; g++)
        {
            on[g] = ps[g].ConicalOverhang; // 原版按上一层该区域的开关；本引擎同组各层同一配置
        }

        Propagate(geo, ps[0], cur, add, rem, parts, on, ct);

        var result = new Dictionary<int, Delta>();
        for (int g = 0; g < m; g++)
        {
            for (int i = 0; i < n; i++)
            {
                if (add[g][i].Count > 0 || rem[g][i].Count > 0)
                {
                    result[plan.Layers.Slot(new RegionGroupId(groups[g].Id), i)] = new Delta(add[g][i], rem[g][i], hasOwn[g][i] ? null : parts[g][i]);
                }
            }
        }

        return result;
    }

    /// <summary>细层锥体的结果（<see cref="PropagateFine"/>）：各组各细层的起点（按组序减去前面的组之后）、锥体之后的区域、增量与扣减。</summary>
    internal sealed record FineResult(PolygonSet[][] Base, PolygonSet[][] Cur, PolygonSet[][] Add, PolygonSet[][] Remove);

    /// <summary>
    /// 多头独立层高时在实例的细网格上做锥体〔照 Lix：apply_conical_overhang 在 slice_volumes 内对物体全部细层做，早于合层〕。
    /// <paramref name="own"/>[g][f] 为组 g 细层 f 的 F（可打印之并减负体积）；起点同 <see cref="Instance"/>，传递同 <see cref="Propagate"/>。
    /// </summary>
    internal static FineResult PropagateFine(RegionParameters p0, PolygonSet[][] own, bool[] on, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(p0);
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(on);
        var geo = new Infill.InfillGeometry(null, ct);
        int m = own.Length;
        int n = m == 0 ? 0 : own[0].Length;
        var start = new PolygonSet[m][];
        var cur = new PolygonSet[m][];
        var add = new PolygonSet[m][];
        var rem = new PolygonSet[m][];
        var parts = new PartIndex[]?[m][];
        for (int g = 0; g < m; g++)
        {
            start[g] = new PolygonSet[n];
            cur[g] = new PolygonSet[n];
            add[g] = new PolygonSet[n];
            rem[g] = new PolygonSet[n];
            parts[g] = new PartIndex[]?[n];
        }

        for (int f = 0; f < n; f++)
        {
            var prior = new List<PolygonSet>();
            for (int g = 0; g < m; g++)
            {
                start[g][f] = prior.Count == 0 ? own[g][f] : geo.Diff(own[g][f], geo.Union(prior));
                cur[g][f] = start[g][f];
                add[g][f] = PolygonSet.Empty;
                rem[g][f] = PolygonSet.Empty;
                prior.Add(own[g][f]);
            }
        }

        Propagate(geo, p0, cur, add, rem, parts, on, ct);
        return new FineResult(start, cur, add, rem);
    }

    /// <summary>
    /// 自顶向下逐层逐区域的锥体传递：<paramref name="cur"/>[r][i] 为区域 r 第 i 层的截面（就地改写），
    /// <paramref name="add"/> / <paramref name="rem"/> 累计增量与扣减，<paramref name="parts"/> 本层没有零件的区域借上一层的；区域序即下标序。
    /// </summary>
    private static void Propagate(Infill.InfillGeometry geo, RegionParameters p0, PolygonSet[][] cur, PolygonSet[][] add, PolygonSet[][] rem, PartIndex[]?[][] parts, bool[] on,
        CancellationToken ct, bool[]? merge = null)
    {
        int m = cur.Length;
        int n = m == 0 ? 0 : cur[0].Length;
        double tan = Math.Tan(p0.ConicalAngleDeg * Math.PI / 180.0);
        long d = (long)Math.Floor((tan * p0.ConicalLayerHeightNm) + 0.5); // d = tan(角度)·layer_height
        Int128 holeMax2 = (Int128)Math.Floor((p0.ConicalHoleMm2 * 1e12 * 2) + 0.5); // mm² → nm² 的二倍面积

        for (int i = n - 2; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var upperSets = new List<PolygonSet>(m);
            var currentSets = new List<PolygonSet>(m);
            List<PolygonSet>? upperMerged = merge is null ? null : new List<PolygonSet>(m);
            List<PolygonSet>? currentMerged = merge is null ? null : new List<PolygonSet>(m);
            bool anyOn = false;
            for (int g = 0; g < m; g++)
            {
                upperSets.Add(cur[g][i + 1]);
                currentSets.Add(cur[g][i]);
                anyOn |= cur[g][i].Count > 0 && on[g];
                if (merge is not null && merge[g])
                {
                    upperMerged!.Add(cur[g][i + 1]);
                    currentMerged!.Add(cur[g][i]);
                }
            }

            PolygonSet upperAll = geo.Union(upperSets);
            if (upperAll.Count == 0 || !anyOn)
            {
                continue; // 上一层为空，或本层全部区域都空或未开
            }

            // 减料体不并入（merge[g] 为 false，照原版）〔Lix Layer.cpp〕。
            PolygonSet upper = Merged(geo, upperMerged is null ? upperAll : geo.Union(upperMerged));
            PolygonSet current = Merged(geo, geo.Union(currentMerged ?? currentSets));
            if (holeMax2 > 0)
            {
                upper = KeepCoveredHoles(geo, upper, current, holeMax2);
            }

            PolygonSet shrunk = geo.OffsetMiter(upper, -d);
            for (int g = 0; g < m; g++)
            {
                if (!on[g])
                {
                    continue;
                }

                PolygonSet p = DropCovered(geo, geo.Inter(cur[g][i + 1], shrunk), current);
                if (p.Count == 0)
                {
                    continue;
                }

                cur[g][i] = geo.Union([cur[g][i], p]);
                add[g][i] = geo.Union([add[g][i], p]);
                parts[g][i] ??= parts[g][i + 1];
                PolygonSet mask = geo.OffsetMiter(p, SafetyNm);
                for (int h = 0; h < m; h++)
                {
                    if (h == g)
                    {
                        continue;
                    }

                    cur[h][i] = geo.Diff(cur[h][i], mask);
                    add[h][i] = geo.Diff(add[h][i], mask);
                    rem[h][i] = geo.Union([rem[h][i], mask]);
                }
            }
        }
    }

    /// <summary>
    /// 有组合的物体的一个实例：各层墙组合并之前的区域按身份收齐（某层没有的取空），区域序同 D-ILB-001，开关按各区域表项；
    /// 结果按（层的编号最小同伴槽位）存为 <see cref="Delta.Regions"/>（改写过的区域的新截面）与本层增量之并。
    /// </summary>
    private static Dictionary<int, Delta> ComboInstance(SlicePlan plan, List<GroupPlan> groups, RegionParameters p0, IReadOnlyList<Interlocking.ComboSlice>[] captured,
        Func<RegionConfigRef, ConfigView>? entryView, CancellationToken ct)
    {
        int n = groups[0].Layers.Count;
        var slotAt = new int[n];
        var found = new SortedDictionary<Interlocking.ComboKey, ComboResult>(Comparer<Interlocking.ComboKey>.Create(Interlocking.InterlockingStep.CompareKeys));
        for (int i = 0; i < n; i++)
        {
            slotAt[i] = plan.Layers.Slot(new RegionGroupId(groups[0].Id), i);
            foreach (Interlocking.ComboSlice c in captured[slotAt[i]])
            {
                found.TryAdd(Interlocking.ComboKey.Of(c.Combo), c.Combo);
            }
        }

        var keys = new List<Interlocking.ComboKey>(found.Keys);
        int m = keys.Count;
        var on = new bool[m];
        bool anyOn = false;
        for (int r = 0; r < m; r++)
        {
            on[r] = entryView is null ? p0.ConicalOverhang : SwitchOf(entryView(new RegionConfigRef(keys[r].Config)));
            anyOn |= on[r];
        }

        var result = new Dictionary<int, Delta>();
        if (!anyOn)
        {
            return result;
        }

        var index = new Dictionary<Interlocking.ComboKey, int>(m);
        var cur = new PolygonSet[m][];
        var add = new PolygonSet[m][];
        var rem = new PolygonSet[m][];
        var parts = new PartIndex[]?[m][];
        var ops = new int[m][];
        for (int r = 0; r < m; r++)
        {
            index[keys[r]] = r;
            cur[r] = new PolygonSet[n];
            add[r] = new PolygonSet[n];
            rem[r] = new PolygonSet[n];
            parts[r] = new PartIndex[]?[n];
            ops[r] = new int[n];
            Array.Fill(cur[r], PolygonSet.Empty);
            Array.Fill(add[r], PolygonSet.Empty);
            Array.Fill(rem[r], PolygonSet.Empty);
        }

        for (int i = 0; i < n; i++)
        {
            foreach (Interlocking.ComboSlice c in captured[slotAt[i]])
            {
                int r = index[Interlocking.ComboKey.Of(c.Combo)];
                cur[r][i] = c.Region;
                parts[r][i] = c.Parts.Length > 0 ? c.Parts : null;
                ops[r][i] = c.OpCount;
            }
        }

        var geo = new Infill.InfillGeometry(null, ct);
        Propagate(geo, p0, cur, add, rem, parts, on, ct, MergeMask(keys, found));
        for (int i = 0; i < n; i++)
        {
            Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>? at = null;
            var adds = new List<PolygonSet>();
            for (int r = 0; r < m; r++)
            {
                if (add[r][i].Count == 0 && rem[r][i].Count == 0)
                {
                    continue;
                }

                adds.Add(add[r][i]);
                int k = Math.Max(ops[r][i], i + 1 < n ? ops[r][i + 1] : 0) + ConeOpDepth; // 本区域与上一层本区域捕获时的 k，加本层锥体深度（不逐层递推）
                at ??= [];
                at[keys[r]] = new Interlocking.ComboBeam(found[keys[r]], cur[r][i], parts[r][i] ?? [], k);
            }

            if (at is not null)
            {
                result[plan.Peers[slotAt[i]][0]] = new Delta(geo.Union(adds), PolygonSet.Empty, null) { Regions = at };
            }
        }

        return result;
    }

    /// <summary>
    /// 有组合的物体在细层上的锥体（<see cref="CombosOnFine"/>）：各区域（身份按 <see cref="Interlocking.InterlockingStep.CompareKeys"/> 排序）各细层的起点、锥体之后的截面、
    /// 增量、扣减、贡献零件与捕获时的运算计数 k。
    /// </summary>
    internal sealed record ComboFineResult(Interlocking.ComboKey[] Keys, ComboResult[] Combos, PolygonSet[][] Base, PolygonSet[][] Cur, PolygonSet[][] Add, PolygonSet[][] Remove,
        PartIndex[]?[][] Parts, int[][] Ops);

    /// <summary>一个（实例，层区间）上一个打印区域的锥体改动（多头独立层高，组合物体）：区域 = (区域 − 扣减) ∪ 增量；本层没有该区域时取增量，零件借 <see cref="Parts"/>。</summary>
    internal sealed record ComboDelta(ComboResult Combo, PolygonSet Add, PolygonSet Remove, PartIndex[] Parts, int OpCount);

    /// <summary>
    /// 有组合的物体在实例细网格上的锥体〔照 Lix：apply_conical_overhang 对 slices_to_regions 之后每个细层的各打印区域自顶向下做，早于 slice() 的 apply_extruder_layer_heights〕。
    /// <paramref name="byFine"/>[f] 为细层 f 墙组合并之前的各区域（P4 组合路径同一函数在细层上求），区域序、开关与传递同 <see cref="ComboInstance"/>。各区域开关都关、或没有任何改动时返回 null。
    /// </summary>
    internal static ComboFineResult? CombosOnFine(RegionParameters p0, IReadOnlyList<Interlocking.ComboSlice>[] byFine, Func<RegionConfigRef, bool> switchOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(p0);
        ArgumentNullException.ThrowIfNull(byFine);
        ArgumentNullException.ThrowIfNull(switchOf);
        int n = byFine.Length;
        var found = new SortedDictionary<Interlocking.ComboKey, ComboResult>(Comparer<Interlocking.ComboKey>.Create(Interlocking.InterlockingStep.CompareKeys));
        foreach (IReadOnlyList<Interlocking.ComboSlice> layer in byFine)
        {
            foreach (Interlocking.ComboSlice c in layer)
            {
                found.TryAdd(Interlocking.ComboKey.Of(c.Combo), c.Combo);
            }
        }

        Interlocking.ComboKey[] keys = [.. found.Keys];
        int m = keys.Length;
        var on = new bool[m];
        bool anyOn = false;
        for (int r = 0; r < m; r++)
        {
            on[r] = switchOf(new RegionConfigRef(keys[r].Config));
            anyOn |= on[r];
        }

        if (!anyOn)
        {
            return null;
        }

        var index = new Dictionary<Interlocking.ComboKey, int>(m);
        var start = new PolygonSet[m][];
        var cur = new PolygonSet[m][];
        var add = new PolygonSet[m][];
        var rem = new PolygonSet[m][];
        var parts = new PartIndex[]?[m][];
        var ops = new int[m][];
        for (int r = 0; r < m; r++)
        {
            index[keys[r]] = r;
            start[r] = new PolygonSet[n];
            cur[r] = new PolygonSet[n];
            add[r] = new PolygonSet[n];
            rem[r] = new PolygonSet[n];
            parts[r] = new PartIndex[]?[n];
            ops[r] = new int[n];
            Array.Fill(cur[r], PolygonSet.Empty);
            Array.Fill(add[r], PolygonSet.Empty);
            Array.Fill(rem[r], PolygonSet.Empty);
        }

        for (int f = 0; f < n; f++)
        {
            foreach (Interlocking.ComboSlice c in byFine[f])
            {
                int r = index[Interlocking.ComboKey.Of(c.Combo)];
                cur[r][f] = c.Region;
                parts[r][f] = c.Parts.Length > 0 ? c.Parts : null;
                ops[r][f] = c.OpCount;
            }
        }

        for (int r = 0; r < m; r++)
        {
            Array.Copy(cur[r], start[r], n);
        }

        var geo = new Infill.InfillGeometry(null, ct);
        Propagate(geo, p0, cur, add, rem, parts, on, ct, MergeMask(keys, found));
        bool changed = false;
        for (int r = 0; r < m && !changed; r++)
        {
            for (int f = 0; f < n && !changed; f++)
            {
                changed = add[r][f].Count > 0 || rem[r][f].Count > 0;
            }
        }

        return changed ? new ComboFineResult(keys, [.. keys.Select(k => found[k])], start, cur, add, rem, parts, ops) : null;
    }

    /// <summary>
    /// 把一个（实例，层区间）的组合锥体改动施加到 P4 组合剖分（墙组合并之前）的各区域上，结果同 <see cref="ComboInstance"/> 的形式（<see cref="Delta.Regions"/>
    /// 为改写过的区域，<see cref="Delta.Add"/> 为本层增量之并）。
    /// </summary>
    private static Delta ApplyComboDeltas(IReadOnlyList<Interlocking.ComboSlice>? regions, Dictionary<Interlocking.ComboKey, ComboDelta> deltas, CancellationToken ct)
    {
        var geo = new Infill.InfillGeometry(null, ct);
        var have = new Dictionary<Interlocking.ComboKey, Interlocking.ComboSlice>();
        foreach (Interlocking.ComboSlice c in regions ?? [])
        {
            have[Interlocking.ComboKey.Of(c.Combo)] = c;
        }

        var at = new Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>();
        var adds = new List<PolygonSet>();
        var removed = new List<PolygonSet>();
        var kept = new List<PolygonSet>();
        foreach (Interlocking.ComboSlice c in regions ?? [])
        {
            if (!deltas.ContainsKey(Interlocking.ComboKey.Of(c.Combo)))
            {
                kept.Add(c.Region);
            }
        }

        foreach (KeyValuePair<Interlocking.ComboKey, ComboDelta> kv in deltas.OrderBy(kv => kv.Key, Comparer<Interlocking.ComboKey>.Create(Interlocking.InterlockingStep.CompareKeys)))
        {
            ComboDelta d = kv.Value;
            adds.Add(d.Add);
            removed.Add(d.Remove);
            if (have.TryGetValue(kv.Key, out Interlocking.ComboSlice c))
            {
                PolygonSet region = geo.Union([geo.Diff(c.Region, d.Remove), d.Add]);
                at[kv.Key] = new Interlocking.ComboBeam(c.Combo, region, c.Parts.Length > 0 ? c.Parts : d.Parts, Math.Max(c.OpCount, d.OpCount));
            }
            else
            {
                at[kv.Key] = new Interlocking.ComboBeam(d.Combo, d.Add, d.Parts, d.OpCount);
            }
        }

        foreach (KeyValuePair<Interlocking.ComboKey, Interlocking.ComboBeam> kv in at)
        {
            kept.Add(kv.Value.Region);
        }

        return new Delta(geo.Union(adds), PolygonSet.Empty, null) { Regions = at, GivenAway = geo.Diff(geo.Union(removed), geo.Union(kept)) };
    }

    private static bool SwitchOf(ConfigView view) => SliceParameters.Require(view.GetBool("make_overhang_printable"), "make_overhang_printable");

    /// <summary>各组合区域是否并入原版 <c>Layer::merged</c>（减料体不并入，<see cref="ComboResult.EmptyVolume"/>）；全部并入时为 null。</summary>
    private static bool[]? MergeMask(IReadOnlyList<Interlocking.ComboKey> keys, SortedDictionary<Interlocking.ComboKey, ComboResult> found)
    {
        bool[]? merge = null;
        for (int r = 0; r < keys.Count; r++)
        {
            if (found[keys[r]].EmptyVolume)
            {
                if (merge is null)
                {
                    merge = new bool[keys.Count];
                    Array.Fill(merge, true);
                }

                merge[r] = false;
            }
        }

        return merge;
    }

    /// <summary>
    /// 原版 <c>layer->merged(SCALED_EPSILON)</c>〔照 Lix PrintObjectSlice.cpp、Layer.cpp〕：各区域截面外扩 ε 后求并，偏置量非 0 时<b>不收回</b>（只有 <c>merged(0)</c> 才先外扩后收回）。
    /// <paramref name="a"/>
    /// 为调用方已求并的区域截面（互不重叠，先并后外扩与逐区域外扩后求并相同）。原版只并入非空配置的区域（<c>bottom_shell_layers</c>、<c>top_shell_layers</c>、<c>sparse_infill_density</c>、<c>wall_loops</c>
    /// 任一 &gt; 0）：
    /// 调用方（<see cref="Propagate"/> 的 <c>merge</c>）先去掉"减料体"区域（<see cref="ComboResult.EmptyVolume"/>）；按组的路径该表项为减料体时整步不做（<see
    /// cref="SlicingStages.UniformMergeMask"/>）。
    /// </summary>
    private static PolygonSet Merged(Infill.InfillGeometry geo, PolygonSet a) => a.Count == 0 ? a : geo.OffsetMiter(a, EpsNm);

    /// <summary>
    /// 孔保留：本层并中面积小于上限的孔，若上一层并整块盖住它（交与孔完全相同），从上一层并中减去这个孔，使孔不被锥体填掉。
    /// </summary>
    private static PolygonSet KeepCoveredHoles(Infill.InfillGeometry geo, PolygonSet upper, PolygonSet current, Int128 holeMax2)
    {
        for (int k = 0; k < current.Count; k++)
        {
            Polygon poly = current[k];
            for (int h = 0; h < poly.HoleCount; h++)
            {
                Point2[] ring = poly.Hole(h).ToArray();
                if (Int128.Abs(Predicates.SignedArea2(ring)) >= holeMax2)
                {
                    continue;
                }

                PolygonSet hole = PolygonSet.Create([(ring, Array.Empty<Point2[]>())]);
                PolygonSet with = geo.Inter(upper, hole);
                if (with.Count > 0 && geo.Diff(hole, with).Count == 0 && geo.Diff(with, hole).Count == 0)
                {
                    upper = geo.Diff(upper, hole);
                }
            }
        }

        return upper;
    }

    private static PolygonSet DropCovered(Infill.InfillGeometry geo, PolygonSet p, PolygonSet current)
    {
        if (p.Count == 0)
        {
            return p;
        }

        var keep = new List<Polygon>(p.Count);
        for (int k = 0; k < p.Count; k++)
        {
            if (geo.Diff(PolygonSet.Create([p[k]]), current).Count > 0)
            {
                keep.Add(p[k]);
            }
        }

        return keep.Count == p.Count ? p : PolygonSet.Create(keep);
    }
}
