using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Slicing.MultiHead;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// 按区域合层物体的 P6 细层索引：原版按物体细层数顶 / 底壳，段内其他细层上本区域截面为空、<c>lslices</c> 不改〔Lix PrintObject.cpp〕。
/// 把各区域组的层号对到物体细层，并给出每细层的 <c>lslices</c> 与各区域的段长。只读，并发安全。
/// </summary>
internal sealed class FineShellIndex
{
    /// <summary>一个已规划的区域组。</summary>
    internal sealed class Entry(PlannedInstance instance, PlannedRegionGroup group, RegionGroupId id, int[] fineOfLayer, int[] layerOfFine, int[] instanceGroups,
        IReadOnlyDictionary<int, int> groupOfRegion)
    {
        public PlannedInstance Instance { get; } = instance;

        public PlannedRegionGroup Group { get; } = group;

        public RegionGroupId Id { get; } = id;

        /// <summary>组层号 → 细层号。</summary>
        public int[] FineOfLayer { get; } = fineOfLayer;

        /// <summary>细层号 → 组层号（本组在该细层没有层为 −1）。</summary>
        public int[] LayerOfFine { get; } = layerOfFine;

        /// <summary>同实例的全部区域组（升序）。</summary>
        public int[] InstanceGroups { get; } = instanceGroups;

        /// <summary>倍数 &gt; 1（原版 <c>region_layer_height_multiplier</c> &gt; 1）：竖直壳跳过、走水平壳并跳过段长为 0 的行〔Lix PrintObject.cpp〕。</summary>
        public bool Combined => Group.Multiple > 1;

        /// <summary>同实例：区域号 → 区域组号。</summary>
        public IReadOnlyDictionary<int, int> GroupOfRegion { get; } = groupOfRegion;

        /// <summary>壳窗口的第 i 层所在细层号（每组求一次）：<see cref="Combined"/> 时只含段长 ≠ 0 的细层，否则为全部细层。</summary>
        public int[] Rows { get; } = RowsOf(instance.Fine.Count, group);

        private static int[] RowsOf(int count, PlannedRegionGroup group)
        {
            if (group.Multiple <= 1)
            {
                int[] all = new int[count];
                for (int f = 0; f < count; f++)
                {
                    all[f] = f;
                }

                return all;
            }

            var counted = new List<int>(count);
            for (int f = 0; f < count; f++)
            {
                if (group.Counts[f] != 0)
                {
                    counted.Add(f);
                }
            }

            return [.. counted];
        }
    }

    private readonly Entry?[] _entries;
    private readonly FineNeighbours?[] _neighbours;

    private FineShellIndex(Entry?[] entries, int units)
    {
        _entries = entries;
        _neighbours = new FineNeighbours?[units];
    }

    /// <summary>没有按区域合层的物体时为 null。</summary>
    public static FineShellIndex? Build(LayerPlan plan, RegionRunPlan? runs)
    {
        if (runs is null || runs.Instances.Count == 0)
        {
            return null;
        }

        var entries = new Entry?[plan.GroupCount];
        var byInstance = new Dictionary<(int, int), List<int>>();
        bool any = false;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            RegionGroupKey key = plan.GroupKey(new RegionGroupId(r));
            var id = (key.ObjectIndex.Value, key.Instance.Value);
            if (!runs.Instances.ContainsKey(id))
            {
                continue;
            }

            if (!byInstance.TryGetValue(id, out List<int>? list))
            {
                list = [];
                byInstance[id] = list;
            }

            list.Add(r);
        }

        foreach (((int obj, int inst), List<int> groups) in byInstance)
        {
            PlannedInstance pi = runs.Instances[(obj, inst)];
            int[] all = [.. groups];
            var groupOfRegion = new Dictionary<int, int>();
            foreach (int r in groups)
            {
                groupOfRegion[plan.GroupKey(new RegionGroupId(r)).Region] = r;
            }
            foreach (int r in groups)
            {
                RegionGroupKey key = plan.GroupKey(new RegionGroupId(r));
                PlannedRegionGroup? prg = pi.Groups.Find(g => g.Key.Equals(key));
                if (prg is null || prg.Counts.Length != pi.Fine.Count || prg.Hosts.Length != pi.Fine.Count || pi.FineSlices.Length != pi.Fine.Count || pi.FineExposed.Length != pi.Fine.Count)
                {
                    continue;
                }

                LayerSet set = plan.LayerSet(new RegionGroupId(r));
                int[] fineOf = new int[set.Count];
                int[] layerOf = new int[pi.Fine.Count];
                Array.Fill(layerOf, -1);
                bool ok = true;
                for (int i = 0; i < set.Count && ok; i++)
                {
                    int f = FineIndex(pi.Fine, set[i].TopNm);
                    ok = f >= 0;
                    fineOf[i] = f;
                    if (ok)
                    {
                        layerOf[f] = i;
                    }
                }

                if (ok)
                {
                    entries[r] = new Entry(pi, prg, new RegionGroupId(r), fineOf, layerOf, all, groupOfRegion);
                    any = true;
                }
            }
        }

        return any ? new FineShellIndex(entries, plan.UnitCount) : null;
    }

    public Entry? Of(RegionGroupId group) => _entries[group.Value];

    /// <summary>
    /// 单元 (group, layer) 的细层邻层（<see cref="FineNeighbours"/>）：上 = 细层 K + 1 的 lslices；下 = 细层 K − 1 的 lslices，段长 c &gt; 1 时与细层 K − c 之交
    /// 〔Lix PrintObject.cpp〕；下下 = 下层所取细层之下一层。按槽位缓存。
    /// </summary>
    public FineNeighbours? Neighbours(LayerPlan plan, RegionGroupId group, int layer, InfillGeometry geo)
    {
        if (_entries[group.Value] is not { } e)
        {
            return null;
        }

        int slot = plan.Slot(group, layer);
        if (_neighbours[slot] is { } cached)
        {
            return cached;
        }

        PolygonSet[] l = e.Instance.FineSlices;
        PolygonSet[] ex = e.Instance.FineExposed;

        // 邻层的台阶面〔add_exposed_steps〕：S − L ∪ (S ∩ E) = S − (L − E)，所以邻层取 L − E（E = 该细层各区域 combined_away_exposed 之并）。
        PolygonSet Support(int f) => f < ex.Length && ex[f].Count > 0 ? geo.Diff(l[f], ex[f]) : l[f];
        int k = e.FineOfLayer[layer];
        int c = Math.Max(1, e.Group.Counts[k]);
        PolygonSet? upper = k + 1 < l.Length ? Support(k + 1) : null;
        PolygonSet? lower = null;
        int lowerRow = k - 1;
        if (k >= 1)
        {
            lower = Support(k - 1);
            if (c > 1 && k >= c)
            {
                // 整段的底面悬在段下一层之上：unsupported = (S − L[K−1]) ∪ (S − L[K−c]) = S − (L[K−1] ∩ L[K−c])（两者各去台阶面）。
                lower = geo.Inter(lower, Support(k - c));
                lowerRow = k - c;
            }
        }

        PolygonSet? lower2 = lowerRow >= 1 ? Support(lowerRow - 1) : null;
        var n = new FineNeighbours(layer, upper, lower, lower2) { VoidFill = k < e.Group.VoidFills.Length ? e.Group.VoidFills[k] : PolygonSet.Empty };
        _neighbours[slot] = n;
        return n;
    }

    /// <summary>细层号（层顶相同）；不是细层层顶时为 −1。</summary>
    internal static int FineIndex(FineGrid fine, long top)
    {
        int lo = 0;
        int hi = fine.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            long t = fine.Top(mid);
            if (t == top)
            {
                return mid;
            }

            if (t < top)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return -1;
    }
}
