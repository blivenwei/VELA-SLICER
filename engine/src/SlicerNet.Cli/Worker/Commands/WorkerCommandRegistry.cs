using System;
using System.Collections.Generic;
using System.Linq;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>一条命令在前置 Worker 中的处理方式（能力表 <c>handling</c> 的取值）。</summary>
internal enum CommandHandling
{
    Self,

    Partial,

    Forwarded,

    /// <summary>我方回 <c>Unsupported</c>。</summary>
    Unsupported,
}

/// <summary>
/// 能力表的一行：命令、处理方式与一句说明（说明只供人读，应用不解析）。<paramref name="Standalone"/> 不为 null 时，
/// 是没有原版 Worker（独立运行）时这一行的处理方式与说明；为 null 时两种模式相同。
/// </summary>
internal sealed record WorkerCommandCapability(string Command, CommandHandling Handling, string Note, (CommandHandling Handling, string Note)? Standalone = null)
{
    /// <summary>按运行模式取这一行。</summary>
    public WorkerCommandCapability For(bool standalone) =>
        standalone && Standalone is { } s ? new(Command, s.Handling, s.Note) : this;
}

/// <summary>由命令处理器使用的分流操作。处理器在应用读线程上被调用：耗时的工作须自行转到后台，只在这里回帧或转发。</summary>
internal sealed class WorkerCommandContext(Action<string> reply, Action<string, WorkerRequest> forward, string? resourcesRoot, bool standalone = false,
    Guid generation = default)
{
    public bool Standalone { get; } = standalone;

    /// <summary>独立运行时本进程的 <c>workerGeneration</c>（hello 所报；工程快照命令据此判 "Worker generation changed."）。</summary>
    public Guid Generation { get; } = generation;

    /// <summary>应用随附资源的根目录（<c>worker --resources</c>，绝对路径；预设库读其下的 <c>profiles/&lt;vendor&gt;.json</c>）；未给时为 null。</summary>
    public string? ResourcesRoot { get; } = resourcesRoot;

    /// <summary>向应用写一帧应答（入队即返回，可持锁调用）。</summary>
    public void Reply(string frame) => reply(frame);

    public void Forward(WorkerRequest request) => forward(request.Raw, request);

    /// <summary>独立运行时：切片作业槽在用（同原版 <c>NativeBusy</c>）。有原版时为 null。</summary>
    public Func<bool>? SliceJobActive { get; init; }

    /// <summary>独立运行时：把切片作业交给前置 Worker 的作业机制（在途槽、会话长操作槽、输出预留核对、accepted、取消、结局与提交，同 <c>slice</c>）。有原版时为 null。</summary>
    public Action<WorkerRequest, SliceJobSpec>? AcceptSliceJob { get; init; }
}

/// <summary>
/// 命令处理器交给作业机制的切片作业：<paramref name="Judge"/> 在受理后的后台线程上判定（参数为暂存目录与取消令牌），
/// <paramref name="Binding"/> 在 R0 应答中写 <c>authorityId</c>、<c>identity</c>、<c>nativeRevision</c>、<c>plateEntityId</c> 四个字段（取代普通 slice 的 null）。
/// </summary>
internal sealed record SliceJobSpec(Func<string, System.Threading.CancellationToken, SliceVerdict> Judge, Action<System.Text.Json.Utf8JsonWriter> Binding)
{
    /// <summary>留存作业所属会话（原版 <c>authority.Identity.SessionId</c>）；没有为 <see cref="Guid.Empty"/>。</summary>
    public Guid SessionId { get; init; }
}

/// <summary>
/// 一个由我方处理的命令。每个命令一个文件：类实现本接口，并在同一文件中以 <c>[ModuleInitializer]</c> 调用
/// <see cref="WorkerCommandRegistry.Add"/> 自行登记（同时登记能力表行），分流代码不必改。
/// </summary>
internal interface IWorkerCommand
{
    public WorkerCommandCapability Capability { get; }

    /// <summary>处理这条请求。返回 false 时按原有规则分流（暂扣或转发），此时不得已回帧。</summary>
    public bool TryHandle(WorkerRequest request, WorkerCommandContext context);
}

/// <summary>前置 Worker 的命令登记表：自处理命令的处理器，以及全部有声明的命令的能力表行（<c>hello</c> 能力表的来源）。未登记的命令按 <see cref="DefaultHandling"/> 处理。</summary>
internal static class WorkerCommandRegistry
{
    /// <summary>未登记命令的处理方式。</summary>
    public const CommandHandling DefaultHandling = CommandHandling.Forwarded;

    public const CommandHandling StandaloneDefaultHandling = CommandHandling.Unsupported;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, IWorkerCommand> Handlers = new(StringComparer.Ordinal);
    private static readonly SortedDictionary<string, WorkerCommandCapability> Capabilities = new(StringComparer.Ordinal);

    /// <summary>登记一个处理器及其能力表行。同名重复登记是程序错误。</summary>
    public static void Add(IWorkerCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (Gate)
        {
            Declare(command.Capability);
            Handlers.Add(command.Capability.Command, command);
        }
    }

    /// <summary>只登记能力表行（分流逻辑仍在 <see cref="FrontWorker"/> 内的内建命令用）。同名重复登记是程序错误。</summary>
    public static void Declare(WorkerCommandCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        lock (Gate)
        {
            if (!Capabilities.TryAdd(capability.Command, capability))
            {
                throw new InvalidOperationException("internal error: worker command " + capability.Command + " is declared twice");
            }
        }
    }

    public static IWorkerCommand? Handler(string command)
    {
        lock (Gate)
        {
            return Handlers.GetValueOrDefault(command);
        }
    }

    /// <summary>
    /// 能力表各行，按命令名的序数次序；<paramref name="standalone"/> 时取独立运行的处理方式。
    /// 有处理器的命令取处理器当前的能力行（处理方式可随运行开关变化，如文档会话）。
    /// </summary>
    public static IReadOnlyList<WorkerCommandCapability> All(bool standalone = false)
    {
        lock (Gate)
        {
            var rows = new List<WorkerCommandCapability>(Capabilities.Count);
            foreach (KeyValuePair<string, WorkerCommandCapability> kv in Capabilities)
            {
                rows.Add((Handlers.TryGetValue(kv.Key, out IWorkerCommand? h) ? h.Capability : kv.Value).For(standalone));
            }

            return rows;
        }
    }
}
