using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-decal-edit</c>（本库新增命令）：工程权威上的贴花新建、修改、删除与旧文字零件转换，<c>nativeRevision</c> +1。字段 = 工程编辑绑定五项 + <c>plateId</c> +
/// <c>edit</c>（<c>decal-edit</c> 载荷去掉 <c>ownedPath</c>，<c>object</c> 换成实体 <c>objectId</c>）；恰好七个字段。
/// 检查与绑定通过后回 accepted、在后台执行（<see cref="ProjectGeomEditSupport.CancellableWithProgress"/>，同 <c>project-transforms</c>），进度帧
/// <c>project-decal-edit</c> 0..98，可用 <c>cancel {jobId}</c> 取消；取消与发布同锁，发布前取消回 Cancelled，修订号不变。
/// </summary>
internal sealed class ProjectDecalEditCommand : IWorkerCommand
{
    private const string Command = "project-decal-edit";

    /// <summary>发布前被取消时的原文。</summary>
    internal const string CancelledMessage = "Project decal edit cancelled before publication";

    /// <summary>提交时修订号已变的原文（沿用内联时的文字）。</summary>
    internal const string Conflict = "Project revision conflict or exhausted revision";

    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "plateId", "edit"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "decals and text-part conversion on a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectDecalEditCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        // 占槽 → 检查与绑定 → 释放留存作业 → 回 accepted → 后台编辑；占槽之后任何一步失败都先释放槽。
        ProjectGeomEditSupport.CancellableWithProgress(request, context, Command, CancelledMessage, Conflict, () => Prepare(request));
        return true;
    }

    private static (string?, ProjectAuthority?, ProjectGeomEditSupport.Binding?, Func<DocumentState, ProjectFacts, Action<int>, CancellationToken, ProjectGeomOutcome>?) Prepare(
        WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project decal edit requires the exact authority binding, plateId and edit."), null, null, null);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryUInt64(payload, "plateId", out ulong plateId, out typeError))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!)), null, null, null);
        }

        JsonElement edit = ProjectGeomEditSupport.Element(payload, "edit");
        if (!b.Valid || plateId == 0 || !DecalEdit.ValidFields(edit, "objectId") || edit.TryGetProperty("object", out _))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", DecalEdit.ShapeMessage), null, null, null);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision."), null, null, null);
        }

        // 编辑在后台线程上读它：取一份独立的拷贝（同 project-transforms）。
        JsonElement owned = edit.Clone();
        return (null, authority, b, (state, facts, progress, cancel) => DecalEdit.ProjectApply(state, facts, plateId, owned, progress, cancel));
    }
}
