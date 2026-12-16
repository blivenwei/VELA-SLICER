using System;
using System.Collections.Generic;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// V-A.9【安全】：喷嘴低于已打印件。占用格网：XY 按 <c>cell_mm</c> 分格，挤出运动沿路径每隔 <c>sample_mm</c> 取样，取样点所在格记"已打印顶高"
/// （该格最大挤出 Z，Z 沿直线插值）。整数运算，格网坐标限于 |v| ≤ 2³¹ nm，超出时按 (c) 处理（越界另由 X-BOUNDS 拦截）；收尾区（最后一个 <c>PRINT_END</c> 之后）不查。
/// (a) 起点与终点 XY 都已知的运动：路径取样点所在格的顶高 &gt; 路径最低 Z + <c>collision_mm</c> → 拦截；(b) 纯 Z 下降是 (a) 的零长度路径；
/// (c) 起点或终点 XY（或 Z）未知、给出了 X/Y/Z 的运动（H_max &gt; 0 时）：已知的起止物理 Z 最小值 &lt; H_max − 容差 → 拦截。两端 Z 都未知时，
/// Z 只因 <c>rules.commands.z_preserving</c> 中的宏而未知不触发（其后的换刀由 V-A.2 拦截），因其他原因（G28、会移动的宏、M600、未知命令、G92 / 偏移等）未知 → 拦截。
/// (d) 已有打印件时执行会移动而路径无法检查的命令即拦截；按 U1 固件建模的暂停（<c>commands.firmware_pause</c>）在暂停前 Z 已知、上抬后不低于 H_max 时不拦。
/// 圆弧：可确定时按包围盒（<see cref="BoundsRule.TryArcBox"/>）覆盖的全部格检查与记录（偏保守）；固件拒绝的圆弧不查（X-STRUCTURE.9）。
/// (g) 本层下沉（斜接缝）：顶高分"本层之前"与"本层"两张表；本层的格只对挤出运动与纯 Z 下降放宽：本层 <c>;HEIGHT:</c> 有效时（按 H_eff 封顶），
/// 路径最低 Z ≥ 该格本层顶高 − 层高 − 容差即不判（喷嘴至多压入本层刚挤出的线一个层高，原版斜接缝即如此）。
/// (h) 斜坡起点：空驶、零 E 段按 (a) 命中、但按 (g) 不命中时先暂存；其后第一条带 XY 的挤出运动若是斜坡挤出（终点 Z 高于起点且升幅不超过层高）即撤销，否则照 (a) 报出。
/// 其间首尾相接、Z 不降、累计升幅不超过层高的零 E 段不了结（条数不限，0.5r；此前至多一条）。
/// 只限斜坡起点〔Lix GCode.cpp：原版空驶到斜坡起点时斜线降到起点 Z，起点前的短段写 E0〕。
/// (i) 空驶净空（V-GAP）：另一张按原版对齐的顶高表，ΔE ≤ 0 的运动按喷嘴周围半径与 0.01 mm 判定，见 <see cref="ClearanceGrid"/>；任一命中即拦截。
/// 斜坡起点豁免（把 (h) 延伸到 (i)；已知差异，比原版 validator 松）：直线非挤出运动按 (i) 命中、而按"格顶高 ≤ 取样点 Z + H_eff + collision_mm"复查不命中的，作 (h) 的候选暂存。
/// (j) Z 抗锯齿层内 Z（只在原版界内接受）：配置开了 Z 抗锯齿（<see cref="JobLimits.ZaaMinZNm"/>）、本层 <c>;Z:</c>（Z_top）与 H_eff 有效、
/// 运动是起止 Z 都已知的直线、最低 Z ≥ max(Z_top − H_eff + <c>zaa_min_z</c>, 0.1 mm) 时，本层格顶高 ≤ Z_top + <c>zaa_min_z</c> + 容差即不判，
/// (i) 按"格顶高 ≤ 取样点 Z + (Z_top + <c>zaa_min_z</c> − 最低 Z) + 容差"复查〔Lix 3bd21e04 GCode.cpp：轮廓路径之后的空驶、擦嘴照原版从轮廓 Z 出发，原版无层内碰撞检查〕。
/// 换层后本层尚无挤出时，本层之前的格按上一层的 Z_top 与 H_eff 同样判定。任一条件读不出照严。
/// (k) 混色子层段（按原版对齐，已知差异；原版 GCode.cpp：开子层时每个分量先打本层名义块，再懒降 Z 到子层 Z 打子层段，旁边是本层名义 Z 刚打的线）。
/// 只在配置 <c>enable_mixed_color_sublayer</c> 为单个 1 且 <c>filament_is_mixed</c> 含 1（<see cref="JobLimits.MixedSublayer"/>），
/// 或开 Local-Z / 有 Z 渐变行（<see cref="JobLimits.LocalZSublayer"/>，照原版）时启用，否则不进本条的任何分支。Local-Z 另认原版标签外的子层段区
/// （<c>; local-z phase-b path passes begin</c> 到 <c>end</c>，换层即止）。层顶 Z_L 取本层 <c>;Z:</c>（同层不一致即读不出），层高 H_L = Z_L − 上一层 <c>;Z:</c>
/// （按 H_eff 封顶），子层带为 Z_L − H_L &lt; Z &lt; Z_L。复查：本层顶高 ≤ Z_L + 容差的格不算命中，本层之前的格照判。
/// <list type="bullet">
/// <item>子层段：物体标签内，带内 Z 上一条起止 Z 相同、带 XY 的挤出开段（段 Z）。段内只收：段 Z 上的平挤出；纯 E 与只改 F 的行；
/// <c>;WIPE_START</c> 到 <c>;WIPE_END</c> 之间、段 Z 上 E ≤ 0 的直线（擦嘴）；标记外段 Z 上 E = 0 的直线（段内空驶）；抬升链。
/// 塔段（<c>; CP TOOLCHANGE START</c> … <c>END</c> 或 <c>; WIPE_TOWER_START</c> … <c>END</c>）内带内 Z 上的平直线同样开段（照原版：子层换刀在子层 Z 进塔）。</item>
/// <item>出段序列（照原版）：段离开开段的范围或换层之后只再收：段 Z 上的纯 E、只改 F；标签外、抬升之前的一次擦嘴
/// （E &lt; 0、不超过 <c>wipe_distance</c>）；抬升链。其余运动、换刀、换层两次即闭段。</item>
/// <item>抬升链：从链端 Z 起、E = 0、终点更高的直线；纯 Z 一次须升到 Z_L + 容差以上；带 XY 的可分段（原版螺旋抬升），整条链低于 Z_L 那一截的
/// XY 长度累计不超过 (Z_L − 段 Z) ÷ tan θ + 容差（θ 按当前物理头取 <c>travel_slope</c>）。</item>
/// <item>段首：开段之前、带内 Z 上不带 XY 的运动的命中复查不命中时，在 (h) 了结候选的同一时机了结：其后第一条带 XY 的运动是同 Z 的平挤出、开段成立、且没有其他 (h) 候选时撤销；
/// 其后第一条不是只改 E / F 的运动是同 Z 起、终点不低于 Z_L 的纯 Z 抬升（原地下探，原版 <c>travel_to_z</c> 向下也原地）时同样撤销；否则当场补报或转入 (h) 候选。带 XY 的空驶从不暂存。</item>
/// </list>
/// 无物体标签的文件（<c>exclude_object</c> 为单个 0、全文没有 EXCLUDE_OBJECT 行）塔段外、段区外即可开段（见 <see cref="noLabels"/>）。层标记缺失或不可解析时不放宽。
/// </summary>
public sealed class CollisionRule : ValidationRule
{
    private const long GridLimit = 1L << 31;

    /// <summary>本层之前的已打印顶高（(g)）。</summary>
    private CellMap<long> top = null!;

    /// <summary>本层（自最近一个 ;LAYER_CHANGE 起）的已打印顶高（(g)）。</summary>
    private CellMap<long> cur = null!;
    private int curLayer;
    private long? layerHeight;

    /// <summary>本条运动可按 (g) 放宽（挤出运动或纯 Z 下降）。</summary>
    private bool relaxable;

    /// <summary>(k) 复查时的本层层顶 Z_L：本层顶高 ≤ Z_L + 容差的格不算命中。</summary>
    private long? subTop;

    /// <summary>(h) 暂存的斜坡起点候选：(行号, 写法, 最低 Z, 所经格顶高)。</summary>
    private readonly List<(long Line, string What, long MinZ, long Top)> pendingScarf = [];
    // (h)：本组候选已放过的暂不了结直线段链（D-VAL-004 第 8 节，0.5r）：链尾终点 Z（null 为尚未放过）与链起点（候选最低 Z）。
    private long? scarfChainZ;
    private long scarfChainBase;

    /// <summary>(k) 本层、上一层、上上层的 <c>;Z:</c>（不一致即 null）与已见 <c>;LAYER_CHANGE</c> 个数。</summary>
    private long? layerZ;
    private bool layerZSeen;
    private long? prevLayerZ;
    private int layerMarks;

    /// <summary>(k) 是否启用（配置开子层且有混色槽，或开 Local-Z / 有 Z 渐变行）。</summary>
    private bool kOn;

    /// <summary>(k) Local-Z 扩展：配置开 Local-Z 或有 Z 渐变行（<see cref="JobLimits.LocalZSublayer"/>）；在原版子层段区（<c>; local-z phase-b path passes begin</c> 到 <c>end</c>）内。</summary>
    private bool lzOn;
    private bool inPassBlock;

    /// <summary>
    /// (k) 文件没有物体标签（配置 <c>exclude_object</c> 为单个 0，且全文没有 <c>EXCLUDE_OBJECT_DEFINE</c> / <c>START</c> / <c>END</c>）：原版此时子层段同样写出、只是不在标签内
    /// 〔Lix 3bd21e04 GCode.cpp 只在 exclude_object 时写标签〕，塔段外即可开段（照原版对齐）。
    /// </summary>
    private bool noLabels;

    /// <summary>
    /// (k) 在塔段内：塔换刀块（<c>; CP TOOLCHANGE START</c> 到 <c>END</c>）或塔收尾块（<c>; WIPE_TOWER_START</c> 到 <c>; WIPE_TOWER_END</c>），换层即止；
    /// 原版子层换刀在子层 Z 进塔，其后本层塔外壳也在该 Z。
    /// </summary>
    private bool InTowerBlock => inCp || inWt;
    private bool inCp;
    private bool inWt;

    private enum RunScope : byte
    {
        Object,
        PassBlock,
        NoLabels,
        Tower,
    }

    private RunScope runScope;

    private bool inRun;
    private bool tail;
    private bool noXy;

    /// <summary>(k) 本条段内运动的最低 Z（复查只认这一 Z）与复查用的层顶。</summary>
    private long moveLow;
    private long moveTop;

    private bool exiting;

    /// <summary>(k) 抬升链：当前链端 Z（未抬升时为段 Z）与链上低于层顶那一截已走的水平长度（nm）。</summary>
    private long chainZ;
    private double chainLow;

    /// <summary>(k) 在 <c>;WIPE_START</c> 与 <c>;WIPE_END</c> 之间（换层、换刀、开段闭段时清除）；嵌套的 START 使其后到 END 为止都不算擦嘴。</summary>
    private bool inWipe;
    private bool wipeBroken;

    /// <summary>(k) 擦嘴段序号（每个 <c>;WIPE_START</c> 加一）与段内最后一条挤出之后已用的擦嘴段（−1 为未用）：出段序列只认一次擦嘴。</summary>
    private int wipeSeq;
    private int runWipeSeq;

    /// <summary>(k) 本次擦嘴已走的 XY 长度。</summary>
    private double wipeLen;

    /// <summary>(k) 单次擦嘴长度上限：各头 <c>wipe_distance</c> 的最大值；读不出为 null（不认擦嘴）。</summary>
    private long? wipeCap;

    /// <summary>(k) 斜线抬升坡度：各头 <c>travel_slope</c> 的 tan，按物理头取；缺键为原版缺省 3°，读不出为 null，超出原版范围 [1°, 90°] 的头为 NaN（不认斜线抬升）。</summary>
    private double[]? slopeTan;

    /// <summary>(k) 当前子层段的 Z、本层 <c>;Z:</c>、所在层与物体。</summary>
    private long? runZ;
    private long runTop;
    private int runLayer;
    private string? runObject;
    private int clearLayer;

    /// <summary>(k) 段首暂存的命中（按出现顺序；了结不成立时照原路径处理）与暂存所在层。</summary>
    private readonly List<Held> held = [];
    private int heldLayer;

    private enum HeldKind : byte
    {
        Report,
        Scarf,
        Reach,
    }

    private readonly record struct Held(HeldKind Kind, long Line, string What, long Z, long Top, long X, long Y);
    private ClearanceGrid clearance = null!;
    private long cell;
    private long sample;
    private long tol;
    private bool ended;

    /// <summary>(j)：配置的 <c>zaa_min_z</c>；未开 Z 抗锯齿为 null。</summary>
    private long? zaaMinZ;

    private long? zaaCap;

    private long? zaaPrevCap;

    /// <summary>(j)：最近一次读到的层顶 <c>;Z:</c>；换层时与 H_eff 一起留作上一层的窗口。</summary>
    private long? zTopSeen;
    private long? prevZTop;
    private long? prevLayerHeight;

    private bool curExtruded;

    /// <summary>(j) 的最低 Z 下限 0.1 mm（原版 "very low z"）。</summary>
    private const long ZaaFloorNm = 100_000;

    /// <summary>本条运动之前的 H_max 与"不确定"（不确定指此前出现过 Z 未知的挤出，不含本条）。</summary>
    private long hmaxBefore;
    private bool uncertainBefore;

    /// <summary>(c) 首层下探：至今的挤出都在第一个 <c>;LAYER_CHANGE</c> 之前（起始模板的起始线），本条运动之前尚无层内挤出。</summary>
    private bool startOnly;

    /// <summary>(c) 首层下探的下限：配置块 <c>initial_layer_print_height</c>；读不到为 null（不放行）。</summary>
    private long? firstLayerNm;

    public override string Id => "V-A.9";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        pendingScarf.Clear();
        scarfChainZ = null;
        held.Clear();
        runZ = null;
        runObject = null;
        inRun = tail = noXy = inWipe = wipeBroken = exiting = false;
        wipeLen = 0;
        wipeSeq = 0;
        runWipeSeq = -1;
        layerZ = prevLayerZ = null;
        layerZSeen = false;
        layerMarks = 0;
        clearLayer = 0;
        startOnly = true;
        firstLayerNm = context.Config is { } fc && fc.TryGetNumbers("initial_layer_print_height", out GcodeNumber[] ilh) && ilh.Length == 1 && ilh[0].Micros > 0
            ? ilh[0].Micros : null;
        lzOn = context.Limits.LocalZSublayer;
        kOn = context.Limits.MixedSublayer || lzOn;
        inPassBlock = inCp = inWt = false;
        noLabels = kOn && context.Structure.DefinedObjects.Count == 0 && context.Structure.ObjectSections.Count == 0 && context.Structure.UnbalancedObjectMarkers == 0
            && context.Config is { } nc && nc.TryGetNumbers("exclude_object", out GcodeNumber[] ex) && ex.Length == 1 && ex[0].Micros == 0;
        wipeCap = null;
        slopeTan = null;
        if (kOn && context.Config is { } kc)
        {
            // 擦嘴长度不超过 wipe_distance〔Lix 3bd21e04 GCode.cpp〕；斜线抬升到层顶之前的水平长度 Δz ÷ tan θ〔GCodeWriter.cpp〕。
            if (kc.TryGetNumbers("wipe_distance", out GcodeNumber[] wd) && wd.Length > 0)
            {
                long wmax = long.MinValue;
                foreach (GcodeNumber v in wd)
                {
                    wmax = Math.Max(wmax, v.Micros);
                }

                wipeCap = wmax;
            }

            // travel_slope 缺键时用原版缺省 3°〔Extruder.cpp〕；原版范围 1°–90°〔PrintConfig.cpp〕，超出即该头不认斜线抬升。
            if (!kc.Contains("travel_slope"))
            {
                slopeTan = [Math.Tan(3.0 * Math.PI / 180.0)];
            }
            else if (kc.TryGetNumbers("travel_slope", out GcodeNumber[] ts) && ts.Length > 0)
            {
                slopeTan = new double[ts.Length];
                for (int i = 0; i < ts.Length; i++)
                {
                    double deg = ts[i].Micros / 1e6;
                    slopeTan[i] = deg >= 1.0 && deg < 90.0 ? Math.Tan(deg * Math.PI / 180.0) : deg == 90.0 ? double.PositiveInfinity : double.NaN;
                }
            }
        }
        cell = context.Rules.Machine("cell_mm").Micros;
        sample = context.Rules.Machine("sample_mm").Micros;
        tol = context.Rules.Tolerance("collision_mm").Micros;
        zaaMinZ = context.Limits.ZaaMinZNm;
        zaaCap = zaaPrevCap = zTopSeen = prevZTop = prevLayerHeight = null;
        curExtruded = false;
        if (cell <= 0 || sample <= 0)
        {
            throw new Data.ValRulesFormatException("machine.cell_mm and machine.sample_mm must be positive");
        }

        var area = context.Limits.PrintableArea;
        top = new CellMap<long>(area.MinX, area.MinY, area.MaxX, area.MaxY, cell);
        cur = new CellMap<long>(area.MinX, area.MinY, area.MaxX, area.MaxY, cell);
        var m = context.Rules;
        long reachCell = m.Machine("reach_cell_mm").Micros;
        if (reachCell <= 1)
        {
            throw new Data.ValRulesFormatException("machine.reach_cell_mm must be positive");
        }

        clearance = new ClearanceGrid(area, reachCell, m.Machine("reach_origin_mm").Micros, m.Machine("reach_radius_mm").Micros, m.Tolerance("contact_mm").Micros) { TrackLayers = kOn };
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        Marks(line);
        // 收尾区从最后一个 PRINT_END 起算：提前写一个 PRINT_END 不能让其后的运动逃过本条。
        if (!line.IsMalformed && line.IsExtended("PRINT_END") && line.LineNumber == context.Structure.LastPrintEndLine)
        {
            ended = true;
        }

        // (d)（偏严）：已有打印件（H_max > 0 或不确定）、尚未进入收尾区时执行会移动、而路径无法检查的命令
        // （G28、清洁 / 停放 / 调平等宏），喷头可能扫过已打印件。原版 272 份与我方上机件的逐层区内只有起挤宏一种，代价 0。
        // 不依赖 ;LAYER_CHANGE：只要已有打印件、尚未进入收尾区即查。原版 272 份与 t7mix-v3 在开打区首次挤出之后没有这类命令，代价 0。
        // 按 U1 固件建模的暂停（M600，照原版对齐）：暂停前 Z 已知、H_max 确定、
        // 暂停前 Z 不低于 H_max − 容差时，固件先抬 Z 再停放、RESUME 沿 XYZ 斜线回原位，全程不低于暂停前 Z，路径在已打印件之上，不拦。
        if (!ended && !uncertainBefore && context.Interpreter.IsFirmwarePause(line) && PauseClear(context, hmaxBefore))
        {
            return;
        }

        // 只做水平移动的宏（commands.level_moving）：执行前物理 Z 不低于
        // H_max + tc_clear_min_mm 时喷嘴高于全部已打印件，水平路径碰不到，不拦；Z 未知、H_max 不确定或低于门限照拦。
        if (!ended && !uncertainBefore && context.Interpreter.IsLevelMove(line) && context.State.Z!.Value >= hmaxBefore + context.Rules.Machine("tc_clear_min_mm").Micros)
        {
            return;
        }

        // 只回零 X / Y 的 G28：U1 固件对它只做水平移动、Z 只会向上（Interpreter.IsXyHoming 注释的固件出处），
        // 与只做水平移动的宏同一口径：执行前 Z ≥ H_max + tc_clear_min_mm 时放行；Z 未知、H_max 不确定、低于门限照拦；带 Z 的回零与不带轴的 G28 照拦。
        if (!ended && !uncertainBefore && context.Interpreter.IsXyHoming(line) && context.State.Z!.Value >= hmaxBefore + context.Rules.Machine("tc_clear_min_mm").Micros)
        {
            return;
        }

        if (!ended && (hmaxBefore > 0 || uncertainBefore) && context.Interpreter.IsUncheckedMotion(line))
        {
            string command = line.Kind == CommandKind.Extended ? line.CommandName : line.Letter + RuleText.Int(line.Code);
            if (uncertainBefore)
            {
                context.Report("V-A.9", Severity.Block, line.LineNumber, "V-A.9.d_hmax_unknown", ("command", command));
            }
            else
            {
                context.Report("V-A.9", Severity.Block, line.LineNumber, "V-A.9.d", ("hmax", RuleText.Mm(hmaxBefore)), ("command", command));
            }
        }
    }

    /// <summary>
    /// 固件暂停全程在已打印件之上：〔u1-klipper lava/fluidd.cfg INNER_PAUSE：Z &lt; 上限 − 5 时抬 5，Z &lt; 上限时抬到上限，否则不抬，再停放〕
    /// 停放高度不低于暂停前 Z；RESUME 不带 XY_FIRST，<c>RESTORE_GCODE_STATE MOVE=1</c> 沿 XYZ 斜线回到保存的位置〔fluidd.cfg；klippy/gcode_move.py〕，
    /// 斜线上的高度在停放高度与暂停前 Z 之间。所以只要暂停前 Z ≥ H_max − 容差（同 (c) 的口径）；只看上抬后的高度不够，回程会从低处斜穿已打印件。
    /// Z 取物理 Z（暂停前已知，<see cref="Interpreter.IsFirmwarePause"/>）；固件比较的是 G-code 位置，两者只差 G92 / 偏移（U1 产物无）。
    /// </summary>
    private bool PauseClear(RuleContext context, long hmax) => context.State.Z!.Value >= hmax - tol;

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        try
        {
            Run(context, move);

            // (i) 在 (a)–(h) 之后：(h) 先了结此前暂存的斜坡起点候选，本条的 (i) 候选再入暂存，由其后的运动了结。
            Check(context, move);
            Reach(context, move);
        }
        finally
        {
            hmaxBefore = context.State.Hmax ?? 0;
            uncertainBefore = context.State.HmaxUncertain;
            if (move.IsExtrusion && layerMarks > 0)
            {
                startOnly = false;
            }
        }
    }

    private void Check(RuleContext context, in MoveEvent move)
    {
        // 不写 X/Y/Z 的圆弧（如整圆 G2 I5 J0 E1）照样沿圆周运动：固件执行的圆弧不看 AxesGiven，照样检查与记录。
        if (ended || move.Arc is { Status: ArcStatus.Rejected })
        {
            return;
        }

        // 换层记账也在不带 X / Y / Z 的行上做：照原版出口次序，;LAYER_CHANGE 之后第一条常是原地回抽（GCode::retract 先回抽再擦嘴），
        // (i) 查它的落点时 (j) 须已按上一层取上限。
        if (context.State.Layer != curLayer && !tail)
        {
            FlushScarf(context);

            // 换层：本层的顶高并入"本层之前"。
            foreach (KeyValuePair<long, long> kv in cur.Entries())
            {
                ref long t = ref top.GetValueRefOrAddDefault(kv.Key, out bool exists);
                if (!exists || kv.Value > t)
                {
                    t = kv.Value;
                }
            }

            cur.Clear();
            curLayer = context.State.Layer;
            prevZTop = zTopSeen;
            prevLayerHeight = layerHeight;
            curExtruded = false;
        }

        if (!move.AxesGiven && move.Arc is null)
        {
            return;
        }

        // 尚无 ;LAYER_CHANGE 时不放宽；层高按 H_eff = min(;HEIGHT:, max_layer_height, 0.75 × 喷嘴直径) 封顶，取不到喷嘴直径不放宽（标记写大不能绕过）。
        layerHeight = curLayer > 0 && context.State.LayerHeight is long marked ? TowerAirRule.HEff(context, marked) : null;
        zTopSeen = context.State.LayerZ;
        var a = move.Start;
        var b = move.End;
        relaxable = move.IsExtrusion || (move.Arc is null && a.X == b.X && a.Y == b.Y);
        bool xyKnown = a.X is long x0 && a.Y is long y0 && b.X is long x1 && b.Y is long y1
            && InGrid(x0) && InGrid(y0) && InGrid(x1) && InGrid(y1)
            && (move.Arc is null || move.Arc.Value.Status == ArcStatus.Determinable);
        if (!xyKnown)
        {
            CheckUnknown(context, move);
            return;
        }

        long sx = a.X!.Value, sy = a.Y!.Value, ex = b.X!.Value, ey = b.Y!.Value;
        long? known = MinKnown(a.Z, b.Z);
        if (known is not long minZ)
        {
            // XY 已知而起止 Z 都未知：按 (c) 的 Z 未知口径（v0.2a）。
            CheckZUnknownCause(context, move);
            return;
        }

        long zLow = Math.Min(a.Z ?? minZ, b.Z ?? minZ);
        long zHigh = Math.Max(a.Z ?? minZ, b.Z ?? minZ);
        bool straightZ = move.Arc is null && a.Z is not null && b.Z is not null;
        zaaCap = straightZ ? ZaaCap(context, zLow) : null;
        zaaPrevCap = straightZ ? ZaaPrevCap(zLow) : null;

        // (h)：暂存的斜坡起点候选由紧随的运动了结——斜坡挤出（Z 升且不超层厚）即撤销；从候选落点 Z 起首尾相接、Z 不降、
        // 自落点 Z 起累计升幅不超层厚的其余直线段（零 E 段，或升幅量化为 0 的斜坡首段）暂不了结，条数不限（原版斜坡首段按细分点
        // 逐段写，E = dE × e_ratio，起点附近的几段都可能写成 E0〔Snapmaker Orca 2.4.1 GCode.cpp 8623–8631；D-VAL-004 第 8 节〕）；其余运动照报。
        if (pendingScarf.Count > 0 && (move.IsExtrusion || move.Arc is not null || sx != ex || sy != ey))
        {
            bool rise = move.Arc is null && a.Z is long za && b.Z is long zb && zb >= za && layerHeight is long lh && zb - za <= lh;
            long chainBase = scarfChainZ is null ? pendingScarf[^1].MinZ : scarfChainBase;
            // 已放过链段时，斜坡须从链尾接上（其间的纯 Z 下降等使链断开，照报）；链的第一段照旧可以是任何直线段（零 E 段或升幅量化为 0 的斜坡首段），
            // 之后的链段只认零 E 段与升幅量化为 0 的斜坡段（正 E），回抽 / 擦嘴（负 E）不认（Codex 审；42125 雪人斜坡中段有连续两条平的正 E 段）。
            if (rise && move.IsExtrusion && b.Z > a.Z && (scarfChainZ is null || a.Z == scarfChainZ))
            {
                pendingScarf.Clear();
                scarfChainZ = null;
            }
            else if (rise && a.Z == (scarfChainZ ?? pendingScarf[^1].MinZ) && b.Z - chainBase <= layerHeight && (scarfChainZ is null || move.EDelta >= 0))
            {
                scarfChainBase = chainBase;
                scarfChainZ = b.Z;
            }
            else
            {
                FlushScarf(context);
            }
        }

        if (move.Arc is { } arc)
        {
            if (!BoundsRule.TryArcBox(sx, sy, ex, ey, arc, out long bx0, out long by0, out long bx1, out long by1)
                || !InGrid(bx0) || !InGrid(by0) || !InGrid(bx1) || !InGrid(by1))
            {
                CheckUnknown(context, move);
                return;
            }

            if (BoxHits(bx0, by0, bx1, by1, zLow, out long hitTop) && !Sub(context, zLow, () => !BoxHits(bx0, by0, bx1, by1, zLow, out _), new Held(HeldKind.Report, move.Line, "V-A.9.arc", zLow, hitTop, 0, 0)))
            {
                Report(context, move.Line, "V-A.9.arc", zLow, hitTop);
            }

            if (move.IsExtrusion)
            {
                RecordBox(bx0, by0, bx1, by1, zHigh);
                curExtruded = true;
            }

            return;
        }

        if (LineHits(sx, sy, ex, ey, zLow, out long lineTop))
        {
            string what = sx == ex && sy == ey ? "V-A.9.b" : "V-A.9.a";
            bool scarf = !relaxable && ScarfCandidate(sx, sy, ex, ey, zLow);
            if (Sub(context, zLow, () => !LineHits(sx, sy, ex, ey, zLow, out _), new Held(scarf ? HeldKind.Scarf : HeldKind.Report, move.Line, what, zLow, lineTop, 0, 0)))
            {
                // (k) 子层段：已放行或暂存。
            }
            else if (scarf)
            {
                pendingScarf.Add((move.Line, what, zLow, lineTop));
            }
            else
            {
                Report(context, move.Line, what, zLow, lineTop);
            }
        }

        if (move.IsExtrusion)
        {
            RecordLine(sx, sy, a.Z ?? minZ, ex, ey, b.Z ?? minZ);
            curExtruded = true;
        }
    }

    public override void OnEnd(RuleContext context)
    {
        Release(context);
        FlushScarf(context);
    }

    /// <summary>(k) 层标记：各层 <c>;Z:</c>。</summary>
    private void Marks(GcodeLine line)
    {
        switch (Markers.Classify(line, out var payload))
        {
            case MarkerKind.WipeStart:
                wipeSeq++;
                wipeBroken |= inWipe;
                inWipe = !wipeBroken;
                wipeLen = 0;
                break;
            case MarkerKind.WipeEnd:
                inWipe = wipeBroken = false;
                break;
            case MarkerKind.LocalZPassesBegin:
                inPassBlock = lzOn;
                break;
            case MarkerKind.LocalZPassesEnd:
                inPassBlock = false;
                break;
            case MarkerKind.CpStart:
                inCp = true;
                break;
            case MarkerKind.CpEnd:
                inCp = false;
                break;
            case MarkerKind.TowerStart:
                inWt = true;
                break;
            case MarkerKind.TowerEnd:
                inWt = false;
                break;
            case MarkerKind.LayerChange:
                inWipe = false;
                inPassBlock = inCp = inWt = false;
                prevLayerZ = layerZ;
                layerZ = null;
                layerZSeen = false;
                layerMarks++;
                break;
            case MarkerKind.Z:
                long? z = GcodeNumber.TryParse(payload, out var zn) ? zn.Micros : null;
                layerZ = layerZSeen && layerZ != z ? null : z;
                layerZSeen = true;
                break;
        }
    }

    /// <summary>(k) 复查用的层顶：段内运动只认其最低 Z（<see cref="moveLow"/>，低于段的层顶时返回该层顶，换层后的收尾即上一层）；段外按 <see cref="BandTop"/>。</summary>
    private long? SubTop(RuleContext context, long z) => inRun ? (z == moveLow && z < moveTop ? moveTop : null) : BandTop(context, z);

    private long? BandTop(RuleContext context, long z) =>
        !ended && curLayer > 0 && context.State.Layer == curLayer
            && layerZ is long lz && LayerBase() is long lb && lz > lb
            && TowerAirRule.HEff(context, lz - lb) is long h && z < lz && z > lz - h ? lz : null;

    /// <summary>(k) 本层的下一层 <c>;Z:</c>；第一层为 0，读不出为 null。</summary>
    private long? LayerBase() => layerMarks <= 1 ? 0 : prevLayerZ;

    /// <summary>(k) 换刀闭段，段首暂存照原路径处理。</summary>
    public override void OnToolChange(RuleContext context, in ToolChangeEvent change)
    {
        if (kOn)
        {
            runZ = null;
            inWipe = false;
            Release(context);
        }
    }

    /// <summary>
    /// (k) 每条运动之前：先了结段首暂存（带 XY 的运动、换层或结束时；原地下探后纯 Z 升过层顶即撤销），再定本条是否在段内；
    /// 段外的同 Z 平挤出落在子层带内即开段（塔段内同 Z 的空驶或平挤出即开段）。
    /// </summary>
    private void Run(RuleContext context, in MoveEvent move)
    {
        inRun = tail = false;
        if (!kOn)
        {
            return;
        }

        var a = move.Start;
        var b = move.End;
        noXy = move.Arc is null && a.X == b.X && a.Y == b.Y;
        bool xy = move.AxesGiven && !noXy;
        bool flat = xy && move.Arc is null && a.Z is long fz && b.Z == fz;
        bool flatXy = flat && move.IsExtrusion;
        // 塔段内只由空驶（E = 0）或挤出开段：被拒的擦嘴（超长、第二段）与标记外的负 E 移动不得借重新开段绕过限制。
        bool opens = (flatXy && InScope(context)) || (flat && InTowerBlock && (move.EDelta == 0 || move.IsExtrusion));

        // 原地下探（原版 travel_to_z 向下也原地；塔后与子层段间）：段首暂存的不带 XY 的命中，若本条是从该 Z 起、E = 0、
        // 终点不低于本层 ;Z: 的纯 Z 抬升（其间没有带 XY 的运动；原版 Local-Z 段回到名义层顶即如此），即撤销；本条按同一层顶复查。
        if (held.Count > 0 && noXy && move.Arc is null && move.EDelta == 0 && !ended && a.Z is long dz && b.Z is long uz
            && context.State.Layer == heldLayer && curLayer == heldLayer && pendingScarf.Count == 0 && runZ is null
            && held.TrueForAll(h => h.Z == dz) && BandTop(context, dz) is long dipTop && uz >= dipTop)
        {
            held.Clear();
            inRun = true;
            moveLow = dz;
            moveTop = dipTop;
            return;
        }

        if (held.Count > 0 && (xy || context.State.Layer != heldLayer || ended))
        {
            bool settle = opens && !ended && context.State.Layer == heldLayer && curLayer == heldLayer && pendingScarf.Count == 0
                && held.TrueForAll(h => h.Z == a.Z) && BandTop(context, a.Z!.Value) is not null;
            if (settle)
            {
                held.Clear();
            }
            else
            {
                Release(context);
            }
        }

        if (runZ is long rz)
        {
            // 段内（开段的范围内、同一层、未离开过）：同 Z 平挤出、同 Z 空驶（E = 0）、只改 E / F、擦嘴（标记之间、同 Z、E < 0、累计不超过 wipe_distance）、
            // 抬升链。离开范围（出标签、出段区、出塔换刀块）或换层之后只收原版的出段序列〔GCode.cpp：子层块末冲刷 END 后、
            // 换层 / 换刀 / 进塔前就地回抽、擦嘴、抬升；GCodeWriter.cpp 斜线 / 螺旋抬升〕：只改 E / F、物体标签外的一次擦嘴（抬升之前）、
            // 抬升链（可在下一层或下一物体的标签内）。其余运动闭段严判。
            bool atZ = a.Z == rz && b.Z == rz;
            bool flatMove = !noXy && move.Arc is null && atZ;
            double len = flatMove && a.X is long ax && a.Y is long ay && b.X is long bx && b.Y is long by ? Math.Sqrt((double)(bx - ax) * (bx - ax) + (double)(by - ay) * (by - ay)) : 0;
            bool sameLayer = context.State.Layer == runLayer && curLayer == runLayer;
            bool nextLayer = context.State.Layer == runLayer + 1 && curLayer == runLayer;
            if (!exiting && !(sameLayer && InRunScope(context)))
            {
                exiting = true;
            }

            bool wipe = inWipe && flatMove && chainZ == rz && move.EDelta < 0 && wipeCap is long wc && wipeLen + len <= wc + tol
                && (runWipeSeq < 0 || runWipeSeq == wipeSeq) && (!exiting || context.State.CurrentObject is null);
            bool chain = move.Arc is null && move.EDelta == 0 && a.Z == chainZ && b.Z is long bz && bz > chainZ
                && (noXy ? bz >= runTop + tol : ChainOk(context, a, b, bz, out _));
            bool stay = noXy && a.Z == chainZ && b.Z == chainZ;
            bool accept = !ended && (sameLayer || (exiting && nextLayer))
                && (stay || wipe || chain || (!exiting && flatMove && (move.EDelta == 0 || move.IsExtrusion)));
            if (accept)
            {
                inRun = true;
                tail = nextLayer;
                moveLow = a.Z!.Value;
                moveTop = runTop;
                if (wipe)
                {
                    wipeLen += len;
                    runWipeSeq = wipeSeq;
                }
                else if (move.IsExtrusion)
                {
                    runWipeSeq = -1;
                }

                if (chain)
                {
                    ChainOk(context, a, b, b.Z!.Value, out double low);
                    chainLow += low;
                    chainZ = b.Z!.Value;
                    if (chainZ >= runTop + tol)
                    {
                        // 升过层顶：本条仍按段内复查，其后闭段。
                        runZ = null;
                        inWipe = false;
                    }
                }
            }
            else
            {
                runZ = null;
                inWipe = false;
            }
        }

        if (runZ is null && !inRun && opens && !ended && curLayer == context.State.Layer && BandTop(context, a.Z!.Value) is long top)
        {
            runZ = a.Z;
            runTop = top;
            runLayer = context.State.Layer;
            runObject = context.State.CurrentObject;
            runScope = InTowerBlock ? RunScope.Tower : runObject is not null ? RunScope.Object : inPassBlock ? RunScope.PassBlock : RunScope.NoLabels;
            exiting = false;
            chainZ = a.Z!.Value;
            chainLow = 0;
            runWipeSeq = -1;
            inRun = true;
            moveLow = a.Z!.Value;
            moveTop = top;
            inWipe = false;
        }
    }

    /// <summary>(k) 可开段的范围：物体标签内；Local-Z 扩展另认原版标签外的子层段区（段区内物体为空，换物体不闭段，物体间原版抬升过层顶）；文件没有物体标签时塔段外。</summary>
    private bool InScope(RuleContext context) => context.State.CurrentObject is not null || inPassBlock || (noLabels && !InTowerBlock);

    /// <summary>(k) 仍在开段的范围内：同一物体标签、段区内的标签外、塔换刀块内。</summary>
    private bool InRunScope(RuleContext context) => runScope switch
    {
        RunScope.Object => context.State.CurrentObject == runObject,
        RunScope.PassBlock => inPassBlock && context.State.CurrentObject is null,
        RunScope.NoLabels => !InTowerBlock && !inPassBlock,
        _ => InTowerBlock,
    };

    /// <summary>
    /// (k) 抬升链的一段（从链端 Z 起、终点更高、带 XY 的直线）：整条链低于层顶那一截的水平长度累计不超过 (Z_L − 段 Z) ÷ tan θ + 容差
    /// （原版斜线抬升按 tan θ、螺旋抬升半径 Δz ÷ (2π·atan θ)，GCodeWriter.cpp）。<paramref name="low"/> 为本段低于层顶的水平长度。
    /// </summary>
    private bool ChainOk(RuleContext context, in Position3 a, in Position3 b, long bz, out double low)
    {
        low = 0;
        // 按当前物理头取坡度；只有一个值时各头共用；头不明、越界或值无效即不认。
        int? head = context.State.Tool is ToolSelection tool ? context.Interpreter.PhysicalOf(tool) : null;
        double t = slopeTan is null ? double.NaN : slopeTan.Length == 1 ? slopeTan[0] : head is int h && h >= 0 && h < slopeTan.Length ? slopeTan[h] : double.NaN;
        if (double.IsNaN(t) || runZ is not long rz || a.Z is not long az || a.X is not long ax || a.Y is not long ay || b.X is not long bx || b.Y is not long by)
        {
            return false;
        }

        double xy = Math.Sqrt((double)(bx - ax) * (bx - ax) + (double)(by - ay) * (by - ay));
        low = az >= runTop ? 0 : xy * (Math.Min(bz, runTop) - az) / (bz - az);
        return chainLow + low <= (runTop - rz) / t + tol;
    }

    /// <summary>
    /// (k) 命中的运动：段内、或段首不带 XY 的运动，最低 Z 在子层带内且按本层材料复查（<paramref name="clear"/>）不命中时返回 true——段内即不判，
    /// 段首暂存 <paramref name="item"/>；否则返回 false，由调用方照原路径处理。
    /// </summary>
    private bool Sub(RuleContext context, long z, Func<bool> clear, Held item)
    {
        if (!kOn || ended || !(inRun ? z == moveLow : noXy) || SubTop(context, z) is not long lz)
        {
            return false;
        }

        subTop = lz;
        try
        {
            if (!clear())
            {
                return false;
            }
        }
        finally
        {
            subTop = null;
        }

        if (!inRun)
        {
            heldLayer = context.State.Layer;
            held.Add(item);
        }

        return true;
    }

    /// <summary>(k) 段首暂存不成立：按出现顺序照原路径当场补报，或转入 (h) 候选。</summary>
    private void Release(RuleContext context)
    {
        foreach (Held h in held)
        {
            switch (h.Kind)
            {
                case HeldKind.Report:
                    Report(context, h.Line, h.What, h.Z, h.Top);
                    break;
                case HeldKind.Scarf:
                    pendingScarf.Add((h.Line, h.What, h.Z, h.Top));
                    break;
                case HeldKind.Reach:
                    context.Report("V-A.9", Severity.Block, h.Line, "V-A.9.i", ("z", RuleText.Mm(h.Z)), ("x", RuleText.Mm(h.X)), ("y", RuleText.Mm(h.Y)), ("top", RuleText.Mm(h.Top)));
                    break;
            }
        }

        held.Clear();
    }

    /// <summary>(i) 空驶净空：只用起止 XY、Z 都已知的运动；收尾区照查。</summary>
    private void Reach(RuleContext context, in MoveEvent move)
    {
        // 不写 X / Y / Z 的直线（如只改 F 的 G1 F12000）照查（同原版：挤出运动不按 (i) 取样，挤出之后的落点只有这类行会查到）。

        if (clearLayer != context.State.Layer && !tail)
        {
            if (kOn)
            {
                clearance.NewLayer();
            }

            clearLayer = context.State.Layer;
        }

        var a = move.Start;
        var b = move.End;
        if (move.Arc is { Status: not ArcStatus.Determinable }
            || a.X is not long sx || a.Y is not long sy || a.Z is not long sz || b.X is not long ex || b.Y is not long ey || b.Z is not long ez
            || !InGrid(sx) || !InGrid(sy) || !InGrid(ex) || !InGrid(ey))
        {
            return;
        }

        if (move.Arc is { } arc)
        {
            if (!BoundsRule.TryArcBox(sx, sy, ex, ey, arc, out long bx0, out long by0, out long bx1, out long by1)
                || !InGrid(bx0) || !InGrid(by0) || !InGrid(bx1) || !InGrid(by1))
            {
                return; // 包围盒越界：落点由 X-BOUNDS 拦截
            }

            if (move.EDelta > 0)
            {
                clearance.RecordBox(bx0, by0, bx1, by1, Math.Max(sz, ez));
            }
            else if (clearance.BoxHits(bx0, by0, bx1, by1, Math.Min(sz, ez), out long arcTop)
                && !Sub(context, Math.Min(sz, ez), () => !clearance.BoxHits(bx0, by0, bx1, by1, Math.Min(sz, ez), out _, 0, subTop), new Held(HeldKind.Report, move.Line, "V-A.9.i_arc", Math.Min(sz, ez), arcTop, 0, 0)))
            {
                context.Report("V-A.9", Severity.Block, move.Line, "V-A.9.i_arc", ("top", RuleText.Mm(arcTop)), ("z", RuleText.Mm(Math.Min(sz, ez))));
            }

            return;
        }

        if (move.EDelta > 0)
        {
            if (sx != ex || sy != ey)
            {
                clearance.RecordLine(sx, sy, sz, ex, ey, ez);
            }

            return;
        }

        if (clearance.LineHits(sx, sy, sz, ex, ey, ez, out long hx, out long hy, out long hz, out long hitTop))
        {
            // (j)：Z 抗锯齿层内 Z，按 Z_top + zaa_min_z 与最低 Z 之差复查。
            long zMin = Math.Min(sz, ez);
            if (!ended && (ZaaPrevCap(zMin) ?? ZaaCap(context, zMin)) is long cap
                && !clearance.LineHits(sx, sy, sz, ex, ey, ez, out _, out _, out _, out _, cap - zMin))
            {
                return;
            }

            bool scarf = !ended && layerHeight is long lh
                && !clearance.LineHits(sx, sy, sz, ex, ey, ez, out _, out _, out _, out _, lh + tol);
            Held item = scarf ? new Held(HeldKind.Scarf, move.Line, "V-A.9.i_scarf", Math.Min(sz, ez), hitTop, 0, 0) : new Held(HeldKind.Reach, move.Line, "V-A.9.i", hz, hitTop, hx, hy);
            if (Sub(context, Math.Min(sz, ez), () => !clearance.LineHits(sx, sy, sz, ex, ey, ez, out _, out _, out _, out _, 0, subTop), item))
            {
                return;
            }

            if (scarf)
            {
                pendingScarf.Add((move.Line, "V-A.9.i_scarf", Math.Min(sz, ez), hitTop));
                return;
            }

            context.Report("V-A.9", Severity.Block, move.Line, "V-A.9.i", ("z", RuleText.Mm(hz)), ("x", RuleText.Mm(hx)), ("y", RuleText.Mm(hy)), ("top", RuleText.Mm(hitTop)));
        }
    }

    private long? ZaaCap(RuleContext context, long zLow)
    {
        if (zaaMinZ is not long mz || layerHeight is not long h || context.State.LayerZ is not long zTop)
        {
            return null;
        }

        return zLow >= Math.Max(zTop - h + mz, ZaaFloorNm) ? zTop + mz : null;
    }

    private long? ZaaPrevCap(long zLow)
    {
        if (curExtruded || zaaMinZ is not long mz || prevLayerHeight is not long h || prevZTop is not long zTop)
        {
            return null;
        }

        return zLow >= Math.Max(zTop - h + mz, ZaaFloorNm) ? zTop + mz : null;
    }

    /// <summary>(h)：按 (g) 的本层放宽重查一次不命中，即可作斜坡起点候选。</summary>
    private bool ScarfCandidate(long sx, long sy, long ex, long ey, long zLow)
    {
        if (layerHeight is null)
        {
            return false;
        }

        relaxable = true;
        try
        {
            return !LineHits(sx, sy, ex, ey, zLow, out _);
        }
        finally
        {
            relaxable = false;
        }
    }

    private void FlushScarf(RuleContext context)
    {
        foreach ((long line, string what, long minZ, long hit) in pendingScarf)
        {
            Report(context, line, what, minZ, hit);
        }

        pendingScarf.Clear();
        scarfChainZ = null;
    }

    private static long? MinKnown(long? za, long? zb) => (za, zb) switch
    {
        (long p, long q) => Math.Min(p, q),
        (long p, null) => p,
        (null, long q) => q,
        _ => null,
    };

    private void CheckZUnknownCause(RuleContext context, in MoveEvent move)
    {
        if ((hmaxBefore > 0 || uncertainBefore) && context.State.ZCause == ZUnknownCause.Other)
        {
            if (uncertainBefore)
            {
                context.Report("V-A.9", Severity.Block, move.Line, "V-A.9.c_cause_hmax_unknown");
            }
            else
            {
                context.Report("V-A.9", Severity.Block, move.Line, "V-A.9.c_cause", ("hmax", RuleText.Mm(hmaxBefore)));
            }
        }
    }

    private void CheckUnknown(RuleContext context, in MoveEvent move)
    {
        long hm = hmaxBefore;
        if (hm <= 0 && !uncertainBefore)
        {
            return;
        }

        if (MinKnown(move.Start.Z, move.End.Z) is long m)
        {
            // 首层下探（负责人 12-15 决定"对齐原版"，S-VAL-001 0.5s）：已打的只有起始模板的起始线（如 Z 0.2）、层内尚未挤出时，
            // 换刀宏后位置未知、降到首层高度（如 0.1）照原版放行〔Snapmaker Orca 2.4.1 54507 第 1 盘同写，撞头仿真 0 命中〕；低于首层高度、
            // 层内已有挤出、H_max 不确定、读不到 initial_layer_print_height 照拦。文件没有 ;LAYER_CHANGE / ;Z:（首层层顶不可知）时"层内已有挤出"判不出，
            // 不放行（Codex 审）；落点也不得低于文件首层层顶。
            bool firstLayerDescent = startOnly && !uncertainBefore && firstLayerNm is long fl && m >= fl - tol
                && context.Structure.FirstLayerZ is long fz && m >= fz - tol;
            if (hm > 0 && m < hm - tol && !firstLayerDescent)
            {
                context.Report("V-A.9", Severity.Block, move.Line, "V-A.9.c_low", ("z", RuleText.Mm(m)), ("hmax", RuleText.Mm(hm)), ("tolerance", RuleText.Mm(tol)));
            }

            return;
        }

        CheckZUnknownCause(context, move);
    }

    private void Report(RuleContext context, long line, string what, long minZ, long hitTop) =>
        context.Report("V-A.9", Severity.Block, line, what, ("z", RuleText.Mm(minZ)), ("top", RuleText.Mm(hitTop)), ("tolerance", RuleText.Mm(tol)));

    private static bool InGrid(long v) => v >= -GridLimit && v <= GridLimit;

    private long Cell(long v) => FloorDiv(v, cell);

    private static long FloorDiv(long a, long b)
    {
        long q = a / b;
        return (a % b != 0) && ((a < 0) != (b < 0)) ? q - 1 : q;
    }

    private static long Key(long cx, long cy) => (cx << 32) ^ (cy & 0xFFFF_FFFFL);

    /// <summary>取样点数：n = max(1, ⌈L / sample⌉)，L 为向上取整的整数长度（|分量| ≤ 2³²，平方和 ≤ 2⁶⁵）。</summary>
    private long Samples(long dx, long dy)
    {
        UInt128 l2 = ((UInt128)(ulong)Math.Abs(dx) * (ulong)Math.Abs(dx)) + ((UInt128)(ulong)Math.Abs(dy) * (ulong)Math.Abs(dy));
        ulong lf = IntegerSqrt.FloorSqrt(l2);
        long len = (long)lf + ((UInt128)lf * lf < l2 ? 1 : 0);
        return Math.Max(1, (len + sample - 1) / sample);
    }

    private bool LineHits(long sx, long sy, long ex, long ey, long minZ, out long hitTop)
    {
        long n = Samples(ex - sx, ey - sy);
        long lastKey = long.MinValue;
        for (long k = 0; k <= n; k++)
        {
            long x = GridMath.Lerp(sx, ex - sx, k, n);
            long y = GridMath.Lerp(sy, ey - sy, k, n);
            long key = Key(Cell(x), Cell(y));
            if (key == lastKey)
            {
                continue;
            }

            lastKey = key;
            if (CellHits(key, minZ, out hitTop))
            {
                return true;
            }
        }

        hitTop = 0;
        return false;
    }

    /// <summary>一格：本层之前的顶高照 (a)；本层顶高按 (g) 允许下沉一个层高。</summary>
    private bool CellHits(long key, long minZ, out long hitTop)
    {
        if (top.TryGetValue(key, out long t) && t > minZ + tol && !(zaaPrevCap is long pc && t <= pc + tol))
        {
            hitTop = t;
            return true;
        }

        if (cur.TryGetValue(key, out long c) && c > minZ + tol && !(relaxable && layerHeight is long h && c <= minZ + h + tol) && !(zaaCap is long cap && c <= cap + tol) && !(subTop is long st && c <= st + tol))
        {
            hitTop = c;
            return true;
        }

        hitTop = 0;
        return false;
    }

    private void RecordLine(long sx, long sy, long sz, long ex, long ey, long ez)
    {
        // 相邻取样点落在同一格时先取其最大 Z，换格时写入一次（结果与逐点写入相同：每格记最大 Z）。
        long n = Samples(ex - sx, ey - sy);
        long runKey = 0, runZ = 0;
        bool run = false;
        for (long k = 0; k <= n; k++)
        {
            long x = GridMath.Lerp(sx, ex - sx, k, n);
            long y = GridMath.Lerp(sy, ey - sy, k, n);
            long z = GridMath.Lerp(sz, ez - sz, k, n);
            long key = Key(Cell(x), Cell(y));
            if (run && key == runKey)
            {
                runZ = Math.Max(runZ, z);
                continue;
            }

            if (run)
            {
                RaiseCur(runKey, runZ);
            }

            run = true;
            runKey = key;
            runZ = z;
        }

        if (run)
        {
            RaiseCur(runKey, runZ);
        }
    }

    /// <summary>本层顶高：格中没有记录或新 Z 更高时写入。</summary>
    private void RaiseCur(long key, long z)
    {
        ref long t = ref cur.GetValueRefOrAddDefault(key, out bool exists);
        if (!exists || z > t)
        {
            t = z;
        }
    }

    private bool BoxHits(long x0, long y0, long x1, long y1, long minZ, out long hitTop)
    {
        for (long cx = Cell(x0); cx <= Cell(x1); cx++)
        {
            for (long cy = Cell(y0); cy <= Cell(y1); cy++)
            {
                if (CellHits(Key(cx, cy), minZ, out hitTop))
                {
                    return true;
                }
            }
        }

        hitTop = 0;
        return false;
    }

    private void RecordBox(long x0, long y0, long x1, long y1, long z)
    {
        for (long cx = Cell(x0); cx <= Cell(x1); cx++)
        {
            for (long cy = Cell(y0); cy <= Cell(y1); cy++)
            {
                long key = Key(cx, cy);
                ref long t = ref cur.GetValueRefOrAddDefault(key, out bool had);
                if (!had || z > t)
                {
                    t = z;
                }
            }
        }
    }
}
