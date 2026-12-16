using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>P2 擦拭塔上界预查交给尺寸 / 检查函数的场景量（<c>UpperBound</c> 入参）。</summary>
/// <param name="Used">U：场景用到的逻辑耗材，升序，|U| ≥ 2。</param>
/// <param name="FirstLayerNm">H₀。</param>
/// <param name="LayerNm">H。</param>
/// <param name="LayerCount">最高实例的层数（首层计 1）。</param>
/// <param name="HeightNm">H_ub：最高实例的末层层顶。</param>
/// <param name="RaftTower">有物体带筏：筏层一律有塔片，没有换刀也出塔深为 0 的塔，上界收入该候选。</param>
internal readonly record struct TowerPreCheckInput(IReadOnlyList<FilamentId> Used, long FirstLayerNm, long LayerNm, int LayerCount, long HeightNm, bool RaftTower = false);

/// <summary>P2 上界（尺寸与外形包络）及外缘（含肋与塔 brim 上界）。层高为求上界时的首层 / 其余层层高。</summary>
internal readonly record struct P2TowerBound(TowerSizeBound Size, RectNm Edge, long FirstLayerNm, long LayerNm);

/// <summary>
/// P2 塔预查留给擦拭塔自动避让的依据：上界、设置、支撑占地估计（支撑不生效时为空），以及配置的塔位会不会被拒——
/// 预查报 E-TC-001 / 002，或支撑占地估计命中（W-TC-015 同一判定）。上界比实际塔大，上界出可放区不算（P2 照原版不按上界判出床）。
/// </summary>
/// <para><see cref="HeadConflict"/>：跳过稀疏层时近处档净空预查（E-TC-007，真实机头外形）不过——落到压缩塔上时机头会碰物体。
/// 不拒切：P2 尝试挪塔（原因 <see cref="TowerRelocationReason.Head"/>），挪不开时由 P7t 按实际塔终判、不过则改打整塔（D-TCO-005 0.4）。</para>
internal sealed record TowerAvoidContext(P2TowerBound Bound, ToolChangeSettings Settings, SupportFootprint[] SupportEstimate, bool Rejected, bool HeadConflict = false, bool BoundOverlap = false);

/// <summary>
/// P2 擦拭塔上界预查：只在 |U| ≥ 2 且有塔时，用 P7t 同一份 <see cref="ToolChangeSettings"/> 求上界尺寸并查 E-TC-001/002/003。
/// 错误按 P7t 同一映射转成 <see cref="SceneIssue"/>；警告丢弃（W-TC-003/004 只在 P7t 发）。上界与判据由 <see cref="Evaluator"/> 给出，本类只做门控、输入与映射。
/// </summary>
internal sealed class TowerPreCheck
{
    /// <summary>
    /// 擦拭塔避让物体的宿主开关：缺省 0 照官方 2.4.1——P2 上界压物体不拒切、不自动避让，塔留在配置位置，由 P7t 按实际塔终判 E-TC-001；
    /// 1 时 P2 上界压物体自动避让；避不开时以 E-TC-001 拒切。
    /// </summary>
    internal const string ObjectAvoidKey = "u1tco_tower_object_avoid";

    /// <summary>
    /// 转换工程的一次性挪塔（D-TWC-008 0.2 第 3 节，负责人 12-15 决定）：开时 P2 上界压物体（不论 <see cref="ObjectAvoidKey"/>）就按 D-TWA-001 的选位找新塔位，
    /// 找到即挪（原因 Objects，调用方以塔位覆盖重准备）；找不到不拒切，照缺省由 P7t 按实际塔终判。应用只对从其他打印机转换来的工程、每盘第一次切片时叠入。
    /// </summary>
    internal const string AvoidOnceKey = "u1tco_tower_avoid_once";

    /// <summary>求上界并检查，把 <see cref="TcIssue"/> 追加到 <paramref name="issues"/>。</summary>
    internal delegate void Evaluator(TowerPreCheckInput input, ToolChangeSettings settings, ObjectTable objects, List<TcIssue> issues);

    private readonly ConfigView _view;
    private readonly Evaluator _evaluate;

    /// <param name="view">按 <see cref="ToolchangePlanStage.Declaration"/> 构造的视图（与 P7t 同一声明）。</param>
    /// <param name="evaluate">上界尺寸与检查。</param>
    internal TowerPreCheck(ConfigView view, Evaluator evaluate)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(evaluate);
        _view = view;
        _evaluate = evaluate;
    }

    /// <summary>物体所在区域配置表项不是表项 0 时该表项按 P7t 声明的视图（键为物体序号），只读物体 brim 四项（b_o）。为空时全部物体取全局值。</summary>
    internal IReadOnlyDictionary<int, ConfigView>? ObjectViews { get; init; }

    /// <summary>调用方保证：层高合法、床可读、支持范围判定无原因。|U| &lt; 2、无塔或没有可求末层的实例时不做。</summary>
    /// <remarks>
    /// 设置读不出（<see cref="ToolchangePlanStage.BuildSettings"/> 以"不支持"类 <see cref="PipelineFailureException"/> 结束）时，
    /// 不让异常吞掉 P2 已收集的场景错误：其原因并入 <paramref name="reasons"/>，本次不做预查（不支持与场景错误同时出现时退出码 5，两类都保留）。
    /// </remarks>
    /// <param name="supportMarginNm">
    /// 支撑生效时 P2 的支撑占地估计外扩量（2 mm 首层扩展 + 支撑 XY 距 + 挤出半宽），不生效为 null。
    /// 估计不是上界、不作安全依据（P7t / P8 按实际占地终判），只多拦：估计占地与塔上界外缘 ⊕ 2 mm 相交时照常报 E-TC-001。
    /// </param>
    /// <param name="supportHints">支撑占地估计命中时的提示文本（<c>W-TC-015</c>，由调用方发出）；<paramref name="supportMarginNm"/> 为 null 时不用。</param>
    /// <param name="estimateOverlapRefuses">
    /// 上界压物体（E-TC-001）是否作为 P2 错误（<see cref="ObjectAvoidKey"/> = 1）。为 false 时这类命中不进 <paramref name="errors"/>、不算"会被拒"：
    /// 官方 2.4.1 切片前只对估计塔与物体相交发警告、照常出件，本库由 P7t 按实际塔终判。
    /// </param>
    /// <returns>擦拭塔自动避让的依据；没有做预查或上界不存在时为 null。</returns>
    internal TowerAvoidContext? Run(IReadOnlyList<int> usedFilaments, ObjectTable objects, long firstLayerNm, long layerNm, List<SupportReason> reasons, List<SceneIssue> errors,
        long? supportMarginNm = null, List<Messages.MessageText>? supportHints = null, bool raftTower = false, bool estimateOverlapRefuses = true)
    {
        ArgumentNullException.ThrowIfNull(usedFilaments);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(reasons);
        ArgumentNullException.ThrowIfNull(errors);
        if (usedFilaments.Count < 2)
        {
            return null;
        }

        long? top = HighestLastLayerTop(objects, firstLayerNm, layerNm);
        if (top is not long height)
        {
            return null;
        }

        var used = new FilamentId[usedFilaments.Count];
        int max = 0;
        for (int i = 0; i < used.Length; i++)
        {
            used[i] = new FilamentId(usedFilaments[i]);
            max = Math.Max(max, usedFilaments[i]);
        }

        ToolChangeSettings settings;
        try
        {
            settings = ToolchangePlanStage.BuildSettings(_view, max + 1, UsedMask(usedFilaments, max + 1), ObjectViews);
        }
        catch (PipelineFailureException e) when (e.Category == GeoErrorCategory.Unsupported)
        {
            if (e.Reasons.Count > 0)
            {
                reasons.AddRange(e.Reasons);
            }
            else
            {
                reasons.Add(new SupportReason("config", e.ReasonCode, string.Empty, e.Text));
            }

            return null;
        }

        if (!settings.EnablePrimeTower)
        {
            return null; // 无塔多耗材由 TC 规则模块判不支持（TOWERLESS_MULTI_FILAMENT），调用方已因判定原因不进入。
        }

        int layerCount = checked((int)((height - firstLayerNm) / layerNm) + 1);
        var issues = new List<TcIssue>();
        var input = new TowerPreCheckInput(used, firstLayerNm, layerNm, layerCount, height, raftTower);
        _evaluate(input, settings, objects, issues);
        P2TowerBound? bound = BoundOf(input, settings, objects.Translation, []);
        SupportFootprint[] estimate = supportMarginNm is long margin && bound is not null ? SupportEstimate(objects, margin) : [];
        int hintsBefore = supportHints?.Count ?? 0;
        if (supportMarginNm is long m && supportHints is not null && bound is P2TowerBound b)
        {
            EstimateSupport(b.Edge, objects, m, issues, supportHints);
        }

        bool rejected = (supportHints?.Count ?? 0) > hintsBefore;
        bool headConflict = false;
        bool boundOverlap = rejected; // 上界（或支撑估计）压物体，不论是否作为 P2 错误（u1tco_tower_avoid_once 用）
        // 分道塔（u1tco_lane_tower = 1）照旧在 P2 拒切：分道塔从不避让，塔位由分道规划在配置塔位附近定，
        // P7t 不对分道塔外缘做经典塔的 E-TC-001 终检，保留 P2 这一道使分道作业与开关无关。
        bool refuseOverlap = estimateOverlapRefuses
            || (_view.GetText(ToolchangePlanStage.LaneSwitchKey) is { IsOk: true } lane && lane.Value.Trim() == "1"); // 与 ToolchangePlanStage.LaneSettingsOf 同一判法
        foreach (TcIssue i in issues)
        {
            if (i.Code == TcCodes.ETc007)
            {
                headConflict = true;   // 不拒切：挪塔或整塔（负责人 2026-12-09）
                continue;
            }

            boundOverlap |= i.Level == TcIssueLevel.Error && i.Code == TcCodes.ETc001;
            if (i.Level == TcIssueLevel.Error && (refuseOverlap || i.Code != TcCodes.ETc001))
            {
                errors.Add(new SceneIssue(i.ObjectOrder, i.RuleOrder, i.Message!, i.OptKey, i.ObjectName));
                rejected |= i.Code is TcCodes.ETc001 or TcCodes.ETc002;
            }
        }

        if (bound is not P2TowerBound edge)
        {
            return null;
        }

        return new TowerAvoidContext(edge, settings, estimate, rejected, headConflict, boundOverlap);
    }

    /// <summary>
    /// P2 的支撑占地估计：每个实例的凸包外接矩形外扩 <paramref name="marginNm"/>，与塔上界外缘按 E-TC-001 同一 2 mm 判；
    /// 命中只出提示 <c>W-TC-015</c>（追加到 <paramref name="hints"/>），不拒切——原版无此预检，估计偏大会误拒原版能打的件；E-TC-001 只由 P7t 按实际支撑终判、P8 复判。
    /// 物体本身已报 E-TC-001 的不另报。
    /// </summary>
    internal static void EstimateSupport(RectNm edge, ObjectTable objects, long marginNm, IReadOnlyList<TcIssue> issues, List<Messages.MessageText> hints)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(issues);
        ArgumentNullException.ThrowIfNull(hints);
        SupportFootprint[] estimate = SupportEstimate(objects, marginNm);
        foreach (ObjectInfo obj in objects.Objects)
        {
            bool hitByObject = false;
            foreach (TcIssue i in issues)
            {
                hitByObject |= i.Code == TcCodes.ETc001 && i.ObjectOrder == obj.Index.Value;
            }

            if (hitByObject || TowerChecks.SupportHit(edge, obj.Index, estimate) is null)
            {
                continue;
            }

            hints.Add(Messages.MessageTable.Text("W-TC-015", ("object", obj.Name)));
        }
    }

    /// <summary>P2 的支撑占地估计：每个可打印实例的凸包外接矩形外扩 <paramref name="marginNm"/>（层 0）。</summary>
    internal static SupportFootprint[] SupportEstimate(ObjectTable objects, long marginNm)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var estimate = new List<SupportFootprint>();
        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                BoundingBox2 bb = inst.ConvexHull.Length > 0 ? BoundingBox2.Of(inst.ConvexHull) : inst.Bounds;
                if (!bb.IsEmpty && inst.Printable)
                {
                    estimate.Add(new SupportFootprint(0, new ObjectRef(obj.Index, inst.Instance), new RectNm(bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y).Expand(marginNm)));
                }
            }
        }

        return [.. estimate];
    }

    /// <summary>
    /// 擦拭塔自动避让的选位：塔位按 1 mm 整数格由近到远试（同距时外缘上沿不过 <see cref="ToolChangeSettings.YIdleNm"/> 的优先，再取 y 小、x 小），
    /// 取第一个可选位置：上界外缘平移过去后全在塔可放区内，外扩 2 mm 交 <see cref="TowerChecks.Run"/>（PreSlice，与 P2 同一判定）不报错误。没有可选位置时为 null。
    /// </summary>
    /// <param name="headClearance">另要求近处档净空预查（E-TC-007，与 <see cref="EvaluateBound"/> 同一判定）通过：机头避让时为真。</param>
    internal static (int X, int Y)? FindClearPosition(TowerAvoidContext ctx, ObjectTable objects, double fromXmm, double fromYmm, bool headClearance = false)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(objects);
        const long Mm = 1_000_000;
        RectNm edge = ctx.Bound.Edge;
        RectNm bedEdge = TowerChecks.ToBed(objects.Translation, edge);
        BoundingBox2 area = ctx.Settings.TowerAreaBed;
        long x0 = Numerics.LengthConversion.FromMm(fromXmm).Value, y0 = Numerics.LengthConversion.FromMm(fromYmm).Value;
        // 塔位 X（整毫米）使外缘平移 X·Mm − x0 后落在区内；Y 同。
        long xLo = CeilDiv(area.Min.X - bedEdge.MinX + x0, Mm), xHi = FloorDiv(area.Max.X - bedEdge.MaxX + x0, Mm);
        long yLo = CeilDiv(area.Min.Y - bedEdge.MinY + y0, Mm), yHi = FloorDiv(area.Max.Y - bedEdge.MaxY + y0, Mm);
        if (xLo > xHi || yLo > yHi)
        {
            return null;
        }

        var issues = new List<TcIssue>();
        foreach ((long x, long y) in GridCandidates(xLo, xHi, yLo, yHi, x0, y0, bedEdge.MaxY, ctx.Settings.YIdleNm))
        {
            long dx = (x * Mm) - x0, dy = (y * Mm) - y0;
            var moved = new RectNm(edge.MinX + dx, edge.MinY + dy, edge.MaxX + dx, edge.MaxY + dy);
            issues.Clear();
            TowerChecks.Run(moved.Expand(TowerChecks.TowerClearanceNm), objects, ctx.Settings, TowerCheckTiming.PreSlice, issues, default, ctx.SupportEstimate);
            if (headClearance && ctx.Settings.CompactedClearance is { } c && !ctx.Settings.S4Requested)
            {
                CompactedPreCheck(moved, objects, c, issues);
            }

            if (!issues.Exists(static i => i.Level == TcIssueLevel.Error))
            {
                return ((int)x, (int)y);
            }
        }

        return null;
    }

    /// <summary>
    /// 1 mm 整数格塔位 [xLo, xHi] × [yLo, yHi] 的次序：离原塔位 (x0, y0)（nm）由近到远；同距时外缘上沿（<paramref name="bedMaxY"/> 平移后）
    /// 不过 <paramref name="yIdleNm"/> 的优先，再取 y 小、x 小。
    /// </summary>
    private static List<(long X, long Y)> GridCandidates(long xLo, long xHi, long yLo, long yHi, long x0, long y0, long bedMaxY, long yIdleNm)
    {
        const long Mm = 1_000_000;
        var candidates = new List<(double Dist, int Over, long Y, long X)>(checked((int)((xHi - xLo + 1) * (yHi - yLo + 1))));
        for (long y = yLo; y <= yHi; y++)
        {
            for (long x = xLo; x <= xHi; x++)
            {
                double dx = (x * Mm) - x0, dy = (y * Mm) - y0;
                candidates.Add(((dx * dx) + (dy * dy), bedMaxY + ((y * Mm) - y0) > yIdleNm ? 1 : 0, y, x));
            }
        }

        Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(candidates));
        var ordered = new List<(long X, long Y)>(candidates.Count);
        foreach ((_, _, long y, long x) in candidates)
        {
            ordered.Add((x, y));
        }

        return ordered;
    }

    /// <summary>选位时实际塔外缘每边另留的余量（nm）：第二次按新塔位重新生成塔，原版口径的 float 运算可使外缘有微米级出入。</summary>
    internal const long FitMarginNm = 50_000;

    /// <summary>"刚好移进"的新塔位取到的格（nm，0.01 mm）。</summary>
    private const long FitGridNm = 10_000;

    /// <summary>
    /// 实际塔（含 brim）出可打印区时的移位选位。先试"刚好移进"：各轴只移出界的量（外缘每边另留 <see cref="FitMarginNm"/>，新塔位向里取到 0.01 mm）；
    /// 它压到物体 / brim / 支撑，或在第二次的 P2 上界预查下会被拒时，按 1 mm 格由近到远找第一个可选位置：实际外缘平移后外扩 <see cref="FitMarginNm"/> 交
    /// <see cref="TowerChecks.Run"/>（Final）不报错误，且 P2 上界（<paramref name="bound"/>，同量平移）交 <see cref="EvaluateBound"/> 不报错误。
    /// 实际外缘（含余量）比可打印区还宽 / 深或没有可选位置时为 null（照旧由 E-TC-002 拒切）。返回值为第二次读入的 float 塔位。
    /// </summary>
    /// <param name="edge">实际塔外缘（任务坐标，含 brim 与肋）。</param>
    /// <param name="fromXmm">本次生成塔所用的塔位 x（mm）。</param>
    /// <param name="fromYmm">本次生成塔所用的塔位 y（mm）。</param>
    /// <param name="boundOverlapRefuses">
    /// 平移后的 P2 上界压物体（E-TC-001）是否挡住候选位置：与下一次运行的 P2 同一口径（<see cref="Run"/> 的 <c>estimateOverlapRefuses</c>）。
    /// 为 false 时只看上界的其余错误，以免按上界躲物体、变相避让；实际塔压物体照常由 Final 判定挡住。
    /// </param>
    internal static (float X, float Y)? FindFitPosition(RectNm edge, ObjectTable objects, ToolChangeSettings settings, double fromXmm, double fromYmm,
        RectNm[] actualBrim, SupportFootprint[] support, P2TowerBound? bound, bool boundOverlapRefuses = true)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(actualBrim);
        ArgumentNullException.ThrowIfNull(support);
        const long Mm = 1_000_000;
        RectNm bedEdge = TowerChecks.ToBed(objects.Translation, edge).Expand(FitMarginNm);
        BoundingBox2 area = settings.TowerAreaBed;
        if (bedEdge.MaxX - bedEdge.MinX > area.Max.X - area.Min.X || bedEdge.MaxY - bedEdge.MinY > area.Max.Y - area.Min.Y)
        {
            return null;
        }

        long x0 = Numerics.LengthConversion.FromMm(fromXmm).Value, y0 = Numerics.LengthConversion.FromMm(fromYmm).Value;
        var issues = new List<TcIssue>();
        var boundIssues = new List<TcIssue>();

        // 第二次读入的是 float 塔位的精确值（TowerClamp.ElementText）：按它求平移量。
        bool Clear(double xMm, double yMm)
        {
            long dx = Numerics.LengthConversion.FromMm((float)xMm).Value - x0, dy = Numerics.LengthConversion.FromMm((float)yMm).Value - y0;
            issues.Clear();
            TowerChecks.Run(new RectNm(edge.MinX + dx, edge.MinY + dy, edge.MaxX + dx, edge.MaxY + dy).Expand(FitMarginNm), objects, settings,
                TowerCheckTiming.Final, issues, actualBrim, support);
            if (bound is P2TowerBound b)
            {
                RectNm e = b.Edge;
                boundIssues.Clear();
                EvaluateBound(b with { Edge = new RectNm(e.MinX + dx, e.MinY + dy, e.MaxX + dx, e.MaxY + dy) },
                    settings with { WipeTowerXMm = (float)xMm, WipeTowerYMm = (float)yMm }, objects, boundIssues);
                foreach (TcIssue i in boundIssues)
                {
                    // E-TC-007 不挡：它不拒切，P7t 按实际塔终判，不过时改打整塔（D-TCO-005 0.4）。
                    if ((boundOverlapRefuses || i.Code != TcCodes.ETc001) && i.Code != TcCodes.ETc007)
                    {
                        issues.Add(i);
                    }
                }
            }

            return !issues.Exists(static i => i.Level == TcIssueLevel.Error || i.Code == TcCodes.WTc023);
        }

        // 刚好移进：出界一侧移出界量，向里取到 0.01 mm。
        static double Nearest(double fromMm, long lo, long hi, long min, long max)
        {
            long shift = lo < min ? min - lo : hi > max ? max - hi : 0;
            if (shift == 0)
            {
                return fromMm;
            }

            long target = Numerics.LengthConversion.FromMm(fromMm).Value + shift;
            long grid = shift > 0 ? CeilDiv(target, FitGridNm) : FloorDiv(target, FitGridNm);
            return grid * FitGridNm / (double)Mm;
        }

        double xMm = Nearest(fromXmm, bedEdge.MinX, bedEdge.MaxX, area.Min.X, area.Max.X);
        double yMm = Nearest(fromYmm, bedEdge.MinY, bedEdge.MaxY, area.Min.Y, area.Max.Y);
        if (Clear(xMm, yMm))
        {
            return ((float)xMm, (float)yMm);
        }

        long xLo = CeilDiv(area.Min.X - bedEdge.MinX + x0, Mm), xHi = FloorDiv(area.Max.X - bedEdge.MaxX + x0, Mm);
        long yLo = CeilDiv(area.Min.Y - bedEdge.MinY + y0, Mm), yHi = FloorDiv(area.Max.Y - bedEdge.MaxY + y0, Mm);
        if (xLo > xHi || yLo > yHi)
        {
            return null;
        }

        foreach ((long x, long y) in GridCandidates(xLo, xHi, yLo, yHi, x0, y0, bedEdge.MaxY - FitMarginNm, settings.YIdleNm))
        {
            if (Clear(x, y))
            {
                return (x, y);
            }
        }

        return null;
    }

    private static long FloorDiv(long a, long b) => (a / b) - ((a % b != 0 && (a < 0) != (b < 0)) ? 1 : 0);

    private static long CeilDiv(long a, long b) => -FloorDiv(-a, b);

    /// <summary>
    /// 生产评估器："上界"：<see cref="BoundOf"/> 求含肋的上界外缘，判 E-TC-001 / 002 / 003（<see cref="TowerChecks.Run"/>，PreSlice）。上界失败时 UpperBound 已记 E-TC-003。
    /// </summary>
    internal static void Evaluate(TowerPreCheckInput input, ToolChangeSettings settings, ObjectTable objects, List<TcIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(objects);
        if (BoundOf(input, settings, objects.Translation, issues) is not P2TowerBound b)
        {
            return;
        }

        EvaluateBound(b, settings, objects, issues);
    }

    /// <summary><see cref="Evaluate"/> 在上界求出之后的判定（E-TC-001 / 002 / 003 的 PreSlice 部分与 E-TC-007 净空预查）；挪塔选位按平移后的上界复用。</summary>
    internal static void EvaluateBound(P2TowerBound b, ToolChangeSettings settings, ObjectTable objects, List<TcIssue> issues)
    {
        TowerChecks.Run(b.Edge, b.Size.Size, objects, settings, TowerCheckTiming.PreSlice, issues);
        if (settings.CompactedClearance is { } c && !settings.S4Requested)
        {
            // S4 自行在切片前决定、终判失败时退回整塔，不报 E-TC-007〔Core Print.cpp〕。
            CompactedPreCheck(b.Edge, objects, c, issues);
        }
    }

    /// <summary>
    /// 压缩塔净空预查（E-TC-007）〔OrcaSlicer 2.5.2 Print.cpp compacted_wipe_tower_clearance_valid〕：占地 = P2 上界外缘（含 brim）每边再扩
    /// 2·nozzle_diameter[0]，高出量按物体全高（塔底按 0 计，偏严）；只判近处档（真实机头外形），远处档留给 P7t 按实际塔高判（上游 aadcff35）。
    /// </summary>
    internal static void CompactedPreCheck(RectNm edge, ObjectTable objects, CompactedTowerClearanceSettings c, List<TcIssue> issues)
    {
        RectNm e = edge.Expand(2 * c.Nozzle0Nm);
        CompactedTowerClearance.Check([new(e.MinX, e.MinY), new(e.MaxX, e.MinY), new(e.MaxX, e.MaxY), new(e.MinX, e.MaxY)], objects, c, i => i.PlanHeightNm, issues, nearOnly: true);
    }

    /// <summary>P2 上界与外缘（含肋与塔 brim 上界）；上界不存在时 null（已记 E-TC-003）。</summary>
    internal static P2TowerBound? BoundOf(TowerPreCheckInput input, ToolChangeSettings settings, TaskTranslation translation, List<TcIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(settings);
        TowerSizingInputs sizing = settings.SizingInputs;
        if (TowerSizer.UpperBound(input.Used, input.FirstLayerNm, input.LayerNm, input.LayerCount, input.HeightNm, sizing, issues, input.RaftTower)
            is not TowerSizeBound b)
        {
            return null;
        }

        long brim = TowerFootprint.BrimExtentUpperBound(sizing, input.Used, input.FirstLayerNm);
        return new P2TowerBound(b,
            TowerFootprint.EdgeUpperBound(b, brim, sizing, translation),
            input.FirstLayerNm, input.LayerNm);
    }

    /// <summary>
    /// 以 P2 的同一入参重算上界：P7t 断言"实际塔 ⊆ P2 上界"用。耗材集合为 P2 判过的 U_all，设置按同一声明、同一构造（U_all 的掩码），
    /// 层高为 P2 所用的首层 / 其余层层高，末层层顶按同一函数求。|U| &lt; 2、无塔、设置读不出、没有可求末层的实例或上界不存在时 null（不断言）。
    /// </summary>
    internal static P2TowerBound? Recompute(ConfigView view, IReadOnlyList<int> usedFilaments, ObjectTable objects, long firstLayerNm, long layerNm, bool raftTower = false)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(usedFilaments);
        ArgumentNullException.ThrowIfNull(objects);
        if (usedFilaments.Count < 2 || layerNm <= 0 || HighestLastLayerTop(objects, firstLayerNm, layerNm) is not long height
            || SettingsFor(view, usedFilaments) is not (ToolChangeSettings settings, FilamentId[] used) || !settings.EnablePrimeTower)
        {
            return null;
        }

        int layerCount = checked((int)((height - firstLayerNm) / layerNm) + 1);
        return BoundOf(new TowerPreCheckInput(used, firstLayerNm, layerNm, layerCount, height, raftTower), settings, objects.Translation, []);
    }

    /// <summary>
    /// 塔外缘上界矩形（不含肋的增量；任务坐标）。物体 brim 的"不出 brim 区"用它（矩形口径），尺寸取新上界的未放大塔。
    /// |U| &lt; 2、无塔、设置读不出、没有可求末层的实例或上界不存在时返回 null（不扣塔；P7t 按实际 brim 复查）。
    /// </summary>
    internal static RectNm? EdgeUpperBoundOrNull(ConfigView view, IReadOnlyList<int> usedFilaments, ObjectTable objects, long firstLayerNm, long layerNm)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(usedFilaments);
        ArgumentNullException.ThrowIfNull(objects);
        if (usedFilaments.Count < 2 || layerNm <= 0 || HighestLastLayerTop(objects, firstLayerNm, layerNm) is not long height
            || SettingsFor(view, usedFilaments) is not (ToolChangeSettings settings, FilamentId[] used) || !settings.EnablePrimeTower)
        {
            return null;
        }

        int layerCount = checked((int)((height - firstLayerNm) / layerNm) + 1);
        if (TowerSizer.UpperBound(used, firstLayerNm, layerNm, layerCount, height, settings.SizingInputs, []) is not TowerSizeBound b)
        {
            return null;
        }

        TowerSizing t = b.Size;
        return TowerFootprint.RectEdgeUpperBound(t, TowerFootprint.BrimExtentUpperBound(settings.SizingInputs, t.WMaxNm, firstLayerNm), settings, objects.Translation);
    }

    /// <summary>按 U_all 构造的设置（与 <see cref="Run"/> 同一构造）；读不出（"不支持"）时 null。</summary>
    internal static (ToolChangeSettings Settings, FilamentId[] Used)? SettingsFor(ConfigView view, IReadOnlyList<int> usedFilaments, IReadOnlyDictionary<int, ConfigView>? objectViews = null)
    {
        try
        {
            return SettingsOrThrow(view, usedFilaments, objectViews);
        }
        catch (PipelineFailureException e) when (e.Category == GeoErrorCategory.Unsupported)
        {
            return null;
        }
    }

    /// <summary>
    /// 按 U_all 构造的设置（与 <see cref="SettingsFor"/> 同一构造）；读不出时"不支持"类 <see cref="PipelineFailureException"/> 原样抛出（R1，不转成内部错误；P6s 模型体积用）。
    /// </summary>
    /// <param name="objectViews">逐物体视图（见 <see cref="ObjectViews"/>）；null 表示全部物体取全局值。</param>
    internal static (ToolChangeSettings Settings, FilamentId[] Used) SettingsOrThrow(ConfigView view, IReadOnlyList<int> usedFilaments, IReadOnlyDictionary<int, ConfigView>? objectViews = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(usedFilaments);
        var used = new FilamentId[usedFilaments.Count];
        int max = 0;
        for (int i = 0; i < used.Length; i++)
        {
            used[i] = new FilamentId(usedFilaments[i]);
            max = Math.Max(max, usedFilaments[i]);
        }

        return (ToolchangePlanStage.BuildSettings(view, max + 1, UsedMask(usedFilaments, max + 1), objectViews), used);
    }

    /// <summary>
    /// 换刀设置的先行一次：有机树生成可达、支撑生效时 P2 调用——P6s 模型体积不论耗材个数都要按 U_all 构造换刀设置
    /// （<see cref="Run"/> 在 |U| &lt; 2 时不做），构造不成时原因（"不支持"，R1）并入 <paramref name="reasons"/>，同码同键已列的不重复。能构造时不做任何事。
    /// </summary>
    internal void SettingsReasons(IReadOnlyList<int> usedFilaments, List<SupportReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        try
        {
            _ = SettingsOrThrow(_view, usedFilaments, ObjectViews);
        }
        catch (PipelineFailureException e) when (e.Category == GeoErrorCategory.Unsupported)
        {
            IReadOnlyList<SupportReason> add = e.Reasons.Count > 0 ? e.Reasons : [new SupportReason("config", e.ReasonCode, string.Empty, e.Text)];
            foreach (SupportReason r in add)
            {
                if (!reasons.Contains(r))
                {
                    reasons.Add(r);
                }
            }
        }
    }

    /// <summary><see cref="ToolchangePlanStage.BuildSettings"/> 的已用耗材掩码：取预查的耗材集合本身，即调用方传入的 U_all（P2 判过的集合，冷却等按耗材键只为它们读取）。</summary>
    internal static bool[] UsedMask(IReadOnlyList<int> usedFilaments, int filamentCount)
    {
        var mask = new bool[filamentCount];
        foreach (int f in usedFilaments)
        {
            mask[f] = true;
        }

        return mask;
    }

    /// <summary>所有实例中末层层顶的最大值（与超高检查同一函数）；高度未知或无层的实例、不可打印实例（原版不建 PrintInstance）跳过。</summary>
    internal static long? HighestLastLayerTop(ObjectTable objects, long firstLayerNm, long layerNm)
    {
        long? best = null;
        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (inst.Printable
                    && inst.PlanHeightNm is long zTop
                    && SupportAndPreSliceStage.LastLayerTop(zTop, firstLayerNm, layerNm) is long t
                    && (best is null || t > best.Value))
                {
                    best = t;
                }
            }
        }

        return best;
    }
}
