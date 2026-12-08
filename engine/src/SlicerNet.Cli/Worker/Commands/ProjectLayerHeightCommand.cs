using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>layer-height-project</c>：工程里一个对象（须单实例）的自适应可变层高曲线（或清除），对象 ID 取自摘要。照应用 Worker〔WorkerHost.LayerHeightTools.cs〕与原生〔RC2 project_layer_tools.inc〕：
/// 恰好七个字段，字段 / 对象 ID / 选项 / 绑定形状不合时 message 为 null；编辑见 <see cref="ProjectGeomEdit.LayerHeight"/>。内联。
/// </summary>
internal sealed class ProjectLayerHeightCommand : IWorkerCommand
{
    private const string Command = "layer-height-project";

    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "objectId", "options"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "sets an object's adaptive variable layer height in a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectLayerHeightCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Inline(request, context, () => Handle(request));
        return true;
    }

    private static string Handle(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", null);
        }

        if (ProjectContract.LayerHeightInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryUInt64(payload, "objectId", out ulong objectId, out typeError))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        JsonElement options = ProjectGeomEditSupport.Element(payload, "options");
        if (objectId == 0 || !ValidOptions(options, out double quality, out int smoothing, out bool reset) || !b.Valid)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", null);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project authority revision conflict.");
        }

        return ProjectGeomEditSupport.Release(request, Command)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict",
                (state, facts) => ProjectGeomEdit.LayerHeight(state, facts, objectId, quality, smoothing, reset));
    }

    /// <summary>照原版 ValidLayerOptions：恰为 quality（0..1 的有限数）、smoothing（0..10 的 int）、reset（布尔）。</summary>
    private static bool ValidOptions(JsonElement options, out double quality, out int smoothing, out bool reset)
    {
        quality = 0;
        smoothing = 0;
        reset = false;
        if (!ProjectGeomEditSupport.ExactFields(options, ["quality", "smoothing", "reset"])
            || options.GetProperty("quality") is not { ValueKind: JsonValueKind.Number } q || !q.TryGetDouble(out quality) || !double.IsFinite(quality)
            || quality is < 0 or > 1
            || options.GetProperty("smoothing") is not { ValueKind: JsonValueKind.Number } s || !s.TryGetInt32(out smoothing) || smoothing is < 0 or > 10
            || options.GetProperty("reset").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        reset = options.GetProperty("reset").ValueKind == JsonValueKind.True;
        return true;
    }
}
