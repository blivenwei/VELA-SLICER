using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>project-process-preset</c>：打开的工程换整套工艺预设。次序同 <c>project-filament-preset</c>（<see cref="ProjectConfigEdit.ProcessPreset"/>）。</summary>
internal sealed class ProjectProcessPresetCommand : IWorkerCommand
{
    private const string Command = "project-process-preset";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "selects another process preset for a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectProcessPresetCommand());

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
        if (ProjectContract.ProcessPresetInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectConfigEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryString(payload, "process", out string? process, out typeError)
            || !ProjectCommandSupport.TryString(payload, "userPresetDirectory", out string? directory, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "transfer", false, out bool transfer, out typeError))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (b.SessionId == Guid.Empty || b.AuthorityId == Guid.Empty || b.PublishedSceneRevision <= b.ExpectedSceneRevision
            || string.IsNullOrWhiteSpace(process) || (directory is not null && !Path.IsPathFullyQualified(directory)))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument",
                "Project process preset needs an authority binding, a newer scene revision, a preset name and an absolute user preset directory if any.");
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
            (state, facts) => ProjectConfigEdit.ProcessPreset(state, facts, library, process!, directory, transfer, ProjectConfigEditSupport.FlushDataDir(context)));
    }
}
