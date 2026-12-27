using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// 工程命令（<c>project-*</c>）的共用件：只在独立运行时自处理（有原版时转发），共用前段照应用 Worker：Busy → 绑定（session、authority、修订号）。
/// 载荷照原版的读法（<c>JsonSerializerDefaults.Web</c>：属性名不分大小写、数字也可写成字符串、缺省字段取缺省值）；
/// 字段类型不对、缺键时照原版回 .NET 异常原文（<see cref="ProjectContract"/> 的 <c>JsonException</c> 文本、<c>JsonElement</c> 取值的文本）。
/// </summary>
internal static class ProjectCommandSupport
{
    /// <summary>绑定失败的共用句（原版逐字）。</summary>
    public const string UnknownAuthority = "Unknown authority, session or native revision.";

    /// <summary>快照命令的代次不符（原版逐字）。</summary>
    public const string GenerationChanged = "Worker generation changed.";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>帧的 requestId 作 Guid（原版帧的 requestId 即 Guid）；不是 Guid 时为 <see cref="Guid.Empty"/>。</summary>
    public static Guid RequestGuid(WorkerRequest request) => Guid.TryParse(request.RequestId, out Guid id) ? id : Guid.Empty;

    /// <summary>能力表行：有原版时转发，独立运行时自处理。</summary>
    public static WorkerCommandCapability Capability(string command, string note) =>
        new(command, CommandHandling.Forwarded, "forwarded to the reference worker", (CommandHandling.Self, "project authority: " + note));

    /// <summary>原版 Worker 级的 Busy（<c>NativeBusy</c>，message 为 null）：本库长操作槽（import、append、slice、project-open 等）在用时写 Busy 应答并返回 true。</summary>
    public static bool ReplyIfBusy(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Session.OperationInProgress)
        {
            return false;
        }

        context.Reply(WorkerFrames.Response(request.RequestId, "result", "Busy"));
        return true;
    }

    /// <summary>result 帧；<paramref name="message"/> 原样写（原版为 null 的照 null）。</summary>
    public static void Reply(WorkerRequest request, WorkerCommandContext context, string errorCode, string? message, Action<Utf8JsonWriter>? data = null) =>
        context.Reply(WorkerFrames.Response(request.RequestId, "result", errorCode, message, data));

    /// <summary>带 data 的 Success 帧；超过 4 Mi 字符时照原版改回 Unsupported "Response exceeds control frame budget."。</summary>
    public static void ReplyBounded(WorkerRequest request, WorkerCommandContext context, Action<Utf8JsonWriter> data)
    {
        string frame = WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, data);
        context.Reply(frame.Length > PresetCommandSupport.FrameBudget
            ? WorkerFrames.Response(request.RequestId, "result", "Unsupported", "Response exceeds control frame budget.")
            : frame);
    }

    /// <summary>绑定之后的按盘派生（scene、mesh、paint-export、scene-validation 共用）：失败时已应答，返回 null。</summary>
    public static DocumentState? Derive(WorkerRequest request, WorkerCommandContext context, ProjectAuthority authority, ulong plate, out ProjectPlatePlan? plan)
    {
        DocumentState? derived = ProjectLoad.Derive(authority.Session.Current, authority.Facts, plate, out string code, out string? message, out plan);
        if (derived is null)
        {
            Reply(request, context, code, message);
        }

        return derived;
    }

    /// <summary>字段类型不对、而 <see cref="ProjectContract"/> 收得下时的兜底文本（消息表 <c>E-WRK-PRJ-PAYLOAD</c>）。</summary>
    public static string PayloadText(string field) => MessageTable.Format("E-WRK-PRJ-PAYLOAD", ("field", field));

    /// <summary><c>JsonElement.GetProperty</c> 缺键时的 .NET 原文（KeyNotFoundException）。</summary>
    public const string KeyNotFound = "The given key was not present in the dictionary.";

    /// <summary><c>JsonElement.GetUInt64</c> 等值越界、<c>GetGuid</c> 格式不对时的 .NET 原文（FormatException）。</summary>
    public const string InvalidFormat = "One of the identified items was in an invalid format.";

    /// <summary><c>JsonElement</c> 取值类型不对时的 .NET 原文（InvalidOperationException）；<paramref name="expected"/> 为 Number、String、Boolean、Array 等。</summary>
    public static string WrongType(string expected, JsonValueKind actual) =>
        "The requested operation requires an element of type '" + expected + "', but the target element has type '" + actual + "'.";

    /// <summary>原版反序列化 <paramref name="record"/> 收不下时回 InvalidArgument 带 <c>JsonException</c> 原文；已应答返回 true。</summary>
    public static bool ReplyIfRefused(WorkerRequest request, WorkerCommandContext context, ProjectContract record)
    {
        if (request.Payload.ValueKind != JsonValueKind.Object || record.Refusal(request.Payload) is not { } refused)
        {
            return false;
        }

        Reply(request, context, "InvalidArgument", refused);
        return true;
    }

    /// <summary>绑定（<c>ProjectAuthorityRequest</c>）：取 <c>sessionId</c>、<c>authorityId</c>、<c>expectedNativeRevision</c> 查登记表。类型不对回
    /// InvalidArgument（<c>JsonException</c> 原文），对不上回 InvalidArgument <see cref="UnknownAuthority"/>；都已应答、返回 null。</summary>
    public static ProjectAuthority? Bind(WorkerRequest request, WorkerCommandContext context)
    {
        if (ReplyIfRefused(request, context, ProjectContract.AuthorityRequest))
        {
            return null;
        }

        if (!TryGuid(request.Payload, "sessionId", out Guid session, out string? bad)
            || !TryGuid(request.Payload, "authorityId", out Guid authority, out bad)
            || !TryUInt64(request.Payload, "expectedNativeRevision", out ulong revision, out bad))
        {
            Reply(request, context, "InvalidArgument", PayloadText(bad!));
            return null;
        }

        if (request.Payload.ValueKind != JsonValueKind.Object || ProjectAuthorities.Bind(session, authority, revision) is not { } bound)
        {
            Reply(request, context, "InvalidArgument", UnknownAuthority);
            return null;
        }

        return bound;
    }

    /// <summary>
    /// <c>plateEntityId</c>（原版 <c>GetProperty("plateEntityId").GetUInt64()</c>）：键名区分大小写；缺键、不是数、不是 uint64 时回 InvalidArgument 带 .NET 原文，
    /// 为 0 回 InvalidArgument（原版无 message）；都已应答、返回 null。
    /// </summary>
    /// <param name="offPlate">0 也收下：不在任何盘上的实例（D-MPL-005），只有读几何的三个命令给。</param>
    public static ulong? PlateId(WorkerRequest request, WorkerCommandContext context, bool offPlate = false)
    {
        ulong plate = 0;
        string? refused = request.Payload.ValueKind != JsonValueKind.Object ? WrongType("Object", request.Payload.ValueKind)
            : !request.Payload.TryGetProperty("plateEntityId", out JsonElement e) ? KeyNotFound
            : e.ValueKind != JsonValueKind.Number ? WrongType("Number", e.ValueKind)
            : !e.TryGetUInt64(out plate) ? InvalidFormat
            : null;
        if (refused is not null)
        {
            Reply(request, context, "InvalidArgument", refused);
            return null;
        }

        if (plate == 0 && !offPlate)
        {
            Reply(request, context, "InvalidArgument", null);
            return null;
        }

        return plate;
    }

    /// <summary>
    /// 应答的绑定字段（原版记录 <c>ProjectWorkerOpened</c> 等的前四项，camelCase）：<c>authorityId</c>、<c>identity</c>、<c>publishedSceneRevision</c>、
    /// <c>nativeRevision</c>。调用方已写对象开头。
    /// </summary>
    public static void WriteBinding(Utf8JsonWriter w, Guid authorityId, ProjectIdentity identity, long publishedSceneRevision, ulong nativeRevision)
    {
        w.WriteString("authorityId", authorityId.ToString("D"));
        w.WritePropertyName("identity");
        WriteIdentity(w, identity);
        w.WriteNumber("publishedSceneRevision", publishedSceneRevision);
        w.WriteNumber("nativeRevision", nativeRevision);
    }

    public static void WriteBinding(Utf8JsonWriter w, ProjectAuthority a) => WriteBinding(w, a.Id, a.Identity, a.PublishedSceneRevision, a.NativeRevision);

    public static void WriteIdentity(Utf8JsonWriter w, ProjectIdentity identity)
    {
        w.WriteStartObject();
        w.WriteString("sessionId", identity.SessionId.ToString("D"));
        w.WriteString("requestId", identity.RequestId.ToString("D"));
        w.WriteNumber("sceneRevision", identity.SceneRevision);
        w.WriteString("sourceSha256", identity.SourceSha256);
        w.WriteEndObject();
    }

    /// <summary>输出路径（照应用 ReadProjectGeometry）：路径合法且不是已登记权威的自有副本时返回规范化的完整路径，<paramref name="absolute"/> 时另要求是绝对路径；否则 null。</summary>
    public static string? OutputPath(WorkerRequest request, bool absolute, out bool typeError)
    {
        typeError = false;
        JsonElement? e = Find(request.Payload, "outputPath");
        if (e is { ValueKind: not (JsonValueKind.String or JsonValueKind.Null) })
        {
            typeError = true;
            return null;
        }

        string? path = e is { ValueKind: JsonValueKind.String } s ? WorkerFrames.TryString(s) : null;
        if (!ValidPath(path) || (absolute && !System.IO.Path.IsPathFullyQualified(path!)))
        {
            return null;
        }

        string full;
        try
        {
            full = System.IO.Path.GetFullPath(path!);
        }
        catch (Exception x) when (x is ArgumentException or NotSupportedException or System.IO.PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }

        return ProjectAuthorities.IsProtectedInput(full) || DocumentSessionHost.IsOwnedPath(full) ? null : full;
    }

    /// <summary>原版 <c>ProjectWorkerProtocol.ValidPath</c>：非空白、≤ 32768、无 NUL、严格 UTF-8。</summary>
    public static bool ValidPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 32768 || value.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            StrictUtf8.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>不分大小写找属性（同名多个时取最后一个，同 System.Text.Json）；载荷不是对象或没有时 null。</summary>
    public static JsonElement? Find(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement? found = null;
        foreach (JsonProperty p in payload.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                found = p.Value;
            }
        }

        return found;
    }

    /// <summary>Guid 字段：缺省或 null 为 <see cref="Guid.Empty"/>；不是 Guid 字符串时返回 false（<paramref name="bad"/> 为字段名）。</summary>
    public static bool TryGuid(JsonElement payload, string name, out Guid value, out string? bad)
    {
        value = Guid.Empty;
        bad = null;
        if (Find(payload, name) is not { } e || e.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (e.ValueKind == JsonValueKind.String && e.TryGetGuid(out value))
        {
            return true;
        }

        bad = name;
        return false;
    }

    /// <summary>uint64 字段：缺省为 0；不是数字（或数字字符串）时返回 false。null 也不合（原版值类型不收 null）。</summary>
    public static bool TryUInt64(JsonElement payload, string name, out ulong value, out string? bad)
    {
        value = 0;
        bad = null;
        if (Find(payload, name) is not { } e)
        {
            return true;
        }

        if (TryUInt64Value(e, out value))
        {
            return true;
        }

        bad = name;
        return false;
    }

    /// <summary>int64 字段：缺省为 <paramref name="fallback"/>；<paramref name="nullable"/> 时 null 取缺省值；不是数字时返回 false。</summary>
    public static bool TryInt64(JsonElement payload, string name, long fallback, bool nullable, out long value, out bool present, out string? bad)
    {
        value = fallback;
        present = false;
        bad = null;
        if (Find(payload, name) is not { } e || (nullable && e.ValueKind == JsonValueKind.Null))
        {
            return true;
        }

        if (e.ValueKind == JsonValueKind.Number ? e.TryGetInt64(out value)
            : e.ValueKind == JsonValueKind.String && long.TryParse(e.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
        {
            present = true;
            return true;
        }

        value = fallback;
        bad = name;
        return false;
    }

    /// <summary>uint32 字段：缺省为 0；不是数字时返回 false。</summary>
    public static bool TryUInt32(JsonElement payload, string name, out uint value, out string? bad)
    {
        value = 0;
        bad = null;
        if (Find(payload, name) is not { } e)
        {
            return true;
        }

        if (e.ValueKind == JsonValueKind.Number ? e.TryGetUInt32(out value)
            : e.ValueKind == JsonValueKind.String && uint.TryParse(e.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        bad = name;
        return false;
    }

    /// <summary>bool 字段：缺省为 <paramref name="fallback"/>；不是布尔时返回 false。</summary>
    public static bool TryBool(JsonElement payload, string name, bool fallback, out bool value, out string? bad)
    {
        value = fallback;
        bad = null;
        if (Find(payload, name) is not { } e)
        {
            return true;
        }

        if (e.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = e.ValueKind == JsonValueKind.True;
            return true;
        }

        bad = name;
        return false;
    }

    /// <summary>string 字段：缺省或 null 为 null；不是字符串时返回 false。</summary>
    public static bool TryString(JsonElement payload, string name, out string? value, out string? bad)
    {
        value = null;
        bad = null;
        if (Find(payload, name) is not { } e || e.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (e.ValueKind == JsonValueKind.String)
        {
            value = e.GetString();
            return true;
        }

        bad = name;
        return false;
    }

    private static bool TryUInt64Value(JsonElement e, out ulong value)
    {
        value = 0;
        return e.ValueKind == JsonValueKind.Number ? e.TryGetUInt64(out value)
            : e.ValueKind == JsonValueKind.String && ulong.TryParse(e.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
