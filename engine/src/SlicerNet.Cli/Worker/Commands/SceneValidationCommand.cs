using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>scene-validation</c>：对会话状态做切片前场景校验，应答 <c>{errors, ok, warnings}</c>；只读，不改会话、不释放作业。载荷不读（原版同）。空场景回 ImportFailed，自动混色配方回
/// Unsupported。</summary>
internal sealed class SceneValidationCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("scene-validation", CommandHandling.Self, "document session: pre-slice scene check on SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new SceneValidationCommand());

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

        SceneCheckResult r = SceneValidation.Run(DocumentSessionHost.Session.Current);
        if (r.ErrorCode != SessionOutcome.Success)
        {
            // 原版 ValidateScene 走 KernelSession.ReadString，失败时消息为 null。
            DocumentSessionHost.ReplyWithoutMessage(request, context, r.ErrorCode);
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => SceneValidation.Write(w, r));
        return true;
    }
}
