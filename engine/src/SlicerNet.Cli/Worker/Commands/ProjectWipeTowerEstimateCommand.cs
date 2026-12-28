using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-wipe-tower-estimate</c>（W-131，D-TWC-010）：工程一块盘的擦料塔占位。载荷同 <c>project-scene-validation</c>（绑定 + <c>plateEntityId</c>），另收可选
/// <c>x</c>、<c>y</c>（数，盘内坐标）与 <c>optimalSpacing</c>（数，0–1000 mm：另求自动摆塔的位置，应答多 <c>optimal</c>；D-TWC-011）。按切片的写法派生该盘（塔位向量收窄为本盘一项，D-TWC-009）、平移到原点 0，再照 <c>wipe-tower-estimate</c> 求；
/// 应答同 <c>wipe-tower-estimate</c>，<c>plate</c> 为该盘的文件序号（工程塔位向量的下标）。该盘没有实例时 <c>{visible:false, reason:"emptyPlate"}</c>。只读。
/// 照官方 2.4.1 <c>GLCanvas3D::reload_scene</c> 逐盘画塔（原版不分模型与工程）。
/// </summary>
internal sealed class ProjectWipeTowerEstimateCommand : IWorkerCommand
{
    public const string Command = "project-wipe-tower-estimate";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "prime tower placeholder of a plate of a SliceCore project authority (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectWipeTowerEstimateCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context) is not { } plate)
        {
            return true;
        }

        double? x = null, y = null;
        foreach (string key in (ReadOnlySpan<string>)["x", "y"])
        {
            if (!request.Payload.TryGetProperty(key, out JsonElement e) || e.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out double v) || !double.IsFinite(v) || Math.Abs(v) > 1e6)
            {
                ProjectCommandSupport.Reply(request, context, "InvalidArgument", "x and y must be finite numbers (mm).");
                return true;
            }

            if (key == "x")
            {
                x = v;
            }
            else
            {
                y = v;
            }
        }

        double? optimalSpacing = null;
        if (request.Payload.TryGetProperty("optimalSpacing", out JsonElement spacing) && spacing.ValueKind != JsonValueKind.Null)
        {
            if (!WipeTowerEstimate.IsOptimalSpacing(spacing))
            {
                ProjectCommandSupport.Reply(request, context, "InvalidArgument", "optimalSpacing must be a number from 0 to 1000 (mm).");
                return true;
            }

            optimalSpacing = spacing.GetDouble();
        }

        DocumentState current = authority.Session.Current;
        foreach (DocumentPlate p in current.Plates)
        {
            if (p.EntityId == plate && (p.Members ?? []).IsEmpty)
            {
                ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null, w => WipeTowerEstimate.Write(w, new WipeTowerPlacement { Visible = false, Reason = "emptyPlate" }));
                return true;
            }
        }

        if (ProjectCommandSupport.Derive(request, context, authority, plate, out ProjectPlatePlan? plan) is not { } derived)
        {
            return true;
        }

        WipeTowerPlacement placement;
        try
        {
            placement = WipeTowerEstimate.Estimate(ProjectLoad.ValidationView(derived, plan!), derived.Config, x, y, plate: 0, vectorIndex: plan!.FileIndex, optimalSpacing: optimalSpacing);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException)
        {
            ProjectCommandSupport.Reply(request, context, "InternalError", "The prime tower could not be estimated.");
            return true;
        }

        ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null, w => WipeTowerEstimate.Write(w, placement));
        return true;
    }
}
