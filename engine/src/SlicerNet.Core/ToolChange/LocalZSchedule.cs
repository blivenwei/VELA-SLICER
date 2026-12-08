using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// Local-Z 子层路径的层内排程〔Lix 3bd21e04：GCode.cpp 的排序与分组、emit_local_z_legacy、依赖链排程；LocalZOrderOptimizer.hpp order_bucket_extruders〕：
/// 从当前耗材起排出各段（耗材，子层路径），相邻同耗材的段并成一块（原版不换刀）。返回子层块与排完后的当前耗材（名义层从它起旋转）。
/// </summary>
internal static class LocalZSchedule
{
    private const double Epsilon = 1e-4; // 原版 EPSILON

    public static (ToolBlock[] Phases, FilamentId? Active) Phases(IReadOnlyList<LocalZPass> passes, FilamentId? active)
    {
        ArgumentNullException.ThrowIfNull(passes);
        LocalZPass[] refs = [.. passes];
        // 按 print_z、物体、子层序。
        StableSort.Sort(refs.AsSpan(), Comparer<LocalZPass>.Create(static (a, b) =>
        {
            int c = a.PrintZ.CompareTo(b.PrintZ);
            if (c != 0)
            {
                return c;
            }

            c = a.Object.CompareTo(b.Object);
            return c != 0 ? c : a.PassIndex.CompareTo(b.PassIndex);
        }));

        var phases = new List<(FilamentId Filament, ToolId Tool, List<PathSegment> Segments)>();
        bool dependency = refs.Length > 0 && Array.TrueForAll(refs, static p => p.DependencyGroup != 0);
        FilamentId? last = null;
        if (dependency)
        {
            // 依赖链排程照原版：可先打较高的子层、再在其旁打较低的子层；卡死时退回 legacy。
            last = Dependency(refs, active, phases);
        }

        if (last is null)
        {
            phases.Clear();
            last = Legacy(refs, active, phases);
        }

        var blocks = new List<ToolBlock>(phases.Count);
        for (int i = 0; i < phases.Count; i++)
        {
            (FilamentId f, ToolId t, List<PathSegment> segs) = phases[i];
            var merged = new List<PathSegment>(segs);
            while (i + 1 < phases.Count && phases[i + 1].Filament == f)
            {
                merged.AddRange(phases[++i].Segments);
            }

            if (merged.Count > 0)
            {
                blocks.Add(new ToolBlock(f, t, merged) { LocalZ = true });
            }
        }

        return ([.. blocks], blocks.Count == 0 ? active : last);
    }

    private static List<FilamentId> Extruders(LocalZPass p)
    {
        var list = new List<FilamentId>(p.ByFilament.Count);
        foreach ((FilamentId f, ToolId _, IReadOnlyList<PathSegment> segs) in p.ByFilament)
        {
            if (segs.Count > 0)
            {
                list.Add(f);
            }
        }

        return list;
    }

    private static (ToolId Tool, IReadOnlyList<PathSegment> Segments)? Of(LocalZPass p, FilamentId f)
    {
        foreach ((FilamentId g, ToolId t, IReadOnlyList<PathSegment> segs) in p.ByFilament)
        {
            if (g == f)
            {
                return (t, segs);
            }
        }

        return null;
    }

    private static int GroupEnd(LocalZPass[] refs, int start)
    {
        int end = start + 1;
        while (end < refs.Length && Math.Abs(refs[start].PrintZ - refs[end].PrintZ) <= Epsilon)
        {
            end++;
        }

        return end;
    }

    // 同一 print_z 的子层为一组；组内耗材按 order_bucket_extruders（从当前耗材起旋转，与下一组共有的第一个耗材移到末尾）。
    private static FilamentId? Legacy(LocalZPass[] refs, FilamentId? active, List<(FilamentId, ToolId, List<PathSegment>)> phases)
    {
        int i = 0;
        while (i < refs.Length)
        {
            int end = GroupEnd(refs, i);
            var group = new List<FilamentId>();
            for (int k = i; k < end; k++)
            {
                foreach (FilamentId f in Extruders(refs[k]))
                {
                    if (!group.Contains(f))
                    {
                        group.Add(f);
                    }
                }
            }

            var next = new List<FilamentId>();
            if (end < refs.Length)
            {
                int nextEnd = GroupEnd(refs, end);
                for (int k = end; k < nextEnd; k++)
                {
                    foreach (FilamentId f in Extruders(refs[k]))
                    {
                        if (!next.Contains(f))
                        {
                            next.Add(f);
                        }
                    }
                }
            }

            FilamentId? preferred = null;
            foreach (FilamentId f in group)
            {
                if (next.Contains(f))
                {
                    preferred = f;
                    break;
                }
            }

            foreach (FilamentId f in OrderBucket(group, active, preferred))
            {
                var segs = new List<PathSegment>();
                ToolId tool = default;
                for (int k = i; k < end; k++)
                {
                    if (Of(refs[k], f) is { } e)
                    {
                        tool = e.Tool;
                        segs.AddRange(e.Segments);
                    }
                }

                phases.Add((f, tool, segs));
                active = f;
            }

            i = end;
        }

        return active ?? (phases.Count > 0 ? phases[^1].Item1 : null);
    }

    // LocalZOrderOptimizer::order_bucket_extruders。
    internal static List<FilamentId> OrderBucket(List<FilamentId> extruders, FilamentId? current, FilamentId? preferredLast)
    {
        var list = new List<FilamentId>(extruders.Count);
        foreach (FilamentId f in extruders)
        {
            if (list.Count == 0 || list[^1] != f)
            {
                list.Add(f);
            }
        }

        if (list.Count == 0)
        {
            return list;
        }

        if (current is FilamentId c && list.IndexOf(c) is int at and > 0)
        {
            var rotated = new List<FilamentId>(list.Count);
            for (int k = 0; k < list.Count; k++)
            {
                rotated.Add(list[(at + k) % list.Count]);
            }

            list = rotated;
        }

        if (preferredLast is FilamentId p && list.Count > 1 && list[0] != p)
        {
            int idx = list.IndexOf(p, 1);
            if (idx > 0)
            {
                list.RemoveAt(idx);
                list.Add(p);
            }
        }

        return list;
    }

    private sealed class PassState(LocalZPass pass, List<FilamentId> remaining, int chain)
    {
        public LocalZPass Pass { get; } = pass;

        public List<FilamentId> Remaining { get; } = remaining;

        public int Chain { get; } = chain;

        public int ChainPos { get; set; }

        public bool Ready { get; set; }

        public bool Completed { get; set; }
    }

    // 依赖链排程：每个（物体，依赖组）一条链，按依赖序推进；每步取就绪子层里的一个耗材（在用耗材优先，否则就绪数、未完数多者、号小者）。
    // 卡死时返回 null（调用方退回 legacy）。
    private static FilamentId? Dependency(LocalZPass[] refs, FilamentId? active, List<(FilamentId, ToolId, List<PathSegment>)> phases)
    {
        var chainIndex = new Dictionary<(int, int), int>();
        var chains = new List<List<int>>();
        var states = new List<PassState>(refs.Length);
        foreach (LocalZPass p in refs)
        {
            var key = (p.Object, p.DependencyGroup);
            if (!chainIndex.TryGetValue(key, out int ci))
            {
                ci = chains.Count;
                chainIndex[key] = ci;
                chains.Add([]);
            }

            chains[ci].Add(states.Count);
            states.Add(new PassState(p, Extruders(p), ci));
        }

        foreach (List<int> chain in chains)
        {
            int[] arr = [.. chain];
            StableSort.Sort(arr.AsSpan(), Comparer<int>.Create((a, b) =>
            {
                LocalZPass l = states[a].Pass, r = states[b].Pass;
                if (l.DependencyOrder != r.DependencyOrder)
                {
                    return l.DependencyOrder.CompareTo(r.DependencyOrder);
                }

                if (Math.Abs(l.PrintZ - r.PrintZ) > Epsilon)
                {
                    return l.PrintZ.CompareTo(r.PrintZ);
                }

                return l.PassIndex.CompareTo(r.PassIndex);
            }));
            chain.Clear();
            chain.AddRange(arr);
            for (int k = 0; k < chain.Count; k++)
            {
                states[chain[k]].ChainPos = k;
            }

            if (chain.Count > 0)
            {
                states[chain[0]].Ready = true;
            }
        }

        int completed = 0;
        FilamentId? simulated = active;
        while (completed < states.Count)
        {
            FilamentId? chosen = Choose(states, simulated);
            if (chosen is not FilamentId f)
            {
                return null;
            }

            var ready = new List<int>();
            for (int k = 0; k < states.Count; k++)
            {
                if (states[k].Ready && !states[k].Completed && states[k].Remaining.Contains(f))
                {
                    ready.Add(k);
                }
            }

            if (ready.Count == 0)
            {
                return null;
            }

            int[] order = [.. ready];
            StableSort.Sort(order.AsSpan(), Comparer<int>.Create((a, b) =>
            {
                LocalZPass l = states[a].Pass, r = states[b].Pass;
                if (Math.Abs(l.PrintZ - r.PrintZ) > Epsilon)
                {
                    return l.PrintZ.CompareTo(r.PrintZ);
                }

                if (l.Object != r.Object)
                {
                    return l.Object.CompareTo(r.Object);
                }

                return l.PassIndex.CompareTo(r.PassIndex);
            }));

            var segs = new List<PathSegment>();
            ToolId tool = default;
            foreach (int k in order)
            {
                if (Of(states[k].Pass, f) is { } e)
                {
                    tool = e.Tool;
                    segs.AddRange(e.Segments);
                }
            }

            phases.Add((f, tool, segs));
            var newlyCompleted = new List<int>();
            foreach (int k in order)
            {
                if (states[k].Remaining.Remove(f) && states[k].Remaining.Count == 0)
                {
                    newlyCompleted.Add(k);
                }
            }

            foreach (int k in newlyCompleted)
            {
                PassState st = states[k];
                if (st.Completed)
                {
                    continue;
                }

                st.Ready = false;
                st.Completed = true;
                completed++;
                List<int> chain = chains[st.Chain];
                if (st.ChainPos + 1 < chain.Count)
                {
                    states[chain[st.ChainPos + 1]].Ready = true;
                }
            }

            simulated = f;
        }

        return simulated ?? (phases.Count > 0 ? phases[^1].Item1 : null);
    }

    private static FilamentId? Choose(List<PassState> states, FilamentId? active)
    {
        var ready = new List<FilamentId>();
        foreach (PassState st in states)
        {
            if (!st.Ready || st.Completed)
            {
                continue;
            }

            foreach (FilamentId f in st.Remaining)
            {
                if (!ready.Contains(f))
                {
                    ready.Add(f);
                }
            }
        }

        if (ready.Count == 0)
        {
            return null;
        }

        if (active is FilamentId a && ready.Contains(a))
        {
            return a;
        }

        FilamentId? best = null;
        int bestReady = 0, bestFuture = 0;
        foreach (FilamentId f in ready)
        {
            int readyCount = 0, future = 0;
            foreach (PassState st in states)
            {
                if (st.Completed || !st.Remaining.Contains(f))
                {
                    continue;
                }

                future++;
                if (st.Ready)
                {
                    readyCount++;
                }
            }

            if (best is not FilamentId b || readyCount > bestReady || (readyCount == bestReady && future > bestFuture)
                || (readyCount == bestReady && future == bestFuture && f.Value < b.Value))
            {
                best = f;
                bestReady = readyCount;
                bestFuture = future;
            }
        }

        return best;
    }
}
