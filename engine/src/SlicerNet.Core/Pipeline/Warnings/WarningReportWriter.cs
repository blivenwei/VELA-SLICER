using System;
using System.Collections.Generic;
using System.IO;
using SlicerNet.Core.Model;
using SlicerNet.Core.Serialization;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// <c>warnings.json</c> 写出，格式 1：
/// <c>{"format":1,"warnings":[{"code":…,"count":…,"occurrences":[{"blocks_print":…,"detail":…,"instance":…,"layer":…,"line":…,"object":…,"object_index":…,"part":…,"stage":…}],"truncated":…}]}</c>。
/// 不适用的位置字段整个省略；无警告时写 <c>{"format":1,"warnings":[]}</c>。规范写法见 <see cref="CanonicalJsonWriter"/>。
/// </summary>
public static class WarningReportWriter
{
    /// <summary>格式版本（增加字段不升版本；改变含义或删字段升版本）。</summary>
    public const int Format = 1;

    /// <summary>写出 <paramref name="report"/> 的规范字节（含结尾 LF）。</summary>
    public static void Write(Stream destination, WarningReport report) => Write(destination, report, null);

    /// <summary>同上；<paramref name="projectObjects"/> 把本次运行的 ObjectIndex 换算为报给调用方的物体序号（<c>object_index</c>），null 时不换算。</summary>
    public static void Write(Stream destination, WarningReport report, IReadOnlyList<int>? projectObjects)
    {
        ArgumentNullException.ThrowIfNull(destination);
        CanonicalJsonWriter.Write(destination, ToJson(report, projectObjects));
    }

    /// <summary>构建 <paramref name="report"/> 的 JSON 值树。</summary>
    public static CanonicalJsonObject ToJson(WarningReport report) => ToJson(report, null);

    /// <summary>同上，带物体序号换算（见 <see cref="Write(Stream, WarningReport, IReadOnlyList{int})"/>）。</summary>
    public static CanonicalJsonObject ToJson(WarningReport report, IReadOnlyList<int>? projectObjects)
    {
        ArgumentNullException.ThrowIfNull(report);
        var warnings = new CanonicalJsonArray();
        foreach (WarningGroup group in report.Groups)
        {
            var occurrences = new CanonicalJsonArray();
            foreach (WarningOccurrence occurrence in group.Occurrences)
            {
                occurrences.Add(Occurrence(occurrence, projectObjects));
            }

            warnings.Add(new CanonicalJsonObject()
                .Add("code", group.Code.Code)
                .Add("count", group.Count)
                .Add("occurrences", occurrences)
                .Add("truncated", group.Truncated));
        }

        return new CanonicalJsonObject()
            .Add("format", Format)
            .Add("warnings", warnings);
    }

    private static CanonicalJsonObject Occurrence(WarningOccurrence item, IReadOnlyList<int>? projectObjects)
    {
        WarningRecord record = item.Record;
        // blocks_print：按消息号查消息表的"拦打印"列，每条都写（缺省 false）。
        var occurrence = new CanonicalJsonObject()
            .Add("blocks_print", Messages.MessageTable.BlocksPrint(record.MessageId))
            .Add("detail", record.Detail)
            .Add("message_id", record.MessageId);
        if (record.Message is { Params.Count: > 0 } message)
        {
            // 参数：缺值的可选参数省略；没有参数时不写。
            var ps = new CanonicalJsonObject();
            int n = 0;
            foreach (Messages.MessageArg a in message.Params)
            {
                if (a.Value is not null)
                {
                    ps.Add(a.Name, a.Value);
                    n++;
                }
                else if (a.Items is { } items)
                {
                    // list 参数（组合条目）：对象数组，每项的缺值字段省略。
                    var list = new CanonicalJsonArray();
                    foreach (Messages.MessageArg[] fields in items)
                    {
                        var entry = new CanonicalJsonObject();
                        foreach (Messages.MessageArg f in fields)
                        {
                            if (f.Value is not null)
                            {
                                entry.Add(f.Name, f.Value);
                            }
                        }

                        list.Add(entry);
                    }

                    ps.Add(a.Name, list);
                    n++;
                }
            }

            if (n > 0)
            {
                occurrence.Add("params", ps);
            }
        }

        if (!record.Code.IsCliEmitted)
        {
            // 发出阶段取自单元键（允许多阶段发出的码）；W-CLI-* 省略。
            occurrence.Add("stage", Pipeline.UnitKey.StageOf(record.UnitKey));
        }
        if (record.Location.InstanceIndex is InstanceIndex instance)
        {
            occurrence.Add("instance", instance.Value);
        }

        if (record.OutputLayer is int layer)
        {
            occurrence.Add("layer", layer);
        }

        if (item.Line is long line)
        {
            occurrence.Add("line", line);
        }

        if (record.ObjectName is string objectName)
        {
            occurrence.Add("object", objectName);
        }

        if (record.Location.ObjectIndex is ObjectIndex o)
        {
            // 报给调用方的物体序号（Worker 应答 warnings[].objectIndex 取它，照原版场景摘要的序号）。
            occurrence.Add("object_index", projectObjects is not null && o.Value >= 0 && o.Value < projectObjects.Count ? projectObjects[o.Value] : o.Value);
        }

        if (record.PartName is string partName)
        {
            occurrence.Add("part", partName);
        }

        return occurrence;
    }
}
