using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>mesh</c>：把一个部件的网格以"新建"方式写成 OMSH 文件（部件本地坐标），应答 <c>{outputPath}</c>。</summary>
internal sealed class MeshCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("mesh", CommandHandling.Self, "document session: OMSH mesh from SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new MeshCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        int objectIndex;
        int volumeIndex;
        string? outputPath;
        try
        {
            if (!request.HasPayload("objectIndex", out JsonElement o) || !request.HasPayload("volumeIndex", out JsonElement v))
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "mesh requires objectIndex and volumeIndex.");
                return true;
            }

            objectIndex = o.GetInt32();
            volumeIndex = v.GetInt32();
            outputPath = request.PayloadString("outputPath");
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "mesh payload is invalid.");
            return true;
        }

        if (objectIndex < 0 || volumeIndex < 0 || !DocumentSessionHost.IsValidPath(outputPath))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "mesh payload is invalid.");
            return true;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        string full;
        try
        {
            full = Path.GetFullPath(outputPath!);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            // 规范化失败（如 Windows 上的 ":"）回错误应答，不让 Worker 退出。
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "mesh payload is invalid.");
            return true;
        }

        if (SlicerNet.Core.Session.ProjectAuthorities.IsProtectedInput(full))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "Mesh output cannot replace an owned source input.");
            return true;
        }

        string? message = OmshWriter.TryWriteFile(DocumentSessionHost.Session.Current, objectIndex, volumeIndex, full, out string code);
        if (code != SessionOutcome.Success)
        {
            if (message is null)
            {
                DocumentSessionHost.ReplyWithoutMessage(request, context, code); // 下标越界：原版无消息
                return true;
            }

            DocumentSessionHost.Reply(request, context, code, message);
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            w.WriteString("outputPath", full);
            w.WriteEndObject();
        });
        return true;
    }
}
