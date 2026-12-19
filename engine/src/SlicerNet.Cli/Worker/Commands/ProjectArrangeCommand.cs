using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-arrange</c>：工程的逐盘排布（全部盘或一块盘，可新建盘）。照应用 Worker〔WorkerHost.ProjectWorkflow.cs〕与原生〔RC2 project_workflow.inc
/// <c>orca_project_arrange_json</c>〕：
/// Busy → 恰好十二个字段 → 载荷 → 绑定形状、间距、scope 与盘 ID → 绑定 → 释放留存作业 → accepted → 排布（<see cref="ProjectWorkflow.Arrange"/>，进度帧
/// <c>arrange</c>，可取消）→ 提交 → 读回（带 <c>workflowReport</c>）。
/// </summary>
internal sealed class ProjectArrangeCommand : IWorkerCommand
{
    private const string Command = "project-arrange";

    private static readonly string[] Fields =
    [
        "sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "scope", "plateEntityId", "spacing",
        "rotation", "multiMaterials", "alignToYAxis", "createPlates",
    ];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "arranges the plates of a SliceCore project authority (accepted, cancellable)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectArrangeCommand());

    /// <summary>请求（原版 <c>ProjectArrangeInput</c> 的选项部分）。</summary>
    private sealed record Options(string Scope, ulong? Plate, double Spacing, bool Rotation, bool MultiMaterials, bool? AlignToYAxis, bool CreatePlates);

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
        Options? o = null;
        try
        {
            refused = Prepare(request, out authority, out b, out o);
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

        ProjectGeomEditSupport.StartWorkflow(request, context, authority!, b!, "arrange", "Project arrangement cancelled before publication",
            (state, facts, progress, cancel) => ProjectWorkflow.Arrange(state, facts, o!.Scope, o.Plate, o.Spacing, o.Rotation, o.MultiMaterials, o.AlignToYAxis,
                o.CreatePlates, progress, cancel));
        return true;
    }

    /// <summary>受理前的检查与绑定；不合时返回结果帧。</summary>
    private static string? Prepare(WorkerRequest request, out ProjectAuthority? authority, out ProjectGeomEditSupport.Binding? b, out Options? o)
    {
        authority = null;
        o = null;
        b = null;
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project workflow requires its exact fields and authority binding.");
        }

        if (ProjectContract.ArrangeInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if ((b = ProjectGeomEditSupport.ReadBinding(payload, out string? typeError)) is null
            || !ProjectCommandSupport.TryString(payload, "scope", out string? scope, out typeError)
            || !ProjectGeomEditSupport.TryNullableUInt64(payload, "plateEntityId", out ulong? plate, out typeError)
            || !ProjectGeomEditSupport.TryDouble(payload, "spacing", out double spacing, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "rotation", false, out bool rotation, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "multiMaterials", false, out bool multiMaterials, out typeError)
            || !ProjectGeomEditSupport.TryNullableBool(payload, "alignToYAxis", out bool? align, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "createPlates", false, out bool create, out typeError))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (!b.Valid || !double.IsFinite(spacing) || spacing < 0 || spacing > ModelArrangeEdit.MaximumSpacing
            || !((scope == "all" && plate is null) || (scope == "plate" && plate is > 0)))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Arrange requires valid scope, plate, spacing and authority binding.");
        }

        if ((authority = ProjectGeomEditSupport.Bind(b)) is null)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown workflow authority or stale revision.");
        }

        o = new Options(scope!, plate, spacing, rotation, multiMaterials, align, create);
        return ProjectGeomEditSupport.Release(request, Command);
    }
}
