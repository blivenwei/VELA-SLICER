using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-text-edit</c>（本库新增命令，D-TXT-002）：工程权威上新建、改文字零件或给独立文字对象挂上文字，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 + <c>edit</c>
/// （写法照 <c>project-volume-edit</c>）。次序同 <c>project-transforms</c>（<see cref="ProjectGeomEditSupport.Cancellable"/>）：恰好六个字段，回 accepted，后台生成
/// （<see cref="BambuTextEdit.Project"/>），与取消同锁提交。
/// </summary>
internal sealed class ProjectTextEditCommand : IWorkerCommand
{
    /// <summary>发布前被取消时的原文。</summary>
    internal const string CancelledMessage = "Project text edit cancelled before publication";

    private const string Conflict = "Project revision conflict or exhausted revision";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "edit"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(BambuTextEdit.ProjectCommand, "creates or regenerates a text part (Bambu text tool) in a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectTextEditCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Cancellable(request, context, BambuTextEdit.ProjectCommand, CancelledMessage, Conflict, () => Prepare(request));
        return true;
    }

    private static (string?, ProjectAuthority?, ProjectGeomEditSupport.Binding?, Func<DocumentState, ProjectFacts, CancellationToken, ProjectGeomOutcome>?) Prepare(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project text edit requires the exact authority binding and edit."), null, null, null);
        }

        if (ProjectContract.TextEditInput.Refusal(request.Payload) is { } refused)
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
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", BambuTextEdit.ProjectShapeMessage), null, null, null);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision."), null, null, null);
        }

        // 编辑在后台线程上读它：取一份独立的拷贝（同 project-decal-edit）。
        JsonElement owned = edit.Clone();
        return (null, authority, b, (state, facts, cancel) => BambuTextEdit.Project(state, facts, owned, cancel));
    }
}
