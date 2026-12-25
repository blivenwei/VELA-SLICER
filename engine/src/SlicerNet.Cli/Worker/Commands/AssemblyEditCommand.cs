using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>assembly-edit</c>：模型模式的独立装配模型操作。载荷恰为 <c>edit</c> 与 <c>ownedPath</c>；<c>snapshot</c> 不改状态、不写文件，其余写 owned 文件后换入。
/// 应答 <c>{baselineReset, token, projectChanged}</c>（<c>token</c> 只在 snapshot 时为字符串，否则 null；<c>projectChanged</c> 为假表示这一步没有改动工程，
/// 应用不标未保存）。本库新增，原版没有。
/// </summary>
internal sealed class AssemblyEditCommand : IWorkerCommand
{
    private const string ShapeMessage = "assembly-edit takes edit and ownedPath.";
    private const string OwnedMessage = "assembly-edit ownedPath must be a new owned .3mf path.";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("assembly-edit", CommandHandling.Self, "document session: the independent assembly model in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new AssemblyEditCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, ["edit", "ownedPath"]) || payload.GetProperty("edit").ValueKind != JsonValueKind.Object)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", ShapeMessage);
            return true;
        }

        if (!DocumentSessionHost.IsValidPath(request.PayloadString("ownedPath")))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", OwnedMessage);
            return true;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        if (cur.IsEmpty && cur.Assembly is null)
        {
            DocumentSessionHost.Reply(request, context, "ImportFailed", "Import a model before using the assembly view");
            return true;
        }

        AssemblyEditOutcome r = AssemblyEdit.Apply(cur, payload.GetProperty("edit"));
        if (!r.Succeeded)
        {
            DocumentSessionHost.Reply(request, context, r.Outcome.ErrorCode, r.Outcome.Message);
            return true;
        }

        DocumentSessionHost.OwnedRegistration? written = null;
        if (r.Token is null)
        {
            // 写回准备模型（leave）会改切片输入：先释放留存作业（G2）。
            bool inputChanged = r.State!.Objects != cur.Objects && !AssemblePose.OnlyAssembleChanged(cur.Objects, r.State.Objects);
            if (inputChanged && DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
            {
                DocumentSessionHost.Reply(request, context, "Busy", failed);
                return true;
            }

            if (DocumentSessionHost.WriteOwned(r.State!, request.PayloadString("ownedPath")!, System.Threading.CancellationToken.None, out _, out written) is { } writeFailed)
            {
                DocumentSessionHost.Reply(request, context, "IoError", writeFailed);
                return true;
            }

            if (!session.TryCommit(cur.Revision, r.State!, out _))
            {
                DocumentSessionHost.DiscardOwned(written!);
                DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
                return true;
            }
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => WriteResult(w, r, written));
        return true;
    }

    internal static void WriteResult(Utf8JsonWriter w, AssemblyEditOutcome r, DocumentSessionHost.OwnedRegistration? written = null)
    {
        w.WriteStartObject();
        written?.WriteSha(w);
        w.WriteBoolean("baselineReset", r.BaselineReset);
        if (r.Token is null)
        {
            w.WriteNull("token");
        }
        else
        {
            w.WriteString("token", r.Token);
        }

        w.WriteBoolean("projectChanged", r.ProjectChanged);
        w.WriteEndObject();
    }
}
