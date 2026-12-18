using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>project-slice-check</c>：工程的切片前检查（<see cref="SessionSliceCheck"/>，D-VAL-003）：<c>plateEntityId</c> 为当前盘；
/// 应答 <c>{checked, errors, warnings, bedType}</c>（<c>bedType.blockedPlateIds</c> 逐盘判冷打钢板拦切）。只读。</summary>
internal sealed class ProjectSliceCheckCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-slice-check", "pre-slice check of a plate of a SliceCore project authority without slicing");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSliceCheckCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context) is not { } plate)
        {
            return true;
        }

        // 状态与工程事实在读循环上取，检查在后台做（同 slice-check）；先登记取消源再读状态，编辑开始即取消（D-PERF-010 第 5 期）。
        DocumentSessionHost.PreSliceCheck running = DocumentSessionHost.BeginPreSliceCheck();
        DocumentState current = authority.Session.Current;
        ProjectFacts facts = authority.Facts;
        CancellationToken token = running.Token;
        DocumentSessionHost.Track(Task.Run(() => SliceCheckCommand.Answer(request, context, running, () => SessionSliceCheck.Project(current, facts, plate, token), project: true)));
        return true;
    }
}
