using System;
using System.IO;
using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>text-model</c>（本库新增命令，D-TXT-002）：把只含文字的对象写成一个 3MF（<see cref="BambuTextEdit.WriteModel"/>），应用把它追加为新对象后用 <c>text-edit</c> 的 attach 挂上文字信息。
/// 无状态：模型模式、工程模式都可用；同步应答 result，data 为空。
/// </summary>
internal sealed class TextModelCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        new(BambuTextEdit.ModelCommand, CommandHandling.Self, "writes a standalone text object (Bambu text tool) as a single-object 3MF");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new TextModelCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        string? error;
        try
        {
            error = BambuTextEdit.WriteModel(request.Payload);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "IoError", "text-model could not write the output: " + e.Message));
            return true;
        }

        context.Reply(error is null
            ? WorkerFrames.Response(request.RequestId, "result", "Success")
            : WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", error));
        return true;
    }
}
