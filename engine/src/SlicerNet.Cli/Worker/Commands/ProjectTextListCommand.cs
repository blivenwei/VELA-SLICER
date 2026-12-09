using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-text-list</c>（本库新增只读命令，D-TXT-002）：同 <c>text-list</c>，带只读绑定（同 <c>project-decal-list</c>）。data 为
/// <c>{authorityId, identity, publishedSceneRevision, nativeRevision, texts}</c>。
/// </summary>
internal sealed class ProjectTextListCommand : IWorkerCommand
{
    public const string ShapeMessage = "Project text list requires the authority binding.";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(BambuTextEdit.ProjectListCommand, "text parts of the Bambu text tool in a SliceCore project authority (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectTextListCommand());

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

        foreach (JsonProperty p in request.Payload.EnumerateObject())
        {
            if (Array.IndexOf(Fields, p.Name) < 0)
            {
                ProjectCommandSupport.Reply(request, context, "InvalidArgument", ShapeMessage);
                return true;
            }
        }

        DocumentState state = authority.Session.Current;
        ProjectCommandSupport.ReplyBounded(request, context, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, authority.PublishedSceneRevision, state.Revision);
            BambuTextEdit.WriteTexts(w, state);
            w.WriteEndObject();
        });
        return true;
    }
}
