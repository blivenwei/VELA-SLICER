using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-reload-volumes</c>（本库新增命令）：模型模式"替换为 STL""从磁盘重新加载""全部重新加载"，写 owned 3MF 后换入；应答 <c>{sceneValidation, changed, failed,
/// multiVolume, notices}</c>。
/// 原版没有对应的 Worker 命令。次序照 <c>volume-edit</c>：先回 accepted，后台编辑（<see
/// cref="VolumeReloadEdit.Apply"/>，读文件中途可取消），与取消同锁换入。没有零件变了时不写文件、不提交（<c>changed: false</c>）。
/// </summary>
internal sealed class ModelReloadVolumesCommand : IWorkerCommand
{
    /// <summary>取消在发布前到达时的应答文字。</summary>
    internal const string CancelledMessage = "Reload cancelled before publish";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(VolumeReloadEdit.Command, CommandHandling.Self, "document session: replaces parts with a model file or reloads them from their source files");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelReloadVolumesCommand());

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

        if (VolumeReloadEdit.Parse(request.Payload, out string? shape) is not { } req)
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

    private static void Run(WorkerRequest request, WorkerCommandContext context, VolumeReloadRequest req, CancellationToken cancel)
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
                SessionOutcome r = VolumeReloadEdit.Apply(cur, req, cancel, out VolumeReloadReport report);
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
                    // 一个零件都没变（全部没匹配到、或文件都不能替换）：不写、不提交，结果照回。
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
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Reload failed unexpectedly."));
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
    private static string Unpublished(WorkerRequest request, string code, string? message, DocumentState? state = null, VolumeReloadReport? report = null)
    {
        if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
        {
            throw new OperationCanceledException();
        }

        return state is null ? DocumentSessionHost.Result(request, code, message) : Succeeded(request, state, report ?? VolumeReloadReport.None);
    }

    /// <summary>成功应答：<c>{sceneValidation, changed, failed, multiVolume, notices}</c>。</summary>
    private static string Succeeded(WorkerRequest request, DocumentState state, VolumeReloadReport report,
        DocumentSessionHost.OwnedRegistration? written = null) =>
        DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written?.WriteSha(w);
            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, state);
            VolumeReloadEdit.WriteReportFields(w, report);
            w.WriteEndObject();
        });
}
