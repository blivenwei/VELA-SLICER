using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Config;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>tco-switches</c>：独立运行时由我方回 U1-TCO 开关目录〔照 RC2 Worker WorkerHost.TcoJob.cs；Core tco_abi.cpp〕。有原版时照旧转发（作业在途时的 Busy 规则见 FrontWorker）。
/// data 为 <c>{switches: [...]}</c>，每项键按字母序（原版 nlohmann dump）：<c>category</c>、<c>default</c>、<c>key</c>、<c>stage</c>、<c>type</c>，次序同
/// Core 目录（<see cref="U1tcoSwitches"/>）。
/// </summary>
internal sealed class TcoSwitchesCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } = new("tco-switches", CommandHandling.Forwarded, "U1-TCO switch catalogue from the reference worker",
        (CommandHandling.Self, "U1-TCO switch catalogue (U1-TCO Core switches)"));

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new TcoSwitchesCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (request.Payload.ValueKind != JsonValueKind.Object || request.Payload.EnumerateObject().MoveNext())
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "tco-switches takes an empty payload."));
            return true;
        }

        context.Reply(WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("switches");
            foreach (U1tcoSwitches.Switch sw in U1tcoSwitches.All)
            {
                w.WriteStartObject();
                w.WriteString("category", sw.Category.ToString());
                w.WriteString("default", sw.Default);
                w.WriteString("key", sw.Key);
                if (sw.NewProjectDefault is { } projectDefault)
                {
                    w.WriteString("newProjectDefault", projectDefault); // 只在与类别规则不同时写
                }

                w.WriteString("stage", sw.Stage);
                w.WriteString("type", sw.Type);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }));
        return true;
    }
}
