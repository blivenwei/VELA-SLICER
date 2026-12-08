using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SlicerNet.Cli.Worker;

internal sealed record WorkerRequest(string RequestId, string Command, JsonElement Payload, string Raw)
{
    /// <summary>requestId 的规范键（GUID 小写 D 格式），用于作业表、待应答表与取消匹配。</summary>
    public string Key { get; } = WorkerFrames.KeyOf(RequestId) ?? RequestId;

    /// <summary>载荷中名为 <paramref name="name"/> 的字符串；没有、不是字符串或含孤立代理项（读不出）时 null。</summary>
    public string? PayloadString(string name) =>
        Payload.ValueKind == JsonValueKind.Object && Payload.TryGetProperty(name, out JsonElement e) ? WorkerFrames.TryString(e) : null;

    public bool HasPayload(string name, out JsonElement value)
    {
        value = default;
        return Payload.ValueKind == JsonValueKind.Object && Payload.TryGetProperty(name, out value);
    }
}

internal sealed record OutputReservation(string JobKey, string GcodePath, string PreviewPath);

/// <summary>
/// 协议 v1 的帧读写：一行一个 JSON，UTF-8；请求 <c>{protocolVersion, requestId, command, payload}</c>，
/// 应答 <c>{protocolVersion, requestId, kind, errorCode, message?, data?}</c>。
/// 只解析分流要用的字段；解析不出的帧不由我方回答，原样转发，由原版给出它自己的错误应答。
/// </summary>
internal static class WorkerFrames
{
    public const int ProtocolVersion = 1;

    public static WorkerRequest? ParseRequest(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("protocolVersion", out JsonElement v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int version) || version != ProtocolVersion
                || !root.TryGetProperty("requestId", out JsonElement id) || id.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("command", out JsonElement command) || command.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string requestId = id.GetString()!;
            if (KeyOf(requestId) is null)
            {
                return null;
            }

            foreach (JsonProperty property in root.EnumerateObject())
            {
                // 顶层属性名读不成字符串（孤立代理项）时原版整帧反序列化失败、回 requestId 为零的错误：
                // 同样当作解析不出的帧。Name 读不成时抛 InvalidOperationException，由下面接住。
                _ = property.Name;
            }

            JsonElement payload = root.TryGetProperty("payload", out JsonElement p) ? p.Clone() : default;
            return new WorkerRequest(requestId, command.GetString()!, payload, line);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // 孤立代理项：GetString 抛 InvalidOperationException
        {
            return null;
        }
    }

    public static (string? Key, string? Kind) PeekResponse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            string? key = root.TryGetProperty("requestId", out JsonElement id) && id.ValueKind == JsonValueKind.String ? KeyOf(id.GetString()!) : null;
            string? kind = root.TryGetProperty("kind", out JsonElement k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            return (key, kind);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // 孤立代理项：GetString 抛 InvalidOperationException
        {
            return (null, null);
        }
    }

    /// <summary>
    /// 原版 <c>reserve-slice-output</c> 的 Success 应答中的预留：data 为 <c>{workerGeneration, requestJobId, gcodePath, previewPath}</c>。
    /// 不是 Success 或字段不全时 null。
    /// </summary>
    public static OutputReservation? PeekReservation(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("errorCode", out JsonElement code) || code.ValueKind != JsonValueKind.String || code.GetString() != "Success"
                || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("requestJobId", out JsonElement job) || job.ValueKind != JsonValueKind.String || KeyOf(job.GetString()!) is not { } key
                || !data.TryGetProperty("gcodePath", out JsonElement gcode) || gcode.ValueKind != JsonValueKind.String
                || !data.TryGetProperty("previewPath", out JsonElement preview) || preview.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return new OutputReservation(key, gcode.GetString()!, preview.GetString()!);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // 孤立代理项：GetString 抛 InvalidOperationException
        {
            return null;
        }
    }

    public static string? TryString(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return e.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static string? KeyOf(string text) =>
        Guid.TryParse(text, out Guid g) && g != Guid.Empty ? g.ToString("D") : null;

    /// <summary>
    /// 我方应答帧。<paramref name="data"/> 写 <c>data</c> 字段内容（为 null 时省略）。
    /// errorCode 取原版托管枚举名（Success、Busy、Cancelled、SliceFailed 等）。
    /// </summary>
    public static string Response(string requestId, string kind, string errorCode, string? message = null, Action<Utf8JsonWriter>? data = null)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("protocolVersion", ProtocolVersion);
            w.WriteString("requestId", requestId);
            w.WriteString("kind", kind);
            w.WriteString("errorCode", errorCode);
            if (message is not null)
            {
                w.WriteString("message", message);
            }

            if (data is not null)
            {
                w.WritePropertyName("data");
                data(w);
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string Request(string requestId, string command, Action<Utf8JsonWriter> payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("protocolVersion", ProtocolVersion);
            w.WriteString("requestId", requestId);
            w.WriteString("command", command);
            w.WritePropertyName("payload");
            payload(w);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>应答帧的 errorCode；读不出时 null。</summary>
    public static string? ErrorCodeOf(string line) => ReadPath(line, "errorCode");

    public static string? TcoJobId(string line) => ReadPath(line, "data", "tcoJob", "jobId");

    private static string? ReadPath(string line, params string[] path)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            JsonElement e = doc.RootElement;
            foreach (string name in path)
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e))
                {
                    return null;
                }
            }

            return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// 一行一帧的写端：<see cref="Write"/> 只入队，由专用线程按入队次序整行写出并刷新。
/// 入队不阻塞，因此可在持锁时调用而不会与对端的写阻塞互相等待（对端写不动时不卡住分流锁）；帧次序 = 入队次序。
/// 写失败（对端已关闭）后丢弃其余帧，对端关闭由读端发现。
/// </summary>
internal sealed class FrameWriter
{
    private static readonly byte[] NewLine = [(byte)'\n'];
    private readonly Queue<string> _queue = new();
    private readonly Stream _stream;

    /// <summary>已入队、尚未写出并刷新的帧数（<see cref="Drain"/> 用）。</summary>
    private int _pending;
    private bool _failed;

    public FrameWriter(Stream stream, string name)
    {
        _stream = stream;
        new Thread(Pump) { IsBackground = true, Name = name }.Start();
    }

    public void Write(string line)
    {
        lock (_queue)
        {
            _queue.Enqueue(line);
            _pending++;
            Monitor.PulseAll(_queue);
        }
    }

    /// <summary>
    /// 等到已入队的帧都已写出并刷新，或写端已失败，或写端连续 <paramref name="timeout"/> 没有进展。关闭传输之前调用，以免丢掉最后几帧。
    /// </summary>
    public void Drain(TimeSpan timeout)
    {
        // 不读时钟（RS0030）：分 20 段等待；写完一帧的唤醒不计数，只有整段没有进展才计一次。
        lock (_queue)
        {
            int idle = 0;
            while (_pending > 0 && !_failed && idle < 20)
            {
                if (!Monitor.Wait(_queue, timeout / 20))
                {
                    idle++;
                }
            }
        }
    }

    private void Pump()
    {
        try
        {
            while (true)
            {
                string line;
                lock (_queue)
                {
                    while (_queue.Count == 0)
                    {
                        Monitor.Wait(_queue);
                    }

                    line = _queue.Dequeue();
                }

                _stream.Write(Encoding.UTF8.GetBytes(line));
                _stream.Write(NewLine);
                _stream.Flush();
                lock (_queue)
                {
                    _pending--;
                    Monitor.PulseAll(_queue);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            lock (_queue)
            {
                _failed = true;
                Monitor.PulseAll(_queue);
            }
        }
    }
}
