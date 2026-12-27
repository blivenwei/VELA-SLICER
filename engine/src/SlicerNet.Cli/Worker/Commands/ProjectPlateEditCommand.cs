using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-plate-edit</c>：删除、移动、锁定工程的一块盘（D-MPL-005，照 Bambu Studio 2.9.2.62）。流程同 <see cref="ProjectPlateAddCommand"/>；载荷为五个绑定字段加
/// <c>plateEntityId</c>、<c>op</c>（delete / move / lock）、<c>target</c>（move 的新盘号，其余 null）、<c>locked</c>（lock 的布尔，其余 null），都必填。
/// 读回带 <c>workflowReport</c>，operation 为 <c>plate-edit</c>，明细键 <c>plateReport</c>（<see cref="ProjectWorkflow.EditPlate"/>）。
/// </summary>
internal sealed class ProjectPlateEditCommand : IWorkerCommand
{
    private const string Command = "project-plate-edit";

    /// <summary>盘号的上限（一个工程至多 36 块盘）；更大的数在受理前拒绝。</summary>
    private const ulong PlateLimit = 35;

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision",
        "plateEntityId", "op", "target", "locked"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "deletes, moves or locks a plate of a SliceCore project authority (accepted)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectPlateEditCommand());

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
        Edit edit = default;
        try
        {
            refused = Prepare(request, out authority, out b, out edit);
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

        ProjectGeomEditSupport.StartWorkflow(request, context, authority!, b!, "plate-edit", "The plate edit was cancelled before publication",
            (state, facts, progress, cancel) => ProjectWorkflow.EditPlate(state, facts, edit.Op, edit.Plate, edit.Target, edit.Locked, progress, cancel));
        return true;
    }

    private readonly record struct Edit(string Op, ulong Plate, int? Target, bool? Locked);

    /// <summary>受理前的检查与绑定；不合时返回结果帧。</summary>
    private static string? Prepare(WorkerRequest request, out ProjectAuthority? authority, out ProjectGeomEditSupport.Binding? b, out Edit edit)
    {
        authority = null;
        edit = default;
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
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Editing a plate requires a valid authority binding.");
        }

        if (!ProjectCommandSupport.TryUInt64(payload, "plateEntityId", out ulong plate, out string? bad)
            || !ProjectGeomEditSupport.TryNullableUInt64(payload, "target", out ulong? target, out bad)
            || !ProjectGeomEditSupport.TryNullableBool(payload, "locked", out bool? locked, out bad))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
        }

        if (ProjectGeomEditSupport.Element(payload, "op") is not { ValueKind: JsonValueKind.String } op || target > PlateLimit)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(target > PlateLimit ? "target" : "op"));
        }

        edit = new Edit(op.GetString()!, plate, (int?)target, locked);
        if ((authority = ProjectGeomEditSupport.Bind(b)) is null)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown workflow authority or stale revision.");
        }

        return ProjectGeomEditSupport.Release(request, Command);
    }
}
