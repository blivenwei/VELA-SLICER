using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>decal-outline</c>（本库新增只读命令）：<c>{source, groups?, params?, placement?}</c> → <c>{bounds, groups:[{polygons:[{contour, holes}]}]}</c>，
/// 按 <c>decal-edit</c> 的同一解码与文字编译，给出派生所用的同一份二维结果。不读也不改会话状态、不加修订号、不释放留存作业：
/// 模型模式与工程模式同一条命令，文档会话或工程的长操作进行中照常应答，不回 Busy。编译在后台做，读循环不被占住。
/// </summary>
internal sealed class DecalOutlineCommand : IWorkerCommand
{
    private const string Command = "decal-outline";

    private const string Note = "decal outline: the 2D result a decal source compiles to (read-only, no session state)";

    public WorkerCommandCapability Capability { get; } = new(Command, CommandHandling.Self, Note, (CommandHandling.Self, Note));

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new DecalOutlineCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        JsonElement payload = request.Payload.Clone();
        DocumentSessionHost.Track(Task.Run(() => Answer(request, payload, context)));
        return true;
    }

    private static void Answer(WorkerRequest request, JsonElement payload, WorkerCommandContext context)
    {
        byte[]? data;
        string code;
        string? error;
        try
        {
            data = DecalEdit.Outline(payload, out code, out error);
        }
        catch (System.Exception e)
        {
            // 编译里漏出的意外异常：照派生失败同码回帧（G7），不让请求没有结局。
            (data, code, error) = (null, SlicerNet.Core.MemoryCheck.Code(e, "ImportFailed"), SlicerNet.Core.MemoryCheck.Text(e, e.Message));
        }

        if (data is null)
        {
            DocumentSessionHost.Reply(request, context, code, error);
            return;
        }

        string frame = WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, w => w.WriteRawValue(data, skipInputValidation: true));
        context.Reply(frame.Length > PresetCommandSupport.FrameBudget
            ? WorkerFrames.Response(request.RequestId, "result", "Unsupported", "Response exceeds control frame budget.")
            : frame);
    }
}
