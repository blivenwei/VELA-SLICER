using System;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>text-edit</c>（本库新增命令，D-TXT-002）：模型模式新建、改文字零件或给独立文字对象挂上文字（Bambu 文字工具），写 owned 3MF 后换入；应答
/// <c>{sceneValidation, volumes, changed, object, volume}</c>。次序同 <c>volume-edit</c>：忙 → 载荷形状与 owned 路径 → 占用长操作 → 回 accepted → 后台：释放上游作业 →
/// 目标、盘锁与生成（<see cref="BambuTextEdit.Apply"/>）→ 写 owned → 与取消同锁换入（一次提交）。工程模式由 <c>project-text-edit</c> 承载。
/// </summary>
internal sealed class TextEditCommand : IWorkerCommand
{
    /// <summary>取消在发布前到达时的应答文字。</summary>
    internal const string CancelledMessage = "Text edit cancelled before publish";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(BambuTextEdit.Command, CommandHandling.Self, "document session: creates or regenerates a text part (Bambu text tool)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new TextEditCommand());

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

        if (BambuTextEdit.Parse(request.Payload, out string? shape) is not { } req)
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

    private static void Run(WorkerRequest request, WorkerCommandContext context, BambuTextEditRequest req, CancellationToken cancel)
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
                SessionOutcome r = BambuTextEdit.Apply(cur, req, cancel, out ulong volumeId, out int volumeIndex);
                ImmutableArray<ulong> volumes = r.Succeeded ? [volumeId] : [];
                cancel.ThrowIfCancellationRequested();
                if (r.Succeeded)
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
                else
                {
                    DocumentState committed = cur;
                    bool? published = DocumentSessionHost.TryPublish(request.Key, () => session.TryCommit(cur.Revision, r.State!, out committed));
                    if (published is null)
                    {
                        throw new OperationCanceledException(cancel);
                    }

                    keep = published == true;
                    frame = keep ? Succeeded(request, committed, volumes, req.ObjectIndex, volumeIndex, written) : DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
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
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Text edit failed unexpectedly."));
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
    private static string Unpublished(WorkerRequest request, string code, string? message)
    {
        if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
        {
            throw new OperationCanceledException();
        }

        return DocumentSessionHost.Result(request, code, message);
    }

    private static string Succeeded(WorkerRequest request, DocumentState state, ImmutableArray<ulong> volumes, int objectIndex, int volumeIndex,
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
            w.WriteBoolean("changed", true);
            w.WriteNumber("object", objectIndex);
            w.WriteNumber("volume", volumeIndex);
            w.WriteEndObject();
        });
}
