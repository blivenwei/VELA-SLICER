using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-filament-count</c>：工程加删耗材槽。原版的原生导出 <c>orca_set_project_filament_count_json</c> 不存在（U1 固定 4 槽），托管把
/// <c>EntryPointNotFoundException</c> 映射为 <c>Unsupported</c>，
/// 结果总是 Unsupported、权威不变；本库照做，文字走消息表 <c>E-WRK-PRJ-FILAMENT-COUNT</c>。次序照应用 Worker〔Orca.Worker/WorkerHost.ProjectParameters.cs〕：Busy →
/// 载荷 → 形状 → 绑定 → 释放留存作业 → 原生。
/// </summary>
internal sealed class ProjectFilamentCountCommand : IWorkerCommand
{
    private const string Command = "project-filament-count";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "adding or removing filament slots of a project is unsupported, as in the original engine");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectFilamentCountCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectConfigEditSupport.Run(request, context, () => Handle(request));
        return true;
    }

    private static string Handle(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (ProjectContract.FilamentCountInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectConfigEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryString(payload, "op", out string? op, out typeError)
            || !ProjectCommandSupport.TryString(payload, "colour", out _, out typeError)
            || !ProjectCommandSupport.TryString(payload, "preset", out _, out typeError)
            || !ProjectConfigEditSupport.TryInt32(payload, "slot", -1, out int slot, out typeError)
            || !ProjectConfigEditSupport.TryInt32(payload, "replaceWith", -1, out int replaceWith, out typeError))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (b.SessionId == Guid.Empty || b.AuthorityId == Guid.Empty || b.PublishedSceneRevision <= b.ExpectedSceneRevision
            || op is not ("add" or "remove") || (op == "remove" && (slot < 0 || replaceWith < -1)))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument",
                "Project filament count needs an authority binding, a newer scene revision and op add, or op remove with a slot.");
        }

        if (ProjectConfigEditSupport.Bind(b) is not { } authority)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectConfigEditSupport.UnknownEditAuthority);
        }

        _ = authority;
        return ProjectConfigEditSupport.Release(request, Command)
            ?? ProjectConfigEditSupport.Result(request, "Unsupported", MessageTable.Format("E-WRK-PRJ-FILAMENT-COUNT"));
    }
}
