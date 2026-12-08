using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// Worker 侧唯一的一张物体映射：CLI 报出的物体序号都在同一个序号空间——暂存输入"选盘后、去物体前"的序号
/// （<see cref="M4InputsResult.ProjectObjects"/>，与尺寸校准表的 <c>object</c> 同一空间），Worker 在唯一一处（应答写出，<see cref="WorkerSliceJob.SliceExtras"/>）
/// 按这张映射换回一次：告警与冲突的物体序号换成工程摘要中的序号，尺寸校准回报的 <c>object</c> 换成工程物体号 <c>objectId</c>。
/// 模型模式 <c>slice</c> 没有映射（序号即应答序号）。原文大小的核对（4 MiB）也在这里，两条切片命令同一口径。
/// </summary>
internal sealed class ProjectObjectMap
{
    private readonly IReadOnlyList<(ulong Id, int SummaryIndex)> staged;
    private readonly List<ulong> offPlate;

    private ProjectObjectMap(IReadOnlyList<(ulong Id, int SummaryIndex)> staged, byte[]? table, List<ulong> offPlate)
    {
        this.staged = staged;
        DimensionTable = table;
        this.offPlate = offPlate;
    }

    /// <summary>交 CLI 的尺寸校准表（暂存文件的字节）；请求没带表时为 null。</summary>
    public byte[]? DimensionTable { get; }

    /// <summary><c>slice</c>：原文照交；超过 4 MiB 时改交只写明"已作废"的内部表。</summary>
    public static byte[] OriginalTable(JsonElement value)
    {
        string raw = value.GetRawText();
        return Encoding.UTF8.GetByteCount(raw) > DimensionCalibrationTable.WorkerMaxBytes ? DimensionCalibrationTable.TooLargeMarker() : Encoding.UTF8.GetBytes(raw);
    }

    /// <summary>
    /// <c>project-slice</c>：<paramref name="staged"/> 为暂存场景的物体次序（派生视图的次序），每项为工程物体号与它在工程摘要（会话对象次序）中的序号。
    /// 带尺寸校准表时先查原文大小，再做与 CLI 同一份的形状核对（<see cref="DimensionCalibrationTable.ShapeProblem"/>）；不合时不改号、原表照交，
    /// 由 CLI 判出同样的 <c>table-invalid</c>。合格时把每个 <c>object</c>（工程物体号）换成暂存序号，原号写进 <c>key</c>；不在这一盘上的物体换成 n + k
    /// （n 为暂存物体数，k 为盘外物体的次序），由 CLI 照越界判 <c>not-on-plate</c>，还原时按盘外清单换回原工程物体号（不经暂存序号）。
    /// </summary>
    public static ProjectObjectMap ForProject(IReadOnlyList<(ulong Id, int SummaryIndex)> staged, JsonElement? table)
    {
        ArgumentNullException.ThrowIfNull(staged);
        if (table is not { } value)
        {
            return new ProjectObjectMap(staged, null, []);
        }

        string raw = value.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > DimensionCalibrationTable.WorkerMaxBytes)
        {
            return new ProjectObjectMap(staged, DimensionCalibrationTable.TooLargeMarker(), []);
        }

        if (DimensionCalibrationTable.ShapeProblem(value) is not null)
        {
            return new ProjectObjectMap(staged, Encoding.UTF8.GetBytes(raw), []);
        }

        var offPlate = new List<ulong>();
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            foreach (JsonProperty p in value.EnumerateObject())
            {
                if (p.Name != "objects")
                {
                    p.WriteTo(w);
                    continue;
                }

                w.WriteStartArray("objects");
                foreach (JsonElement o in p.Value.EnumerateArray())
                {
                    ulong id = (ulong)o.GetProperty("object").GetInt32();
                    int index = StagedIndexOf(staged, id);
                    if (index < 0)
                    {
                        index = staged.Count + offPlate.Count;
                        offPlate.Add(id);
                    }

                    w.WriteStartObject();
                    foreach (JsonProperty f in o.EnumerateObject())
                    {
                        if (f.Name is not ("object" or "key"))
                        {
                            f.WriteTo(w);
                        }
                    }

                    w.WriteNumber("object", index);
                    w.WriteNumber("key", id);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            w.WriteEndObject();
        }

        return new ProjectObjectMap(staged, buffer.WrittenSpan.ToArray(), offPlate);
    }

    private static int StagedIndexOf(IReadOnlyList<(ulong Id, int SummaryIndex)> staged, ulong id)
    {
        for (int i = 0; i < staged.Count; i++)
        {
            if (staged[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>告警与冲突的物体序号：暂存序号 → 工程摘要中的序号；不在暂存场景里的序号原样。</summary>
    public int? SummaryIndex(int? index) => index is int k && k >= 0 && k < staged.Count ? staged[k].SummaryIndex : index;

    /// <summary>尺寸校准回报的 <c>object</c>：暂存序号 → 工程物体号，n 及以上按盘外清单；都不是时 null（原样写）。</summary>
    private ulong? ObjectId(int index) =>
        index < 0 ? null
        : index < staged.Count ? staged[index].Id
        : index - staged.Count < offPlate.Count ? offPlate[index - staged.Count]
        : null;

    /// <summary>应答的 <c>dimensionCalibration</c>：照抄 report.json 的 <c>dimension_calibration</c>；有映射时把物体条目的 <c>object</c> 换成工程物体号。</summary>
    public static void WriteReport(Utf8JsonWriter w, JsonElement report, ProjectObjectMap? map)
    {
        ArgumentNullException.ThrowIfNull(w);
        if (map is null)
        {
            report.WriteTo(w);
            return;
        }

        w.WriteStartObject();
        foreach (JsonProperty p in report.EnumerateObject())
        {
            if (p.Name != "objects" || p.Value.ValueKind != JsonValueKind.Array)
            {
                p.WriteTo(w);
                continue;
            }

            w.WriteStartArray("objects");
            foreach (JsonElement o in p.Value.EnumerateArray())
            {
                if (o.ValueKind != JsonValueKind.Object)
                {
                    o.WriteTo(w);
                    continue;
                }

                w.WriteStartObject();
                foreach (JsonProperty f in o.EnumerateObject())
                {
                    if (f.Name == "object" && f.Value.ValueKind == JsonValueKind.Number && f.Value.TryGetInt32(out int index) && map.ObjectId(index) is ulong id)
                    {
                        w.WriteNumber("object", id);
                    }
                    else
                    {
                        f.WriteTo(w);
                    }
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        w.WriteEndObject();
    }
}
