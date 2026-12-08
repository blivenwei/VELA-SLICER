using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Pipeline;

/// <summary>安全检查覆盖列表的一项：检查名（原因码）、使其"未做"的阶段与原因。一次运行中同一检查只出现一次。</summary>
/// <param name="Check">安全检查名，如 <c>E-CHK-PATH-CONFLICT</c>。</param>
/// <param name="StageId">阶段 ID（<see cref="StageIds"/>），供排序。</param>
/// <param name="Stage">文档阶段名，如 <c>P5</c>、<c>P6</c>。</param>
/// <param name="Cause"><c>fallback_failure</c>、<c>internal_error</c>、<c>not_implemented</c> 等。</param>
public sealed record SafetyCheckCoverageEntry(string Check, int StageId, string Stage, string Cause);

/// <summary>逐检查的覆盖判定：每个检查一个宿主阶段；失败所在阶段 ≤ 宿主阶段即"未做"；未在宿主单元体内实现并接线的检查在一切结局下都以 <c>not_implemented</c> 列入。<c>E-SAFETY-REJECT</c>
/// 或前置条件类失败时不给出列表。<c>E-CHK-PATH-CONFLICT</c>（宿主 P7c）失败阶段 ≤ 79 或 &gt; 79 都记"未做"，直至其三环论证经红线复查认可。</summary>
public static class SafetyCheckCoverage
{
    public const string NotImplemented = "not_implemented";

    public const string FallbackFailure = "fallback_failure";

    public const string InternalError = "internal_error";

    public const string PathConflict = "E-CHK-PATH-CONFLICT";

    /// <summary>一个检查：名称、宿主阶段、是否已在宿主单元体内实现并接线，以及"失败阶段 &gt; 宿主阶段 ⇒ 已做"是否成立（<paramref name="DoneAfterHost"/>；须经红线复查才可置真）。</summary>
    internal readonly record struct Member(string Check, int HostStage, bool Implemented, bool DoneAfterHost = true);

    internal static readonly Member[] Members =
    [
        new(PathConflict, StageIds.PathConflictCheck, true, DoneAfterHost: false),
    ];

    /// <summary>一次运行的覆盖列表。<paramref name="failure"/> 为 null 即成功。结果按（阶段次序，检查名字节序）排列；结局为安全拒绝或前置条件类时返回 null。</summary>
    internal static IReadOnlyList<SafetyCheckCoverageEntry>? For(FailureRecord? failure, bool safetyReject, IReadOnlyList<SafetyCheckNotDone> unitNotDone)
    {
        ArgumentNullException.ThrowIfNull(unitNotDone);
        if (failure is not null && (safetyReject || failure.Category == GeoErrorCategory.Precondition))
        {
            return null;
        }

        string cause = failure is { Category: GeoErrorCategory.Internal or GeoErrorCategory.ConstructionInconsistency } ? InternalError : FallbackFailure;
        var list = new List<SafetyCheckCoverageEntry>(Members.Length);
        foreach (Member m in Members)
        {
            if (!m.Implemented)
            {
                list.Add(new SafetyCheckCoverageEntry(m.Check, m.HostStage, PipelineRun.StageLabel(m.HostStage), NotImplemented));
                continue;
            }

            SafetyCheckNotDone? unit = null;
            foreach (SafetyCheckNotDone x in unitNotDone)
            {
                if (x.Check == m.Check)
                {
                    unit = x;
                    break;
                }
            }

            if (unit is not null)
            {
                list.Add(new SafetyCheckCoverageEntry(m.Check, StageIdOf(unit.Stage), unit.Stage, unit.Cause));
            }
            else if (failure is not null && UnitKey.StageOf(failure.UnitKey) is int stage && (stage <= m.HostStage || !m.DoneAfterHost))
            {
                list.Add(new SafetyCheckCoverageEntry(m.Check, stage, PipelineRun.StageLabel(stage), cause));
            }
        }

        // 阶段次序按阶段 ID（子阶段 55 在 50 与 60 之间），不按字符串；同阶段按检查名字节序。插入排序，稳定。
        for (int i = 1; i < list.Count; i++)
        {
            SafetyCheckCoverageEntry e = list[i];
            int j = i - 1;
            while (j >= 0 && Compare(list[j], e) > 0)
            {
                list[j + 1] = list[j];
                j--;
            }

            list[j + 1] = e;
        }

        return list;
    }

    private static int Compare(SafetyCheckCoverageEntry a, SafetyCheckCoverageEntry b) =>
        a.StageId != b.StageId ? a.StageId.CompareTo(b.StageId) : string.CompareOrdinal(a.Check, b.Check);

    internal static int StageIdOf(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        char last = label[^1];
        bool sub = !char.IsAsciiDigit(last);
        int major = int.Parse(label.AsSpan(1, label.Length - (sub ? 2 : 1)), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        int id = (major * 10) + (!sub ? 0 : last switch { 'a' or 'r' or 't' => 5, 'c' => 9, _ => throw new ArgumentException("unknown sub-stage " + label, nameof(label)) });
        return PipelineRun.StageLabel(id) == label ? id : throw new ArgumentException("unknown stage " + label, nameof(label));
    }
}
