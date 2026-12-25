using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-assembly-edit</c>：工程模式的 <c>assembly-edit</c>。字段为工程编辑绑定五项加 <c>edit</c>；检查与发布同 <c>project-transforms</c>（回 accepted、后台执行、可取消）；
/// 读回另带 <c>workflowReport</c> <c>{baselineReset, token, projectChanged}</c>。本库新增。
/// </summary>
internal sealed class ProjectAssemblyEditCommand : IWorkerCommand
{
    private const string Command = "project-assembly-edit";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "edit"];

    private const string CancelledMessage = "Project assembly edit cancelled before publication";

    private const string Conflict = "Project revision conflict or missing revision output";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "edits the independent assembly model of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectAssemblyEditCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Cancellable(request, context, Command, CancelledMessage, Conflict, () => Prepare(request));
        return true;
    }

    private static (string?, ProjectAuthority?, ProjectGeomEditSupport.Binding?, Func<DocumentState, ProjectFacts, System.Threading.CancellationToken, ProjectGeomOutcome>?) Prepare(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields) || payload.GetProperty("edit").ValueKind != JsonValueKind.Object)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project assembly edit needs its exact authority binding and edit."), null, null, null);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!)), null, null, null);
        }

        if (!b.Valid || ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision."), null, null, null);
        }

        JsonElement edit = payload.GetProperty("edit").Clone();
        return (null, authority, b, (state, facts, cancel) =>
        {
            cancel.ThrowIfCancellationRequested();
            AssemblyEditOutcome r = AssemblyEdit.Apply(state, edit);
            if (!r.Succeeded)
            {
                return new ProjectGeomOutcome(r.Outcome.ErrorCode, r.Outcome.Message);
            }

            var buffer = new System.Buffers.ArrayBufferWriter<byte>(64);
            using (var w = new Utf8JsonWriter(buffer))
            {
                AssemblyEditCommand.WriteResult(w, r);
            }

            return new ProjectGeomOutcome(SessionOutcome.Success, null, r.State!, null, System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan));
        });
    }
}
