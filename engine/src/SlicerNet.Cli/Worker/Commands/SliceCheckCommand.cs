using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>slice-check</c>：模型模式的切片前检查（<see cref="SessionSliceCheck"/>，D-VAL-003）。载荷 <c>plate</c> 为当前盘的 0 起序号（缺省 0）；
/// 应答 <c>{checked, errors, warnings, bedType}</c>。只读，不改会话、不切片。</summary>
internal sealed class SliceCheckCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("slice-check", CommandHandling.Self, "document session: pre-slice check (the slice validation up to its pre-slice stage) without slicing");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new SliceCheckCommand());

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

        int plate = 0;
        if (request.Payload.ValueKind == JsonValueKind.Object && request.Payload.TryGetProperty("plate", out JsonElement p) && p.ValueKind != JsonValueKind.Null)
        {
            if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out plate) || plate < 0)
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "plate must be a non-negative integer");
                return true;
            }
        }

        // 读循环上取会话的当前状态（不可变），检查在后台做：大模型一次要几秒，读循环与其他命令不被占住（同 decal-outline）。
        // 先登记取消源再读状态（DocumentSessionHost.BeginPreSliceCheck）：编辑一开始就取消这次检查（D-PERF-010 第 5 期）。
        DocumentSessionHost.PreSliceCheck running = DocumentSessionHost.BeginPreSliceCheck();
        DocumentState state = DocumentSessionHost.Session.Current;
        bool standalone = context.Standalone;
        CancellationToken token = running.Token;
        DocumentSessionHost.Track(Task.Run(() => Answer(request, context, running, () => SessionSliceCheck.Model(state, plate, standalone, token), project: false)));
        return true;
    }

    /// <summary>
    /// 后台求出并回帧；意外异常回 InternalError（应用按"检查不可用"处理，不出卡），不让请求没有结局。<paramref name="running"/> 为 <see cref="DocumentSessionHost.BeginPreSliceCheck"/>
    /// 登记的检查，本处结束时注销；检查期间编辑开始而被取消时，不论检查怎样收场都回 Busy：应用对 Busy 不记"已检查"，隔一个静止期对当时的修订重新检查（不漏检）。
    /// </summary>
    internal static void Answer(WorkerRequest request, WorkerCommandContext context, DocumentSessionHost.PreSliceCheck running, Func<SessionSliceCheck.Outcome> check, bool project)
    {
        SessionSliceCheck.Outcome? outcome = null;
        Exception? failure = null;
        bool preempted;
        try
        {
            outcome = check();
        }
        catch (Exception e)
        {
            // 内存不够也照"检查不可用"回 InternalError（负责人 2026-12-18：不得卡死）；原先放过 OutOfMemoryException，后台任务出错后这条请求没有应答。
            failure = e;
        }
        finally
        {
            // 是否被取消在注销时与取消同锁判定：注销之后的编辑不再取消本次检查，注销之前的一定算数。
            preempted = DocumentSessionHost.EndPreSliceCheck(running);
        }

        if (preempted)
        {
            ReplyPreempted(request, context, project);
            return;
        }

        if (failure is not null)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InternalError", "pre-slice check failed: " + failure.Message));
            return;
        }

        try
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, w => SessionSliceCheck.Write(w, outcome!, project)));
        }
        catch (OutOfMemoryException e)
        {
            // 写结果时内存不够：同样要有应答（负责人 2026-12-18：不得卡死）。
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InternalError", "pre-slice check failed: " + e.Message));
        }
    }

    /// <summary>被编辑取消的检查回 Busy，帧形照各自命令槽忙时的应答：<c>slice-check</c> 带 <see cref="DocumentSessionHost.BusyMessage"/>，<c>project-slice-check</c> 不带消息（<see cref="ProjectCommandSupport.ReplyIfBusy"/>）。</summary>
    private static void ReplyPreempted(WorkerRequest request, WorkerCommandContext context, bool project) =>
        context.Reply(project ? WorkerFrames.Response(request.RequestId, "result", "Busy") : WorkerFrames.Response(request.RequestId, "result", "Busy", DocumentSessionHost.BusyMessage));
}
