using System;
using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>arrange-model</c>：模型模式场景的"排布"，规则在 <see cref="ModelArrangeEdit"/>。照应用 Worker〔RC2 WorkerHost.Arrange.cs〕：在读循环里内联执行（不先回
/// accepted、不可取消，其间别的请求排队，独立运行时心跳照答）。
/// 进度帧 <c>{kind: "progress", message: "arrange", data: {percent, text}}</c>，0..99 只增不减；应答 <c>{arrangeReport, sceneValidation}</c>。
/// </summary>
internal sealed class ArrangeModelCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(ModelArrangeEdit.Command, CommandHandling.Self, "document session: arrange (Lix ArrangeJob) in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ArrangeModelCommand());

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

        context.Reply(Run(request, context));
        return true;
    }

    private static string Run(WorkerRequest request, WorkerCommandContext context)
    {
        SessionOutcome parsed = ModelArrangeEdit.Parse(request.Payload, out ArrangeModelRequest? arrange);
        if (!parsed.Succeeded)
        {
            return DocumentSessionHost.Result(request, parsed.ErrorCode, parsed.Message);
        }

        // 调内核之前释放留存作业。
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } releaseFailed)
        {
            return DocumentSessionHost.Result(request, "Busy", releaseFailed);
        }

        // 百分比夹到 0..99，只发比上次大的。
        int last = -1;
        void Progress(int percent, string text)
        {
            percent = Math.Clamp(percent, 0, 99);
            if (percent > last)
            {
                last = percent;
                context.Reply(WorkerFrames.Response(request.RequestId, "progress", "Success", "arrange", w =>
                {
                    w.WriteStartObject();
                    w.WriteNumber("percent", percent);
                    w.WriteString("text", text);
                    w.WriteEndObject();
                }));
            }
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState current = session.Current;
        SessionOutcome outcome;
        string? owned;
        try
        {
            outcome = ModelArrangeEdit.Run(current, arrange!, Progress, out owned);
        }
#pragma warning disable CA1031 // 任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            return DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Arrange failed unexpectedly."));
        }

        if (!outcome.Succeeded)
        {
            return DocumentSessionHost.Result(request, outcome.ErrorCode, outcome.Message);
        }

        // 什么都没动（目标盘是空盘、全部留在原处且不增盘）：不写 owned 3MF、不提交，应答带 unchanged（应用不换文档源）。原版对空盘直接返回、什么都没摆成时提前
        // 结束〔Snapmaker Orca 2.4.1 ArrangeJob.cpp:382-388；OrcaSlicer 2.5.2 ArrangeJob.cpp:834〕；整份重写大模型要十几秒（负责人 2026-12-17：空盘 2 摆盘等很久）。
        if (Unchanged(current, outcome.State!))
        {
            return UnchangedResult(request, outcome.ReportJson, current);
        }

        Progress(90, "Saving arranged model");
        if (DocumentSessionHost.WriteOwned(outcome.State!, owned!, System.Threading.CancellationToken.None, out _, out DocumentSessionHost.OwnedRegistration? written) is { } writeFailed)
        {
            return DocumentSessionHost.Result(request, "IoError", "Owned 3MF write failed: " + writeFailed);
        }

        Progress(95, "Publishing arrangement");
        if (!session.TryCommit(current.Revision, outcome.State!, out DocumentState committed))
        {
            DocumentSessionHost.DiscardOwned(written!); // 未发布：撤销登记并删文件
            return DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
        }

        return ModelPlateOpCommand.ReportResult(request, "arrangeReport", outcome.ReportJson, committed, written!);
    }

    /// <summary>候选与当前状态相同：对象逐个同一引用（排布不改的对象保持原引用）、盘记录与编号同一。</summary>
    internal static bool Unchanged(DocumentState current, DocumentState next)
    {
        if (next.Objects.Length != current.Objects.Length || next.Plates != current.Plates || next.NextId != current.NextId)
        {
            return false;
        }

        for (int i = 0; i < next.Objects.Length; i++)
        {
            if (!ReferenceEquals(next.Objects[i], current.Objects[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string UnchangedResult(WorkerRequest request, string? reportJson, DocumentState current) =>
        DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("arrangeReport");
            if (reportJson is null)
            {
                w.WriteNullValue();
            }
            else
            {
                w.WriteRawValue(reportJson);
            }

            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, current);
            w.WriteBoolean("unchanged", true);
            w.WriteEndObject();
        });
}
