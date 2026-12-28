using System;
using System.Collections.Generic;

namespace SlicerNet.Core.ToolChange.Report;

/// <summary>一份作业报告：原版查询名、本库文件名与 JSON（一行、不带行尾）。</summary>
/// <param name="Query">原版查询名，如 <c>PRINT_SUMMARY</c>。</param>
/// <param name="File">CLI 输出目录的文件名，如 <c>tco_print_summary.json</c>。</param>
/// <param name="Json">原版 <c>get_json</c> 的回答。</param>
public readonly record struct TcoJobQuery(string Query, string File, string Json);

/// <summary>时间表的一行〔Core contracts/tco_abi.h <c>tco_time_row</c>〕：与 <c>tco.time_breakdown/1</c> 的 <c>time_table</c> 同一组行，JSON 里的时刻是本值的 r3。</summary>
/// <param name="ModelTimeS">该偏移处那一行开始执行的 TCO 时间模型时刻（s，从文件开头起）。</param>
/// <param name="ByteOffset">该行首字节在最终文件中的偏移；末行为文件长度。</param>
/// <param name="Layer">此前开始的层数，开打区为 0。</param>
/// <param name="ToolchangeIndex">此前的换刀次数。</param>
public readonly record struct TcoTimeRow(double ModelTimeS, long ByteOffset, int Layer, int ToolchangeIndex);

/// <summary>U1-TCO 作业数据：原版 <c>tco_get_json</c> 的三个查询与 <c>LANE_*</c> 的回答、<c>tco_get_time_table</c> 的行〔Core
/// tco_abi.cpp〕。本库在有开关行或调用方要（<see cref="Pipeline.SliceRequest.WantTcoJob"/>）时产出，文件（<see
/// cref="Pipeline.SliceRunResult.TcoJob"/>）仍只在有开关行时写。</summary>
public sealed class TcoJobData
{
    internal TcoJobData(IReadOnlyList<TcoJobQuery> queries, IReadOnlyList<TcoTimeRow> timeTable, (string Input, string Plan)? lane = null)
    {
        ArgumentNullException.ThrowIfNull(queries);
        ArgumentNullException.ThrowIfNull(timeTable);
        Queries = Array.AsReadOnly([.. queries]);
        TimeTable = Array.AsReadOnly([.. timeTable]);
        Lane = lane;
    }

    /// <summary>三个查询：<c>PRINT_SUMMARY</c>、<c>TOOLCHANGE_EVENTS</c>、<c>TIME_BREAKDOWN</c>。</summary>
    public IReadOnlyList<TcoJobQuery> Queries { get; }

    /// <summary>时间表，按文件次序（字节偏移升序，时刻不倒退），末行为结束行。</summary>
    public IReadOnlyList<TcoTimeRow> TimeTable { get; }

    /// <summary><c>LANE_INPUT</c>、<c>LANE_PLAN</c> 的回答；分道塔开关关着（不求分道计划）或成文失败时为 null。</summary>
    public (string Input, string Plan)? Lane { get; }

    public string? Json(string query)
    {
        foreach (TcoJobQuery q in Queries)
        {
            if (string.Equals(q.Query, query, StringComparison.Ordinal))
            {
                return q.Json;
            }
        }

        return query switch
        {
            "LANE_INPUT" => Lane?.Input,
            "LANE_PLAN" => Lane?.Plan,
            _ => null,
        };
    }

    internal IReadOnlyList<KeyValuePair<string, string>> Files()
    {
        var files = new List<KeyValuePair<string, string>>(Queries.Count);
        foreach (TcoJobQuery q in Queries)
        {
            files.Add(new(q.File, q.Json));
        }

        return files;
    }
}
