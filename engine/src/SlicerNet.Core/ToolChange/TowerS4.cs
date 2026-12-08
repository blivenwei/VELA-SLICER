using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

internal enum S4OffReason
{
    None,
    ByObject,
    TowerType,
    NearTower,
    AllLayersNeeded,
    NotFaster,
    ClearanceAssertion,
}

/// <summary>一个实例的落差上限：塔顶以上允许高出 <c>AllowedNm</c>（物体顶 <c>TopNm</c>，从盘面量）。</summary>
internal readonly record struct S4RiseLimit(long TopNm, long AllowedNm);

/// <summary>S4（<c>u1tco_tower_change_layers_only</c> = 1）的切片前决定〔Core TowerS4.cpp prepare_s4〕。<see cref="Active"/>
/// 为假时每个无换刀塔层都打（整塔），但仍按跳过稀疏层的规则生成。</summary>
/// <param name="Active">落差上限规划塔层；假时保留全部塔层。</param>
/// <param name="OffReason">不生效的原因（生效时为 <see cref="S4OffReason.None"/>）。</param>
/// <param name="Limits">各实例的落差上限（远处档位）。</param>
/// <param name="ZVelocity">时间模型的 Z 速度上限（mm/s，<c>kinematics.max_z_velocity</c>）。</param>
/// <param name="ZAccel">时间模型的 Z 加速度上限（mm/s²，<c>kinematics.max_z_accel</c>）。</param>
internal sealed record S4Settings(bool Active, S4OffReason OffReason, IReadOnlyList<S4RiseLimit> Limits, double ZVelocity, double ZAccel)
{
    /// <summary>不生效：整塔。</summary>
    internal static S4Settings Off(S4OffReason reason, double zVelocity, double zAccel) => new(false, reason, [], zVelocity, zAccel);
}

/// <summary>S4：塔只打在换刀层。照原版翻译〔Core TowerS4.cpp；WipeTower2.cpp
/// plan_u1tco_kept_layers〕：借用跳过稀疏层的压缩塔，另把"跳过会使下一层够不着"的无换刀塔层留下（落差上限），再用时间模型在候选停止层中取最快的方案。</summary>
internal static class TowerS4
{
    internal const string SwitchKey = "u1tco_tower_change_layers_only";

    /// <summary>原版 EPSILON（1e-4 mm）。</summary>
    private const double EpsilonMm = 1e-4;

    /// <summary>无换刀塔层每毫米（宽 + 深）的打印时间〔Core：TowerS4.hpp SPARSE_LAYER_S_PER_MM〕。</summary>
    private const double SparseLayerSPerMm = 0.1;

    /// <summary>一个塔层（规划用，毫米）：层顶 Z、片厚、本层换刀次数。</summary>
    internal readonly record struct Layer(double PrintZ, double Height, int ToolChanges)
    {
        public bool ToolChange => ToolChanges > 0;
    }

    /// <summary>tco 报告里的原因代码〔Core：TowerS4.cpp s4_off_reason_code〕。</summary>
    internal static string Code(S4OffReason r) => r switch
    {
        S4OffReason.ByObject => "by_object",
        S4OffReason.TowerType => "tower_type",
        S4OffReason.NearTower => "near_tower",
        S4OffReason.AllLayersNeeded => "all_layers_needed",
        S4OffReason.NotFaster => "not_faster",
        S4OffReason.ClearanceAssertion => "clearance_assertion",
        _ => string.Empty,
    };

    /// <summary>切片前决定〔Core prepare_s4〕：逐件打印、占地求不出时整塔；任一实例落在近处档位且高出允许值时整塔（near_tower）；其余实例的远处档位作落差上限。占地与 E-TC-007 预查相同，物体高从盘面量（偏严）。</summary>
    internal static S4Settings Prepare(bool byObject, RectNm? zone, ObjectTable objects, CompactedTowerClearanceSettings c, double zVelocity, double zAccel)
    {
        if (byObject)
        {
            return S4Settings.Off(S4OffReason.ByObject, zVelocity, zAccel);
        }

        if (zone is not RectNm e || e.Width <= 0 || e.Depth <= 0)
        {
            return S4Settings.Off(S4OffReason.TowerType, zVelocity, zAccel);
        }

        Point2[] tower = [new(e.MinX, e.MinY), new(e.MaxX, e.MinY), new(e.MaxX, e.MaxY), new(e.MinX, e.MaxY)];
        var limits = new List<S4RiseLimit>();
        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (!inst.Printable)
                {
                    continue;   // 不可打印实例原版不建 PrintInstance（同 CompactedTowerClearance.Check）
                }

                long top = inst.PlanHeightNm ?? 0;
                if (CompactedTowerClearance.Tiers(tower, inst, c, top, Validation.Collision.ToolheadBox.U1) is not { } t)
                {
                    continue;
                }

                bool nearTier = t.Allowed < t.Far - CompactedTowerClearance.EpsilonNm;
                if (nearTier && top > t.Allowed + CompactedTowerClearance.EpsilonNm)
                {
                    return S4Settings.Off(S4OffReason.NearTower, zVelocity, zAccel);
                }

                limits.Add(new S4RiseLimit(top, t.Far));
            }
        }

        return new S4Settings(true, S4OffReason.None, limits, zVelocity, zAccel);
    }

    /// <summary>
    /// 落差上限要求打的无换刀层〔Core：TowerS4.cpp plan_kept_layers〕：塔顶起于 <paramref name="baseZ"/>，只有换刀层与保留层使它长高；
    /// 跳过本层后下一层若够不着（某实例 min(物体顶, 层顶) − 塔顶 > 允许值），本层保留。首层照打、不记为保留。
    /// </summary>
    internal static bool[] PlanKept(IReadOnlyList<Layer> layers, IReadOnlyList<S4RiseLimit> limits, double baseZ)
    {
        var kept = new bool[layers.Count];
        bool Reachable(double printZ, double towerZ)
        {
            foreach (S4RiseLimit l in limits)
            {
                if (Math.Min(l.TopNm / 1e6, printZ) - towerZ > (l.AllowedNm / 1e6) + EpsilonMm)
                {
                    return false;
                }
            }

            return true;
        }

        double towerZ = baseZ;
        for (int i = 0; i < layers.Count; i++)
        {
            bool grows = layers[i].ToolChange;
            if (!grows && i > 0 && i + 1 < layers.Count && !Reachable(layers[i + 1].PrintZ, towerZ + layers[i + 1].Height))
            {
                kept[i] = grows = true;
            }

            if (grows)
            {
                towerZ += layers[i].Height;
            }
        }

        return kept;
    }

    /// <summary>一段 <paramref name="d"/> mm 的静止到静止 Z 运动（梯形，太短时三角形）〔Core：TowerS4.cpp z_move_time〕。</summary>
    internal static double ZMoveTime(double d, double v, double a)
    {
        if (d <= 0 || v <= 0 || a <= 0)
        {
            return 0;
        }

        return d < v * v / a ? 2 * Math.Sqrt(d / a) : (d / v) + (v / a);
    }

    /// <summary>
    /// 方案在塔上多花的时间〔Core：TowerS4.cpp tower_plan_time〕：保留的无换刀层，以及每次到访（每次换刀、每个保留层）从层顶降到塔顶再升回。
    /// </summary>
    internal static double PlanTime(IReadOnlyList<Layer> layers, bool[] kept, double baseZ, double sparseLayerS, double v, double a)
    {
        double towerZ = baseZ, t = 0;
        for (int i = 0; i < layers.Count; i++)
        {
            if (!layers[i].ToolChange && !kept[i])
            {
                continue;
            }

            towerZ += layers[i].Height;
            double drop = Math.Max(0, layers[i].PrintZ - towerZ);
            int visits = layers[i].ToolChange ? Math.Max(1, layers[i].ToolChanges) : 1;
            t += visits * 2 * ZMoveTime(drop, v, a);
            if (!layers[i].ToolChange && i > 0)
            {
                t += sparseLayerS;
            }
        }

        return t;
    }

    /// <summary>
    /// 时间模型选停止层〔Core：TowerS4.cpp choose_kept_layers〕：候选在落差上限方案 <paramref name="capped"/> 之上，把第 X 层（X = 10、20 …）以下的无换刀层全部保留；
    /// 严格更快才换，相同取保留少的。<paramref name="everyLayer"/>：落差上限方案有跳过而最快方案一层不跳。
    /// </summary>
    internal static bool[] ChooseKept(IReadOnlyList<Layer> layers, bool[] capped, double baseZ, double sparseLayerS, double v, double a, out bool everyLayer)
    {
        bool[] best = capped;
        double bestTime = PlanTime(layers, capped, baseZ, sparseLayerS, v, a);
        for (int x = 10; x < layers.Count + 10; x += 10)
        {
            var kept = (bool[])capped.Clone();
            for (int i = 0; i < Math.Min(x, layers.Count); i++)
            {
                kept[i] = kept[i] || !layers[i].ToolChange;
            }

            double t = PlanTime(layers, kept, baseZ, sparseLayerS, v, a);
            if (t < bestTime - 1e-9)
            {
                bestTime = t;
                best = kept;
            }
        }

        bool Skips(bool[] kept)
        {
            for (int i = 1; i < layers.Count; i++)
            {
                if (!layers[i].ToolChange && !kept[i])
                {
                    return true;
                }
            }

            return false;
        }

        everyLayer = Skips(capped) && !Skips(best);
        return best;
    }

    /// <summary>规划保留层〔Core plan_u1tco_kept_layers〕。返回每个塔层是否保留（换刀层为假）；<paramref name="state"/> 随之更新：时间模型认为整塔更快时 not_faster，一层都没跳过时
    /// all_layers_needed（两者都改为整塔）。</summary>
    internal static bool[] Kept(IReadOnlyList<Layer> layers, ref S4Settings state, double widthMm, double depthMm)
    {
        var keep = new bool[layers.Count];
        if (!state.Active)
        {
            for (int i = 0; i < keep.Length; i++)
            {
                keep[i] = !layers[i].ToolChange;
            }

            return keep;
        }

        bool[] kept = ChooseKept(layers, PlanKept(layers, state.Limits, 0), 0, SparseLayerSPerMm * (widthMm + depthMm), state.ZVelocity, state.ZAccel, out bool everyLayer);
        if (everyLayer)
        {
            state = state with { Active = false, OffReason = S4OffReason.NotFaster };
        }

        int skipped = 0;
        for (int i = 0; i < layers.Count; i++)
        {
            keep[i] = kept[i] && !layers[i].ToolChange;
            if (i > 0 && !layers[i].ToolChange && !kept[i])
            {
                skipped++;
            }
        }

        if (state.Active && skipped == 0)
        {
            state = state with { Active = false, OffReason = S4OffReason.AllLayersNeeded };
        }

        return keep;
    }
}
