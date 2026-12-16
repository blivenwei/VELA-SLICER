using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// 换刀【安全】：V-A.1–6。"换刀"为工具号改变的 <c>T{n}</c>（当前工具未知时任何执行的 <c>T</c>）与 <c>SM_PRINT_PREEXTRUDE_FILAMENT</c>；H_max 为全部挤出运动（含模板展开文本）终点 Z 的最大值。
/// 换头宏之后当前工具未知（由 <see cref="Interpreter"/> 置未知）；任一会移动的宏之后执行的同号 T 也做换刀检查（<see cref="ToolChangeEvent.NeedsToolChangeCheck"/>），工具身份不变。
/// V-A.7：对象片段（<c>EXCLUDE_OBJECT_START</c> … <c>END</c>）内的 T 类命令词或 <c>M109</c>，警告。收窄（照原版）：片段内的 T 之后到 END 没有 X / Y / Z 运动、没有正向 E，
/// 且 END 之后紧接（只隔空行与注释）下一个 <c>EXCLUDE_OBJECT_START</c> 时，这条 T 不报——原版无塔换刀把换刀留在片段内、END 推迟到下一片段开头〔Lix GCode.cpp set_extruder〕。
/// 其余照旧拦截：其间有运动或挤出、另一个 T、文件结束或别的命令先于 START。
/// </summary>
public sealed class ToolChangeRule : ValidationRule
{
    private const string PreExtrude = Interpreter.PreExtrudeName;

    private long clearMin;
    private long yMax;
    private bool pending;
    private bool xGiven;
    private bool yGiven;
    private long pendingSince;

    // V-A.7 收窄：片段内的 T 待判（行号、片段名）；END 已到、等紧接的 START。
    private (long Line, string Object)? heldTool;
    private bool heldEnded;

    public override string Id => "V-A";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        clearMin = context.Rules.Machine("tc_clear_min_mm").Micros;
        yMax = context.Rules.Machine("tc_y_max_mm").Micros;
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (heldTool is { } ht && line.Kind != CommandKind.None)
        {
            if (heldEnded)
            {
                if (!line.IsMalformed && line.IsExtended("EXCLUDE_OBJECT_START"))
                {
                    heldTool = null; // 原版写法：END 紧接下一个 START
                }
                else
                {
                    ReportHeld(context);
                }
            }
            else if (!line.IsMalformed && line.IsExtended("EXCLUDE_OBJECT_END"))
            {
                heldEnded = true;
            }
            else if (!line.IsMalformed && line.IsExtended("EXCLUDE_OBJECT_START"))
            {
                ReportHeld(context);
            }
        }

        if (line.Kind == CommandKind.Extended && !line.IsMalformed && line.CommandName == PreExtrude)
        {
            var s = context.State;
            CheckChange(context, line.LineNumber, PreExtrude, s.Position, s.Hmax, s.HmaxUncertain, isT: false);
            StartPending(line.LineNumber);
        }
    }

    public override void OnToolChange(RuleContext context, in ToolChangeEvent change)
    {
        string word = change.Number < 0 ? "T" : (change.LeadingZero ? "T0…" : "T" + RuleText.Int(change.Number));
        if (change.Kind == ToolChangeKind.NotExecuted)
        {
            context.Report("V-A.5", Severity.Block, change.Line, change.Number < 0 ? "V-A.5.no_number" : (change.LeadingZero ? "V-A.5.leading_zero" : "V-A.5.bad_a"));
        }
        else if (change.Kind == ToolChangeKind.Physical)
        {
            context.Report("V-A.5", Severity.Block, change.Line, "V-A.5.physical", ("command", word));
        }

        // 号 ≥ 头数（T4 及以上，U1 宏 SWITCH_OF_EXTENDED_EXTRUDER）：配置块有生效映射、且号在映射之内时照原版放行，物理头按映射换算
        // （负责人 12-15 决定对齐原版，D-CFG-003 0.4 第 8 节；S-VAL-001 0.5r V-A.5）；没有映射、或映射到的物理头不在头数之内时仍拦（打印时无法换算）。
        int heads = context.Limits.HeadCount;
        bool mappedToHead = context.Interpreter.MappedFilamentCount is not null
            && context.Interpreter.PhysicalOf(new ToolSelection(change.Number, false)) is int physical && physical < heads;
        if (change.Executes && change.Number >= heads && !mappedToHead && (context.Interpreter.MappedFilamentCount is null || change.Number < context.Interpreter.MappedFilamentCount))
        {
            context.Report("V-A.5", Severity.Block, change.Line, "V-A.5.heads", ("command", word), ("heads", RuleText.Int(heads)));
        }
        else if (change.Executes && context.Interpreter.MappedFilamentCount is int mapped && change.Number >= mapped)
        {
            context.Report("V-A.5", Severity.Block, change.Line, "V-A.5.mapped", ("command", word), ("filaments", RuleText.Int(mapped)));
        }

        if (change.NeedsToolChangeCheck)
        {
            CheckChange(context, change.Line, word, change.Before, change.Hmax, change.HmaxUncertain, isT: true);
            StartPending(change.Line);
        }

        if (context.State.CurrentObject is string obj)
        {
            if (heldTool is not null)
            {
                ReportHeld(context); // 片段内第二个 T：前一个不按原版写法放行
                context.Report("V-A.7", Severity.Block, change.Line, "V-A.7.tool", ("object", obj));
            }
            else
            {
                heldTool = (change.Line, obj);
                heldEnded = false;
            }
        }
    }

    public override void OnEnd(RuleContext context)
    {
        if (heldTool is not null)
        {
            ReportHeld(context);
        }
    }

    private void ReportHeld(RuleContext context)
    {
        if (heldTool is { } ht)
        {
            context.Report("V-A.7", Severity.Block, ht.Line, "V-A.7.tool", ("object", ht.Object));
            heldTool = null;
        }
    }

    public override void OnHeater(RuleContext context, in HeaterEvent heater)
    {
        if (heater.Command == HeaterCommand.WaitHotend && context.State.CurrentObject is string obj)
        {
            context.Report("V-A.7", Severity.Warn, heater.Line, "V-A.7.m109", ("object", obj));
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (heldTool is not null && (move.AxesGiven || move.XyDisplacement || move.EDelta > 0))
        {
            ReportHeld(context); // 片段内的 T 之后、END 之前（或 END 与 START 之间）有运动或正向挤出
        }

        if (!pending)
        {
            return;
        }

        if (move.IsExtrusion && !(xGiven && yGiven))
        {
            context.Report("V-A.6", Severity.Block, move.Line, "V-A.6", ("line", RuleText.Int(pendingSince)));
            pending = false;
            return;
        }

        xGiven |= move.XGivenAbsolute;
        yGiven |= move.YGivenAbsolute;
        if (xGiven && yGiven)
        {
            pending = false;
        }
    }

    private void StartPending(long line)
    {
        pending = true;
        xGiven = false;
        yGiven = false;
        pendingSince = line;
    }

    private void CheckChange(RuleContext context, long line, string what, Position3 at, long? hmax, bool hmaxUncertain, bool isT)
    {
        long h = hmax ?? 0;
        if (at.Z is long z)
        {
            if (hmaxUncertain)
            {
                context.Report("V-A.1", Severity.Block, line, "V-A.1.hmax_uncertain", ("command", what));
            }
            else if (z < h + clearMin)
            {
                context.Report("V-A.1", Severity.Block, line, "V-A.1.low", ("command", what), ("z", RuleText.Mm(z)), ("hmax", RuleText.Mm(h)), ("clearance", RuleText.Mm(clearMin)));
            }
        }
        else if (h > 0 || hmaxUncertain)
        {
            context.Report("V-A.2", Severity.Block, line, "V-A.2", ("command", what), ("hmax", RuleText.Mm(h)));
        }
        else
        {
            bool layered = context.State.Layer >= 1;
            context.Report("V-A.3", layered ? Severity.Block : Severity.Warn, line, layered ? "V-A.3.layered" : "V-A.3.start", ("command", what));
        }

        if (isT && at.Y is null && (h > 0 || hmaxUncertain))
        {
            context.Report("V-A.4", Severity.Block, line, "V-A.4.y_unknown", ("command", what), ("hmax", RuleText.Mm(h)));
        }

        if (at.Y is long y && y > yMax)
        {
            // 降为警告：官方 2.4.1 每份 12 次（Y = 256.99）实打通过；U1 固件在 Y > 250 时先在当前 Z 沿 Y 退到 250 再横走 X。Y 未知且床上已有零件照拦。
            context.Report("V-A.4", Severity.Warn, line, "V-A.4.y_max", ("command", what), ("y", RuleText.Mm(y)), ("max", RuleText.Mm(yMax)));
        }
    }
}
