using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Validation;
using SlicerNet.Core.Validation.Collision;

namespace SlicerNet.Core.Pipeline;

/// <summary>切片内的机头碰撞检查：G-code 定稿后用与 <c>slicecore collide</c> 同一实现检查，结果为 <c>tco_collision.json</c> 的字节与 <c>X-COLLIDE.*</c>
/// 切片警告。只出警告与报告，不改 G-code、不使切片失败：拦不拦打印由警告的 <c>blocks_print</c> 决定。</summary>
public static class CollisionCheck
{
    /// <summary>警告码 <c>X-COLLIDE</c>（消息号 <c>.body</c>、<c>.rod</c>、<c>.more</c>、<c>.unchecked</c>）；记为 G-code 阶段。</summary>
    public static readonly WarningCode Collide = new("X-COLLIDE", StageIds.Gcode, "ADR-056 2.5; D-TCO-029 2.3");

    /// <summary>本模块全部警告码（登记次序）。</summary>
    public static readonly WarningCode[] Warnings = [Collide];

    /// <summary>逐条列出的碰撞警告上限（同 <see cref="WarningAggregator.MaxOccurrences"/>）。碰撞多于此数时列前 <c>上限 − 1</c> 条，另加一条排在最前的
    /// <c>X-COLLIDE.more</c> 汇总；全部事件在 <c>tco_collision.json</c>（最多 <see cref="CollisionReport.MaxEvents"/> 条）。</summary>
    public const int MaxListed = WarningAggregator.MaxOccurrences;

    /// <summary>检查结果：报告字节（读不出 G-code 时 null）与警告记录（无碰撞时为空）。</summary>
    public sealed record Result(byte[]? ReportJson, IReadOnlyList<WarningRecord> Warnings, CollisionReport? Report);

    /// <summary>检查 <paramref name="gcode"/>（须带配置块，即校验器读的字节）。</summary>
    public static Result Run(byte[] gcode) => Run(gcode, System.Threading.CancellationToken.None);

    /// <summary>同上；切片取消时抛 <see cref="OperationCanceledException"/>（重放中逐段查）。</summary>
    public static Result Run(byte[] gcode, System.Threading.CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gcode);
        long unit = UnitKey.StageTail(StageIds.Gcode);
        try
        {
            ThrowFaultForTest();
            CollisionReport report = ToolheadCollision.Analyze(gcode, ToolheadBox.U1, cancellationToken);
            return new Result(report.ToJson(), Records(report, unit), report);
        }
        catch (ValidationInputException e)
        {
            // 读不出就没检查过：拦打印，不静默放行（校验器在同一情形按引擎缺陷处理）。
            return Unchecked(unit, e.Message);
        }
#pragma warning disable CA1031 // 检查自身的缺陷不得使切片失败（ADR-056 2.1）：记为没检查过、拦打印，切片照常出文件。
        catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return Unchecked(unit, "internal error in the collision check: " + e.GetType().Name + ": " + e.Message);
        }
    }

    private static Result Unchecked(long unit, string detail) =>
        new(null, [WarningRecord.Of(Collide, unit, 0, default, null, MessageTable.Text("X-COLLIDE.unchecked", ("detail", detail)))], null);

    /// <summary>测试注入：非 null 时代替 <see cref="ToolheadCollision.Analyze(byte[], ToolheadBox, System.Threading.CancellationToken)"/> 的结果被抛出（模拟检查自身的缺陷）。</summary>
    internal static System.Threading.AsyncLocal<Exception?> FaultForTest { get; } = new();

    private static void ThrowFaultForTest()
    {
        if (FaultForTest.Value is { } fault)
        {
            throw fault;
        }
    }

    /// <summary>报告 → 警告记录：每个碰撞事件一条（机身 / 横杆），总数多于 <see cref="MaxListed"/> 时先一条汇总、再列前 <c>MaxListed − 1</c> 条。</summary>
    internal static List<WarningRecord> Records(CollisionReport report, long unit)
    {
        long total = report.BodyHits + report.RodHits;
        var list = new List<WarningRecord>();
        if (total == 0)
        {
            return list;
        }

        int listed = (int)Math.Min(report.Events.Count, total > MaxListed ? MaxListed - 1 : MaxListed);
        int seq = 0;
        if (total > MaxListed)
        {
            list.Add(WarningRecord.Of(Collide, unit, seq++, default, null, MessageTable.Text(
                "X-COLLIDE.more", ("total", Int(total)), ("body", Int(report.BodyHits)), ("rod", Int(report.RodHits)), ("listed", Int(listed)))));
        }

        for (int i = 0; i < listed; i++)
        {
            CollisionEvent e = report.Events[i];
            list.Add(WarningRecord.Of(Collide, unit, seq++, default, null, MessageTable.Text(
                e.Part == "rod" ? "X-COLLIDE.rod" : "X-COLLIDE.body",
                ("line", Int(e.Line)), ("x", Mm(e.X1)), ("y", Mm(e.Y1)), ("z", Mm(e.NozzleZ)), ("depth", Mm(e.Depth)), ("segment", e.Segment))));
        }

        return list;
    }

    private static string Int(long v) => v.ToString(CultureInfo.InvariantCulture);

    private static string Mm(double v) => FormattableString.Invariant($"{v:0.###}");
}
