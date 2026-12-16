using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

internal readonly record struct TowerSizing(long SideNm, long DepthNm, long HeightNm, long WMaxNm)
{
    public IReadOnlyList<long>? LayerDepthsNm { get; init; }

    /// <summary>带规划所用的原版塔宽 W_L（第二遍规划的宽）。</summary>
    public long PlanWidthNm { get; init; }

    /// <summary>第 <paramref name="j"/> 个塔层的内区深。</summary>
    public long LayerDepth(int j) => LayerDepthsNm is { } d ? d[j] : DepthNm;

    public TowerBlockLayout? Blocks { get; init; }

    public Tower241Plan? Plan241 { get; init; }

    public long PlanDepth(int j) => Blocks is { } b ? b.PlanDepthNm[j] : LayerDepth(j);
}

internal enum TowerCheckTiming
{
    PreSlice = 0,
    Final = 1,
}

internal readonly record struct TowerEvent(FilamentId From, FilamentId To, double WipeMm3, double UnloadMm3)
{
    public static TowerEvent Of(ToolChangeSettings s, FilamentId from, FilamentId to) => Of((s ?? throw new ArgumentNullException(nameof(s))).SizingInputs, from, to);

    public static TowerEvent Of(TowerSizingInputs s, FilamentId from, FilamentId to)
    {
        (double vw, double vu) = ToolchangePlanner.PurgeVolumes(s, from, to);
        return new TowerEvent(from, to, vw, vu);
    }
}

/// <summary>按耗材的塔线宽 w = RoundHalfUp(1.25·nozzle)、冲刷行距 s、卸料行距 p_u。</summary>
/// <remarks>卸料线宽 <see cref="Wu"/> = ρ·w（ρ = <c>ramming_line_width_ratio</c>），卸料行距 <see cref="Pu"/> = ρ·w × 行距系数，<see cref="UHalf"/> =
/// ½·Wu；行数式的流量系数 k̂ = min(1, k_j)。</remarks>
internal readonly record struct TowerWidths(long W, long S, long Pu, long Wu, long UHalf, ExactRational KFirst, ExactRational KOther)
{
    public ExactRational KHat(bool first) => first ? KFirst : KOther;
}

/// <summary>一次换刀的带规划。位置都相对带起始边 y₀（nm）：卸料第 k 行中心 = <see cref="FirstUnloadRow"/> + k·<see cref="Pu"/>，冲刷第 i 行中心 = <see
/// cref="FirstWipeRow"/> + i·<see cref="Sj"/>。</summary>
/// <see cref="FirstWipeLine"/>：经典一支的冲刷首行长 ℓ₁（nm，HalfUp；其余为 0），供卸料端对齐。
internal readonly record struct BandPlan(int Nu, int Nw, long Pu, long Sj, long UnloadDepth, long Depth, long FirstUnloadRow, long FirstWipeRow, long FirstWipeLine = 0);

internal readonly record struct TowerSizeBound(TowerSizing Size, long OutlineW, long OutlineD);

/// <summary>塔尺寸函数。P7t 的 <see cref="Compute"/> 与 P2 的 <see cref="UpperBound"/> 共用 <see cref="Band"/>，不另写一套。原版的整行规划〔Lix
/// WipeTower2.cpp〕，读码后自行实现。</summary>
internal static partial class TowerSizer
{
    internal const long HalfMmNm = 500_000;

    private static readonly ExactRational ToNm3 = ExactRational.FromInt(BigInteger.Pow(10, 18));

    /// <summary>每带行数的实现上限（超出报 E-TC-003）：10⁶ 行，带深仍在 long 内。</summary>
    private static readonly BigInteger MaxRows = 1_000_000;

    /// <summary>行距系数 p = <c>wipe_tower_extra_spacing</c> / 100；不为正时为输入错误。</summary>
    internal static ExactRational Spacing(ToolChangeSettings s) => Spacing((s ?? throw new ArgumentNullException(nameof(s))).SizingInputs);

    internal static ExactRational Spacing(TowerSizingInputs s)
    {
        ExactRational p = ExactRational.FromDouble(s.WipeTowerExtraSpacingPercent) / ExactRational.FromInt(100);
        if (!p.IsPositive)
        {
            throw new ArgumentException("wipe_tower_extra_spacing must be positive");
        }

        return p;
    }

    internal static TowerWidths WidthsOf(ToolChangeSettings s, FilamentId f, ExactRational p) => WidthsOf((s ?? throw new ArgumentNullException(nameof(s))).SizingInputs, f, p);

    internal static TowerWidths WidthsOf(TowerSizingInputs s, FilamentId f, ExactRational p)
    {
        // 塔线宽 w = RoundHalfUp(1.25 · nozzle)，冲刷行距 s = RoundHalfUp(w · p)；卸料线宽 w_u = RoundHalfUp(ρ · w)，p_u = RoundHalfUp(w_u · p)。
        // 塔宽线：w 按 H3C 规则表，卸料线宽仍按原版 w 求，且不窄于 w。
        long w = LineWidth(s.Nozzle(f), s.WideTowerLine);
        long sp = (ExactRational.FromInt(w) * p).HalfUpToInt64();
        long wu = RammingWidth(s, f);

        long pu = (ExactRational.FromInt(wu) * p).HalfUpToInt64();
        ExactRational one = ExactRational.FromInt(1);
        ExactRational kFirst = ExactRational.Min(one, ExactRational.FromDouble(s.TowerFlowFactorFirstLayer));
        ExactRational kOther = ExactRational.Min(one, ExactRational.FromDouble(s.TowerFlowFactor));
        return new TowerWidths(w, sp, pu, wu, ToolchangePlanner.HalfOf(wu), kFirst, kOther);
    }

    internal static long RammingWidth(TowerSizingInputs s, FilamentId f)
    {
        long w0 = LineWidth(s.Nozzle(f));
        long wu = (ExactRational.FromDouble(s.RammingLineWidthRatio) * ExactRational.FromInt(w0)).HalfUpToInt64();
        return s.WideTowerLine ? Math.Max(wu, LineWidth(s.Nozzle(f), wide: true)) : wu;
    }

    internal static long LineWidth(long nozzleNm) => (long)Rounding.HalfUp(5 * (Int128)nozzleNm, 4);

    /// <summary>塔线宽：<paramref name="wide"/>（试验开关）时按 Bambu H3C 规则表（喷嘴直径差 &lt; 1e-3 才命中）：0.2 → 0.4、0.4 / 0.6 / 0.8 → 0.8，表外喷嘴照 <see
    /// cref="LineWidth(long)"/>。</summary>
    internal static long LineWidth(long nozzleNm, bool wide)
    {
        if (wide)
        {
            foreach ((long d, long lw) in WideLineTable)
            {
                if (Math.Abs(nozzleNm - d) < 1_000)
                {
                    return lw;
                }
            }
        }

        return LineWidth(nozzleNm);
    }

    internal static readonly (long Nozzle, long Width)[] WideLineTable =
    [
        (200_000, 400_000), (400_000, 800_000), (600_000, 800_000), (800_000, 800_000),
    ];

    /// <summary><paramref name="filaments"/> 中各耗材的线宽表（按 <see cref="FilamentId"/> 下标）与 w_max。</summary>
    internal static (TowerWidths[] Widths, long WMax) WidthsFor(ToolChangeSettings s, IReadOnlyList<FilamentId> filaments, ExactRational p) =>
        WidthsFor((s ?? throw new ArgumentNullException(nameof(s))).SizingInputs, filaments, p);

    internal static (TowerWidths[] Widths, long WMax) WidthsFor(TowerSizingInputs s, IReadOnlyList<FilamentId> filaments, ExactRational p)
    {
        var widths = new TowerWidths[FilamentId.MaxCount];
        long wMax = s.WMaxNozzleNm > 0 ? LineWidth(s.WMaxNozzleNm, s.WideTowerLine) : 0;
        foreach (FilamentId f in filaments)
        {
            widths[f.Value] = WidthsOf(s, f, p);
            wMax = Math.Max(wMax, widths[f.Value].W);
        }

        return (widths, wMax);
    }

    // BigInteger：登记例外。
    internal static long Ceil5(BigInteger v) => checked((long)(ExactRational.CeilDiv(v, HalfMmNm) * HalfMmNm));

    /// <summary>
    /// 一次换刀的带规划。<paramref name="planWidth"/> 为原版塔宽 W（第一遍 W₀ 或定宽后的 W_L）：λ = W − w_max − 2·w_u〔Lix〕；
    /// 有卸料时 n_u = max(1, ⌈V_u ÷ (k̂·A(w_u, h)·λ)⌉)；n_w = ⌊V_w ÷ (f·k̂·A(w_to, h)·λ)⌋ + 1；d_e = n_u·p_u + n_w·s_j。λ ≤ 0 或截面不为正时 null（E-TC-003）。
    /// 体积取配置 binary64 的精确值 × 10^18 nm³，BigInteger 精确运算（登记例外）。
    /// <paramref name="exact"/>（<c>u1tco_purge_exact</c>）：冲刷不与卸料末行共行时 n_w 改为擦够即止所需的行数（<see cref="ExactWipeRows"/>）。
    /// </summary>
    internal static BandPlan? Band(TowerEvent e, long planWidth, long h, bool first, TowerWidths[] widths, long wMax, ExactRational fx, bool classic = false, bool exact = false)
    {
        TowerWidths wf = widths[e.From.Value];
        TowerWidths wt = widths[e.To.Value];
        long lambda = checked(planWidth - wMax - (2 * wf.Wu));
        ExactRational k = wt.KHat(first);
        ExactRational aw = CrossSection(wt.W, h) * k;
        if (lambda <= 0 || !aw.IsPositive || !fx.IsPositive)
        {
            return null;
        }

        var lam = ExactRational.FromInt(lambda);
        long nu = 0;
        ExactRational firstWipeVolume = ExactRational.FromInt(0);
        long firstWipeLine = 0;
        if (e.UnloadMm3 > 0)
        {
            ExactRational au = CrossSection(wf.Wu, h) * k;
            if (!au.IsPositive)
            {
                return null;
            }

            ExactRational qu = ExactRational.FromDouble(e.UnloadMm3) * ToNm3 / (au * lam);
            BigInteger nuBig = ExactRational.CeilDiv(qu.Numerator, qu.Denominator);
            if (nuBig > MaxRows)
            {
                return null;
            }

            nu = Math.Max(1, (long)nuBig);
            if (classic)
            {
                // 经典一支〔Lix〕：冲刷首行续写在卸料末行的剩余部分，长 ℓ₁ = λ·(1 − frac(L_u ÷ λ))，这段的体积从冲刷量中扣去（原版 length_to_volume 按 f·w_to 线宽，不含流量系数）。
                // 我方冲刷按 k̂ 出料，扣减同乘 k̂，带深与写出长度同口径；k̂ = 1 时与原版相同。
                ExactRational frac = qu - ExactRational.FromInt(ExactRational.FloorDiv(qu.Numerator, qu.Denominator));
                ExactRational l1 = lam * (ExactRational.FromInt(1) - frac);
                firstWipeLine = l1.HalfUpToInt64();
                ExactRational wfx = ExactRational.FromInt(wt.W) * fx;
                ExactRational hh = ExactRational.FromInt(h);
                firstWipeVolume = l1 * hh * (wfx - (ExactRational.FromDouble(ExtrusionMath.Gamma) * hh)) * k;
            }
        }

        ExactRational vw = (ExactRational.FromDouble(e.WipeMm3) * ToNm3) - firstWipeVolume;
        ExactRational qw = vw.IsPositive ? vw / (fx * aw * lam) : ExactRational.FromInt(0);
        BigInteger nwBig = ExactRational.FloorDiv(qw.Numerator, qw.Denominator) + 1;
        if (nwBig > MaxRows)
        {
            return null;   // 行数超出实现范围：E-TC-003
        }

        long nw = (long)nwBig;

        long sBase = first ? wt.W : wt.S;
        long sj = fx == ExactRational.FromInt(1) ? sBase : (ExactRational.FromInt(sBase) * fx).CeilingToInt64();
        if (exact && !(classic && e.UnloadMm3 > 0))
        {
            // 擦够即止〔Core u1tco_exact_wipe_depth〕：原版只在 first_wipe_line = 0（无卸料或开墙缺口）时按实际写出的行规划，经典一支照旧。
            ExactRational need = ExactRational.FromDouble(e.WipeMm3) * ToNm3 / (fx * aw);
            if (ExactWipeRows(need, planWidth - wMax, wMax, wt.W, sj) is not long rows)
            {
                return null;
            }

            nw = rows;
        }
        long du = checked(nu * wf.Pu);
        long depth = checked(du + (nw * sj));
        long firstWipe = du + sj - ToolchangePlanner.HalfOf(wMax + wt.W);
        return new BandPlan(checked((int)nu), checked((int)nw), wf.Pu, sj, du, depth, ToolchangePlanner.HalfOf(wf.Pu), firstWipe, firstWipeLine);
    }

    /// <summary>
    /// 擦够即止的冲刷行数〔Core u1tco_exact_wipe_depth〕：按写出时的行形累计长度（第 0 行从 x_l + w_max 写到 x_r，其后第 i 行长 a − (i mod 4 &lt; 2 ? 1 : 2)·1.5w，行间连接段也计入），
    /// 累计达到 <paramref name="needNm"/> 的那一行为末行，末行可只写一部分。a 为内区宽 W − w_max。超出实现上限时 null（E-TC-003）。
    /// 原版按 float 累计、留 1e-3 mm 余量；本库按 nm 累计、不留余量（只会多 1 行，写出处到量即停）。
    /// </summary>
    internal static long? ExactWipeRows(ExactRational needNm, long a, long wMax, long w, long sj)
    {
        long step = (long)Rounding.HalfUp(checked(3 * w), 2);
        double need = (double)needNm.Numerator / (double)needNm.Denominator;
        double turn = Math.Sqrt(((double)step * step) + ((double)sj * sj));
        double done = 0;
        for (long rows = 1; rows <= MaxRows; rows++)
        {
            long i = rows - 1;
            done += Math.Max(0, i == 0 ? a - wMax : a - (i % 4 < 2 ? step : 2 * step));
            if (done >= need)
            {
                return rows;
            }

            done += i % 4 < 2 ? turn : sj;
        }

        return null;
    }

    private static long[]? LayerDepths(
        IReadOnlyList<long> thicknessNm, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, long planWidth, TowerWidths[] widths, long wMax, ExactRational fx, bool classic, bool exact)
    {
        var p = new long[eventsByLayer.Count];
        for (int j = 0; j < p.Length; j++)
        {
            long sum = 0;
            foreach (TowerEvent e in eventsByLayer[j])
            {
                if (Band(e, planWidth, thicknessNm[j], j == 0, widths, wMax, fx, classic, exact) is not BandPlan b)
                {
                    return null;
                }

                sum = checked(sum + b.Depth);
            }

            p[j] = sum;
        }

        return p;
    }

    /// <summary>定宽〔Lix <c>align_ceil</c>〕：不小于 √(M₁·W₀) 的最小的 w_max 整数倍，按 (k·w_max)² ≥ M₁·W₀ 精确取。</summary>
    internal static long? AlignWidth(long m1, long w0, long wMax)
    {
        BigInteger prod = (BigInteger)m1 * w0;
        if (prod >= (BigInteger)IntegerSqrt.InputLimit)
        {
            return null;   // 超出范围：调用方报 E-TC-003
        }

        ulong r = IntegerSqrt.FloorSqrt((UInt128)prod);
        if ((BigInteger)r * r < prod)
        {
            r++;
        }

        return checked((long)(ExactRational.CeilDiv(r, wMax) * wMax));
    }

    /// <summary>终值尺寸：第一遍 → 肋形墙定宽 → 第二遍 → 塔深与逐层后缀最大。<paramref name="thicknessNm"/>[j] 与 <paramref name="eventsByLayer"/>[j] 为塔层 0 …
    /// L₀；失败时记 E-TC-003 并返回 null。</summary>
    internal static TowerSizing? Compute(
        TowerSizingInputs s, IReadOnlyList<long> thicknessNm, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, long heightNm,
        TowerWidths[] widths, long wMax, List<TcIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Generator == TowerGenerator.Official241)
        {
            return Compute241(s, thicknessNm, eventsByLayer, heightNm, widths, wMax, issues);
        }

        ExactRational fx = ExactRational.FromDouble(s.ExtraFlow);
        long w0 = s.PrimeTowerWidthNm;
        if (TowerCategoryBlocks.Active(s, eventsByLayer))
        {
            return ComputeBlocks(s, thicknessNm, eventsByLayer, heightNm, widths, wMax, fx, issues);
        }

        long[]? p = LayerDepths(thicknessNm, eventsByLayer, w0, widths, wMax, fx, s.ClassicBands, s.PurgeExact);
        if (p is null)
        {
            issues.Add(PlanTooSmall(heightNm, w0, TowerCheckTiming.Final));
            return null;
        }

        long wl = w0;
        long m1 = Max(p);
        if (s.Outline.WallType == TowerWallType.Rib && m1 > 0)
        {
            if (AlignWidth(m1, w0, wMax) is not long aligned)
            {
                issues.Add(PlanTooSmall(heightNm, w0, TowerCheckTiming.Final));
                return null;
            }

            wl = aligned;
            p = LayerDepths(thicknessNm, eventsByLayer, wl, widths, wMax, fx, s.ClassicBands, s.PurgeExact);
            if (p is null)
            {
                issues.Add(PlanTooSmall(heightNm, wl, TowerCheckTiming.Final));
                return null;
            }
        }

        long a = wl - wMax;
        if (a <= 0)
        {
            issues.Add(PlanTooSmall(heightNm, wl, TowerCheckTiming.Final));
            return null;
        }

        // 塔深：D = max P_j；D_j = 自塔顶向下的后缀最大（照 Lix；"差不足 2w 取上层"在后缀最大之下恒成立）。
        var depths = new long[p.Length];
        long run = 0;
        for (int j = p.Length - 1; j >= 0; j--)
        {
            run = Math.Max(run, p[j]);
            depths[j] = run;
        }

        long depth = depths.Length > 0 ? depths[0] : 0;
        return new TowerSizing(a, depth, heightNm, wMax) { LayerDepthsNm = depths, PlanWidthNm = wl };
    }

    /// <summary>分块模式的终值尺寸：按 W₀ 分块；肋形墙按 M₁ = Σ 块深 + w_max 定宽〔2.4.1 plan_tower_new〕后按 W_L 重分块；内区深 D = Σ 块深，各层墙框都取 D（不收窄、不居中，照 2.4.1）。</summary>
    private static TowerSizing? ComputeBlocks(
        TowerSizingInputs s, IReadOnlyList<long> thicknessNm, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, long heightNm,
        TowerWidths[] widths, long wMax, ExactRational fx, List<TcIssue> issues)
    {
        long w0 = s.PrimeTowerWidthNm;
        TowerBlockLayout? layout = TowerCategoryBlocks.Plan(s, thicknessNm, eventsByLayer, w0, widths, wMax, fx);
        if (layout is null)
        {
            issues.Add(PlanTooSmall(heightNm, w0, TowerCheckTiming.Final));
            return null;
        }

        long wl = w0;
        if (s.Outline.WallType == TowerWallType.Rib)
        {
            if (AlignWidth(checked(layout.TotalDepthNm + wMax), w0, wMax) is not long aligned)
            {
                issues.Add(PlanTooSmall(heightNm, w0, TowerCheckTiming.Final));
                return null;
            }

            wl = aligned;
            layout = TowerCategoryBlocks.Plan(s, thicknessNm, eventsByLayer, wl, widths, wMax, fx);
            if (layout is null)
            {
                issues.Add(PlanTooSmall(heightNm, wl, TowerCheckTiming.Final));
                return null;
            }
        }

        long a = wl - wMax;
        if (a <= 0)
        {
            issues.Add(PlanTooSmall(heightNm, wl, TowerCheckTiming.Final));
            return null;
        }

        long depth = layout.TotalDepthNm;
        var depths = new long[eventsByLayer.Count];
        Array.Fill(depths, depth);
        return new TowerSizing(a, depth, heightNm, wMax) { LayerDepthsNm = depths, PlanWidthNm = wl, Blocks = layout };
    }

    private static long Max(long[] v)
    {
        long m = 0;
        foreach (long x in v)
        {
            m = Math.Max(m, x);
        }

        return m;
    }

    /// <summary>P2 上界：对任何与 U 相容的事件表（每层 ≤ |U| − 1 个事件），P7t 终值的尺寸与首层外形都在返回值之内。失败时记 E-TC-003 并返回 null；不发 W-TC-003（只在 P7t 发）。</summary>
    internal static TowerSizeBound? UpperBound(
        IReadOnlyList<FilamentId> used, long firstLayerNm, long layerNm, int layerCount, long heightNm, ToolChangeSettings s, List<TcIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(s);
        return UpperBound(used, firstLayerNm, layerNm, layerCount, heightNm, s.SizingInputs, issues, s.RaftForcesTower);
    }

    internal static TowerSizeBound? UpperBound(
        IReadOnlyList<FilamentId> used, long firstLayerNm, long layerNm, int layerCount, long heightNm, TowerSizingInputs s, List<TcIssue> issues, bool raftTower = false)
    {
        ArgumentNullException.ThrowIfNull(used);
        ArgumentNullException.ThrowIfNull(s);
        if (used.Count < 2 || layerCount < 1 || firstLayerNm <= 0 || (layerCount > 1 && layerNm <= 0))
        {
            throw new ArgumentException("upper bound needs at least two filaments and positive layer thicknesses");
        }

        if (s.Generator == TowerGenerator.Official241)
        {
            return UpperBound241(used, firstLayerNm, layerNm, layerCount, heightNm, s, issues, raftTower);
        }

        ExactRational p = Spacing(s);
        ExactRational fx = ExactRational.FromDouble(s.ExtraFlow);
        (TowerWidths[] widths, long wMax) = WidthsFor(s, used, p);
        // 每层事件数上限：|U| − 1；有自定组或循环顺序时（某层可不以上一层末位开头）放宽为 |U|。
        int n = used.Count - (s.ToolOrder.MayExceedMinimalChanges ? 0 : 1);
        long w0 = s.PrimeTowerWidthNm;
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

        var kinds = new List<(long H, bool First)> { (firstLayerNm, true) };
        if (layerCount > 1)
        {
            kinds.Add((layerNm, false));
        }

        // d_e(W₀) 按 (类, 对) 求，及每类的最小、最大值。
        var d0 = new long[kinds.Count, pairs.Count];
        var dMin0 = new long[kinds.Count];
        var dMax0 = new long[kinds.Count];
        for (int c = 0; c < kinds.Count; c++)
        {
            dMin0[c] = long.MaxValue;
            for (int q = 0; q < pairs.Count; q++)
            {
                if (Band(pairs[q], w0, kinds[c].H, kinds[c].First, widths, wMax, fx, s.ClassicBands, s.PurgeExact) is not BandPlan b)
                {
                    issues.Add(PlanTooSmall(heightNm, w0, TowerCheckTiming.PreSlice));
                    return null;
                }

                d0[c, q] = b.Depth;
                dMin0[c] = Math.Min(dMin0[c], b.Depth);
                dMax0[c] = Math.Max(dMax0[c], b.Depth);
            }
        }

        long dMinAll = long.MaxValue, dMaxAll = 0;
        for (int c = 0; c < kinds.Count; c++)
        {
            dMinAll = Math.Min(dMinAll, dMin0[c]);
            dMaxAll = Math.Max(dMaxAll, dMax0[c]);
        }

        long? lo = rib ? AlignWidth(dMinAll, w0, wMax) : w0;
        long? up = rib ? AlignWidth(checked(n * dMaxAll), w0, wMax) : w0;
        if (lo is not long wLo || up is not long wUp)
        {
            issues.Add(PlanTooSmall(heightNm, w0, TowerCheckTiming.PreSlice));
            return null;
        }

        List<int>? blockCats = BlockCategories(used, s);
        if (blockCats is not null && rib)
        {
            if (BlockDepthBound(pairs, used, s, blockCats, kinds, w0, widths, wMax, fx, n) is not long b0
                || AlignWidth(checked(b0 + wMax), w0, wMax) is not long wUpB)
            {
                issues.Add(PlanTooSmall(heightNm, w0, TowerCheckTiming.PreSlice));
                return null;
            }

            wUp = Math.Max(wUp, wUpB);
        }
        long plainA = 0, plainD = 0, plainW = 0, plainH = 0;
        // 候选宽 W_c 下不可规划的有序对（λ ≤ 0 或行数越界）不会出现在成功的 P7t 塔里（出现即 E-TC-003、不出塔），跳过；
        // 某候选全部有序对都不可规划时跳过该候选；全部候选都不可规划才在 P2 报 E-TC-003。
        bool any = false;
        for (long wc = wLo; wc <= wUp; wc += wMax)
        {
            long a = wc - wMax;
            if (a <= 0)
            {
                continue;
            }

            bool feasible = false;
            long dc = 0, dcLo = long.MaxValue;
            ExactRational rhoMin = ExactRational.FromInt(long.MaxValue);
            for (int c = 0; c < kinds.Count; c++)
            {
                long dMaxC = 0;
                ExactRational rho = ExactRational.FromInt(0);
                for (int q = 0; q < pairs.Count; q++)
                {
                    if (Band(pairs[q], wc, kinds[c].H, kinds[c].First, widths, wMax, fx, s.ClassicBands, s.PurgeExact) is not BandPlan b)
                    {
                        continue;
                    }

                    feasible = true;
                    dMaxC = Math.Max(dMaxC, b.Depth);
                    dcLo = Math.Min(dcLo, b.Depth);
                    rho = ExactRational.Max(rho, new ExactRational(b.Depth, d0[c, q]));
                    rhoMin = ExactRational.Min(rhoMin, new ExactRational(b.Depth, d0[c, q]));
                }

                long dk;
                if (rib)
                {
                    // 候选 W_c 成立 ⇒ M₁·W₀ ≤ W_c² ⇒ 每层 P_j(W₀) ≤ m = W_c² ÷ W₀：至多 k 次换刀，且 P_j(W_c) ≤ ϱ·m。
                    var m = new ExactRational((BigInteger)wc * wc, w0);
                    long k = Math.Min(n, (long)ExactRational.FloorDiv((BigInteger)wc * wc, (BigInteger)w0 * dMin0[c]));
                    dk = k <= 0 ? 0 : Math.Min(checked(k * dMaxC), (rho * m).CeilingToInt64());
                }
                else
                {
                    dk = checked(n * dMaxC);
                }

                dc = Math.Max(dc, dk);
            }

            if (blockCats is not null && BlockDepthBound(pairs, used, s, blockCats, kinds, wc, widths, wMax, fx, n) is long dcB)
            {
                feasible = true;
                dc = Math.Max(dc, dcB);
            }

            if (!feasible)
            {
                continue;
            }

            any = true;

            // 首层塔深 D 的下界：W_L = W_c 还意味着 M₁·W₀ > (W_c − w_max)²，某层 P_j(W₀) > (W_c − w_max)² ÷ W₀，于是 D ≥ ϱ_min·(W_c − w_max)² ÷
            // W₀（收紧外形包络中 W_o ÷ d 一项）。矩形墙只有一个候选，取单带下界。
            long dOutlineLo = dcLo;
            if (rib && blockCats is null)
            {
                long lo2 = (rhoMin * new ExactRational((BigInteger)(wc - wMax) * (wc - wMax), w0)).FloorToInt64();
                dOutlineLo = Math.Min(dc, Math.Max(dcLo, lo2));
            }

            plainA = Math.Max(plainA, a);
            plainD = Math.Max(plainD, dc);
            (long ow, long od) = OutlineExtent(s.Outline, a + wMax, dOutlineLo + wMax, dc + wMax, heightNm);
            plainW = Math.Max(plainW, ow);
            plainH = Math.Max(plainH, od);
        }

        if (raftTower && w0 - wMax > 0)
        {
            // 筏强制的塔〔Lix ToolOrdering.cpp〕：没有换刀时 P7t 不做肋形定宽，W_L = W₀、塔深 0，外形按 R 宽 W₀、深 w_max 求。这是原版会出的塔，收入上界。
            any = true;
            plainA = Math.Max(plainA, w0 - wMax);
            (long ow, long od) = OutlineExtent(s.Outline, w0, wMax, wMax, heightNm);
            plainW = Math.Max(plainW, ow);
            plainH = Math.Max(plainH, od);
        }

        if (!any)
        {
            issues.Add(PlanTooSmall(heightNm, wUp, TowerCheckTiming.PreSlice));
            return null;
        }

        return new TowerSizeBound(new TowerSizing(plainA, plainD, heightNm, wMax), plainW, plainH);
    }

    /// <summary>已用耗材的类别（按首次出现）；少于 2 个时 null（不分块，上界与改前相同）。</summary>
    private static List<int>? BlockCategories(IReadOnlyList<FilamentId> used, TowerSizingInputs s)
    {
        if (s.Categories is null)
        {
            return null;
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

        return cats.Count >= 2 ? cats : null;
    }

    /// <summary>分块塔深 Σ_k d_k 在候选宽 <paramref name="wc"/> 下的上界：每层每类用量 ≤ B_k（至多 <paramref name="n"/> 次换刀、每次落在一块的段深 ≤ d_u +
    /// d_w；没有自定顺序时每耗材至多一次换入、一次换出）。不可规划的有序对跳过；全部不可规划时 null。</summary>
    private static long? BlockDepthBound(
        List<TowerEvent> pairs, IReadOnlyList<FilamentId> used, TowerSizingInputs s, List<int> cats, List<(long H, bool First)> kinds,
        long wc, TowerWidths[] widths, long wMax, ExactRational fx, int n)
    {
        var best = new long[cats.Count];
        bool any = false;
        foreach ((long h, bool first) in kinds)
        {
            long full = 0;
            var maxIn = new long[FilamentId.MaxCount];
            var maxOut = new long[FilamentId.MaxCount];
            foreach (TowerEvent e in pairs)
            {
                if (TowerCategoryBlocks.Parts(e, wc, h, first, widths, wMax, fx, s.PurgeExact) is not var (du, dw, _))
                {
                    continue;
                }

                any = true;
                full = Math.Max(full, checked(du + dw));
                maxIn[e.To.Value] = Math.Max(maxIn[e.To.Value], dw);
                maxOut[e.From.Value] = Math.Max(maxOut[e.From.Value], du);
            }

            long cap = checked(n * full);
            for (int k = 0; k < cats.Count; k++)
            {
                long b = cap;
                if (!s.ToolOrder.MayExceedMinimalChanges)
                {
                    long sum = 0;
                    foreach (FilamentId f in used)
                    {
                        if (s.CategoryOf(f) == cats[k])
                        {
                            sum = checked(sum + maxIn[f.Value] + maxOut[f.Value]);
                        }
                    }

                    b = Math.Min(b, sum);
                }

                best[k] = Math.Max(best[k], b);
            }
        }

        if (!any)
        {
            return null;
        }

        long total = 0;
        foreach (long b in best)
        {
            total = checked(total + b);
        }

        return total;
    }

    /// <summary>首层外形包围盒宽、深的上界：R 宽 <paramref name="wO"/>、深在 [<paramref name="dLoO"/>, <paramref name="dHiO"/>]。肋端超出 R 角点的投影按稳定性延长 ē 与肋宽
    /// r̄ 逐向估界（稳定性延长不看触发条件；肋长为负时不为负）；圆角打开时再减去肋端圆角的收缩量；矩形墙投影为 0。</summary>
    internal static (long W, long D) OutlineExtent(TowerOutlineSettings o, long wO, long dLoO, long dHiO, long heightNm)
    {
        if (o.WallType != TowerWallType.Rib)
        {
            return (wO, dHiO);
        }

        double w = wO, lo = dLoO, hi = dHiO;
        double dLo = Math.Sqrt((w * w) + (lo * lo)), dHi = Math.Sqrt((w * w) + (hi * hi));
        double ls = Math.Sqrt(2.0) * TowerOutline.MinDepthMm(heightNm / 1e6) * 1e6;
        // 与 TowerOutline.RibExtensionBase 同构〔Lix WipeTower2.cpp：L = max(diag, max(diag, ls) + extra)〕：extra ≥ 0 时等于原式 extra/2 + max(0, ls − d)/2；
        // extra < 0 时外伸量不为负，上界不低估。
        double e = (Math.Max(dLo, Math.Max(dLo, ls) + o.ExtraRibLengthNm) - dLo) / 2.0;
        double rw = Math.Min(o.RibWidthNm, Math.Min(w / 2.0, hi / 2.0));
        double x = (e * w / dLo) + (rw / 2.0 * hi / dHi);
        double y = (e * hi / dHi) + (rw / 2.0 * w / dLo);
        if (o.Fillet)
        {
            // 圆角：肋端两个 90° 角的邻边为端边（长 r_w）与侧边（长 ≥ e），圆角半径 ρ = t = min(2 mm, min(r_w, e) ÷ 2.1)；
            // 圆角使该角在单位方向 v 上的支撑值减少 ρ·(|v·a| + |v·b| − 1)，X、Y 两向都是 ρ·(W/d + D/d − 1)。外伸量对 e、r_w 单调递增
            // （导数 ≥ W/d − 0.41/2.1 > 0），所以在 ē、r̄ 处取值仍是上界；系数取 D 区间两端的较小者（(W + D)/d 在端点取最小）。
            double rho = Math.Min(2_000_000.0, Math.Min(rw, e) / 2.1);
            double k = Math.Min((w + lo) / dLo, (w + hi) / dHi) - 1.0;
            if (k > 0)
            {
                x -= rho * k;
                y -= rho * k;
            }
        }

        // +4 nm：外形顶点逐个 HalfUp 与 binary64 的余量。
        return (checked(wO + (long)Math.Ceiling(2 * x) + 4), checked(dHiO + (long)Math.Ceiling(2 * y) + 4));
    }

    private static TcIssue PlanTooSmall(long height, long w, TowerCheckTiming timing) =>
        new(TcCodes.ETc003, TcIssueLevel.Error,
            Messages.MessageTable.Text(
                timing == TowerCheckTiming.PreSlice ? "E-TC-003.estimate" : "E-TC-003.final",
                ("width_nm", FormattableString.Invariant($"{w}")),
                ("height_nm", FormattableString.Invariant($"{height}"))),
            RuleOrder: TcCodes.RuleOrderETc003);

    /// <summary>A(w, h) = w·h′ − γ·h′²（nm²，精确；h′ = min(w, h)，与 <see cref="ExtrusionMath.CrossSectionMm2"/> 同一分支）。</summary>
    internal static ExactRational CrossSection(long w, long h)
    {
        long hh = Math.Min(w, h);
        return ExactRational.FromInt((BigInteger)w * hh)
            - (ExactRational.FromDouble(ExtrusionMath.Gamma) * ExactRational.FromInt((BigInteger)hh * hh));
    }
}

internal sealed record TowerPlacement(RectNm Inner, RectNm R, Point2 Delta, Point2[] FirstOutline)
{
    public (RectNm Inner, RectNm R) Layer(long layerDepthNm)
    {
        long shift = ToolchangePlanner.HalfOf(Inner.Depth - layerDepthNm);
        if (shift < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(layerDepthNm), "layer depth exceeds the tower depth");
        }

        var inner = new RectNm(Inner.MinX, Inner.MinY + shift, Inner.MaxX, Inner.MinY + shift + layerDepthNm);
        long wallOff = Inner.MinX - R.MinX;
        return (inner, inner.Expand(wallOff));
    }
}

internal static class TowerFootprint
{
    internal static long WallOffset(long wMax) => ToolchangePlanner.HalfOf(wMax);

    /// <summary>塔的放置：首层外形（含肋与圆角）包围盒的最小点 = ToInternal(wipe_tower_x, y)；塔主体矩形 R 相对这一点缩进 δ；内区 = R 内缩 ½·w_max。<paramref name="heightNm"/>
    /// 为塔高 H（肋长依赖它）。</summary>
    internal static TowerPlacement Place(TowerSizing t, ToolChangeSettings s, TaskTranslation tr, long heightNm, long firstLayerTopNm)
    {
        Point2 originBed = new(MmToNm(s.TowerXMm), MmToNm(s.TowerYMm));
        Point2 o = tr.ToInternal(originBed);
        long wallOff = WallOffset(t.WMaxNm);
        long wO = t.SideNm + (2 * wallOff), dO = t.DepthNm + (2 * wallOff);
        Point2[] local = TowerOutline.Build(wO, dO, s.Outline, heightNm, firstLayerTopNm);
        // 锥形墙：塔位对齐 R 的左下角，锥向塔位外展开〔Lix WipeTower2.cpp：只有肋墙按外形包围盒平移 m_rib_offset〕。
        RectNm lb = s.Outline.WallType == TowerWallType.Cone ? new RectNm(0, 0, wO, dO) : TowerOutline.Bounds(local);
        var rMin = new Point2(o.X - lb.MinX, o.Y - lb.MinY);
        var r = new RectNm(rMin.X, rMin.Y, rMin.X + wO, rMin.Y + dO);
        Point2[] first = new Point2[local.Length];
        for (int i = 0; i < local.Length; i++)
        {
            first[i] = new Point2(local[i].X + rMin.X, local[i].Y + rMin.Y);
        }

        return new TowerPlacement(r.Expand(-wallOff), r, new Point2(-lb.MinX, -lb.MinY), first);
    }

    /// <summary>内区与墙中心线矩形 R（见 <see cref="Place"/>）。</summary>
    internal static (RectNm Inner, RectNm Outer) Rects(TowerSizing t, ToolChangeSettings s, TaskTranslation tr, long heightNm, long firstLayerTopNm)
    {
        TowerPlacement pl = Place(t, s, tr, heightNm, firstLayerTopNm);
        return (pl.Inner, pl.R);
    }

    /// <summary>挤出外缘 ∪ 首层 brim 外缘的包围盒（E-TC-001/002/003、W-TC-004 共用）。挤出外缘 = 首层外形外扩 w_max/2；brim 外缘外扩 <paramref
    /// name="brimExtentNm"/>；外扩用圆角，包围盒恰为外形包围盒外扩同量。</summary>
    internal static RectNm Edge(TowerSizing t, long heightNm, long firstLayerTopNm, long brimExtentNm, ToolChangeSettings s, TaskTranslation tr) =>
        Rotation(s, tr).Bounds(EdgeOfOutline(TowerOutline.Bounds(Place(t, s, tr, heightNm, firstLayerTopNm).FirstOutline), t.WMaxNm, brimExtentNm));

    internal static TowerRotation Rotation(ToolChangeSettings s, TaskTranslation tr) =>
        new(tr.ToInternal(new Point2(MmToNm(s.TowerXMm), MmToNm(s.TowerYMm))), s.TowerRotationDeg);

    /// <summary>同上，读塔尺寸入参。</summary>
    internal static TowerRotation Rotation(TowerSizingInputs s, TaskTranslation tr) =>
        new(tr.ToInternal(new Point2(MmToNm(s.TowerXMm), MmToNm(s.TowerYMm))), s.TowerRotationDeg);

    /// <summary>P2 的外缘上界：首层外形包围盒最小点 = (wipe_tower_x, y)，宽深取 <see cref="TowerSizer.UpperBound"/> 的外形包络，再外扩挤出外缘与 brim 上界。<paramref
    /// name="coneNm"/> 为锥形墙稳定锥底半径的上界（只有路径冲突预检传入）。</summary>
    internal static RectNm EdgeUpperBound(TowerSizeBound ub, long brimExtentNm, TowerSizingInputs s, TaskTranslation tr, long coneNm = 0)
    {
        ArgumentNullException.ThrowIfNull(s);
        Point2 o = tr.ToInternal(new Point2(MmToNm(s.TowerXMm), MmToNm(s.TowerYMm)));
        var outline = new RectNm(o.X, o.Y, o.X + ub.OutlineW, o.Y + ub.OutlineD);
        if (s.Outline.WallType == TowerWallType.Cone)
        {
            // 锥形墙：锥绕 R 中心，Y 向半径 ≤ r(z₁) &lt; R = tan(α/2)·H，X 向再除以压缩比（≥ 1），所以 R 外扩 ⌈R⌉ + 4 nm 盖住首层外形。
            coneNm = Math.Max(coneNm, ConeRadiusBoundNm(s.Outline.ConeAngleDeg, ub.Size.HeightNm));
        }

        return Rotation(s, tr).Bounds(EdgeOfOutline(coneNm > 0 ? outline.Expand(coneNm) : outline, ub.Size.WMaxNm, brimExtentNm));
    }

    /// <summary>锥底半径上界 ⌈tan(α/2)·H⌉ + 4 nm（顶点取整与 binary64 余量）；锥角 ≤ 0 时 0。</summary>
    internal static long ConeRadiusBoundNm(double angleDeg, long heightNm) =>
        angleDeg > 0 && heightNm > 0 ? checked((long)Math.Ceiling(TowerOutline.ConeBase(1, heightNm, 1, angleDeg).RadiusNm) + 4) : 0;

    /// <summary>同上，读 <see cref="ToolChangeSettings"/>。</summary>
    internal static RectNm EdgeUpperBound(TowerSizeBound ub, long brimExtentNm, ToolChangeSettings s, TaskTranslation tr) =>
        EdgeUpperBound(ub, brimExtentNm, (s ?? throw new ArgumentNullException(nameof(s))).SizingInputs, tr);

    internal static RectNm RectEdgeUpperBound(TowerSizing ub, long brimExtentNm, ToolChangeSettings s, TaskTranslation tr)
    {
        Point2 o = tr.ToInternal(new Point2(MmToNm(s.TowerXMm), MmToNm(s.TowerYMm)));
        long wallOff = WallOffset(ub.WMaxNm);
        var bounds = new RectNm(o.X, o.Y, o.X + ub.SideNm + (2 * wallOff), o.Y + ub.DepthNm + (2 * wallOff));
        return Rotation(s, tr).Bounds(EdgeOfOutline(bounds, ub.WMaxNm, brimExtentNm)); // MC-4 安全前提 1
    }

    internal static RectNm EdgeOfOutline(RectNm outlineBounds, long wMax, long brimExtentNm) =>
        outlineBounds.Expand(Math.Max((wMax + 1) / 2, brimExtentNm));

    internal static RectNm EdgeOf(RectNm outer, long wMax, long brimExtentNm) =>
        outer.Expand(Math.Max((wMax + 1) / 2, brimExtentNm));

    /// <summary>自动塔 brim 宽度的上界 8 mm〔Lix WipeTower.cpp <c>get_auto_brim_by_height</c>：H ≥ 100 mm 时取 8〕。</summary>
    internal const long AutoBrimMaxNm = 8_000_000;

    /// <summary>塔 brim 宽度 b（nm）：自动时按塔高 H 求，H &lt; 100 mm 取 8·H/100、否则 8 mm，照原版 float 运算；否则为配置值。</summary>
    internal static long BrimWidthNm(ToolChangeSettings s, long towerHeightNm) =>
        (s ?? throw new ArgumentNullException(nameof(s))).PrimeTowerBrimAuto ? MmToNm(TowerEstimate.AutoBrimByHeight((float)(towerHeightNm / 1e6))) : s.PrimeTowerBrimWidthNm;

    internal static long BrimPitch(long w, long h) =>
        (ExactRational.FromInt(w) - (ExactRational.FromDouble(ExtrusionMath.Gamma) * ExactRational.FromInt(h))).HalfUpToInt64();

    internal static int BrimLoops(long brimWidthNm, long pitchNm) =>
        brimWidthNm <= 0 || pitchNm <= 0 ? 0 : checked((int)(((2 * brimWidthNm) + pitchNm) / (2 * pitchNm)));

    /// <summary>brim 外缘到外形的距离：n·p + ½w（n = 0 时为 0）。</summary>
    internal static long BrimExtent(int loops, long pitchNm, long lineWidthNm) =>
        loops > 0 ? (loops * pitchNm) + ToolchangePlanner.HalfOf(lineWidthNm) : 0;

    internal static long BrimExtentUpperBound(ToolChangeSettings s, long wMax, long firstLayerNm) =>
        BrimExtentUpperBound((s ?? throw new ArgumentNullException(nameof(s))).SizingInputs, wMax, firstLayerNm);

    /// <summary>P2 的 brim 外扩量上界：首层 brim 由收尾头打，对 U 中每个耗材的塔线宽求实际圈数与外扩量 n_1·p + ½w，取最大。</summary>
    internal static long BrimExtentUpperBound(TowerSizingInputs s, IReadOnlyList<FilamentId> used, long firstLayerNm)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(used);
        long best = 0;
        foreach (FilamentId f in used)
        {
            long w = TowerSizer.LineWidth(s.Nozzle(f), s.WideTowerLine);
            long pitch = BrimPitch(w, firstLayerNm);
            int loops = BrimLoops(s.PrimeTowerBrimWidthNm, pitch);
            best = Math.Max(best, BrimExtent(loops, pitch, w) + MiterAllowance(loops * pitch, loops, SharpRibEnds(s)));
        }

        return best;
    }

    /// <summary>
    /// brim 圈按 Miter 逐圈外扩（照原版）时，包围盒比圆角外扩同量多出的上界：凸顶点要么在圆角圆弧上，要么转角 ≤ 30°，每圈外凸至多 0.036·p，另加每圈 1 nm 的取整余量。
    /// <para><paramref name="sharpRibEnds"/>（肋形墙且 <c>wipe_tower_fillet_wall</c> = 0）：肋端是斜放矩形的 90° 凸角，Miter 每圈把角点沿角平分线推出 √2·p，系数取 415‰
    /// （4 色样例关倒圆时实际外缘超出旧上界 1.5–1.85 mm，P7t 断言报内部错误）。</para>
    /// </summary>
    internal static long MiterAllowance(long ringsExtentNm, int loops, bool sharpRibEnds = false) =>
        ringsExtentNm > 0 ? checked(((ringsExtentNm * (sharpRibEnds ? 415 : 36)) + 999) / 1000 + loops) : 0;

    /// <summary>塔外形有未倒圆的肋端 90° 凸角：肋形墙且不倒圆（<see cref="MiterAllowance"/>）。</summary>
    internal static bool SharpRibEnds(TowerSizingInputs s) =>
        (s ?? throw new ArgumentNullException(nameof(s))).Outline.WallType == TowerWallType.Rib && !s.Outline.Fillet;

    internal static long BrimExtentUpperBound(TowerSizingInputs s, long wMax, long firstLayerNm)
    {
        if (s.PrimeTowerBrimWidthNm <= 0)
        {
            return 0;
        }

        long p = BrimPitch(wMax, firstLayerNm);
        long rings = s.PrimeTowerBrimWidthNm + ToolchangePlanner.HalfOf(p);   // ≥ n_1·p
        return rings + ToolchangePlanner.HalfOf(wMax) + MiterAllowance(rings, p > 0 ? checked((int)(rings / p) + 1) : 0, SharpRibEnds(s));
    }

    private static long MmToNm(double mm)
    {
        ConversionResult r = LengthConversion.FromMm(mm);
        return r.IsOk ? r.Value : throw new ArgumentOutOfRangeException(nameof(mm), "tower position out of range");
    }

    /// <summary>塔位床坐标（mm → nm）。</summary>
    internal static long BedNm(double mm) => MmToNm(mm);
}

internal readonly record struct SupportFootprint(int Layer, ObjectRef Owner, RectNm Rect);

internal static class TowerChecks
{
    /// <summary>
    /// 塔与支撑占地的间隙 2 mm；有机树碰撞的塔上界占地同用此值。塔与物体（含实际 brim）不再加间隙：照原版只比塔体与物体凸包〔Lix Print.cpp〕。
    /// </summary>
    internal const long TowerClearanceNm = 2_000_000;

    /// <summary>物体 brim 保守估计宽度 b̂_o（nm）：<c>no_brim</c> → 0；显式类型 → <c>brim_width</c> + gap；<c>auto_brim</c> → 按实例大小与高度取上界。每个实例都按会出 brim
    /// 计。不用于 E-TC-001（见 <see cref="CheckBrimNm"/>）；只留给支撑避让他实例 brim 与塔旁停靠的避让，二者只多避让、不拒切。</summary>
    internal static long ObjectBrimNm(ToolChangeSettings s, ObjectIndex obj, long instanceMaxSideNm, long? instanceHeightNm = null) =>
        ObjectBrimNm(s, s.BrimOf(obj), instanceMaxSideNm, instanceHeightNm);

    /// <summary>同上，四个 brim 键取全局值。</summary>
    internal static long ObjectBrimNm(ToolChangeSettings s, long instanceMaxSideNm, long? instanceHeightNm = null) =>
        ObjectBrimNm(s, new ObjectBrimSettings(s.ObjectBrimEnabled, s.BrimAuto, s.BrimWidthNm, s.BrimObjectGapNm), instanceMaxSideNm, instanceHeightNm);

    private static long ObjectBrimNm(ToolChangeSettings s, ObjectBrimSettings b, long instanceMaxSideNm, long? instanceHeightNm)
    {
        if (!b.Enabled)
        {
            return 0;
        }

        long width = b.Auto
            ? checked(Math.Max(Math.Min(BrimAutoMaxNm, instanceMaxSideNm), Math.Max(b.WidthNm, BrimFitNm(instanceHeightNm ?? s.PrintableHeightNm)))
                + ToolchangePlanner.HalfOf(s.InitialLayerLineWidthNm))
            : b.WidthNm;
        return checked(width + b.GapNm);
    }

    /// <summary>
    /// E-TC-001 的对象 brim 外扩 b_o（nm），照原版：<c>no_brim</c> → 0；显式类型 → <c>brim_width</c> + gap；<c>auto_brim</c> → 0（出不出、出多宽要第 0 层截面才定〔Lix
    /// Brim.cpp <c>configBrimWidthByVolumeGroups</c>〕，P2 没有截面，不估；
    /// P7t 由 <c>actualBrim</c> 并入物体占地）。原版塔与物体的预查只拿塔体与物体凸包比（不含任何 brim），且只发警告〔Lix Print.cpp〕，没有按 brim 估计拒切的先例。
    /// </summary>
    internal static long CheckBrimNm(ToolChangeSettings s, ObjectIndex obj)
    {
        ObjectBrimSettings b = s.BrimOf(obj);
        return !b.Enabled || b.Auto ? 0 : checked(b.WidthNm + b.GapNm);
    }

    /// <summary>4 + 0.07·H（nm，向上取整）：auto_brim 保守估计一项（只用于 <see cref="ObjectBrimNm"/>）。实例高度未知时 H 取 printable_height。</summary>
    internal static long BrimFitNm(long heightNm) => checked(4_000_000 + (long)Math.Ceiling(Math.Max(0, heightNm) * 7 / 100.0));

    private const long BrimAutoMaxNm = 18_000_000;

    /// <summary>
    /// 塔占地按挤出外缘：外墙中心线外扩 w_max/2，首层并上 brim 外缘。对象占地近似：每实例凸包的外接矩形外扩 b_o（<see cref="CheckBrimNm"/>；实际 brim 由 <paramref name="actualBrim"/> 判）。裙边不在此判。
    /// 近似登记为偏离。<paramref name="timing"/> = PreSlice 时消息带"upper-bound estimate"前缀，且不发 W-TC-004。
    /// </summary>
    /// <remarks>
    /// <paramref name="actualBrim"/> 为 P7t 收集的首层物体 brim 挤出占位（每条路径包围盒外扩半个线宽），与塔占地正面积相交时报 E-TC-001（全局 brim 无来源，ObjectOrder −1）。P2 不传。
    /// </remarks>
    /// <remarks>
    /// 支撑占地：<paramref name="support"/> 为 P7t 按实际支撑路径收集的占地（每层每实例一个包围盒，已外扩挤出半宽），按塔占地 ⊕ 2 mm 判（<see
    /// cref="SupportHit"/>）；物体本身未命中而其支撑命中时，终值另报一条 W-TC-023（D-TWC-007，照原版不拒切），P2 上界（移塔选位）报 E-TC-001。P2 不传。
    /// </remarks>
    internal static void Run(RectNm edge, TowerSizing t, ObjectTable objects, ToolChangeSettings s, TowerCheckTiming timing, List<TcIssue> issues,
        ReadOnlySpan<RectNm> actualBrim = default, ReadOnlySpan<SupportFootprint> support = default) =>
        Run(edge, objects, s, timing, issues, actualBrim, support);

    /// <summary>
    /// 凸多边形与轴对齐矩形是否以正面积相交（分离轴：x、y 轴与多边形各边法向上的投影都有正长度重叠；只接触不算）。
    /// 坐标为 nm，点积用 Int128 免溢出；多边形绕向不限。
    /// </summary>
    internal static bool HullOverlapsRect(ReadOnlySpan<Point2> hull, RectNm r)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in hull)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        if (Math.Min(maxX, r.MaxX) <= Math.Max(minX, r.MinX) || Math.Min(maxY, r.MaxY) <= Math.Max(minY, r.MinY))
        {
            return false;
        }

        Span<Point2> corners = [new Point2(r.MinX, r.MinY), new Point2(r.MaxX, r.MinY), new Point2(r.MaxX, r.MaxY), new Point2(r.MinX, r.MaxY)];
        for (int i = 0; i < hull.Length; i++)
        {
            Point2 a = hull[i], b = hull[(i + 1) % hull.Length];
            long nx = b.Y - a.Y, ny = a.X - b.X;
            if (nx == 0 && ny == 0)
            {
                continue;
            }

            Int128 pMin = Int128.MaxValue, pMax = Int128.MinValue, rMin = Int128.MaxValue, rMax = Int128.MinValue;
            foreach (Point2 p in hull)
            {
                Int128 d = ((Int128)nx * p.X) + ((Int128)ny * p.Y);
                pMin = Int128.Min(pMin, d);
                pMax = Int128.Max(pMax, d);
            }

            foreach (Point2 c in corners)
            {
                Int128 d = ((Int128)nx * c.X) + ((Int128)ny * c.Y);
                rMin = Int128.Min(rMin, d);
                rMax = Int128.Max(rMax, d);
            }

            if (Int128.Min(pMax, rMax) <= Int128.Max(pMin, rMin))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>同上，不经 type2 尺寸（type1 塔按实际占地判，D-WT1-001 E 块）。</summary>
    internal static void Run(RectNm edge, ObjectTable objects, ToolChangeSettings s, TowerCheckTiming timing, List<TcIssue> issues,
        ReadOnlySpan<RectNm> actualBrim, ReadOnlySpan<SupportFootprint> support)
    {
        bool estimate = timing == TowerCheckTiming.PreSlice;
        string x = FormattableString.Invariant($"{s.WipeTowerXMm}");
        string y = FormattableString.Invariant($"{s.WipeTowerYMm}");
        // 塔与物体照原版不加间隙〔Lix Print.cpp〕。终值（P7t）照原版只警告、照常出件：发 W-TC-023，实际路径相撞由 P7c 的 W-CHK-001 报出，校验器 X-OVERLAP 与撞头仿真照常按 G-code 判。
        // P2 上界（PreSlice）仍是 E-TC-001 错误，由调用方按开关取舍。
        RectNm footprint = edge;
        bool anyObjectHit = false;
        foreach (ObjectInfo obj in objects.Objects)
        {
            bool hit = false;
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                BoundingBox2 bb = inst.ConvexHull.Length > 0 ? BoundingBox2.Of(inst.ConvexHull) : inst.Bounds;
                if (bb.IsEmpty || !inst.Printable)
                {
                    continue;   // 不可打印实例原版不建 PrintInstance，不避让（参照实测：塔压在 printable="0" 物体上照常出件）
                }

                // 照原版比塔体与物体凸包，不比外接矩形（外接矩形的空角会误拒原版照出的件：球形物体旁的塔）。brim 外扩加在塔矩形上，偏保守。
                long brim = CheckBrimNm(s, obj.Index);
                hit |= inst.ConvexHull.Length >= 3
                    ? HullOverlapsRect(inst.ConvexHull, footprint.Expand(brim))
                    : footprint.OverlapsWithPositiveArea(new RectNm(bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y).Expand(brim));
            }

            if (hit)
            {
                // 压物体的塔照常出件后，这个物体的支撑、全局物体 brim 贴塔不再另行拒切（anyObjectHit 照旧挡住下面两支；P8 复判同样跳过本物体，
                // ToolchangePlan.TowerOverlapObjects）：物体本身已压在塔上，再因其支撑 / brim 拒切与只警告的裁定相悖；实际相撞同样由 W-CHK-001 报。
                anyObjectHit = true;
                issues.Add(estimate
                    ? new TcIssue(TcCodes.ETc001, TcIssueLevel.Error,
                        Messages.MessageTable.Text("E-TC-001.object_estimate", ("x", x), ("y", y), ("object", obj.Name)),
                        obj.Index.Value, obj.Name, TcCodes.RuleOrderETc001, "wipe_tower_x")
                    : new TcIssue(TcCodes.WTc023, TcIssueLevel.Warning, Messages.MessageTable.Text("W-TC-023"), obj.Index.Value, obj.Name, OptKey: "wipe_tower_x"));
            }
            else if (SupportHit(edge, obj.Index, support) is int layer)
            {
                // 支撑贴塔（D-TWC-007）：原版生成支撑时不避让塔，也没有支撑对塔的拒切，只在切后由路径冲突检查报出〔Lix 3bd21e04、上游 2.5.2：Support/*.cpp 不读塔；
                // GCode/ConflictChecker.cpp 把塔与支撑路径一并比对〕。终值（P7t）与物体压塔同一处理：发 W-TC-023、照常出件，P8 复判跳过本物体；实际路径相撞由 W-CHK-001、
                // 校验器 X-OVERLAP 与撞头仿真按 G-code 判。P2 上界（PreSlice，只用于移塔选位）仍是错误，候选位不选到支撑上。
                anyObjectHit = true;
                issues.Add(estimate
                    ? new TcIssue(TcCodes.ETc001, TcIssueLevel.Error,
                        Messages.MessageTable.Text(
                            "E-TC-001.support_estimate",
                            ("x", x), ("y", y), ("object", obj.Name), ("layer", FormattableString.Invariant($"{layer + 1}"))),
                        obj.Index.Value, obj.Name, TcCodes.RuleOrderETc001, "wipe_tower_x")
                    : new TcIssue(TcCodes.WTc023, TcIssueLevel.Warning, Messages.MessageTable.Text("W-TC-023"), obj.Index.Value, obj.Name, OptKey: "wipe_tower_x"));
            }
        }

        // 首层物体 brim 贴塔（D-TWC-007 0.2）：原版生成物体 brim 时扣掉塔外墙（不含塔 brim），没有 brim 对塔的拒切，实际相撞只由切后路径冲突检查报出
        // 〔官方 2.4.1 Brim.cpp 1107–1128；GCode/ConflictChecker.cpp〕。终值与物体、支撑同一处理：发 W-TC-023（无物体序）、照常出件；实际相撞由 W-CHK-001、
        // 校验器 X-OVERLAP 与撞头仿真按 G-code 判。P2 不传实际 brim，估计一支不变。
        foreach (RectNm b in actualBrim)
        {
            if (!anyObjectHit && footprint.OverlapsWithPositiveArea(b))
            {
                anyObjectHit = true;
                issues.Add(estimate
                    ? new TcIssue(TcCodes.ETc001, TcIssueLevel.Error, Messages.MessageTable.Text("E-TC-001.brim_estimate", ("x", x), ("y", y)),
                        -1, null, TcCodes.RuleOrderETc001, "wipe_tower_x")
                    : new TcIssue(TcCodes.WTc023, TcIssueLevel.Warning, Messages.MessageTable.Text("W-TC-023"), -1, null, OptKey: "wipe_tower_x"));
            }
        }

        // 裙边不对塔判 E-TC-001：塔占地并入裙边包络 / 分组，裙边绕开塔，由 P7t 写出前断言与校验器 X-OVERLAP.2 判定。原版也不做此判。

        // E-TC-002 只按实际塔占地判（P7t 终值）：P2 的上界外缘比实际塔深大，按它判会拒掉原版切得出的塔位。
        // 原版切片前按估计只在 brim 宽为显式值时拒切，生成塔后按实际占地（含 brim、肋）复查〔Lix Print.cpp〕；我方取后者（已知差异）。
        RectNm bed = ToBed(objects.Translation, edge);
        BoundingBox2 area = s.TowerAreaBed; // 各头区域的交〔Lix Print.cpp〕
        var areaRect = new RectNm(area.Min.X, area.Min.Y, area.Max.X, area.Max.Y);
        if (!estimate && !areaRect.Contains(bed))
        {
            long over = Math.Max(Math.Max(areaRect.MinX - bed.MinX, areaRect.MinY - bed.MinY), Math.Max(bed.MaxX - areaRect.MaxX, bed.MaxY - areaRect.MaxY));
            issues.Add(new TcIssue(TcCodes.ETc002, TcIssueLevel.Error,
                Messages.MessageTable.Text("E-TC-002.final", ("over_nm", FormattableString.Invariant($"{over}"))), RuleOrder: TcCodes.RuleOrderETc002, OptKey: "wipe_tower_x"));
        }

        // W-TC-004：同一矩形（含首层 brim 外缘）；只在终值发。
        if (timing == TowerCheckTiming.Final && bed.MaxY > s.YIdleNm)
        {
            issues.Add(new TcIssue(TcCodes.WTc004, TcIssueLevel.Warning, Messages.MessageTable.Text("W-TC-004")));
        }
    }

    /// <summary>物体 <paramref name="obj"/> 的支撑占地与塔占地（<paramref name="edge"/> ⊕ 2 mm）正面积相交的第一层，没有时 null。P7t 终检与 P8 写出前复判共用这一处。</summary>
    internal static int? SupportHit(RectNm edge, ObjectIndex obj, ReadOnlySpan<SupportFootprint> support)
    {
        RectNm footprint = edge.Expand(TowerClearanceNm);
        int? first = null;
        foreach (SupportFootprint f in support)
        {
            if (f.Owner.ObjectIndex == obj && footprint.OverlapsWithPositiveArea(f.Rect) && (first is not int l || f.Layer < l))
            {
                first = f.Layer;
            }
        }

        return first;
    }

    /// <summary>P8 写出前按实际支撑全部层的占地复判 E-TC-001：塔占地取 P7t 记下的同一外缘（<see cref="ToolchangePlan.TowerFootprintEdge"/>），命中按物体序各一条，消息与 P7t
    /// 支撑一支相同（不带塔位坐标）。</summary>
    /// <remarks><paramref name="skipObjects"/>：P7t 已报 W-TC-023（物体本身压塔、照常出件）的物体序，不复判其支撑。</remarks>
    internal static List<TcIssue> SupportOverlapIssues(RectNm edge, ObjectTable objects, ReadOnlySpan<SupportFootprint> support, ReadOnlySpan<int> skipObjects = default)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var issues = new List<TcIssue>();
        foreach (ObjectInfo obj in objects.Objects)
        {
            if (skipObjects.Contains(obj.Index.Value))
            {
                continue;
            }

            if (SupportHit(edge, obj.Index, support) is int layer)
            {
                issues.Add(new TcIssue(TcCodes.ETc001, TcIssueLevel.Error,
                    Messages.MessageTable.Text("E-TC-001.support_recheck", ("object", obj.Name), ("layer", FormattableString.Invariant($"{layer + 1}"))),
                    obj.Index.Value, obj.Name, TcCodes.RuleOrderETc001, "wipe_tower_x"));
            }
        }

        return issues;
    }

    internal static RectNm ToBed(TaskTranslation t, RectNm r)
    {
        Point2 min = t.ToBed(r.Min);
        Point2 max = t.ToBed(new Point2(r.MaxX, r.MaxY));
        return new RectNm(min.X, min.Y, max.X, max.Y);
    }
}
