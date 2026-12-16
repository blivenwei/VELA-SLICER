using System.Globalization;
using Vela.Application;
using Vela.Update;
namespace Vela.Desktop.Updates;

/// <summary>The update's steps in Program.Main (D-PKG-003 4): the probe the updater runs on a freshly applied version, the recovery of an
/// interrupted update, the start watch after an update applied while the app was closed, and the hand-over to the updater at exit.</summary>
internal static class UpdateStartup
{
    /// <summary><c>Vela.Desktop.exe --update-probe</c>: loads the program's assemblies and prints the version (no window, no data folder).
    /// The updater runs it after replacing the files; a damaged or missing assembly fails it, and the update is rolled back at once.</summary>
    internal const string ProbeArgument = "--update-probe";
    internal const string WatchedVariable = "VELA_UPDATE_WATCHED";

    internal static int Probe()
    {
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<System.Reflection.Assembly>();
            queue.Enqueue(typeof(UpdateStartup).Assembly);
            while (queue.Count > 0)
            {
                var assembly = queue.Dequeue();
                foreach (var reference in assembly.GetReferencedAssemblies())
                {
                    if (!seen.Add(reference.FullName)) continue;
                    var loaded = System.Reflection.Assembly.Load(reference);
                    // The framework's own assemblies are loaded, not walked (they are checked as files by the manifest's SHA-256).
                    var name = reference.Name ?? "";
                    if (!name.StartsWith("System", StringComparison.Ordinal) && !name.StartsWith("Microsoft.", StringComparison.Ordinal)
                        && name is not ("mscorlib" or "netstandard")) queue.Enqueue(loaded);
                }
            }
            // The types the start-up needs first, so a broken one fails here rather than in front of the user.
            _ = typeof(App).TypeHandle; _ = typeof(DesktopUiHost).TypeHandle; _ = typeof(MainWindow).TypeHandle;
            Console.Out.WriteLine(ProductRelease.AssemblyVersion);
            return 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException or IOException)
        {
            Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            return 3;
        }
    }

    /// <summary>How the updater starts the app again: the data folder given on the command line and safe mode, as "Restart now" does.</summary>
    internal static IReadOnlyList<string> RelaunchArguments()
    {
        var args = new List<string>();
        if (Program.NoPlugins) args.Add(Plugins.PluginHost.NoPluginsArgument);
        if (DataRoot.Source == DataRootSource.CommandLine) { args.Add(Vela.Application.Startup.StartupArguments.DataDirArgument); args.Add(DataRoot.Root); }
        return args;
    }

    /// <summary>The language for the updater's messages: the stored one, else Windows'.</summary>
    internal static string Language()
    {
        try
        {
            if (new Vela.Localization.LanguagePreferenceStore(Path.Combine(DataRoot.Root, "preferences.json")).Load() is { Length: > 0 } stored) return stored;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return CultureInfo.CurrentUICulture.Name.Replace('-', '_');
    }

    /// <summary>
    /// Right after the data folder is known, before the window: an interrupted update starts the updater's recovery and this run ends (true);
    /// a version applied while the app was closed and not yet confirmed starts the updater's watch over this run (the updater watches by
    /// itself when it started the app). Released packages only.
    /// </summary>
    internal static bool AtProcessStart()
    {
        if (!OperatingSystem.IsWindows()) return false;
        Watched = Environment.GetEnvironmentVariable(WatchedVariable) == "1";
        Environment.SetEnvironmentVariable(WatchedVariable, null);   // not passed on to programs this run starts
        try
        {
            var service = AppUpdateService.Current;
            // Before the installed-manifest test: an update cut off half way may have moved that file into the backup.
            if (service.Interrupted && !service.RecoveryTriedRecently())
            {
                Vela.Application.Diagnostics.AppLog.Warning("update", "an interrupted update was found: the updater puts the previous version back");
                return service.LaunchRecovery(Environment.ProcessId, RelaunchArguments(), Language());
            }
            if (service.Installed is not null) _ = Task.Run(AppUpdateService.CleanTemporaryCopies);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { System.Diagnostics.Trace.WriteLine("update start check: " + ex.Message); }
        return false;
    }

    private static bool Watched;

    /// <summary>In the elected primary only (a run that hands its files to the running app never starts a watch): a version applied while the
    /// app was closed and not yet confirmed starts the updater's watch over this run and waits until it holds the process (the updater
    /// watches by itself when it started the app).</summary>
    internal static void AfterElection()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var service = AppUpdateService.Current;
            if (!Watched && service.Installed is not null && service.AwaitingConfirmation)
            {
                // A file of an earlier run with the same process id is removed first, so only this watch can answer.
                var handshake = Path.Combine(service.StateFolder, "watching-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                try { File.Delete(handshake); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (service.LaunchWatcher(Environment.ProcessId, RelaunchArguments(), Language()))
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (!File.Exists(handshake) && clock.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(50);
                    if (!File.Exists(handshake)) Vela.Application.Diagnostics.AppLog.Warning("update", "the start watch did not answer within 30 s");
                    try { File.Delete(handshake); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { System.Diagnostics.Trace.WriteLine("update watch: " + ex.Message); }
#if VELA_UPDATE_TEST_HOOKS
        // Test builds only: a release carrying this file stands for a new version that passes the probe but fails to start.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "update-test-crash-on-start.txt"))) Environment.Exit(3);
#endif
    }

    /// <summary>At exit, after "Restart and update" or "Update when I close": starts the updater.</summary>
    internal static void HandOver(PendingUpdate pending)
    {
        try { AppUpdateService.Current.LaunchUpdater(pending, Environment.ProcessId, RelaunchArguments(), Language()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.WriteLine("updater not started: " + ex.Message); }
    }
}
