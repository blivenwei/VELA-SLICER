using System;
using System.Collections.Generic;
using System.Linq;

namespace SlicerNet.Core.Pipeline;

/// <summary>先判后报的旁路记录之一：工作单元判出、但不在判出处终止运行的 R1。判出即写入，即使本单元随后以别的失败结束，也进入 <see cref="RunResult.RecordedR1"/>。<see cref="UnitKey"/>
/// 为判出单元的键（排序用）。</summary>
public sealed record RecordedR1(long UnitKey, SupportReason Reason)
{
    /// <summary>位置（物体、实例等；可空）：成为主码时作为报告失败的 <c>location</c>。<c>reasons[]</c> 没有位置字段，物体另写在说明中。</summary>
    public Warnings.WarningLocation? Location { get; init; }

    /// <summary>原因码：<c>dynamic</c> 类为键，其余取说明中"CODE: "前缀。</summary>
    public string Code => Reason.Category == "dynamic" ? Reason.Key : CodeOfMessage(Reason.Message);

    private static string CodeOfMessage(string message)
    {
        int i = message.IndexOf(": ", StringComparison.Ordinal);
        return i > 0 ? message[..i] : message;
    }
}

/// <summary>安全检查"未做"的最小载体：在覆盖列表实现之前，承载"某检查在某些单元未判"的事实；实现覆盖列表时按条目映射，本类型随之取代。</summary>
/// <param name="Check">安全检查的成员码，如 <c>E-CHK-PATH-CONFLICT</c>。</param>
/// <param name="Stage">条目的阶段（判定时点），如 <c>P3</c>。</param>
/// <param name="Cause">原因：<c>fallback_failure</c> 等。</param>
/// <param name="UnitKey">未判单元的键。</param>
/// <param name="Detail">受影响的物体与层（输入派生，确定）。</param>
public sealed record SafetyCheckNotDone(string Check, string Stage, string Cause, long UnitKey, string Detail);

/// <summary>P7c 找到的第一处路径冲突：照原版出件并警告。字段照原版 <c>GCodeProcessorResult::conflict_result</c>〔Lix
/// ConflictChecker.cpp〕：擦拭塔（及本引擎另查的裙边）排在前，<see cref="HeightNm"/> 为冲突层的层底 Z，<see cref="Layer"/> 为不高于该 Z 的层数，即 0 起的输出层号。</summary>
/// <param name="Object1">第一方的名称：物体名，或 <c>WipeTower</c>（原版字面）、<c>Skirt</c>。</param>
/// <param name="Object2">第二方的名称。</param>
/// <param name="HeightNm">层底 Z（nm）。</param>
/// <param name="Layer">0 起的输出层号。</param>
/// <param name="ObjectIndex1">第一方的物体序号（本次运行的 ObjectIndex）；塔与裙边为 null。</param>
/// <param name="ObjectIndex2">第二方的物体序号。</param>
public sealed record PathConflictReport(string Object1, string Object2, long HeightNm, int Layer, int? ObjectIndex1, int? ObjectIndex2);

/// <summary>一个工作单元的旁路记录（与警告一样写在槽位里；单元失败时同样保留）。</summary>
public sealed class UnitRecords
{
    internal UnitRecords(RecordedR1[] r1, SafetyCheckNotDone[] notDone)
    {
        R1 = r1;
        NotDone = notDone;
    }

    public IReadOnlyList<RecordedR1> R1 { get; }

    public IReadOnlyList<SafetyCheckNotDone> NotDone { get; }

    /// <summary>同样的记录，单元键换为 <paramref name="key"/>（副本单元，D-PERF-011）。单元记的 R1 不带位置。</summary>
    internal UnitRecords WithKey(long key) => new([.. R1.Select(r => r with { UnitKey = key })], [.. NotDone.Select(n => n with { UnitKey = key })]);
}
