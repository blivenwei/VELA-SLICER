using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 副本的区域组与单元对应到来源的区域组与单元（D-PERF-011 2.2）。只收两边的区域组逐个相同的副本，其余照常各算各的。
/// </summary>
internal sealed class SliceCopies
{
    private readonly SlicePlan _plan;
    private readonly int[] _sourceGroup;   // 副本区域组 → 来源区域组；−1 为照常求
    private readonly CopySource[] _source; // 副本区域组 → 来源实例与平移
    private readonly int[] _sourceSlot;    // 副本单元 → 来源单元；−1 为照常求

    private SliceCopies(SlicePlan plan, int[] sourceGroup, CopySource[] source, Dictionary<(int Obj, int Inst), CopySource> sources)
    {
        _plan = plan;
        _sourceGroup = sourceGroup;
        _source = source;
        Sources = sources;
        _sourceSlot = new int[plan.Layers.UnitCount];
        for (int t = 0; t < _sourceSlot.Length; t++)
        {
            UnitRef u = plan.Layers.UnitOfSlot(t);
            int g = sourceGroup[u.Group.Value];
            _sourceSlot[t] = g < 0 ? -1 : plan.Layers.Slot(new RegionGroupId(g), u.GroupLayer);
        }
    }

    /// <summary>实际共用的副本（物体，实例）→ 来源与平移。</summary>
    internal IReadOnlyDictionary<(int Obj, int Inst), CopySource> Sources { get; }

    /// <summary>由规划求；没有可共用的副本时为 null。多头独立层高（合层与让出按组间关系求）与混色 Local-Z（逐层计划挂在单元上）整盘不共用。</summary>
    internal static SliceCopies? Of(SlicePlan plan)
    {
        SliceSettings settings = plan.Settings;
        if (plan.Scene.Copies is not { } copies || settings.MultiHead is { Enabled: true } || settings.RegionRuns is not null || settings.Mixed?.LocalZ is not null)
        {
            return null;
        }

        var groups = new Dictionary<(int, int), List<GroupPlan>>();
        foreach (GroupPlan g in plan.Groups)
        {
            (int, int) key = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
            if (!groups.TryGetValue(key, out List<GroupPlan>? list))
            {
                list = [];
                groups.Add(key, list);
            }

            list.Add(g);
        }

        var sourceGroup = new int[plan.Groups.Count];
        Array.Fill(sourceGroup, -1);
        var source = new CopySource[plan.Groups.Count];
        var used = new Dictionary<(int Obj, int Inst), CopySource>();
        foreach (((int Obj, int Inst) copy, CopySource s) in copies.Sources)
        {
            if (!groups.TryGetValue(copy, out List<GroupPlan>? mine) || !groups.TryGetValue((s.Obj, s.Inst), out List<GroupPlan>? theirs) || !Same(plan, mine, theirs))
            {
                continue;
            }

            used.Add(copy, s);
            for (int k = 0; k < mine.Count; k++)
            {
                sourceGroup[mine[k].Id] = theirs[k].Id;
                source[mine[k].Id] = s;
            }
        }

        return used.Count == 0 ? null : new SliceCopies(plan, sourceGroup, source, used);
    }

    private static bool Same(SlicePlan plan, List<GroupPlan> a, List<GroupPlan> b)
    {
        if (a.Count != b.Count || (plan.Settings.Combos is { } combos && !combos.SameEntries(a[0].Key.ObjectIndex, b[0].Key.ObjectIndex)))
        {
            return false;
        }

        for (int k = 0; k < a.Count; k++)
        {
            GroupPlan x = a[k], y = b[k];
            if (x.Key.Filament != y.Key.Filament || x.Tool != y.Tool || x.ZBase != y.ZBase || x.ZTop != y.ZTop || x.LiftNm != y.LiftNm
                || !x.Layers.Layers.SequenceEqual(y.Layers.Layers)
                || !SameParts(plan, x.Printable, y.Printable) || !SameParts(plan, x.Negative, y.Negative) || !SameParts(plan, x.Modifiers, y.Modifiers))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameParts(SlicePlan plan, int[] a, int[] b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int k = 0; k < a.Length; k++)
        {
            if (plan.Scene.Parts[a[k]].PartIndex != plan.Scene.Parts[b[k]].PartIndex)
            {
                return false;
            }
        }

        return true;
    }

    internal bool IsCopy(GroupPlan group) => _sourceGroup[group.Id] >= 0;

    /// <summary>副本单元的来源单元；−1 为照常求。</summary>
    internal int SourceOf(int slot) => _sourceSlot[slot];

    /// <summary>执行器用的副本表：<paramref name="move"/> 以（本单元的平移，来源的结果）给出本单元的结果。<paramref name="regions"/> 为 P4：每物体一条的警告按
    /// <see cref="SlicePlan.PaintedXyWarnings"/> 归到各物体自己的单元。</summary>
    internal CopiedSlots<T> Slots<T>(Func<UnitShift, T, T> move, bool regions = false)
        where T : class =>
        new(SourceOf, (slot, value) => move(ShiftOf(slot), value), (slot, key, from) => Warnings(slot, key, from, regions));

    /// <summary>来源单元的结果平移到副本单元 <paramref name="slot"/>。</summary>
    internal UnitShift ShiftOf(int slot)
    {
        RegionGroupId group = _plan.Layers.UnitOfSlot(slot).Group;
        CopySource s = _source[group.Value];
        RegionGroupKey key = _plan.Groups[group.Value].Key;
        return new UnitShift(s.Dx, s.Dy, key.ObjectIndex, key.Instance, group);
    }

    // 来源的警告换成本单元的键与物体、实例；"涂色物体不做 XY 补偿"每物体一条，来源的不抄，由本物体的发出单元自己发。
    private WarningRecord[]? Warnings(int slot, long key, WarningRecord[]? from, bool regions)
    {
        UnitRef u = _plan.Layers.UnitOfSlot(slot);
        GroupPlan g = _plan.Groups[u.Group.Value];
        var list = new List<WarningRecord>();
        if (regions && SlicingStages.EmitsPaintedXyWarning(_plan, g, u.GroupLayer))
        {
            (WarningCode code, WarningLocation location, Messages.MessageText message) = SlicingStages.PaintedXyWarning(g);
            list.Add(WarningRecord.Of(code, key, 0, location, null, message));
        }

        foreach (WarningRecord w in from ?? [])
        {
            if (w.Code == SlicingWarnings.XyCompensationPainted)
            {
                continue;
            }

            list.Add(w with
            {
                UnitKey = key,
                EmitSequence = list.Count,
                Location = w.Location with
                {
                    ObjectIndex = w.Location.ObjectIndex is null ? null : g.Key.ObjectIndex,
                    InstanceIndex = w.Location.InstanceIndex is null ? null : g.Key.Instance,
                },
            });
        }

        return list.Count == 0 ? null : [.. list];
    }

    /// <summary>副本实例的第一个区域组 → 来源实例的第一个区域组。</summary>
    internal IEnumerable<(int Copy, int Source)> FirstGroups()
    {
        for (int g = 0; g < _sourceGroup.Length; g++)
        {
            if (_sourceGroup[g] >= 0 && _plan.Groups[g].FirstGroupOfInstance == g)
            {
                yield return (g, _sourceGroup[g]);
            }
        }
    }
}
