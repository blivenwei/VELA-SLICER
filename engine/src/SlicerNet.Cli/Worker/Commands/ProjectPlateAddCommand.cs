using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-plate-add</c>：工程末尾加一块空盘（照原版 Plater::add_plate，OrcaSlicer 2.5.2 Plater.cpp 23617–23632）。流程同 <see cref="ProjectArrangeCommand"/>：
/// Busy → 恰好五个绑定字段 → 绑定 → 释放留存作业 → accepted → 加盘（<see cref="ProjectWorkflow.AddPlate"/>）→ 提交 → 读回（带 <c>workflowReport</c>，
/// operation 为 <c>plate-add</c>，明细键 <c>plateReport</c>）。
/// </summary>
internal sealed class ProjectPlateAddCommand : IWorkerCommand
{
    private const string Command = "project-plate-add";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "adds an empty plate to a SliceCore project authority (accepted)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectPlateAddCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginEdit())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return true;
        }

        string? refused;
        ProjectAuthority? authority = null;
        ProjectGeomEditSupport.Binding? b = null;
        try
        {
            refused = Prepare(request, out authority, out b);
        }
#pragma warning disable CA1031 // 任何意外都以错误应答结束（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            refused = ProjectGeomEditSupport.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, SlicerNet.Core.Messages.MessageTable.Format("E-WRK-PRJ-INTERNAL")));
        }

        if (refused is not null)
        {
            model.EndOperation();
            context.Reply(refused);
            return true;
        }

        ProjectGeomEditSupport.StartWorkflow(request, context, authority!, b!, "plate-add", "Adding the plate was cancelled before publication",
            (state, facts, progress, cancel) => ProjectWorkflow.AddPlate(state, facts, progress, cancel));
        return true;
    }

    /// <summary>受理前的检查与绑定；不合时返回结果帧。</summary>
    private static string? Prepare(WorkerRequest request, out ProjectAuthority? authority, out ProjectGeomEditSupport.Binding? b)
    {
        authority = null;
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            b = null;
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project workflow requires its exact fields and authority binding.");
        }

        if ((b = ProjectGeomEditSupport.ReadBinding(payload, out string? typeError)) is null)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Adding a plate requires a valid authority binding.");
        }

        if ((authority = ProjectGeomEditSupport.Bind(b)) is null)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown workflow authority or stale revision.");
        }

        return ProjectGeomEditSupport.Release(request, Command);
    }
}
