using Vela.Application;
using Vela.Application.Startup;
using Vela.Contracts;

namespace Vela.Desktop.Startup;

/// <summary>
/// Program.Main's data root steps: fix the root, check that it can be written (a popup and exit when not), warn when the program
/// runs from the temporary folder, and, once the single-instance lease is held, the one-time migration, the start-up cleanup of
/// AppTemp and the protocol registration.
/// </summary>
internal static class DataRootStartup
{
    internal static bool Prepare(string? dataDirectory)
    {
        DataRoot.Initialize(dataDirectory);
        var root = DataRoot.Root;
        var writable = DataRootCheck.EnsureWritable(root);
        if (!writable.IsSuccess)
        {
            System.Diagnostics.Trace.WriteLine("startup: data root not writable: " + writable.ErrorCode + " " + writable.Message);
            Console.Error.WriteLine(writable.ErrorCode + ": " + writable.Message);
            var text = StartupText.Format(StartupDialogs.NotWritableText, root) + "\n\n" + StartupText.Get(StartupDialogs.NotWritableHelp)
                + "\n\n" + StartupText.Get(StartupDialogs.OpenFolderQuestion);
            if (StartupDialogs.AskErrorYesNo(ProductBrand.DisplayName + " - " + StartupText.Get(StartupDialogs.NotWritableTitle), text)) OpenFolder(root);
            return false;
        }
        // Only when the data would go with the folder (data_dir beside the program); the per-user folder outlives it.
        if (DataRootCheck.RunsFromTemporaryFolder(AppContext.BaseDirectory) && DataRootCheck.IsBelow(root, AppContext.BaseDirectory))
        {
            var text = StartupText.Format(StartupDialogs.TemporaryText, AppContext.BaseDirectory) + "\n\n" + StartupText.Get(StartupDialogs.ContinueQuestion);
            if (!StartupDialogs.AskYesNo(ProductBrand.DisplayName + " - " + StartupText.Get(StartupDialogs.TemporaryTitle), text, warning: true)) return false;
        }
        return true;
    }

    /// <summary>Run inside the options factory (the lease is held, logs and Worker not started): only for the per-user folder (not
    /// --datadir, VELA_DATA_DIR, a portable data_dir / user-data folder or the source tree).</summary>
    internal static void MigrateIfNeeded()
    {
        var current = DataRoot.Current;
        if (current.Source != DataRootSource.Platform || DataRoot.LegacyRoot is not { } old) return;
        var title = ProductBrand.DisplayName + " - " + StartupText.Get(StartupDialogs.MigrationTitle);
        switch (DataMigration.Check(current.Root, old))
        {
            case DataMigrationNeed.Nothing: return;
            case DataMigrationNeed.OldVersionRunning:
                StartupDialogs.Info(title, StartupText.Format(StartupDialogs.MigrationOldRunning, old));
                return;
        }
        if (!StartupDialogs.AskYesNo(title, StartupText.Format(StartupDialogs.MigrationText, old, current.Root) + "\n\n" + StartupText.Get(StartupDialogs.MigrationChoice)))
        {
            var declined = DataMigration.WriteState(current.Root, old, DataMigrationState.Declined);
            if (!declined.IsSuccess) System.Diagnostics.Trace.WriteLine("migration: " + declined.ErrorCode + " " + declined.Message);
            return;
        }
        var copied = StartupDialogs.RunWithProgress(StartupText.Get(StartupDialogs.MigrationProgress),
            (progress, ct) => DataMigration.Copy(current.Root, old, progress, ct));
        if (!copied.IsSuccess)
        {
            System.Diagnostics.Trace.WriteLine("migration: " + copied.ErrorCode + " " + copied.Message);
            Console.Error.WriteLine("migration: " + copied.ErrorCode + ": " + copied.Message);
            // Logged once the log starts (AppLog is initialized after this step).
            PendingLog = "migration not done: " + copied.ErrorCode + " " + copied.Message;
            if (copied.ErrorCode != ErrorCode.Cancelled) StartupDialogs.Error(title, StartupText.Format(StartupDialogs.MigrationFailed, (int)copied.ErrorCode));
        }
        else PendingLog = "migrated old data from " + old;
    }

    internal static string? PendingLog { get; private set; }

    internal static void StartTemporaryCleanup() => _ = Task.Run(() =>
    {
        try
        {
            var report = AppTemp.CleanupStale();
            Vela.Application.Diagnostics.AppLog.Info("temp", "cleanup: removed " + report.RemovedRuns + ", kept " + report.KeptRuns + (report.Skipped ? " (skipped)" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("temp", "cleanup failed: " + ex.Message); }
    });

    /// <summary>The protocol switch's names are registered automatically only for a root from the platform rule; the retired
    /// protocol a previous build wrote is taken back first.</summary>
    internal static void RegisterProtocol()
    {
        if (!OperatingSystem.IsWindows() || DataRoot.Source is not (DataRootSource.Platform or DataRootSource.Portable)) return;
        try
        {
            var settings = Shell.ShellSettings.ForCurrentUser();
            var retired = settings.RemoveRetiredProtocol();
            if (!retired.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("shell", "retired protocol removal: " + retired.ErrorCode + " " + retired.Message);
            var applied = settings.ApplyAtStartup(other => StartupDialogs.AskYesNo(ProductBrand.DisplayName + " - " + StartupText.Get(StartupDialogs.ProtocolTitle),
                StartupText.Format(StartupDialogs.ProtocolQuestion, other)));
            if (!applied.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("shell", "protocol registration: " + applied.ErrorCode + " " + applied.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { Vela.Application.Diagnostics.AppLog.Warning("shell", "protocol registration: " + ex.Message); }
    }

    internal static void OpenFolder(string folder)
    {
        try
        {
            var target = Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder) ?? folder;
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { target }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { System.Diagnostics.Trace.WriteLine("open folder: " + ex.Message); }
    }
}
