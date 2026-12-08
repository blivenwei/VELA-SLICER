using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 槽位式混色（B 套）在一个打印层上的工具信息（原版 <c>LayerTools</c> 中与混色有关的部分）。
/// 输入时 <see cref="Extruders"/> 为本层收集到的耗材（0 起、升序去重，混色槽仍以槽号出现）；
/// <see cref="MixedSlotPlanner.Resolve"/> 之后换成物理耗材并填 <see cref="Resolution"/> 与 <see cref="Groups"/>。
/// </summary>
internal sealed class SlotLayerTools
{
    public SlotLayerTools(double printZ, IReadOnlyList<int> extruders)
    {
        ArgumentNullException.ThrowIfNull(extruders);
        PrintZ = printZ;
        Extruders = [.. extruders];
    }

    /// <summary>层顶（mm，原版 coordf_t）。</summary>
    public double PrintZ { get; }

    /// <summary>本层耗材（0 起）。</summary>
    public List<int> Extruders { get; set; }

    /// <summary>混色槽 → 本层整层打印它的物理耗材（0 起）。</summary>
    public SortedDictionary<int, int> Resolution { get; } = [];

    /// <summary>按子层拆分的混色槽，按 <see cref="Extruders"/> 原次序加入。</summary>
    public List<SlotSubLayerGroup> Groups { get; } = [];

    /// <summary>槽号的子层组；不拆分时为 null。</summary>
    public SlotSubLayerGroup? GroupBySlot(int slot)
    {
        foreach (SlotSubLayerGroup g in Groups)
        {
            if (g.Slot == slot)
            {
                return g;
            }
        }

        return null;
    }

    /// <summary>槽在本层整层打印的耗材；不是整层解析的槽原样返回。</summary>
    public int ResolveMixed(int filament) => Resolution.TryGetValue(filament, out int r) ? r : filament;
}

/// <summary>渐变槽在某物体（或零件）连续层段中的位置与范围；<see cref="Curve"/> 非空时优先于线性范围。</summary>
internal sealed record SlotGradient(int TotalLayers, int CurrentIdx, double Start, double End, GradientCurve Curve)
{
    /// <summary>本层两分量的比例：t = (2k + 1) / 2N（N = 0 时 0.5），r1 取曲线或线性插值，r2 = 1 − r1。</summary>
    public (double R1, double R2) Ratios()
    {
        double t = TotalLayers > 0 ? ((2.0 * CurrentIdx) + 1.0) / (2.0 * TotalLayers) : 0.5;
        double r1 = Curve.IsEmpty ? Start + ((End - Start) * t) : FilamentMixer.SampleGradientCurve(Curve, t);
        return (r1, 1.0 - r1);
    }
}

/// <summary>一个混色槽在本层的子层组：分量按物理号升序，各分量一层子层，子层高之和约为层高；渐变槽另带逐物体 / 逐零件的层段位置。</summary>
internal sealed class SlotSubLayerGroup
{
    public SlotSubLayerGroup(int slot)
    {
        Slot = slot;
    }

    /// <summary>混色槽（0 起）。</summary>
    public int Slot { get; }

    /// <summary>分量（0 起），按物理号升序。</summary>
    public List<int> Components { get; set; } = [];

    /// <summary>各分量的子层高（mm），与 <see cref="Components"/> 对应。</summary>
    public List<double> SubHeights { get; set; } = [];

    /// <summary>求子层高所用的层高（mm）。</summary>
    public double LayerHeight { get; set; }

    public bool IsGradient { get; set; }

    /// <summary>配置中第一个分量排序后的下标（渐变比例 r1 归它）。</summary>
    public int GradientFirstSortedIdx { get; set; }

    /// <summary>逐物体的渐变位置（键为物体号）。</summary>
    public SortedDictionary<int, SlotGradient> PerObject { get; } = [];

    /// <summary>逐零件的渐变位置（键为（物体号，零件号）），只在开逐零件渐变时有。</summary>
    public SortedDictionary<(int Object, int Volume), SlotGradient> PerVolume { get; } = [];

    /// <summary>分量在组中的下标；不是本组分量时为 −1。</summary>
    public int IndexOf(int extruder) => Components.IndexOf(extruder);

    /// <summary>
    /// 分量 <paramref name="subIdx"/> 的缺省子层高与子层顶：层高取 <see cref="LayerHeight"/>（不为正时取名义层高 <paramref name="height"/>），
    /// 子层顶 = 层顶 − 层高 + 前面各子层高之和 + 本子层高。
    /// </summary>
    public (double SubH, double SubZ, double Lh) DefaultSub(int subIdx, double printZ, double height)
    {
        double lh = LayerHeight > 0.0 ? LayerHeight : height;
        double cumulative = 0.0;
        for (int i = 0; i < subIdx; ++i)
        {
            cumulative += SubHeights[i];
        }

        double subH = SubHeights[subIdx];
        return (subH, printZ - lh + cumulative + subH, lh);
    }

    /// <summary>按渐变比例重求子层高与子层顶：第一分量取 r1·lh，其余取 r2·lh。</summary>
    public (double SubH, double SubZ) SubWithRatios(double r1, double r2, int subIdx, double printZ, double lh)
    {
        var local = new double[Components.Count];
        for (int ci = 0; ci < local.Length; ++ci)
        {
            local[ci] = ci == GradientFirstSortedIdx ? r1 * lh : r2 * lh;
        }

        double cum = 0.0;
        for (int ci = 0; ci < subIdx; ++ci)
        {
            cum += local[ci];
        }

        double subH = local[subIdx];
        return (subH, printZ - lh + cum + subH);
    }

    /// <summary>
    /// 逐零件渐变在零件末层是否不拆：两分量、本层为零件层段末层，且主导分量（r1 ≥ r2 时为配置的第一分量）物理号较小，
    /// 此时整层只由主导分量 <paramref name="dominant"/> 在层顶打印（其余分量跳过）。
    /// </summary>
    public bool VolumeNoSplit(SlotGradient vg, out int dominant)
    {
        ArgumentNullException.ThrowIfNull(vg);
        dominant = -1;
        if (Components.Count != 2 || vg.CurrentIdx + 1 != vg.TotalLayers)
        {
            return false;
        }

        (double r1, double r2) = vg.Ratios();
        int domIdx = r1 >= r2 ? 0 : 1;
        int firstSorted = Components[GradientFirstSortedIdx];
        int other = Components[1 - GradientFirstSortedIdx];
        int dom = domIdx == 0 ? firstSorted : other;
        int oth = domIdx == 0 ? other : firstSorted;
        if (dom < oth)
        {
            dominant = dom;
            return true;
        }

        return false;
    }
}

/// <summary>
/// 解析的输入：打印层表与逐物体 / 逐零件的层号（原版 <c>collect_extruders</c> 收集）。层号为 <see cref="Layers"/> 的下标。
/// 物体号、零件号只作键。<see cref="MixedSlotPlanner.Resolve"/> 会就地整理渐变槽的层号表（排序去重、去掉第 0 层，同原版）。
/// </summary>
internal sealed class SlotPlanInput
{
    public SlotPlanInput(SlotLayerTools[] layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        Layers = layers;
    }

    public SlotLayerTools[] Layers { get; }

    /// <summary>物体 → 它有层的打印层号（按物体层序）。</summary>
    public SortedDictionary<int, List<int>> ObjectAllLayerIndices { get; } = [];

    /// <summary>混色槽（0 起）→ 物体 → 该物体用到此槽的打印层号。</summary>
    public SortedDictionary<int, SortedDictionary<int, List<int>>> MixedObjectLayers { get; } = [];

    /// <summary>逐零件渐变槽（0 起）→（物体，零件）→ 该零件用到此槽的打印层号。</summary>
    public SortedDictionary<int, SortedDictionary<(int Object, int Volume), List<int>>> GradientVolumeLayers { get; } = [];
}

/// <summary>
/// 槽位式混色（B 套）的逐层解析，由 Lix 原样翻译〔Lix ToolOrdering.cpp resolve_mixed_filaments 等〕。
/// 关子层时每层按亏额轮转（按层高加权）整层取一个分量；开子层时（首层除外）每个分量各打一层子层，渐变槽按连续层段插值比例。
/// 目前只建表，不接入流水线。
/// </summary>
internal static class MixedSlotPlanner
{
    /// <summary>把比例吸到分母不超过 <paramref name="maxDenom"/> 的最近分数；误差相同时取较小的分母。</summary>
    public static double SnapToSimpleFraction(double r, int maxDenom = 10)
    {
        double bestR = r;
        double bestErr = 1.0;
        for (int q = 1; q <= maxDenom; ++q)
        {
            int p = (int)CText.RoundHalfAway(r * q);
            if (p < 0)
            {
                p = 0;
            }

            if (p > q)
            {
                p = q;
            }

            double candidate = (double)p / q;
            double err = Math.Abs(candidate - r);
            if (err < bestErr)
            {
                bestErr = err;
                bestR = candidate;
            }
        }

        return bestR;
    }

    private sealed class SlotInfo
    {
        public List<uint> Components = []; // 1 起
        public double[] Ratios = [];
        public long[] Accum = [];         // 亏额累加器（整数，单位 1e-6 mm）
    }

    private sealed class GradientInfo
    {
        public double Start = 0.10;
        public double EndVal = 0.90;
        public GradientCurve Curve = GradientCurve.Empty;
    }

    private sealed class GradientRunInfo
    {
        public List<int> RunLengths = [];
        public int CurrentRun = -1;
        public int CurrentIdx;
        public bool PrevAppeared;
        public bool LastAbsentWasRelevant;
    }

    private sealed class PerObjRunState
    {
        public List<int> RunStartOffsets = [];
        public List<int> RunLengths = [];
        public int CurrentRun = -1;
        public int CurrentIdx;
    }

    /// <summary>
    /// 逐层解析，就地改写 <paramref name="input"/> 的各层；返回在层上出现过的混色槽（0 起，升序，原版 <c>m_used_mixed_filaments</c>）。没有混色槽时各层不变。
    /// </summary>
    public static List<int> Resolve(MixedSlotSetup config, SlotPlanInput input)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(input);
        IReadOnlyList<bool> isMixed = config.IsMixed;
        SlotLayerTools[] layers = input.Layers;

        // 混色槽展开为分量之前，记下在层上出现过的槽（只分配而未用到的槽不进层表）。
        var used = new SortedSet<int>();
        if (config.AnyMixed)
        {
            foreach (SlotLayerTools lt in layers)
            {
                foreach (int ext in lt.Extruders)
                {
                    if (config.IsMixedSlot(ext))
                    {
                        used.Add(ext);
                    }
                }
            }
        }

        if (!config.AnyMixed)
        {
            return [.. used];
        }

        bool sublayerEnabled = config.SublayerEnabled;
        var slots = new SlotInfo[isMixed.Count];
        for (int i = 0; i < isMixed.Count; ++i)
        {
            slots[i] = new SlotInfo();
            if (!isMixed[i])
            {
                continue;
            }

            slots[i].Components = FilamentMixer.ParseMixedComponents(i < config.Components.Count ? config.Components[i] : string.Empty);
            if (slots[i].Components.Count < 2)
            {
                slots[i].Components.Clear();
                continue;
            }

            foreach (uint cid in slots[i].Components)
            {
                uint idx0 = unchecked(cid - 1); // 原版 unsigned：0 号分量绕回到极大值
                if (idx0 >= isMixed.Count || isMixed[(int)idx0])
                {
                    slots[i].Components.Clear();
                    break;
                }
            }

            if (slots[i].Components.Count == 0)
            {
                continue;
            }

            slots[i].Ratios = FilamentMixer.ParseMixedRatios(i < config.Ratios.Count ? config.Ratios[i] : string.Empty, slots[i].Components.Count);
            if (!sublayerEnabled)
            {
                for (int k = 0; k < slots[i].Ratios.Length; k++)
                {
                    slots[i].Ratios[k] = SnapToSimpleFraction(slots[i].Ratios[k]);
                }

                double sum = 0;
                foreach (double r in slots[i].Ratios)
                {
                    sum += r;
                }

                if (sum > 0)
                {
                    for (int k = 0; k < slots[i].Ratios.Length; k++)
                    {
                        slots[i].Ratios[k] /= sum;
                    }
                }
            }

            slots[i].Accum = new long[slots[i].Components.Count];
        }

        // 逐槽的渐变设置
        var isGradient = new bool[isMixed.Count];
        var gradientInfo = new GradientInfo[isMixed.Count];
        for (int i = 0; i < isMixed.Count; ++i)
        {
            gradientInfo[i] = new GradientInfo();
            if (!isMixed[i] || slots[i].Components.Count != 2)
            {
                continue;
            }

            if (i >= config.Gradient.Count || !config.Gradient[i])
            {
                continue;
            }

            isGradient[i] = true;
            if (i < config.GradientRange.Count && config.GradientRange[i].Length > 0
                && CText.ScanFloatPair(config.GradientRange[i], out float v0, out float v1) == 2 && v0 > 0 && v0 < 1.0 && v1 > 0 && v1 < 1.0)
            {
                gradientInfo[i].Start = v0;
                gradientInfo[i].EndVal = v1;
            }

            if (i < config.GradientCurve.Count && config.GradientCurve[i].Length > 0)
            {
                gradientInfo[i].Curve = FilamentMixer.ParseGradientCurve(config.GradientCurve[i]);
            }
        }

        // 第 1 遍：每个渐变槽的连续层段（槽出现的极大连续层序列）。
        var gradientRuns = new SortedDictionary<int, GradientRunInfo>();
        for (int i = 0; i < isMixed.Count; ++i)
        {
            if (isGradient[i])
            {
                gradientRuns[i] = new GradientRunInfo();
            }
        }

        // 各槽的"相关层"：用到此槽的各物体有层的全部打印层号。层段断开只在槽缺席于其自身物体的层时才算；calc_slot_lh 也靠它更新。
        var slotRelevantLayers = new SortedDictionary<int, SortedSet<int>>();
        foreach ((int slotIdx, SortedDictionary<int, List<int>> objMap) in input.MixedObjectLayers)
        {
            foreach (int obj in objMap.Keys)
            {
                if (input.ObjectAllLayerIndices.TryGetValue(obj, out List<int>? all))
                {
                    if (!slotRelevantLayers.TryGetValue(slotIdx, out SortedSet<int>? set))
                    {
                        set = [];
                        slotRelevantLayers[slotIdx] = set;
                    }

                    set.UnionWith(all);
                }
            }
        }

        if (gradientRuns.Count > 0)
        {
            for (int li = 0; li < layers.Length; ++li)
            {
                if (li == 0)
                {
                    continue;
                }

                SlotLayerTools lt = layers[li];
                foreach ((int slot, GradientRunInfo run) in gradientRuns)
                {
                    bool here = lt.Extruders.Contains(slot);
                    if (here)
                    {
                        bool realGap = false;
                        if (!run.PrevAppeared && run.RunLengths.Count > 0)
                        {
                            realGap = run.LastAbsentWasRelevant;
                        }

                        if (run.RunLengths.Count == 0 || realGap)
                        {
                            run.RunLengths.Add(0);
                        }

                        run.RunLengths[^1]++;
                        run.LastAbsentWasRelevant = false;
                    }
                    else if (run.RunLengths.Count > 0)
                    {
                        if (slotRelevantLayers.TryGetValue(slot, out SortedSet<int>? rel) && rel.Contains(li))
                        {
                            run.LastAbsentWasRelevant = true;
                        }
                    }

                    run.PrevAppeared = here;
                }
            }

            foreach (GradientRunInfo run in gradientRuns.Values)
            {
                run.CurrentRun = -1;
                run.CurrentIdx = 0;
                run.PrevAppeared = false;
                run.LastAbsentWasRelevant = false;
            }
        }

        // 逐物体渐变：按物体预求层段（物体内的 Z 间断也断开）。
        var perObjRuns = new SortedDictionary<int, SortedDictionary<int, PerObjRunState>>();
        foreach ((int slot, SortedDictionary<int, List<int>> objMap) in input.MixedObjectLayers)
        {
            if (slot >= isGradient.Length || !isGradient[slot])
            {
                continue;
            }

            foreach ((int obj, List<int> layerIndices) in objMap)
            {
                SortRemoveDuplicates(layerIndices);

                // 去掉第 0 层；下面第 2 遍的二分查找依赖这次改动（同原版）。
                if (layerIndices.Count > 0 && layerIndices[0] == 0)
                {
                    layerIndices.RemoveAt(0);
                }

                var allObjSet = new SortedSet<int>(input.ObjectAllLayerIndices.TryGetValue(obj, out List<int>? all) ? all : []);
                var gradSet = new SortedSet<int>(layerIndices);
                if (!perObjRuns.TryGetValue(slot, out SortedDictionary<int, PerObjRunState>? byObj))
                {
                    byObj = [];
                    perObjRuns[slot] = byObj;
                }

                byObj[obj] = SegmentRuns(layerIndices, allObjSet, gradSet);
            }
        }

        // 逐零件渐变：同逐物体的分段。没开逐零件渐变（或没有合格零件）时表为空，下面只走逐物体路径。
        var perVolRuns = new SortedDictionary<int, SortedDictionary<(int, int), PerObjRunState>>();
        foreach ((int slot, SortedDictionary<(int Object, int Volume), List<int>> volMap) in input.GradientVolumeLayers)
        {
            if (slot >= isGradient.Length || !isGradient[slot])
            {
                continue;
            }

            foreach (((int obj, int vol) vkey, List<int> layerIndices) in volMap)
            {
                SortRemoveDuplicates(layerIndices);
                if (layerIndices.Count > 0 && layerIndices[0] == 0)
                {
                    layerIndices.RemoveAt(0);
                }

                var allObjSet = new SortedSet<int>(input.ObjectAllLayerIndices.TryGetValue(vkey.obj, out List<int>? all) ? all : []);
                var volGradSet = new SortedSet<int>(layerIndices);
                if (!perVolRuns.TryGetValue(slot, out SortedDictionary<(int, int), PerObjRunState>? byVol))
                {
                    byVol = [];
                    perVolRuns[slot] = byVol;
                }

                byVol[vkey] = SegmentRuns(layerIndices, allObjSet, volGradSet);
            }
        }

        // 第 2 遍：逐层解析。
        double prevPrintZ = 0.0;
        var prevPrintZForSlot = new SortedDictionary<int, double>();
        var prevRelevantZForSlot = new SortedDictionary<int, double>();

        // 槽的有效层高：槽自己上次出现的 Z 与其物体上次有层的 Z 取大者；槽首次出现时取全局上一层 Z。
        double CalcSlotLh(int ext, double printZ)
        {
            double baseZ = prevPrintZ;
            if (prevPrintZForSlot.TryGetValue(ext, out double slotZ))
            {
                baseZ = slotZ;
                if (prevRelevantZForSlot.TryGetValue(ext, out double relZ))
                {
                    baseZ = Math.Max(baseZ, relZ);
                }
            }

            double lh = printZ - baseZ;
            return lh > 0.0 ? lh : 0.2; // 0.2 mm 安全退回，正常不触发
        }

        for (int layerIdx = 0; layerIdx < layers.Length; ++layerIdx)
        {
            SlotLayerTools lt = layers[layerIdx];

            // 更新渐变层段状态（首层不计，同计数）。
            if (layerIdx > 0)
            {
                foreach ((int slot, GradientRunInfo run) in gradientRuns)
                {
                    bool here = lt.Extruders.Contains(slot);
                    if (here)
                    {
                        if (!run.PrevAppeared && (run.LastAbsentWasRelevant || run.CurrentRun < 0))
                        {
                            run.CurrentRun++;
                            run.CurrentIdx = 0;
                        }

                        run.LastAbsentWasRelevant = false;
                    }
                    else if (slotRelevantLayers.TryGetValue(slot, out SortedSet<int>? rel) && rel.Contains(layerIdx))
                    {
                        run.LastAbsentWasRelevant = true;
                    }

                    run.PrevAppeared = here;
                }
            }

            var newExtruders = new List<int>();
            foreach (int ext in lt.Extruders)
            {
                if (ext < 0 || ext >= slots.Length || slots[ext].Components.Count == 0)
                {
                    newExtruders.Add(ext);
                    continue;
                }

                SlotInfo s = slots[ext];

                // 首层不拆子层，保证首层附着。
                if (sublayerEnabled && layerIdx > 0)
                {
                    double lh = CalcSlotLh(ext, lt.PrintZ);
                    int n = s.Components.Count;
                    var subHeights = new List<double>();
                    bool gradientLastNoSplit = false;
                    int gradientLastDominant0 = 0;
                    if (isGradient[ext] && n == 2)
                    {
                        if (gradientRuns.TryGetValue(ext, out GradientRunInfo? run) && run.CurrentRun >= 0 && run.CurrentRun < run.RunLengths.Count)
                        {
                            int bigN = run.RunLengths[run.CurrentRun];
                            int idx = run.CurrentIdx++;
                            double t = bigN > 0 ? ((2.0 * idx) + 1.0) / (2.0 * bigN) : 0.5;

                            // 有自定义曲线时取曲线，否则线性范围。
                            double r1 = gradientInfo[ext].Curve.IsEmpty
                                ? gradientInfo[ext].Start + ((gradientInfo[ext].EndVal - gradientInfo[ext].Start) * t)
                                : FilamentMixer.SampleGradientCurve(gradientInfo[ext].Curve, t);
                            double r2 = 1.0 - r1;
                            subHeights.Add(r1 * lh);
                            subHeights.Add(r2 * lh);

                            // 子层按物理号升序打印，号大的分量在上（可见面）。层段末层若主导分量号较小，拆分会把非主导色露在顶面，
                            // 此时不拆，整层只打主导色。r1 = r2 时分量 0 算主导。
                            if (idx == bigN - 1)
                            {
                                int dominant = r1 >= r2 ? 0 : 1;
                                int dom0 = (int)s.Components[dominant] - 1;
                                int oth0 = (int)s.Components[1 - dominant] - 1;
                                if (dom0 < oth0)
                                {
                                    gradientLastNoSplit = true;
                                    gradientLastDominant0 = dom0;
                                }
                            }
                        }
                        else
                        {
                            foreach (double r in s.Ratios)
                            {
                                subHeights.Add(r * lh);
                            }
                        }
                    }
                    else
                    {
                        foreach (double r in s.Ratios)
                        {
                            subHeights.Add(r * lh);
                        }
                    }

                    // 逐零件渐变：本槽有合格零件时不走整槽的"不拆"捷径，各零件在写出时自己判（零件的末层可能与物体的不同）。
                    bool perVolActiveForSlot = perVolRuns.TryGetValue(ext, out SortedDictionary<(int, int), PerObjRunState>? volRunsOfSlot) && volRunsOfSlot.Count > 0;
                    if (gradientLastNoSplit && !perVolActiveForSlot)
                    {
                        lt.Resolution[ext] = gradientLastDominant0;
                        newExtruders.Add(gradientLastDominant0);
                        prevPrintZForSlot[ext] = lt.PrintZ;
                        continue;
                    }

                    var grp = new SlotSubLayerGroup(ext)
                    {
                        LayerHeight = lh,
                        IsGradient = isGradient[ext],
                        SubHeights = subHeights,
                    };
                    foreach (uint c in s.Components)
                    {
                        grp.Components.Add((int)c - 1);
                    }

                    // 渐变位置：逐零件与逐物体两套各按自己的层段状态填（写出时按区域取用），两者并存保证逐物体状态不乱。
                    if (grp.IsGradient)
                    {
                        if (volRunsOfSlot is not null && input.GradientVolumeLayers.TryGetValue(ext, out SortedDictionary<(int Object, int Volume), List<int>>? volSlot))
                        {
                            foreach (((int, int) vkey, PerObjRunState st) in volRunsOfSlot)
                            {
                                List<int> layerIndices = volSlot[vkey];
                                if (layerIndices.BinarySearch(layerIdx) < 0)
                                {
                                    continue;
                                }

                                (int runN, int runIdx) = Advance(st);
                                grp.PerVolume[vkey] = new SlotGradient(runN, runIdx, gradientInfo[ext].Start, gradientInfo[ext].EndVal, gradientInfo[ext].Curve);
                            }
                        }

                        if (perObjRuns.TryGetValue(ext, out SortedDictionary<int, PerObjRunState>? objRunsOfSlot))
                        {
                            SortedDictionary<int, List<int>> objSlot = input.MixedObjectLayers[ext];
                            foreach ((int obj, PerObjRunState st) in objRunsOfSlot)
                            {
                                List<int> layerIndices = objSlot[obj];
                                if (layerIndices.BinarySearch(layerIdx) < 0)
                                {
                                    continue;
                                }

                                (int runN, int runIdx) = Advance(st);
                                grp.PerObject[obj] = new SlotGradient(runN, runIdx, gradientInfo[ext].Start, gradientInfo[ext].EndVal, gradientInfo[ext].Curve);
                            }
                        }
                    }

                    if (grp.Components.Count > 1)
                    {
                        // 分量按物理号升序（分量互不相同，校验已保证），子层高随之重排。
                        int firstComp0 = (int)s.Components[0] - 1;
                        var order = new int[grp.Components.Count];
                        for (int k = 0; k < order.Length; k++)
                        {
                            order[k] = k;
                        }

                        List<int> comps = grp.Components;
                        Collections.StableSort.Sort<int>(order, Comparer<int>.Create((a, b) => comps[a].CompareTo(comps[b])));
                        var sortedComps = new List<int>(order.Length);
                        var sortedHeights = new List<double>(order.Length);
                        foreach (int k in order)
                        {
                            sortedComps.Add(grp.Components[k]);
                            sortedHeights.Add(grp.SubHeights[k]);
                        }

                        grp.Components = sortedComps;
                        grp.SubHeights = sortedHeights;
                        if (grp.IsGradient)
                        {
                            for (int k = 0; k < grp.Components.Count; ++k)
                            {
                                if (grp.Components[k] == firstComp0)
                                {
                                    grp.GradientFirstSortedIdx = k;
                                    break;
                                }
                            }
                        }
                    }

                    newExtruders.AddRange(grp.Components);
                    lt.Groups.Add(grp);
                    prevPrintZForSlot[ext] = lt.PrintZ;
                }
                else
                {
                    // 亏额轮转：每层取一个分量，按层高加权，可变层高下体积比仍准。
                    double lh = CalcSlotLh(ext, lt.PrintZ);
                    long lhI = (long)CText.RoundHalfAway(lh * 1e6);

                    // 两分量渐变槽的首层用渐变起点比例代替配置比例，使所选分量与渐变"起"端一致（开子层时第 1 层起走子层路径，不碰累加器）。
                    if (layerIdx == 0 && isGradient[ext] && s.Components.Count == 2)
                    {
                        double r0 = gradientInfo[ext].Start;
                        s.Accum[0] += (long)CText.RoundHalfAway(r0 * lhI);
                        s.Accum[1] += (long)CText.RoundHalfAway((1.0 - r0) * lhI);
                    }
                    else
                    {
                        for (int k = 0; k < s.Ratios.Length; ++k)
                        {
                            s.Accum[k] += (long)CText.RoundHalfAway(s.Ratios[k] * lhI);
                        }
                    }

                    int sel = 0;
                    for (int k = 1; k < s.Accum.Length; ++k)
                    {
                        if (s.Accum[k] > s.Accum[sel])
                        {
                            sel = k;
                        }
                    }

                    s.Accum[sel] -= lhI;
                    int resolved = (int)s.Components[sel] - 1;
                    lt.Resolution[ext] = resolved;
                    newExtruders.Add(resolved);
                    prevPrintZForSlot[ext] = lt.PrintZ;
                }
            }

            SortRemoveDuplicates(newExtruders);
            lt.Extruders = newExtruders;

            // 本层属于用到某槽的物体时，推进该槽的"相关 Z"。
            foreach ((int slot, SortedSet<int> relSet) in slotRelevantLayers)
            {
                if (relSet.Contains(layerIdx))
                {
                    prevRelevantZForSlot[slot] = lt.PrintZ;
                }
            }

            prevPrintZ = lt.PrintZ;
        }

        return [.. used];
    }

    /// <summary>
    /// 层内耗材次序保持各子层组的分量次序：组内相邻分量（都在本层）连边，
    /// Kahn 拓扑排序，同入度为 0 时按原次序（冲刷排序结果）优先；排不全时保留原次序。返回新次序（没有子层组时原样返回副本）。
    /// </summary>
    public static List<int> EnforceComponentOrder(IReadOnlyList<int> extruders, IReadOnlyList<SlotSubLayerGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(extruders);
        ArgumentNullException.ThrowIfNull(groups);
        if (groups.Count == 0)
        {
            return [.. extruders];
        }

        var extSet = new HashSet<int>(extruders);
        var adj = new SortedDictionary<int, List<int>>();
        var inDegree = new Dictionary<int, int>();
        var edgeSet = new HashSet<(int, int)>();
        foreach (int ext in extruders)
        {
            inDegree[ext] = 0;
        }

        foreach (SlotSubLayerGroup grp in groups)
        {
            for (int i = 0; i + 1 < grp.Components.Count; ++i)
            {
                int a = grp.Components[i];
                int b = grp.Components[i + 1];
                if (!extSet.Contains(a) || !extSet.Contains(b))
                {
                    continue;
                }

                if (edgeSet.Add((a, b)))
                {
                    if (!adj.TryGetValue(a, out List<int>? next))
                    {
                        next = [];
                        adj[a] = next;
                    }

                    next.Add(b);
                    inDegree[b] += 1;
                }
            }
        }

        // 原位置（冲刷排序结果）作优先级；重复项取最后一次的位置（同原版 map 赋值）。
        var origPos = new Dictionary<int, int>();
        for (int i = 0; i < extruders.Count; ++i)
        {
            origPos[extruders[i]] = i;
        }

        var pq = new PriorityQueue<int, int>();
        foreach (int ext in extruders)
        {
            if (inDegree[ext] == 0)
            {
                pq.Enqueue(ext, origPos[ext]);
            }
        }

        var ordered = new List<int>(extruders.Count);
        while (pq.Count > 0)
        {
            int ext = pq.Dequeue();
            ordered.Add(ext);
            if (adj.TryGetValue(ext, out List<int>? next))
            {
                foreach (int nx in next)
                {
                    if (--inDegree[nx] == 0)
                    {
                        pq.Enqueue(nx, origPos[nx]);
                    }
                }
            }
        }

        // 排序没有产出全部元素时保留原次序（原版其后的子序列断言只在调试版生效，不译）。
        return ordered.Count != extruders.Count ? [.. extruders] : ordered;
    }

    /// <summary>层段推进：当前段未开始或已用完时进下一段；返回（段长，段内序号）。原版段号越界为未定义行为，本库按内部错误。</summary>
    private static (int RunN, int RunIdx) Advance(PerObjRunState st)
    {
        if (st.CurrentRun < 0 || st.CurrentIdx >= st.RunLengths[st.CurrentRun])
        {
            st.CurrentRun++;
            st.CurrentIdx = 0;
        }

        if (st.CurrentRun >= st.RunLengths.Count)
        {
            throw new InvalidOperationException("internal error: mixed slot gradient run index out of range (D-MIX-002 step 6)");
        }

        return (st.RunLengths[st.CurrentRun], st.CurrentIdx++);
    }

    /// <summary>有序层号表分段：相邻两个号之间若物体有自己的层而该层不用此槽，即真间断、另起一段（原版 <c>has_real_gap</c> / <c>segment_runs</c>）。</summary>
    private static PerObjRunState SegmentRuns(List<int> layerIndices, SortedSet<int> objSet, SortedSet<int> slotSet)
    {
        var st = new PerObjRunState();
        for (int i = 0; i < layerIndices.Count; ++i)
        {
            bool newRun = i == 0 || HasRealGap(layerIndices[i - 1], layerIndices[i], objSet, slotSet);
            if (newRun)
            {
                st.RunStartOffsets.Add(i);
                st.RunLengths.Add(0);
            }

            st.RunLengths[^1]++;
        }

        return st;
    }

    private static bool HasRealGap(int prevIdx, int curIdx, SortedSet<int> objSet, SortedSet<int> slotSet)
    {
        if (curIdx <= prevIdx + 1)
        {
            return false;
        }

        foreach (int v in objSet.GetViewBetween(prevIdx + 1, curIdx - 1))
        {
            if (!slotSet.Contains(v))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>sort_remove_duplicates：升序去重（就地）。</summary>
    private static void SortRemoveDuplicates(List<int> v)
    {
        var set = new SortedSet<int>(v);
        v.Clear();
        v.AddRange(set);
    }
}
