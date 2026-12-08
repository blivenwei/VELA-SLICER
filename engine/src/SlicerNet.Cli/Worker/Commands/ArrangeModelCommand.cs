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
        catch (Exception)
#pragma warning restore CA1031
        {
            return DocumentSessionHost.Result(request, "InternalError", "Arrange failed unexpectedly.");
        }

        if (!outcome.Succeeded)
        {
            return DocumentSessionHost.Result(request, outcome.ErrorCode, outcome.Message);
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

        return ModelPlateOpCommand.ReportResult(request, "arrangeReport", outcome.ReportJson, committed);
    }
}
