using System.Linq;
using System.Collections.Generic;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>温度【安全】：V-B.1–5、V-B.8。V-B.3 / V-B.4 适用于一切 E 增量 &gt; 0 的运动，同一状态（工具、目标、等待）下只报第一条，状态变化后重新计。</summary>
public sealed class TemperatureRule : ValidationRule
{
    private long hotendMax;
    private long bedMax;
    private long minExtrude;
    private long settle;
    private long tempTol;
    private int maxConcurrent;
    private int lastUnsettledCount;
    private bool recountAfterWait;
    private bool coldReported;
    private bool unsettledReported;
    private CommandSet warnV_B_8 = new([]);
    private CommandSet tempMacros = new([]);

    public override string Id => "V-B";

    public override RuleScope Scope => RuleScope.Safety;

    private CommandSet? preheatMacros;

    public override void OnBegin(RuleContext context)
    {
        var r = context.Rules;
        hotendMax = r.Machine("hotend_max_c").Micros;
        bedMax = r.Machine("bed_max_c").Micros;
        minExtrude = r.Machine("min_extrude_temp_c").Micros;
        settle = r.Machine("heat_settle_c").Micros;
        tempTol = r.Tolerance("temp_c").Micros;
        var warn = new List<string>();
        foreach (var kv in r.WarnCommands)
        {
            if (kv.Value == "V-B.8")
            {
                warn.Add(kv.Key);
            }
        }

        warnV_B_8 = new CommandSet(warn);
        tempMacros = new CommandSet([.. r.PreheatBoundedCommands, .. r.TempUnknownCommands]);
        preheatMacros = new CommandSet(r.PreheatBoundedCommands);
        if (!r.Machine("max_concurrent_heating").TryGetInt32(out maxConcurrent))
        {
            throw new Data.ValRulesFormatException("machine.max_concurrent_heating must be an integer");
        }
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (recountAfterWait)
        {
            lastUnsettledCount = context.State.CountHeatingUnsettled(settle);
            recountAfterWait = false;
        }

        if (!line.IsMalformed && preheatMacros!.Contains(line) && line.TryGetExtendedParameter("TEMP"u8, out var tv)
            && GcodeNumber.TryParse(tv, out var t) && t.Micros > hotendMax)
        {
            // 放行路径排查 B11（偏严）：预热即加热，TEMP 超过喷头额定按 V-B.1 拦截，不等挤出。
            context.Report("V-B.1", Severity.Block, line.LineNumber, "V-B.1.preheat", ("command", line.CommandName), ("target", RuleText.Num(t)), ("max", RuleText.Mm(hotendMax)));
        }

        if (!line.IsMalformed && tempMacros.Contains(line))
        {
            ResetEpisode();
        }

        if (!line.IsMalformed && warnV_B_8.Contains(line))
        {
            context.Report("V-B.8", Severity.Warn, line.LineNumber, "V-B.8", ("command", line.CommandName));
            recountAfterWait = true;
            ResetEpisode();
        }
    }

    public override void OnHeater(RuleContext context, in HeaterEvent heater)
    {
        long t = heater.Target.Micros;
        if (heater.IsBed)
        {
            if (t > bedMax)
            {
                context.Report("V-B.1", Severity.Block, heater.Line, "V-B.1.bed", ("target", RuleText.Num(heater.Target)), ("max", RuleText.Mm(bedMax)));
            }
        }
        else
        {
            if (t > hotendMax)
            {
                context.Report("V-B.1", Severity.Block, heater.Line, "V-B.1.hotend", ("target", RuleText.Num(heater.Target)), ("max", RuleText.Mm(hotendMax)));
            }

            if (heater.RWithoutS)
            {
                context.Report("V-B.2", Severity.Block, heater.Line, "V-B.2");
            }

            CheckFilamentMax(context, heater, t);
        }

        int count = context.State.CountHeatingUnsettled(settle);
        if (count > maxConcurrent && lastUnsettledCount <= maxConcurrent)
        {
            context.Report("V-B.5", Severity.Warn, heater.Line, "V-B.5", ("count", RuleText.Int(count)), ("max", RuleText.Int(maxConcurrent)));
        }

        lastUnsettledCount = count;
        ResetEpisode();
    }

    public override void OnToolChange(RuleContext context, in ToolChangeEvent change) => ResetEpisode();

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (move.EDelta <= 0)
        {
            return;
        }

        var s = context.State;
        if (s.Tool is not ToolSelection tool)
        {
            ReportCold(context, move.Line, "V-B.3.tool_unknown");
            return;
        }

        int? physical = context.Interpreter.PhysicalOf(tool);
        long? target = physical is int p ? s.HotendTarget(p) : null;
        if (target is not long tv)
        {
            if (physical is int ph && s.HotendUpperBound(ph) is long bound && bound >= minExtrude)
            {
                if (!unsettledReported)
                {
                    unsettledReported = true;
                    context.Report("V-B.4", Severity.Block, move.Line, "V-B.4.after_preheat", ("tool", RuleText.Int(tool.Number)), ("max", RuleText.Mm(bound)));
                }

                return;
            }

            ReportCold(context, move.Line, "V-B.3.unknown", ("tool", RuleText.Int(tool.Number)));
            return;
        }

        if (tv < minExtrude)
        {
            ReportCold(context, move.Line, "V-B.3.min_extrude", ("tool", RuleText.Int(tool.Number)), ("target", RuleText.Mm(tv)), ("min", RuleText.Mm(minExtrude)));
            return;
        }

        if (s.HotendHeatingUnsettled(physical!.Value, settle) && !unsettledReported)
        {
            unsettledReported = true;
            long? w = s.HotendWaited(physical.Value);
            if (w is long wv)
            {
                context.Report("V-B.4", Severity.Block, move.Line, "V-B.4.unsettled", ("tool", RuleText.Int(tool.Number)), ("target", RuleText.Mm(tv)), ("waited", RuleText.Mm(wv)));
            }
            else
            {
                context.Report("V-B.4", Severity.Block, move.Line, "V-B.4.never_waited", ("tool", RuleText.Int(tool.Number)), ("target", RuleText.Mm(tv)));
            }
        }
    }

    /// <summary>V-B.6：对逻辑号 n 设定的 S &gt; <c>nozzle_temperature_range_high[n]</c> + <c>tolerances.temp_c</c> →
    /// 警告；无该配置时跳过。耗材不确定时用全部耗材上限的最小值比较。</summary>
    private void CheckFilamentMax(RuleContext context, in HeaterEvent heater, long target)
    {
        var high = context.Limits.NozzleTemperatureRangeHigh;
        if (high is null || high.Length == 0)
        {
            return;
        }

        long limit = long.MaxValue;
        int which = -1;
        bool determined = heater.Tool is { } t && (t.Physical || t.Number < high.Length);
        for (int n = 0; n < high.Length; n++)
        {
            bool applies = !determined || heater.Tool!.Value switch
            {
                { Physical: true } p => context.Interpreter.PhysicalOf(new ToolSelection(n, false)) == p.Number,
                { } l => l.Number == n,
            };

            if (applies && high[n].Micros < limit)
            {
                limit = high[n].Micros;
                which = n;
            }
        }

        if (which < 0)
        {
            // A0 物理头没有任何逻辑号映射到它：耗材不确定，取全部耗材上限的最小值。
            for (int n = 0; n < high.Length; n++)
            {
                if (high[n].Micros < limit)
                {
                    limit = high[n].Micros;
                    which = n;
                }
            }

            determined = false;
        }

        if (target > limit + tempTol)
        {
            // 警告：原版只在编辑温度时提示一次超出推荐范围，切片、导出、发送都不查；热端 300 °C 上限由 V-B.1 拦。
            context.Report("V-B.6", Severity.Warn, heater.Line, determined ? "V-B.6.tool" : "V-B.6.uncertain", ("tool", RuleText.Int(which)), ("target", RuleText.Mm(target)), ("max", RuleText.Num(high[which])));
        }
    }

    private void ReportCold(RuleContext context, long line, string messageId, params Messages.MessageArg[] args)
    {
        if (coldReported)
        {
            return;
        }

        coldReported = true;
        context.Report("V-B.3", Severity.Block, line, messageId, args);
    }

    private void ResetEpisode()
    {
        coldReported = false;
        unsettledReported = false;
    }
}
