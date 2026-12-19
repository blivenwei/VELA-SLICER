using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-repair-volumes</c>（本库新增命令）：模型模式"修复模型"，调 Windows 的 3D 修复服务换网格，写 owned 3MF 后换入；应答 <c>{sceneValidation, changed, repaired,
/// failed, notices}</c>。原版没有对应的 Worker 命令。
/// 次序照 <c>model-reload-volumes</c>；修复见 <see cref="MeshRepairEdit.Apply"/>：修复服务在它自己的多线程套间线程上跑，每 100 ms 查取消。一件也没修好时不写文件、不提交（<c>changed: false</c>）。受理后发进度帧 <c>{kind: "progress", message: "model-repair-volumes", data: {percent}}</c>（0～99 只增不减）。
/// </summary>
internal sealed class ModelRepairVolumesCommand : IWorkerCommand
{
    /// <summary>取消在发布前到达时的应答文字。</summary>
    internal const string CancelledMessage = "Repair cancelled before publish";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(MeshRepairEdit.Command, CommandHandling.Self, "document session: repairs part meshes through the Windows 3D printing repair service");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelRepairVolumesCommand());

    /// <summary>（测试用）编辑之前调它（测试在这里注入取消）。</summary>
    internal static Action? BeforeEditHook { get; set; }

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

        if (MeshRepairEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        if (!session.TryBeginEdit())
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        DocumentSessionHost.Track(Task.Run(() => Run(request, context, req, cts.Token)));
        return true;
    }

    private static void Run(WorkerRequest request, WorkerCommandContext context, MeshRepairRequest req, CancellationToken cancel)
    {
        DocumentSession session = DocumentSessionHost.Session;
        string frame;
        DocumentSessionHost.OwnedRegistration? written = null;
        bool keep = false;
        try
        {
            if (DocumentSessionHost.ReleaseUpstreamJobs() is { } releaseFailed)
            {
                frame = Unpublished(request, "Busy", releaseFailed);
            }
            else
            {
                DocumentState cur = session.Current;
                BeforeEditHook?.Invoke();
                SessionOutcome r = MeshRepairEdit.Apply(cur, req, cancel, out MeshRepairReport report, p => context.Reply(ModelPlateOpCommand.ProgressFrame(request, MeshRepairEdit.Command, p)));
                bool changed = report.Changed;
                cancel.ThrowIfCancellationRequested();
                if (r.Succeeded && changed)
                {
                    // 换入之前写 owned 3MF（G4）：写失败回 IoError，状态不变。
                    if (DocumentSessionHost.WriteOwned(r.State!, req.OwnedPath, cancel, out _, out DocumentSessionHost.OwnedRegistration? registration) is { } writeFailed)
                    {
                        r = SessionOutcome.Fail("IoError", writeFailed);
                    }
                    else
                    {
                        written = registration;
                        cancel.ThrowIfCancellationRequested();
                    }
                }

                if (!r.Succeeded)
                {
                    frame = Unpublished(request, r.ErrorCode, r.Message);
                }
                else if (!changed)
                {
                    // 一件也没修好：不写、不提交，结果照回。
                    frame = Unpublished(request, SessionOutcome.Success, null, cur, report);
                }
                else
                {
                    DocumentState committed = cur;
                    bool? published = DocumentSessionHost.TryPublish(request.Key, () => session.TryCommit(cur.Revision, r.State!, out committed));
                    if (published is null)
                    {
                        throw new OperationCanceledException(cancel);
                    }

                    keep = published == true;
                    frame = keep ? Succeeded(request, committed, report, written) : DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
                }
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
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Repair failed unexpectedly."));
        }
        finally
        {
            if (written is not null && !keep)
            {
                // 未发布（失败、取消、忙碌）时撤销本次 owned 登记并删掉已写的文件（G4），先于释放操作槽。
                DocumentSessionHost.DiscardOwned(written);
            }

            DocumentSessionHost.EndOperation(request.Key);
            session.EndOperation();
        }

        // 先释放忙碌槽、再发结果帧（同 import）。
        context.Reply(frame);
    }

    /// <summary>未发布的结局：与取消同锁判断，已确认的取消回 Cancelled（同 decal-edit）。</summary>
    private static string Unpublished(WorkerRequest request, string code, string? message, DocumentState? state = null, MeshRepairReport? report = null)
    {
        if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
        {
            throw new OperationCanceledException();
        }

        return state is null ? DocumentSessionHost.Result(request, code, message) : Succeeded(request, state, report ?? MeshRepairReport.None);
    }

    /// <summary>成功应答：<c>{sceneValidation, changed, repaired, failed, notices}</c>。</summary>
    private static string Succeeded(WorkerRequest request, DocumentState state, MeshRepairReport report,
        DocumentSessionHost.OwnedRegistration? written = null) =>
        DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written?.WriteSha(w);
            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, state);
            MeshRepairEdit.WriteReportFields(w, report);
            w.WriteEndObject();
        });
}
