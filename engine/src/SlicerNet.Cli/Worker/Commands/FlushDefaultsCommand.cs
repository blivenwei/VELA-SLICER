using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Config;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>flush-defaults</c>：冲刷量对话框的默认矩阵与上下限。无状态：不读也不改会话；数据集取自 <c>&lt;resources&gt;/flush</c>。原版的失败一律无 message，这里给固定英文文本。
/// </summary>
internal sealed class FlushDefaultsCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } = new("flush-defaults", CommandHandling.Self, "flushing-volume defaults from slot colours and <resources>/flush datasets");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new FlushDefaultsCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!request.HasPayload("configuration", out JsonElement configuration) || configuration.ValueKind != JsonValueKind.Object)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "flush-defaults needs a configuration object."));
            return true;
        }

        var values = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (JsonProperty p in configuration.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String)
            {
                context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", null)); // 原版同上，无消息
                return true;
            }

            values[p.Name] = p.Value.GetString()!;
        }

        if (context.ResourcesRoot is not { } root)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", PresetCommandSupport.NoResources));
            return true;
        }

        string flushDir = Path.Combine(root, "flush");
        PresetCommandSupport.RunAndReply(request, context, () =>
        {
            FlushDefaultsResult r;
            try
            {
                r = FlushVolumes.Defaults(values, flushDir);
            }
            catch (FlushDefaultsException e)
            {
                // 原版 orca_calc_flush_defaults_json 是无上下文的函数，失败只回错误码，消息为 null。
                return WorkerFrames.Response(request.RequestId, "result", e.InvalidArgument ? "InvalidArgument" : "ConfigurationInvalid", null);
            }

            return WorkerFrames.Response(request.RequestId, "result", "Success", data: w => Write(w, r));
        });
        return true;
    }

    private static void Write(Utf8JsonWriter w, FlushDefaultsResult r)
    {
        w.WriteStartObject();
        w.WriteNumber("schemaVersion", 1);
        w.WriteNumber("heads", r.Heads);
        w.WriteNumber("filaments", r.Filaments);
        w.WritePropertyName("physicalSlots");
        w.WriteStartArray();
        foreach (int s in r.PhysicalSlots)
        {
            w.WriteNumberValue(s);
        }

        w.WriteEndArray();
        w.WritePropertyName("defaultMatrices");
        w.WriteStartArray();
        foreach (double[] m in r.DefaultMatrices)
        {
            w.WriteStartArray();
            foreach (double v in m)
            {
                w.WriteNumberValue(v);
            }

            w.WriteEndArray();
        }

        w.WriteEndArray();
        w.WritePropertyName("minFlushVolumes");
        w.WriteStartArray();
        foreach (int v in r.MinFlushVolumes)
        {
            w.WriteNumberValue(v);
        }

        w.WriteEndArray();
        w.WriteNumber("maxFlushVolume", FlushDefaultsResult.MaxFlushVolume);
        w.WriteNumber("minMultiplier", 0);
        w.WriteNumber("maxMultiplier", 3);
        w.WriteEndObject();
    }
}
