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
        if (parsed.Words.Count == 0 || parsed.Words[0] is "help" or "-h" or "--help" || parsed.Help && parsed.Words[0] is "instances" or "instance" or "test")
        { Console.WriteLine(HelpText); return CliExit.Ok; }
        var target = Instance.Resolve(parsed.DataDir);
        if (!target.IsSuccess) return Print(CliReply.Failure(CliExit.Usage, target.ErrorCode, "usage", target.Message), parsed.Human);

        switch (parsed.Words[0])
        {
            case "instances": return Print(await Instance.RunAsync(parsed with { Words = ["instance", "list", .. parsed.Words.Skip(1)] }, target.Value!), parsed.Human);
            case "instance": return Print(await Instance.RunAsync(parsed, target.Value!), parsed.Human);
            case "test" when parsed.Words.Count > 1 && parsed.Words[1] == "run": return await Scenario.RunAsync(parsed, target.Value!);
        }

        if (parsed.NeedsCatalogue) parsed = await WithCatalogueAsync(target.Value!, args, parsed);
        var request = ToRequest(parsed);
        if (request is null) return Print(CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "Give a command as <group> <name>, e.g. `slicer-cli project info`. Run `slicer-cli list`."), parsed.Human);
        if (parsed.Help) return Print(await HelpAsync(target.Value!, request.Command), parsed.Human);
        return Print(await Endpoint.SendAsync(target.Value!, request), parsed.Human);
    }

    internal static CliRequest? ToRequest(CommandLine parsed) =>
        CommandId(parsed.Words, out var used) is { } command
            ? new CliRequest(CliProtocol.Version, command, parsed.Words.Skip(used).ToArray(), parsed.Options) : null;

    /// <summary>The command the words name (<c>group.name</c>, a shortcut or <c>group name</c>) and how many words that took.</summary>
    internal static string? CommandId(IReadOnlyList<string> words, out int used)
    {
        used = 0;
        if (words.Count == 0) return null;
        if (words[0].Contains('.')) { used = 1; return words[0]; }
        if (Shortcuts.TryGetValue(words[0], out var shortcut)) { used = 1; return shortcut; }
        if (words.Count >= 2) { used = 2; return words[0] + "." + words[1]; }
        return null;
    }

    /// <summary>An option took the next word and only the app knows whether it is a flag: the command's flags are read from the app's
    /// catalogue (<c>app.commands</c>) and the line is parsed again. When the catalogue cannot be read the line stays as it was (the
    /// command itself then reports the app's state).</summary>
    private static async Task<CommandLine> WithCatalogueAsync(string dataRoot, IReadOnlyList<string> args, CommandLine parsed)
    {
        // The group of the command as first read; when an option before the command took a word that guess may be wrong: all groups.
        var group = parsed.CommandBefore ? null : CommandId(parsed.Words, out _)?.Split('.')[0];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var reply = await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, "app.commands", group is null ? [] : [group], new Dictionary<string, string>()));
            if (!reply.Ok || reply.Data is null)
            {
                if (group is null) return parsed;
                group = null; continue;
            }
            var again = CommandLine.Parse(args, CommandLine.FlagLookup(reply.Data));
            var command = CommandId(again.Words, out _);
            if (group is null || command is null || command.Split('.')[0] == group) return again;
            group = null;
        }
        return parsed;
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
          slicer-cli instance start --data-dir <new dir> [--model <file>] [--idle-exit <minutes, default 30, 0 never>] [--real-printer] | stop --data-dir <dir>
          slicer-cli test run <scenario.json | directory> [--report <file>] [--allow-owner-instance]
        The app accepts commands unless "Disable command-line control" is ticked in its preferences (SLICER_CLI=0/1 forces off/on).
        Exit codes: 0 ok, 1 usage, 2 busy / timeout, 3 no instance, 4 failed, 5 refused, 6 test expectation not met.
        """;
}

/// <summary>Words, <c>--name value</c> options and flags. A flag never takes the next word, wherever it stands; any other option
/// takes the next word as its value unless that word starts with <c>--</c> or is missing; <c>--name=value</c> always works.
/// Global options: --data-dir (value), --human and --help (flags), --session and --answer (values; every command has them).
/// Whether a command's own option is a flag only the app knows (the "flag" of each argument in <c>app.commands</c>): when such an
/// option takes a word without that knowledge, <see cref="NeedsCatalogue"/> is set and the line is parsed again with the catalogue.</summary>
internal sealed record CommandLine(List<string> Words, Dictionary<string, string> Options, string? DataDir, bool Human, bool Help, string? Error,
    bool NeedsCatalogue = false, bool CommandBefore = false)
{
    private static readonly HashSet<string> GlobalFlags = new(StringComparer.Ordinal) { "human", "help" };
    private static readonly HashSet<string> CommonValues = new(StringComparer.Ordinal) { "data_dir", "session", "answer" };

    /// <summary>slicer-cli's own commands (not in the app's catalogue) and their options: true a flag, false an option with a value.</summary>
    private static readonly Dictionary<string, Dictionary<string, bool>> Local = new(StringComparer.Ordinal)
    {
        ["instance.list"] = [], ["instance.stop"] = [],
        ["instance.start"] = new() { ["model"] = false, ["idle_exit"] = false, ["real_printer"] = true },
        ["test.run"] = new() { ["report"] = false, ["allow_owner_instance"] = true },
    };

    /// <summary>Whether an option of one of slicer-cli's own commands is a flag; null: not one of those commands.</summary>
    internal static bool? LocalFlag(string command, string option) =>
        Local.TryGetValue(command, out var options) ? options.GetValueOrDefault(option) : null;

    /// <summary>The usage error for an option that slicer-cli's own <paramref name="command"/> does not have (the app checks the options
    /// of its commands itself); null when there is none.</summary>
    internal CliReply? UnknownOption(string command) =>
        Options.Keys.FirstOrDefault(name => !CommonValues.Contains(name) && !Local[command].ContainsKey(name)) is { } unknown
            ? CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "Unknown option --" + unknown + " for " + command.Replace('.', ' ') + ".") : null;

    /// <summary>The flag lookup of an <c>app.commands</c> reply: an option is a flag when the catalogue says so, otherwise it takes a value.</summary>
    internal static Func<string, string, bool?> FlagLookup(JsonNode data)
    {
        var flags = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var command in data["commands"]?.AsArray() ?? [])
        {
            if (command?["id"]?.GetValue<string>() is not { } id) continue;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var arg in command["args"]?.AsArray() ?? [])
                if (arg?["flag"]?.GetValue<bool>() == true && arg["name"]?.GetValue<string>() is { } name) names.Add(name);
            flags[id] = names;
        }
        return (command, option) => LocalFlag(command, option) ?? (flags.TryGetValue(command, out var names) && names.Contains(option));
    }

    /// <param name="flagOf">Whether an option of a command is a flag (true), takes a value (false) or is not known here (null: it takes the
    /// word, as before, and <see cref="NeedsCatalogue"/> is set). Without it only slicer-cli's own commands are known.</param>
    public static CommandLine Parse(IReadOnlyList<string> args, Func<string, string, bool?>? flagOf = null)
    {
        flagOf ??= LocalFlag;
        var values = new HashSet<string>(StringComparer.Ordinal);   // options before the command that turned out to take their word
        var needsCatalogue = false;
        while (true)
        {
            var (line, tentative) = ParseOnce(args, flagOf, values, ref needsCatalogue);
            if (line.Error is not null) return line;
            // An option before the command was read as a flag: it stays one only when the command after it is known and has that flag.
            var command = Program.CommandId(line.Words, out _);
            var wrong = tentative.Where(name => (command is null ? false : flagOf(command, name)) != true).ToList();
            if (wrong.Count == 0) return line with { NeedsCatalogue = needsCatalogue, CommandBefore = tentative.Count > 0 || values.Count > 0 };
            if (command is not null && wrong.Any(name => flagOf(command, name) is null)) needsCatalogue = true;
            values.UnionWith(wrong);
        }
    }

    private static (CommandLine Line, List<string> Tentative) ParseOnce(IReadOnlyList<string> args, Func<string, string, bool?> flagOf,
        HashSet<string> values, ref bool needsCatalogue)
    {
        var words = new List<string>(); var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var tentative = new List<string>();
        string? dataDir = null; bool human = false, help = false, catalogue = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg == "--") { words.Add(arg); continue; }
            var body = arg[2..]; string name, value;
            if (body.IndexOf('=') is var eq and > 0) { name = body[..eq].Replace('-', '_'); value = body[(eq + 1)..]; }
            else
            {
                name = body.Replace('-', '_'); value = "true";
                if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && TakesWord(name)) value = args[++i];
            }
            switch (name)
            {
                case "data_dir": dataDir = value; break;
                case "human" or "help":
                    if (CliProtocol.FlagValue(value) is not { } yes) return (new([], [], null, human, false, CliProtocol.FlagUsage(name, value)), tentative);
                    if (name == "human") human = yes; else help = yes;
                    break;
                default:
                    if (!options.TryAdd(name, value)) return (new([], [], null, human, false, "--" + name + " is given twice."), tentative);
                    break;
            }
        }
        if (catalogue) needsCatalogue = true;
        return (new(words, options, dataDir, human, help, null), tentative);

        bool TakesWord(string name)
        {
            if (GlobalFlags.Contains(name)) return false;
            if (CommonValues.Contains(name) || values.Contains(name)) return true;
            // Before the command: read as a flag first; Parse checks that against the command that follows.
            if (Program.CommandId(words, out _) is not { } command) { tentative.Add(name); return false; }
            switch (flagOf(command, name))
            {
                case true: return false;
                case false: return true;
                default: catalogue = true; return true;
            }
        }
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
        if (serverPid is { } expected && ServedBy(CliPipe.ServerProcessId(pipe), expected) is { } refused) return refused;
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

    /// <summary>Null when the connection is served by process <paramref name="expected"/>; otherwise why the request is not sent
    /// (<paramref name="served"/>: the server process the system reports for the connection, null when it does not say).</summary>
    internal static CliReply? ServedBy(int? served, int expected) => served switch
    {
        { } pid when pid == expected => null,
        null => CliReply.Failure(CliExit.Refused, ErrorCode.Unsupported, "server_unknown",
            "The system does not say which process serves the command endpoint, so slicer-cli cannot check that it is process " + expected + "."),
        { } pid => CliReply.Failure(CliExit.Refused, ErrorCode.Unsupported, "not_started_here",
            "The app answering is process " + pid + ", not process " + expected + " that slicer-cli started."),
    };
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
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or InvalidOperationException)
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

    /// <param name="launch">See <see cref="StartAsync"/>.</param>
    public static async Task<CliReply> RunAsync(CommandLine parsed, string dataRoot, Func<ProcessStartInfo, Process?>? launch = null)
    {
        var verb = parsed.Words.Count > 1 ? parsed.Words[1] : "";
        return verb switch
        {
            // They take no word. One is refused, not dropped: `--real-printer false` would otherwise start with real printers allowed.
            "list" or "start" or "stop" when parsed.Words.Count > 2 => CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage",
                "Unexpected word \"" + parsed.Words[2] + "\" after instance " + verb + ". A flag takes a value only with \"=\", as in --real-printer=false."),
            "list" => parsed.UnknownOption("instance.list") ?? List(),
            "start" => parsed.UnknownOption("instance.start") ?? await StartAsync(parsed, dataRoot, launch: launch),
            "stop" => parsed.UnknownOption("instance.stop") ?? await StopAsync(dataRoot),
            _ => CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "slicer-cli instance list | start --data-dir <dir> [--model <file>] [--idle-exit <minutes>] [--real-printer] | stop --data-dir <dir>"),
        };
    }

    /// <summary>Idle minutes after which an instance started here quits by itself (VELA_TEST_IDLE_EXIT_MINUTES).</summary>
    internal const string DefaultIdleExitMinutes = "30";

    /// <summary>Starts Vela.Desktop.exe from this program's folder on <paramref name="dataRoot"/> with the endpoint on and without taking
    /// the foreground or coming in front of the owner's windows, then waits until it answers. Refuses the default (owner's) data root.
    /// The app it starts is a test instance and reaches no real printer unless <c>--real-printer</c> is given
    /// (<see cref="StartEnvironment"/>).</summary>
    /// <param name="launch">Starts the app, which gets this process's environment of that moment; a test gives its own and starts nothing.</param>
    public static async Task<CliReply> StartAsync(CommandLine parsed, string dataRoot, TimeSpan? timeout = null, Func<ProcessStartInfo, Process?>? launch = null)
    {
        if (parsed.DataDir is null) return CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "instance start needs --data-dir <new dir>.");
        if (RealPrinterAsked(parsed) is not { } realPrinter)
            return CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "--real-printer takes true or false, not \"" + parsed.Options["real_printer"]
                + "\": the bare flag or =true allows real printers, =false or no flag does not.");
        // A forgotten instance quits by itself after this many idle minutes (0: never).
        var idleExit = parsed.Options.TryGetValue("idle_exit", out var idleText) ? idleText : DefaultIdleExitMinutes;
        if (!double.TryParse(idleExit, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var idleMinutes) || !(idleMinutes >= 0 && double.IsFinite(idleMinutes)))
            return CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", "--idle-exit takes minutes (0: never).");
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
        // A test instance shows no message box when its start fails: it writes the text here. What an earlier failed start left goes
        // first; a leftover that cannot be deleted is not used at all, its text would be that earlier start's.
        string? failure = Path.Combine(dataRoot, CliProtocol.StartFailureFile);
        try { File.Delete(failure); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (File.Exists(failure)) failure = null;
        var environment = StartEnvironment(idleMinutes, failure, realPrinter);
        // As run-slicecore-standalone.cmd: a package without a Worker runs SliceCore alone (Vela.Desktop works this out by itself too).
        foreach (var (name, value) in DeploymentPaths.PortableDefaults(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, File.Exists))
            environment[name] = value;
        var saved = environment.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        Process? started;
        try
        {
            foreach (var (key, value) in environment) Environment.SetEnvironmentVariable(key, value);
            started = (launch ?? Process.Start)(start);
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
            if (process.HasExited) return CliReply.Failure(CliExit.Failed, ErrorCode.WorkerExited, "start_failed", ExitedMessage(process.ExitCode, failure));
            var status = await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, "app.status", [], new Dictionary<string, string>()), TimeSpan.FromSeconds(1));
            if (status.Ok && status.Data?["active_session"] is not null)
                return CliReply.Success(new JsonObject { ["data_root"] = dataRoot, ["pid"] = process.Id, ["session"] = status.Data["active_session"]!.DeepClone() });
            await Task.Delay(500);
        }
        return CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "timeout", "The app started (pid " + process.Id + ") but its endpoint did not answer in time.");
    }

    /// <summary>Whether <c>--real-printer</c> is given (<see cref="CliProtocol.FlagValue"/>); null for a value that is refused.</summary>
    private static bool? RealPrinterAsked(CommandLine parsed) =>
        parsed.Options.TryGetValue("real_printer", out var value) ? CliProtocol.FlagValue(value) : false;

    /// <summary>The variables <c>instance start</c> sets for the app (null: removed, also when slicer-cli's own environment has it).
    /// The real-printer opt-in is never inherited: only <paramref name="realPrinter"/> (<c>--real-printer</c> on this very
    /// command) gives it. Without it the variable is set to "0", not removed: a removed one would be filled again from an
    /// inherited old-style name (<see cref="LegacyEnvironment"/>).</summary>
    internal static Dictionary<string, string?> StartEnvironment(double idleMinutes, string? failureFile, bool realPrinter) => new()
    {
        [CliProtocol.EnableVariable] = "1",
        // A test instance: in the background of the owner's desktop, never takes the focus or comes to the front by itself, and
        // reaches no real printer (docs/test-hooks.md).
        [CliProtocol.NoActivateVariable] = "1",
        [CliProtocol.RealPrinterVariable] = realPrinter ? "1" : "0",
        ["VELA_TEST_IDLE_EXIT_MINUTES"] = idleMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        [CliProtocol.StartFailureFileVariable] = failureFile,
        [DataRootResolver.EnvironmentVariable] = null,
    };

    /// <summary>The app ended before its endpoint answered: its exit code, and the lines it wrote about the failure into
    /// <paramref name="failureFile"/> (a test instance shows no message box; the file is taken away once read). Nothing else goes
    /// into the reply.</summary>
    internal static string ExitedMessage(int exitCode, string? failureFile)
    {
        var text = "";
        try
        {
            if (failureFile is not null && File.Exists(failureFile))
            {
                text = string.Join(" | ", File.ReadAllLines(failureFile, CliProtocol.StartFailureEncoding).Select(line => line.Trim()).Where(line => line.Length > 0));
                File.Delete(failureFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "The app exited with code " + exitCode + "." + (text.Length > 0 ? " " + text : "");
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

    /// <summary>Why <see cref="StopAsync"/> refuses a data root without the record <see cref="StartAsync"/> leaves there.</summary>
    internal static CliReply NoStartRecord(string dataRoot, bool exists) => exists
        ? CliReply.Failure(CliExit.Refused, ErrorCode.Unsupported, "not_started_here",
            "slicer-cli did not start the app on " + dataRoot + " (no " + StartedMarker + " there; a folder deleted while its app ran loses it); it stops only its own.")
        : CliReply.Failure(CliExit.Refused, ErrorCode.Unsupported, "data_dir_missing",
            "The data folder " + dataRoot + " does not exist (deleted?). The record of slicer-cli's start was in it, so slicer-cli cannot "
            + "tell that an app there is its own and stops nothing. An instance it started quits by itself after its --idle-exit minutes; "
            + "stop instances before deleting their folder.");

    /// <summary>Closes an app this program started (quit when idle); refuses others: the endpoint must be served by the very
    /// process in the marker.</summary>
    public static async Task<CliReply> StopAsync(string dataRoot)
    {
        var marker = Path.Combine(dataRoot, StartedMarker);
        if (!File.Exists(marker)) return NoStartRecord(dataRoot, System.IO.Directory.Exists(dataRoot));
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
