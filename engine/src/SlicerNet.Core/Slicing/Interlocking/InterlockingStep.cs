using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing.Interlocking;

/// <summary>
/// 互锁梁改写后的 P4 区域（按槽位，补偿之前）；<see cref="Parts"/> 为本组本层没有贡献零件、却分到梁的槽位借用的零件（取最近一层的）。
/// </summary>
internal sealed record InterlockingOverrides(Dictionary<int, PolygonSet> Regions, Dictionary<int, PartIndex[]> Parts)
{
    /// <summary>有组合的物体：按（实例，层）编号最小的同伴槽位、区域身份交回改写后的区域（补偿之前）。</summary>
    public Dictionary<int, Dictionary<ComboKey, ComboBeam>> Combos { get; } = [];

    /// <summary>无组合的涂色物体：按（实例，层）编号最小的同伴槽位、涂色转移之后的区域身份交回改写后的区域（补偿之前）。</summary>
    public Dictionary<int, Dictionary<PaintKey, PaintBeam>> Painted { get; } = [];
}

/// <summary>无组合的涂色物体的一个打印区域的身份：所在区域组（组号）与用途耗材（原版按配置去重的打印区域，<c>get_create_region</c>）。</summary>
internal readonly record struct PaintKey(int Group, RoleFilaments Roles);

/// <summary>涂色转移之后、墙组合并之前的一个区域（P4 涂色路径的 <c>PaintPiece</c> 带所在组号）。</summary>
internal readonly record struct PaintSlice(PaintKey Key, PolygonSet Region, PartIndex[] Parts);

/// <summary>互锁梁改写后的一个涂色区域（无组合的涂色物体）：区域与贡献零件（本层原本为空时借最近一层的）。</summary>
internal sealed record PaintBeam(PolygonSet Region, PartIndex[] Parts);

/// <summary>有组合的物体的一个打印区域的身份：表项、区域耗材与用途耗材〔照 PrintApply.cpp〕。</summary>
internal readonly record struct ComboKey(int Config, FilamentId Filament, RoleFilaments Roles)
{
    public static ComboKey Of(ComboResult combo) => new(combo.Config.Index, combo.Filament, combo.Roles);
}

/// <summary>墙组合并之前的一个区域（P4 组合路径的 <c>ComboRegion</c>）：解析结果、截面、运算计数 k 与贡献零件。</summary>
internal readonly record struct ComboSlice(ComboResult Combo, PolygonSet Region, int OpCount, PartIndex[] Parts);

/// <summary>互锁梁改写后的一个区域：<see cref="OpCount"/> 为改写后的运算计数 k（见 <see cref="InterlockingStep.BeamOpDepth"/>）。</summary>
internal sealed record ComboBeam(ComboResult Combo, PolygonSet Region, PartIndex[] Parts, int OpCount);

/// <summary>
/// 互锁梁（<c>interlocking_beam</c>）〔照 Lix InterlockingGenerator.cpp、PrintObjectSlice.cpp〕：P4 单元运行之前按实例预算。
/// 先按 P4 单元的同一函数求出各组各层补偿之前的区域（零件归属、锥体之后），再对外墙耗材不同的组两两（组号升序）改写，P4 单元取改写后的区域做补偿。
/// 坐标在实例锚点 P_I 为原点的物体坐标中求（与闪电、螺旋等同）。
/// </summary>
internal static class InterlockingStep
{
    /// <summary>原版 EPSILON（1e-4）：梁宽小于它整步不做。</summary>
    private const double Epsilon = 1e-4;

    private const string OuterWallWidth = "outer_wall_line_width";

    /// <summary>
    /// 一对改写的运算链深度上界（多输入运算取各输入 k 的最大值加 1）：<see cref="InterlockingBeams.Apply"/> 中成为区域边界的最长链为细条处理约 12 次
    /// （开运算、边界外扩、三次求交、外扩、并、差、闭运算）加微结构 2 次（差、并），取 16 留余量。输入取两区域全部层 k 的最大值（体素格跨层）。
    /// </summary>
    internal const int BeamOpDepth = 16;

    public delegate void RegionSink(int slot, PolygonSet region, PartIndex[] parts);

    /// <summary>有组合的物体：一个（实例，层）墙组合并之前的全部区域（同伴求出的剖分相同，每实例每层只取一次）。</summary>
    public delegate void ComboSink(int slot, IReadOnlyList<ComboSlice> regions);

    /// <summary>无组合的涂色物体：一个（实例，层）涂色转移之后、墙组合并之前的全部区域（同伴求出的结果相同，每实例每层只取一次）。</summary>
    public delegate void PaintSink(int slot, IReadOnlyList<PaintSlice> regions);

    /// <summary>
    /// 求全部实例的互锁梁改写；没有实例要改写时返回 null。<paramref name="objectView"/> 为物体所在表项的视图（六键为物体类），
    /// <paramref name="regionView"/> 为区域组的视图（外墙线宽、喷嘴直径按外墙耗材的头读）；<paramref name="regionOf"/> 以 P4 单元的同一函数求一个槽位补偿之前的区域与贡献零件。
    /// 有组合的物体：<paramref name="comboOf"/> 以 P4 单元的同一函数求一个（实例，层）墙组合并之前的各区域，外墙线宽按各区域表项的视图
    /// <paramref name="entryView"/>（为空时取区域组的视图）；涂色物体的 <paramref name="comboOf"/> 交回涂色转移之后的区域。
    /// 无组合的涂色物体：<paramref name="paintedOf"/> 以 P4 单元的同一函数求一个（实例，层）涂色转移之后的各区域。
    /// </summary>
    public static InterlockingOverrides? Compute(SlicePlan plan, Func<RegionGroupKey, ConfigView> objectView, Func<RegionGroupKey, ConfigView> regionView,
        IReadOnlyDictionary<int, PaintInstance>? paint, Action<int, RegionSink> regionOf, int maxParallel, CancellationToken ct,
        Action<int, ComboSink>? comboOf = null, Func<RegionConfigRef, ConfigView>? entryView = null, Action<int, PaintSink>? paintedOf = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(objectView);
        ArgumentNullException.ThrowIfNull(regionView);
        ArgumentNullException.ThrowIfNull(regionOf);
        var instances = new SortedDictionary<(int Obj, int Inst), List<GroupPlan>>();
        var planned = new SortedDictionary<(int Obj, int Inst), List<GroupPlan>>();
        foreach (GroupPlan g in plan.Groups)
        {
            if (plan.IsCopy(g))
            {
                continue; // 副本取来源的结果
            }

            if (g.Planned is not null)
            {
                // 按区域合层的实例已在细层影子规划上做过，这里只保留原版的拒切条件（见下）。
                var pk = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
                if (!planned.TryGetValue(pk, out List<GroupPlan>? pl))
                {
                    pl = [];
                    planned[pk] = pl;
                }

                pl.Add(g);
                continue;
            }

            var key = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
            if (!instances.TryGetValue(key, out List<GroupPlan>? list))
            {
                list = [];
                instances[key] = list;
            }

            list.Add(g);
        }

        SliceSettings s = plan.Settings;
        // 按区域合层的实例：原版条件〔照 Print.cpp〕按打印区域判——某区域倍数 > 1 且物体区域多于一个时拒切。
        foreach (List<GroupPlan> groups in planned.Values)
        {
            if (Read(objectView(groups[0].Key)) is not null && groups.Exists(g => g.Planned!.Multiple > 1)
                && (groups.Count > 1 || SlicingStages.UsesCombos(s, groups[0].Key.ObjectIndex)))
            {
                throw Unsupported(groups[0].Key.ObjectIndex, "per_head");
            }
        }

        var jobs =new List<(List<GroupPlan> Groups, InterlockingSettings Settings, FilamentId[] OuterWall, long[] MinLine)>();
        var comboJobs = new List<(List<GroupPlan> Groups, InterlockingSettings Settings)>();
        var paintJobs = new List<(List<GroupPlan> Groups, InterlockingSettings Settings, PaintInstance Paint)>();
        foreach (List<GroupPlan> groups in instances.Values)
        {
            InterlockingSettings? read = Read(objectView(groups[0].Key));
            if (read is not { } settings)
            {
                continue;
            }

            ObjectIndex obj = groups[0].Key.ObjectIndex;
            PaintInstance? painted = paint is not null && paint.TryGetValue(groups[0].Id, out PaintInstance? p) ? p : null;

            // 每头层高 + 互锁梁原版拒切〔照 Print.cpp〕。涂色物体照原版做：梁在涂色转移之后的打印区域之间生成〔照 PrintObjectSlice.cpp〕。
            // 原版条件：物体有合层的区域（某区域倍数 > 1）且物体区域多于一个时拒切；倍数全为 1 或只有一个区域时照做。
            if (s.MultiHead is { Enabled: true } && groups.Exists(g => g.LayerMultiple > 1) && (groups.Count > 1 || SlicingStages.UsesCombos(s, obj)))
            {
                throw Unsupported(obj, "per_head");
            }

            if (SlicingStages.UsesCombos(s, obj))
            {
                // 组合：区域取墙组合并之前的各区域（原版的打印区域），配对在取得全部层的区域之后。
                for (int j = 1; j < groups.Count; j++)
                {
                    if (!SameLayers(groups[0], groups[j]))
                    {
                        throw Unsupported(obj, "layers");
                    }
                }

                if (comboOf is null)
                {
                    throw new InvalidOperationException("internal error: interlocking for an object with combos needs the combo capture (D-ILB-001 7.3)");
                }

                comboJobs.Add((groups, settings));
                continue;
            }

            if (painted is not null)
            {
                // 无组合的涂色物体：区域取涂色转移之后、墙组合并之前的各区域（原版的打印区域），配对在取得全部层的区域之后。
                for (int j = 1; j < groups.Count; j++)
                {
                    if (!SameLayers(groups[0], groups[j]))
                    {
                        throw Unsupported(obj, "layers");
                    }
                }

                if (paintedOf is null)
                {
                    throw new InvalidOperationException("internal error: interlocking for a painted object needs the paint capture (D-ILB-001 第 8 节)");
                }

                paintJobs.Add((groups, settings, painted));
                continue;
            }

            var outer = new FilamentId[groups.Count];
            var minLine = new long[groups.Count];
            bool anyPair = false;
            for (int j = 0; j < groups.Count; j++)
            {
                GroupPlan g = groups[j];
                if (j > 0 && !SameLayers(groups[0], g))
                {
                    throw Unsupported(obj, "layers");
                }

                // 区域的外墙耗材〔照 PrintRegion.cpp extruder(frExternalPerimeter)〕：无组合的物体同组各零件相同，取第一个可打印零件的。
                outer[j] = g.Printable.Length == 0 || g.Layers.Count == 0 ? g.Key.Filament
                    : s.Combos?.Resolve(obj, g.Layers[0].SliceZNm - g.LiftNm, new PartIndex(g.Printable[0]), [])?.Roles.OuterWall ?? g.Key.Filament;
                minLine[j] = MinLineOf(regionView(g.Key), s.Filaments.ToolOf(s.PlanFilament(outer[j])).Value, obj);
                for (int i = 0; i < j; i++)
                {
                    anyPair |= outer[i] != outer[j];
                }
            }

            if (!anyPair)
            {
                continue;
            }

            jobs.Add((groups, settings, outer, minLine));
        }

        if (jobs.Count == 0 && comboJobs.Count == 0 && paintJobs.Count == 0)
        {
            return null;
        }

        // 补偿之前的区域：按 P4 单元的同一函数逐槽位求（与 P4 单元的结果相同）；有组合的物体每层取第一个组的槽位。
        var slots = new List<int>();
        foreach ((List<GroupPlan> groups, _, _, _) in jobs)
        {
            foreach (GroupPlan g in groups)
            {
                for (int l = 0; l < g.Layers.Count; l++)
                {
                    slots.Add(plan.Layers.Slot(new RegionGroupId(g.Id), l));
                }
            }
        }

        int plain = slots.Count;
        foreach ((List<GroupPlan> groups, _) in comboJobs)
        {
            for (int l = 0; l < groups[0].Layers.Count; l++)
            {
                slots.Add(plan.Layers.Slot(new RegionGroupId(groups[0].Id), l));
            }
        }

        int combo = slots.Count;
        foreach ((List<GroupPlan> groups, _, _) in paintJobs)
        {
            for (int l = 0; l < groups[0].Layers.Count; l++)
            {
                slots.Add(plan.Layers.Slot(new RegionGroupId(groups[0].Id), l));
            }
        }

        var before = new PolygonSet[plan.Layers.UnitCount];
        var parts = new PartIndex[plan.Layers.UnitCount][];
        var captured = new IReadOnlyList<ComboSlice>[plan.Layers.UnitCount];
        var paintCaptured = new IReadOnlyList<PaintSlice>[plan.Layers.UnitCount];
        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
        For(slots.Count, options, k =>
        {
            if (k < plain)
            {
                regionOf(slots[k], (slot, region, p) =>
                {
                    before[slot] = region;
                    parts[slot] = p;
                });
            }
            else if (k < combo)
            {
                comboOf!(slots[k], (slot, regions) => captured[slot] = regions);
            }
            else
            {
                paintedOf!(slots[k], (slot, regions) => paintCaptured[slot] = regions);
            }
        });

        int firstPaint = jobs.Count + comboJobs.Count;
        var results = new InterlockingOverrides[firstPaint + paintJobs.Count];
        For(results.Length, options, j => results[j] = j < jobs.Count
            ? Instance(plan, jobs[j].Groups, jobs[j].Settings, jobs[j].OuterWall, jobs[j].MinLine, before, parts, ct)
            : j < firstPaint
            ? ComboInstance(plan, comboJobs[j - jobs.Count].Groups, comboJobs[j - jobs.Count].Settings, captured, regionView, entryView,
                paint is not null && paint.ContainsKey(comboJobs[j - jobs.Count].Groups[0].Id), ct)
            : PaintedInstance(plan, paintJobs[j - firstPaint].Groups, paintJobs[j - firstPaint].Settings, paintJobs[j - firstPaint].Paint, paintCaptured, regionView, ct));
        var all = new InterlockingOverrides([], []);
        foreach (InterlockingOverrides r in results)
        {
            foreach (KeyValuePair<int, PolygonSet> kv in r.Regions)
            {
                all.Regions[kv.Key] = kv.Value;
            }

            foreach (KeyValuePair<int, PartIndex[]> kv in r.Parts)
            {
                all.Parts[kv.Key] = kv.Value;
            }

            foreach (KeyValuePair<int, Dictionary<ComboKey, ComboBeam>> kv in r.Combos)
            {
                all.Combos[kv.Key] = kv.Value;
            }

            foreach (KeyValuePair<int, Dictionary<PaintKey, PaintBeam>> kv in r.Painted)
            {
                all.Painted[kv.Key] = kv.Value;
            }
        }

        return all.Regions.Count == 0 && all.Combos.Count == 0 && all.Painted.Count == 0 ? null : all;
    }

    private static InterlockingOverrides Instance(SlicePlan plan, List<GroupPlan> groups, InterlockingSettings settings, FilamentId[] outer, long[] minLine,
        PolygonSet[] before, PartIndex[][] parts, CancellationToken ct)
    {
        var geo = new InfillGeometry(null, ct);
        Point2 anchor = Anchor(plan, groups[0]);
        int layers = groups[0].Layers.Count;
        var slotOf = new int[groups.Count][];
        var regions = new PolygonSet[groups.Count][];
        for (int j = 0; j < groups.Count; j++)
        {
            slotOf[j] = new int[layers];
            regions[j] = new PolygonSet[layers];
            for (int l = 0; l < layers; l++)
            {
                slotOf[j][l] = plan.Layers.Slot(new RegionGroupId(groups[j].Id), l);
                regions[j][l] = Translate(before[slotOf[j][l]], -anchor.X, -anchor.Y);
            }
        }

        // 区域两两组合（i < j，组号升序），只处理外墙耗材不同的一对；各对依次就地改写，后一对看到前一对改写后的截面。
        var touched = new bool[groups.Count];
        for (int i = 0; i < groups.Count; i++)
        {
            for (int j = i + 1; j < groups.Count; j++)
            {
                if (outer[i] == outer[j])
                {
                    continue;
                }

                new InterlockingBeams(geo, settings, Math.Min(minLine[i], minLine[j])).Apply(regions[i], regions[j]);
                touched[i] = touched[j] = true;
            }
        }

        var output = new InterlockingOverrides([], []);
        for (int j = 0; j < groups.Count; j++)
        {
            if (!touched[j])
            {
                continue;
            }

            for (int l = 0; l < layers; l++)
            {
                int slot = slotOf[j][l];
                PolygonSet region = Translate(regions[j][l], anchor.X, anchor.Y);
                output.Regions[slot] = region;
                int[] own = slotOf[j];
                if (region.Count > 0 && parts[slot].Length == 0 && Borrow(layers, m => parts[own[m]], l) is { } borrowed)
                {
                    output.Parts[slot] = borrowed; // 本组本层只有对方让来的梁：借最近一层（并列取下方）的贡献零件
                }
            }
        }

        return output;
    }

    /// <summary>
    /// 有组合的物体的一个实例：各层墙组合并之前的区域按身份收齐（某层没有的取空），区域序为（表项，区域耗材，用途耗材）升序
    /// （表项按首次出现编号：零件 → 高度范围段 → 组合深度优先，与原版打印区域序同），外墙耗材不同的两两逐对就地改写，同 <see cref="Instance"/>。
    /// 涂色物体（<paramref name="painted"/>）的区域序为原版区域编号次序（<see cref="IRegionCombos.PaintRegions"/>：先各体积区域，再各涂色区域），
    /// 表里没有的排在后面、按上面的升序。
    /// </summary>
    private static InterlockingOverrides ComboInstance(SlicePlan plan, List<GroupPlan> groups, InterlockingSettings settings, IReadOnlyList<ComboSlice>[] captured,
        Func<RegionGroupKey, ConfigView> regionView, Func<RegionConfigRef, ConfigView>? entryView, bool painted, CancellationToken ct)
    {
        ObjectIndex obj = groups[0].Key.ObjectIndex;
        int layers = groups[0].Layers.Count;
        var peer0 = new int[layers];
        Comparison<ComboKey> order = CompareKeys;
        if (painted && plan.Settings.Combos is { } combos)
        {
            var rank = new Dictionary<ComboKey, int>();
            foreach ((ComboResult combo, int _) in combos.PaintRegions(obj))
            {
                rank.TryAdd(ComboKey.Of(combo), rank.Count);
            }

            int Rank(ComboKey k) => rank.TryGetValue(k, out int r) ? r : int.MaxValue;
            order = (a, b) =>
            {
                int c = Rank(a).CompareTo(Rank(b));
                return c != 0 ? c : CompareKeys(a, b);
            };
        }

        var found = new SortedDictionary<ComboKey, ComboResult>(Comparer<ComboKey>.Create(order));
        for (int l = 0; l < layers; l++)
        {
            int slot = plan.Layers.Slot(new RegionGroupId(groups[0].Id), l);
            peer0[l] = plan.Peers[slot][0];
            foreach (ComboSlice c in captured[slot])
            {
                found.TryAdd(ComboKey.Of(c.Combo), c.Combo);
            }
        }

        var keys = new List<ComboKey>(found.Keys);
        var output = new InterlockingOverrides([], []);
        var outer = new FilamentId[keys.Count];
        bool anyPair = false;
        for (int k = 0; k < keys.Count; k++)
        {
            outer[k] = keys[k].Roles.OuterWall; // 区域的外墙耗材〔照 PrintRegion.cpp〕
            for (int i = 0; i < k; i++)
            {
                anyPair |= outer[i] != outer[k];
            }
        }

        if (!anyPair)
        {
            return output;
        }

        SliceSettings s = plan.Settings;
        var minLine = new long[keys.Count];
        for (int k = 0; k < keys.Count; k++)
        {
            ConfigView view = entryView?.Invoke(new RegionConfigRef(keys[k].Config)) ?? regionView(groups[0].Key);
            minLine[k] = MinLineOf(view, s.Filaments.ToolOf(s.PlanFilament(outer[k])).Value, obj);
        }

        var geo = new InfillGeometry(null, ct);
        Point2 anchor = Anchor(plan, groups[0]);
        var index = new Dictionary<ComboKey, int>(keys.Count);
        var regions = new PolygonSet[keys.Count][];
        var parts = new PartIndex[keys.Count][][];
        var ops = new int[keys.Count][];
        var depth = new int[keys.Count]; // 各区域全部层的 k 的最大值
        var changed = new bool[keys.Count][];
        for (int k = 0; k < keys.Count; k++)
        {
            index[keys[k]] = k;
            regions[k] = new PolygonSet[layers];
            parts[k] = new PartIndex[layers][];
            ops[k] = new int[layers];
            changed[k] = new bool[layers];
            Array.Fill(regions[k], PolygonSet.Empty);
            Array.Fill(parts[k], []);
        }

        for (int l = 0; l < layers; l++)
        {
            foreach (ComboSlice c in captured[plan.Layers.Slot(new RegionGroupId(groups[0].Id), l)])
            {
                int k = index[ComboKey.Of(c.Combo)];
                regions[k][l] = Translate(c.Region, -anchor.X, -anchor.Y);
                parts[k][l] = c.Parts;
                ops[k][l] = c.OpCount;
                depth[k] = Math.Max(depth[k], c.OpCount);
            }
        }

        PairInPlace(geo, settings, outer, minLine, regions, depth, ops, changed);

        for (int l = 0; l < layers; l++)
        {
            Dictionary<ComboKey, ComboBeam>? at = null;
            for (int k = 0; k < keys.Count; k++)
            {
                if (!changed[k][l])
                {
                    continue;
                }

                PolygonSet region = Translate(regions[k][l], anchor.X, anchor.Y);
                PartIndex[][] own = parts[k];
                PartIndex[] p = region.Count > 0 && own[l].Length == 0 && Borrow(layers, m => own[m], l) is { } borrowed ? borrowed : own[l];
                at ??= [];
                at[keys[k]] = new ComboBeam(found[keys[k]], region, p, ops[k][l]);
            }

            if (at is not null)
            {
                output.Combos[peer0[l]] = at;
            }
        }

        return output;
    }

    /// <summary>
    /// 区域两两组合（i &lt; j，区域序升序），只处理外墙耗材不同的一对；各对依次就地改写，后一对看到前一对改写后的截面。
    /// 改写过的（区域，层）记入 <paramref name="changed"/>，其运算计数记为两区域全部层 k 的最大值加 <see cref="BeamOpDepth"/>。
    /// </summary>
    private static void PairInPlace(InfillGeometry geo, InterlockingSettings settings, FilamentId[] outer, long[] minLine, PolygonSet[][] regions, int[] depth, int[][] ops, bool[][] changed)
    {
        int count = outer.Length;
        for (int i = 0; i < count; i++)
        {
            for (int j = i + 1; j < count; j++)
            {
                if (outer[i] == outer[j])
                {
                    continue;
                }

                var oldI = (PolygonSet[])regions[i].Clone();
                var oldJ = (PolygonSet[])regions[j].Clone();
                new InterlockingBeams(geo, settings, Math.Min(minLine[i], minLine[j])).Apply(regions[i], regions[j]);
                int k1 = Math.Max(depth[i], depth[j]) + BeamOpDepth;
                bool any = false;
                for (int l = 0; l < regions[i].Length; l++)
                {
                    foreach ((int r, PolygonSet[] old) in new[] { (i, oldI), (j, oldJ) })
                    {
                        if (!ReferenceEquals(old[l], regions[r][l]))
                        {
                            changed[r][l] = true;
                            ops[r][l] = k1;
                            any = true;
                        }
                    }
                }

                if (any)
                {
                    depth[i] = depth[j] = k1; // 后一对看到前一对改写后的截面
                }
            }
        }
    }

    /// <summary>
    /// 无组合的涂色物体的一个实例：各层涂色转移之后的区域按身份（组，用途耗材）收齐（某层没有的取空），区域序为原版区域编号次序
    /// （<see cref="PaintInstance.RegionOrder"/>：先各体积区域按首个零件次序，再按涂到的耗材、父区域列涂色区域，按用途耗材去重），
    /// 并列按组号；外墙耗材不同的两两逐对就地改写，同 <see cref="ComboInstance"/>。外墙线宽按区域所在组的视图、外墙耗材的头读。
    /// </summary>
    private static InterlockingOverrides PaintedInstance(SlicePlan plan, List<GroupPlan> groups, InterlockingSettings settings, PaintInstance paint, IReadOnlyList<PaintSlice>[] captured,
        Func<RegionGroupKey, ConfigView> regionView, CancellationToken ct)
    {
        ObjectIndex obj = groups[0].Key.ObjectIndex;
        int layers = groups[0].Layers.Count;
        var peer0 = new int[layers];
        var keySet = new HashSet<PaintKey>();
        var keys = new List<PaintKey>();
        for (int l = 0; l < layers; l++)
        {
            int slot = plan.Layers.Slot(new RegionGroupId(groups[0].Id), l);
            peer0[l] = plan.Peers[slot][0];
            foreach (PaintSlice c in captured[slot])
            {
                if (keySet.Add(c.Key))
                {
                    keys.Add(c.Key);
                }
            }
        }

        int Rank(PaintKey k)
        {
            int r = -1;
            for (int t = 0; t < paint.RegionOrder.Count && r < 0; t++)
            {
                r = paint.RegionOrder[t] == k.Roles ? t : -1;
            }

            return r < 0 ? int.MaxValue : r;
        }

        StableSort.Sort(keys, Comparer<PaintKey>.Create((a, b) =>
        {
            int c = Rank(a).CompareTo(Rank(b));
            c = c != 0 ? c : a.Group.CompareTo(b.Group);
            return c != 0 ? c : CompareRoles(a.Roles, b.Roles);
        }));
        var output = new InterlockingOverrides([], []);
        var outer = new FilamentId[keys.Count];
        bool anyPair = false;
        for (int k = 0; k < keys.Count; k++)
        {
            outer[k] = keys[k].Roles.OuterWall; // 区域的外墙耗材〔照 PrintRegion.cpp〕
            for (int i = 0; i < k; i++)
            {
                anyPair |= outer[i] != outer[k];
            }
        }

        if (!anyPair)
        {
            return output;
        }

        if (settings.Avoidance == 0)
        {
            throw Unsupported(obj, "avoidance");
        }

        SliceSettings s = plan.Settings;
        var minLine = new long[keys.Count];
        for (int k = 0; k < keys.Count; k++)
        {
            minLine[k] = MinLineOf(regionView(plan.Groups[keys[k].Group].Key), s.Filaments.ToolOf(s.PlanFilament(outer[k])).Value, obj);
        }

        var geo = new InfillGeometry(null, ct);
        Point2 anchor = Anchor(plan, groups[0]);
        var index = new Dictionary<PaintKey, int>(keys.Count);
        var regions = new PolygonSet[keys.Count][];
        var parts = new PartIndex[keys.Count][][];
        var ops = new int[keys.Count][];
        var depth = new int[keys.Count];
        var changed = new bool[keys.Count][];
        for (int k = 0; k < keys.Count; k++)
        {
            index[keys[k]] = k;
            regions[k] = new PolygonSet[layers];
            parts[k] = new PartIndex[layers][];
            ops[k] = new int[layers];
            changed[k] = new bool[layers];
            Array.Fill(regions[k], PolygonSet.Empty);
            Array.Fill(parts[k], []);
        }

        for (int l = 0; l < layers; l++)
        {
            foreach (PaintSlice c in captured[plan.Layers.Slot(new RegionGroupId(groups[0].Id), l)])
            {
                int k = index[c.Key];
                regions[k][l] = Translate(c.Region, -anchor.X, -anchor.Y);
                parts[k][l] = c.Parts;
            }
        }

        PairInPlace(geo, settings, outer, minLine, regions, depth, ops, changed);
        for (int l = 0; l < layers; l++)
        {
            Dictionary<PaintKey, PaintBeam>? at = null;
            for (int k = 0; k < keys.Count; k++)
            {
                if (!changed[k][l])
                {
                    continue;
                }

                PolygonSet region = Translate(regions[k][l], anchor.X, anchor.Y);
                PartIndex[][] own = parts[k];
                PartIndex[] p = region.Count > 0 && own[l].Length == 0 && Borrow(layers, m => own[m], l) is { } borrowed ? borrowed : own[l];
                at ??= [];
                at[keys[k]] = new PaintBeam(region, p);
            }

            if (at is not null)
            {
                output.Painted[peer0[l]] = at;
            }
        }

        return output;
    }

    /// <summary>区域序：表项，区域耗材，再按六个用途耗材（外墙、内墙、稀疏、内部实心、顶面、底面）。</summary>
    internal static int CompareKeys(ComboKey a, ComboKey b)
    {
        int c = a.Config.CompareTo(b.Config);
        c = c != 0 ? c : a.Filament.CompareTo(b.Filament);
        return c != 0 ? c : CompareRoles(a.Roles, b.Roles);
    }

    /// <summary>用途耗材序：外墙、内墙、稀疏、内部实心、顶面、底面依次比较。</summary>
    private static int CompareRoles(RoleFilaments a, RoleFilaments b)
    {
        int c = a.OuterWall.CompareTo(b.OuterWall);
        c = c != 0 ? c : a.InnerWall.CompareTo(b.InnerWall);
        c = c != 0 ? c : a.Sparse.CompareTo(b.Sparse);
        c = c != 0 ? c : a.Solid.CompareTo(b.Solid);
        c = c != 0 ? c : a.Top.CompareTo(b.Top);
        return c != 0 ? c : a.Bottom.CompareTo(b.Bottom);
    }

    /// <summary>实例锚点 P_I：实例包围盒中心（半入）。</summary>
    private static Point2 Anchor(SlicePlan plan, GroupPlan g)
    {
        BoundingBox2 b = plan.Scene.Objects[g.Key.ObjectIndex].Instances[g.Key.Instance.Value].Bounds;
        return new Point2((long)Numerics.Rounding.HalfUp((Int128)b.Min.X + b.Max.X, 2), (long)Numerics.Rounding.HalfUp((Int128)b.Min.Y + b.Max.Y, 2));
    }

    /// <summary>并行逐项运行；有项抛出时取下标最小的一项的异常原样抛出（与调度无关）。</summary>
    private static void For(int count, ParallelOptions options, Action<int> body)
    {
        var failures = new Exception?[count];
        Parallel.For(0, count, options, k =>
        {
            try
            {
                body(k);
            }
#pragma warning disable CA1031 // 逐项收集，循环后按下标最小者原样抛出
            catch (Exception e)
#pragma warning restore CA1031
            {
                failures[k] = e;
            }
        });
        foreach (Exception? e in failures)
        {
            if (e is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw();
            }
        }
    }

    /// <summary>最近一层（并列取下方）有贡献零件的层的零件；<paramref name="partsAt"/> 按层号给出。</summary>
    private static PartIndex[]? Borrow(int layers, Func<int, PartIndex[]> partsAt, int layer)
    {
        for (int d = 1; d < layers; d++)
        {
            if (layer - d >= 0 && partsAt(layer - d).Length > 0)
            {
                return partsAt(layer - d);
            }

            if (layer + d < layers && partsAt(layer + d).Length > 0)
            {
                return partsAt(layer + d);
            }
        }

        return null;
    }

    /// <summary>六键〔照 InterlockingGenerator.cpp〕；未开或参数使整步跳过时返回 null（开关关着时不读其余五键）。</summary>
    private static InterlockingSettings? Read(ConfigView view)
    {
        if (!SliceParameters.Require(view.GetBool("interlocking_beam"), "interlocking_beam"))
        {
            return null;
        }

        int layerCount = SliceParameters.Require(view.GetInt("interlocking_beam_layer_count"), "interlocking_beam_layer_count");
        int depth = SliceParameters.Require(view.GetInt("interlocking_depth"), "interlocking_depth");
        double width = SliceParameters.Require(view.GetLengthMm("interlocking_beam_width"), "interlocking_beam_width").Value;
        double orientation = SliceParameters.Require(view.GetNumber("interlocking_orientation"), "interlocking_orientation").Value;
        int avoidance = SliceParameters.Require(view.GetInt("interlocking_boundary_avoidance"), "interlocking_boundary_avoidance");
        if (layerCount < 1 || depth < 1 || width < Epsilon)
        {
            return null;
        }

        // 转角 deg2rad 后取单精度；梁宽 scaled（÷ 1e-6 截断）。
        return new InterlockingSettings((long)(width / 1e-6), (float)(Math.PI * orientation / 180.0), layerCount, depth, avoidance);
    }

    /// <summary>
    /// 外墙 Flow（原版固定按层高 0.1 mm 取，不按实际层高）的 scaled_width：线宽单精度存放，截断为整数坐标。区域外墙流量的线宽：
    /// 外墙线宽值为 0 取 <c>line_width</c>，再不是百分数且 ≤ 0 取 auto_extrusion_width = 1.125 × 喷嘴直径（单精度，不经 nm 取整）。
    /// </summary>
    private static long MinLineOf(ConfigView view, int head, ObjectIndex obj)
    {
        string key = Config.LineWidthResolver.RegionKey(view, Config.LineWidthRole.ExternalPerimeter, head, false);
        float mm = Config.LineWidthResolver.IsAuto(view, key, head)
            ? 1.125f * (float)(SliceParameters.Require(view.GetLengthNm("nozzle_diameter", head), "nozzle_diameter") * 1e-6)
            : (float)(SliceParameters.Require(view.GetLengthOrPercentNm(key, head), key) * 1e-6);
        long line = (long)((double)mm / 1e-6);
        if (line <= 0)
        {
            throw Unsupported(obj, "line_width");
        }

        return line;
    }

    private static bool SameLayers(GroupPlan a, GroupPlan b)
    {
        if (a.Layers.Count != b.Layers.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Layers.Count; i++)
        {
            if (a.Layers[i].BottomNm != b.Layers[i].BottomNm || a.Layers[i].TopNm != b.Layers[i].TopNm)
            {
                return false;
            }
        }

        return true;
    }

    private static PolygonSet Translate(PolygonSet set, long dx, long dy)
    {
        if (set.Count == 0 || (dx == 0 && dy == 0))
        {
            return set;
        }

        var polygons = new List<(Point2[] Outer, Point2[][] Holes)>(set.Count);
        for (int k = 0; k < set.Count; k++)
        {
            Polygon p = set[k];
            var holes = new Point2[p.HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = Shift(p.Hole(h), dx, dy);
            }

            polygons.Add((Shift(p.Outer, dx, dy), holes));
        }

        return PolygonSet.Create(polygons);
    }

    private static Point2[] Shift(ReadOnlySpan<Point2> ring, long dx, long dy)
    {
        var moved = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            moved[i] = new Point2(ring[i].X + dx, ring[i].Y + dy);
        }

        return moved;
    }

    /// <summary><paramref name="variant"/>：<c>avoidance</c>、<c>per_head</c>、<c>layers</c>、<c>line_width</c>。</summary>
    internal static SlicingException Unsupported(ObjectIndex obj, string variant) =>
        SlicingException.Unsupported("E-SLC-UNSUPPORTED-INTERLOCKING." + variant, "interlocking_beam", "1", ("object", obj.Value.ToString(CultureInfo.InvariantCulture)));
}
