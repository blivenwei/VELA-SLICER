using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-object-config</c>：工程里对象（<c>volumeId</c> -1）或部件自身的设置，ID 取自摘要。照应用 Worker〔WorkerHost.ProjectParameters.cs〕与原生〔RC2
/// project_state.inc <c>orca_set_project_object_config_json</c>〕，编辑见 <see cref="ProjectConfigEdit.ObjectConfig"/>。
/// </summary>
internal sealed class ProjectObjectConfigCommand : IWorkerCommand
{
    private const string Command = "project-object-config";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "sets an object's or part's own settings in a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectObjectConfigCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectConfigEditSupport.Run(request, context, () => Handle(request));
        return true;
    }

    private static string Handle(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (ProjectContract.ObjectConfigurationInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectConfigEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryUInt64(payload, "objectId", out ulong objectId, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "volumeId", 0, nullable: false, out long volumeId, out _, out typeError))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        JsonElement config = ProjectConfigEditSupport.Element(payload, "config");
        if (b.SessionId == Guid.Empty || b.AuthorityId == Guid.Empty || b.PublishedSceneRevision <= b.ExpectedSceneRevision || volumeId < -1
            || config.ValueKind != JsonValueKind.Object || !StringsOrNulls(config))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument",
                "Project object settings need an authority binding, a newer scene revision, ids and an object of serialized strings.");
        }

        if (ProjectConfigEditSupport.Bind(b) is not { } authority)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectConfigEditSupport.UnknownEditAuthority);
        }

        return ProjectConfigEditSupport.Release(request, Command)
            ?? ProjectConfigEditSupport.Edit(request, authority, b, (state, facts) => ProjectConfigEdit.ObjectConfig(state, facts, objectId, volumeId, config), cloned: false);
    }

    private static bool StringsOrNulls(JsonElement o)
    {
        foreach (JsonProperty p in o.EnumerateObject())
        {
            if (p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                return false;
            }
        }

        return true;
    }
}
