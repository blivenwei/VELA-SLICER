using System.Text.Json.Nodes;
using Vela.Contracts;
using Vela.Desktop.Updates;
using Vela.Update;
namespace Vela.Desktop.Cli;

/// <summary>Group update (D-PKG-003): the same steps as the update dialog, for scripts and end-to-end tests: check, prepare (what would be
/// downloaded), download, install ("Restart and update" / "Update when I close").</summary>
internal static class UpdateCommands
{
    [CliCommand("update", Description = "This copy's version, whether it can be updated in place (installed release, writable folder), a "
        + "downloaded update and an install planned for the exit.", Tags = ["read"])]
    private static Task<CliReply> Status(CliContext c)
    {
        var s = AppUpdateService.Current;
        return Task.FromResult(CliContext.Ok(new JsonObject
        {
            ["current"] = s.CurrentVersion.ToString(),
            ["installed_release"] = s.Installed is not null,
            ["program"] = s.ProgramFolderPath,
            ["program_writable"] = s.ProgramWritable,
            ["state"] = s.StateFolder,
            ["staged"] = s.Staged()?.ToString(),
            ["pending"] = AppUpdateService.PendingApply is { } p ? p.Version + (p.Relaunch ? " restart" : " on-close") : null,
            ["feed"] = s.Endpoints.LatestApi,
            ["trusted_keys"] = UpdateKeys.Trusted.Count,
        }));
    }

    [CliCommand("update", Description = "Read the latest release like \"Check for updates\" (with --manual) or the automatic check.", Tags = ["read", "network"])]
    [CliArg("manual", "As \"Check for updates\": a skipped version is still reported.", Flag = true)]
    private static async Task<CliReply> Check(CliContext c)
    {
        var result = await AppUpdateService.Current.CheckAsync(c.Flag("manual"), CancellationToken.None);
        return CliContext.Ok(new JsonObject
        {
            ["result"] = result.Kind.ToString(), ["version"] = result.Release?.Version.ToString(), ["current"] = AppUpdateService.Current.CurrentVersion.ToString(),
            ["problem"] = result.Problem.ToString(), ["status"] = result.Status, ["page"] = result.Release?.PageUrl,
        });
    }

    [CliCommand("update", Description = "Check, then work out how the latest release installs: in place (files to download, bytes) or only "
        + "from the release page (and why).", Tags = ["read", "network"])]
    private static async Task<CliReply> Prepare(CliContext c)
    {
        var (offer, failure) = await OfferAsync();
        if (offer is null) return failure!;
        return CliContext.Ok(Describe(offer));
    }

    [CliCommand("update", Description = "Download the latest release's changed files into the update folder (waits until done). Test only: "
        + "isolated instances.", Tags = ["test", "mutating", "network"])]
    private static async Task<CliReply> Download(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance) return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "update.download runs on isolated instances only.");
        var (offer, failure) = await OfferAsync();
        if (offer is null) return failure!;
        if (offer.Kind != OfferKind.Files) return CliContext.Refused(ErrorCode.Unsupported, "page_only", "This release can only be downloaded from its page: " + offer.Reason, Describe(offer));
        var result = await UpdateCoordinator.StartDownload(offer);
        return result.Success ? CliContext.Ok(Describe(offer))
            : CliContext.Failed(ErrorCode.InternalError, result.Problem.ToString().ToLowerInvariant(), "Download failed: " + result.Problem + " " + result.Detail);
    }

    [CliCommand("update", Description = "Install the downloaded update: --restart closes the app like \"Restart and update\" (the updater "
        + "applies it and starts the new version), --on-close like \"Update when I close\". Test only: isolated instances.", Tags = ["test", "destructive"])]
    [CliArg("restart", "Close now and start the new version.", Flag = true)]
    [CliArg("on_close", "Install when the app is closed.", Flag = true)]
    private static async Task<CliReply> Install(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance) return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "update.install runs on isolated instances only.");
        if (AppUpdateService.Current.Staged() is not { } staged) return CliContext.Refused(ErrorCode.InvalidArgument, "nothing_staged", "No downloaded update.");
        if (c.Flag("restart") == c.Flag("on_close")) return CliContext.Usage("Give exactly one of --restart and --on-close.");
        if (c.Flag("on_close")) { UpdateCoordinator.UpdateOnClose(staged); return CliContext.Ok(new JsonObject { ["version"] = staged.ToString(), ["when"] = "on-close" }); }
        if (CliContext.OpenDialog() is { } dialog) return CliContext.Refused(ErrorCode.Busy, "blocked_by_dialog", "A dialog is open: " + CliContext.DialogName(dialog) + ".");
        if (c.Host.Windows.FirstOrDefault(w => w.CliEditor.Document.SaveState.IsDirty) is { } dirty)
            return CliContext.Refused(ErrorCode.Busy, "needs_answer", "Session " + dirty.WorkspaceSessionId + " has unsaved changes.");
        // Answer first: the shutdown waits for the command's reply.
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = UpdateCoordinator.RestartAndUpdateAsync(staged), Avalonia.Threading.DispatcherPriority.Background);
        return CliContext.Ok(new JsonObject { ["version"] = staged.ToString(), ["when"] = "restart" });
    }

    private static async Task<(UpdateOffer?, CliReply?)> OfferAsync()
    {
        var check = await AppUpdateService.Current.CheckAsync(manual: true, CancellationToken.None);
        if (check.Kind == CheckKind.Failed) return (null, CliContext.Failed(ErrorCode.InternalError, "check_failed", "Check failed: " + check.Problem + " " + check.Status + " " + check.Detail));
        if (check.Release is not { } release || check.Kind != CheckKind.Available)
            return (null, CliContext.Refused(ErrorCode.InvalidArgument, "up_to_date", "No newer release.", new JsonObject { ["current"] = AppUpdateService.Current.CurrentVersion.ToString() }));
        return (await UpdateCoordinator.PrepareAsync(release), null);
    }

    private static JsonObject Describe(UpdateOffer offer) => new()
    {
        ["version"] = offer.Release.Version.ToString(), ["kind"] = offer.Kind.ToString(), ["reason"] = offer.Reason.ToString(), ["detail"] = offer.Detail,
        ["write_files"] = offer.Plan?.Write.Count, ["delete_files"] = offer.Plan?.Delete.Count, ["blobs"] = offer.Plan?.Blobs.Count,
        ["download_bytes"] = offer.DownloadBytes, ["whole_package"] = offer.WholePackage, ["already_staged"] = offer.AlreadyStaged,
        ["requests"] = offer.Groups?.Count,
    };
}
