using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Cli;

/// <summary><c>slicer-cli [--data-dir dir] [--human] &lt;group&gt; &lt;name&gt; [words] [--option value] [--flag]</c>.
/// Prints one JSON line (or text with --human) and exits with the reply's exit code.</summary>
internal static class Program
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    private static readonly Dictionary<string, string> Shortcuts = new(StringComparer.Ordinal)
    {
        ["list"] = "app.commands", ["status"] = "app.status", ["version"] = "app.version", ["wait"] = "op.wait",
    };

    public static async Task<int> Main(string[] args)
    {
        Vela.Contracts.LegacyEnvironment.Apply(); // old ORCA_* names still count
        Console.OutputEncoding = Utf8;
        var parsed = CommandLine.Parse(args);
        if (parsed.Error is { } usage) return Print(CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", usage), parsed.Human);
        if (parsed.Words.Count == 0 || parsed.Words[0] is "help" or "-h" or "--help") { Console.WriteLine(HelpText); return CliExit.Ok; }
        var target = Instance.Resolve(parsed.DataDir);
        if (!target.IsSuccess) return Print(CliReply.Failure(CliExit.Usage, target.ErrorCode, "usage", target.Message), parsed.Human);

        switch (parsed.Words[0])
        {
            case "instances": return Print(Instance.List(), parsed.Human);
            case "instance": return Print(await Instance.RunAsync(parsed, target.Value!), parsed.Human);
            case "test" when parsed.Words.Count > 1 && parsed.Words[1] == "run": return await Scenario.RunAsync(parsed, target.Value!);
        }

        var request = ToRequest(parsed);
        if (request is null) return Print(CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "Give a command as <group> <name>, e.g. `slicer-cli project info`. Run `slicer-cli list`."), parsed.Human);
        if (parsed.Help) return Print(await HelpAsync(target.Value!, request.Command), parsed.Human);
        return Print(await Endpoint.SendAsync(target.Value!, request), parsed.Human);
    }

    internal static CliRequest? ToRequest(CommandLine parsed)
    {
        var words = parsed.Words;
        string command; int used;
        if (words[0].Contains('.')) { command = words[0]; used = 1; }
        else if (Shortcuts.TryGetValue(words[0], out var shortcut)) { command = shortcut; used = 1; }
        else if (words.Count >= 2) { command = words[0] + "." + words[1]; used = 2; }
        else return null;
        return new CliRequest(CliProtocol.Version, command, words.Skip(used).ToArray(), parsed.Options);
    }

    private static async Task<CliReply> HelpAsync(string dataRoot, string command)
    {
        var group = command.Split('.')[0];
        var reply = await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, "app.commands", [group], new Dictionary<string, string>()));
        if (!reply.Ok) return reply;
        var match = reply.Data?["commands"]?.AsArray().FirstOrDefault(x => x?["id"]?.GetValue<string>() == command);
        return match is null ? CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "Unknown command " + command + ".")
            : CliReply.Success(match.DeepClone());
    }

    internal static int Print(CliReply reply, bool human)
    {
        if (!human) { Console.WriteLine(JsonSerializer.Serialize(reply, CliProtocol.JsonOptions)); return reply.Exit; }
        if (reply.Ok) Console.WriteLine(reply.Data?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = CliProtocol.JsonOptions.Encoder }) ?? "ok");
        else Console.Error.WriteLine("error " + reply.Exit + " " + reply.Error?.Code + (reply.Error?.Reason is { } r ? " (" + r + ")" : "") + ": " + reply.Error?.Message
            + (reply.Error?.Detail is { } d ? "\n" + d.ToJsonString() : ""));
        return reply.Exit;
    }

    private const string HelpText = """
        slicer-cli: control a running Vela Slicer.NET (D-AUT-001).
        (slicecore is the slicing engine's own command line; slicer-cli drives the running app.)
          slicer-cli [--data-dir <dir>] [--human] <group> <name> [words] [--option value] [--flag]
          slicer-cli list [group]            commands of the running app
          slicer-cli <group> <name> --help   one command
          slicer-cli status | version        app.status | app.version
          slicer-cli wait --op <id> | --until idle --session <id>
          slicer-cli instances               running apps with the command endpoint on
          slicer-cli instance start --data-dir <new dir> [--model <file>] [--idle-exit <minutes, default 30, 0 never>] | stop --data-dir <dir>
          slicer-cli test run <scenario.json | directory> [--report <file>] [--allow-owner-instance]
        The app accepts commands unless "Disable command-line control" is ticked in its preferences (SLICER_CLI=0/1 forces off/on).
        Exit codes: 0 ok, 1 usage, 2 busy / timeout, 3 no instance, 4 failed, 5 refused, 6 test expectation not met.
        """;
}

/// <summary>Words, <c>--name value</c> options and flags. An option takes the next word as its value unless that word starts
/// with <c>--</c> or is missing; <c>--name=value</c> always works. Global options: --data-dir, --human, --help.</summary>
internal sealed record CommandLine(List<string> Words, Dictionary<string, string> Options, string? DataDir, bool Human, bool Help, string? Error)
{
    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var words = new List<string>(); var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string? dataDir = null; bool human = false, help = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg == "--") { words.Add(arg); continue; }
            var body = arg[2..]; string name, value;
            if (body.IndexOf('=') is var eq and > 0) { name = body[..eq]; value = body[(eq + 1)..]; }
            else if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { name = body; value = args[++i]; }
            else { name = body; value = "true"; }
            name = name.Replace('-', '_');
            switch (name)
            {
                case "data_dir": dataDir = value; break;
                case "human" when value == "true": human = true; break;
                case "help" when value == "true": help = true; break;
                default:
                    if (!options.TryAdd(name, value)) return new([], [], null, human, false, "--" + name + " is given twice.");
                    break;
            }
        }
        return new(words, options, dataDir, human, help, null);
    }
}

/// <summary>The pipe to one app: the same data root rule as the app next to this program.</summary>
internal static class Endpoint
{
    /// <param name="serverPid">When given, the request is sent only if this very connection is served by that process.</param>
    public static async Task<CliReply> SendAsync(string dataRoot, CliRequest request, TimeSpan? connectTimeout = null, int? serverPid = null)
    {
        var name = UiHostInstanceLease.GetCliEndpointName(dataRoot, AppTemp.Name);
        if (!name.IsSuccess) return CliReply.Failure(CliExit.Usage, name.ErrorCode, "usage", name.Message);
        await using var pipe = CliPipe.CreateClient(name.Value!);
        try
        {
            using var connect = new CancellationTokenSource(connectTimeout ?? TimeSpan.FromSeconds(3));
            await pipe.ConnectAsync(connect.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            return CliReply.Failure(CliExit.NoInstance, ErrorCode.WorkerExited, "no_instance",
                "No app with the command endpoint for data root " + dataRoot + " (is it running? is 'Disable command-line control' ticked? or use `slicer-cli instance start`).");
        }
        if (CliPipe.VerifyServer(pipe) is { IsSuccess: false } stranger)
            return CliReply.Failure(CliExit.NoInstance, stranger.ErrorCode, "not_same_user", stranger.Message);
        if (serverPid is { } expected && CliPipe.ServerProcessId(pipe) != expected)
            return CliReply.Failure(CliExit.Refused, ErrorCode.Unsupported, "not_started_here", "The app answering is not process " + expected + ".");
        try
        {
            var bytes = Program.Utf8.GetBytes(JsonSerializer.Serialize(request, CliProtocol.JsonOptions) + "\n");
            await pipe.WriteAsync(bytes);
            await pipe.FlushAsync();
            using var reader = new StreamReader(pipe, Program.Utf8, false, 65536, leaveOpen: true);
            var line = await reader.ReadLineAsync();
            if (line is null) return CliReply.Failure(CliExit.NoInstance, ErrorCode.WorkerExited, "disconnected", "The app closed the connection without a reply.");
            return JsonSerializer.Deserialize<CliReply>(line, CliProtocol.JsonOptions)
                ?? CliReply.Failure(CliExit.Failed, ErrorCode.ProtocolMismatch, "protocol", "Empty reply.");
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return CliReply.Failure(CliExit.NoInstance, ErrorCode.WorkerExited, "disconnected", ex.Message);
        }
    }
}

/// <summary>Which app a command goes to, the running ones, and isolated instances this program starts.</summary>
internal static class Instance
{
    internal const string StartedMarker = CliProtocol.StartedMarkerFile;
    public static string Directory => DataRoot.CliInstances;

    public static KernelResult<string> Resolve(string? dataDir)
    {
        try
        {
            var resolved = DataRootResolver.Resolve(new(dataDir, Environment.GetEnvironmentVariable(DataRootResolver.EnvironmentVariable),
                AppContext.BaseDirectory, DataRootResolver.CurrentPlatform, File.Exists));
            return new(ErrorCode.Success, Path.TrimEndingDirectorySeparator(resolved.Root));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return new(ErrorCode.InvalidArgument, null, "--data-dir: " + ex.Message); }
    }

    public static CliReply List()
    {
        var list = new JsonArray();
        if (System.IO.Directory.Exists(Directory))
            foreach (var file in System.IO.Directory.GetFiles(Directory, "*.json"))
            {
                JsonNode? record;
                try { record = JsonNode.Parse(File.ReadAllText(file)); }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { continue; }
                if (record?["pid"]?.GetValue<int>() is not { } pid || !Alive(pid, record["executable"]?.GetValue<string>()))
                {
                    try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    continue;
                }
                list.Add(record);
            }
        return CliReply.Success(new JsonObject { ["instances"] = list });
    }

    private static bool Alive(int pid, string? executable)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            if (executable is null) return true;
            try { return string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return true; }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    public static async Task<CliReply> RunAsync(CommandLine parsed, string dataRoot)
    {
        var verb = parsed.Words.Count > 1 ? parsed.Words[1] : "";
        return verb switch
        {
            "list" => List(),
            "start" => await StartAsync(parsed, dataRoot),
            "stop" => await StopAsync(dataRoot),
            _ => CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "slicer-cli instance list | start --data-dir <dir> [--model <file>] [--idle-exit <minutes>] | stop --data-dir <dir>"),
        };
    }

    /// <summary>Idle minutes after which an instance started here quits by itself (VELA_TEST_IDLE_EXIT_MINUTES).</summary>
    internal const string DefaultIdleExitMinutes = "30";

    /// <summary>Starts Vela.Desktop.exe from this program's folder on <paramref name="dataRoot"/> with the endpoint on and without taking
    /// the foreground or coming in front of the owner's windows, then waits until it answers. Refuses the default (owner's) data root.</summary>
    public static async Task<CliReply> StartAsync(CommandLine parsed, string dataRoot, TimeSpan? timeout = null)
    {
        if (parsed.DataDir is null) return CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "instance start needs --data-dir <new dir>.");
        if (Resolve(null) is { IsSuccess: true } owner && string.Equals(owner.Value, dataRoot, StringComparison.OrdinalIgnoreCase))
            return CliReply.Failure(CliExit.Refused, ErrorCode.InvalidArgument, "owner_instance", "That is the default data root of this app; give a separate directory.");
        var app = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Vela.Desktop.exe" : "Vela.Desktop");
        if (!File.Exists(app)) return CliReply.Failure(CliExit.Failed, ErrorCode.NativeUnavailable, "no_app", "No Vela.Desktop next to slicer-cli: " + app);
        var already = await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, "app.status", [], new Dictionary<string, string>()), TimeSpan.FromMilliseconds(500));
        if (already.Ok) return CliReply.Failure(CliExit.Refused, ErrorCode.Busy, "already_running", "An app already runs on " + dataRoot + ".");
        System.IO.Directory.CreateDirectory(dataRoot);
        // Started through the shell so the app inherits none of slicer-cli's handles: a caller reading slicer-cli's output would
        // otherwise wait until the app exits. Its environment is slicer-cli's own, set around the start.
        var start = new ProcessStartInfo(app) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory, WindowStyle = ProcessWindowStyle.Normal };
        start.ArgumentList.Add("--datadir"); start.ArgumentList.Add(dataRoot);   // the runtime quotes them (a trailing \ included)
        if (parsed.Options.TryGetValue("model", out var model)) start.ArgumentList.Add(Path.GetFullPath(model));
        // A forgotten instance quits by itself after this many idle minutes (0: never).
        var idleExit = parsed.Options.TryGetValue("idle_exit", out var idleText) ? idleText : DefaultIdleExitMinutes;
        if (!double.TryParse(idleExit, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var idleMinutes) || idleMinutes < 0)
            return CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "--idle-exit takes minutes (0: never).");
        var environment = new Dictionary<string, string?>
        {
            [CliProtocol.EnableVariable] = "1",
            // In the background of the owner's desktop: never takes the focus or comes to the front by itself (docs/test-hooks.md).
            ["VELA_TEST_NO_ACTIVATE"] = "1",
            ["VELA_TEST_IDLE_EXIT_MINUTES"] = idleMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [DataRootResolver.EnvironmentVariable] = null,
        };
        // As run-slicecore-standalone.cmd: a package without a Worker runs SliceCore alone.
        var sliceCore = Path.Combine(AppContext.BaseDirectory, "slicecore", OperatingSystem.IsWindows() ? "slicecore.exe" : "slicecore");
        if (Environment.GetEnvironmentVariable(DeploymentPaths.FrontWorkerEnvironment) is null && File.Exists(sliceCore)
            && !File.Exists(Path.Combine(AppContext.BaseDirectory, "Vela.Worker.exe")))
        {
            environment[DeploymentPaths.StandaloneEnvironment] = "1";
            environment[DeploymentPaths.FrontWorkerEnvironment] = sliceCore;
            environment["VELA_DEPLOYMENT_DIR"] = AppContext.BaseDirectory;
        }
        var saved = environment.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        Process? started;
        try
        {
            foreach (var (key, value) in environment) Environment.SetEnvironmentVariable(key, value);
            started = Process.Start(start);
        }
        finally { foreach (var (key, value) in saved) Environment.SetEnvironmentVariable(key, value); }
        using var process = started;
        if (process is null) return CliReply.Failure(CliExit.Failed, ErrorCode.InternalError, "start_failed", "The app did not start.");
        File.WriteAllText(Path.Combine(dataRoot, StartedMarker), new JsonObject
        {
            ["pid"] = process.Id, ["executable"] = app, ["start_utc"] = process.StartTime.ToUniversalTime().ToString("O"),
        }.ToJsonString());
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(120));
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited) return CliReply.Failure(CliExit.Failed, ErrorCode.WorkerExited, "start_failed", "The app exited with code " + process.ExitCode + ".");
            var status = await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, "app.status", [], new Dictionary<string, string>()), TimeSpan.FromSeconds(1));
            if (status.Ok && status.Data?["active_session"] is not null)
                return CliReply.Success(new JsonObject { ["data_root"] = dataRoot, ["pid"] = process.Id, ["session"] = status.Data["active_session"]!.DeepClone() });
            await Task.Delay(500);
        }
        return CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "timeout", "The app started (pid " + process.Id + ") but its endpoint did not answer in time.");
    }

    /// <summary>The process recorded in <paramref name="dataRoot"/>'s marker, if still that process (same id, program and start time).</summary>
    private static Process? StartedProcess(string dataRoot)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path.Combine(dataRoot, StartedMarker))) is not { } record || record["pid"]?.GetValue<int>() is not { } pid) return null;
            var process = Process.GetProcessById(pid);
            var start = record["start_utc"]?.GetValue<string>();
            if (process.HasExited || !string.Equals(process.MainModule?.FileName, record["executable"]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase)
                || start is null || process.StartTime.ToUniversalTime().ToString("O") != start)
            { process.Dispose(); return null; }
            return process;
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or FormatException) { return null; }
    }

    public static void KillStarted(string dataRoot)
    {
        using var process = StartedProcess(dataRoot);
        if (process is null) return;
        try { process.Kill(entireProcessTree: true); process.WaitForExit(10000); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Closes an app this program started (quit when idle); refuses others: the endpoint must be served by the very
    /// process in the marker.</summary>
    public static async Task<CliReply> StopAsync(string dataRoot)
    {
        var marker = Path.Combine(dataRoot, StartedMarker);
        if (!File.Exists(marker)) return CliReply.Failure(CliExit.Refused, ErrorCode.Unsupported, "not_started_here", "slicer-cli did not start the app on " + dataRoot + "; it stops only its own.");
        using var process = StartedProcess(dataRoot);
        if (process is null)
        {
            File.Delete(marker);   // what slicer-cli started is gone; whatever runs there now is not its own
            return CliReply.Failure(CliExit.Refused, ErrorCode.Unsupported, "not_started_here", "The app slicer-cli started on " + dataRoot + " is no longer running.");
        }
        // The quit goes only over a connection served by the started process itself (checked on that connection).
        var quit = await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, "app.quit", [], new Dictionary<string, string> { ["if_idle"] = "true" }),
            serverPid: process.Id);
        if (!quit.Ok && quit.Exit != CliExit.NoInstance) return quit;
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException) { return CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "timeout", "The app (pid " + process.Id + ") did not exit within 60 s."); }
        File.Delete(marker);
        return CliReply.Success(new JsonObject { ["stopped"] = true, ["pid"] = process.Id });
    }
}
