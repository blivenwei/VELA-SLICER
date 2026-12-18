using System.Diagnostics;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The prime tower placeholder of the Prepare view: read it, and drop it somewhere as a drag does.</summary>
internal static class TowerCommands
{
    [CliCommand("ui", Name = "tower", Description = "The prime tower placeholder shown in the Prepare view: corner (with a drag not yet applied), configured corner, whether a move is still being applied; towers: every plate's placeholder (plate 1-based, world x / y, plate_x / plate_y on the plate).", Tags = ["read"])]
    private static Task<CliReply> Tower(CliContext c)
    {
        var (window, error) = c.Workspace();
        return Task.FromResult(error ?? CliContext.Ok(window!.CliTower()));
    }

    [CliCommand("ui", Name = "tower_move", Description = "Test only: drop the prime tower placeholder with its corner at --x, --y like the end of a "
        + "left-button drag. Refused where the drag is refused. --wait: reply when the moves dropped so far are applied. Refused on the owner's "
        + "instance unless --allow-owner-instance.", Tags = ["test", "mutating"])]
    [CliArg("x", "Corner X on the plate (mm).", Required = true)]
    [CliArg("y", "Corner Y on the plate (mm).", Required = true)]
    [CliArg("plate", "Plate (1-based) whose tower is dropped; default the current tower. --x / --y are world coordinates.")]
    [CliArg("wait", "Wait until the move is applied.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> TowerMove(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.tower_move runs on isolated instances only (or give --allow-owner-instance).");
        if (CliContext.OpenDialog() is { } dialog)
            return CliContext.Refused(ErrorCode.Busy, "blocked_by_dialog", "A dialog is open: " + CliContext.DialogName(dialog) + ".");
        var x = c.Number("x"); var y = c.Number("y"); var plate = c.Int("plate");
        if (!x.IsSuccess || !y.IsSuccess || !plate.IsSuccess) return CliContext.Usage((x.Message ?? y.Message ?? plate.Message)!);
        var start = Stopwatch.GetTimestamp();
        var (done, result) = window!.CliDropTower(x.Value!.Value, y.Value!.Value, plate.Value);
        if (!result.IsSuccess) return CliContext.Refused(result.ErrorCode, "move_unavailable", result.Message ?? result.ErrorCode.ToString());
        var dropped = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (c.Flag("wait") && done is not null) { await done; if (window.WipeTowerRefresh is { } refresh) await refresh; }
        var reply = window.CliTower();
        reply["drop_ms"] = Math.Round(dropped, 1);
        reply["elapsed_ms"] = Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1);
        return CliContext.Ok(reply);
    }
}
