using System;
using System.Collections.Generic;

namespace SlicerNet.Core.ToolChange.Type1;

internal sealed record Type1PlanSequence(IReadOnlyList<Type1PlanCall> Calls, IReadOnlyList<int> UsedFilamentIds, IReadOnlyList<int> LastLayerNoFill);

/// <summary>
/// type1 一支的规划入口，照译原版 <c>Print::_make_wipe_tower</c> 的逐层循环。本类只排出 <c>plan_toolchange</c> 的调用序列，塔体照序列重放。
/// </summary>
internal static class Type1Planning
{
    /// <summary>
    /// 逐层排出调用序列。
    /// <paramref name="nozzle"/>(耗材, 层号) 给出 (喷嘴组, 头)，没有时为 null（原版 <c>get_nozzle_for_filament</c>；层号 −1 为开打前）。
    /// <paramref name="intoObjects"/>(层号, 原耗材, 新耗材, 冲刷量) 返回扣去冲进物体后的余量（原版 <c>mark_wiping_extrusions</c>）。
    /// <paramref name="wrappingOrTimelapse"/>：<c>enable_wrapping_detection</c> 或平滑延时摄影，塔逐层出到底。
    /// </summary>
    public static Type1PlanSequence Build(
        IReadOnlyList<Type1LayerTools> layers,
        int firstFilament,
        Type1Flush flush,
        Func<int, int, (int NozzleGroup, int Extruder)?> nozzle,
        Func<int, int, int, float, float> intoObjects,
        bool wrappingOrTimelapse)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(flush);
        ArgumentNullException.ThrowIfNull(nozzle);
        ArgumentNullException.ThrowIfNull(intoObjects);

        var calls = new List<Type1PlanCall>();
        var used = new SortedSet<int>();
        var noFill = new List<int>();
        var recorder = new Type1Flush.NozzleRecorder();
        void Plan(Type1PlanCall c) => calls.Add(c);

        int current = firstFilament;
        if (nozzle(current, -1) is { } n0)
        {
            recorder.Set(n0.NozzleGroup, current);
        }

        for (int idx = 0; idx < layers.Count; idx++)
        {
            Type1LayerTools lt = layers[idx];
            if (!lt.HasWipeTower)
            {
                // 没有塔板的层（只有支撑的分数层）照常经普通换刀路径换耗材；喷嘴记录与当前耗材照样推进，下一塔层据此规划换回（5996–6006）。
                if (lt.Filaments.Count > 0)
                {
                    int[] rot = Rotate(lt.Filaments, current);
                    foreach (int f in rot)
                    {
                        used.Add(f);
                        if (nozzle(f, idx) is { } nz)
                        {
                            recorder.Set(nz.NozzleGroup, f);
                        }
                    }

                    current = rot[^1];
                }

                continue;
            }

            float z = lt.PrintZ;
            float h = lt.WipeTowerLayerHeight;
            Plan(new Type1PlanCall(z, h, current, current, 0f, 0f, 0f, idx));
            foreach (int f in lt.Filaments)
            {
                used.Add(f);
            }

            foreach (int f in Rotate(lt.Filaments, current))
            {
                if (f == current)
                {
                    continue;
                }

                float purge = 0f;
                if (nozzle(f, idx) is { } nz)
                {
                    int from = current;
                    int? inNozzle = recorder.Get(nz.NozzleGroup);
                    purge = inNozzle is int prev && prev != f ? intoObjects(idx, from, f, flush.Volume(nz.Extruder, prev, f)) : 0f;
                    recorder.Set(nz.NozzleGroup, f);
                }

                purge = Math.Max(0f, purge - flush.GrabPurgeVolume(f));
                (float ec, float nc) = flush.WipeVolume(f);
                Plan(new Type1PlanCall(z, h, current, f, ec, nc, purge, idx));
                current = f;
            }

            if (wrappingOrTimelapse)
            {
                if (lt.WipeTowerPartitions == 0)
                {
                    noFill.Add(idx); // ToolOrdering 层号，A2 按 Type1PlanCall.OrderingLayerIdx 对上
                }

                continue;
            }

            if (idx == layers.Count - 1 || layers[idx + 1].WipeTowerPartitions == 0)
            {
                break;
            }
        }

        return new Type1PlanSequence(calls, [.. used], noFill);
    }

    /// <summary>原版 <c>rotate_extruders_to_start_with</c>：含起点时旋转到以它开头，否则原样。</summary>
    internal static int[] Rotate(IReadOnlyList<int> filaments, int start)
    {
        var r = new int[filaments.Count];
        int at = -1;
        for (int i = 0; i < filaments.Count; i++)
        {
            if (filaments[i] == start)
            {
                at = i;
                break;
            }
        }

        for (int i = 0; i < r.Length; i++)
        {
            r[i] = filaments[at < 0 ? i : (at + i) % r.Length];
        }

        return r;
    }
}
