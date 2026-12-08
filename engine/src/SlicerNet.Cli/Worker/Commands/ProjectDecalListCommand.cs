using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-decal-list</c>（本库新增只读命令）：同 <c>decal-list</c>，<c>object</c> 换成可选的实体 <c>objectId</c>，带只读绑定（同 <c>project-decal-inspect</c>）。
/// data 为 <c>{authorityId, identity, publishedSceneRevision, nativeRevision, objects}</c>。不加修订号、不释放留存作业、不写文件。
/// </summary>
internal sealed class ProjectDecalListCommand : IWorkerCommand
{
    public const string ShapeMessage = "Project decal list requires the authority binding and an optional objectId.";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-decal-list", "decals of an object or of all objects of a SliceCore project authority (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectDecalListCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority)
        {
            return true;
        }

        if (!DecalListCommand.Read(request.Payload, "objectId", out ulong? objectId, out bool outlines, "sessionId", "authorityId", "expectedNativeRevision"))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ShapeMessage);
            return true;
        }

        DocumentState state = authority.Session.Current;
        byte[]? data = DecalEdit.ProjectList(state, objectId, out string? error, outlines);
        if (data is null)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", error);
            return true;
        }

        ProjectCommandSupport.ReplyBounded(request, context, w =>
        {
            using JsonDocument doc = JsonDocument.Parse(data);
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, authority.PublishedSceneRevision, state.Revision);
            w.WritePropertyName("objects");
            doc.RootElement.GetProperty("objects").WriteTo(w);
            w.WriteEndObject();
        });
        return true;
    }
}
