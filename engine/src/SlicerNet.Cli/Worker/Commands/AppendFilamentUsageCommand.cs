using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>append-filament-usage</c>（本库新增命令）：按追加同一读法（全部对象 / <c>members</c>、读入规整、贴花）读模型文件，
/// 回报源文件的物理耗材表与追加对象用到的耗材号，供应用决定追加前是否弹颜色映射框。模型模式与完整工程共用，只读，不碰会话与工程权威。
/// 次序：忙 → 载荷 → 占用长操作 → accepted → 后台读文件（可取消）→ result <c>{physical, sources: [{colour, type, preset}], filaments: [{id, parts, faces}]}</c>。
/// 引擎声明此命令即表示 <c>append-model</c> / <c>project-append</c> 收 <c>filamentMap</c>。
/// </summary>
internal sealed class AppendFilamentUsageCommand : IWorkerCommand
{
    internal const string Command = "append-filament-usage";

    internal const string ShapeMessage = "append-filament-usage takes path and members.";

    internal const string CancelledMessage = "Filament usage check cancelled";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(Command, CommandHandling.Self, "document session: filament numbers the objects of a model file would bring when appended (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new AppendFilamentUsageCommand());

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

        if (!TryParse(request.Payload, out string? path, out List<(int, int)>? members))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", ShapeMessage);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        if (!session.TryBeginOperation())
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        CancellationToken cancel = cts.Token;
        var appendRequest = new AppendRequest(path!, 0, members);
        DocumentSessionHost.Track(Task.Run(() =>
        {
            string frame;
            try
            {
                SessionOutcome outcome = DocumentAppend.Usage(appendRequest, cancel, out AppendFilamentUsage? usage);
                cancel.ThrowIfCancellationRequested();
                // 与取消同锁确认：已确认的取消回 Cancelled。
                if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
                {
                    throw new OperationCanceledException(cancel);
                }

                frame = !outcome.Succeeded ? DocumentSessionHost.Result(request, outcome.ErrorCode, outcome.Message)
                    : DocumentSessionHost.Result(request, SessionOutcome.Success, null, w => Write(w, usage!));
            }
            catch (OperationCanceledException)
            {
                frame = DocumentSessionHost.Result(request, "Cancelled", CancelledMessage);
            }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
            catch (Exception e)
#pragma warning restore CA1031
            {
                frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Filament usage check failed unexpectedly."));
            }
            finally
            {
                DocumentSessionHost.EndOperation(request.Key);
                session.EndOperation();
            }

            context.Reply(frame);
        }));
        return true;
    }

    private static void Write(Utf8JsonWriter w, AppendFilamentUsage usage)
    {
        w.WriteStartObject();
        w.WriteNumber("physical", usage.Physical);
        w.WriteStartArray("sources");
        foreach (AppendSourceFilament s in usage.Sources)
        {
            w.WriteStartObject();
            w.WriteString("colour", s.Colour);
            w.WriteString("type", s.Type);
            w.WriteString("preset", s.Preset);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("filaments");
        foreach (AppendFilamentUse f in usage.Filaments)
        {
            w.WriteStartObject();
            w.WriteNumber("id", f.Id);
            w.WriteNumber("parts", f.Parts);
            w.WriteNumber("faces", f.Faces);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>载荷：<c>path</c>（必填，合法路径）、<c>members</c>（null 或 <c>[{objectIndex, instanceIndex}]</c>，同 <c>append-model</c>）；其他键或类型不对为假。</summary>
    private static bool TryParse(JsonElement payload, out string? path, out List<(int, int)>? members)
    {
        path = null;
        members = null;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty p in payload.EnumerateObject())
        {
            JsonElement v = p.Value;
            switch (p.Name)
            {
                case "path":
                    path = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    break;
                case "members":
                    if (v.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    if (v.ValueKind != JsonValueKind.Array)
                    {
                        return false;
                    }

                    members = [];
                    foreach (JsonElement m in v.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object
                            || !m.TryGetProperty("objectIndex", out JsonElement oi) || oi.ValueKind != JsonValueKind.Number || !oi.TryGetInt32(out int o)
                            || !m.TryGetProperty("instanceIndex", out JsonElement ii) || ii.ValueKind != JsonValueKind.Number || !ii.TryGetInt32(out int i))
                        {
                            return false;
                        }

                        members.Add((o, i));
                    }

                    break;
                default:
                    return false;
            }
        }

        return DocumentSessionHost.IsValidPath(path);
    }
}
