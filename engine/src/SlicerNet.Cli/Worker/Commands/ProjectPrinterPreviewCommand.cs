using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-printer-preview</c>：换打印机会改什么，只读。照应用 Worker〔WorkerHost.ProjectParameters.cs〕与原生〔RC2 project_state.inc
/// <c>plan_printer_switch</c>〕：绑定不比 scene revision，预览见 <see cref="ProjectConfigEdit.PrinterPreview"/>。
/// 不释放留存作业，不改修订号；data 为原生的预览对象。
/// </summary>
internal sealed class ProjectPrinterPreviewCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-printer-preview", "previews a printer switch of a SliceCore project authority (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectPrinterPreviewCommand());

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
        if (ProjectContract.PrinterPreviewInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (!ProjectCommandSupport.TryGuid(payload, "sessionId", out Guid session, out string? typeError)
            || !ProjectCommandSupport.TryGuid(payload, "authorityId", out Guid authorityId, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "expectedNativeRevision", out ulong revision, out typeError)
            || !ProjectCommandSupport.TryString(payload, "printer", out string? printer, out typeError))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        if (session == Guid.Empty || authorityId == Guid.Empty || string.IsNullOrWhiteSpace(printer))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", "Printer preview needs an authority binding and a printer name.");
        }

        if (ProjectAuthorities.Bind(session, authorityId, revision) is not { } authority)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.UnknownAuthority);
        }

        DocumentState state = authority.Session.Current;
        if (state.Revision != revision)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", "Project revision conflict or unopened project");
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            return ProjectConfigEditSupport.Result(request, "ConfigurationInvalid", PresetCommandSupport.NoResources);
        }

        ProjectEditOutcome outcome = ProjectConfigEdit.PrinterPreview(state, authority.Facts, library, printer!, ProjectConfigEditSupport.FlushDataDir(context), out byte[]? preview);
        if (!outcome.Succeeded || preview is null)
        {
            return ProjectConfigEditSupport.Result(request, outcome.Code, outcome.Message);
        }

        string frame = WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, w => w.WriteRawValue(preview, skipInputValidation: true));
        return frame.Length > PresetCommandSupport.FrameBudget
            ? ProjectConfigEditSupport.Result(request, "Unsupported", "Response exceeds control frame budget.")
            : frame;
    }
}
