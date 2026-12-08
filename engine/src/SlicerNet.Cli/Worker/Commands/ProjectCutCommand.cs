using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-cut</c>：工程里按世界坐标的刚体平面切一个对象（须单实例），实体 ID 取自摘要。照应用 Worker〔WorkerHost.ModelCut.cs〕与原生〔RC2 project_cut.inc〕：恰好八个字段，切割见 <see
/// cref="ProjectGeomEdit.Cut"/>。内联。
/// </summary>
internal sealed class ProjectCutCommand : IWorkerCommand
{
    private const string Command = "project-cut";

    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "objectId", "instanceId", "cut"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "plane-cuts an object of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectCutCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Inline(request, context, () => Handle(request));
        return true;
    }

    private static string Handle(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument",
                "Project cut needs its exact authority binding, object/instance entities and cut parameters.");
        }

        if (ProjectContract.CutInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryUInt64(payload, "objectId", out ulong objectId, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "instanceId", out ulong instanceId, out typeError))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        JsonElement cut = ProjectGeomEditSupport.Element(payload, "cut");
        if (!b.Valid || objectId == 0 || instanceId == 0 || CutModelEdit.ParseCut(cut, 0, 0) is null)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project cut needs a valid authority binding, a rigid world plane and at least one kept side.");
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        return ProjectGeomEditSupport.Release(request, Command)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => ProjectGeomEdit.Cut(state, facts, objectId, instanceId, cut));
    }
}
