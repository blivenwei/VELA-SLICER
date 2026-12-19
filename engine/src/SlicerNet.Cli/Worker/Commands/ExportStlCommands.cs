using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-export-stl</c>（本库新增命令）：模型模式把选中的（对象，实例）导出为二进制 STL，只读，会话不变。原版没有对应的 Worker 命令（在界面里直接写文件）。
/// 先回 accepted，后台导出（可取消），result <c>{notices}</c>。
/// </summary>
internal sealed class ModelExportStlCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(StlExport.Command, CommandHandling.Self, "document session: exports selected objects as binary STL");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelExportStlCommand());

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

        DocumentState state = DocumentSessionHost.Session.Current;
        if (ExportStlSupport.Parse(request.Payload, "object", "instance", out List<(long, long)>? raw, out bool each, out List<string>? outputs, out string? error) is false)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", error);
            return true;
        }

        var targets = new List<(int, int)>(raw!.Count);
        foreach ((long o, long i) in raw)
        {
            if (o < 0 || o >= state.Objects.Length || i < -1 || i >= state.Objects[(int)o].Instances.Length)
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", ExportStlSupport.OutsideMessage);
                return true;
            }

            targets.Add(((int)o, (int)i));
        }

        ExportStlSupport.Start(request, context, state, targets, each, outputs!);
        return true;
    }
}

/// <summary>
/// <c>project-export-stl</c>（本库新增命令）：工程权威上导出 STL，只读，目标为实体 ID（<c>instanceId</c> 0 为全部实例）。
/// 字段 = 三项绑定（同 <c>project-mesh</c>）+ <c>targets</c>、<c>each</c>、<c>outputs</c>。权威的会话与修订号都不变。
/// </summary>
internal sealed class ProjectExportStlCommand : IWorkerCommand
{
    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "targets", "each", "outputs"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(StlExport.ProjectCommand, "exports objects of a SliceCore project authority as binary STL (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectExportStlCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context))
        {
            return true;
        }

        if (!ProjectGeomEditSupport.ExactFields(request.Payload, Fields))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Project STL export requires the exact authority binding, targets, each and outputs.");
            return true;
        }

        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.ExportStlInput) || ProjectCommandSupport.Bind(request, context) is not { } authority)
        {
            return true;
        }

        if (ExportStlSupport.Parse(request.Payload, "objectId", "instanceId", out List<(long, long)>? raw, out bool each, out List<string>? outputs, out string? error) is false)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", error);
            return true;
        }

        DocumentState state = authority.Session.Current;
        var targets = new List<(int, int)>(raw!.Count);
        foreach ((long objectId, long instanceId) in raw)
        {
            int o = objectId <= 0 ? -1 : FindObject(state, (ulong)objectId);
            int i = o < 0 || instanceId < 0 ? -2 : instanceId == 0 ? -1 : FindInstance(state.Objects[o], (ulong)instanceId);
            if (o < 0 || i < -1)
            {
                ProjectCommandSupport.Reply(request, context, "InvalidArgument", ExportStlSupport.OutsideMessage);
                return true;
            }

            targets.Add((o, i));
        }

        ExportStlSupport.Start(request, context, state, targets, each, outputs!);
        return true;
    }

    private static int FindObject(DocumentState state, ulong id)
    {
        for (int k = 0; k < state.Objects.Length; k++)
        {
            if (state.Objects[k].Id == id)
            {
                return k;
            }
        }

        return -1;
    }

    private static int FindInstance(DocumentObject obj, ulong id)
    {
        for (int k = 0; k < obj.Instances.Length; k++)
        {
            if (obj.Instances[k].Id == id)
            {
                return k;
            }
        }

        return -2;
    }
}

/// <summary>两个导出命令共用的载荷检查与后台执行。</summary>
internal static class ExportStlSupport
{
    internal const string OutsideMessage = "STL export target outside model";

    internal const string CancelledMessage = "STL export cancelled";

    private const string ShapeMessage = "STL export takes targets (1..4096), each (boolean) and outputs (one new absolute .stl path, or one per target when each).";

    private const string OutputMessage = "STL export outputs must be new absolute .stl paths in existing folders, distinct, and not owned or protected inputs.";

    /// <summary>（测试用）导出之前调它（测试在这里注入取消）。</summary>
    internal static Action? BeforeExportHook { get; set; }

    /// <summary>
    /// 载荷：<c>targets</c> 为 1～4096 个对象，各带 <paramref name="objectKey"/>、<paramref name="instanceKey"/> 两个整数；<c>each</c> 为布尔；<c>outputs</c> 为字符串数组，
    /// <c>each</c> 为假时 1 个、为真时与目标同数。输出须为绝对路径、扩展名 <c>.stl</c>、文件不存在、父目录存在、互不相同、不是会话自有文件或工程受保护输入。
    /// 模型模式的其余键（工程模式另有绑定三项）不收。
    /// </summary>
    public static bool Parse(JsonElement payload, string objectKey, string instanceKey, out List<(long, long)>? targets, out bool each, out List<string>? outputs, out string? error)
    {
        targets = null;
        outputs = null;
        each = false;
        error = ShapeMessage;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool project = objectKey == "objectId";
        JsonElement t = default, e = default, op = default;
        foreach (JsonProperty p in payload.EnumerateObject())
        {
            switch (p.Name)
            {
                case "targets" when t.ValueKind == JsonValueKind.Undefined:
                    t = p.Value;
                    break;
                case "each" when e.ValueKind == JsonValueKind.Undefined:
                    e = p.Value;
                    break;
                case "outputs" when op.ValueKind == JsonValueKind.Undefined:
                    op = p.Value;
                    break;
                case "sessionId" or "authorityId" or "expectedNativeRevision" when project:
                    break;
                default:
                    return false;
            }
        }

        if (t.ValueKind != JsonValueKind.Array || e.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || op.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        each = e.ValueKind == JsonValueKind.True;
        int n = t.GetArrayLength();
        if (n is 0 or > StlExport.MaxTargets || op.GetArrayLength() != (each ? n : 1))
        {
            return false;
        }

        targets = new List<(long, long)>(n);
        foreach (JsonElement item in t.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(objectKey, out JsonElement a) || !item.TryGetProperty(instanceKey, out JsonElement b)
                || CountProperties(item) != 2 || !a.TryGetInt64(out long x) || !b.TryGetInt64(out long y))
            {
                targets = null;
                return false;
            }

            targets.Add((x, y));
        }

        outputs = new List<string>(op.GetArrayLength());
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (JsonElement item in op.EnumerateArray())
        {
            if (Output(item) is not { } full || !seen.Add(full))
            {
                targets = null;
                outputs = null;
                error = OutputMessage;
                return false;
            }

            outputs.Add(full);
        }

        error = null;
        return true;
    }

    private static int CountProperties(JsonElement o)
    {
        int n = 0;
        foreach (JsonProperty _ in o.EnumerateObject())
        {
            n++;
        }

        return n;
    }

    private static string? Output(JsonElement item)
    {
        string? text = WorkerFrames.TryString(item);
        if (!ProjectCommandSupport.ValidPath(text) || !Path.IsPathFullyQualified(text!)
            || !string.Equals(Path.GetExtension(text), ".stl", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(text!);
        }
        catch (Exception x) when (x is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return File.Exists(full) || Directory.Exists(full) || !Directory.Exists(Path.GetDirectoryName(full))
            || ProjectAuthorities.IsProtectedInput(full) || DocumentSessionHost.IsOwnedPath(full) ? null : full;
    }

    /// <summary>占用长操作、回 accepted、后台导出；结果 <c>{notices}</c>。占用中回 Busy。受理后可用 <c>cancel</c> 取消，已写的文件删掉。</summary>
    public static void Start(WorkerRequest request, WorkerCommandContext context, DocumentState state, List<(int, int)> targets, bool each, List<string> outputs)
    {
        DocumentSession session = DocumentSessionHost.Session;
        if (!session.TryBeginOperation())
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        CancellationToken cancel = cts.Token;
        DocumentSessionHost.Track(Task.Run(() =>
        {
            string frame;
            bool keep = false;
            try
            {
                BeforeExportHook?.Invoke();
                SessionOutcome? failed = StlExport.Export(state, targets, each, outputs, cancel, out List<string> notices);
                cancel.ThrowIfCancellationRequested();
                if (failed is not null)
                {
                    frame = DocumentSessionHost.TryPublish(request.Key, () => true) is null
                        ? throw new OperationCanceledException(cancel)
                        : DocumentSessionHost.Result(request, failed.ErrorCode, failed.Message);
                }
                else
                {
                    // 与取消同锁确认：已确认的取消回 Cancelled 并删掉已写的文件。
                    if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
                    {
                        throw new OperationCanceledException(cancel);
                    }

                    keep = true;
                    frame = DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
                    {
                        w.WriteStartObject();
                        w.WriteStartArray("notices");
                        foreach (string n in notices)
                        {
                            w.WriteStringValue(n);
                        }

                        w.WriteEndArray();
                        w.WriteEndObject();
                    });
                }
            }
            catch (OperationCanceledException)
            {
                frame = DocumentSessionHost.Result(request, "Cancelled", CancelledMessage);
            }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
            catch (Exception e)
#pragma warning restore CA1031
            {
                frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "STL export failed unexpectedly."));
            }
            finally
            {
                if (!keep)
                {
                    foreach (string path in outputs)
                    {
                        DocumentSessionHost.TryDeleteFile(path);
                    }
                }

                DocumentSessionHost.EndOperation(request.Key);
                session.EndOperation();
            }

            context.Reply(frame);
        }));
    }
}
