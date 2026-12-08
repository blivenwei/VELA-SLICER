using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-repair-volumes</c>（本库新增命令）：工程权威上修复零件网格，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 + <c>targets</c>（<c>[{objectId,
/// instanceId, volumeId}]</c>，0 = 全部）。
/// 次序同 <c>project-reload-volumes</c>：恰好六个字段，后台编辑（<see cref="MeshRepairEdit.Project"/>，修复中途可取消，发进度帧），结果放在 <c>workflowReport</c>：<c>{changed,
/// repaired, failed, notices}</c>。
/// </summary>
internal sealed class ProjectRepairVolumesCommand : IWorkerCommand
{
    /// <summary>发布前被取消时的原文。</summary>
    internal const string CancelledMessage = "Project repair cancelled before publication";

    private const string Conflict = "Project revision conflict or exhausted revision";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "targets"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(MeshRepairEdit.ProjectCommand, "repairs part meshes through the Windows 3D printing repair service in a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectRepairVolumesCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.CancellableWithProgress(request, context, MeshRepairEdit.ProjectCommand, CancelledMessage, Conflict, () => Prepare(request));
        return true;
    }

    private static (string?, ProjectAuthority?, ProjectGeomEditSupport.Binding?, Func<DocumentState, ProjectFacts, Action<int>, CancellationToken, ProjectGeomOutcome>?) Prepare(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project repair requires the exact authority binding and targets."), null, null, null);
        }

        if (ProjectContract.RepairVolumesInput.Refusal(request.Payload) is { } refused)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", refused), null, null, null);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!)), null, null, null);
        }

        if (!b.Valid)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", MeshRepairEdit.ProjectShapeMessage), null, null, null);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision."), null, null, null);
        }

        // 编辑在后台线程上读它：取一份独立的拷贝（同 project-reload-volumes）。
        JsonElement targets = payload.GetProperty("targets").Clone();
        return (null, authority, b, (state, facts, progress, cancel) => MeshRepairEdit.Project(state, facts, targets, cancel, progress));
    }
}
