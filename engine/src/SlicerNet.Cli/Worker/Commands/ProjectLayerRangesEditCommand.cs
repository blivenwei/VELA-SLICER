using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-layer-ranges-edit</c>（本库新增命令）：工程权威上整表替换一个对象的高度范围，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 + <c>edit</c>。
/// 次序与发布照 <c>project-volume-edit</c>（<see cref="ProjectGeomEditSupport.Cancellable"/>，编辑见 <see
/// cref="LayerRangesEdit.Project"/>）：恰好六个字段，回 accepted，后台编辑，与取消同锁提交。
/// </summary>
internal sealed class ProjectLayerRangesEditCommand : IWorkerCommand
{
    /// <summary>发布前被取消时的原文。</summary>
    internal const string CancelledMessage = "Project layer range edit cancelled before publication";

    private const string Conflict = "Project revision conflict or exhausted revision";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "edit"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(LayerRangesEdit.ProjectCommand, "replaces an object's height range modifiers (layer config ranges) in a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectLayerRangesEditCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Cancellable(request, context, LayerRangesEdit.ProjectCommand, CancelledMessage, Conflict, () => Prepare(request));
        return true;
    }

    private static (string?, ProjectAuthority?, ProjectGeomEditSupport.Binding?, Func<DocumentState, ProjectFacts, CancellationToken, ProjectGeomOutcome>?) Prepare(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project layer range edit requires the exact authority binding and edit."), null, null, null);
        }

        if (ProjectContract.LayerRangesEditInput.Refusal(request.Payload) is { } refused)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", refused), null, null, null);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!)), null, null, null);
        }

        JsonElement edit = ProjectGeomEditSupport.Element(payload, "edit");
        if (!b.Valid || edit.ValueKind != JsonValueKind.Object)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", LayerRangesEdit.ProjectShapeMessage), null, null, null);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision."), null, null, null);
        }

        // 编辑在后台线程上读它：取一份独立的拷贝（同 project-volume-edit）。
        JsonElement owned = edit.Clone();
        return (null, authority, b, (state, facts, cancel) => LayerRangesEdit.Project(state, facts, owned, cancel));
    }
}
