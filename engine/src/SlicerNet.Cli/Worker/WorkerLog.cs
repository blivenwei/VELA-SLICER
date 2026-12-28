using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 一条判定原因（四字段：类别、键名或特征名、值、说明）。取自 report.json 的原因另带消息号与参数
/// （本地日志是本库自有格式，不是原版 Worker 协议的一部分）；Worker 自己合成的原因没有，为 null。
/// </summary>
internal sealed record WorkerReason(string Category, string Key, string Value, string Message,
    string? MessageId = null, IReadOnlyList<KeyValuePair<string, string>>? Params = null);

/// <summary>
/// 前置 Worker 本地日志（回退记录写本地日志，应答不加字段）。
/// 一行一个 JSON 对象；路径由 <c>--log</c> 给出，未给时写标准错误。写失败只丢这一条，不影响作业。
/// </summary>
internal sealed class WorkerLog(TextWriter sink)
{
    private readonly Lock _gate = new();

    public void Job(string requestId, string command, string outcome, int? exitCode, IReadOnlyList<WorkerReason> reasons, string? fingerprint, string? reuse = null)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("utc", Now());
            w.WriteString("event", "job");
            w.WriteString("requestId", requestId);
            w.WriteString("command", command);
            w.WriteString("outcome", outcome);
            if (exitCode is int code)
            {
                w.WriteNumber("exitCode", code);
            }

            w.WriteString("engine", SlicerNet.Core.EngineInfo.Name + " " + SlicerNet.Core.EngineInfo.Version);
            if (fingerprint is not null)
            {
                w.WriteString("fingerprint", fingerprint);
            }

            if (reuse is not null)
            {
                w.WriteString("reuse", reuse);
            }

            w.WriteStartArray("reasons");
            foreach (WorkerReason r in reasons)
            {
                w.WriteStartObject();
                w.WriteString("category", r.Category);
                w.WriteString("key", r.Key);
                w.WriteString("value", r.Value);
                w.WriteString("message", r.Message);
                if (r.MessageId is not null)
                {
                    w.WriteString("message_id", r.MessageId);
                }

                if (r.Params is { Count: > 0 })
                {
                    w.WriteStartObject("params");
                    foreach (KeyValuePair<string, string> p in r.Params)
                    {
                        w.WriteString(p.Key, p.Value);
                    }

                    w.WriteEndObject();
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        Write(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    public void Event(string name, string detail)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("utc", Now());
            w.WriteString("event", name);
            w.WriteString("detail", detail);
            w.WriteEndObject();
        }

        Write(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                sink.WriteLine(line);
                sink.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
        }
    }

    // 日志时刻只进本地日志，不进任何引擎输出（单次读钟约束针对切片产物）。
#pragma warning disable RS0030
    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
#pragma warning restore RS0030
}
