using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-plate-op</c>：模型模式的盘编辑（add / delete / move / lock / rename / settings / orient），规则在 <see cref="ModelPlateEdit"/>。照应用
/// Worker〔RC2 WorkerHost.PlateOp.cs、WorkerHost.OrientTools.cs〕：
/// orient 是长操作（忙时回 Busy，否则先回 accepted，后台运行，进度帧 <c>{kind: "progress", message: "orient", data: {percent}}</c>，可取消，载荷检查也在受理之后）；其余同步，先查忙再查载荷。
/// 编辑后的场景在 Success 之前写成 owned 3MF（含盘记录）；lock / rename 不改切片输入（不释放留存作业、输入代次不变），其余改。应答 <c>{report, sceneValidation}</c>。
/// </summary>
internal sealed class ModelPlateOpCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(ModelPlateEdit.Command, CommandHandling.Self, "document session: plate edits in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelPlateOpCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        DocumentSession session = DocumentSessionHost.Session;
        if (ModelPlateEdit.IsOrient(request.Payload))
        {
            if (!session.TryBeginEdit())
            {
                DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
                return true;
            }

            CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
            context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
            DocumentSessionHost.Track(Task.Run(() => RunAccepted(request, context, cts.Token)));
            return true;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        context.Reply(RunSync(request));
        return true;
    }

    /// <summary>同步的盘编辑；返回结果帧。</summary>
    private static string RunSync(WorkerRequest request)
    {
        SessionOutcome parsed = ModelPlateEdit.Parse(request.Payload, out PlateOpRequest? op);
        if (!parsed.Succeeded)
        {
            return DocumentSessionHost.Result(request, parsed.ErrorCode, parsed.Message);
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState current = session.Current;
        SessionOutcome outcome = ModelPlateEdit.Run(current, op!, null, CancellationToken.None);
        if (!outcome.Succeeded)
        {
            return DocumentSessionHost.Result(request, outcome.ErrorCode, outcome.Message);
        }

        if (outcome.ChangesSliceInput && DocumentSessionHost.ReleaseUpstreamJobs() is { } releaseFailed)
        {
            return DocumentSessionHost.Result(request, "Busy", releaseFailed);
        }

        // 换入之前写 owned 3MF（G4）：写失败回 IoError，状态不变。
        if (DocumentSessionHost.WriteOwned(outcome.State!, op!.OwnedPath, CancellationToken.None, out _, out DocumentSessionHost.OwnedRegistration? written) is { } writeFailed)
        {
            return DocumentSessionHost.Result(request, "IoError", writeFailed);
        }

        if (!session.TryCommit(current.Revision, outcome.State!, out DocumentState committed))
        {
            // 未发布：撤销登记并删文件（只撤本次登记）。
            DocumentSessionHost.DiscardOwned(written!);
            return DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
        }

        return ReportResult(request, "report", outcome.ReportJson, committed, written!);
    }

    /// <summary>受理后的 orient：取消在发布前到达时回 Cancelled，会话不变、已写的 owned 文件删掉。</summary>
    private static void RunAccepted(WorkerRequest request, WorkerCommandContext context, CancellationToken cancel)
    {
        DocumentSession session = DocumentSessionHost.Session;
        string frame;
        DocumentSessionHost.OwnedRegistration? written = null;
        bool keep = false;
        try
        {
            SessionOutcome parsed = ModelPlateEdit.Parse(request.Payload, out PlateOpRequest? op);
            if (!parsed.Succeeded)
            {
                frame = Unpublished(request, parsed);
            }
            else
            {
                DocumentState current = session.Current;
                void Progress(int percent) => context.Reply(ProgressFrame(request, "orient", percent));
                SessionOutcome outcome = ModelPlateEdit.Run(current, op!, Progress, cancel);
                if (outcome.Succeeded)
                {
                    // 写文件前后各报一次进度（90、98），其间可取消。
                    Progress(90);
                    cancel.ThrowIfCancellationRequested();
                    if (DocumentSessionHost.WriteOwned(outcome.State!, op!.OwnedPath, CancellationToken.None, out _, out written) is { } writeFailed)
                    {
                        outcome = SessionOutcome.Fail("IoError", writeFailed);
                    }
                    else
                    {
                        Progress(98);
                        cancel.ThrowIfCancellationRequested();
                    }
                }

                if (!outcome.Succeeded)
                {
                    frame = Unpublished(request, outcome);
                }
                else
                {
                    DocumentState committed = current;
                    string? releaseFailed = null;
                    bool? published = DocumentSessionHost.TryPublish(request.Key, () =>
                    {
                        releaseFailed = outcome.ChangesSliceInput ? DocumentSessionHost.ReleaseUpstreamJobs() : null;
                        return releaseFailed is null && session.TryCommit(current.Revision, outcome.State!, out committed);
                    });
                    if (published is null)
                    {
                        throw new OperationCanceledException(cancel);
                    }

                    keep = published == true;
                    frame = keep
                        ? ReportResult(request, "report", outcome.ReportJson, committed, written!)
                        : DocumentSessionHost.Result(request, "Busy", releaseFailed ?? DocumentSessionHost.BusyMessage);
                }
            }
        }
        catch (OperationCanceledException)
        {
            frame = DocumentSessionHost.Result(request, "Cancelled", "Orient cancelled");
        }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Plate operation failed unexpectedly."));
        }
        finally
        {
            DocumentSessionHost.EndOperation(request.Key);
            session.EndOperation();
            if (written is not null && !keep)
            {
                // 未发布（失败、取消、忙碌）时撤销登记并删掉已写的 owned 文件。
                DocumentSessionHost.DiscardOwned(written);
            }
        }

        // 先释放忙碌槽、再发结果帧（同 import）。
        context.Reply(frame);
    }

    /// <summary>未发布的结局：与取消同锁判断，已确认的取消回 Cancelled（同 append-model）。</summary>
    private static string Unpublished(WorkerRequest request, SessionOutcome outcome)
    {
        if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
        {
            throw new OperationCanceledException();
        }

        return DocumentSessionHost.Result(request, outcome.ErrorCode, outcome.Message);
    }

    /// <summary>盘编辑类命令的成功应答 <c>{&lt;reportKey&gt;: 报告, sceneValidation}</c>（model-plate-op 用 <c>report</c>，arrange-model 用
    /// <c>arrangeReport</c>），另带 owned 文件的 <c>ownedSha256</c>。</summary>
    internal static string ReportResult(WorkerRequest request, string reportKey, string? reportJson, DocumentState committed,
        DocumentSessionHost.OwnedRegistration written) =>
        DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written.WriteSha(w);
            w.WritePropertyName(reportKey);
            if (reportJson is null)
            {
                w.WriteNullValue();
            }
            else
            {
                w.WriteRawValue(reportJson);
            }

            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, committed);
            w.WriteEndObject();
        });

    /// <summary>进度帧（照 RC2 WorkerHost.PlateOp.cs）。</summary>
    internal static string ProgressFrame(WorkerRequest request, string message, int percent) =>
        WorkerFrames.Response(request.RequestId, "progress", "Success", message, w =>
        {
            w.WriteStartObject();
            w.WriteNumber("percent", percent);
            w.WriteEndObject();
        });
}
