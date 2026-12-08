using System;
using System.IO;
using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>primitive-model</c>（本库新增命令）：把一个基本体写成只含一个对象的 3MF（<see cref="PrimitiveModel"/>），应用再把它追加为新对象。无状态：不读也不改会话，模型模式、工程模式都可用；同步应答 result，data 为空。
/// </summary>
internal sealed class PrimitiveModelCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        new(PrimitiveModel.Command, CommandHandling.Self, "writes one primitive (Cube, Cylinder, Sphere, Cone, Disc, Torus) as a single-object 3MF");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new PrimitiveModelCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (PrimitiveModel.Parse(request.Payload, out string? error) is not { } p)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", error));
            return true;
        }

        try
        {
            PrimitiveModel.Write(p.Shape, p.Side, p.Name, p.Output);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "IoError", "primitive-model could not write the output: " + e.Message));
            return true;
        }

        context.Reply(WorkerFrames.Response(request.RequestId, "result", "Success"));
        return true;
    }
}
