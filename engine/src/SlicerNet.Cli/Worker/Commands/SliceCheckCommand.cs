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
        DocumentState state = DocumentSessionHost.Session.Current;
        bool standalone = context.Standalone;
        DocumentSessionHost.Track(Task.Run(() => Answer(request, context, () => SessionSliceCheck.Model(state, plate, standalone, CancellationToken.None), project: false)));
        return true;
    }

    /// <summary>后台求出并回帧；意外异常回 InternalError（应用按"检查不可用"处理，不出卡），不让请求没有结局。</summary>
    internal static void Answer(WorkerRequest request, WorkerCommandContext context, Func<SessionSliceCheck.Outcome> check, bool project)
    {
        SessionSliceCheck.Outcome outcome;
        DocumentSessionHost.BeginPreSliceCheck();
        try
        {
            outcome = check();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InternalError", "pre-slice check failed: " + e.Message));
            return;
        }
        finally
        {
            DocumentSessionHost.EndPreSliceCheck();
        }

        context.Reply(WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, w => SessionSliceCheck.Write(w, outcome, project)));
    }
}
