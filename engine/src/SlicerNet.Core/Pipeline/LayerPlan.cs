using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

public sealed class LayerPlan
{
    private readonly LayerSet[] _sets;
    private readonly RegionGroupKey[] _keys;
    private readonly int[] _offset;
    private readonly int[] _merge;
    private readonly int[] _mergeRank;
    private readonly int[] _groupOfSlot;

    public LayerPlan(IReadOnlyList<RegionGroupKey> groupKeys, IReadOnlyList<LayerSet> layerSets)
    {
        ArgumentNullException.ThrowIfNull(groupKeys);
        ArgumentNullException.ThrowIfNull(layerSets);
        if (groupKeys.Count != layerSets.Count)
        {
            throw new ArgumentException("one layer set per region group");
        }

        int groups = groupKeys.Count;
        _keys = new RegionGroupKey[groups];
        _sets = new LayerSet[groups];
        _offset = new int[groups + 1];
        for (int r = 0; r < groups; r++)
        {
            _keys[r] = groupKeys[r];
            _sets[r] = layerSets[r];
            if (_sets[r].Group.Value != r)
            {
                throw new ArgumentException("layer set r must belong to region group r", nameof(layerSets));
            }

            if (r > 0 && _keys[r - 1].CompareTo(_keys[r]) >= 0)
            {
                throw new ArgumentException("region groups must be numbered in stable-key order (ADR-040 D2)", nameof(groupKeys));
            }

            _offset[r + 1] = checked(_offset[r] + _sets[r].Count);
        }

        int n = _offset[groups];
        _groupOfSlot = new int[n];
        _merge = new int[n];
        for (int r = 0; r < groups; r++)
        {
            for (int t = _offset[r]; t < _offset[r + 1]; t++)
            {
                _groupOfSlot[t] = r;
                _merge[t] = t;
            }
        }

        // 合并全序：(TopNm, r, i) 升序。槽位号 t 在同一 r 内随 i 递增，故 (TopNm, t) 与之等价。
        StableSort.Sort(_merge.AsSpan(), Comparer<int>.Create(CompareMerge));
        _mergeRank = new int[n];
        for (int m = 0; m < n; m++)
        {
            _mergeRank[_merge[m]] = m;
        }
    }

    public int GroupCount => _sets.Length;

    /// <summary>工作单元总数 N。</summary>
    public int UnitCount => _merge.Length;

    public LayerSet LayerSet(RegionGroupId group) => _sets[group.Value];

    public RegionGroupKey GroupKey(RegionGroupId group) => _keys[group.Value];

    /// <summary>单元 (r, i) 的槽位号 offset[r] + i。</summary>
    public int Slot(RegionGroupId group, int layer)
    {
        LayerSet set = _sets[group.Value];
        ArgumentOutOfRangeException.ThrowIfNegative(layer);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(layer, set.Count);
        return _offset[group.Value] + layer;
    }

    public UnitRef UnitOfSlot(int slot) => new(new RegionGroupId(_groupOfSlot[slot]), slot - _offset[_groupOfSlot[slot]]);

    public LayerSpec LayerOfSlot(int slot)
    {
        int r = _groupOfSlot[slot];
        return _sets[r][slot - _offset[r]];
    }

    /// <summary>合并序 m 处的槽位号。</summary>
    public int SlotAtRank(int rank) => _merge[rank];

    /// <summary>槽位号 t 的合并序。</summary>
    public int RankOfSlot(int slot) => _mergeRank[slot];

    public int[] SameInstanceSlotsAtTop(RegionGroupId group, int layer) => SameInstanceSlotsAtZ(group, _sets[group.Value][layer].TopNm);

    /// <summary>
    /// 同 <see cref="SameInstanceSlotsAtTop"/>，按层顶 <paramref name="top"/> 取（按区域合层的细网格层上可以没有任何组的层，此时为空）。
    /// </summary>
    public int[] SameInstanceSlotsAtZ(RegionGroupId group, long top)
    {
        RegionGroupKey key = _keys[group.Value];
        var slots = new List<int>();
        for (int r = 0; r < _sets.Length; r++)
        {
            if (_keys[r].ObjectIndex != key.ObjectIndex || _keys[r].Instance != key.Instance)
            {
                continue;
            }

            int i = FindLayerWithTop(_sets[r], top);
            if (i >= 0)
            {
                slots.Add(_offset[r] + i);
            }
        }

        return [.. slots];
    }

    /// <summary>跨单元窗口（按 Z 定义）：对同实例的每个组 r′（含本组），返回相对单元 (group, layer) 的第 <paramref name="offset"/> 层的槽位：offset = 0 为层顶相同的层；&lt; 0
    /// 为层顶 ≤ 本单元层底的各层中自上而下第 |offset| 层；&gt; 0 为层底 ≥ 本单元层顶的各层中自下而上第 offset 层。不存在的组跳过；结果按 r′ 升序。</summary>
    public int[] WindowSlots(RegionGroupId group, int layer, int offset)
    {
        LayerSpec self = _sets[group.Value][layer];
        RegionGroupKey key = _keys[group.Value];
        var slots = new List<int>();
        for (int r = 0; r < _sets.Length; r++)
        {
            if (_keys[r].ObjectIndex != key.ObjectIndex || _keys[r].Instance != key.Instance)
            {
                continue;
            }

            LayerSet set = _sets[r];
            int i;
            if (offset == 0)
            {
                i = FindLayerWithTop(set, self.TopNm);
            }
            else if (offset < 0)
            {
                int below = LastWithTopAtMost(set, self.BottomNm);
                i = below < 0 ? -1 : below + offset + 1;
            }
            else
            {
                int above = FirstWithBottomAtLeast(set, self.TopNm);
                i = above < 0 ? -1 : above + offset - 1;
            }

            if (i >= 0 && i < set.Count)
            {
                slots.Add(_offset[r] + i);
            }
        }

        return [.. slots];
    }

    public int[] SlotsBelow(RegionGroupId group, long zNm)
    {
        RegionGroupKey key = _keys[group.Value];
        var slots = new List<int>();
        for (int r = 0; r < _sets.Length; r++)
        {
            if (_keys[r].ObjectIndex != key.ObjectIndex || _keys[r].Instance != key.Instance)
            {
                continue;
            }

            int i = LastWithTopAtMost(_sets[r], zNm);
            if (i >= 0)
            {
                slots.Add(_offset[r] + i);
            }
        }

        return [.. slots];
    }

    private static int LastWithTopAtMost(LayerSet set, long z)
    {
        int lo = 0;
        int hi = set.Count - 1;
        int found = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (set[mid].TopNm <= z)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return found;
    }

    private static int FirstWithBottomAtLeast(LayerSet set, long z)
    {
        int lo = 0;
        int hi = set.Count - 1;
        int found = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (set[mid].BottomNm >= z)
            {
                found = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return found;
    }

    private static int FindLayerWithTop(LayerSet set, long top)
    {
        int lo = 0;
        int hi = set.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            long t = set[mid].TopNm;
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

    private int CompareMerge(int a, int b)
    {
        int c = LayerOfSlot(a).TopNm.CompareTo(LayerOfSlot(b).TopNm);
        return c != 0 ? c : a.CompareTo(b);
    }
}
