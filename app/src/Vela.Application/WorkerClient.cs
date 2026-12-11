using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Vela.Contracts;

namespace Vela.Application;

/// <param name="ProfileDataDirectory">The engine's profile data directory. Null: <c>{user data}\profile-workspace</c>. The engine has
/// no compiled-in default.</param>
/// <param name="FrontWorker">A SliceCore front Worker started in place of the Worker; it starts WorkerPath as its upstream and
/// forwards what it does not slice.</param>
/// <param name="AutoGenerateGradientsSource">The stored "auto_generate_gradients" preference; null: off.</param>
public sealed record WorkerLaunchOptions(string WorkerPath, string? NativeLibraryPath = null, string? ResourcesPath = null, string? ExpectedSourceHead = null,
    string? ProfileDataDirectory = null, Func<NozzleRules>? NozzleRulesSource = null, FrontWorkerOptions? FrontWorker = null,
    Func<bool>? AutoGenerateGradientsSource = null, Func<bool>? DecalSelfCheckSource = null);

/// <summary>SliceCore runs the decal self-check only when this is "1" in its environment; set per Worker launch and
/// removed otherwise, so an inherited value never leaks in.</summary>
public static class DecalSelfCheckEnvironment { public const string Name = "SLICECORE_DECAL_SELF_CHECK"; }

/// <summary><c>slicecore worker --upstream ... --pipe name</c>. The environment (native library, resources, profile data, language)
/// reaches the upstream Worker by inheritance. LogDirectory: one log per Worker; null logs to stderr (<see cref="WorkerClient.RecentLogs"/>).
/// Standalone: no <c>--upstream</c>, no native engine; only commands SliceCore serves succeed (<see cref="EditorSession.EngineServes"/>).</summary>
public sealed record FrontWorkerOptions(string ExecutablePath, string? LogDirectory = null, bool Standalone = false);

/// <summary>Owns one isolated kernel process. Protocol traffic never uses native stdout or stderr.</summary>
public sealed partial class WorkerClient : IAsyncDisposable
{
    internal const string ProfileDataEnvironment = "ORCA_PROFILE_DATA_DIR";
    private readonly Process process;
    private readonly NamedPipeServerStream pipe;
    private readonly StreamReader reader;
    private readonly StreamWriter writer;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<WorkerResponse>> pending = new();
    private readonly CancellationTokenSource lifetime = new();
    // Cancelled once the control connection is unusable; never disposed, so late requests can still observe it.
    private readonly CancellationTokenSource connectionClosed = new();
    private readonly Task receiveTask;
    private readonly Task progressTask;
    private readonly Channel<WorkerResponse> progressQueue = Channel.CreateBounded<WorkerResponse>(
        new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
    private readonly Task[] logTasks;
    private readonly ConcurrentQueue<string> logs = new();
    private int exited;
    private int disposed;
    private readonly object disposeSync = new();
    private Task? disposeTask;

    private WorkerClient(Process process, NamedPipeServerStream pipe)
    {
        this.process = process;
        this.pipe = pipe;
        reader = new(pipe, new UTF8Encoding(false, true), leaveOpen: true);
        writer = new(pipe, new UTF8Encoding(false), leaveOpen: true);
        logTasks = [DrainLog(process.StandardOutput, "stdout"), DrainLog(process.StandardError, "stderr")];
        progressTask = Task.Run(DispatchProgress);
        receiveTask = Receive();
        _ = ObserveProcessExitAsync();
    }

    public int ProcessId => process.Id;

    /// <summary>A background tab's engine runs below normal priority. An exited process or a refused change is logged, never thrown.</summary>
    public void SetBackground(bool background)
    {
        try
        {
            if (process.HasExited) return;
            var wanted = background ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
            if (process.PriorityClass != wanted) process.PriorityClass = wanted;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            Diagnostics.AppLog.Warning("worker", "engine priority not changed (" + (background ? "background" : "foreground") + "): " + ex.Message);
        }
    }
    private int workerPid => SafePid();
    private int SafePid() { try { return process.Id; } catch (InvalidOperationException) { return -1; } }
    private string ExitDescription()
    {
        try { return process.HasExited ? "; process exit code " + process.ExitCode : "; process still running"; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return ""; }
    }
    public event Action<WorkerResponse>? Progress;
    public string[] RecentLogs => logs.ToArray();

    /// <summary>True when this process runs on the runtime published next to it (self-contained), not an installed .NET.</summary>
    internal static bool SelfContainedHost
    {
        get
        {
            var core = Path.GetDirectoryName(typeof(object).Assembly.Location);
            return !string.IsNullOrEmpty(core) && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(core)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)), StringComparison.OrdinalIgnoreCase);
        }
    }
    public static async Task<WorkerClient> StartAsync(WorkerLaunchOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var standalone = options.FrontWorker is { Standalone: true };
        var workerPath = Path.GetFullPath(standalone ? options.FrontWorker!.ExecutablePath : options.WorkerPath);
        if (!File.Exists(workerPath)) throw new FileNotFoundException("Worker executable not found.", workerPath);
        // A self-contained app runs on machines without a .NET install, so a framework-dependent
        // Worker DLL is never handed to "dotnet" there; the package must carry Vela.Worker.exe.
        if (workerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && SelfContainedHost)
        { throw new FileNotFoundException("Worker program missing: this self-contained package has no Vela.Worker.exe.", Path.ChangeExtension(workerPath, ".exe")); }
        var nativePath = options.NativeLibraryPath is null ? null : Path.GetFullPath(options.NativeLibraryPath);
        var resourcesPath = options.ResourcesPath is null ? null : Path.GetFullPath(options.ResourcesPath);
        // Unix pipes are domain sockets at $TMPDIR/CoreFxPipe_<name>, limited to 104 characters; with macOS's 49-character
        // $TMPDIR the Windows name is too long, so Unix uses a shorter prefix.
        var name = (OperatingSystem.IsWindows() ? "vela-" : "nco-") + Guid.NewGuid().ToString("N");
        // Front Worker settings are checked and its log directory prepared before the pipe exists, so a failure here
        // leaves nothing to clean up.
        var frontPath = options.FrontWorker is null ? null : Path.GetFullPath(options.FrontWorker.ExecutablePath);
        if (frontPath is not null && !File.Exists(frontPath)) throw new FileNotFoundException("Front Worker executable not found.", frontPath);
        string? frontLog = null;
        if (frontPath is not null && options.FrontWorker!.LogDirectory is { } logs)
        {
            Directory.CreateDirectory(logs);
            frontLog = Path.Combine(Path.GetFullPath(logs), "slicecore-" + name + ".log");
        }
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var workerHost = workerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : workerPath;
        var start = new ProcessStartInfo(frontPath ?? workerHost)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(workerPath)!
        };
        if (frontPath is not null)
        {
            start.ArgumentList.Add("worker");
            if (!standalone)
            {
                start.ArgumentList.Add("--upstream"); start.ArgumentList.Add(workerHost);
                if (workerHost != workerPath) { start.ArgumentList.Add("--upstream-arg"); start.ArgumentList.Add(workerPath); }
            }
            // SliceCore alone owns the document: commands it does not serve report Unsupported. With the reference upstream the session
            // stays off. The owned project 3MFs carry the app's name and version in their Application tag.
            else
            {
                start.ArgumentList.Add("--document-session");
                start.ArgumentList.Add("--software-name"); start.ArgumentList.Add(SliceSoftware.Name);
                start.ArgumentList.Add("--software-version"); start.ArgumentList.Add(SliceSoftware.Version);
            }
            if (frontLog is not null) { start.ArgumentList.Add("--log"); start.ArgumentList.Add(frontLog); }
            if (resourcesPath is not null) { start.ArgumentList.Add("--resources"); start.ArgumentList.Add(resourcesPath); }
        }
        else if (workerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(workerPath);
        start.ArgumentList.Add("--pipe");
        start.ArgumentList.Add(name);
        start.Environment.Remove("VELA_TCO_LIBRARY");start.Environment.Remove("VELA_TCO_INPUT_ROOT");
        if (nativePath is not null) start.Environment["VELA_NATIVE_LIBRARY"] = nativePath;
        if (resourcesPath is not null) start.Environment["VELA_RESOURCES_PATH"] = resourcesPath;
        if (options.ExpectedSourceHead is not null) start.Environment["VELA_EXPECTED_SOURCE_HEAD"] = options.ExpectedSourceHead;
        if (options.DecalSelfCheckSource?.Invoke() == true) start.Environment[DecalSelfCheckEnvironment.Name] = "1";
        else start.Environment.Remove(DecalSelfCheckEnvironment.Name);
        // The Worker hands this to orca_set_data_dir; never inherit one from the parent.
        start.Environment[ProfileDataEnvironment] = Path.GetFullPath(options.ProfileDataDirectory ?? DataRoot.ProfileWorkspace);
        // The Worker's own temporary files go below this app run (TEMP / TMP are not changed).
        start.Environment[AppTemp.RunEnvironment] = AppTemp.Run;
        var language = KernelLanguage.Current;
        if (language is not null) start.Environment[LanguageEnvironment] = language; else start.Environment.Remove(LanguageEnvironment);
        Process? process = null;
        try
        {
            process = Process.Start(start) ?? throw new IOException("Worker process did not start.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await pipe.WaitForConnectionAsync(timeout.Token);
            var client = new WorkerClient(process, pipe);
            client.AttachLanguage(language);
            return client;
        }
        catch
        {
            if (process is not null)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                process.Dispose();
            }
            await pipe.DisposeAsync();
            throw;
        }
    }

    public Task<WorkerResponse> RequestAsync(string command,object payload,CancellationToken cancellationToken=default,Guid? requestId=null)
        =>RequestCoreAsync(command,payload,cancellationToken,requestId,null);

    /// <summary>A request whose frame being written is observable: <c>Sent</c> completes true once the frame is on the connection (false
    /// when it never was). The pre-slice check lets go of the scene gate then and waits for the answer outside it.</summary>
    internal (Task<WorkerResponse> Reply, Task<bool> Sent) RequestObservingSend(string command,object payload,CancellationToken cancellationToken=default)
    {
        var sent=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return (RequestCoreAsync(command,payload,cancellationToken,null,sent),sent.Task);
    }
    private async Task<WorkerResponse> RequestCoreAsync(string command, object payload, CancellationToken cancellationToken, Guid? requestId,
        TaskCompletionSource<bool>? frameWritten)
    {
        try
        {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var request = new WorkerRequest(WorkerProtocol.Version, requestId ?? Guid.NewGuid(), command,
            JsonSerializer.SerializeToElement(payload, WorkerProtocol.JsonOptions));
        var validated = WorkerProtocol.Validate(request);
        if (validated != ErrorCode.Success) return Result(request.RequestId, validated);
        // Only the flag (Process.HasExited held the UI thread ~100 ms while a tab opened). An exit not yet
        // observed is caught below: the flag is read again under the write gate, a closed pipe fails the write, and
        // MarkExited fails every pending request.
        if (Volatile.Read(ref exited) != 0) return Result(request.RequestId, ErrorCode.WorkerExited);
        var completion = new TaskCompletionSource<WorkerResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(request.RequestId, completion)) return Result(request.RequestId, ErrorCode.InvalidArgument, "Duplicate request identity.");
        // A closed connection releases writers waiting at the gate or blocked in a full pipe (a frozen peer that is
        // abandoned stops reading): the connection is unusable afterwards, so a cut frame cannot be read by anyone.
        using var gateWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectionClosed.Token);
        try
        {
            try { await writeGate.WaitAsync(gateWait.Token); }
            catch (OperationCanceledException) when (connectionClosed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            { return Result(request.RequestId, ErrorCode.WorkerExited); }
            try
            {
                if (Volatile.Read(ref exited) != 0) return Result(request.RequestId, ErrorCode.WorkerExited);
                var json = JsonSerializer.Serialize(request, WorkerProtocol.JsonOptions);
                if (json.Length > WorkerProtocol.MaxMessageCharacters)
                    return Result(request.RequestId, ErrorCode.InvalidArgument, "Control message too large.");
                cancellationToken.ThrowIfCancellationRequested();
                // Once a frame starts, user cancellation cannot leave partial JSON in the connection.
                await writer.WriteLineAsync(json.AsMemory(), connectionClosed.Token);
                await writer.FlushAsync(connectionClosed.Token);
                frameWritten?.TrySetResult(true);
            }
            finally { writeGate.Release(); }
            // Cancelling the wait does not implicitly cancel an unrelated native job.
            var reply = await completion.Task.WaitAsync(cancellationToken);
            if (command == "cancel") NoteCancelReply(request.Payload, reply);
            return reply;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            MarkExited(ex.Message);
            return Result(request.RequestId, ErrorCode.WorkerExited, ex.Message);
        }
        catch (OperationCanceledException) when (connectionClosed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { return Result(request.RequestId, ErrorCode.WorkerExited); }
        finally { pending.TryRemove(request.RequestId, out _); }
        }
        finally{frameWritten?.TrySetResult(false);}
    }

    internal async Task<WorkerResponse> RequestNativeAsync(string command,object payload,Guid requestId,CancellationToken cancellationToken)
    {
        if(cancellationToken.IsCancellationRequested)return Result(requestId,ErrorCode.Cancelled);
        var sent=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transaction=RequestCoreAsync(command,payload,CancellationToken.None,requestId,sent);
        // A cancellation frame cannot overtake the accepted operation's complete frame.
        // Cancellation changes the native token, never abandons the terminal wait.
        using var registration=cancellationToken.Register(()=>_=CancelAfterWrite(requestId,sent.Task));
        try{return await transaction.ConfigureAwait(false);}
        catch(ObjectDisposedException){return Result(requestId,ErrorCode.WorkerExited);}
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested){return Result(requestId,ErrorCode.WorkerExited);}
    }
    private async Task CancelAfterWrite(Guid requestId,Task<bool> written)
    {
        try{if(await written.ConfigureAwait(false))await RequestAsync("cancel",new{jobId=requestId}).ConfigureAwait(false);}
        catch(Exception ex) when(ex is IOException or ObjectDisposedException or OperationCanceledException){AddLog("native cancellation: "+ex.Message);}
    }

    private async Task Receive()
    {
        var lines = new ProtocolLineReader(reader);
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var line = await lines.ReadAsync(lifetime.Token);
                if (line.EndOfStream) break;
                if (line.Oversized) throw new IOException("Worker response exceeded protocol limit.");
                var response = WorkerProtocol.DecodeResponse(line.Text!, out var unknownErrorCode);
                if (unknownErrorCode is not null)
                    AddLog("control: unknown error code '" + unknownErrorCode + "' read as " + nameof(ErrorCode.InternalError) + " (request " + response?.RequestId + ")");
                if (response is null || response.ProtocolVersion != WorkerProtocol.Version ||
                    response.Kind is not ("accepted" or "progress" or "result"))
                    throw new IOException("Invalid worker response.");
                if (response.Kind == "result")
                {
                    if (pending.TryRemove(response.RequestId, out var completion)) completion.TrySetResult(response);
                }
                else if (response.Kind == "progress")
                {
                    progressQueue.Writer.TryWrite(response);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or ObjectDisposedException)
        { AddLog("control: " + ex.Message); }
        finally { progressQueue.Writer.TryComplete(); MarkExited("Worker control connection closed."); }
    }

    private async Task DispatchProgress()
    {
        try
        {
            await foreach (var response in progressQueue.Reader.ReadAllAsync(lifetime.Token))
                try { Progress?.Invoke(response); } catch (Exception ex) { AddLog("progress observer: " + ex.Message); }
        }
        catch (OperationCanceledException) { }
    }

    private void MarkExited(string? message)
    {
        if (Interlocked.Exchange(ref exited, 1) == 0)
            Diagnostics.AppLog.Write(Volatile.Read(ref expectedShutdown) != 0 ? Diagnostics.AppLogLevel.Info : Diagnostics.AppLogLevel.Warning,
                "worker " + workerPid, (Volatile.Read(ref expectedShutdown) != 0 ? "stopped: " : "connection lost: ") + (message ?? "no message") + ExitDescription());
        connectionClosed.Cancel();
        connectionLost.TrySetResult();
        foreach (var entry in pending)
            if (pending.TryRemove(entry.Key, out var completion))
                completion.TrySetResult(Result(entry.Key, ErrorCode.WorkerExited, message));
    }

    private async Task DrainLog(StreamReader stream, string source)
    {
        var lines = new ProtocolLineReader(stream, 16384);
        try
        {
            while (true)
            {
                var line = await lines.ReadAsync(lifetime.Token);
                if (line.EndOfStream) break;
                AddLog(source + ": " + (line.Oversized ? "[oversized log line discarded]" : line.Text));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        { }
    }

    private void AddLog(string message)
    {
        Diagnostics.AppLog.Info("worker " + workerPid, message);
        logs.Enqueue(message);
        while (logs.Count > 128) logs.TryDequeue(out _);
    }

    private static WorkerResponse Result(Guid id, ErrorCode code, string? message = null) =>
        new(WorkerProtocol.Version, id, "result", code, message, null);

    public ValueTask DisposeAsync()
    {
        lock (disposeSync) return new(disposeTask ??= DisposeCore());
    }

    private async Task DisposeCore()
    {
        // Intentional stop: the exit that follows is not a crash and must not start recovery.
        Interlocked.Exchange(ref expectedShutdown, 1);
        DetachLanguage();
        try
        {
            if (!process.HasExited && Volatile.Read(ref exited) == 0)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await RequestAsync("shutdown", new { }, timeout.Token); }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                connectionClosed.Cancel();
                lifetime.Cancel();
                await pipe.DisposeAsync();
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                await receiveTask;
                await Task.WhenAll(logTasks);
                try { await progressTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch (TimeoutException) { }
                reader.Dispose();
                try { writer.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                process.Dispose();
                lifetime.Dispose();
                // Existing callers may still be unwinding their write lock.
                MarkExited("Worker client disposed.");
            }
        }
    }
}
