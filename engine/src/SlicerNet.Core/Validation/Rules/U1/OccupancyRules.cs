using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// X-OVERLAP.1 与 X-AIR.0 共用的区段口径。标记一律取自解释器状态（<see cref="Markers.Classify"/> 唯一识别口径，只认独立注释行），本类不再自行解析：
/// 塔挤出 = 塔段内的挤出，或角色为 <c>Prime tower</c> 的挤出；逐层区 = 第一个 <c>;LAYER_CHANGE</c> 之后、最后一个 <c>PRINT_END</c> 之前。
/// </summary>
internal static class Sections
{
    /// <summary>塔挤出：塔段内，或角色名含 "tower"（不分大小写，如 <c>Prime Tower</c>、<c>Wipe tower</c>）。一律按塔挤出（偏严）：当成塔会多查 X-AIR，当成零件则会漏查。</summary>
    public static bool IsTowerExtrusion(MachineState s) => s.InTower || (s.Type is string t && t.Contains("tower", StringComparison.OrdinalIgnoreCase));

    public static bool InFinishRegion(RuleContext context, long line) => context.Structure.LastPrintEndLine is long end && line >= end;

    public static bool InLayerRegion(RuleContext context, long line) =>
        context.State.Layer >= 1 && (context.Structure.LastPrintEndLine is not long end || line < end);

    /// <summary>行在成对的起打前预挤区段之内（<see cref="StructureIndex.PrimingSection"/>；区段不成立时恒为假）。</summary>
    public static bool InPriming(RuleContext context, long line) =>
        context.Structure.PrimingSection is { } p && line > p.Start && line < p.End;
}

internal static class GridMath
{
    public const long Limit = 1L << 31;

    public static bool InGrid(long v) => v >= -Limit && v <= Limit;

    public static long FloorDiv(long a, long b)
    {
        long q = a / b;
        return (a % b != 0) && ((a < 0) != (b < 0)) ? q - 1 : q;
    }

    public static long Key(long cx, long cy) => (cx << 32) ^ (cy & 0xFFFF_FFFFL);

    /// <summary>
    /// s + ⌊d·k / n⌋（向零截断，同 Int128 写法）：|d|、k 都小于 2³¹ 时乘积小于 2⁶²，用 long 算，结果相同；否则用 Int128。
    /// </summary>
    public static long Lerp(long s, long d, long k, long n) =>
        d > -(1L << 31) && d < (1L << 31) && k >= 0 && k < (1L << 31) ? s + (d * k / n) : s + (long)(((Int128)d * k) / n);

    public static List<(long X, long Y)>? ArcPolyline(long sx, long sy, long ex, long ey, ArcGeometry arc, long step)
    {
        double cx = sx + (double)arc.I, cy = sy + (double)arc.J;
        double rp = -(double)arc.I, rq = -(double)arc.J;
        double ta = ex - cx, tb = ey - cy;
        double travel = Math.Atan2((rp * tb) - (rq * ta), (rp * ta) + (rq * tb));
        if (travel < 0)
        {
            travel += 2 * Math.PI;
        }

        if (arc.Clockwise)
        {
            travel -= 2 * Math.PI;
        }

        if (travel == 0 && ex == sx && ey == sy)
        {
            travel = 2 * Math.PI;
        }

        double r = Math.Sqrt((rp * rp) + (rq * rq));
        double count = Math.Ceiling(r * Math.Abs(travel) / step);
        if (!(count <= (1 << 20)) || !InGrid(sx) || !InGrid(sy) || !InGrid(ex) || !InGrid(ey) || !InGrid((long)Math.Floor(cx)) || !InGrid((long)Math.Floor(cy))
            || r > Limit)
        {
            return null;
        }

        int n = Math.Max((int)count, (int)Math.Ceiling(Math.Abs(travel) / (Math.PI / 2)));
        double a0 = Math.Atan2(rq, rp);
        var pts = new List<(long X, long Y)>(n + 1) { (sx, sy) };
        bool moved = false;
        for (int k = 1; k < n; k++)
        {
            double t = a0 + (travel * k / n);
            pts.Add(((long)Math.Floor(cx + (r * Math.Cos(t)) + 0.5), (long)Math.Floor(cy + (r * Math.Sin(t)) + 0.5)));
            moved |= pts[^1] != pts[^2];
        }

        pts.Add((ex, ey));
        moved |= pts[^1] != pts[^2];
        return moved ? pts : null;   // 折不出非零弦时由调用方按圆弧口径判
    }

    /// <summary>取样段数 n = max(1, ⌈L / step⌉)，L 为向上取整的整数长度。</summary>
    public static long Samples(long dx, long dy, long step)
    {
        UInt128 l2 = ((UInt128)(ulong)Math.Abs(dx) * (ulong)Math.Abs(dx)) + ((UInt128)(ulong)Math.Abs(dy) * (ulong)Math.Abs(dy));
        ulong lf = IntegerSqrt.FloorSqrt(l2);
        long len = (long)lf + ((UInt128)lf * lf < l2 ? 1 : 0);
        return Math.Max(1, (len + step - 1) / step);
    }

    public static bool TryArcCells(long sx, long sy, long ex, long ey, ArcGeometry arc, long cell, out long cx0, out long cy0, out long cx1, out long cy1, out long lengthUpper)
    {
        cx0 = cy0 = cx1 = cy1 = lengthUpper = 0;
        if (!BoundsRule.TryArcBox(sx, sy, ex, ey, arc, out long x0, out long y0, out long x1, out long y1)
            || !InGrid(x0) || !InGrid(y0) || !InGrid(x1) || !InGrid(y1))
        {
            return false;
        }

        cx0 = FloorDiv(x0, cell);
        cy0 = FloorDiv(y0, cell);
        cx1 = FloorDiv(x1, cell);
        cy1 = FloorDiv(y1, cell);
        long r = Math.Max(Length(-arc.I, -arc.J), Length(ex - (sx + arc.I), ey - (sy + arc.J))) + 1;
        lengthUpper = (long)(((Int128)r * 6_283_186) / 1_000_000) + 1; // 2π 向上取整到 1e-6
        return true;
    }

    public static long Length(long dx, long dy)
    {
        UInt128 l2 = ((UInt128)(ulong)Math.Abs(dx) * (ulong)Math.Abs(dx)) + ((UInt128)(ulong)Math.Abs(dy) * (ulong)Math.Abs(dy));
        return (long)IntegerSqrt.FloorSqrt(l2);
    }
}

/// <summary>
/// 塔挤出与另一类挤出同格即报的公共部分（X-OVERLAP.1 / .2；D-VAL-004 起都只警告）：逐层区内、给出 XY 的挤出沿路径每 <c>sample_mm</c> 取样（圆弧取包围盒内全部格），
/// 记"塔"或"另一类"占用；同一格两类都有即报，全文件报第一处。只含 E 的运动不计占用。
/// </summary>
public abstract class TowerOverlapRuleBase : ValidationRule
{
    private const byte Tower = 1;
    private const byte Other = 2;

    private CellMap<byte> occupied = null!;
    private long cell;
    private long sample;
    private bool reported;
    private bool warned;
    private bool arcWarned;

    public override RuleScope Scope => RuleScope.Safety;

    /// <summary>同格命中的级别。X-OVERLAP.1 塔对零件、X-OVERLAP.2 裙边对塔都为警告（.1 对齐原版：原版切后只报路径冲突严重警告，不拦导出；
    /// .2 负责人 12-15 批准（D-VAL-004 第 5 项）：只警告，测试也不拦）。警告只报第一处，此后照常记格、判圆弧。</summary>
    protected virtual Severity OverlapSeverity => Severity.Warn;

    /// <summary>另一类挤出的名称（消息用）。</summary>
    protected abstract string OtherName { get; }

    /// <summary>非塔挤出是否记"另一类"占用。</summary>
    protected abstract bool IsOther(MachineState state);

    public override void OnBegin(RuleContext context)
    {
        cell = context.Rules.Machine("cell_mm").Micros;
        sample = context.Rules.Machine("sample_mm").Micros;
        var area = context.Limits.PrintableArea;
        occupied = new CellMap<byte>(area.MinX, area.MinY, area.MaxX, area.MaxY, cell);
        reported = false;
        warned = false;
        arcWarned = false;
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (reported || !move.IsExtrusion || !Sections.InLayerRegion(context, move.Line) || move.Arc is { Status: ArcStatus.Rejected })
        {
            return; // 固件拒绝的圆弧由 X-STRUCTURE.9 拦截
        }

        bool tower = Sections.IsTowerExtrusion(context.State);
        if (!tower && !IsOther(context.State))
        {
            return;
        }

        bool known = move.Start.X is long sx && move.Start.Y is long sy && move.End.X is long ex && move.End.Y is long ey
            && GridMath.InGrid(sx) && GridMath.InGrid(sy) && GridMath.InGrid(ex) && GridMath.InGrid(ey);
        if (!known)
        {
            return; // 起止 XY 未知或越出格网的挤出另由 X-BOUNDS 拦截
        }

        sx = move.Start.X!.Value;
        sy = move.Start.Y!.Value;
        ex = move.End.X!.Value;
        ey = move.End.Y!.Value;
        byte mine = tower ? Tower : Other;
        byte other = tower ? Other : Tower;
        if (move.Arc is { } arc)
        {
            if (!GridMath.TryArcCells(sx, sy, ex, ey, arc, cell, out long cx0, out long cy0, out long cx1, out long cy1, out _))
            {
                // 圆弧格判不了：只警告（负责人 12-15 批准，D-VAL-004 第 5 项），报第一处，其余运动照常判。
                if (!arcWarned)
                {
                    arcWarned = true;
                    context.Report(Id, Severity.Warn, move.Line, Id + (tower ? ".arc_tower" : ".arc_other"));
                }

                return;
            }

            for (long cx = cx0; cx <= cx1; cx++)
            {
                for (long cy = cy0; cy <= cy1; cy++)
                {
                    if (Mark(context, move.Line, GridMath.Key(cx, cy), cx, cy, tower, mine, other))
                    {
                        return;
                    }
                }
            }

            return;
        }

        // 相邻取样点落在同一格时只判一次：同一运动内该格的"另一类"标记不会变化，再次标记不改变状态。
        long n = GridMath.Samples(ex - sx, ey - sy, sample);
        long lastKey = 0;
        for (long k = 0; k <= n; k++)
        {
            long x = GridMath.Lerp(sx, ex - sx, k, n);
            long y = GridMath.Lerp(sy, ey - sy, k, n);
            long gx = GridMath.FloorDiv(x, cell);
            long gy = GridMath.FloorDiv(y, cell);
            long key = GridMath.Key(gx, gy);
            if (k > 0 && key == lastKey)
            {
                continue;
            }

            lastKey = key;
            if (Mark(context, move.Line, key, gx, gy, tower, mine, other))
            {
                return;
            }
        }
    }

    private bool Mark(RuleContext context, long line, long key, long gx, long gy, bool tower, byte mine, byte other)
    {
        ref byte had = ref occupied.GetValueRefOrAddDefault(key, out _);
        if (!warned && (had & other) != 0)
        {
            Severity severity = OverlapSeverity;
            context.Report(Id, severity, line, Id + (tower ? ".overlap_tower" : ".overlap_other"), ("x", RuleText.Int(gx)), ("y", RuleText.Int(gy)));
            if (severity == Severity.Block)
            {
                reported = true;
                return true;
            }

            warned = true;
        }

        had = (byte)(had | mine);
        return false;
    }
}

/// <summary>
/// X-OVERLAP.1（【安全】，两种模式）：逐层区内，同一格既有塔挤出占用又有零件挤出占用（不分高度；角色在 <c>rules.overlap_exempt_roles</c> 中的挤出不计零件占用；
/// 只含 E 的运动不计占用）；全文件报第一处。同格命中为**严重警告**（对齐原版：塔压物体原版照常出件，切后只报路径冲突严重警告〔Lix GCodeViewer / GLCanvas3D〕），
/// 不拦打印；圆弧格判不了也只警告（D-VAL-004 第 5 项，负责人 12-15）。
/// </summary>
public sealed class OverlapRule : TowerOverlapRuleBase
{
    private HashSet<string> exempt = [];

    public override string Id => "X-OVERLAP.1";

    protected override string OtherName => "part";

    public override void OnBegin(RuleContext context)
    {
        base.OnBegin(context);
        exempt = new HashSet<string>(context.Rules.OverlapExemptRoles, StringComparer.Ordinal);
    }

    protected override bool IsOther(MachineState state) => !exempt.Contains(state.Type ?? string.Empty);

    protected override Severity OverlapSeverity => Severity.Warn;
}

/// <summary>
/// X-OVERLAP.2（警告【安全】，两种模式；D-VAL-004 第 5 项起只警告，原为拦截）：逐层区内，角色为 <c>Skirt</c>（及其占位名 <c>PH_SKIRT</c>）的挤出与塔挤出在同一格网格上即报（不分高度）；全文件报第一处。
/// 裙边在 X-OVERLAP.1 中不计零件占用，裙边对塔由本条判。
/// </summary>
public sealed class SkirtTowerOverlapRule : TowerOverlapRuleBase
{
    public override string Id => "X-OVERLAP.2";

    protected override string OtherName => "skirt";

    protected override bool IsOther(MachineState state) => state.Type is "Skirt" or "PH_SKIRT";
}

/// <summary>
/// X-OVERLAP.3（警告【安全】，两种模式）：同原版 X-OVERLAP（OwnerGrid / mark_owner），与 X-OVERLAP.1 / .2 并行。格边 <c>owner_cell_mm</c>（0.5 mm），
/// 原点 = 可打印区包围盒最小角 − <c>reach_origin_mm</c>（2 mm）；逐层区内、给出 XY 的挤出沿路径每 ½ 格边取样（圆弧取包围盒内全部格，偏严），
/// 取样点所在格记"塔"或"零件"（其余全部角色，含 <c>rules.overlap_exempt_roles</c> 中的 <c>Custom</c>；只有裙边不记，同原版）。
/// 同一格两类都有即报，全文件报第一处；同格命中为**严重警告**（同 X-OVERLAP.1），不拦打印；圆弧包围盒判不了也只警告（D-VAL-004 第 5 项）。
/// </summary>
public sealed class OwnerOverlapRule : ValidationRule
{
    private const byte Tower = 1;
    private const byte Other = 2;

    private CellMap<byte> owners = null!;
    private long ox;
    private long oy;
    private long cell;
    private bool reported;
    private bool warned;
    private bool arcWarned;

    public override string Id => "X-OVERLAP.3";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        cell = context.Rules.Machine("owner_cell_mm").Micros;
        if (cell <= 1)
        {
            throw new Data.ValRulesFormatException("machine.owner_cell_mm must be positive");
        }

        var area = context.Limits.PrintableArea;
        long margin = context.Rules.Machine("reach_origin_mm").Micros;
        ox = area.MinX - margin;
        oy = area.MinY - margin;
        owners = new CellMap<byte>(0, 0, area.MaxX - ox, area.MaxY - oy, cell);
        reported = false;
        warned = false;
        arcWarned = false;
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        var st = context.State;
        if (reported || !move.IsExtrusion || !Sections.InLayerRegion(context, move.Line) || move.Arc is { Status: ArcStatus.Rejected } || st.Type is "Skirt" or "PH_SKIRT")
        {
            return;
        }

        if (move.Start.X is not long sx || move.Start.Y is not long sy || move.End.X is not long ex || move.End.Y is not long ey
            || !GridMath.InGrid(sx) || !GridMath.InGrid(sy) || !GridMath.InGrid(ex) || !GridMath.InGrid(ey))
        {
            return; // 起止 XY 未知或越出格网的挤出另由 X-BOUNDS 拦截
        }

        bool tower = Sections.IsTowerExtrusion(st);
        byte mine = tower ? Tower : Other;
        if (move.Arc is { } arc)
        {
            if (!BoundsRule.TryArcBox(sx, sy, ex, ey, arc, out long x0, out long y0, out long x1, out long y1)
                || !GridMath.InGrid(x0) || !GridMath.InGrid(y0) || !GridMath.InGrid(x1) || !GridMath.InGrid(y1))
            {
                // 圆弧包围盒判不了：只警告（负责人 12-15 批准，D-VAL-004 第 5 项），报第一处，其余运动照常判。
                if (!arcWarned)
                {
                    arcWarned = true;
                    context.Report(Id, Severity.Warn, move.Line, "X-OVERLAP.3.arc");
                }

                return;
            }

            for (long ix = Ix(x0); ix <= Ix(x1); ix++)
            {
                for (long iy = Iy(y0); iy <= Iy(y1); iy++)
                {
                    if (Mark(context, move.Line, ix, iy, mine, tower))
                    {
                        return;
                    }
                }
            }

            return;
        }

        long n = GridMath.Samples(ex - sx, ey - sy, Math.Max(1, cell / 2));
        for (long k = 0; k <= n; k++)
        {
            if (Mark(context, move.Line, Ix(GridMath.Lerp(sx, ex - sx, k, n)), Iy(GridMath.Lerp(sy, ey - sy, k, n)), mine, tower))
            {
                return;
            }
        }
    }

    private long Ix(long x) => GridMath.FloorDiv(x - ox, cell);

    private long Iy(long y) => GridMath.FloorDiv(y - oy, cell);

    private bool Mark(RuleContext context, long line, long ix, long iy, byte mine, bool tower)
    {
        ref byte had = ref owners.GetValueRefOrAddDefault(GridMath.Key(ix, iy), out _);
        if (!warned && (had & ~mine & (Tower | Other)) != 0)
        {
            warned = true;
            context.Report(Id, Severity.Warn, line, tower ? "X-OVERLAP.3.overlap_tower" : "X-OVERLAP.3.overlap_other", ("cell", RuleText.Mm(cell)),
                ("x", RuleText.Mm(ox + (ix * cell) + (cell / 2))), ("y", RuleText.Mm(oy + (iy * cell) + (cell / 2))));
        }

        had = (byte)(had | mine);
        return false;
    }
}

/// <summary>
/// <para>塔挤出的悬空命中（X-AIR.0、X-AIR.2）为黄色警告，不拦打印——原版照写这类塔挤出；判不了的情形（层高、坐标、首层 Z、喷嘴直径未知，圆弧格不可确定，层标记缺失）
/// D-VAL-004 第 5 项（负责人 12-15：只警告，测试也不拦）起也只警告，报出后本规则照旧停查。黄色不停查：每个塔层每个消息号只报一条，行与参数取本层第一次命中，另带命中次数 count 与最大值 worst。下文“拦截”对悬空命中一律读作“黄色警告”。</para>
/// X-AIR.0（【安全】，两种模式）：逐层区内、首层以上的塔挤出沿路径每 0.5 mm 取样，取样点所在格及相邻 8 格中，只认严格低于"喷嘴 Z − <c>z_same_mm</c>"的已打印顶高
/// （先看该格顶高，不满足再看其下一层的顶高）；候选最大值 s ≥ 喷嘴 Z − 当前 <c>;HEIGHT:</c> − <c>air_mm</c> 为有支撑。连续无支撑长度 &gt; <c>air0_run_mm</c> → 拦截。
/// 有塔段而没有逐层标记 → 拦截。已知保守：某格被两层以上更高的料盖住时，真实的下层支撑会被当成无支撑，只会误拦。所有给出 XY 的挤出都记入格网；本条运动先判后记，不自我支撑。
/// <para>塔稀疏区阈值：一段连续无支撑的全部取样点都落在上一层某个 <c>; CP EMPTY GRID</c> 区段的塔挤出包围盒内时，阈值改为 min(<c>wipe_tower_bridging</c>,
/// <c>machine.tower_bridging_max_mm</c>)；配置缺该键或不可解析时不改。</para>
/// <para>首层床面支撑：第 1 个 <c>;LAYER_CHANGE</c> 层内，床面按顶高 max(<c>z_offset</c>, 0) 计入每个取样点的候选；原版原生校验器的 X-AIR 自第 2 层起查，本条仍更严。</para>
/// <para>X-AIR.2 逐点悬空（同原版 X-AIR check_air，先判后记）：与 X-AIR.0 并行，任一命中即拦截。自第 2 个 <c>;LAYER_CHANGE</c> 起的塔挤出沿 XY 每 ½ 格边取样、Z 插值；
/// 每个取样点取格心距 ≤ <c>air_search_mm</c> + 0.7072 × 格边内的最大已打印顶高 s，Z − s &gt; 1.5 × H_eff + <c>air_mm</c> → 拦截（原版用 ;HEIGHT: 原值，H_eff ≤ 原值，偏严）。
/// 可确定的圆弧沿弧折成弦长 ≤ ¼ mm 的短弦，逐弦按直线判、按直线记入格网（同原版沿弧取样）；XY 或 Z 未知的圆弧仍按包围盒内每格判、不记作支撑（偏严）。层高未知即拦截。</para>
/// <para>X-AIR.2 塔稀疏区放宽（同 X-AIR.0 的塔稀疏区阈值，负责人 12-11）：直线塔挤出连续无支撑的取样点（可跨运动）组成一段，段内的点先挂起；
/// 段落到有支撑的取样点上结束、全部点都在上一层同一个 <c>; CP EMPTY GRID</c> 区段包围盒内、且段长 + 2 × 取支撑半径（<c>air_search_mm</c> + 半格对角线）
/// ≤ min(<c>wipe_tower_bridging</c>, <c>machine.tower_bridging_max_mm</c>) 时，是搭在稀疏格子线之间的桥（原版照写，Orca / Bambu 同），不报；
/// 否则挂起的点照报。圆弧折出的弦不放宽，段到层末仍未落到支撑上照报，配置缺该键时不放宽。</para>
/// <para>子层塔行（照原版；<see cref="JobLimits.MixedSublayer"/> 或 <see cref="JobLimits.LocalZSublayer"/>）：原版子层换刀在子层 Z 进塔，该层塔行低于本层 <c>;Z:</c>，下一层塔行压在其上。
/// 上一层塔挤出低于其 <c>;Z:</c> 的最大深度 d（只计 d &lt; 该层 H_eff 的）记下，本层 X-AIR.0 的支撑下限放宽为 喷嘴 Z − 层高 − <c>air_mm</c> − d；不开子层时 d 为 0。</para>
/// <para>type1 塔稀疏层（<see cref="JobLimits.Type1Tower"/>）：原版 type1 稀疏层只打塔外墙，其上的换刀擦料线跨在塔墙之间、下方隔几层没有料〔Lix WipeTower.cpp only_generate_out_wall〕。
/// 记下每层塔挤出的包围盒（没有塔挤出的层沿用上一个有塔挤出的层）；直线塔挤出的取样点落在上一层塔包围盒内时 X-AIR.2 不判该点，X-AIR.0 连续无支撑段的全部无支撑点都在其内时阈值取该包围盒的长边。</para>
/// </summary>
public sealed class TowerAirRule : ValidationRule
{
    private const long AirStepNm = 500_000; // 0.5 mm

    private CellMap<(long Top, long Below)> grid = null!;
    private ClearanceGrid pointGrid = null!;
    private bool pointReported;
    private long cell;
    private long sample;
    private long zSame;
    private long air;
    private long runMax;
    private long run;
    private bool sawTowerExtrusion;
    private bool reported;                      // 判不了的拦截已报：本规则停查（只由拦截类消息置真）
    private bool runReported;                   // 当前这段连续无支撑已报过黄色（遇到有支撑的取样点清除）
    private string runId = "X-AIR.0.run";       // 当前这段报出时的消息号（变体）
    private long pointReportedLine = -1;        // X-AIR.2 已记黄色的运动行（圆弧折出的弦同一行只记一次）

    private readonly List<(string Rule, string MessageId, long Line, Messages.MessageArg[] First, int Count, long Max)> layerHits = [];
    private long? sparseRunMax;                 // 塔稀疏区阈值；null 为不放宽
    private bool subOn;                         // 子层塔行放宽启用（同 V-A.9 (k)）
    private long subDepthCur;                   // 本层塔挤出低于本层 ;Z: 的最大深度（子层带内）
    private long subDepthPrev;                  // 上一层的该深度：本层支撑下限的放宽量
    private long firstLayerBed;                 // 首层床面支撑高度（max(z_offset, 0)）；0 为不计
    private bool runOverSparse = true;          // 当前连续无支撑段的取样点是否全在上一层同一个稀疏区段内
    private bool type1;                         // type1 塔作业（type1 塔稀疏层来源）
    private (long X0, long Y0, long X1, long Y1) t1Cur = EmptyBox, t1Prev = EmptyBox;   // 本层 / 上一个有塔挤出的层的塔挤出包围盒
    private bool runOverT1 = true;              // 当前连续无支撑段的取样点是否全在上一层 type1 塔包围盒内
    private static readonly (long X0, long Y0, long X1, long Y1) EmptyBox = (long.MaxValue, long.MaxValue, long.MinValue, long.MinValue);
    private bool inArc;                         // 正在逐弦处理一条圆弧（OnMove 折弦）
    private ArcPass arcPass = ArcPass.Both;     // 折弦时先只判、后只记

    private enum ArcPass : byte
    {
        Both,
        CheckOnly,
        RecordOnly,
    }
    private readonly List<int> runGrids = [];   // 仍包含该段全部无支撑取样点的上一层稀疏区段

    // X-AIR.2 塔稀疏区放宽（见类说明）：逐点悬空的连续无支撑段。段内的点先挂起，段以有支撑的点结束、全程在上一层同一稀疏区段内且
    // 估算跨度（段长 + 两端各一个取支撑半径）不超过塔稀疏区阈值时丢弃（搭在稀疏格子线之间的桥）；否则照常记黄色。
    private bool pRunOn;                        // 正在一段逐点无支撑段中
    private bool pRunConfirmed;                 // 本段已确定要报（出了稀疏区段、超了阈值，或是圆弧）
    private bool pRunGridOk;                    // 本段至今的点都在上一层同一稀疏区段内
    private long pRunLen;                       // 本段已走过的长度（相邻无支撑取样点的距离之和）
    private long pRunLastX, pRunLastY;
    private readonly List<int> pRunGrids = [];
    private bool pRunGridsSet;
    private readonly List<(long Line, long X, long Y, long Z, long S, long Allowed)> pPending = [];
    private bool runGridsSet;                   // 候选区段是否已由该段第一个无支撑点定下
    private bool inGrid;
    private List<(long X0, long Y0, long X1, long Y1)> prevGrids = [];
    private List<(long X0, long Y0, long X1, long Y1)> curGrids = [];

    public override string Id => "X-AIR.0";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var r = context.Rules;
        cell = r.Machine("cell_mm").Micros;
        sample = r.Machine("sample_mm").Micros;
        zSame = r.Tolerance("z_same_mm").Micros;
        air = r.Tolerance("air_mm").Micros;
        runMax = r.Tolerance("air0_run_mm").Micros;
        sparseRunMax = context.Limits.WipeTowerBridging is GcodeNumber wb ? Math.Min(wb.Micros, r.Machine("tower_bridging_max_mm").Micros) : null;
        firstLayerBed = context.Limits.FirstLayerBedNm;
        subOn = context.Limits.MixedSublayer || context.Limits.LocalZSublayer;
        subDepthCur = subDepthPrev = 0;
        type1 = context.Limits.Type1Tower;
        t1Cur = t1Prev = EmptyBox;
        var area = context.Limits.PrintableArea;
        grid = new CellMap<(long Top, long Below)>(area.MinX, area.MinY, area.MaxX, area.MaxY, cell);
        pointGrid = new ClearanceGrid(area, r.Machine("reach_cell_mm").Micros, r.Machine("reach_origin_mm").Micros, r.Machine("air_search_mm").Micros, 0);
        pointReported = false;
        runReported = false;
        pointReportedLine = -1;
        layerHits.Clear();
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        switch (Markers.Classify(line, out _))
        {
            case MarkerKind.LayerChange:
                EndPointRun(context, supportedEnd: false);   // 段到层末仍没落到支撑上：挂起的点照报
                FlushLayerHits(context);
                (prevGrids, curGrids) = (curGrids, prevGrids);
                curGrids.Clear();
                inGrid = false;
                runOverSparse = false;   // 跨层的连续无支撑段不放宽（区段编号随层轮换）
                runOverT1 = run == 0;    // 跨层的连续无支撑段不放宽；新层从头起的段按本层上一层的包围盒判
                if (t1Cur.X0 <= t1Cur.X1)
                {
                    (t1Prev, t1Cur) = (t1Cur, EmptyBox);   // 没有塔挤出的层（压缩塔跳过的稀疏层）不换：仍取上一个有塔挤出的层
                }
                subDepthPrev = subDepthCur;
                subDepthCur = 0;
                break;
            case MarkerKind.EmptyGridStart:
                inGrid = true;
                curGrids.Add((long.MaxValue, long.MaxValue, long.MinValue, long.MinValue));
                break;
            case MarkerKind.EmptyGridEnd:
                inGrid = false;
                break;
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (move.Arc is { Status: ArcStatus.Determinable } arc && move.Start.X is long asx && move.Start.Y is long asy && move.End.X is long aex && move.End.Y is long aey
            && move.Start.Z is long asz && move.End.Z is long aez
            && GridMath.ArcPolyline(asx, asy, aex, aey, arc, AirStepNm / 2) is { } chord)
        {
            long n = chord.Count - 1;
            inArc = true;   // 圆弧不放宽（塔稀疏区阈值）、不计入稀疏区包围盒，同此前圆弧口径
            foreach (ArcPass pass in (ReadOnlySpan<ArcPass>)[ArcPass.CheckOnly, ArcPass.RecordOnly])
            {
                arcPass = pass;
                for (int k = 1; k <= n; k++)
                {
                    var a = new Position3(chord[k - 1].X, chord[k - 1].Y, GridMath.Lerp(asz, aez - asz, k - 1, n));
                    var b = new Position3(chord[k].X, chord[k].Y, GridMath.Lerp(asz, aez - asz, k, n));
                    OnMove(context, move with { Start = a, End = b, Arc = null, XyDisplacement = chord[k] != chord[k - 1] });
                }
            }

            arcPass = ArcPass.Both;
            inArc = false;
            return;
        }

        bool xy = move.Start.X is long sx && move.Start.Y is long sy && move.End.X is long ex && move.End.Y is long ey
            && GridMath.InGrid(sx) && GridMath.InGrid(sy) && GridMath.InGrid(ex) && GridMath.InGrid(ey);
        bool towerExtrusion = move.IsExtrusion && Sections.IsTowerExtrusion(context.State) && Sections.InLayerRegion(context, move.Line)
            && move.Arc is not { Status: ArcStatus.Rejected };
        if (inGrid && towerExtrusion && xy && move.Arc is null && !inArc)
        {
            var b = curGrids[^1];
            long ax = move.Start.X!.Value, ay = move.Start.Y!.Value, bx = move.End.X!.Value, by = move.End.Y!.Value;
            curGrids[^1] = (Math.Min(b.X0, Math.Min(ax, bx)), Math.Min(b.Y0, Math.Min(ay, by)), Math.Max(b.X1, Math.Max(ax, bx)), Math.Max(b.Y1, Math.Max(ay, by)));
        }

        if (type1 && towerExtrusion && xy && move.Arc is null && arcPass != ArcPass.CheckOnly)
        {
            long ax = move.Start.X!.Value, ay = move.Start.Y!.Value, bx = move.End.X!.Value, by = move.End.Y!.Value;
            t1Cur = (Math.Min(t1Cur.X0, Math.Min(ax, bx)), Math.Min(t1Cur.Y0, Math.Min(ay, by)), Math.Max(t1Cur.X1, Math.Max(ax, bx)), Math.Max(t1Cur.Y1, Math.Max(ay, by)));
        }

        if (move.IsExtrusion && Sections.IsTowerExtrusion(context.State) && !Sections.InFinishRegion(context, move.Line))
        {
            sawTowerExtrusion = true;

            // 子层塔行：低于本层 ;Z: 且在子层带内（深度 < 本层 H_eff）的塔挤出，记下深度。
            if (subOn && context.State.LayerZ is long lz && move.End.Z is long tz && tz < lz - zSame
                && context.State.LayerHeight is long lmark && HEff(context, lmark) is long lh && lz - tz < lh)
            {
                subDepthCur = Math.Max(subDepthCur, lz - tz);
            }

            if (!reported && context.State.Layer == 0 && !PrimingOnBed(context, move))
            {
                reported = true;
                context.Report(Id, Severity.Warn /* 判不了只警告：负责人 12-15 批准（D-VAL-004 第 5 项） */, move.Line, "X-AIR.0.before_layer");
            }
        }

        if (arcPass == ArcPass.RecordOnly)
        {
            RecordMove(move, xy);
            return;
        }

        // 连续无支撑长度只在遇到有支撑的取样点时清零；空驶或其他挤出不清零（排查 C11：插一小段空驶不能把悬空线分段躲过阈值，偏严）。
        if (towerExtrusion && !reported)
        {
            Check(context, move, xy);
        }

        if (towerExtrusion && !pointReported && context.State.Layer >= 2)
        {
            CheckPoints(context, move, xy);
        }

        if (arcPass == ArcPass.Both)
        {
            RecordMove(move, xy);
        }
    }

    // 只记直线挤出（可确定圆弧已在 OnMove 折成直线弦）；其余圆弧不记作支撑（少记支撑只会多拦，fail-closed）。
    private void RecordMove(in MoveEvent move, bool xy)
    {
        if (move.IsExtrusion && xy && move.Arc is null && move.End.Z is long rz)
        {
            Record(move.Start.X!.Value, move.Start.Y!.Value, move.End.X!.Value, move.End.Y!.Value, rz);
            if (move.Start.Z is long sz && (move.Start.X != move.End.X || move.Start.Y != move.End.Y))
            {
                pointGrid.RecordLine(move.Start.X!.Value, move.Start.Y!.Value, sz, move.End.X!.Value, move.End.Y!.Value, rz);
            }
        }
    }

    private void CheckPoints(RuleContext context, in MoveEvent move, bool xy)
    {
        if (xy && move.Arc is null && move.Start.X == move.End.X && move.Start.Y == move.End.Y)
        {
            return; // 原地挤出不留线（原版同）
        }

        string? why = null;
        long allowed = 0;
        if (!xy || move.Start.Z is not long sz || move.End.Z is not long ez)
        {
            why = "X-AIR.2.xyz_unknown";
            sz = ez = 0;
        }
        else if (context.State.LayerHeight is not long marked || HEff(context, marked) is not long h)
        {
            why = "X-AIR.2.height";
        }
        else
        {
            allowed = (3 * h / 2) + air;
        }

        if (why is not null)
        {
            pointReported = true;
            context.Report("X-AIR.2", Severity.Warn /* 判不了只警告：负责人 12-15 批准（D-VAL-004 第 5 项） */, move.Line, why);
            return;
        }

        long ax = move.Start.X!.Value, ay = move.Start.Y!.Value, bx = move.End.X!.Value, by = move.End.Y!.Value;
        if (move.Arc is { } arc)
        {
            if (!BoundsRule.TryArcBox(ax, ay, bx, by, arc, out long x0, out long y0, out long x1, out long y1)
                || !GridMath.InGrid(x0) || !GridMath.InGrid(y0) || !GridMath.InGrid(x1) || !GridMath.InGrid(y1))
            {
                pointReported = true;
                context.Report("X-AIR.2", Severity.Warn /* 判不了只警告：负责人 12-15 批准（D-VAL-004 第 5 项） */, move.Line, "X-AIR.2.arc_cells");
                return;
            }

            long top = Math.Max(sz, ez);
            long cellStep = context.Rules.Machine("reach_cell_mm").Micros;
            int arcHits = 0;
            (long X, long Y, long S) arcFirst = default;
            for (long x = x0; x <= x1 + cellStep; x += cellStep)
            {
                for (long y = y0; y <= y1 + cellStep; y += cellStep)
                {
                    long px = Math.Min(x, x1), py = Math.Min(y, y1);
                    long s = pointGrid.HighestForCellOf(px, py);
                    if (top - s > allowed && arcHits++ == 0)
                    {
                        arcFirst = (px, py, s);
                    }
                }
            }

            if (arcHits > 0)
            {
                PointReport(context, move.Line, top, arcFirst.X, arcFirst.Y, arcFirst.S, allowed, "X-AIR.2.air_arc", arcHits);
            }

            return;
        }

        long n = GridMath.Samples(bx - ax, by - ay, Math.Max(1, context.Rules.Machine("reach_cell_mm").Micros / 2));
        int hits = 0;
        (long X, long Y, long Z, long S) first = default;
        for (long k = 0; k <= n; k++)
        {
            long x = GridMath.Lerp(ax, bx - ax, k, n);
            long y = GridMath.Lerp(ay, by - ay, k, n);
            long z = GridMath.Lerp(sz, ez - sz, k, n);
            if (InT1Prev(x, y))
            {
                continue;   // type1 塔稀疏层来源（见类说明）
            }

            long s = pointGrid.Highest(x, y);
            if (z - s <= allowed)
            {
                EndPointRun(context, supportedEnd: true);
                continue;
            }

            if (!pRunOn)
            {
                pRunOn = true;
                pRunConfirmed = inArc || sparseRunMax is null;   // 圆弧不放宽（同 X-AIR.0）；没有塔稀疏区阈值时不放宽
                pRunGridOk = !pRunConfirmed;
                pRunGridsSet = false;
                pRunLen = 0;
                pPending.Clear();
            }
            else
            {
                pRunLen += GridMath.Length(x - pRunLastX, y - pRunLastY);
            }

            (pRunLastX, pRunLastY) = (x, y);
            if (!pRunConfirmed)
            {
                pRunGridOk = pRunGridOk && !inArc && InPrevGrid(x, y, pRunGrids, ref pRunGridsSet);   // 段延续到圆弧折弦上即不放宽
                if (!pRunGridOk || pRunLen + (2 * pointGrid.Reach) > sparseRunMax!.Value)
                {
                    // 不再可能是稀疏区的桥：挂起的点照报（本条运动的并入本条的命中，其余按各自的行报）。
                    pRunConfirmed = true;
                    foreach (var p in pPending)
                    {
                        if (p.Line == move.Line && hits++ == 0)
                        {
                            first = (p.X, p.Y, p.Z, p.S);
                        }
                    }

                    ReportPending(context, move.Line);
                }
                else
                {
                    pPending.Add((move.Line, x, y, z, s, allowed));
                    continue;
                }
            }

            if (hits++ == 0)
            {
                first = (x, y, z, s);
            }
        }

        if (hits > 0)
        {
            PointReport(context, move.Line, first.Z, first.X, first.Y, first.S, allowed, "X-AIR.2.air", hits);
        }
    }

    /// <summary>
    /// 结束当前逐点无支撑段：<paramref name="supportedEnd"/> 为真（落到有支撑的取样点上）且本段未确定要报时，挂起的点是稀疏区的桥，丢弃；
    /// 段到层末或作业末仍没落到支撑上时，挂起的点照报（偏严）。
    /// </summary>
    private void EndPointRun(RuleContext context, bool supportedEnd)
    {
        if (!pRunOn)
        {
            return;
        }

        if (!supportedEnd && !pRunConfirmed)
        {
            ReportPending(context, null);
        }

        pPending.Clear();
        pRunOn = false;
        pRunConfirmed = false;
    }

    /// <summary>挂起的点按运动行分组照报（每行取第一个点、带该行的点数）；<paramref name="skipLine"/> 的点由调用方并入本条运动。报完清空。</summary>
    private void ReportPending(RuleContext context, long? skipLine)
    {
        for (int i = 0; i < pPending.Count;)
        {
            var p = pPending[i];
            int j = i;
            while (j < pPending.Count && pPending[j].Line == p.Line)
            {
                j++;
            }

            if (p.Line != skipLine)
            {
                PointReport(context, p.Line, p.Z, p.X, p.Y, p.S, p.Allowed, "X-AIR.2.air", j - i);
            }

            i = j;
        }

        pPending.Clear();
    }

    /// <summary>塔挤出逐点悬空：黄色警告，不拦打印（原版照写这类塔挤出）。不置 <see cref="pointReported"/>，后面的运动照常检查；同一运动行（圆弧折出的各弦）只报一次。</summary>
    private void PointReport(RuleContext context, long line, long z, long x, long y, long s, long allowed, string messageId, int hits)
    {
        if (line == pointReportedLine)
        {
            return;
        }

        pointReportedLine = line;
        Hit("X-AIR.2", messageId, line, z - s, [("z", RuleText.Mm(z)), ("x", RuleText.Mm(x)), ("y", RuleText.Mm(y)),
            ("below", RuleText.Mm(s)), ("gap", RuleText.Mm(z - s)), ("allowed", RuleText.Mm(allowed)), ("hits", RuleText.Int(hits))]);
    }

    private void Hit(string rule, string messageId, long line, long value, Messages.MessageArg[] first)
    {
        for (int i = 0; i < layerHits.Count; i++)
        {
            if (layerHits[i].MessageId == messageId)
            {
                var h = layerHits[i];
                layerHits[i] = h with { Count = h.Count + 1, Max = Math.Max(h.Max, value) };
                return;
            }
        }

        layerHits.Add((rule, messageId, line, first, 1, value));
    }

    /// <summary>本段已报的消息号的最大值随连续无支撑长度增长。段跨层延续时，新塔层上还没有该消息号的记录：按本层的一次命中记下（行取本条运动），每个塔层的连续悬空都报出。</summary>
    private void Grow(string messageId, long value, long line, long limit)
    {
        for (int i = 0; i < layerHits.Count; i++)
        {
            if (layerHits[i].MessageId == messageId)
            {
                layerHits[i] = layerHits[i] with { Max = Math.Max(layerHits[i].Max, value) };
                return;
            }
        }

        layerHits.Add((Id, messageId, line, [("run", RuleText.Mm(value)), ("max", RuleText.Mm(limit))], 1, value));
    }

    private void FlushLayerHits(RuleContext context)
    {
        foreach (var h in layerHits)
        {
            context.Report(h.Rule, Severity.Warn, h.Line, h.MessageId, [.. h.First, ("count", RuleText.Int(h.Count)), ("worst", RuleText.Mm(h.Max))]);
        }

        layerHits.Clear();
    }

    public override void OnEnd(RuleContext context)
    {
        EndPointRun(context, supportedEnd: false);
        FlushLayerHits(context);
        if (!reported && (context.Structure.TowerSections.Count > 0 || sawTowerExtrusion) && context.State.Layer == 0)
        {
            context.Report(Id, Severity.Warn /* 判不了只警告：负责人 12-15 批准（D-VAL-004 第 5 项） */, 0, "X-AIR.0.no_layer");
        }
    }

    private void Check(RuleContext context, in MoveEvent move, bool xy)
    {
        string? why = null;
        if (context.State.FirstLayerZ is not long z1)
        {
            why = "X-AIR.0.first_z";
        }
        else if (move.End.Z is not long z)
        {
            why = "X-AIR.0.z_unknown";
        }
        else if (FirstLayerCap(context) is not long firstCap)
        {
            why = "X-AIR.0.nozzle";
        }
        else if (z <= Math.Min(z1, firstCap) + zSame)
        {
            // 首层不查。首层高度另以最大喷嘴直径封顶（排查 B5：;Z: 写高时不能把高处的塔挤出都当成首层；比条文严）。
            return;
        }
        else if (context.State.LayerHeight is not long marked)
        {
            why = "X-AIR.0.height";
        }
        else if (HEff(context, marked) is not long h)
        {
            why = "X-AIR.0.nozzle";
        }
        else if (!xy)
        {
            why = "X-AIR.0.xy_unknown";
        }
        else if (move.Arc is { } arc)
        {
            CheckArc(context, move, arc, z, h);
            return;
        }
        else
        {
            CheckSupport(context, move, z, h);
            return;
        }

        reported = true;
        context.Report(Id, Severity.Warn /* 判不了只警告：负责人 12-15 批准（D-VAL-004 第 5 项） */, move.Line, why);
    }

    /// <summary>H_eff = min(当前 ;HEIGHT:, 该头 max_layer_height, 0.75 × 该头喷嘴直径)；当前头未知时取全部头的最小值。没有喷嘴直径数据时为 null（拦截）。</summary>
    internal static long? HEff(RuleContext context, long marked)
    {
        var limits = context.Limits;
        if (limits.NozzleDiameter is not { Length: > 0 } nd)
        {
            return null;
        }

        int? head = context.State.Tool is ToolSelection t ? context.Interpreter.PhysicalOf(t) : null;
        long nozzle = head is int p && p >= 0 && p < nd.Length ? nd[p].Micros : nd.Min(x => x.Micros);
        long cap = (nozzle * 3) / 4;
        if (limits.MaxLayerHeight is { Length: > 0 } ml)
        {
            long m = head is int q && q >= 0 && q < ml.Length ? ml[q].Micros : ml.Min(x => x.Micros);
            if (m > 0)
            {
                cap = Math.Min(cap, m);
            }
        }

        return Math.Min(marked, cap);
    }

    /// <summary>首层高度封顶：全部头中最大的喷嘴直径（首层高于喷嘴直径不是正常写法）。没有数据为 null。</summary>
    /// <summary>
    /// 起打前预挤的床面支撑（对齐原版：预挤在第一个 ;LAYER_CHANGE 之前、首层层顶）：本条运动在成对的预挤区段内（<see cref="Sections.InPriming"/>），不是圆弧，
    /// 起止 Z 都与首层层顶（<see cref="StructureIndex.FirstLayerZ"/>）相差不超过 <c>z_same_mm</c> 且不高于最大喷嘴直径 + <c>z_same_mm</c>（同首层封顶），
    /// 起止 XY 都在床面可打印区（<c>printable_area</c>）内时，按首层床面支撑处理，不判 before_layer。任一条件不满足或读不出（区段缺 END、嵌套、在层区之后，
    /// 首层 Z 未知，Z 偏高，XY 未知或出床）照旧拦截。
    /// </summary>
    private bool PrimingOnBed(RuleContext context, in MoveEvent move)
    {
        var area = context.Limits.PrintableArea;
        return Sections.InPriming(context, move.Line)
            && move.Arc is null && !inArc                          // 圆弧折出的弦也不认
            && context.Structure.FirstLayerZ is long z1
            && FirstLayerCap(context) is long cap
            && move.Start.Z is long zs && move.End.Z is long ze
            && Math.Abs(zs - z1) <= zSame && Math.Abs(ze - z1) <= zSame
            && ze <= cap + zSame && zs <= cap + zSame
            && move.Start.X is long sx && move.Start.Y is long sy && move.End.X is long ex && move.End.Y is long ey
            && !area.IsEmpty && area.InExactRange && area.Contains(sx, sy) && area.Contains(ex, ey);
    }

    private static long? FirstLayerCap(RuleContext context)
    {
        return context.Limits.NozzleDiameter is { Length: > 0 } nd ? nd.Max(x => x.Micros) : null;
    }

    private void CheckArc(RuleContext context, in MoveEvent move, ArcGeometry arc, long z, long h)
    {
        long sx = move.Start.X!.Value, sy = move.Start.Y!.Value, ex = move.End.X!.Value, ey = move.End.Y!.Value;
        if (!GridMath.TryArcCells(sx, sy, ex, ey, arc, cell, out long cx0, out long cy0, out long cx1, out long cy1, out long lengthUpper))
        {
            reported = true;
            context.Report(Id, Severity.Warn /* 判不了只警告：负责人 12-15 批准（D-VAL-004 第 5 项） */, move.Line, "X-AIR.0.arc_cells");
            return;
        }

        long need = z - h - air - subDepthPrev;
        long below = z - zSame;
        long bed = Bed(context);
        for (long cx = cx0; cx <= cx1; cx++)
        {
            for (long cy = cy0; cy <= cy1; cy++)
            {
                if (!Supported(cx, cy, below, need, bed))
                {
                    runOverSparse = false;   // 圆弧不放宽
                    runOverT1 = false;
                    run += lengthUpper;
                    if (run > runMax && !runReported)
                    {
                        runReported = true;
                        runId = "X-AIR.0.arc_run";
                        Hit(Id, "X-AIR.0.arc_run", move.Line, run, [("run", RuleText.Mm(run)), ("max", RuleText.Mm(runMax))]);
                    }
                    else if (runReported)
                    {
                        Grow(runId, run, move.Line, runMax);
                    }

                    return;
                }
            }
        }

        run = 0;
        runReported = false;
        runOverSparse = true;
        runOverT1 = true;
        runGridsSet = false;
    }

    private void CheckSupport(RuleContext context, in MoveEvent move, long z, long h)
    {
        long need = z - h - air - subDepthPrev;
        long below = z - zSame;
        long sx = move.Start.X!.Value, sy = move.Start.Y!.Value, ex = move.End.X!.Value, ey = move.End.Y!.Value;
        long n = GridMath.Samples(ex - sx, ey - sy, AirStepNm);
        long step = GridMath.Length(ex - sx, ey - sy) / n;
        long bed = Bed(context);
        for (long k = 0; k <= n; k++)
        {
            long x = GridMath.Lerp(sx, ex - sx, k, n);
            long y = GridMath.Lerp(sy, ey - sy, k, n);
            if (Supported(GridMath.FloorDiv(x, cell), GridMath.FloorDiv(y, cell), below, need, bed))
            {
                run = 0;
                runReported = false;
                runOverSparse = true;
                runOverT1 = true;
                runGridsSet = false;
                continue;
            }

            runOverSparse &= !inArc && InPrevGrid(x, y);
            runOverT1 &= InT1Prev(x, y);
            if (k > 0)
            {
                run += step;
            }

            long limit = runOverSparse && sparseRunMax is long sm ? sm : runMax;
            string id = limit == runMax ? "X-AIR.0.run" : "X-AIR.0.run_sparse";
            if (runOverT1 && T1Span() > limit)
            {
                limit = T1Span();
                id = "X-AIR.0.run_type1";
            }

            if (run > limit && !runReported)
            {
                runReported = true;
                runId = id;
                Hit(Id, id, move.Line, run, [("run", RuleText.Mm(run)), ("max", RuleText.Mm(limit))]);
            }
            else if (runReported)
            {
                Grow(runId, run, move.Line, limit); // 同一段继续累加：记下本层最长的连续无支撑长度
            }
        }
    }

    /// <summary>上一层 type1 塔包围盒的长边（墙到墙的跨度上限）。</summary>
    private long T1Span() => Math.Max(t1Prev.X1 - t1Prev.X0, t1Prev.Y1 - t1Prev.Y0);

    /// <summary>type1 作业中直线（非圆弧折弦）取样点是否在上一层塔挤出包围盒内（type1 塔稀疏层来源，见类说明）。</summary>
    private bool InT1Prev(long x, long y) =>
        type1 && !inArc && x >= t1Prev.X0 && x <= t1Prev.X1 && y >= t1Prev.Y0 && y <= t1Prev.Y1;

    /// <summary>取样点是否与本段此前的无支撑点同在某个上一层稀疏区段包围盒内：段的第一个无支撑点定下候选区段（全部包含它的），之后逐点剔除不含该点的区段，候选为空即不放宽。</summary>
    private bool InPrevGrid(long x, long y) => InPrevGrid(x, y, runGrids, ref runGridsSet);

    private bool InPrevGrid(long x, long y, List<int> runGrids, ref bool runGridsSet)
    {
        static bool In((long X0, long Y0, long X1, long Y1) b, long x, long y) => x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1;
        if (!runGridsSet)
        {
            runGridsSet = true;
            runGrids.Clear();
            for (int i = 0; i < prevGrids.Count; i++)
            {
                if (In(prevGrids[i], x, y))
                {
                    runGrids.Add(i);
                }
            }

            return runGrids.Count > 0;
        }

        int kept = 0;
        for (int i = 0; i < runGrids.Count; i++)
        {
            int g = runGrids[i];
            if (g < prevGrids.Count && In(prevGrids[g], x, y))
            {
                runGrids[kept++] = g;
            }
        }

        runGrids.RemoveRange(kept, runGrids.Count - kept);
        return kept > 0;
    }

    /// <summary>本层的床面顶高候选：只在第 1 个 <c>;LAYER_CHANGE</c> 层内、<c>z_offset</c> 为正时取 max(<c>z_offset</c>, 0)，否则不计（long.MinValue）。</summary>
    private long Bed(RuleContext context) => context.State.Layer == 1 && firstLayerBed > 0 ? firstLayerBed : long.MinValue;

    private bool Supported(long cx, long cy, long strictlyBelow, long need, long bed)
    {
        // 床面候选同样按单侧比较：只认严格低于"喷嘴 Z − z_same_mm"的顶高。
        long best = bed < strictlyBelow ? bed : long.MinValue;
        for (long dx = -1; dx <= 1; dx++)
        {
            for (long dy = -1; dy <= 1; dy++)
            {
                if (!grid.TryGetValue(GridMath.Key(cx + dx, cy + dy), out var t))
                {
                    continue;
                }

                // 单侧比较：只认严格低于"喷嘴 Z − z_same_mm"的顶高；先看顶高，不满足再看其下一层的顶高。
                long? s = t.Top < strictlyBelow ? t.Top : (t.Below < strictlyBelow ? t.Below : null);
                if (s is long v && v > best)
                {
                    best = v;
                }
            }
        }

        return best != long.MinValue && best >= need;
    }

    private void Record(long sx, long sy, long ex, long ey, long z)
    {
        // 同一条运动的 z 不变，同一格的再次更新不改变记录（幂等），相邻取样点同格时只更新一次。
        long n = GridMath.Samples(ex - sx, ey - sy, sample);
        long lastKey = 0;
        for (long k = 0; k <= n; k++)
        {
            long x = GridMath.Lerp(sx, ex - sx, k, n);
            long y = GridMath.Lerp(sy, ey - sy, k, n);
            long key = GridMath.Key(GridMath.FloorDiv(x, cell), GridMath.FloorDiv(y, cell));
            if (k > 0 && key == lastKey)
            {
                continue;
            }

            lastKey = key;
            ref var t = ref grid.GetValueRefOrAddDefault(key, out bool exists);
            if (!exists)
            {
                t = (z, long.MinValue);
                continue;
            }

            if (z > t.Top + zSame)
            {
                t = (z, t.Top);
            }
            else if (z >= t.Top - zSame)
            {
                t = (Math.Max(t.Top, z), t.Below);
            }
            else
            {
                t = (t.Top, Math.Max(t.Below, z));
            }
        }
    }
}
