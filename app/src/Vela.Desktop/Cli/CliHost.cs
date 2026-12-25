using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Diagnostics;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The app's command endpoint. On unless the preference "Disable command-line control" (app.cli_disabled) is set; SLICER_CLI=0 /
/// =1 forces it off / on for this run. One connection = one request and one reply. Commands run on the UI thread, in arrival order with
/// mouse and keyboard input; long work runs as an operation the command line waits on.</summary>
internal sealed class CliHost : IAsyncDisposable
{
    public const int MaximumPeers = 8;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly DesktopUiHost host;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationTokenSource accepting = new();
    private readonly Task listener;
    private readonly HashSet<Task> peers = [];
    private readonly string? instanceFile;
    public string EndpointName { get; }
    /// <summary>The command endpoint of this process is taking connections.</summary>
    internal static bool Accepting { get; private set; }

    private CliHost(DesktopUiHost host, string endpoint)
    {
        this.host = host; EndpointName = endpoint;
        instanceFile = CliInstances.Write(endpoint);
        Accepting = true;
        listener = ListenAsync();
    }

    public static CliHost? StartIfEnabled(DesktopUiHost host)
    {
        var forced = Environment.GetEnvironmentVariable(CliProtocol.EnableVariable);
        var on = forced switch { "1" => true, "0" => false, _ => !DebugSettings.CliDisabled };
        if (!on) { AppLog.Info("cli", "cli host off (" + (forced == "0" ? CliProtocol.EnableVariable + "=0" : "preference app.cli_disabled") + ")"); return null; }
        var endpoint = UiHostInstanceLease.GetCliEndpointName(DataRoot.Root, AppTemp.Name);
        if (!endpoint.IsSuccess) { AppLog.Warning("cli", "cli host not started: " + endpoint.ErrorCode + " " + endpoint.Message); return null; }
        AppLog.Warning("cli", "cli host active: " + endpoint.Value + " (" + (forced == "1" ? CliProtocol.EnableVariable + "=1" : "default; preference app.cli_disabled not set") + ")");
        return new CliHost(host, endpoint.Value!);
    }

    private async Task ListenAsync()
    {
        while (!accepting.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CliPipe.CreateServer(EndpointName, MaximumPeers, 65536);
                await pipe.WaitForConnectionAsync(accepting.Token).ConfigureAwait(false);
                var served = ServeAsync(pipe); pipe = null;
                lock (peers) peers.Add(served);
                _ = served.ContinueWith(t => { lock (peers) peers.Remove(t); }, TaskScheduler.Default);
            }
            catch (OperationCanceledException) { break; }
            catch (IOException ex)
            {
                AppLog.Warning("cli", "cli endpoint: " + ex.Message);
                try { await Task.Delay(200, accepting.Token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
            finally { pipe?.Dispose(); }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using var owned = pipe;
        try
        {
            using var reader = new StreamReader(pipe, StrictUtf8, false, 65536, leaveOpen: true);
            using var first = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            first.CancelAfter(TimeSpan.FromSeconds(10));
            var line = await reader.ReadLineAsync(first.Token).ConfigureAwait(false);
            if (line is null) return;
            var reply = line.Length > CliProtocol.MaximumFrameCharacters
                ? CliContext.Usage("Request exceeds the frame budget.")
                : await HandleAsync(line).ConfigureAwait(false);
            var text = JsonSerializer.Serialize(reply, CliProtocol.JsonOptions) + "\n";
            await pipe.WriteAsync(StrictUtf8.GetBytes(text), lifetime.Token).ConfigureAwait(false);
            await pipe.FlushAsync(lifetime.Token).ConfigureAwait(false);
            if (OperatingSystem.IsWindows()) pipe.WaitForPipeDrain();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or DecoderFallbackException or ObjectDisposedException) { }
    }

    private async Task<CliReply> HandleAsync(string line)
    {
        CliIdleExit.CommandStarted();
        try { return await HandleRequestAsync(line).ConfigureAwait(false); }
        finally { CliIdleExit.CommandEnded(); }
    }

    private async Task<CliReply> HandleRequestAsync(string line)
    {
        CliRequest? request;
        try { request = JsonSerializer.Deserialize<CliRequest>(line, CliProtocol.JsonOptions); }
        catch (JsonException ex) { return CliContext.Usage("Malformed request: " + ex.Message); }
        if (request is null || request.V != CliProtocol.Version)
            return CliReply.Failure(CliExit.Usage, ErrorCode.ProtocolMismatch, "protocol", "Protocol version " + request?.V + " is not " + CliProtocol.Version + ".");
        request = request with { Positional = request.Positional ?? [], Options = request.Options ?? new Dictionary<string, string>() };
        if (!CliRegistry.All.TryGetValue(request.Command, out var command))
            return CliContext.Usage("Unknown command " + request.Command + ". Run `slicer-cli list`.");
        try
        {
            // UI thread, queued behind the input already waiting there.
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var context = new CliContext(host, request, command);
                if (context.Validate() is { } usage) return usage;
                if (CliCall.ParseAnswers(context.Arg("answer")) is not { } answers) return CliContext.Usage("--answer takes Dialog=Button[,Dialog=Button].");
                AppLog.Info("cli", "command " + command.Id);
                // the rest of this flow answers dialogs from the command instead of showing them
                var call = new CliCall(answers);
                CliCall.Enter(call);
                CliReply reply;
                NoActivateHook.CliBegin(DeviceCommands.IsolatedInstance);
                try
                {
                    var run = command.Run(context);
                    // A command that closes the app itself (app.quit, project.close of the last tab) finishes within the grace.
                    if (await Task.WhenAny(run, Stopping) != run && await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2))) != run)
                    {
                        _ = run.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                        // The command was not cancelled: whether it finished (or wrote part of a file) is unknown.
                        return CliContext.Refused(ErrorCode.Cancelled, "app_closing", "The app is closing; whether the command finished is unknown "
                            + "(it may still have completed or written part of a file).", new JsonObject { ["outcome"] = "unknown", ["command"] = command.Id });
                    }
                    reply = await run;
                }
                catch (OperationCanceledException) when (call.NeedsAnswer is not null || call.Refused is not null) { reply = CliContext.Failed(new KernelResult(ErrorCode.Cancelled)); }
                finally { NoActivateHook.CliEnd(); }
                if (call.Refused is { } button)
                    return CliContext.Refused(ErrorCode.Unsupported, "refused_device", "The command line never presses " + button + ".");
                if (call.NeedsAnswer is { } question && !reply.Ok)
                    return question["question"]?.GetValue<string>() == "pending_edits"
                        ? CliContext.Refused(ErrorCode.Cancelled, "pending_edits", question["message"]!.GetValue<string>(), question)
                        : CliContext.Refused(ErrorCode.Cancelled, "needs_answer", "The command needs an answer: " + (question["dialog"] ?? question["question"]) + ".", question);
                if (call.Notices.Count > 0 && reply.Error is { } error)
                    return reply with { Error = error with { Detail = error.Detail ?? new JsonObject { ["notices"] = new JsonArray(call.Notices.Select(n => (JsonNode?)n).ToArray()) } } };
                return reply;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Warning("cli", "command " + request.Command + " failed: " + ex);
            return CliReply.Failure(CliExit.Failed, ErrorCode.InternalError, "exception", ex.Message);
        }
    }

    private static readonly TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Completes when the app closes: waiting commands answer app_closing at once instead of being cut off.</summary>
    internal static Task Stopping => stopping.Task;

    public async ValueTask DisposeAsync()
    {
        stopping.TrySetResult();
        // A command that closes the app is still answering: no new connections, then the replies in progress (every waiting command ends at
        // once on Stopping, so this only waits for their answers; 60 s is a safety cap), then the rest is cut.
        accepting.Cancel();
        try { await listener.ConfigureAwait(false); } catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
        Task[] running; lock (peers) running = peers.ToArray();
        try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException) { }
        lifetime.Cancel();
        CliInstances.Remove(instanceFile);
        lifetime.Dispose(); accepting.Dispose();
    }
}

/// <summary><c>%LOCALAPPDATA%\Vela\cli-instances\&lt;pid&gt;.json</c> so <c>slicer-cli instances</c> can list running endpoints. Removed on
/// a normal exit; the command line drops files whose process is gone.</summary>
internal static class CliInstances
{
    public static string Directory => DataRoot.CliInstances;

    public static string? Write(string endpoint)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var path = Path.Combine(Directory, Environment.ProcessId + ".json");
            var record = new JsonObject
            {
                ["data_root"] = DataRoot.Root,
                ["pid"] = Environment.ProcessId,
                ["pipe"] = endpoint,
                ["version"] = ProductRelease.DisplayVersion,
                ["executable"] = Environment.ProcessPath,
                ["started_utc"] = DateTime.UtcNow.ToString("O"),
            };
            File.WriteAllText(path, record.ToJsonString());
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("cli", "instance file not written: " + ex.Message);
            return null;
        }
    }

    public static void Remove(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
