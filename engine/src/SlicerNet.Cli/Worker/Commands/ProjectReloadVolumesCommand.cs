using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-reload-volumes</c>（本库新增命令）：工程权威上替换、重新加载零件，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 +
/// <c>files</c>、<c>targets</c>、<c>replacements</c>（目标为实体 ID）。
/// 次序同 <c>project-volume-edit</c>：恰好八个字段，回 accepted，后台编辑（<see cref="VolumeReloadEdit.Project"/>，读文件中途可取消），与取消同锁提交，读回
/// <c>ProjectWorkerConfigured</c>，结果放在 <c>workflowReport</c>：<c>{changed, failed, multiVolume, notices}</c>。
/// </summary>
internal sealed class ProjectReloadVolumesCommand : IWorkerCommand
{
    /// <summary>发布前被取消时的原文。</summary>
    internal const string CancelledMessage = "Project reload cancelled before publication";

    private const string Conflict = "Project revision conflict or exhausted revision";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "files", "targets", "replacements"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(VolumeReloadEdit.ProjectCommand, "replaces parts with a model file or reloads them from their source files in a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectReloadVolumesCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Cancellable(request, context, VolumeReloadEdit.ProjectCommand, CancelledMessage, Conflict, () => Prepare(request));
        return true;
    }

    private static (string?, ProjectAuthority?, ProjectGeomEditSupport.Binding?, Func<DocumentState, ProjectFacts, CancellationToken, ProjectGeomOutcome>?) Prepare(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project reload requires the exact authority binding, files, targets and replacements."), null, null, null);
        }

        if (ProjectContract.ReloadVolumesInput.Refusal(request.Payload) is { } refused)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", refused), null, null, null);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!)), null, null, null);
        }

        if (!b.Valid)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", VolumeReloadEdit.ProjectShapeMessage), null, null, null);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision."), null, null, null);
        }

        // 编辑在后台线程上读它：取一份独立的拷贝（同 project-volume-edit）。
        JsonElement owned = payload.Clone();
        return (null, authority, b, (state, facts, cancel) => VolumeReloadEdit.Project(state, facts, owned, cancel));
    }
}
