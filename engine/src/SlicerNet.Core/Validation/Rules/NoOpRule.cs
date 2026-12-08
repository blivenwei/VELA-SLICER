using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules;

/// <summary>不报告任何发现项的规则，只用于验证管线。记录各回调的调用次数。</summary>
public sealed class NoOpRule : ValidationRule
{
    public override string Id => "NOOP";

    public override RuleScope Scope => RuleScope.Safety;

    public int Begins { get; private set; }

    public long Lines { get; private set; }

    public long Moves { get; private set; }

    public long ToolChanges { get; private set; }

    public long Heaters { get; private set; }

    public int Ends { get; private set; }

    public override void OnBegin(RuleContext context) => Begins++;

    public override void OnLine(RuleContext context, GcodeLine line) => Lines++;

    public override void OnMove(RuleContext context, in MoveEvent move) => Moves++;

    public override void OnToolChange(RuleContext context, in ToolChangeEvent change) => ToolChanges++;

    public override void OnHeater(RuleContext context, in HeaterEvent heater) => Heaters++;

    public override void OnEnd(RuleContext context) => Ends++;
}
