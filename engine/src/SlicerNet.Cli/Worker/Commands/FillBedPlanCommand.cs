using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>fill-bed-plan</c>（本库新增命令）：铺满打印板的计划——以选中对象的一个实例为模板，算出一块盘剩余空间里新副本的位置（<see cref="FillBedPlan"/>，照 Bambu Studio FillBedJob）。
/// 只读：不改会话、不碰工程权威；副本由应用复制、粘贴后移到这些位置。模型模式读文档会话；带工程绑定三项时读该工程权威（只在独立运行时）。先回 accepted，后台计算（可取消）。
/// </summary>
internal sealed class FillBedPlanCommand : IWorkerCommand
{
    internal const string Command = "fill-bed-plan";

    internal const string ShapeMessage = "fill-bed-plan takes object, instance, plate, spacing, rotation, alignToYAxis and an optional project binding (sessionId, authorityId, expectedNativeRevision).";

    internal const string CancelledMessage = "Fill bed cancelled";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(Command, CommandHandling.Self, "document session: positions of copies that fill a plate (read-only, model and project mode)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new FillBedPlanCommand());

    private sealed record Request(int Object, int Instance, int Plate, FillBedOptions Options, Guid? Session, Guid? Authority, ulong Revision);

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

        if (!TryParse(request.Payload, out Request? r))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", ShapeMessage);
            return true;
        }

        if (r!.Authority is not null && !context.Standalone)
        {
            DocumentSessionHost.Reply(request, context, "Unsupported", "Project fill bed is served by the standalone engine only.");
            return true;
        }

        FillBedTarget? prepared;
        string code;
        string? message;
        try
        {
            prepared = Prepare(r, out code, out message);
        }
#pragma warning disable CA1031 // 任何意外都以错误应答结束（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            prepared = null;
            code = SlicerNet.Core.MemoryCheck.Code(e, "InternalError");
            message = SlicerNet.Core.MemoryCheck.Text(e, "Fill bed failed unexpectedly.");
        }

        if (prepared is null)
        {
            DocumentSessionHost.Reply(request, context, code, message);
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
        DocumentSessionHost.Track(Task.Run(() =>
        {
            string frame;
            try
            {
                int last = -1;
                void Progress(int percent)
                {
                    percent = Math.Clamp(percent, 0, 99);
                    if (percent > last)
                    {
                        last = percent;
                        context.Reply(WorkerFrames.Response(request.RequestId, "progress", "Success", "fill-bed", w =>
                        {
                            w.WriteStartObject();
                            w.WriteNumber("percent", percent);
                            w.WriteEndObject();
                        }));
                    }
                }

                FillBedResult result = FillBedPlan.Plan(prepared, r.Options, Progress, cancel);
                cancel.ThrowIfCancellationRequested();
                if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
                {
                    throw new OperationCanceledException(cancel);
                }

                frame = DocumentSessionHost.Result(request, SessionOutcome.Success, null, w => Write(w, result));
            }
            catch (OperationCanceledException)
            {
                frame = DocumentSessionHost.Result(request, "Cancelled", CancelledMessage);
            }
            catch (Exception e) when (e is ArgumentException or DivideByZeroException or ArithmeticException)
            {
                frame = DocumentSessionHost.Result(request, "ImportFailed", "Fill bed failed. Found some exceptions when processing object geometries.");
            }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
            catch (Exception e)
#pragma warning restore CA1031
            {
                frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Fill bed failed unexpectedly."));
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

    /// <summary>模板与目标盘（<see cref="FillBedPlan.Target"/>）；工程模式先绑定工程权威。不合时返回 null 与码、文字。</summary>
    private static FillBedTarget? Prepare(Request r, out string code, out string? message)
    {
        if (r.Authority is { } authorityId)
        {
            if (ProjectAuthorities.Bind(r.Session!.Value, authorityId, r.Revision) is not { } authority)
            {
                code = "InvalidArgument";
                message = "Unknown workflow authority or stale revision.";
                return null;
            }

            return FillBedPlan.Target(authority.Session.Current, authority.Facts, r.Object, r.Instance, r.Plate, out code, out message);
        }

        return FillBedPlan.Target(DocumentSessionHost.Session.Current, null, r.Object, r.Instance, r.Plate, out code, out message);
    }

    private static void Write(Utf8JsonWriter w, FillBedResult result)
    {
        w.WriteStartObject();
        w.WriteStartObject("fillBed");
        w.WriteStartArray("copies");
        foreach (FillBedCopy c in result.Copies)
        {
            w.WriteStartObject();
            WriteTransform(w, c.Transform);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("moved");
        foreach (FillBedMove m in result.Moved)
        {
            w.WriteStartObject();
            w.WriteNumber("instance", m.InstanceIndex);
            w.WriteNumber("object", m.ObjectIndex);
            WriteTransform(w, m.Transform);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteString("path", result.Path);
        w.WriteNumber("requested", result.Requested);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>行主序 4×4（同场景摘要的 <c>transform</c>）。</summary>
    private static void WriteTransform(Utf8JsonWriter w, SlicerNet.Core.Mesh.Affine34 m)
    {
        w.WriteStartArray("transform");
        foreach (double v in (ReadOnlySpan<double>)[m.A00, m.A01, m.A02, m.A03, m.A10, m.A11, m.A12, m.A13, m.A20, m.A21, m.A22, m.A23, 0.0, 0.0, 0.0, 1.0])
        {
            w.WriteNumberValue(v);
        }

        w.WriteEndArray();
    }

    /// <summary>
    /// 载荷：<c>object</c>、<c>instance</c>、<c>plate</c>（非负 int32，<c>plate</c> ≤ 35）、<c>spacing</c>（0..1000 的有限数）、<c>rotation</c>（布尔）必填；
    /// <c>alignToYAxis</c> 缺省、布尔或 null；工程绑定 <c>sessionId</c>、<c>authorityId</c>（GUID 串）、<c>expectedNativeRevision</c>（uint64）三项同有或同无。其他键或类型不对为假。
    /// </summary>
    private static bool TryParse(JsonElement payload, out Request? request)
    {
        request = null;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        int obj = -1, inst = -1, plate = -1;
        double spacing = double.NaN;
        bool? rotation = null, align = null;
        Guid? session = null, authority = null;
        ulong? revision = null;
        foreach (JsonProperty p in payload.EnumerateObject())
        {
            JsonElement v = p.Value;
            switch (p.Name)
            {
                case "object":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out obj) || obj < 0)
                    {
                        return false;
                    }

                    break;
                case "instance":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out inst) || inst < 0)
                    {
                        return false;
                    }

                    break;
                case "plate":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out plate) || plate < 0 || plate >= ModelPlates.MaxPlates)
                    {
                        return false;
                    }

                    break;
                case "spacing":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out spacing) || !double.IsFinite(spacing) || spacing < 0 || spacing > ModelArrangeEdit.MaximumSpacing)
                    {
                        return false;
                    }

                    break;
                case "rotation":
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return false;
                    }

                    rotation = v.GetBoolean();
                    break;
                case "alignToYAxis":
                    if (v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        align = v.GetBoolean();
                    }
                    else if (v.ValueKind != JsonValueKind.Null)
                    {
                        return false;
                    }

                    break;
                case "sessionId":
                case "authorityId":
                    if (v.ValueKind != JsonValueKind.String || !Guid.TryParse(v.GetString(), out Guid g))
                    {
                        return false;
                    }

                    if (p.Name == "sessionId")
                    {
                        session = g;
                    }
                    else
                    {
                        authority = g;
                    }

                    break;
                case "expectedNativeRevision":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetUInt64(out ulong rev))
                    {
                        return false;
                    }

                    revision = rev;
                    break;
                default:
                    return false;
            }
        }

        bool project = session is not null || authority is not null || revision is not null;
        if (obj < 0 || inst < 0 || plate < 0 || double.IsNaN(spacing) || rotation is null
            || (project && (session is null || authority is null || revision is null)))
        {
            return false;
        }

        request = new Request(obj, inst, plate, new FillBedOptions(spacing, rotation.Value, align), session, authority, revision ?? 0);
        return true;
    }
}
