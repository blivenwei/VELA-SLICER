using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-save</c>：已打开的工程权威按当前 <c>nativeRevision</c> 存成工程 3MF。照应用 Worker〔WorkerHost.ProjectSave.cs；ProjectSaveContracts.cs〕与原生〔RC2
/// project_save.inc〕：恰好的字段集、颜色来源、目标形式、绑定、受保护输入，
/// 再原生的目标检查与保存（<see cref="ProjectSave.SaveProject"/>）。2.4 兼容导出已去掉（负责人 2026-12-11），带 compatibility 的请求按多余字段回 InvalidArgument。内联；成功回 Success、无 data；会话、修订号与当前盘都不变（保存不是编辑，脏标记由应用按应答自己清）。
/// </summary>
internal sealed class ProjectSaveCommand : IWorkerCommand
{
    private const string Command = "project-save";

    private static readonly string[] Required = ["sessionId", "authorityId", "expectedNativeRevision", "outputPath", "overwrite"];
    private static readonly string[] Optional = ["colourSource"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "saves a SliceCore project authority as a project 3MF");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSaveCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Inline(request, context, () => Handle(request, context));
        return true;
    }

    private static string Handle(WorkerRequest request, WorkerCommandContext context)
    {
        JsonElement p = request.Payload;
        if (p.ValueKind != JsonValueKind.Object)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Payload must be a JSON object.");
        }

        // 字段集逐字（ProjectSaveProtocol.Decode：名字 Ordinal、不重复、必填齐、无多余）。
        var names = new HashSet<string>(StringComparer.Ordinal);
        bool exact = true;
        foreach (JsonProperty prop in p.EnumerateObject())
        {
            exact &= names.Add(prop.Name) && (Array.IndexOf(Required, prop.Name) >= 0 || Array.IndexOf(Optional, prop.Name) >= 0);
        }

        foreach (string r in Required)
        {
            exact &= names.Contains(r);
        }

        if (!exact)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument",
                "Fields must be exactly " + string.Join(", ", Required) + " (optional " + string.Join(", ", Optional) + ").");
        }

        // 反序列化（Web 缺省：数字可写成字符串；值类型不收 null）。类型不对时回原版 JsonException 原文（ProjectContract.SaveInput）。
        if (ProjectContract.SaveInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (Read(p, out Guid session, out Guid authorityId, out ulong revision, out string? target, out bool overwrite, out string? bad) is false)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
        }

        ColourSource? colourSource = null;
        if (p.TryGetProperty("colourSource", out JsonElement cs) && cs.ValueKind != JsonValueKind.Null && (colourSource = ColourSource.Read(cs)) is null)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Invalid colour source references.");
        }

        if (session == Guid.Empty || authorityId == Guid.Empty)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Session and authority are required.");
        }

        if (!ProjectCommandSupport.ValidPath(target) || !Path.IsPathFullyQualified(target!) || !string.Equals(Path.GetExtension(target), ".3mf", StringComparison.OrdinalIgnoreCase))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "outputPath must be an absolute .3mf path.");
        }

        if (ProjectAuthorities.Bind(session, authorityId, revision) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.UnknownAuthority);
        }

        string full;
        try
        {
            full = Path.GetFullPath(target!);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "outputPath must be an absolute .3mf path.");
        }

        if (ProjectAuthorities.IsProtectedInput(full) || DocumentSessionHost.IsOwnedPath(full))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "The project cannot replace an owned source input.");
        }

        if (!DocumentSessionHost.Enabled)
        {
            return ProjectGeomEditSupport.Result(request, "Unsupported", MessageTable.Format("E-WRK-PRJ-SAVE-SESSION"));
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            return ProjectGeomEditSupport.Result(request, "ConfigurationInvalid", PresetCommandSupport.NoResources);
        }

        ProjectSaveOutcome saved = ProjectSave.SaveProject(authority, full, overwrite, colourSource, library, DocumentSessionHost.Generator, CancellationToken.None);
        return ProjectGeomEditSupport.Result(request, saved.ErrorCode, saved.Message);
    }

    /// <summary>载荷字段：<c>sessionId</c> / <c>authorityId</c> 为 Guid 字符串、<c>expectedNativeRevision</c> 为 uint64（可写成数字串）、<c>outputPath</c>
    /// 为字符串或 null、<c>overwrite</c> 为布尔、<c>colourSource</c> 为对象或 null。类型不对时返回 false，<paramref name="bad"/> 为字段名。</summary>
    private static bool Read(JsonElement p, out Guid session, out Guid authority, out ulong revision, out string? target, out bool overwrite, out string? bad)
    {
        session = Guid.Empty;
        authority = Guid.Empty;
        revision = 0;
        target = null;
        overwrite = false;
        bad = null;
        if (!(p.GetProperty("sessionId") is { ValueKind: JsonValueKind.String } s && s.TryGetGuid(out session)))
        {
            bad = "sessionId";
            return false;
        }

        if (!(p.GetProperty("authorityId") is { ValueKind: JsonValueKind.String } a && a.TryGetGuid(out authority)))
        {
            bad = "authorityId";
            return false;
        }

        JsonElement r = p.GetProperty("expectedNativeRevision");
        if (!(r.ValueKind == JsonValueKind.Number ? r.TryGetUInt64(out revision)
            : r.ValueKind == JsonValueKind.String && ulong.TryParse(r.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out revision)))
        {
            bad = "expectedNativeRevision";
            return false;
        }

        JsonElement o = p.GetProperty("outputPath");
        if (o.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            bad = "outputPath";
            return false;
        }

        target = o.ValueKind == JsonValueKind.String ? WorkerFrames.TryString(o) : null;
        JsonElement w = p.GetProperty("overwrite");
        if (w.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            bad = "overwrite";
            return false;
        }

        overwrite = w.ValueKind == JsonValueKind.True;
        if (p.TryGetProperty("colourSource", out JsonElement cs) && cs.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
        {
            bad = "colourSource";
            return false;
        }

        return true;
    }
}
