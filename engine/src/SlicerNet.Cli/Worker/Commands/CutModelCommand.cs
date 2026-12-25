using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>cut-model</c>：切割一个对象（平面，或带 <c>groove</c> 的燕尾榫；保留上半 / 下半、切面落床），写 owned 3MF 后换入；应答
/// <c>{ownedSha256, sceneValidation, results}</c>，<c>results</c> 为切出的各对象 <c>[{object, openEdges}]</c>（下标与开边数，次序上半、下半）。
/// 检查次序照原版 Worker〔RC2 WorkerHost.ModelCut.cs〕，切割见 <see cref="CutModelEdit"/>。
/// 先回 accepted，后台切割并写 owned，与取消同锁换入；受理后可用 <c>cancel {jobId}</c> 取消，执行中发进度帧（D-CUT-002 第 7 节；写法同 <c>decal-edit</c>）。
/// 工程模式由 <c>project-cut</c> 承载。
/// </summary>
internal sealed class CutModelCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("cut-model", CommandHandling.Self, "document session: planar and groove (dovetail) cut with caps in SliceCore's session; accepted, cancellable");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new CutModelCommand());

    internal const string CancelledMessage = "Cut cancelled before publish";

    /// <summary>（测试用）后台任务开始切割之前调它（测试在这里拦住任务、送取消）。</summary>
    internal static Action? BeforeCutHook { get; set; }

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

        if (CutModelEdit.Parse(request.Payload, out string? shape) is not { } req)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        // 占用长操作槽 → 登记可取消操作 → 回 accepted → 后台执行（照 decal-edit）。读循环不被切割占住，cancel 帧随到随处理。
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

    /// <summary>
    /// 受理后的切割，次序同以前：切（<see cref="CutModelEdit.Apply(DocumentState, CutModelRequest, Action{int}, CancellationToken)"/>）→ 释放留存作业 →
    /// 写 owned → 换入。发布前取消回 Cancelled，会话不变，已写的 owned 文件删掉；其余失败码与文字同以前，状态不变。
    /// </summary>
    private static void Run(WorkerRequest request, WorkerCommandContext context, CutModelRequest req, CancellationToken cancel)
    {
        DocumentSession session = DocumentSessionHost.Session;
        string frame;
        DocumentSessionHost.OwnedRegistration? written = null;
        bool keep = false;
        int reported = -1;
        void Progress(int percent)
        {
            // 进度帧：夹在 0..98、只增（写法同 decal-edit）。
            percent = Math.Clamp(percent, 0, 98);
            if (percent > reported)
            {
                reported = percent;
                context.Reply(ModelPlateOpCommand.ProgressFrame(request, "cut-model", percent));
            }
        }

        try
        {
            BeforeCutHook?.Invoke();
            DocumentState cur = session.Current;
            Progress(2);

            // 切割占 2～80。
            SessionOutcome r = CutModelEdit.Apply(cur, req, p => Progress(2 + (p * 78 / 100)), cancel, out IReadOnlyList<int> added);
            cancel.ThrowIfCancellationRequested();

            // 切出的各对象的开边数（封口没合上的结果照原版保留，数目报给调用方；D-CUT-002 7.6）。
            var openEdges = new int[added.Count];
            for (int k = 0; r.Succeeded && k < added.Count; k++)
            {
                openEdges[k] = CutModelEdit.OpenEdges(r.State!.Objects[added[k]]);
                cancel.ThrowIfCancellationRequested();
            }

            if (r.Succeeded && DocumentSessionHost.ReleaseUpstreamJobs() is { } releaseFailed)
            {
                r = SessionOutcome.Fail("Busy", releaseFailed);
            }

            if (r.Succeeded)
            {
                // 换入之前写 owned 3MF（G4）：写失败回 IoError，状态不变，写出器不留文件。写出与读回 SHA 中途可取消。
                Progress(85);
                if (DocumentSessionHost.WriteOwned(r.State!, req.OwnedPath, cancel, out _, out DocumentSessionHost.OwnedRegistration? registration) is { } writeFailed)
                {
                    r = SessionOutcome.Fail("IoError", writeFailed);
                }
                else
                {
                    written = registration;
                    Progress(95);
                    cancel.ThrowIfCancellationRequested();
                }
            }

            if (!r.Succeeded)
            {
                frame = Unpublished(request, r.ErrorCode, r.Message);
            }
            else
            {
                Progress(98);
                DocumentState committed = cur;
                bool? published = DocumentSessionHost.TryPublish(request.Key, () => session.TryCommit(cur.Revision, r.State!, out committed));
                if (published is null)
                {
                    throw new OperationCanceledException(cancel);
                }

                keep = published == true;
                DocumentSessionHost.OwnedRegistration owned = written!;
                frame = keep
                    ? DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
                    {
                        w.WriteStartObject();
                        owned.WriteSha(w);
                        w.WritePropertyName("sceneValidation");
                        SceneValidation.WriteValue(w, committed);
                        w.WriteStartArray("results");
                        for (int k = 0; k < added.Count; k++)
                        {
                            w.WriteStartObject();
                            w.WriteNumber("object", added[k]);
                            w.WriteNumber("openEdges", openEdges[k]);
                            w.WriteEndObject();
                        }

                        w.WriteEndArray();
                        w.WriteEndObject();
                    })
                    : DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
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
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Cut failed unexpectedly."));
        }
        finally
        {
            if (written is not null && !keep)
            {
                // 未发布（失败、取消、忙碌）时撤销本次 owned 登记并删掉已写的文件；先于释放操作槽，免得新请求在这之间复用同一路径。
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
}
