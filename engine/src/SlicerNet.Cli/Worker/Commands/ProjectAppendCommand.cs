using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-append</c>：把模型文件（应用自有副本）加到工程的一块盘上。照应用 Worker〔WorkerHost.ProjectWorkflow.cs〕与原生〔RC2 project_workflow.inc
/// <c>orca_project_append_model_json</c>〕：
/// Busy → 恰好七个字段 → 载荷 → 绑定形状、绝对路径、非受保护输入、文件存在、盘 ID → 绑定 → 释放留存作业 → accepted → 追加（<see cref="ProjectWorkflow.Append"/>，进度帧
/// <c>append</c>，可取消）→ 提交 → 读回（带 <c>workflowReport</c>）。
/// </summary>
internal sealed class ProjectAppendCommand : IWorkerCommand
{
    private const string Command = "project-append";

    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "inputPath", "plateEntityId"];

    /// <summary>同 <see cref="Fields"/>，另带 <c>sourceFile</c>（用户文件的真实路径，只写进来源记录）。</summary>
    private static readonly string[] FieldsWithSource = [.. Fields, "sourceFile"];

    /// <summary>同上，另带 <c>members</c>（粘贴时要留的实例 [{objectIndex, instanceIndex}]）。</summary>
    private static readonly string[] FieldsWithMembers = [.. Fields, "members"];

    private static readonly string[] FieldsWithSourceAndMembers = [.. Fields, "sourceFile", "members"];

    /// <summary>可另带的键（各至多一次）：<c>sourceFile</c>、<c>members</c>、<c>filamentMap</c>（源 → 目标耗材映射）。</summary>
    private static readonly string[] Optional = ["sourceFile", "members", "filamentMap"];

    /// <summary>members 不合时的文字（同 append-model 的粘贴成员表）。</summary>
    internal const string MembersMessage = "project-append members must be 1..4096 {objectIndex, instanceIndex} pairs of non-negative integers.";

    /// <summary>filamentMap 不合时的文字（目标号的界由追加按目标盘的有效配置校验）。</summary>
    internal const string FilamentMapMessage = "project-append filamentMap must be 1..64 integers.";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "appends a model file to a plate of a SliceCore project authority (accepted, cancellable)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectAppendCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginEdit())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return true;
        }

        string? refused;
        ProjectAuthority? authority = null;
        ProjectGeomEditSupport.Binding? b = null;
        string path = string.Empty;
        string? sourceFile = null;
        IReadOnlyList<(int, int)>? members = null;
        IReadOnlyList<int>? filamentMap = null;
        ulong plate = 0;
        try
        {
            refused = Prepare(request, out authority, out b, out path, out plate, out sourceFile, out members, out filamentMap);
        }
#pragma warning disable CA1031 // 任何意外都以错误应答结束（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            refused = ProjectGeomEditSupport.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, SlicerNet.Core.Messages.MessageTable.Format("E-WRK-PRJ-INTERNAL")));
        }

        if (refused is not null)
        {
            model.EndOperation();
            context.Reply(refused);
            return true;
        }

        ProjectGeomEditSupport.StartWorkflow(request, context, authority!, b!, "append", "Project append cancelled before publication",
            (state, facts, progress, cancel) => ProjectWorkflow.Append(state, facts, path, plate, progress, cancel, sourceFile, members, filamentMap));
        return true;
    }

    /// <summary>受理前的检查与绑定；不合时返回结果帧。</summary>
    private static string? Prepare(WorkerRequest request, out ProjectAuthority? authority, out ProjectGeomEditSupport.Binding? b, out string path, out ulong plate,
        out string? sourceFile, out IReadOnlyList<(int, int)>? members, out IReadOnlyList<int>? filamentMap)
    {
        authority = null;
        sourceFile = null;
        members = null;
        filamentMap = null;
        path = string.Empty;
        plate = 0;
        JsonElement payload = request.Payload;
        b = null;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields) && !ProjectGeomEditSupport.ExactFields(payload, FieldsWithSource)
            && !ProjectGeomEditSupport.ExactFields(payload, FieldsWithMembers) && !ProjectGeomEditSupport.ExactFields(payload, FieldsWithSourceAndMembers)
            && !FieldsWithFilamentMap(payload))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project workflow requires its exact fields and authority binding.");
        }

        if (ProjectContract.AppendInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if ((b = ProjectGeomEditSupport.ReadBinding(payload, out string? typeError)) is null
            || !ProjectCommandSupport.TryString(payload, "inputPath", out string? input, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "plateEntityId", out plate, out typeError)
            || !ProjectCommandSupport.TryString(payload, "sourceFile", out string? sourceText, out typeError))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (sourceText is not null && !SourceFileField.TryNormalize(sourceText, out sourceFile))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", SourceFileField.Message(Command));
        }

        if (payload.TryGetProperty("members", out JsonElement memberList) && memberList.ValueKind != JsonValueKind.Null)
        {
            if ((members = Members(memberList)) is null)
            {
                return ProjectGeomEditSupport.Result(request, "InvalidArgument", MembersMessage);
            }
        }

        if (payload.TryGetProperty("filamentMap", out JsonElement mapField) && mapField.ValueKind != JsonValueKind.Null)
        {
            if ((filamentMap = FilamentMapField.Read(mapField)) is not { Count: > 0 and <= 64 })
            {
                return ProjectGeomEditSupport.Result(request, "InvalidArgument", FilamentMapMessage);
            }
        }

        if (!b.Valid || !ProjectCommandSupport.ValidPath(input) || plate == 0 || !Path.IsPathFullyQualified(input!)
            || ProjectAuthorities.IsProtectedInput(input!) || !File.Exists(input))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Append needs an existing absolute owned input and target plate.");
        }

        try
        {
            path = Path.GetFullPath(input!);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", e.Message);
        }

        if ((authority = ProjectGeomEditSupport.Bind(b)) is null)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown workflow authority or stale revision.");
        }

        return ProjectGeomEditSupport.Release(request, Command);
    }

    /// <summary>带 <c>filamentMap</c> 的载荷：七个必有字段各一次，另只有 <see cref="Optional"/> 里的键（各至多一次），且含 <c>filamentMap</c>。</summary>
    private static bool FieldsWithFilamentMap(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("filamentMap", out _))
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in payload.EnumerateObject())
        {
            if ((Array.IndexOf(Fields, p.Name) < 0 && Array.IndexOf(Optional, p.Name) < 0) || !seen.Add(p.Name))
            {
                return false;
            }
        }

        foreach (string f in Fields)
        {
            if (!seen.Contains(f))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>粘贴成员表：1..4096 个恰两键 <c>{objectIndex, instanceIndex}</c>（非负 int32）；不合为 null。</summary>
    private static List<(int, int)>? Members(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > 4096)
        {
            return null;
        }

        var result = new List<(int, int)>(list.GetArrayLength());
        foreach (JsonElement m in list.EnumerateArray())
        {
            if (!ProjectGeomEditSupport.ExactFields(m, ["objectIndex", "instanceIndex"])
                || m.GetProperty("objectIndex") is not { ValueKind: JsonValueKind.Number } o || !o.TryGetInt32(out int oi) || oi < 0
                || m.GetProperty("instanceIndex") is not { ValueKind: JsonValueKind.Number } i || !i.TryGetInt32(out int ii) || ii < 0)
            {
                return null;
            }

            result.Add((oi, ii));
        }

        return result;
    }
}
