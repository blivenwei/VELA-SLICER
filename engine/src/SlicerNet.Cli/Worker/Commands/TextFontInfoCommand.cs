using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>text-font-info</c>（本库新增只读命令，D-TXT-002）：<c>{fontPath, fontIndex, size}</c> → <c>{ascent, descent, linegap, unitsPerEm, lineHeightMm}</c>，
/// 面板的加粗程度与行距范围用。无状态。
/// </summary>
internal sealed class TextFontInfoCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        new(BambuTextEdit.FontInfoCommand, CommandHandling.Self, "font metrics for the text tool panel (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new TextFontInfoCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!BambuTextEdit.FontInfo(request.Payload, out var info, out string? error))
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", error));
            return true;
        }

        context.Reply(WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
        {
            w.WriteStartObject();
            w.WriteNumber("ascent", info.Ascent);
            w.WriteNumber("descent", info.Descent);
            w.WriteNumber("linegap", info.Linegap);
            w.WriteNumber("unitsPerEm", info.UnitsPerEm);
            w.WriteNumber("lineHeightMm", info.LineHeightMm);
            w.WriteEndObject();
        }));
        return true;
    }
}
