using System;
using System.Collections.Generic;
using SlicerNet.Core.Validation.FileStructure;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// 流量（<c>full</c>）：X-FLOW.1。体积流量 = ΔE × π d²/4 ÷（L ÷ F），L 为三维长度；只做比较，不进入任何状态或输出数值，所以用 binary64。
/// <list type="bullet">
/// <item>警告档：流量 &gt; min(该耗材 <c>filament_max_volumetric_speed</c>, <c>hotend_flow_cap_mm3s</c>) × (1 + <c>flow_rel</c>)。</item>
/// <item>2.0 倍档（警告）：流量 &gt; <c>flow_block_ratio</c> × min(该耗材上限, 喷头上限)。卸料段内、当前耗材已知且冲压流量已知时，基准改为 min(喷头上限, max(该耗材上限,
/// <c>filament_multitool_ramming_flow</c>))
/// （原版卸料线不按耗材上限封顶〔Lix WipeTower2.cpp〕）。原为拦截；规格写明只影响挤出质量，负责人 12-15 批准降为警告（D-VAL-004 第 3、5 项：只警告，测试也不拦）。</item>
/// <item>软料卸料拦截档：卸料段内、当前耗材为软料或未知，<c>G1</c> 直线流量 &gt; 门限即拦截，一个卸料段报一条；须有配置。门限：耗材已知且冲压流量已知时
/// min(喷头上限, max(该耗材上限, <c>filament_multitool_ramming_flow</c>)) × (1 + <c>flow_rel</c>)，与硬料同式（ADR-057 4.4，负责人 11-17 批准、12-15 确认实施，D-VAL-004 第 1 项；
/// 官方 <c>TPU 90A @U1</c> 冲压流量 5、上限 3.2，原版按 5 写卸料线）；否则 <c>soft_unload_block_ratio</c> × 该耗材上限 × (1 + <c>flow_rel</c>)，不与喷头上限取较小值。</item>
/// <item>耗材上限与冲压流量只有 1 个元素时只当作耗材 1 的值（官方 2.4.1 配置块只写第一个耗材的值），其余耗材的上限未知，按 Standard 喷头上限 <c>hotend_flow_cap_mm3s</c> 判
/// （High Flow 头也取它，不按无穷大放过），冲压流量未知（D-VAL-004 第 3 项）。</item>
/// <item>X-FLOW.3（塔冲刷）：<c>u1tco_prime_flow</c> 打开时，塔冲刷段内流量 &gt; 该耗材上限 × (1 + <c>flow_rel</c>) 即拦截；原版按 ≥ 0.5 mm 的合并窗口判，本库逐条判（偏严）。</item>
/// </list>
/// 耗材未知（工具未知、逻辑号超出耗材数、<c>A0</c> 物理头无映射）时：线径取全部耗材最大值、限值取最小值、按软料处理。
/// </summary>
public sealed class FlowRule : ValidationRule
{
    private static readonly HashSet<string> HardTypes = new(StringComparer.Ordinal) { "PLA", "PETG", "PET", "PCTG" };

    private double hotendCap;
    private double rel;
    private double blockRatio;
    private double softRatio;
    private bool inUnload;
    private bool s2;
    private bool inPurge;
    private const string S2Key = "u1tco_prime_flow";
    private bool unloadReported;
    private bool feedReported;

    /// <summary>零长度残段的 |ΔE| 上限 0.00005 mm 与连续累计上限 0.0005 mm（nm）。</summary>
    private const long ResidualE = 50;
    private const long ResidualRun = 500;
    private long residualE;
    private double residualSeconds;
    private readonly Dictionary<int, long> depth = new();
    private string[] types = [];
    private double[]? rammingFlow;

    /// <summary>耗材 f 所在头装 High Flow 喷嘴（见 <see cref="HotendCap"/>）；null 或越界按 Standard。</summary>
    private bool[]? highFlow;

    // X-FLOW.2 合并段（同原版流量窗口）：塔外相邻的有长度挤出运动按次序累计，累计长度 ≥ runMin 即按"总体积 ÷ 总时间"判一次并清零。
    // 遇到非挤出运动、塔段运动、塔标记行、换刀、上限改变或文件结束即结段：余下长度 ≥ flushMin 的照判，不足的丢弃。只含 E 的运动不计入、也不结段。
    private double runMin;
    private double flushMin;

    private const double LengthSlack = 1e-6;
    private double runLen;
    private double runVol;
    private double runSec;
    private double runCap = double.NaN;
    private long runLine;
    private long runLast;
    private string runWho = string.Empty;

    public override string Id => "X-FLOW";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var r = context.Rules;
        hotendCap = Mm(r.Machine("hotend_flow_cap_mm3s").Micros);
        rel = Mm(r.Tolerance("flow_rel").Micros);
        blockRatio = Mm(r.Tolerance("flow_block_ratio").Micros);
        softRatio = Mm(r.Tolerance("soft_unload_block_ratio").Micros);
        runMin = Mm(r.Machine("flow_run_min_mm").Micros);
        flushMin = Mm(r.Machine("flow_flush_min_mm").Micros);
        ResetRun();
        inPurge = false;
        s2 = MeshRule.Listed(context.Structure.SwitchLine?.Value, S2Key)
            || (context.Config is { } c2 && c2.TryGet(S2Key, out string sv) && double.TryParse(sv.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pf) && pf > 0);
        if (context.Config is not null && context.Config.TryGet("filament_type", out string t))
        {
            types = t.Split(';');
        }

        // 卸料段的放宽只在该键为逐耗材 1 元（元素个数等于耗材数）、或只有 1 个元素（只当作耗材 1 的值，D-VAL-004 第 3 项）且可解析时生效。
        // config.ini 为槽位布局时此键不在折叠之列，元素不能按耗材号取，不放宽；缺键、不可解析或个数不符时同样保持原基准（偏严）。
        rammingFlow = null;
        var cfg = context.Config;
        highFlow = HighFlowHeads(cfg, types.Length);
        bool slotLayout = cfg is not null && string.Equals(cfg.Source, ConfigValues.IniSource, StringComparison.Ordinal) && cfg.Contains("filament_self_index");
        if (cfg is not null && !slotLayout && cfg.TryGetNumbers("filament_multitool_ramming_flow", out var rf) && rf.Length > 0 && (rf.Length == types.Length || rf.Length == 1))
        {
            rammingFlow = new double[rf.Length];
            for (int i = 0; i < rf.Length; i++)
            {
                rammingFlow[i] = Mm(rf[i].Micros);
            }
        }
    }

    private static ReadOnlySpan<byte> VolSpeedMark => "Calib_Vol_speed_Tower"u8;
    private static ReadOnlySpan<byte> CorneringMark => "Calib_Cornering"u8;

    /// <summary>
    /// 文件是最大体积速度或拐角校准件：与原版一致不拦。原版生成这两种校准件时把耗材最大体积速度抬到 200 mm³/s，切片端没有流量上限检查；
    /// 本规则在标记之后 X-FLOW.2 不判、X-FLOW.1 拦截档降为警告档。
    /// </summary>
    private bool flowCalibration;

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (!flowCalibration && line.Kind == CommandKind.None && line.HasComment
            && (line.CommentTrimmed.StartsWith(VolSpeedMark) || line.CommentTrimmed.StartsWith(CorneringMark)))
        {
            FlushRun(context);
            flowCalibration = true;
        }

        var marker = Markers.Classify(line, out _);
        if (marker is MarkerKind.TowerStart or MarkerKind.TowerEnd or MarkerKind.CpStart or MarkerKind.CpEnd or MarkerKind.CpUnload or MarkerKind.CpWipe
            || IsCpToolchange(line))
        {
            FlushRun(context); // 原版在塔起止与 CP TOOLCHANGE 各标记行（含 LOAD）结段
        }

        if (marker == MarkerKind.CpWipe)
        {
            inPurge = true;
        }
        else if (marker is MarkerKind.TowerEnd or MarkerKind.CpStart or MarkerKind.CpEnd or MarkerKind.CpUnload || IsCpToolchange(line))
        {
            inPurge = false; // 原版：其余 CP TOOLCHANGE 标记（START、UNLOAD、LOAD、END）与塔段结束都结束冲刷段
        }

        if (marker == MarkerKind.CpUnload)
        {
            inUnload = true;
            unloadReported = false;
        }
        else if (marker is MarkerKind.CpWipe or MarkerKind.TowerEnd)
        {
            inUnload = false;
        }
    }

    private static bool IsCpToolchange(GcodeLine line)
    {
        if (!line.HasComment || line.Kind != CommandKind.None)
        {
            return false;
        }

        var c = line.CommentTrimmed;
        var prefix = "CP TOOLCHANGE "u8;
        return c.Length >= prefix.Length && System.Text.Ascii.EqualsIgnoreCase(c[..prefix.Length], prefix);
    }

    public override void OnToolChange(RuleContext context, in ToolChangeEvent change)
    {
        inUnload = false;
        FlushRun(context);
    }

    public override void OnEnd(RuleContext context) => FlushRun(context);

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        var st = context.State;
        int key = st.CurrentRetractKey;
        long depthBefore = depth.TryGetValue(key, out long dv) ? dv : 0;
        depth[key] = st.Retracted;
        if (move.EDelta <= 0)
        {
            FlushRun(context);
            return;
        }

        if (move.Feed is not long feed || feed <= 0)
        {
            if (!feedReported)
            {
                feedReported = true;
                context.Report("X-FLOW.1", Severity.Block, move.Line, "X-FLOW.1.feed_unknown");
            }

            return;
        }

        double len = PathLength(move);
        if (double.IsNaN(len))
        {
            return; // 起止 XY 未知：落点由 X-BOUNDS.4 / X-STRUCTURE.4 拦截
        }

        // 零长度残段（XY 长度为 0 且 |ΔE| ≤ 0.00005 mm，坐标舍入留下的）不计流量；连续这类运动之间没有其他挤出时，
        // 跳过的 |ΔE| 累计超过 0.0005 mm，就合并成一条只含 E 的运动来算（不扣回抽深度，偏严）。
        if (len <= 0 && move.XyDisplacement && move.EDelta <= ResidualE)
        {
            residualE += move.EDelta;
            residualSeconds += Mm(move.EDelta) / (Mm(feed) / 60.0);
            if (residualE <= ResidualRun)
            {
                return;
            }

            long chain = residualE;
            double chainSeconds = residualSeconds;
            residualE = 0;
            residualSeconds = 0;
            Judge(context, move, chain, chainSeconds, inChain: true);
            return;
        }

        residualE = 0;
        residualSeconds = 0;

        // 路径长度为 0（只含 E，或原地）时按 E 的进给计时：t = ΔE ÷ (F / 60)；回填（不超过此前回抽深度的部分）只是把回抽的料推回，
        // 不经过喷嘴，只计超出部分（与 X-RETRACT.3 的"超出量"同口径：原版每层的 G1 E1.5 F1800 回填不应计为 72 mm³/s）。
        long pushed = move.EDelta;
        if (len <= 0)
        {
            pushed = move.EDelta - depthBefore;
            if (pushed <= 0)
            {
                return;
            }
        }

        double seconds = len > 0 ? len / (Mm(feed) / 60.0) : Mm(move.EDelta) / (Mm(feed) / 60.0);
        Judge(context, move, pushed, seconds, inChain: false);
        // 起打前预挤区段按塔内处理（对齐原版：预挤卸料与塔上卸料同一量，豁免与上限相同；X-FLOW.1 照判）。
        if (len > 0 && !st.InTower && !Sections.InPriming(context, move.Line))
        {
            Accumulate(context, move, pushed, seconds, len);
        }
        else if (len > 0)
        {
            FlushRun(context);
        }
    }

    /// <summary>
    /// X-FLOW.2（拦截【安全】，两种模式）：塔外合并段的体积流量 &gt; min(该耗材上限, 喷头上限) × (1 + <c>flow_rel</c>)。
    /// 原版对 ≥ 0.5 mm 的合并段按上限 × 1.05 阻断、塔内只警告；我方另与喷头上限取较小值（偏严）。
    /// 耗材未知时上限取全部耗材的最小值（同 <see cref="TryResolve"/>）。没有线径数据时不判。
    /// </summary>
    private void Accumulate(RuleContext context, in MoveEvent move, long pushed, double seconds, double len)
    {
        int? n = KnownFilament(context);
        if (!TryResolve(context, n, out double d, out double? limit, out _))
        {
            ResetRun();
            return;
        }

        double cap = limit is double l ? Math.Min(HotendCap(n), l) : hotendCap;
        if (runLen > 0 && cap != runCap)
        {
            FlushRun(context);
        }

        if (runLen == 0)
        {
            runLine = move.Line;
            runCap = cap;
        }

        runLen += len;
        runVol += Mm(pushed) * (Math.PI * d * d / 4);
        runSec += seconds;
        runLast = move.Line;
        runWho = n is int f ? "T" + f.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown filament";
        if (runLen + LengthSlack >= runMin)
        {
            JudgeRun(context);
        }
    }

    /// <summary>结段：余下长度 ≥ <c>flow_flush_min_mm</c> 的照判（原版 flush 时 ≥ 0.1 mm 即判），不足的丢弃。</summary>
    private void FlushRun(RuleContext context)
    {
        if (runLen > 0 && runLen + LengthSlack >= flushMin)
        {
            JudgeRun(context);
        }

        ResetRun();
    }

    private void JudgeRun(RuleContext context)
    {
        double flow = runVol / runSec;
        if (!flowCalibration && flow > runCap * (1 + rel))
        {
            // 警告：原版只按耗材上限限速，不知道热端能力，也不查；超流量的后果是欠挤、打滑，属打印质量。
            // 不另留 2 倍档：窗口平均流量 > 2 倍上限时窗口内必有单条 > 2 倍，X-FLOW.1 的 2 倍档已报（D-VAL-004 起也只警告）。
            context.Report("X-FLOW.2", Severity.Warn, runLast, "X-FLOW.2", ("start", runLine.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("length", Text($"{runLen:0.00}")), ("flow", Text($"{flow:0.00}")), ("max", Text($"{runCap * (1 + rel):0.00}")), ("who", runWho));
        }

        ResetRun();
    }

    private void ResetRun()
    {
        runLen = 0;
        runVol = 0;
        runSec = 0;
        runCap = double.NaN;
    }

    private void Judge(RuleContext context, in MoveEvent move, long pushed, double seconds, bool inChain)
    {
        int? n = KnownFilament(context);
        if (!TryResolve(context, n, out double d, out double? limit, out bool soft))
        {
            return; // 没有线径数据（无配置）：无从计算流量
        }

        string who = (n is int f ? "T" + f.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown filament") + (inChain ? ", zero-length remnants accumulated" : string.Empty);
        double flow = Mm(pushed) * (Math.PI * d * d / 4) / seconds;
        double cap = limit is double l ? Math.Min(HotendCap(n), l) : hotendCap;
        double blockCap = cap;
        double? ramming = RammingFlow(n);
        if (inUnload && !soft && limit is double ul && ramming is double rfu)
        {
            blockCap = Math.Min(HotendCap(n), Math.Max(ul, rfu));
        }

        if (!(flowCalibration && !inUnload) && flow > blockRatio * blockCap)
        {
            // 2 倍档只警告（D-VAL-004 第 3、5 项，负责人 12-15：只警告，测试也不拦）。
            context.Report("X-FLOW.1", Severity.Warn, move.Line, "X-FLOW.1.block", ("flow", Text($"{flow:0.00}")), ("ratio", Text($"{blockRatio:0.0}")), ("max", Text($"{blockCap:0.00}")), ("who", who));
        }
        else if (context.Mode == ValidationMode.Full && flow > cap * (1 + rel))
        {
            context.Report("X-FLOW.1", Severity.Warn, move.Line, "X-FLOW.1.warn", ("flow", Text($"{flow:0.00}")), ("max", Text($"{cap * (1 + rel):0.00}")), ("who", who));
        }

        if (s2 && inPurge && limit is double pl && flow > pl * (1 + rel))
        {
            context.Report("X-FLOW.3", Severity.Block, move.Line, "X-FLOW.3", ("flow", Text($"{flow:0.00}")), ("max", Text($"{pl * (1 + rel):0.00}")), ("who", who));
        }

        // 该耗材上限未知（配置只写了耗材 1 的值）时，软料卸料按已知上限中最小的判，与改动前同口径、不放过软料卸料。
        if (inUnload && !unloadReported && soft && (limit ?? KnownMinLimit(context)) is double unloadLimit && context.Config is not null)
        {
            SoftUnload(context, move, flow, unloadLimit, n);
        }
    }

    /// <summary>
    /// 喷头流量上限：耗材已知且所在头为 High Flow 时不另取 <c>hotend_flow_cap_mm3s</c>（该值为 Standard 热端的公开上限），
    /// 只按该耗材的 <c>filament_max_volumetric_speed</c>（配置块里已是 High Flow 列的值）判，同原版校验器只比耗材上限。其余（Standard、耗材未知）取较小值。
    /// </summary>
    private double HotendCap(int? filament) =>
        filament is int f && highFlow is { } hf && f >= 0 && f < hf.Length && hf[f] ? double.PositiveInfinity : hotendCap;

    private static bool[]? HighFlowHeads(ConfigValues? cfg, int filaments)
    {
        if (cfg is null || filaments <= 0 || !cfg.TryGet("filament_map", out string mapText) || !cfg.TryGet("nozzle_volume_type", out string typeText))
        {
            return null;
        }

        string[] map = mapText.Split(',');
        string[] typesOfHeads = typeText.Split(',');
        if (map.Length != filaments)
        {
            return null;
        }

        var result = new bool[filaments];
        for (int f = 0; f < filaments; f++)
        {
            if (!int.TryParse(map[f].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int head) || head < 1)
            {
                continue;
            }

            string t = typesOfHeads.Length == 1 ? typesOfHeads[0] : head - 1 < typesOfHeads.Length ? typesOfHeads[head - 1] : string.Empty;
            result[f] = string.Equals(t.Trim().Trim('"'), "High Flow", StringComparison.Ordinal);
        }

        return result;
    }

    private bool TryResolve(RuleContext context, int? known, out double d, out double? limit, out bool soft)
    {
        var limits = context.Limits;
        d = 0;
        limit = null;
        soft = true;
        if (limits.FilamentDiameter is not { Length: > 0 } dia)
        {
            return false;
        }

        var mv = limits.FilamentMaxVolumetricSpeed;
        if (known is int f && f < dia.Length)
        {
            d = Mm(dia[f].Micros);
            limit = mv is not null && f < mv.Length ? Mm(mv[f].Micros) : null;
            soft = IsSoft(f);
            return true;
        }

        foreach (var x in dia)
        {
            d = Math.Max(d, Mm(x.Micros));
        }

        if (mv is { Length: > 0 })
        {
            double min = double.MaxValue;
            foreach (var x in mv)
            {
                min = Math.Min(min, Mm(x.Micros));
            }

            limit = min;
        }

        return true;
    }

    private static double? KnownMinLimit(RuleContext context)
    {
        if (context.Limits.FilamentMaxVolumetricSpeed is not { Length: > 0 } mv)
        {
            return null;
        }

        double min = double.MaxValue;
        foreach (var x in mv)
        {
            min = Math.Min(min, Mm(x.Micros));
        }

        return min;
    }

    private void SoftUnload(RuleContext context, in MoveEvent move, double flow, double limit, int? known)
    {
        // 冲压流量已知：与硬料同式 min(喷头上限, max(耗材上限, 冲压流量))，倍数 1.0（ADR-057 4.4；D-VAL-004 第 1 项）。原版按冲压流量写软料卸料线。
        double ratio = softRatio;
        double basis = limit;
        if (RammingFlow(known) is double r)
        {
            ratio = 1.0;
            basis = Math.Min(HotendCap(known), Math.Max(limit, r));
        }

        double threshold = ratio * basis * (1 + rel);
        if (flow > threshold)
        {
            unloadReported = true;
            context.Report("X-FLOW.1", Severity.Block, move.Line, "X-FLOW.1.soft_unload", ("flow", Text($"{flow:0.00}")), ("ratio", Text($"{ratio:0.0}")), ("max", Text($"{basis:0.00}")), ("tolerance", Text($"{rel:0.00}")), ("who", known is int k ? "T" + k.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown filament"));
        }
    }

    /// <summary>耗材 <paramref name="filament"/> 的冲压流量（mm³/s）：逐耗材向量取该号；只有 1 个元素时只对耗材 1（号 0）有效（D-VAL-004 第 3 项）；其余为 null。</summary>
    private double? RammingFlow(int? filament) =>
        filament is int f && f >= 0 && rammingFlow is { } rf && (rf.Length == types.Length ? f < rf.Length : f == 0) ? rf[f] : null;

    /// <summary>
    /// 运动的路径长度（mm）：直线为三维长度；可确定的圆弧取弧长（与原版写出时 dE = e_per_mm × 弧长一致），角行程照 U1 固件 planArc
    /// （atan2 求角、逆时针取 [0, 2π)、顺时针减 2π，终点等于起点为整圈），有 Z 变化时与 Z 合成斜长；起止 XY 未知返回 NaN，只含 E 返回 0。
    /// </summary>
    private static double PathLength(in MoveEvent move)
    {
        if (move.Start.X is not long x0 || move.Start.Y is not long y0 || move.End.X is not long x1 || move.End.Y is not long y1)
        {
            return move.XyDisplacement ? double.NaN : 0;
        }

        double dz = move.Start.Z is long z0 && move.End.Z is long z1 ? Mm(z1 - z0) : 0;
        double dx = Mm(x1 - x0);
        double dy = Mm(y1 - y0);
        double chord = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        if (move.Arc is { Status: ArcStatus.Determinable } arc && (arc.I != 0 || arc.J != 0))
        {
            return ArcLength(arc, dx, dy, dz);
        }

        return chord;
    }

    /// <summary>圆弧长（mm）：圆心 = 起点 + (I, J)，角行程同固件 planArc（见 <see cref="PathLength"/>）。</summary>
    internal static double ArcLength(ArcGeometry arc, double dx, double dy, double dz)
    {
        double rp = -Mm(arc.I);
        double rq = -Mm(arc.J);
        double ta = dx + rp; // 终点相对圆心
        double tb = dy + rq;
        double travel = Math.Atan2((rp * tb) - (rq * ta), (rp * ta) + (rq * tb));
        if (travel < 0)
        {
            travel += 2 * Math.PI;
        }

        if (arc.Clockwise)
        {
            travel -= 2 * Math.PI;
        }

        if (travel == 0 && dx == 0 && dy == 0)
        {
            travel = 2 * Math.PI;
        }

        double flat = Math.Sqrt((rp * rp) + (rq * rq)) * Math.Abs(travel);
        return dz != 0 ? Math.Sqrt((flat * flat) + (dz * dz)) : flat;
    }

    // 当前耗材：当前工具为逻辑号且在配置的耗材数之内；A0 物理号、工具未知、逻辑号越界都为 null（耗材未知）。
    private int? KnownFilament(RuleContext context)
    {
        if (context.State.Tool is not ToolSelection tool || tool.Physical || tool.Number < 0)
        {
            return null;
        }

        return types.Length == 0 || tool.Number < types.Length ? tool.Number : null;
    }

    private bool IsSoft(int f) => f >= types.Length || !HardTypes.Contains(types[f].Trim().Trim('"').Trim().ToUpperInvariant());

    private static string Text(FormattableString s) => s.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static double Mm(long micros) => micros / (double)GcodeNumber.Scale;
}
