using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.ToolChange;

internal static partial class TowerSizer
{
    private const long Float241SlackNm = 1_000;

    /// <summary>
    /// 终值尺寸（官方 <c>plan_tower_new</c>，<see cref="Tower241Planner.Plan"/>）：内区宽 = W − w_max，内区深 = D − w_max（D = Σ 块深 + w），
    /// 逐层深 = Σ 块的逐层深。块布局一律给出（单类别为单块）。失败时记 E-TC-003 并返回 null。
    /// </summary>
    private static TowerSizing? Compute241(
        TowerSizingInputs s, IReadOnlyList<long> thicknessNm, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, long heightNm,
        TowerWidths[] widths, long wMax, List<TcIssue> issues)
    {
        if (Tower241Planner.Plan(s, thicknessNm, eventsByLayer, widths, wMax, heightNm) is not Tower241Plan plan)
        {
            issues.Add(PlanTooSmall(heightNm, s.PrimeTowerWidthNm, TowerCheckTiming.Final));
            return null;
        }

        long wNm = Tower241Plan.Nm(plan.Width);
        long a = wNm - wMax;
        if (a <= 0)
        {
            issues.Add(PlanTooSmall(heightNm, wNm, TowerCheckTiming.Final));
            return null;
        }

        long depth = plan.Depth > 0 ? Math.Max(0, Tower241Plan.Nm(plan.Depth) - wMax) : 0;
        var depths = new long[eventsByLayer.Count];
        for (int t = 0; t < depths.Length; t++)
        {
            depths[t] = Tower241Plan.Nm(plan.LayerDepth[t]);
        }

        return new TowerSizing(a, depth, heightNm, wMax) { LayerDepthsNm = depths, PlanWidthNm = wNm, Blocks = plan.ToLayout(), Plan241 = plan };
    }

    /// <summary>P2 上界：段深按 <see cref="Tower241Planner.Segment"/>（首层特例之前）求；块深上界同分块塔，单类别为单块；塔深上界 = Σ 块深上界 +
    /// w_max。外形深再加单块居中的墙框越出、首层跨类别冲刷越过墙框上沿的 Δ₀ 上界与 1 µm 的 float 保守量。</summary>
    private static TowerSizeBound? UpperBound241(
        IReadOnlyList<FilamentId> used, long firstLayerNm, long layerNm, int layerCount, long heightNm, TowerSizingInputs s, List<TcIssue> issues, bool raftTower)
    {
        ExactRational p = Spacing(s);
        (TowerWidths[] widths, long wMax) = WidthsFor(s, used, p);
        var fw = new float[widths.Length];
        for (int f = 0; f < fw.Length; f++)
        {
            fw[f] = widths[f].W > 0 ? Tower241Planner.F(widths[f].W) : 0f;
        }

        float wPos = Tower241Planner.F(wMax);
        int n = used.Count - (s.ToolOrder.MayExceedMinimalChanges ? 0 : 1);
        float w0 = Tower241Planner.F(s.PrimeTowerWidthNm);
        bool rib = s.Outline.WallType == TowerWallType.Rib;
        var pairs = new List<TowerEvent>();
        foreach (FilamentId from in used)
        {
            foreach (FilamentId to in used)
            {
                if (from != to)
                {
                    pairs.Add(TowerEvent.Of(s, from, to));
                }
            }
        }

        var kinds = new List<(float H, bool First)> { (Tower241Planner.F(firstLayerNm), true) };
        if (layerCount > 1)
        {
            kinds.Add((Tower241Planner.F(layerNm), false));
        }

        var cats = new List<int>();
        foreach (FilamentId f in used)
        {
            int c = s.CategoryOf(f);
            if (!cats.Contains(c))
            {
                cats.Add(c);
            }
        }

        // 某候选宽下的块深上界 Σ_k B_k（不可规划的有序对不会出现在成功的塔里，跳过）、单段最小深与首层 Δ₀ 上界。
        (float Sum, float Min, float Delta)? Bound(float wc)
        {
            var best = new float[cats.Count];
            bool any = false;
            float min = float.MaxValue, delta = 0f;
            foreach ((float h, bool first) in kinds)
            {
                float full = 0f;
                var maxIn = new float[FilamentId.MaxCount];
                var maxOut = new float[FilamentId.MaxCount];
                foreach (TowerEvent e in pairs)
                {
                    Tower241Float.ChangeInputs ci = Tower241Planner.Inputs(s, e, wc, wPos, fw);
                    if (Tower241Planner.Segment(ci, h, (float)e.WipeMm3, s.PurgeExact) is not Tower241Float.Change ch)
                    {
                        continue;
                    }

                    any = true;
                    float du = ch.RammingDepth, dw = ch.RequiredDepth - ch.RammingDepth;
                    full = MathF.Max(full, du + dw);
                    min = MathF.Min(min, du + dw);
                    maxIn[e.To.Value] = MathF.Max(maxIn[e.To.Value], dw);
                    maxOut[e.From.Value] = MathF.Max(maxOut[e.From.Value], du);
                    if (first && cats.Count > 1)
                    {
                        delta = MathF.Max(delta, du - (du / ci.ExtraSpacing));
                    }
                }

                for (int k = 0; k < cats.Count; k++)
                {
                    float b = n * full;
                    if (!s.ToolOrder.MayExceedMinimalChanges)
                    {
                        float sum = 0f;
                        foreach (FilamentId f in used)
                        {
                            if (s.CategoryOf(f) == cats[k])
                            {
                                sum += maxIn[f.Value] + maxOut[f.Value];
                            }
                        }

                        b = MathF.Min(b, sum);
                    }

                    best[k] = MathF.Max(best[k], b);
                }
            }

            if (!any)
            {
                return null;
            }

            float total = 0f;
            foreach (float b in best)
            {
                total += b;
            }

            return (total, min, n * delta);
        }

        var candidates = new List<float>();
        if (rib)
        {
            if (Bound(w0) is not var (sum0, min0, _))
            {
                issues.Add(PlanTooSmall(heightNm, s.PrimeTowerWidthNm, TowerCheckTiming.PreSlice));
                return null;
            }

            float lo = Tower241Float.RibSquareWidth(min0, wPos, w0);
            float hi = Tower241Float.RibSquareWidth(sum0, wPos, w0);
            for (long q = (long)Mixed.CText.RoundHalfAway(lo / wPos); q <= (long)Mixed.CText.RoundHalfAway(hi / wPos); q++)
            {
                candidates.Add(q * wPos);
            }
        }
        else
        {
            candidates.Add(w0);
        }

        long plainA = 0, plainD = 0, plainW = 0, plainH = 0;
        bool feasible = false;
        long overshoot = checked((3 * wMax / 2) + 1);
        foreach (float wc in candidates)
        {
            long wcNm = Tower241Plan.Nm(wc);
            if (wcNm - wMax <= 0 || Bound(wc) is not var (sum, min, delta))
            {
                continue;
            }

            feasible = true;
            long dNm = checked(Tower241Plan.Nm(sum) + Float241SlackNm);
            long dLo = Math.Max(0, Tower241Plan.Nm(min) - Float241SlackNm);
            plainA = Math.Max(plainA, wcNm - wMax);
            plainD = Math.Max(plainD, dNm);
            (long ow, long od) = OutlineExtent(s.Outline, wcNm, dLo + wMax, dNm + wMax, heightNm);
            plainW = Math.Max(plainW, checked(ow + Float241SlackNm));
            plainH = Math.Max(plainH, checked(od + overshoot + Tower241Plan.Nm(delta) + Float241SlackNm));
        }

        if (raftTower && s.PrimeTowerWidthNm - wMax > 0)
        {
            feasible = true;
            plainA = Math.Max(plainA, s.PrimeTowerWidthNm - wMax);
            (long ow, long od) = OutlineExtent(s.Outline, s.PrimeTowerWidthNm, wMax, wMax, heightNm);
            plainW = Math.Max(plainW, ow);
            plainH = Math.Max(plainH, od);
        }

        if (!feasible)
        {
            issues.Add(PlanTooSmall(heightNm, s.PrimeTowerWidthNm, TowerCheckTiming.PreSlice));
            return null;
        }

        return new TowerSizeBound(new TowerSizing(plainA, plainD, heightNm, wMax), plainW, plainH);
    }
}
