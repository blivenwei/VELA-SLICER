using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Serialization;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>警告聚合。只在成功运行的收尾顺序代码中调用。</summary>
public static class WarningAggregator
{
    /// <summary>每个警告码保留的出现记录条数 K（接口常量，改动按上游变更处理）。</summary>
    public const int MaxOccurrences = 20;

    private static readonly IComparer<KeyedRecord> Order = new RecordComparer();

    /// <summary>
    /// 按（代码 UTF-8 字节序，单元键，单元内发出序号，详情序数，位置字段）全序排序后按代码聚合，结果与输入顺序无关。
    /// 带 <see cref="WarningLocation.StreamPosition"/> 的记录必须给出 <paramref name="lineMap"/> 换算物理行号，否则抛出
    /// <see cref="InvalidOperationException"/>（按内部错误处理）。
    /// 每条记录的警告码必须是登记表中的同一实例（<paramref name="isRegistered"/>，缺省为 <see cref="WarningRegistry.IsRegistered"/>），
    /// 使 CLI 注入的记录也受"未登记即内部错误"约束。
    /// </summary>
    public static WarningReport Build(
        IReadOnlyList<WarningRecord> records,
        LineMap? lineMap = null,
        Func<WarningCode, bool>? isRegistered = null)
    {
        isRegistered ??= WarningRegistry.IsRegistered;
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return WarningReport.Empty;
        }

        var keyed = new KeyedRecord[records.Count];
        for (int i = 0; i < keyed.Length; i++)
        {
            WarningRecord record = records[i] ?? throw new ArgumentException("null warning record", nameof(records));
            if (!isRegistered(record.Code))
            {
                throw new InvalidOperationException("unregistered warning code: " + record.Code.Code);
            }

            if (record.Code.IsCliEmitted ? record.UnitKey != 0 : !record.Code.AllowsStage(Pipeline.UnitKey.StageOf(record.UnitKey)))
            {
                // 非 CLI 码：单元键所在阶段必须被该码允许；CLI 码：单元键必须为 0。
                throw new InvalidOperationException("warning emitted from a stage the code does not allow: " + record.Code.Code);
            }

            if ((record.Location.ObjectIndex.HasValue && record.ObjectName is null)
                || (record.Location.PartIndex.HasValue && record.PartName is null))
            {
                // 有序号无名称不得静默省略字段（名称由收尾代码从 ObjectTable 填入）。
                throw new InvalidOperationException("warning has an object or part index but no name: " + record.Code.Code);
            }

            if (record.Location.StreamPosition.HasValue && lineMap is null)
            {
                throw new InvalidOperationException("warning has a stream position but no line map was given: " + record.Code.Code);
            }

            keyed[i] = new KeyedRecord(CanonicalJsonWriter.EncodeUtf8(record.Code.Code, nameof(records)), record);
        }

        StableSort.Sort(keyed, Order);

        var groups = new List<WarningGroup>();
        int start = 0;
        while (start < keyed.Length)
        {
            int end = start + 1;
            while (end < keyed.Length && keyed[end].CodeUtf8.AsSpan().SequenceEqual(keyed[start].CodeUtf8))
            {
                end++;
            }

            int count = end - start;
            int listed = Math.Min(count, MaxOccurrences);
            var occurrences = new WarningOccurrence[listed];
            for (int i = 0; i < listed; i++)
            {
                WarningRecord record = keyed[start + i].Record;
                long? line = lineMap is not null && record.Location.StreamPosition is long position
                    ? lineMap.LineOf(position)
                    : null;
                occurrences[i] = new WarningOccurrence(record, line);
            }

            groups.Add(new WarningGroup(keyed[start].Record.Code, count, occurrences, count - listed));
            start = end;
        }

        return new WarningReport([.. groups]);
    }

    private readonly record struct KeyedRecord(byte[] CodeUtf8, WarningRecord Record);

    private sealed class RecordComparer : IComparer<KeyedRecord>
    {
        public int Compare(KeyedRecord x, KeyedRecord y)
        {
            int c = CanonicalJsonWriter.CompareUtf8(x.CodeUtf8, y.CodeUtf8);
            if (c != 0)
            {
                return c;
            }

            c = x.Record.UnitKey.CompareTo(y.Record.UnitKey);
            if (c != 0)
            {
                return c;
            }

            c = x.Record.EmitSequence.CompareTo(y.Record.EmitSequence);
            if (c != 0)
            {
                return c;
            }

            // 全序的余下部分：只在注入的记录（如 CLI 阶段级）同键同序号时才用到，使结果与输入顺序无关。
            c = string.CompareOrdinal(x.Record.Detail, y.Record.Detail);
            if (c != 0)
            {
                return c;
            }

            WarningLocation a = x.Record.Location;
            WarningLocation b = y.Record.Location;
            c = Nullable.Compare(a.ObjectIndex?.Value, b.ObjectIndex?.Value);
            c = c != 0 ? c : Nullable.Compare(a.PartIndex?.Value, b.PartIndex?.Value);
            c = c != 0 ? c : Nullable.Compare(a.InstanceIndex?.Value, b.InstanceIndex?.Value);
            c = c != 0 ? c : Nullable.Compare(a.StreamPosition, b.StreamPosition);
            return c != 0 ? c : Nullable.Compare(x.Record.OutputLayer, y.Record.OutputLayer);
        }
    }
}
