using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using SlicerNet.Core;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// <c>worker</c> 子命令：前置 Worker 进程。
/// 应用一侧照原版 Worker 的传输：给 <c>--pipe &lt;name&gt;</c> 时作为命名管道的客户端连接应用建好的管道（应用是服务端；
/// 本机、双向、异步，限时 30 s，超时或连不上以退出码 4 结束），否则为标准输入 / 输出；
/// 原版 Worker 由 <c>--upstream</c> 启动为子进程，经它的标准输入 / 输出通信（原版不带 <c>--pipe</c> 时即走标准输入 / 输出）。
/// <c>--resources &lt;dir&gt;</c>：应用随附资源的根目录（绝对路径），交给自处理命令（预设在其 <c>profiles</c> 下）。
/// 不给 <c>--upstream</c> 时独立运行：没有原版子进程，<c>--upstream-arg</c> 不可用。
/// </summary>
internal static class WorkerCommand
{
    private static readonly TimeSpan PipeConnectTimeout = TimeSpan.FromSeconds(30);

    public static readonly IReadOnlyList<OptionSpec> Specs =
    [
        new("--upstream", true),
        new("--upstream-arg", true, Repeatable: true),
        new("--pipe", true),
        new("--log", true),
        new("--staging", true),
        new("--resources", true),
        new("--document-session", false),
        new("--software-name", true),
        new("--software-version", true),
        new("--tco-jobs", false),
    ];

    public static int Run(ParsedArgs args, TextWriter stderr)
    {
        string? upstream = args.Value("--upstream");
        if (upstream is { Length: 0 } || args.Positionals.Count != 0)
        {
            stderr.WriteLine("worker --upstream requires the reference worker executable; worker takes no positional arguments.");
            return ExitCode.Usage;
        }

        if (upstream is null && args.Values("--upstream-arg").Count > 0)
        {
            stderr.WriteLine("worker --upstream-arg requires --upstream.");
            return ExitCode.Usage;
        }

        if (upstream is not null && args.Has("--tco-jobs"))
        {
            stderr.WriteLine("worker --tco-jobs applies only without --upstream (the reference worker owns TCO jobs).");
            return ExitCode.Usage;
        }

        TcoJobStore.Emitting = upstream is null;

        string? resources = args.Value("--resources");
        if (resources is not null && (resources.Length == 0 || !Path.IsPathFullyQualified(resources)))
        {
            stderr.WriteLine("worker --resources requires an absolute directory path.");
            return ExitCode.Usage;
        }

        if (args.Has("--document-session"))
        {
            // 文档会话自处理：SliceCore 是会话状态的唯一权威。只在会话建立前定，会话内不切换。
            // owned 3MF 的 Application 标签用调用方给的软件名与版本（缺省 SliceCore 与引擎版本）。
            DocumentSessionHost.Enable(resources, args.Value("--software-name") ?? EngineInfo.Name, args.Value("--software-version") ?? EngineInfo.Version);
        }

        Core.Session.DecalDerivation.SelfChecks = Environment.GetEnvironmentVariable("SLICECORE_DECAL_SELF_CHECK") == "1";

        Core.Session.DecalDerivation.FullScan = Environment.GetEnvironmentVariable("SLICECORE_DECAL_FULL_SCAN") == "1";

        Core.Session.DecalDerivation.WallClamp = Environment.GetEnvironmentVariable("SLICECORE_DECAL_WALL_CLAMP") == "1";

        Core.Session.SceneValidation.RegionHeightWarnings = SessionEngineChecks.RegionHeightWarnings;

        string staging = args.Value("--staging") ?? Path.Combine(Path.GetTempPath(), "slicecore-worker-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        TextWriter logSink = args.Value("--log") is string logPath ? new StreamWriter(logPath, append: true, new UTF8Encoding(false)) : stderr;
        var log = new WorkerLog(logSink);

        var start = new ProcessStartInfo(upstream ?? string.Empty)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        foreach (string a in args.Values("--upstream-arg"))
        {
            start.ArgumentList.Add(a);
        }

        // 先连应用、后起原版：连不上时不留下原版子进程。
        Stream appIn;
        Stream appOut;
        NamedPipeClientStream? pipe = null;
        if (args.Value("--pipe") is string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                stderr.WriteLine("worker --pipe requires a pipe name.");
                return ExitCode.Usage;
            }

            try
            {
                pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                using var timeout = new CancellationTokenSource(PipeConnectTimeout);
                pipe.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException
                or System.Net.Sockets.SocketException or ArgumentException)
            {
                // 构造（保留名、非法名）与连接（超时、拒绝、无权限；Unix 上为套接字异常）的失败都按连不上处理。
                pipe?.Dispose();
                string why = e is OperationCanceledException or TimeoutException ? "timed out after 30 s" : e.Message;
                stderr.WriteLine("worker could not connect to application pipe '" + name + "': " + why);
                log.Event("pipe_connect_failed", name + ": " + why);
                TryFlush(logSink);
                return ExitCode.InputError;
            }

            log.Event("pipe_connected", name);
            appIn = pipe;
            appOut = pipe;
        }
        else
        {
            appIn = Console.OpenStandardInput();
            appOut = Console.OpenStandardOutput();
        }

        using NamedPipeClientStream? pipeOwner = pipe; // 原版起不来时也释放管道
        if (upstream is null)
        {
            using var standaloneReader = new StreamReader(appIn, new UTF8Encoding(false));
            log.Event("standalone_start", "no reference worker");
            new FrontWorker(standaloneReader, appOut, log, staging, resources).Run();
            pipe?.Dispose();
            DeleteStaging(staging);
            log.Event("exit", "standalone worker stopped");
            logSink.Flush();
            return ExitCode.Success;
        }

        using Process child = Process.Start(start) ?? throw new IOException("reference worker did not start: " + upstream);
        log.Event("upstream_start", child.Id.ToString(CultureInfo.InvariantCulture));

        using var appReader = new StreamReader(appIn, new UTF8Encoding(false));
        bool closing = false;
        var worker = new FrontWorker(appReader, appOut, child.StandardOutput, child.StandardInput.BaseStream, log, staging, () =>
        {
            if (Volatile.Read(ref closing))
            {
                return;
            }

            int code = 1;
            if (child.WaitForExit(5000))
            {
                code = child.ExitCode;
            }
            else
            {
                child.Kill(entireProcessTree: true);
            }

            log.Event("exit", "reference worker exited with " + code.ToString(CultureInfo.InvariantCulture));
            DeleteStaging(staging);
            logSink.Flush();
            Environment.Exit(code == 0 ? 0 : 1);
        }, resources);

        worker.Run();

        // 应用断开：关闭原版输入，原版按它自己的规则退出；限时不退则结束它。
        Volatile.Write(ref closing, true);
        child.StandardInput.Close();
        if (!child.WaitForExit(30_000))
        {
            child.Kill(entireProcessTree: true);
        }

        pipe?.Dispose();
        DeleteStaging(staging);
        log.Event("exit", "application disconnected");
        logSink.Flush();
        return ExitCode.Success;
    }

    private static void TryFlush(TextWriter sink)
    {
        try
        {
            sink.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
    }

    private static void DeleteStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
