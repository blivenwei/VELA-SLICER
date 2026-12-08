using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-decal-inspect</c>（本库新增只读命令）：同 <c>decal-inspect</c>，<c>object</c> 换成实体
/// <c>objectId</c>，带只读绑定（<c>sessionId</c>、<c>authorityId</c>、<c>expectedNativeRevision</c>，同 <c>project-scene</c>）。
/// data 为 <c>{authorityId, identity, publishedSceneRevision, nativeRevision, objectId, parts}</c>。不加修订号、不释放留存作业、不写文件。
/// </summary>
internal sealed class ProjectDecalInspectCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-decal-inspect", "text parts of a SliceCore project authority that can become decals (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectDecalInspectCommand());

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

        if (!DecalInspectCommand.Read(request.Payload, "objectId", out ulong objectId, out ulong? part, out string? font, "sessionId", "authorityId", "expectedNativeRevision"))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Project decal inspect requires the authority binding, objectId, optional part and optional absolute fontPath.");
            return true;
        }

        DocumentState state = authority.Session.Current;
        byte[]? data = DecalEdit.ProjectInspect(state, objectId, part, font, out string? error);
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
            w.WriteNumber("objectId", objectId);
            w.WritePropertyName("parts");
            doc.RootElement.GetProperty("parts").WriteTo(w);
            w.WriteEndObject();
        });
        return true;
    }
}
