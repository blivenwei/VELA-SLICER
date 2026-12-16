using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Validation.FileStructure;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// 回抽【安全】：X-RETRACT.1–2（换刀回抽也计入），按工具取上限。每种耗材的基准 eff[f] = 配置里能解释的最大回抽（原版回抽、换头回抽都无上限）：
/// 换头回抽生效值（与写出器同一取法，<see cref="GCode.ToolchangeRetract"/>）、所在头的打印机换头回抽、普通回抽生效值、所在头的打印机普通回抽四者取大
/// （<see cref="GCode.WriterSettingsBuilder.TryLargestConfiguredRetractNm"/>），由作业配置重建的配置视图求出；单次上限 cap = eff + 2 mm，累计门槛 = eff + 2 + 0.001 mm。
/// 逻辑工具 Tn 取 eff[n]；物理头取映射到该头的各耗材中最小的；工具未知或逻辑号不小于耗材数时取全部耗材中最小的。
/// 另有固件硬限：单次回抽 &gt; 200 mm 照拦（固件 <c>max_extrude_only_distance: 200</c>，超过报错停打），不随配置放宽。
/// 写出器会拒绝的配置（读不出、映射无效、头号越界）或配置无法重建：报 <c>X-RETRACT.config</c> 拦截，不再逐运动检查。没有配置时不查（X-STRUCTURE.16 已拦）。
/// X-RETRACT.2 按逻辑工具分别累计，某工具的累计深度由 ≤ 变为 &gt; 门槛时报一次。
/// 等级（负责人 12-15 批准，D-VAL-004 第 5 项：只警告，测试也不拦）：超出"配置 + 2 mm"只警告（原版回抽无上限，超出只可能是我方写错）；
/// 单次回抽 &gt; 200 mm 照拦（固件报错停打）；累计深度 &gt; 200 mm 照拦（先只越过配置门槛时报警告，之后再越过 200 mm 另报一次拦截）。
/// </summary>
public sealed class RetractRule : ValidationRule
{
    /// <summary>上限在生效值之上的余量（2 mm）与累计门槛的容差（0.001 mm），按 <see cref="GcodeNumber"/> 定点（1 mm = <see cref="GcodeNumber.Scale"/>）。</summary>
    private const long Margin = 2 * GcodeNumber.Scale;
    private const long AccTol = GcodeNumber.Scale / 1000;

    /// <summary>固件只挤出移动的最大长度（u1-klipper 出厂配置 <c>max_extrude_only_distance: 200</c>），单次回抽超过即报错停打。</summary>
    private const long FirmwareLimit = 200 * GcodeNumber.Scale;

    private readonly Dictionary<int, bool> overCap = new();
    private readonly Dictionary<int, bool> overHard = new();
    private long[] eff = [];
    private int[] heads = [];
    private bool invalid;

    public override string Id => "X-RETRACT";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        eff = [];
        heads = [];
        invalid = false;
        if (context.Config is not { Count: > 0 })
        {
            // 没有配置（或空配置块）：X-STRUCTURE.16 已拦整个文件（full 模式无配置为输入错误），本条不另报、不逐运动检查。
            invalid = true;
            return;
        }

        string? bad = null;
        bool mapUnknown = context.Config is { } mc && !mc.Contains("filament_map"); // 缺映射时按全部头取大
        ConfigView? view = context.Config is { } cfg
            ? ValidatorConfigView.TryBuildWithText(cfg, "validator X-RETRACT", context.Rules.Machine("head_count_default").TryGetInt32(out int hd) ? hd : 0,
                [U1tcoSwitches.ShortToolchangeRetractKey], // 换头回抽封顶开关：不写进配置块，读出为缺键 = 关，上限照原值，只会更宽
                ["filament_map", "filament_retract_length_toolchange", "retract_length_toolchange", "filament_retraction_length", "retraction_length"])
            : null;
        if (view is null || view.FilamentCount < 1)
        {
            bad = "all";
        }
        else
        {
            eff = new long[view.FilamentCount];
            heads = new int[view.FilamentCount];
            for (int f = 0; f < eff.Length && bad is null; f++)
            {
                if (GCode.WriterSettingsBuilder.TryLargestConfiguredRetractNm(view, f, mapUnknown) is not { } nm)
                {
                    bad = RuleText.Int(f + 1);
                    break;
                }

                eff[f] = nm * GcodeNumber.Scale / 1_000_000; // nm → GcodeNumber 定点（Scale = 10⁶ 时即 nm）
                heads[f] = !mapUnknown && view.GetFilamentInt("filament_map", f, 0) is { IsOk: true } m ? m.Value - 1 : -1;
            }
        }

        if (bad is not null)
        {
            invalid = true;
            context.Report("X-RETRACT.1", Severity.Block, 0, "X-RETRACT.config", ("filament", bad));
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (invalid)
        {
            return;
        }

        var s = context.State;
        long cap = CapFor(s.Tool);
        long singleCap = Math.Min(cap, FirmwareLimit);
        if (move.EDelta < 0 && -move.EDelta > singleCap)
        {
            context.Report("X-RETRACT.1", -move.EDelta > FirmwareLimit ? Severity.Block : Severity.Warn, move.Line, "X-RETRACT.1.single", ("retract", RuleText.Mm(-move.EDelta)), ("max", RuleText.Mm(singleCap)));
        }

        int key = s.CurrentRetractKey;
        long acc = s.RetractedForCheck; // 工具未知时与已知各工具中的最大累计合并
        bool over = acc > cap + AccTol;
        bool wasOver = overCap.TryGetValue(key, out bool w) && w;
        bool hard = acc > FirmwareLimit;
        bool wasHard = overHard.TryGetValue(key, out bool wh) && wh;
        string who = s.Tool is { } t ? (t.Physical ? "physical head " : "T") + RuleText.Int(t.Number) : "unknown tool";
        if (hard && !wasHard)
        {
            // 累计越过 200 mm（不论配置）：拦截；此前已越过配置门槛的报过警告，这里另报一次。
            context.Report("X-RETRACT.2", Severity.Block, move.Line, "X-RETRACT.2", ("who", who), ("retract", RuleText.Mm(acc)), ("max", RuleText.Mm(Math.Min(cap, FirmwareLimit))), ("tolerance", RuleText.Mm(AccTol)));
        }
        else if (over && !wasOver)
        {
            context.Report("X-RETRACT.2", Severity.Warn, move.Line, "X-RETRACT.2", ("who", who), ("retract", RuleText.Mm(acc)), ("max", RuleText.Mm(cap)), ("tolerance", RuleText.Mm(AccTol)));
        }

        overCap[key] = over;
        overHard[key] = hard;
    }

    private long CapFor(ToolSelection? tool)
    {
        long min = long.MaxValue;
        long minOnHead = long.MaxValue;
        for (int f = 0; f < eff.Length; f++)
        {
            min = Math.Min(min, eff[f]);
            if (tool is { Physical: true } p && heads[f] == p.Number)
            {
                minOnHead = Math.Min(minOnHead, eff[f]);
            }
        }

        long e = tool switch
        {
            { Physical: false } t when t.Number >= 0 && t.Number < eff.Length => eff[t.Number],
            { Physical: true } when minOnHead != long.MaxValue => minOnHead,
            _ => min,
        };
        return e + Margin;
    }
}
