using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>decal-list</c>（本库新增只读命令）：<c>{object?, outlines?}</c> → <c>{objects:[…]}</c>，读回物体（或全部物体）的贴花及其派生零件。不加修订号、不释放留存作业、不写文件。
/// </summary>
internal sealed class DecalListCommand : IWorkerCommand
{
    public const string ShapeMessage = "Decal list requires an optional object index.";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("decal-list", CommandHandling.Self, "document session: decals of an object or of all objects (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new DecalListCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        if (!Read(request.Payload, "object", out ulong? target, out bool outlines))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", ShapeMessage);
            return true;
        }

        int? index = target is ulong t ? (int)Math.Min(t, int.MaxValue) : null;
        byte[]? data = DecalEdit.List(DocumentSessionHost.Session.Current, index, out string? error, outlines);
        if (data is null)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", error);
            return true;
        }

        if (outlines)
        {
            // 带轮廓时帧可能很大：同工程模式的帧上限；不带时照旧。
            ProjectCommandSupport.ReplyBounded(request, context, w => w.WriteRawValue(data, skipInputValidation: true));
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => w.WriteRawValue(data, skipInputValidation: true));
        return true;
    }

    /// <summary>
    /// 载荷：对象，字段只有可选的 <paramref name="objectField"/>（<c>object</c> 为 uint32；工程模式 <c>objectId</c> 为 uint64）与 <paramref name="binding"/> 中的字段
    /// （工程模式的绑定，由调用方另读），另可有布尔 <c>outlines</c>（缺省 false）；不认识的字段、重复字段、类型不对时 false。
    /// </summary>
    internal static bool Read(JsonElement p, string objectField, out ulong? target, out bool outlines, params string[] binding)
    {
        target = null;
        outlines = false;
        if (p.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty f in p.EnumerateObject())
        {
            if ((f.Name != objectField && Array.IndexOf(binding, f.Name) < 0 && f.Name != "outlines") || !seen.Add(f.Name))
            {
                return false;
            }
        }

        if (p.TryGetProperty("outlines", out JsonElement ol))
        {
            if (ol.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            outlines = ol.GetBoolean();
        }

        if (!p.TryGetProperty(objectField, out JsonElement o))
        {
            return true;
        }

        if (o.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        if (objectField == "object")
        {
            if (!o.TryGetUInt32(out uint small))
            {
                return false;
            }

            target = small;
        }
        else
        {
            if (!o.TryGetUInt64(out ulong big))
            {
                return false;
            }

            target = big;
        }

        return true;
    }
}
