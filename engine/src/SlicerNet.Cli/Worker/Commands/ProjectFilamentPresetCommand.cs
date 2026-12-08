using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-filament-preset</c>：工程里一个耗材槽换预设。照应用 Worker〔WorkerHost.ProjectParameters.cs〕与原生〔RC2 project_state.inc
/// <c>orca_set_project_filament_preset_json</c>〕，编辑见 <see cref="ProjectConfigEdit.FilamentPreset"/>。
/// </summary>
internal sealed class ProjectFilamentPresetCommand : IWorkerCommand
{
    private const string Command = "project-filament-preset";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "selects a filament preset for one slot of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectFilamentPresetCommand());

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
        if (ProjectContract.FilamentPresetInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectConfigEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectConfigEditSupport.TryInt32(payload, "slot", 0, out int slot, out typeError)
            || !ProjectCommandSupport.TryString(payload, "preset", out string? preset, out typeError)
            || !ProjectCommandSupport.TryString(payload, "userPresetDirectory", out string? directory, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "keepEdits", false, out bool keepEdits, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "autoFlush", true, out bool autoFlush, out typeError))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (b.SessionId == Guid.Empty || b.AuthorityId == Guid.Empty || b.PublishedSceneRevision <= b.ExpectedSceneRevision || slot < 0
            || string.IsNullOrWhiteSpace(preset) || (directory is not null && !Path.IsPathFullyQualified(directory)))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument",
                "Project filament preset needs an authority binding, a newer scene revision, a slot, a preset name and an absolute user preset directory if any.");
        }

        if (ProjectConfigEditSupport.Bind(b) is not { } authority)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectConfigEditSupport.UnknownEditAuthority);
        }

        if (ProjectConfigEditSupport.Release(request, Command) is { } released)
        {
            return released;
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            return ProjectConfigEditSupport.Result(request, "ConfigurationInvalid", PresetCommandSupport.NoResources);
        }

        return ProjectConfigEditSupport.Edit(request, authority, b,
            (state, facts) => ProjectConfigEdit.FilamentPreset(state, facts, library, slot, preset!, directory, keepEdits, autoFlush, ProjectConfigEditSupport.FlushDataDir(context)));
    }
}
