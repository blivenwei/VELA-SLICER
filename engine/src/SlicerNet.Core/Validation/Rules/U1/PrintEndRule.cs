using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>X-STRUCTURE.5（拦截【安全】）：没有指令部分恰为 <c>PRINT_END</c> 的行，且文件中有加热指令（<c>M104/M109/M140/M190</c> 的 S &gt; 0）或挤出运动 →
/// 文件级拦截；既无加热也无挤出的空跑件不适用，按物理条件判定。</summary>
public sealed class PrintEndRule : ValidationRule
{
    private bool seen;
    private bool heatedOrExtruded;
    private HeatingCommands? heating;

    public override string Id => "X-STRUCTURE.5";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context) => heating = new HeatingCommands(context.Rules);

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (heating!.MayHeat(line))
        {
            heatedOrExtruded = true;
        }

        if (!seen && !line.IsMalformed && line.IsExtended("PRINT_END") && line.ExtendedTokenCount == 0)
        {
            seen = true;
        }
    }

    public override void OnHeater(RuleContext context, in HeaterEvent heater)
    {
        if (heater.Target.Micros > 0)
        {
            heatedOrExtruded = true;
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (move.IsExtrusion)
        {
            heatedOrExtruded = true;
        }
    }

    public override void OnEnd(RuleContext context)
    {
        if (!seen && heatedOrExtruded)
        {
            context.Report("X-STRUCTURE.5", Severity.Block, 0, "X-STRUCTURE.5");
        }
    }
}
