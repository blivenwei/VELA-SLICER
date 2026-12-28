using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SlicerNet.Cli.Worker.Commands;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.ToolChange.Report;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 一个留存作业的数据：查询名 → 原版 <c>tco_get_json</c> 回答的 UTF-8 字节，加时间表。
/// 协议层只经此接口取数据，引擎侧（<see cref="TcoJobData"/>）换实现时协议不动。
/// </summary>
internal interface ITcoJobReports
{
    /// <summary>
    /// 查询名（逐字）的回答：原版的八个名字之一且有数据时为 JSON 原文字节；原版的名字但本作业没有数据时 <see cref="Array.Empty{T}"/>；不是原版的名字时 null。
    /// </summary>
    public byte[]? Query(string name);

    public IReadOnlyList<TcoTimeRow> TimeTable { get; }
}

/// <summary>由一次成功运行（<see cref="SliceRunResult"/>）取得的作业数据。</summary>
internal sealed class RunTcoJobReports : ITcoJobReports
{
    internal static readonly string[] QueryNames =
        ["PRINT_SUMMARY", "TOOLCHANGE_EVENTS", "TIME_BREAKDOWN", "HEATER_PLAN", "PURGE_PLAN", "REGION_EXPOSURE", "LANE_INPUT", "LANE_PLAN"];

    private readonly Dictionary<string, byte[]> _answers = new(StringComparer.Ordinal);

    private RunTcoJobReports(IReadOnlyList<TcoTimeRow> timeTable) => TimeTable = timeTable;

    public IReadOnlyList<TcoTimeRow> TimeTable { get; }

    public byte[]? Query(string name) =>
        _answers.TryGetValue(name, out byte[]? json) ? json : Array.IndexOf(QueryNames, name) >= 0 ? [] : null;

    /// <summary>
    /// 取数据：八个查询名都经 <see cref="TcoJobData.Json"/>（三份报告，PRINT_SUMMARY 含 <c>materials_applied</c>；HEATER_PLAN、PURGE_PLAN、REGION_EXPOSURE 没有读者，引擎不出，照没有数据回答；LANE_INPUT / LANE_PLAN 取其 <see cref="TcoJobData.Lane"/>，
    /// 只在分道塔开关打开时有），时间表取 <see cref="TcoJobData.TimeTable"/>。没有 <see cref="TcoJobData"/> 时 null（本次切片不留存作业）。
    /// <see cref="TcoJobData.Lane"/> 为 null（分道塔开关关着或成文失败）时 LANE_* 没有回答（协议回 TCO_E_INTERNAL）。
    /// </summary>
    internal static RunTcoJobReports? From(SliceRunResult run)
    {
        if (run.TcoJobData is not { } data || data.TimeTable.Count == 0)
        {
            return null;
        }

        var reports = new RunTcoJobReports(data.TimeTable);
        foreach (string name in QueryNames)
        {
            if (data.Json(name) is { } json)
            {
                reports._answers[name] = Encoding.UTF8.GetBytes(json);
            }
        }

        return reports;
    }
}

internal sealed record CapturedTcoJob(ITcoJobReports Reports);

internal sealed record RetainedTcoJob(Guid JobId, Guid SessionId, ulong InputEpoch, ulong SliceEpoch, ulong ResultGeneration, ulong LeaseCookie,
    string GcodeSha256, long GcodeLength, ITcoJobReports Reports);

/// <summary>
/// 独立运行的留存作业与三条作业命令。照原版：每个 Worker 至多一个留存作业，下一次切片开始、<c>tco-job-release</c> 与进程退出时释放。
/// 校验次序与文本照原版 <c>HandleTcoJobRequest</c> / <c>AdmitRetained</c> / <c>CheckedTimeTable</c>。
/// </summary>
internal static class TcoJobStore
{
    internal const int Capacity = 1;

    /// <summary>tco-job-query 一次的查询数上限与查询名长度上限（同原版）。</summary>
    private const int MaxQueries = 16;
    private const int MaxQueryLength = 64;

    private static readonly object Gate = new();
    private static RetainedTcoJob? _held;
    private static ulong _epoch;

    internal static bool Emitting { get; set; }

    /// <summary>当前留存作业（没有为 null）。</summary>
    internal static RetainedTcoJob? Held
    {
        get
        {
            lock (Gate)
            {
                return _held;
            }
        }
    }

    internal static void ReleaseForNextSlice()
    {
        lock (Gate)
        {
            _held = null;
        }
    }

    /// <summary>留存新作业（取代已有的；上限 1）。epoch 由本进程计数（原生的 input / slice epoch 与 result generation 本库没有，三者取同一个新值）。</summary>
    /// <remarks>
    /// 出件字节的 SHA-256、长度与文件头取提交后的输出文件 <paramref name="gcode"/>（原版取 job.gcode，与应用拿到的文件同字节）：CLI 在后端之后还按定宽改写 TCO 头，
    /// 运行结果里的 G-code 字节与最终文件同长但不同字节。读不出时返回 null（不留存，<c>tcoJob</c> 写 null）。
    /// </remarks>
    internal static (RetainedTcoJob Job, string? Header)? Retain(Guid sessionId, CapturedTcoJob captured, string gcode)
    {
        byte[] bytes;
        try
        {
            bytes = System.IO.File.ReadAllBytes(gcode);
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string? header = Header(bytes);
        lock (Gate)
        {
            ulong epoch = ++_epoch;
            ulong cookie = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) & 0x7FFF_FFFF_FFFF_FFFFUL;
            _held = new RetainedTcoJob(Guid.NewGuid(), sessionId, epoch, epoch, epoch, cookie == 0 ? 1 : cookie, sha, bytes.LongLength, captured.Reports);
            return (_held, header);
        }
    }

    /// <summary>切片运行中取作业数据（交 <see cref="PipelineBackend.WithTcoJob"/>）；没有 <see cref="TcoJobData"/> 时 null。</summary>
    internal static CapturedTcoJob? Capture(SliceRunResult run) =>
        RunTcoJobReports.From(run) is { } reports ? new CapturedTcoJob(reports) : null;

    private static string? Header(byte[] gcode)
    {
        ReadOnlySpan<byte> prefix = "; TCO_HEADER "u8;
        ReadOnlySpan<byte> rest = gcode;
        for (int line = 0; line < 2000 && !rest.IsEmpty; line++)
        {
            int nl = rest.IndexOf((byte)'\n');
            ReadOnlySpan<byte> text = nl < 0 ? rest : rest[..nl];
            rest = nl < 0 ? [] : rest[(nl + 1)..];
            if (!text.StartsWith(prefix))
            {
                continue;
            }

            string json = Encoding.UTF8.GetString(text[prefix.Length..]).TrimEnd();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("schema", out JsonElement s)
                    && s.ValueKind == JsonValueKind.String && s.GetString() == "tco.header/1" ? doc.RootElement.GetRawText() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// 应答的 <c>tcoJob</c>（原版 <c>TcoJobSummary</c>，Web 缺省：camelCase、null 照写）：
    /// <c>jobId, inputEpoch, sliceEpoch, resultGeneration, leaseCookie, calibrationSha256, calibrationJson, fingerprints, gcodeSha256, gcodeLength, printSummary,
    /// validation, header, warnings</c>。<c>validation</c> 本库为 null（原版切片后即校验一次，只作界面参考；上传门另行校验）。
    /// </summary>
    internal static void WriteTcoJob(Utf8JsonWriter w, RetainedTcoJob job, string? header, WorkerTcoSplit.Composed? calibration)
    {
        byte[]? summary = job.Reports.Query("PRINT_SUMMARY") is { Length: > 0 } s ? s : null;
        w.WriteStartObject("tcoJob");
        w.WriteString("jobId", job.JobId.ToString("D"));
        w.WriteNumber("inputEpoch", job.InputEpoch);
        w.WriteNumber("sliceEpoch", job.SliceEpoch);
        w.WriteNumber("resultGeneration", job.ResultGeneration);
        w.WriteNumber("leaseCookie", job.LeaseCookie);
        if (calibration is null)
        {
            w.WriteNull("calibrationSha256");
            w.WriteNull("calibrationJson");
        }
        else
        {
            w.WriteString("calibrationSha256", calibration.Sha256);
            w.WriteString("calibrationJson", calibration.Json);
        }

        w.WriteStartArray("fingerprints");
        foreach ((int filament, string sha) in calibration?.Fingerprints ?? [])
        {
            w.WriteStartObject();
            w.WriteNumber("filament", filament);
            w.WriteString("sha256", sha);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteString("gcodeSha256", job.GcodeSha256);
        w.WriteNumber("gcodeLength", job.GcodeLength);
        w.WritePropertyName("printSummary");
        if (summary is null)
        {
            w.WriteNullValue();
        }
        else
        {
            w.WriteRawValue(summary);
        }

        w.WriteNull("validation");
        w.WritePropertyName("header");
        if (header is null)
        {
            w.WriteNullValue();
        }
        else
        {
            w.WriteRawValue(header);
        }

        w.WriteStartArray("warnings");
        foreach (string warning in FingerprintWarnings(summary, calibration))
        {
            w.WriteStringValue(warning);
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>
    /// PRINT_SUMMARY <c>materials_applied</c> 回执与请求指纹的核对：有指纹时，回执每个绑定的 <c>effective_profile_sha256</c>
    /// 与请求的不同（或请求没有该耗材）记一条警告；不一致不使切片失败。
    /// </summary>
    private static List<string> FingerprintWarnings(byte[]? summary, WorkerTcoSplit.Composed? calibration)
    {
        var warnings = new List<string>();
        if (summary is null || calibration is null || calibration.Fingerprints.Count == 0)
        {
            return warnings;
        }

        var expected = new Dictionary<long, string>();
        foreach ((int filament, string sha) in calibration.Fingerprints)
        {
            expected[filament] = sha;
        }

        using JsonDocument doc = JsonDocument.Parse(summary);
        if (!doc.RootElement.TryGetProperty("materials_applied", out JsonElement receipt) || receipt.ValueKind != JsonValueKind.Object
            || !receipt.TryGetProperty("bindings", out JsonElement bindings) || bindings.ValueKind != JsonValueKind.Array)
        {
            return warnings;
        }

        foreach (JsonElement binding in bindings.EnumerateArray())
        {
            if (binding.ValueKind != JsonValueKind.Object || !binding.TryGetProperty("filament", out JsonElement f) || !f.TryGetUInt32(out uint filament))
            {
                continue;
            }

            string? native = binding.TryGetProperty("effective_profile_sha256", out JsonElement s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (!expected.TryGetValue(filament, out string? sha) || sha != native)
            {
                warnings.Add(MessageTable.Format("E-TCO-JOB.fingerprint", ("filament", filament.ToString(CultureInfo.InvariantCulture))));
            }
        }

        return warnings;
    }

    /// <summary>三条命令（独立运行）。<paramref name="busy"/>：我方切片作业在途（原版 NativeBusy，先于一切回 <c>Busy</c>、message 为 null）。返回应答帧。</summary>
    internal static string Handle(WorkerRequest request, bool busy)
    {
        if (busy)
        {
            return Reply(request, "Busy", null);
        }

        JsonElement payload = request.Payload;
        if (payload.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
        {
            return Reply(request, "InvalidArgument", MessageTable.Format("E-TCO-JOB.payload", ("field", "payload")));
        }

        bool absent = payload.ValueKind == JsonValueKind.Null;
        if (!ProjectCommandSupport.TryGuid(payload, "sessionId", out Guid sessionId, out string? bad)
            || !ProjectCommandSupport.TryGuid(payload, "jobId", out Guid jobId, out bad))
        {
            return Reply(request, "InvalidArgument", MessageTable.Format("E-TCO-JOB.payload", ("field", bad!)));
        }

        switch (request.Command)
        {
            case "tco-job-release":
                if (absent || jobId == Guid.Empty)
                {
                    return Reply(request, "InvalidArgument", null);
                }

                lock (Gate)
                {
                    if (_held is { } h && h.JobId == jobId)
                    {
                        _held = null;
                    }
                }

                return Reply(request, "Success", null);
            case "tco-job-query":
                return Query(request, payload, absent, sessionId, jobId);
            default:
                return TimeTable(request, payload, absent, sessionId, jobId);
        }
    }

    private static string Query(WorkerRequest request, JsonElement payload, bool absent, Guid sessionId, Guid jobId)
    {
        if (!ProjectCommandSupport.TryUInt64(payload, "inputEpoch", out ulong inputEpoch, out string? bad)
            || !ProjectCommandSupport.TryUInt64(payload, "sliceEpoch", out ulong sliceEpoch, out bad)
            || !TryQueries(payload, out List<string?>? queries, out bad))
        {
            return Reply(request, "InvalidArgument", MessageTable.Format("E-TCO-JOB.payload", ("field", bad!)));
        }

        if (absent || jobId == Guid.Empty || queries is not { Count: > 0 and <= MaxQueries } || queries.Exists(q => string.IsNullOrEmpty(q) || q.Length > MaxQueryLength))
        {
            return Reply(request, "InvalidArgument", MessageTable.Format("E-TCO-JOB.query_request"));
        }

        if (Admit(jobId, sessionId, inputEpoch, sliceEpoch, out RetainedTcoJob? held) is { } refused)
        {
            return Reply(request, refused.Code, refused.Message);
        }

        string frame = Reply(request, "Success", null, w =>
        {
            w.WriteStartObject();
            WriteEcho(w, held!);
            w.WriteStartArray("results");
            foreach (string? name in queries)
            {
                byte[]? json = held!.Reports.Query(name!);
                w.WriteStartObject();
                w.WriteString("query", name);
                if (json is { Length: > 0 })
                {
                    w.WriteString("tcoStatus", "TCO_OK");
                    w.WriteString("errorCode", "Success");
                    w.WritePropertyName("json");
                    w.WriteRawValue(json);
                    w.WriteNull("message");
                }
                else if (json is null)
                {
                    w.WriteString("tcoStatus", "TCO_E_ARG");
                    w.WriteString("errorCode", "InvalidArgument");
                    w.WriteNull("json");
                    w.WriteString("message", MessageTable.Format("E-TCO-JOB.unknown_query"));
                }
                else
                {
                    // 原版的查询名、本作业没有数据（LANE_* 在 TcoJobData.Lane 为 null，即分道塔开关关着或成文失败时）：本库差别，原版总能回答。
                    w.WriteString("tcoStatus", "TCO_E_INTERNAL");
                    w.WriteString("errorCode", "InternalError");
                    w.WriteNull("json");
                    w.WriteString("message", MessageTable.Format("E-TCO-JOB.unavailable", ("query", name!)));
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
        return frame.Length > PresetCommandSupport.FrameBudget ? Reply(request, "Unsupported", MessageTable.Format("E-TCO-JOB.query_budget")) : frame;
    }

    private static string TimeTable(WorkerRequest request, JsonElement payload, bool absent, Guid sessionId, Guid jobId)
    {
        if (!ProjectCommandSupport.TryUInt64(payload, "inputEpoch", out ulong inputEpoch, out string? bad)
            || !ProjectCommandSupport.TryUInt64(payload, "sliceEpoch", out ulong sliceEpoch, out bad))
        {
            return Reply(request, "InvalidArgument", MessageTable.Format("E-TCO-JOB.payload", ("field", bad!)));
        }

        if (absent || jobId == Guid.Empty)
        {
            return Reply(request, "InvalidArgument", null);
        }

        if (Admit(jobId, sessionId, inputEpoch, sliceEpoch, out RetainedTcoJob? held) is { } refused)
        {
            return Reply(request, refused.Code, refused.Message);
        }

        IReadOnlyList<TcoTimeRow> rows = held!.Reports.TimeTable;
        if (rows.Count == 0 || rows[^1].ByteOffset != held.GcodeLength)
        {
            return Reply(request, "ProtocolMismatch", MessageTable.Format("E-TCO-JOB.table_end"));
        }

        if (held.Reports.Query("TIME_BREAKDOWN") is { Length: > 0 } breakdown)
        {
            using JsonDocument doc = JsonDocument.Parse(breakdown);
            if (doc.RootElement.TryGetProperty("total_s", out JsonElement total) && total.TryGetDouble(out double seconds)
                && Math.Abs(seconds - rows[^1].ModelTimeS) > 0.001)
            {
                return Reply(request, "ProtocolMismatch", MessageTable.Format("E-TCO-JOB.table_total"));
            }
        }

        string frame = Reply(request, "Success", null, w =>
        {
            w.WriteStartObject();
            WriteEcho(w, held);
            w.WriteStartArray("rows");
            foreach (TcoTimeRow r in rows)
            {
                w.WriteStartArray();
                w.WriteNumberValue(r.ModelTimeS);
                w.WriteNumberValue((double)r.ByteOffset);
                w.WriteNumberValue((double)r.Layer);
                w.WriteNumberValue((double)r.ToolchangeIndex);
                w.WriteEndArray();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
        return frame.Length > PresetCommandSupport.FrameBudget ? Reply(request, "Unsupported", MessageTable.Format("E-TCO-JOB.table_budget")) : frame;
    }

    /// <summary>
    /// 照原版 AdmitRetained：不是留存作业 → ProtocolMismatch；留存作业有 sessionId 而请求的不同 → InvalidArgument；epoch 不同 → ProtocolMismatch。
    /// 原版随后再读原生作业信息、核 job.gcode 字节；本库的作业数据是切片时的快照，不读文件。
    /// </summary>
    private static (string Code, string Message)? Admit(Guid jobId, Guid sessionId, ulong inputEpoch, ulong sliceEpoch, out RetainedTcoJob? held)
    {
        lock (Gate)
        {
            held = _held;
        }

        if (held is null || held.JobId != jobId)
        {
            return ("ProtocolMismatch", MessageTable.Format("E-TCO-JOB.not_retained"));
        }

        if (held.SessionId != Guid.Empty && sessionId != held.SessionId)
        {
            return ("InvalidArgument", MessageTable.Format("E-TCO-JOB.session"));
        }

        return held.InputEpoch != inputEpoch || held.SliceEpoch != sliceEpoch ? ("ProtocolMismatch", MessageTable.Format("E-TCO-JOB.epoch")) : null;
    }

    private static void WriteEcho(Utf8JsonWriter w, RetainedTcoJob job)
    {
        w.WriteString("jobId", job.JobId.ToString("D"));
        w.WriteNumber("inputEpoch", job.InputEpoch);
        w.WriteNumber("sliceEpoch", job.SliceEpoch);
    }

    /// <summary><c>queries</c>：缺省或 null 为 null；不是字符串数组（元素可为 null）时为类型错误。</summary>
    private static bool TryQueries(JsonElement payload, out List<string?>? queries, out string? bad)
    {
        queries = null;
        bad = null;
        if (ProjectCommandSupport.Find(payload, "queries") is not { } e || e.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (e.ValueKind != JsonValueKind.Array)
        {
            bad = "queries";
            return false;
        }

        queries = [];
        foreach (JsonElement q in e.EnumerateArray())
        {
            if (q.ValueKind == JsonValueKind.Null)
            {
                queries.Add(null);
                continue;
            }

            if (WorkerFrames.TryString(q) is not { } text)
            {
                bad = "queries";
                queries = null;
                return false;
            }

            queries.Add(text);
        }

        return true;
    }

    private static string Reply(WorkerRequest request, string errorCode, string? message, Action<Utf8JsonWriter>? data = null) =>
        WorkerFrames.Response(request.RequestId, "result", errorCode, message, data);
}
