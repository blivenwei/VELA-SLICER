using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>wipe-tower-estimate</c>：Prepare 视图的擦料塔占位；只读，<c>configuration</c> 只叠在副本上，不发布、不释放作业。
/// 载荷只收可选的 <c>x</c>、<c>y</c>（数，盘内坐标）、<c>plate</c>（非负整数，模型模式盘号，缺省 0；D-TWC-010）、<c>configuration</c>（对象）、<c>sliced</c>（布尔）、
/// <c>optimalSpacing</c>（数，0–1000 mm：另求自动摆塔的位置，应答多 <c>optimal</c>；D-TWC-011）。
/// <c>sliced: true</c> 的真实塔（<c>real</c>、<c>realMesh</c>、<c>realMin</c>、<c>realMax</c>）要保留已完成擦料塔的会话切片作业；
/// 现在的会话尚不保留切片作业，故恒不附（应用此时照画估算体）。
/// </summary>
internal sealed class WipeTowerEstimateCommand : IWorkerCommand
{
    private const string FieldsMessage = "wipe-tower-estimate takes x, y, plate, configuration, sliced and optimalSpacing.";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("wipe-tower-estimate", CommandHandling.Self, "document session: prime tower placeholder from SliceCore's session (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new WipeTowerEstimateCommand());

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
        JsonElement? configuration = null;
        double? x = null, y = null, optimalSpacing = null;
        int plate = 0;
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in payload.EnumerateObject())
            {
                bool ok = p.Name switch
                {
                    "x" or "y" => p.Value.ValueKind == JsonValueKind.Number,
                    "plate" => p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int n) && n >= 0,
                    "configuration" => p.Value.ValueKind == JsonValueKind.Object,
                    "optimalSpacing" => WipeTowerEstimate.IsOptimalSpacing(p.Value),
                    "sliced" => p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    _ => false,
                };
                if (!ok)
                {
                    DocumentSessionHost.Reply(request, context, "InvalidArgument", FieldsMessage);
                    return true;
                }

                if (p.Name == "plate")
                {
                    plate = p.Value.GetInt32();
                }
                else if (p.Name == "configuration")
                {
                    configuration = p.Value;
                }
                else if (p.Name == "optimalSpacing")
                {
                    optimalSpacing = p.Value.GetDouble();
                }
                else if (p.Name is "x" or "y")
                {
                    if (!p.Value.TryGetDouble(out double v) || !double.IsFinite(v) || Math.Abs(v) > 1e6)
                    {
                        DocumentSessionHost.Reply(request, context, "InvalidArgument", "x and y must be finite numbers (mm).");
                        return true;
                    }

                    if (p.Name == "x")
                    {
                        x = v;
                    }
                    else
                    {
                        y = v;
                    }
                }
            }
        }
        else if (payload.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", FieldsMessage);
            return true;
        }

        DocumentState s = DocumentSessionHost.Session.Current;
        SessionConfig cfg = s.Config;
        if (configuration is JsonElement c)
        {
            ConfigPatchResult r = WipeTowerEstimate.Overlay(cfg, c);
            if (r.Config is null)
            {
                DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
                return true;
            }

            cfg = r.Config;
        }

        WipeTowerPlacement placement;
        try
        {
            placement = WipeTowerEstimate.Estimate(s, cfg, x, y, plate, optimalSpacing: optimalSpacing);
        }
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "plate")
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "Unknown plate.");
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException)
        {
            DocumentSessionHost.Reply(request, context, "InternalError", "The prime tower could not be estimated.");
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => WipeTowerEstimate.Write(w, placement));
        return true;
    }
}
