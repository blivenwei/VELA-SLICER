using System;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>volume-edit</c>（本库新增命令）：模型模式新增体（基本体或 Load... 的文件）或改体类型，写 owned 3MF 后换入；应答 <c>{sceneValidation, volumes, changed}</c>。
/// 次序照 <c>decal-edit</c>：忙 → 载荷形状与 owned 路径 → 占用长操作 → 回 accepted → 后台：释放上游作业 → 目标、盘锁与编辑
/// （<see cref="VolumeEdit.Apply"/>，读文件中途可取消）→ 写 owned → 与取消同锁换入（一次提交）。
/// 改类型而类型相同时不写文件、不提交，回成功（<c>changed: false</c>）。工程模式由 <c>project-volume-edit</c> 承载。
/// </summary>
internal sealed class VolumeEditCommand : IWorkerCommand
{
    /// <summary>取消在发布前到达时的应答文字。</summary>
    internal const string CancelledMessage = "Volume edit cancelled before publish";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(VolumeEdit.Command, CommandHandling.Self, "document session: adds parts, modifiers, negative volumes or support volumes, or changes a volume's type");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new VolumeEditCommand());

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

        if (VolumeEdit.Parse(request.Payload, out string? shape) is not { } req)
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

    private static void Run(WorkerRequest request, WorkerCommandContext context, VolumeEditRequest req, CancellationToken cancel)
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
                SessionOutcome r = VolumeEdit.Apply(cur, req, cancel, out ImmutableArray<ulong> volumes, out bool changed);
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
                    // 类型相同：原版什么也不做。
                    frame = Unpublished(request, SessionOutcome.Success, null, cur, volumes, changed: false);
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
                    frame = keep ? Succeeded(request, committed, volumes, changed: true, written) : DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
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
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Volume edit failed unexpectedly."));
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
    private static string Unpublished(WorkerRequest request, string code, string? message, DocumentState? state = null, ImmutableArray<ulong> volumes = default,
        bool changed = false)
    {
        if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
        {
            throw new OperationCanceledException();
        }

        return state is null ? DocumentSessionHost.Result(request, code, message) : Succeeded(request, state, volumes, changed);
    }

    private static string Succeeded(WorkerRequest request, DocumentState state, ImmutableArray<ulong> volumes, bool changed,
        DocumentSessionHost.OwnedRegistration? written = null) =>
        DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written?.WriteSha(w);
            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, state);
            w.WriteStartArray("volumes");
            foreach (ulong id in volumes.IsDefault ? [] : volumes)
            {
                w.WriteNumberValue(id);
            }

            w.WriteEndArray();
            w.WriteBoolean("changed", changed);
            w.WriteEndObject();
        });
}
