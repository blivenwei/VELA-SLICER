using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>text-list</c>（本库新增只读命令，D-TXT-002）：<c>{}</c> → <c>{texts:[…]}</c>，会话里全部 Bambu 文字零件（<see cref="BambuTextEdit.WriteTexts"/>）。不加修订号、不写文件。
/// </summary>
internal sealed class TextListCommand : IWorkerCommand
{
    public const string ShapeMessage = "Text list takes an empty payload.";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(BambuTextEdit.ListCommand, CommandHandling.Self, "document session: text parts of the Bambu text tool (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new TextListCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        JsonElement payload = request.Payload;
        if (payload.ValueKind != JsonValueKind.Object || payload.EnumerateObject().GetEnumerator().MoveNext())
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", ShapeMessage);
            return true;
        }

        DocumentState state = DocumentSessionHost.Session.Current;
        ProjectCommandSupport.ReplyBounded(request, context, w =>
        {
            w.WriteStartObject();
            BambuTextEdit.WriteTexts(w, state);
            w.WriteEndObject();
        });
        return true;
    }
}
