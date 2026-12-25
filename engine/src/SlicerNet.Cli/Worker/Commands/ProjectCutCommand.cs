using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-cut</c>：工程里按世界坐标的刚体平面切一个对象（须单实例；<c>cut</c> 带 <c>groove</c> 时是燕尾榫），实体 ID 取自摘要。照应用 Worker〔WorkerHost.ModelCut.cs〕与
/// 原生〔RC2 project_cut.inc〕：恰好八个字段，切割见 <see cref="ProjectGeomEdit.Cut(DocumentState, ProjectFacts, ulong, ulong, JsonElement, Action{int}, CancellationToken)"/>。
/// 受理前的检查与以前相同；通过后回 accepted，后台切割、发进度帧，可用 <c>cancel {jobId}</c> 取消（D-CUT-002 第 7 节；流程同 <c>project-repair-volumes</c>）。
/// </summary>
internal sealed class ProjectCutCommand : IWorkerCommand
{
    private const string Command = "project-cut";

    /// <summary>发布前被取消时的原文。</summary>
    internal const string CancelledMessage = "Project cut cancelled before publication";

    private const string Conflict = "Project revision conflict or missing revision output";

    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "objectId", "instanceId", "cut"];

    /// <summary>（测试用）后台任务开始切割之前调它（测试在这里拦住任务、送取消）。</summary>
    internal static Action? BeforeCutHook { get; set; }

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "cuts an object of a SliceCore project authority by a plane or a groove (dovetail); accepted, cancellable");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectCutCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.CancellableWithProgress(request, context, Command, CancelledMessage, Conflict, () => Prepare(request));
        return true;
    }

    private static (string?, ProjectAuthority?, ProjectGeomEditSupport.Binding?, Func<DocumentState, ProjectFacts, Action<int>, CancellationToken, ProjectGeomOutcome>?) Prepare(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument",
                "Project cut needs its exact authority binding, object/instance entities and cut parameters."), null, null, null);
        }

        if (ProjectContract.CutInput.Refusal(request.Payload) is { } refused)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", refused), null, null, null);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryUInt64(payload, "objectId", out ulong objectId, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "instanceId", out ulong instanceId, out typeError))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!)), null, null, null);
        }

        JsonElement cut = ProjectGeomEditSupport.Element(payload, "cut");
        string? grooveError = null;
        if (!b.Valid || objectId == 0 || instanceId == 0 || CutModelEdit.ParseCut(cut, 0, 0, out grooveError) is null)
        {
            // 只因 groove 不合格时给凹槽的那一句，其余用原文。
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument",
                grooveError ?? "Project cut needs a valid authority binding, a rigid world plane and at least one kept side."), null, null, null);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision."), null, null, null);
        }

        // 编辑在后台线程上读它：取一份独立的拷贝（同 project-repair-volumes）。切割的 0～100 占进度的 0～90，其余给提交与读回。
        JsonElement parameters = cut.Clone();
        return (null, authority, b, (state, facts, progress, cancel) =>
        {
            BeforeCutHook?.Invoke();
            return ProjectGeomEdit.Cut(state, facts, objectId, instanceId, parameters, p => progress(p * 90 / 100), cancel);
        });
    }
}
