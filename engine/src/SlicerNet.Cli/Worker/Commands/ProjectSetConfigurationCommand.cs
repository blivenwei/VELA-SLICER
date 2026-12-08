using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-set-configuration</c>：整层替换工程的全局编辑层。照应用 Worker〔WorkerHost.ProjectParameters.cs〕与原生〔RC2 project_state.inc
/// <c>orca_set_project_global_config_json</c>〕：校准键在绑定之前检查，编辑见 <see cref="ProjectConfigEdit.SetGlobal"/>。
/// </summary>
internal sealed class ProjectSetConfigurationCommand : IWorkerCommand
{
    private const string Command = "project-set-configuration";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "replaces the edited global parameter layer of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSetConfigurationCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectConfigEditSupport.Run(request, context, () => Handle(request, context));
        return true;
    }

    private static string Handle(WorkerRequest request, WorkerCommandContext context)
    {
        JsonElement payload = request.Payload;
        if (ProjectContract.GlobalConfigurationInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectConfigEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        JsonElement overrides = ProjectConfigEditSupport.Element(payload, "overrides");
        if (b.SessionId == Guid.Empty || b.AuthorityId == Guid.Empty || b.PublishedSceneRevision <= b.ExpectedSceneRevision
            || overrides.ValueKind != JsonValueKind.Object || !AllStrings(overrides))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument",
                "Project parameters need an authority binding, a newer scene revision and an object of serialized strings.");
        }

        // u1tco_machine_calibration 只经 tco_set_machine_calibration 写。
        foreach (JsonProperty p in overrides.EnumerateObject())
        {
            if (p.NameEquals(SessionConfig.CalibrationKey))
            {
                return ProjectConfigEditSupport.Result(request, "ConfigurationInvalid", "use tco_set_machine_calibration");
            }
        }

        if (ProjectConfigEditSupport.Bind(b) is not { } authority)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectConfigEditSupport.UnknownEditAuthority);
        }

        return ProjectConfigEditSupport.Release(request, Command)
            ?? ProjectConfigEditSupport.Edit(request, authority, b, (state, facts) => ProjectConfigEdit.SetGlobal(state, facts, overrides, ProjectConfigEditSupport.FlushDataDir(context)), cloned: false);
    }

    private static bool AllStrings(JsonElement o)
    {
        foreach (JsonProperty p in o.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String)
            {
                return false;
            }
        }

        return true;
    }
}
