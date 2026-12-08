using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

public sealed class PostPrintEndRule : ValidationRule
{
    private HeatingCommands? heating;
    private bool after;
    private bool motion;
    private bool extrusion;
    private bool tool;
    private bool heat;

    public override string Id => "X-STRUCTURE.20";

    public override RuleScope Scope => RuleScope.Safety;

    private CommandSet? known;
    private CommandSet? acting;

    public override void OnBegin(RuleContext context)
    {
        heating = new HeatingCommands(context.Rules);
        known = new CommandSet(context.Rules.KnownCommands);
        var r = context.Rules;
        acting = new CommandSet([.. r.ZPreservingCommands, .. r.ToolSwitchingCommands, .. r.PreheatBoundedCommands, .. r.TempUnknownCommands]);
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (!after)
        {
            after = !line.IsMalformed && line.IsExtended("PRINT_END");
            return;
        }

        // 自查 Q-8：起挤宏、换头 / 预热 / 温度未知类宏在 PRINT_END 之后会挤出或加热，不属于 B1-b 的例外，一并拦截。
        if (!motion && !line.IsMalformed && acting!.Contains(line))
        {
            motion = true;
            context.Report(Id, Severity.Block, line.LineNumber, "X-STRUCTURE.20.macro", ("command", line.CommandName));
        }

        if (!motion && context.Interpreter.IsUncheckedMotion(line) && (line.Kind == CommandKind.Standard || !known!.Contains(line)))
        {
            // PRINT_END 之后的 G28、其余会移动的标准命令与 known 以外的宏同属"运动"，一并拦截（偏严）。
            // known 中不在 nonmoving 的宏（如原版收尾的 TIMELAPSE_STOP）此处不拦：数据文件没有区分"会移动"与"不移动"的 known 宏，
            // 待把不移动的 known 宏移入 nonmoving 后收紧。
            motion = true;
            context.Report(Id, Severity.Block, line.LineNumber, "X-STRUCTURE.20.motion_command", ("command", line.Kind == CommandKind.Extended ? line.CommandName : line.Letter + RuleText.Int(line.Code)));
        }

        if (!heat && heating!.MayHeat(line))
        {
            heat = true;
            context.Report(Id, Severity.Block, line.LineNumber, "X-STRUCTURE.20.heat_command", ("command", line.CommandName));
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (!after)
        {
            return;
        }

        if (!extrusion && move.EDelta > 0)
        {
            extrusion = true;
            context.Report(Id, Severity.Block, move.Line, "X-STRUCTURE.20.extrusion");
        }

        if (!motion && move.AxesGiven)
        {
            motion = true;
            context.Report(Id, Severity.Block, move.Line, "X-STRUCTURE.20.motion");
        }
    }

    public override void OnToolChange(RuleContext context, in ToolChangeEvent change)
    {
        if (after && !tool)
        {
            tool = true;
            context.Report(Id, Severity.Block, change.Line, "X-STRUCTURE.20.tool");
        }
    }

    public override void OnHeater(RuleContext context, in HeaterEvent heater)
    {
        if (after && !heat && heater.Target.Micros > 0)
        {
            heat = true;
            context.Report(Id, Severity.Block, heater.Line, "X-STRUCTURE.20.heater");
        }
    }
}
