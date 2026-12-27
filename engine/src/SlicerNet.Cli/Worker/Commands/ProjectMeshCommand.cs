using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-mesh</c>：一块盘派生场景中一个部件的网格，以"新建"方式写成 OMSH（同模型模式 <c>mesh</c>）。内联〔应用 Orca.Worker/WorkerHost.cs ReadProjectGeometry〕：
/// Busy → 绑定 → <c>plateEntityId</c> → 载荷（<c>objectIndex</c>、<c>volumeIndex</c> 为盘内下标，<c>outputPath</c> 合法且不是受保护输入，否则 InvalidArgument
/// "Invalid or protected mesh output path."）→ 派生 → 写出。
/// data 为 <c>{authorityId, identity, publishedSceneRevision, nativeRevision, plateEntityId, objectIndex, volumeIndex, outputPath, vertexCount, triangleCount}</c>。
/// </summary>
internal sealed class ProjectMeshCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-mesh", "OMSH mesh of a part on a plate of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectMeshCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context, offPlate: true) is not { } plate)
        {
            return true;
        }

        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.WorkerMeshInput))
        {
            return true;
        }

        if (!ProjectCommandSupport.TryUInt32(request.Payload, "objectIndex", out uint objectIndex, out string? bad)
            || !ProjectCommandSupport.TryUInt32(request.Payload, "volumeIndex", out uint volumeIndex, out bad))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        string? output = ProjectCommandSupport.OutputPath(request, absolute: false, out bool typeError);
        if (typeError)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText("outputPath"));
            return true;
        }

        if (output is null)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Invalid or protected mesh output path.");
            return true;
        }

        if (ProjectCommandSupport.Derive(request, context, authority, plate, out _) is not { } derived)
        {
            return true;
        }

        int o = objectIndex > int.MaxValue ? -1 : (int)objectIndex;
        int v = volumeIndex > int.MaxValue ? -1 : (int)volumeIndex;
        string? message = OmshWriter.TryWriteFile(derived, o, v, output, out string code);
        if (code != SessionOutcome.Success)
        {
            ProjectCommandSupport.Reply(request, context, code, message);
            return true;
        }

        DocumentMesh mesh = derived.Objects[o].Volumes[v].Mesh;
        ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, authority.PublishedSceneRevision, derived.Revision);
            w.WriteNumber("plateEntityId", plate);
            w.WriteNumber("objectIndex", objectIndex);
            w.WriteNumber("volumeIndex", volumeIndex);
            w.WriteString("outputPath", output);
            w.WriteNumber("vertexCount", mesh.VertexCount);
            w.WriteNumber("triangleCount", mesh.TriangleCount);
            w.WriteEndObject();
        });
        return true;
    }
}
