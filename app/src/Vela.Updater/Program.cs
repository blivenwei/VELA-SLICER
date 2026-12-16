using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Vela.Update;

namespace Vela.Updater;

/// <summary>
/// Vela.Updater.exe (D-PKG-003 4). The app runs a copy of it from the temporary folder:
/// <list type="bullet">
/// <item><c>apply</c>: after the app (<c>--wait-pid</c>) and every other program of the folder have exited, applies the staged release
/// (<see cref="UpdateApplier"/>); when the folder is not writable it runs itself once more elevated (UAC) for this step only. With
/// <c>--relaunch</c> it then starts the new version as the normal user and watches it.</item>
/// <item><c>watch</c>: waits until the app (<c>--pid</c>) confirms that its window is up; when it ends with an error first, rolls the update
/// back and starts the previous version.</item>
/// <item><c>rollback</c>, <c>recover</c>: undo the last update / an interrupted one.</item>
/// </list>
/// Common arguments: <c>--program &lt;folder&gt;</c>, <c>--state &lt;folder&gt;</c> (both from the app), <c>--lang</c>, <c>--relaunch-arg</c> (repeated).
/// Messages are plain message boxes in the app's language; VELA_UPDATER_QUIET=1 (tests) logs instead.
/// </summary>
internal static class Program
{
    internal const string WatchedVariable = "VELA_UPDATE_WATCHED";
    internal const string QuietVariable = "VELA_UPDATER_QUIET";
    private const int ErrorCancelled = 1223;

    private static Options options = new();
    private static StreamWriter? logFile;

    [STAThread]
    private static int Main(string[] args)
    {
        Options? parsed;
        try { parsed = Options.Parse(args); }
        catch (ArgumentException ex) { Show(Text.Usage + "\n\n" + ex.Message, error: true); return 2; }
        options = parsed;
        try
        {
            Directory.CreateDirectory(options.State);
            logFile = new StreamWriter(new FileStream(Path.Combine(options.State, UpdateLayout.LogFile), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Log("start: " + string.Join(' ', args.Select(Quote)) + (IsElevated() ? " (elevated)" : ""));
        try
        {
            return options.Mode switch
            {
                "apply" => RunApply(),
                "watch" => RunWatch(),
                "rollback" => RunRollback(),
                "recover" => RunRecover(),
                _ => 2,
            };
        }
        catch (Exception ex)
        {
            Log("unexpected: " + ex);
            Show(Text.Format(Text.Unexpected, ex.Message), error: true);
            return 1;
        }
        finally { logFile?.Dispose(); }
    }

    // ---- apply ----

    private static int RunApply()
    {
        var version = options.Version ?? throw new ArgumentException("--version missing");
        if (options.WaitPid is { } pid) WaitForExit(pid, TimeSpan.FromSeconds(60));
        if (!WaitForProgramProcesses()) return Finish(UpdateState.Outcome(UpdateOutcome.Cancelled, null, version, "programs still running"), relaunchOld: false);
        UpdateOutcome outcome;
        if (!options.Elevated && !ProgramFolder.IsWritable(options.Program))
        {
            Log("program folder not writable: asking for administrator rights");
            var code = RunElevated(["apply", "--version", version.ToString(), "--elevated"]);
            if (code == ErrorCancelled) outcome = UpdateState.Outcome(UpdateOutcome.Cancelled, null, version, "administrator rights declined");
            else outcome = ReadOutcome() ?? UpdateState.Outcome(UpdateOutcome.Failed, null, version, "the elevated updater ended with code " + code);
        }
        else
        {
            var staging = UpdateLayout.Staging(options.State, version);
            var result = Applier().Apply(staging, version);
            outcome = result.Success ? UpdateState.Outcome(UpdateOutcome.Updated, result.From, result.To, null)
                : UpdateState.Outcome(result.RolledBack ? UpdateOutcome.RolledBack : UpdateOutcome.Failed, result.From, result.To ?? version, result.Problem);
            if (result.Success) DeleteStaging(staging);
            UpdateState.WriteOutcome(options.State, outcome);
            // The elevated copy only replaces the files; the user's copy reads the outcome and starts the app.
            if (options.Elevated) return result.Success ? 0 : 1;
        }
        UpdateState.WriteOutcome(options.State, outcome);
        Log("apply outcome: " + outcome.Result + " " + outcome.Reason);
        if (outcome.Result == UpdateOutcome.Updated)
        {
            if (!options.Relaunch) return 0;
            var started = StartApp(watched: true);
            if (started is null) return RollBackAndRestart(version, "the new version could not be started");
            return Watch(started, version, TimeSpan.FromSeconds(options.TimeoutSeconds));
        }
        if (outcome.Result is UpdateOutcome.Failed or UpdateOutcome.RolledBack)
            Show(Text.Format(outcome.Result == UpdateOutcome.RolledBack ? Text.RolledBack : Text.Failed, outcome.Reason ?? "", outcome.From ?? ""), error: true);
        return Finish(outcome, relaunchOld: options.Relaunch);
    }

    private static int Finish(UpdateOutcome outcome, bool relaunchOld)
    {
        UpdateState.WriteOutcome(options.State, outcome);
        if (relaunchOld) StartApp(watched: true)?.Dispose();
        return outcome.Result == UpdateOutcome.Updated ? 0 : 1;
    }

    private static UpdateApplier Applier() => new(options.Program, UpdateKeys.Trusted, Log);

    private static void DeleteStaging(string staging)
    {
        try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("staging not deleted: " + ex.Message); }
    }

    private static UpdateOutcome? ReadOutcome()
    {
        var outcome = UpdateState.TakeOutcome(options.State);
        if (outcome is not null) UpdateState.WriteOutcome(options.State, outcome);
        return outcome;
    }

    // ---- watch ----

    private static int RunWatch()
    {
        var version = options.Version ?? throw new ArgumentException("--version missing");
        var pid = options.Pid ?? throw new ArgumentException("--pid missing");
        Process app;
        try { app = Process.GetProcessById(pid); _ = app.SafeHandle; }
        catch (ArgumentException)
        {
            // The app waits for the handshake below before it goes on, so this is only a run that ended at once: no decision.
            Log("watch: process " + pid + " is gone before the watch began; no decision");
            return 0;
        }
        // Handshake: the app goes on starting only once the watch holds its process (it could not miss a crash then).
        try { File.WriteAllText(WatchingFile(options.State, pid), Environment.ProcessId.ToString(CultureInfo.InvariantCulture)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("watch handshake not written: " + ex.Message); }
        return Watch(app, version, TimeSpan.FromSeconds(options.TimeoutSeconds));
    }

    /// <summary>Waits for the start confirmation of <paramref name="version"/>. The app ending with an error before it: roll back and start
    /// the previous version. Ending with code 0 (the user closed it during start-up) or still starting at the time limit: no decision (the
    /// next start watches again).</summary>
    private static int Watch(Process app, UpdateVersion version, TimeSpan limit)
    {
        using (app)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                if (UpdateState.IsConfirmed(options.State, version)) { Log("watch: " + version + " started"); return 0; }
                if (app.HasExited)
                {
                    if (UpdateState.IsConfirmed(options.State, version)) { Log("watch: " + version + " started"); return 0; }
                    var code = app.ExitCode;
                    if (code == 0) { Log("watch: closed with code 0 before its window was up; no decision"); return 0; }
                    Log("watch: " + version + " ended with code " + code + " before its window was up: rolling back");
                    return RollBackAndRestart(version, "the new version ended with code " + code + " while starting");
                }
                if (clock.Elapsed > limit) { Log("watch: no confirmation within " + limit.TotalSeconds + " s; no decision"); return 0; }
                Thread.Sleep(250);
            }
        }
    }

    internal static string WatchingFile(string state, int pid) => Path.Combine(state, "watching-" + pid.ToString(CultureInfo.InvariantCulture));

    private static int RollBackAndRestart(UpdateVersion failed, string reason)
    {
        if (!WaitForProgramProcesses())
        {
            // Programs of the folder still run (and hold files): rolling back now would mix versions. The next start watches again.
            UpdateState.WriteOutcome(options.State, UpdateState.Outcome(UpdateOutcome.Failed, null, failed, reason + "; not rolled back while programs of the folder still run"));
            return 1;
        }
        bool undone;
        if (!options.Elevated && !ProgramFolder.IsWritable(options.Program))
        {
            var code = RunElevated(["rollback", "--elevated", "--reason", reason]);
            undone = code == 0;
        }
        else undone = Applier().Rollback(reason);
        var from = ProgramFolder.Installed(options.Program)?.Version;
        var outcome = UpdateState.Outcome(undone ? UpdateOutcome.RolledBack : UpdateOutcome.Failed, from, failed, reason);
        UpdateState.WriteOutcome(options.State, outcome);
        if (!undone) { Show(Text.Format(Text.RollbackFailed, reason), error: true); return 1; }
        StartApp(watched: true)?.Dispose();
        return 1;
    }

    // ---- rollback / recover ----

    private static int RunRollback()
    {
        if (!options.Elevated && !WaitForProgramProcesses()) { Log("rollback: programs of the folder still run; nothing changed"); return 1; }
        if (!options.Elevated && !ProgramFolder.IsWritable(options.Program))
            return RunElevated(["rollback", "--elevated", "--reason", options.Reason ?? "requested"]) == 0 ? 0 : 1;
        return Applier().Rollback(options.Reason ?? "requested") ? 0 : 1;
    }

    private static int RunRecover()
    {
        if (options.WaitPid is { } pid) WaitForExit(pid, TimeSpan.FromSeconds(60));
        if (!WaitForProgramProcesses()) { Log("recover: programs of the folder still run; nothing changed"); return 1; }
        bool ok;
        if (!options.Elevated && !ProgramFolder.IsWritable(options.Program)) ok = RunElevated(["recover", "--elevated"]) == 0;
        else ok = Applier().Recover();
        if (options.Elevated) return ok ? 0 : 1;
        if (!ok) Show(Text.Format(Text.RollbackFailed, "interrupted update"), error: true);
        else UpdateState.WriteOutcome(options.State, UpdateState.Outcome(UpdateOutcome.RolledBack, ProgramFolder.Installed(options.Program)?.Version, null, "interrupted update"));
        if (options.Relaunch && ok) StartApp(watched: true)?.Dispose();
        return ok ? 0 : 1;
    }

    // ---- processes ----

    private static readonly string[] ProgramNames = ["Vela.Desktop", "slicer-cli", "slicecore", "python", "pythonw", "uv", "Vela.Worker"];

    private static void WaitForExit(int pid, TimeSpan limit)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            Log("waiting for process " + pid + " to exit");
            if (!p.WaitForExit(limit)) Log("process " + pid + " still running after " + limit.TotalSeconds + " s");
        }
        catch (ArgumentException) { }
    }

    /// <summary>The programs of the program folder still running (the app, slicer-cli, the engine, the plugin runtime).</summary>
    internal static List<(int Id, string Name)> RunningFromProgram(string program)
    {
        var prefix = Path.TrimEndingDirectorySeparator(program) + Path.DirectorySeparatorChar;
        var found = new List<(int, string)>();
        foreach (var name in ProgramNames)
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                    try
                    {
                        if (p.Id == Environment.ProcessId) continue;
                        if (p.MainModule?.FileName is { } file && file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) found.Add((p.Id, Path.GetFileName(file)));
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
        return found;
    }

    /// <summary>Waits up to 60 s for the folder's programs to end, then asks the user to close them (never ends them itself). False when
    /// the user gave up.</summary>
    private static bool WaitForProgramProcesses()
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var running = RunningFromProgram(options.Program);
            if (running.Count == 0) return true;
            if (clock.Elapsed < TimeSpan.FromSeconds(60)) { Thread.Sleep(500); continue; }
            Log("still running: " + string.Join(", ", running.Select(r => r.Name + " " + r.Id)));
            if (Quiet) return false;
            var list = string.Join("\n", running.Select(r => "  " + r.Name + " (" + r.Id.ToString(CultureInfo.InvariantCulture) + ")"));
            if (!Ask(Text.Format(Text.StillRunning, list))) return false;
            clock.Restart();
        }
    }

    /// <summary>Starts the app as this (normal) user with the relaunch arguments; <paramref name="watched"/> tells it the updater watches it.</summary>
    private static Process? StartApp(bool watched)
    {
        if (options.Elevated) return null;   // an elevated copy never starts the app (it would run elevated)
        var exe = ProgramFolder.Full(options.Program, ReleaseManifest.AppExe);
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = options.Program };
            foreach (var a in options.RelaunchArgs) start.ArgumentList.Add(a);
            if (watched) start.Environment[WatchedVariable] = "1";
            var p = Process.Start(start);
            Log("started " + exe + " (pid " + p?.Id + ")");
            if (p is not null) _ = p.SafeHandle;
            return p;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log("could not start the app: " + ex.Message);
            return null;
        }
    }

    // ---- elevation ----

    private static int RunElevated(string[] modeArgs)
    {
        var args = new List<string>(modeArgs) { "--program", options.Program, "--state", options.State, "--lang", options.Language };
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", Arguments = string.Join(' ', args.Select(Quote)) };
            using var p = Process.Start(start);
            if (p is null) return 1;
            p.WaitForExit();
            Log("elevated updater ended with code " + p.ExitCode);
            return p.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            Log("administrator rights declined");
            return ErrorCancelled;
        }
    }

    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    /// <summary>A command-line argument quoted as CommandLineToArgvW reads it back.</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0) return arg;
        var b = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { b.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
            b.Append('\\', slashes).Append(c); slashes = 0;
        }
        return b.Append('\\', slashes * 2).Append('"').ToString();
    }

    // ---- messages ----

    private static bool Quiet => Environment.GetEnvironmentVariable(QuietVariable) == "1";

    internal static void Log(string message)
    {
        try { logFile?.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " [" + Environment.ProcessId + "] " + message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private static void Show(string message, bool error)
    {
        Log("message: " + message.Replace('\n', ' '));
        if (Quiet || !OperatingSystem.IsWindows()) return;
        _ = MessageBoxW(IntPtr.Zero, message, Text.Title, (error ? 0x10u : 0x40u) | 0x10000u /* MB_SETFOREGROUND */);
    }

    private static bool Ask(string message)
    {
        if (!OperatingSystem.IsWindows()) return false;
        return MessageBoxW(IntPtr.Zero, message, Text.Title, 0x5u /* MB_RETRYCANCEL */ | 0x30u | 0x10000u) == 4 /* IDRETRY */;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    internal static Strings Text => Strings.For(options.Language);
}

/// <summary>The updater's arguments.</summary>
internal sealed class Options
{
    public string Mode { get; private set; } = "";
    public string Program { get; private set; } = "";
    public string State { get; private set; } = "";
    public string Language { get; private set; } = "en";
    public UpdateVersion? Version { get; private set; }
    public int? WaitPid { get; private set; }
    public int? Pid { get; private set; }
    public bool Relaunch { get; private set; }
    public bool Elevated { get; private set; }
    public string? Reason { get; private set; }
    public int TimeoutSeconds { get; private set; } = 300;
    public List<string> RelaunchArgs { get; } = [];

    public static Options Parse(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("apply" or "watch" or "rollback" or "recover")) throw new ArgumentException("the first argument is the mode");
        var o = new Options { Mode = args[0] };
        for (var i = 1; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException(args[i] + " needs a value");
            switch (args[i])
            {
                case "--program": o.Program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Next())); break;
                case "--state": o.State = Path.GetFullPath(Next()); break;
                case "--lang": o.Language = Next(); break;
                case "--version": o.Version = UpdateVersion.TryParse(Next(), out var v) ? v : throw new ArgumentException("bad --version"); break;
                case "--wait-pid": o.WaitPid = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture); break;
                case "--pid": o.Pid = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture); break;
                case "--timeout-seconds": o.TimeoutSeconds = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture); break;
                case "--relaunch": o.Relaunch = true; break;
                case "--relaunch-arg": o.RelaunchArgs.Add(Next()); break;
                case "--elevated": o.Elevated = true; break;
                case "--reason": o.Reason = Next(); break;
                default: throw new ArgumentException("unknown argument " + args[i]);
            }
        }
        if (o.Program.Length == 0 || o.State.Length == 0) throw new ArgumentException("--program and --state are required");
        // Recovering must work while Vela.Desktop.exe sits in the backup (an update cut off half way).
        if (o.Mode is "apply" or "watch" ? !File.Exists(ProgramFolder.Full(o.Program, ReleaseManifest.AppExe)) : !Directory.Exists(o.Program))
            throw new ArgumentException(o.Program + " is not a program folder of Vela Slicer.NET");
        return o;
    }
}

/// <summary>The updater's few messages in the app's languages (the app's catalogues are not available to it).</summary>
internal sealed record Strings(string Title, string Usage, string StillRunning, string Failed, string RolledBack, string RollbackFailed, string Unexpected)
{
    private static readonly Strings En = new("Vela Slicer.NET update",
        "Vela.Updater.exe is started by Vela Slicer.NET; it is not meant to be run by hand.",
        "The update is waiting for these programs of Vela Slicer.NET to close:\n\n{0}\n\nClose them and click Retry, or click Cancel to update later.",
        "The update was not installed: {0}\n\nVela Slicer.NET {1} stays as it was. You can try again later or download the new version from the release page.",
        "The new version did not pass its check ({0}), so Vela Slicer.NET {1} was put back.",
        "The previous version could not be restored ({0}). Please reinstall Vela Slicer.NET with its installer; your settings and data are kept.",
        "The updater stopped unexpectedly: {0}");
    private static readonly Strings ZhCn = new("Vela Slicer.NET 更新",
        "Vela.Updater.exe 由 Vela Slicer.NET 自动启动，不需要手动运行。",
        "更新正在等待下面这些 Vela Slicer.NET 的程序关闭：\n\n{0}\n\n关掉它们后点“重试”；点“取消”就以后再更新。",
        "更新没有装上：{0}\n\nVela Slicer.NET {1} 保持原样。可以以后再试，或到发布页面下载新版本。",
        "新版本没有通过检查（{0}），已经换回 Vela Slicer.NET {1}。",
        "没能恢复到原来的版本（{0}）。请用安装包重新安装 Vela Slicer.NET，设置和数据会保留。",
        "更新程序意外停止：{0}");
    private static readonly Strings ZhTw = new("Vela Slicer.NET 更新",
        "Vela.Updater.exe 由 Vela Slicer.NET 自動啟動，不需要手動執行。",
        "更新正在等待下面這些 Vela Slicer.NET 的程式關閉：\n\n{0}\n\n關掉它們後點「重試」；點「取消」就以後再更新。",
        "更新沒有裝上：{0}\n\nVela Slicer.NET {1} 保持原樣。可以以後再試，或到發佈頁面下載新版本。",
        "新版本沒有通過檢查（{0}），已經換回 Vela Slicer.NET {1}。",
        "沒能恢復到原來的版本（{0}）。請用安裝程式重新安裝 Vela Slicer.NET，設定和資料會保留。",
        "更新程式意外停止：{0}");

    public static Strings For(string? language) =>
        language is not null && language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? (language.Contains("TW", StringComparison.OrdinalIgnoreCase) || language.Contains("HK", StringComparison.OrdinalIgnoreCase) ? ZhTw : ZhCn)
            : En;

    public string Format(string template, params string[] values) => string.Format(CultureInfo.InvariantCulture, template, values);
}
