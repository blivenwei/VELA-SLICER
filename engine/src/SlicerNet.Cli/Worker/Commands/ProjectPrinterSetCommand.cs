using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-printer-set</c>：换工程的打印机。照应用 Worker〔WorkerHost.ProjectParameters.cs〕与原生〔RC2 project_state.inc
/// <c>orca_set_project_printer_json</c>；Orca Tab::select_preset 打印机分支〕，编辑见 <see cref="ProjectConfigEdit.PrinterSet"/>。
/// </summary>
internal sealed class ProjectPrinterSetCommand : IWorkerCommand
{
    private const string Command = "project-printer-set";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "switches the printer of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectPrinterSetCommand());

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
        if (ProjectContract.PrinterInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectConfigEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryString(payload, "printer", out string? printer, out typeError)
            || !ProjectCommandSupport.TryBool(payload, "transfer", false, out bool transfer, out typeError))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (b.SessionId == Guid.Empty || b.AuthorityId == Guid.Empty || b.PublishedSceneRevision <= b.ExpectedSceneRevision || string.IsNullOrWhiteSpace(printer))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", "Printer switch needs an authority binding, a newer scene revision and a printer name.");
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

        return ProjectConfigEditSupport.Edit(request, authority, b, (state, facts) => ProjectConfigEdit.PrinterSet(state, facts, library, printer!, transfer, ProjectConfigEditSupport.FlushDataDir(context)),
            cloned: false);
    }
}
