using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>decal-inspect</c>（本库新增只读命令）：<c>{object, part?, fontPath?}</c> → <c>{parts:[…]}</c>，列出物体里的旧文字 / SVG 零件、可否转换为贴花与原因码；
/// 给了字体时附转换前后对比。不加修订号、不释放留存作业、不写文件。
/// </summary>
internal sealed class DecalInspectCommand : IWorkerCommand
{
    public const string ShapeMessage = "Decal inspect requires object, optional part and optional absolute fontPath.";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("decal-inspect", CommandHandling.Self, "document session: text parts that can become decals (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new DecalInspectCommand());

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

        if (!Read(request.Payload, "object", out ulong target, out ulong? part, out string? font))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", ShapeMessage);
            return true;
        }

        byte[]? data = DecalEdit.Inspect(DocumentSessionHost.Session.Current, (int)Math.Min(target, int.MaxValue), part, font, out string? error);
        if (data is null)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", error);
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => w.WriteRawValue(data, skipInputValidation: true));
        return true;
    }

    /// <summary>
    /// 载荷：对象，字段恰为 <paramref name="objectField"/>（uint32；工程模式为实体 ID uint64）、可选 <c>part</c>（uint64）与 <c>fontPath</c>（绝对路径，≤ 4096 字符），
    /// 另允许 <paramref name="binding"/> 中的字段（工程模式的绑定，由调用方另读）。
    /// </summary>
    internal static bool Read(JsonElement p, string objectField, out ulong target, out ulong? part, out string? font, params string[] binding)
    {
        target = 0;
        part = null;
        font = null;
        if (p.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty f in p.EnumerateObject())
        {
            if ((f.Name != objectField && f.Name is not ("part" or "fontPath") && Array.IndexOf(binding, f.Name) < 0) || !seen.Add(f.Name))
            {
                return false;
            }
        }

        if (!p.TryGetProperty(objectField, out JsonElement o) || o.ValueKind != JsonValueKind.Number
            || !(objectField == "object" ? o.TryGetUInt32(out uint small) && (target = small) == small : o.TryGetUInt64(out target)))
        {
            return false;
        }

        if (p.TryGetProperty("part", out JsonElement pv))
        {
            if (pv.ValueKind != JsonValueKind.Number || !pv.TryGetUInt64(out ulong id))
            {
                return false;
            }

            part = id;
        }

        if (p.TryGetProperty("fontPath", out JsonElement fv))
        {
            if (fv.ValueKind != JsonValueKind.String || fv.GetString() is not { Length: > 0 and <= 4096 } path || !Path.IsPathFullyQualified(path)
                || path.Contains('\0', StringComparison.Ordinal))
            {
                return false;
            }

            font = path;
        }

        return true;
    }
}
