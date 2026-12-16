using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Validation.FileStructure;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// V-B.7（警告【安全】，两种模式）：对某逻辑号设定过 S &gt; 0（<c>M104/M109</c> 的 <c>T</c> 参数或当前工具），
/// 而全文件该号从无挤出（G-code 中 E 增量 &gt; 0 的运动）。以 <c>A0</c> 物理号加热的不计（不是逻辑号）。每个逻辑号一条，行号取第一次加热。
/// 只警告：原版写不出、只查我方写出器缺陷，负责人 12-15 批准（D-VAL-004 第 5 项：只警告，测试也不拦）。
/// </summary>
public sealed class UnusedHeatRule : ValidationRule
{
    private readonly SortedDictionary<int, long> heated = new();
    private readonly HashSet<int> extruded = [];

    public override string Id => "V-B.7";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnHeater(RuleContext context, in HeaterEvent heater)
    {
        if (!heater.IsBed && heater.Target.Micros > 0 && heater.Tool is { Physical: false } t && t.Number >= 0)
        {
            heated.TryAdd(t.Number, heater.Line);
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (move.EDelta > 0 && context.State.Tool is { Physical: false } t)
        {
            extruded.Add(t.Number);
        }
    }

    public override void OnEnd(RuleContext context)
    {
        foreach ((int n, long line) in heated)
        {
            if (!extruded.Contains(n))
            {
                context.Report(Id, Severity.Warn, line, "V-B.7", ("tool", RuleText.Int(n)));
            }
        }
    }
}

/// <summary>
/// X-RETRACT.3 的拦截档（<c>full</c> 与 <c>safety-only</c> 都运行，【安全】）：逐层区、塔段外，只含 E 的正向运动的 E 增量 − 该工具此前的回抽深度
/// （超出量）&gt; <c>rules.tolerances.restart_block_mm</c>（2.0 mm）→ 拦截。警告档（超出 <c>retract_restart_extra</c> + <c>restart_mm</c>）尚未实现。
/// D-VAL-004 实施时保持拦截、未随第 5 项降级：原地多挤正是 2026-11-14 真机 P2b 撞件的成因（料架起挤恢复多挤 r_in，逐层堆料球、第 9 层撞件，D-TWL-003 第 4 节），
/// 机头碰撞仿真看不到堆料，本条是唯一的拦截；待负责人另定。
/// 回抽深度按工具（X-RETRACT.2 的同一键）记录上一条运动之后的值。
/// S6 例外（照原版）：带 FORCE 的料架起挤宏之后同一工具的第一条带 E 的运动若只含 E，超出量按宏执行前的回抽深度算
/// （原版 S6 后照常恢复换出时的 r_in〔Core U1TCO/Prime.cpp〕），即 E 增量 − max(此前深度, 宏前深度)；其余照旧。
/// </summary>
public sealed class RefillBlockRule : ValidationRule
{
    private readonly Dictionary<int, long> depth = new();
    private long blockMicros;

    public override string Id => "X-RETRACT.3";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context) => blockMicros = context.Rules.Tolerance("restart_block_mm").Micros;

    /// <summary>没有 ;LAYER_CHANGE 的文件本条不运行，报告中写明（警告，不设兜底）。</summary>
    public override void OnEnd(RuleContext context)
    {
        if (context.State.Layer == 0)
        {
            context.Report(Id, Severity.Warn, 0, "X-RETRACT.3.not_run");
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        var s = context.State;
        int key = s.CurrentRetractKey;
        long before = depth.TryGetValue(key, out long d) ? d : 0;
        if (move.EDelta > 0 && !move.AxesGiven && s.Layer >= 1 && !InTower(context.Structure, move.Line))
        {
            long excess = move.EDelta - before;   // S6 恢复例外已撤销：Core 形态的 G1 E{r_in} 恢复在此被拦
            if (excess > blockMicros)
            {
                context.Report(Id, Severity.Block, move.Line, "X-RETRACT.3.excess", ("excess", RuleText.Mm(excess)), ("max", RuleText.Mm(blockMicros)));
            }
        }

        depth[key] = s.Retracted;
    }

    private static bool InTower(StructureIndex structure, long line)
    {
        foreach (Section t in structure.TowerSections)
        {
            if (line > t.Start && (t.End < 0 || line < t.End))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// V-B.10（警告；<c>u1tco_heater_planner</c> 列入 <c>switches_with_rules</c> 的前提之一）：
/// 某物理头停靠期间（自换出到下一次换入，或到文件结束），目标温度 ≥ 该头当前耗材打印温度（<c>nozzle_temperature</c>）− 30 °C 且持续时间
/// &gt; <c>rules.machine.hold_max_s</c>（600 s）。每次停靠最多报一条。
/// 时间：暂按 Σ 路径长度 ÷ 进给（只含 E 的运动按 E 的进给）+ G4 停顿，不计加减速与等温——是时长的下界，偏宽，作为警告档可接受。
/// 耗材不确定时取全部耗材中最低的打印温度（门限最低，偏严）。
/// </summary>
public sealed class DockedHoldRule : ValidationRule
{
    private const long ThirtyC = 30_000_000L;
    private readonly SortedDictionary<int, (int? Filament, double HotSince)> docked = new();
    private readonly HashSet<int> reported = [];
    private double clock;
    private double holdMax;
    private long[] printTemp = [];
    private int? activeHead;

    public override string Id => "V-B.10";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        holdMax = context.Rules.Machine("hold_max_s").Micros / 1_000_000.0;
        if (context.Config is { } c && c.TryGetNumbers("nozzle_temperature", out var t))
        {
            printTemp = [.. t.Select(x => x.Micros)];
        }
    }

    public override void OnLine(RuleContext context, Parsing.GcodeLine line)
    {
        if (!line.IsMalformed && line.Kind == Parsing.CommandKind.Standard && line.Letter == 'G' && line.Code == 4)
        {
            if (line.TryGetValue('P', out var ms))
            {
                clock += ms.Micros / 1_000_000.0 / 1000.0;
            }
            else if (line.TryGetValue('S', out var sec))
            {
                clock += sec.Micros / 1_000_000.0;
            }
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (move.Feed is long f && f > 0)
        {
            double len = 0;
            if (move.Start.X is long x0 && move.Start.Y is long y0 && move.End.X is long x1 && move.End.Y is long y1)
            {
                double dx = (x1 - x0) / 1e6, dy = (y1 - y0) / 1e6;
                double dz = move.Start.Z is long z0 && move.End.Z is long z1 ? (z1 - z0) / 1e6 : 0;
                len = move.Arc is { Status: ArcStatus.Determinable } arc && (arc.I != 0 || arc.J != 0)
                    ? FlowRule.ArcLength(arc, dx, dy, dz) // 圆弧按弧长
                    : Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            }

            if (len <= 0)
            {
                len = Math.Abs(move.EDelta) / 1e6;
            }

            clock += len / (f / 1e6 / 60.0);
        }

        Check(context, move.Line);
    }

    public override void OnToolChange(RuleContext context, in ToolChangeEvent change)
    {
        if (!change.Executes)
        {
            return;
        }

        Check(context, change.Line);
        int? next = change.Kind == ToolChangeKind.Logical && change.Number >= 0 ? context.Interpreter.PhysicalOf(new ToolSelection(change.Number, false)) : null;
        if (activeHead is int prev && prev != next && !docked.ContainsKey(prev))
        {
            int? filament = change.Previous is { Physical: false } pt ? pt.Number : null;
            docked[prev] = (filament, double.NaN);
        }

        if (next is int n)
        {
            docked.Remove(n);
            reported.Remove(n);
        }
        else
        {
            // 换入的头无法确定：全部停靠记录作废（偏宽，但其后的挤出由 V-B.3 / V-A.5 拦截）。
            docked.Clear();
        }

        activeHead = next;
    }

    public override void OnEnd(RuleContext context) => Check(context, 0);

    private void Check(RuleContext context, long line)
    {
        foreach (int head in docked.Keys.ToList())
        {
            var (filament, hotSince) = docked[head];
            long? target = context.State.HotendTarget(head);
            long threshold = (filament is int fl && fl >= 0 && fl < printTemp.Length ? printTemp[fl] : (printTemp.Length > 0 ? printTemp.Min() : long.MaxValue)) - ThirtyC;
            bool hot = target is long tv && tv >= threshold;
            if (!hot)
            {
                docked[head] = (filament, double.NaN);
                continue;
            }

            if (double.IsNaN(hotSince))
            {
                docked[head] = (filament, clock);
                continue;
            }

            if (clock - hotSince > holdMax && reported.Add(head))
            {
                context.Report(Id, Severity.Warn, line, "V-B.10", ("head", RuleText.Int(head)), ("seconds", ((long)(clock - hotSince)).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("max", RuleText.Mm(context.Rules.Machine("hold_max_s").Micros)));
            }
        }
    }
}
