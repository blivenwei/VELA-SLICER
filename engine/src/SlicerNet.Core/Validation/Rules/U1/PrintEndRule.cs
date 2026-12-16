using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>X-STRUCTURE.5（警告【安全】）：没有指令部分恰为 <c>PRINT_END</c> 的行，且文件中有加热指令（<c>M104/M109/M140/M190</c> 的 S &gt; 0）或挤出运动 →
/// 文件级警告；既无加热也无挤出的空跑件不适用，按物理条件判定。原为拦截；负责人 12-15 批准（D-VAL-004 第 7 项）降为警告：缺这一行时固件 300 s 后关加热器
/// 〔u1-klipper lava/printer.cfg 1331–1333〕，我方写出器在结束模板缺这一行时自动补写（不提示用户，只记日志）。</summary>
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
            context.Report("X-STRUCTURE.5", Severity.Warn, 0, "X-STRUCTURE.5");
        }
    }
}
