using System.Runtime.CompilerServices;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// 需要模型模式会话状态、而文档会话尚未实现的命令：会话开时回 Unsupported、不转原版（原版此时不持有状态，基于它的应答不可信）；会话关时照旧转发。
/// 某条命令改为自处理时，从 <see cref="Commands"/> 中移除并加自己的处理文件。不需要会话状态的命令不在此列，照旧转发。
/// </summary>
internal sealed class SessionStateGate(string command) : IWorkerCommand
{
    /// <summary>需要模型模式会话状态、尚未自处理的命令。</summary>
    internal static readonly string[] Commands = [];

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(command, CommandHandling.Unsupported, "document session: not implemented by SliceCore yet; not forwarded");

    [ModuleInitializer]
    internal static void Register()
    {
        foreach (string c in Commands)
        {
            WorkerCommandRegistry.Add(new SessionStateGate(c));
        }
    }

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        DocumentSessionHost.Reply(request, context, "Unsupported", DocumentSessionHost.NotSupportedMessage);
        return true;
    }
}
