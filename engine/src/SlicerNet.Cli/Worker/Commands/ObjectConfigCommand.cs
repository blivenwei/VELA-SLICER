using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>object-config</c>：对象或部件自身设置的补丁，全有或全无；应答 data 为更新后的完整场景摘要。载荷检查照原版 Worker：objectIndex ≥ 0、volumeIndex ≥ −1（int32），config 为对象且各值为字符串或 null。
/// </summary>
internal sealed class ObjectConfigCommand : IWorkerCommand
{
    private const string PayloadMessage = "object-config needs objectIndex >= 0, volumeIndex >= -1 and a config object of strings.";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("object-config", CommandHandling.Self, "document session: per-object / per-part settings in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ObjectConfigCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        // 原版依次 GetProperty("objectIndex").GetInt32()、volumeIndex 同、GetProperty("config")，异常回 InvalidArgument 带 .NET 异常原文。
        string? refused = IntField(request, "objectIndex", out int objectIndex);
        int volumeIndex = 0;
        JsonElement config = default;
        refused ??= IntField(request, "volumeIndex", out volumeIndex);
        refused ??= request.HasPayload("config", out config) ? null : KeyNotFound;
        if (refused is not null)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", refused);
            return true;
        }

        if (objectIndex < 0 || volumeIndex < -1 || config.ValueKind != JsonValueKind.Object || !StringsOrNull(config))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", PayloadMessage);
            return true;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = ObjectConfigEdit.Apply(cur, objectIndex, volumeIndex, config);
        if (!r.Succeeded)
        {
            DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return true;
        }

        if (!session.TryCommit(cur.Revision, r.State!, out DocumentState committed))
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        byte[] summary = SceneSummaryWriter.Write(committed);
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => w.WriteRawValue(summary));
        return true;
    }

    private const string KeyNotFound = "The given key was not present in the dictionary.";

    /// <summary><c>GetProperty(name).GetInt32()</c> 的 .NET 异常原文：缺键、不是数、不是 32 位整数；合格时为 null。</summary>
    private static string? IntField(WorkerRequest request, string name, out int value)
    {
        value = 0;
        if (!request.HasPayload(name, out JsonElement e))
        {
            return KeyNotFound;
        }

        if (e.ValueKind != JsonValueKind.Number)
        {
            return "The requested operation requires an element of type 'Number', but the target element has type '" + e.ValueKind + "'.";
        }

        return e.TryGetInt32(out value) ? null : "One of the identified items was in an invalid format.";
    }

    private static bool StringsOrNull(JsonElement config)
    {
        foreach (JsonProperty p in config.EnumerateObject())
        {
            if (p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                return false;
            }
        }

        return true;
    }
}
