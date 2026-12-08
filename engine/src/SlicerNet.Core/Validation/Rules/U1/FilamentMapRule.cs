using System.Collections.Generic;
using SlicerNet.Core.Validation.FileStructure;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// X-STRUCTURE.18（拦截【安全】，<c>full</c> 与 <c>safety-only</c>）：头号换算用的 <c>filament_map</c>（配置块优先，见 <see cref="FilamentMapSelection"/>）
/// 不可解析、元素不是正整数或头号超出头数 → 文件级拦截。配置中没有 <c>filament_map</c> 而文件用到 ≥ 2 种逻辑耗材号（T 类命令与 <c>M104/M109</c> 所指的工具，
/// <c>A0</c> 物理号不计）时映射记为"未知"（打印时按上传方写的映射表）：用到的号都小于头数只警告，出现 ≥ 头数的号才拦截。
/// 只用 1 种时按恒等换算可接受。元素个数与耗材数不符归 X-STRUCTURE.17（<see cref="FilamentVectorRule"/>）。
/// </summary>
public sealed class FilamentMapRule : ValidationRule
{
    private readonly SortedSet<int> usedWithoutMap = [];
    private bool hasMap;
    private bool unknownToolExtrusion;

    public override string Id => "X-STRUCTURE.18";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var config = context.Config;
        if (config is null || !config.TryGet(FilamentMapSelection.Key, out string text))
        {
            return;
        }

        hasMap = true;
        context.Rules.Machine("head_count_default").TryGetInt32(out int headDefault);
        int heads = FilamentSlotFold.HeadCount(config, headDefault);
        if (!FilamentMapSelection.TryParse(text, heads, out _, out string why))
        {
            context.Report(Id, Severity.Block, 0, "X-STRUCTURE.18.invalid", ("reason", why), ("source", config.Source));
        }
    }

    public override void OnToolChange(RuleContext context, in ToolChangeEvent change)
    {
        if (!hasMap && change.Kind == ToolChangeKind.Logical && change.Number >= 0)
        {
            usedWithoutMap.Add(change.Number);
        }
    }

    public override void OnLine(RuleContext context, Parsing.GcodeLine line)
    {
        if (!hasMap && !line.IsMalformed && line.Kind == Parsing.CommandKind.Extended && line.CommandName == State.Interpreter.PreExtrudeName
            && line.TryGetExtendedParameter("INDEX"u8, out var iv) && GcodeNumber.TryParse(iv, out var n) && n.TryGetInt32(out int i) && i >= 0)
        {
            usedWithoutMap.Add(i);
        }
    }

    public override void OnMove(RuleContext context, in State.MoveEvent move)
    {
        if (!hasMap && move.EDelta > 0 && context.State.Tool is null)
        {
            unknownToolExtrusion = true;
        }
    }

    public override void OnHeater(RuleContext context, in HeaterEvent heater)
    {
        if (!hasMap && heater.Tool is { Physical: false } t && t.Number >= 0)
        {
            usedWithoutMap.Add(t.Number);
        }
    }

    public override void OnEnd(RuleContext context)
    {
        if (!hasMap && unknownToolExtrusion && context.Limits.HeadCount >= 2 && usedWithoutMap.Count < 2)
        {
            context.Report(Id, Severity.Block, 0, "X-STRUCTURE.18.unknown_tool");
        }
        else if (!hasMap && usedWithoutMap.Count >= 2)
        {
            bool beyondHeads = usedWithoutMap.Max >= context.Limits.HeadCount;
            var tools = new System.Text.StringBuilder();
            foreach (int t in usedWithoutMap)
            {
                tools.Append(tools.Length == 0 ? "T" : ", T").Append(RuleText.Int(t));
            }

            if (beyondHeads)
            {
                context.Report(Id, Severity.Block, 0, "X-STRUCTURE.18.missing", ("count", RuleText.Int(usedWithoutMap.Count)), ("tools", tools.ToString()));
            }
            else
            {
                context.Report(Id, Severity.Warn, 0, "X-STRUCTURE.18.unmapped", ("count", RuleText.Int(usedWithoutMap.Count)), ("tools", tools.ToString()));
            }
        }
    }
}
