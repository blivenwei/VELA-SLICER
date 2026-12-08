using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SlicerNet.Core;

namespace SlicerNet.Cli;

internal static class Program
{
    private const string HelpText = """
        slicecore - SliceCore FDM slicing engine (command line)

        Usage:
          slicecore --version
          slicecore --help
          slicecore slice <input> --out-dir <dir> [options]
          slicecore validate <gcode> [--config <file>] [--mode full|safety-only] [--machine-calibration <file>] [--out <file>]
          slicecore collide <gcode> [--out <file>]
          slicecore inspect <input.3mf> [--json] [--output <file>]
          slicecore roundtrip <input.3mf> --output <file.3mf>
          slicecore worker --upstream <reference worker> [--upstream-arg <arg>]... [--pipe <name>] [--log <file>] [--staging <dir>]

        slice options:
          --out-dir <dir>              Output directory (required); created if missing.
          --config <file>              Complete configuration file (not with preset options).
          --preset-root <dir>          Preset resource tree (with --printer, or alone with a 3MF project).
          --printer <name>             Printer preset; needs --preset-root, --process, --filament.
          --process <name>             Process preset.
          --filament <name>            Filament preset; repeat once per logical filament.
          --set <key>=<value>          Project-level override; repeatable.
          --plate <n>                  Plate number in a 3MF project. Default: 1.
          --restrict-plate <k>         Plate index (0-based) in a model scene; plates and members follow from the bed and object positions.
          --arrange <n>                STL / OBJ / AMF: 0 keeps the file positions, other values arrange on the bed (as the reference CLI). Default: arrange.
          --allow-rotations <0|1>      Let the arrange rotate objects about Z. Default: 1.
          --machine-calibration <file> Machine calibration table.
          --threads <n>|auto           Worker thread count. Output never depends on it. Default: auto.
          --fixed-time <time>          Use YYYY-MM-DDTHH:MM:SSZ instead of the clock for the generated-by line.
          --overwrite                  Replace run outputs already in the output directory.
          --progress                   Print progress lines on standard error.
          --load-only                  Parse options and load configuration, then exit.
          --no-validate                Do not run the U1 validator (output must not be printed).
          --no-preview                 Do not write preview.orcapreview.
          --no-estimate                Do not write estimate.json.
          --resources <dir>            Application resource tree (message translations).
          --language <lang>            Message language. Default: English.
          --software-name <name>       Software name for the generated-by line (the U1 host must recognize it). Default: SliceCore.
          --software-version <ver>     Software version for the generated-by line. Default: the engine version.

        validate options (U1 validator on an existing G-code file, text or gzip):
          --config <file>              Configuration file (same formats as slice). Default: the G-code's config block.
          --mode full|safety-only      Rule set. Default: full.
          --machine-calibration <file> tco.calibration/1 overlay; only tightens the built-in U1 values.
          --out <file>                 Write the report to this file (replaced if present) instead of standard output.
          validate exit codes: 0 pass, 1 blocked, 2 usage or input error, 70 internal error, 130 cancelled.

        Exit codes:
          0  success
          2  usage error
          3  request outside the engine's supported range
          4  input file missing, unreadable or not importable as a model
          5  precondition failed (model or scene validation, e.g. placement out of range)
          6  output written but rejected by the U1 validator (must not be printed)
          70 internal error
          130 cancelled
        """;

    private static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();

        // SIGINT 与 SIGTERM 只请求取消，不立即终止进程。Windows 上 Ctrl-C / Ctrl-Break 经同一机制映射为 SIGINT / SIGQUIT。
        Action<PosixSignalContext> onSignal = context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        };
        using PosixSignalRegistration sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, onSignal);
        using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, onSignal);
        using PosixSignalRegistration sigquit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, onSignal);
        // 重定向时标准输出 / 标准错误一律写 UTF-8（无 BOM）：Windows 上 Console.Out 在重定向时按控制台代码页（中文系统为 936）编码，
        // 消息里的 ≥ ° × 等会写成 GBK 字节，读方按 UTF-8 解析 validate 报告即失败。直接连在控制台上时仍用 Console.Out（宽字符写屏）。
        // 不改 Console.OutputEncoding：那会改共享控制台的代码页，影响父进程。
        TextWriter stdout = Console.IsOutputRedirected ? Utf8Writer(Console.OpenStandardOutput()) : Console.Out;
        TextWriter stderr = Console.IsErrorRedirected ? Utf8Writer(Console.OpenStandardError()) : Console.Error;
        return Run(args, stdout, stderr, cancellation.Token);
    }

    internal static TextWriter Utf8Writer(Stream stream) =>
        TextWriter.Synchronized(new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true, NewLine = Environment.NewLine });

    /// <summary>可测试的入口：所有输出走传入的 writer。顶层兜底：观察到取消 → 130；任何未预期的异常 → 70，并在 stderr 打印异常类型与消息。</summary>
    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken) =>
        Run(args, stdout, stderr, PipelineBackend.Instance, cancellationToken);

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, ISliceBackend sliceBackend, CancellationToken cancellationToken) =>
        Run(args, stdout, stderr, sliceBackend, new SliceOutcome(), cancellationToken);

    /// <summary>测试接缝：同上，并由调用方给出 slice 路径的结局状态。</summary>
    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, ISliceBackend sliceBackend, SliceOutcome outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sliceBackend);
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        // slice 路径的外层兜底：已定的不回退码保持不变（SliceOutcome.Final）。
        bool slice = IsSliceInvocation(args);
        int code;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            code = Dispatch(args, stdout, stderr, sliceBackend, outcome, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryWriteLine(stderr, "cancelled.");
            code = ExitCode.Cancelled;
        }
#pragma warning disable CA1031 // 顶层兜底：任何未预期的异常都必须映射为退出码 70（说明书 8.3，D-ENG-001 2.3）
        catch (Exception ex)
#pragma warning restore CA1031
        {
            TryWriteLine(stderr, string.Create(CultureInfo.InvariantCulture, $"internal error: {ex.GetType().FullName}: {ex.Message}"));
            code = ExitCode.Internal;
        }

        return slice ? outcome.Final(code) : code;
    }

    internal static bool IsSliceInvocation(string[] args)
    {
        try
        {
            if (OptionParser.TryParse(args, CommandSpecs, out ParsedArgs line, out _))
            {
                return string.Equals(line.Command, "slice", StringComparison.Ordinal);
            }
        }
#pragma warning disable CA1031 // 解析器自身出错：按"解析失败"处理。
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        return Array.IndexOf(args, "slice") >= 0;
    }

    private static void TryWriteLine(TextWriter writer, string text)
    {
        try
        {
            writer.WriteLine(text);
        }
#pragma warning disable CA1031 // 报告错误时 stderr 本身也可能失效；退出码才是约定，不能因此再抛出
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<OptionSpec>> CommandSpecs =
        new Dictionary<string, IReadOnlyList<OptionSpec>>(StringComparer.Ordinal)
        {
            ["slice"] = SliceOptions.Specs,
            ["validate"] = ValidateCommand.Specs,
            ["collide"] = CollideCommand.Specs,
            ["inspect"] = [new("--json", false), new("--output", true), new("--threads", true)],
            ["roundtrip"] = [new("--output", true), new("--threads", true)],
            ["worker"] = Worker.WorkerCommand.Specs,
        };

    private static int Dispatch(string[] args, TextWriter stdout, TextWriter stderr, ISliceBackend sliceBackend, SliceOutcome outcome, CancellationToken cancellationToken)
    {
        if (!OptionParser.TryParse(args, CommandSpecs, out ParsedArgs line, out string? error))
        {
            stderr.WriteLine(error);
            stderr.WriteLine("Run 'slicecore --help' for usage.");
            return ExitCode.Usage;
        }

        string? threads = line.Value("--threads");
        if (threads is not null && !IsValidThreads(threads))
        {
            stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"--threads expects a positive integer or 'auto', got '{threads}'."));
            return ExitCode.Usage;
        }

        if (line.Has("--version"))
        {
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{EngineInfo.Name} {EngineInfo.Version}"));
            return ExitCode.Success;
        }

        if (line.Has("--help") || line.Command is null)
        {
            stdout.WriteLine(HelpText);
            return line.Has("--help") ? ExitCode.Success : ExitCode.Usage;
        }

        switch (line.Command)
        {
            case "slice":
                return SliceCommand.Run(line, stderr, sliceBackend, outcome, cancellationToken);
            case "validate":
                return ValidateCommand.Run(line, stdout, stderr, cancellationToken);
            case "collide":
                return CollideCommand.Run(line, stdout, stderr, cancellationToken);
            case "inspect":
                return Inspect(line, stdout, stderr, cancellationToken);
            case "roundtrip":
                return Roundtrip(line, stdout, stderr, cancellationToken);
            case "worker":
                return Worker.WorkerCommand.Run(line, stderr);
            default:
                stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Unknown command '{line.Command}'."));
                stderr.WriteLine("Run 'slicecore --help' for usage.");
                return ExitCode.Usage;
        }
    }

    internal static bool IsValidThreads(string value) =>
        string.Equals(value, "auto", StringComparison.Ordinal)
        || (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1);

    private static bool CanOpenForRead(string path)
    {
        try
        {
            using FileStream fs = File.OpenRead(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static int Inspect(ParsedArgs line, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        if (line.Positionals.Count != 1)
        {
            stderr.WriteLine("inspect expects exactly one input file.");
            return ExitCode.Usage;
        }

        string input = line.Positionals[0];
        if (!File.Exists(input) || !CanOpenForRead(input))
        {
            stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Input file not found or not readable: {input}"));
            return ExitCode.InputError;
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] json;
        SlicerNet.Core.Mdl.SummaryFailure failure;
        try
        {
            using var source = new SlicerNet.Core.Mdl.Zip.FileSource(input);
            if (source.Length < 4 || !IsZip(source))
            {
                stdout.WriteLine("unsupported: only 3MF input is implemented in this build.");
                return ExitCode.Unsupported;
            }

            json = SlicerNet.Core.Mdl.ModelSummary.Inspect(source, Path.GetFileName(input), out failure);
        }
        catch (SlicerNet.Core.Mdl.ThreeMf.ImportNotSupportedException e)
        {
            stdout.WriteLine("unsupported: " + e.Message);
            return ExitCode.Unsupported;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (line.Value("--output") is string outputFile)
        {
            File.WriteAllBytes(outputFile, json);
        }
        else
        {
            stdout.Write(System.Text.Encoding.UTF8.GetString(json));
        }

        return failure switch
        {
            SlicerNet.Core.Mdl.SummaryFailure.Import => ExitCode.InputError,
            SlicerNet.Core.Mdl.SummaryFailure.Placement => ExitCode.Precondition,
            _ => ExitCode.Success,
        };
    }

    private static int Roundtrip(ParsedArgs line, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? output = line.Value("--output");
        if (line.Positionals.Count != 1 || output is null)
        {
            stderr.WriteLine("roundtrip expects one input file and --output <file.3mf>.");
            return ExitCode.Usage;
        }

        string input = line.Positionals[0];
        if (!File.Exists(input) || !CanOpenForRead(input))
        {
            stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Input file not found or not readable: {input}"));
            return ExitCode.InputError;
        }

        using var source = new SlicerNet.Core.Mdl.Zip.FileSource(input);
        if (!IsZip(source))
        {
            stdout.WriteLine("unsupported: only 3MF input is implemented in this build.");
            return ExitCode.Unsupported;
        }

        SlicerNet.Core.Mdl.Scene? scene;
        try
        {
            scene = SlicerNet.Core.Mdl.ThreeMf.ThreeMfImporter.TryImport(source, out SlicerNet.Core.Mdl.ImportError? error);
            if (scene is null)
            {
                stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"import error {error!.Code}: {error.Text.Text}"));
                return ExitCode.InputError;
            }
        }
        catch (SlicerNet.Core.Mdl.ThreeMf.ImportNotSupportedException e)
        {
            stdout.WriteLine("unsupported: " + e.Message);
            return ExitCode.Unsupported;
        }

        cancellationToken.ThrowIfCancellationRequested();
        string full = Path.GetFullPath(output);
        string temp = Path.Combine(Path.GetDirectoryName(full)!, "." + Path.GetFileName(full) + ".tmp");
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                SlicerNet.Core.Mdl.ImportError? werr = SlicerNet.Core.Mdl.ThreeMf.ThreeMfWriter.TryWrite(scene, fs);
                if (werr is not null)
                {
                    stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"write error {werr.Code}: {werr.Message}"));
                    fs.Close();
                    File.Delete(temp);
                    return ExitCode.InputError;
                }

                fs.Flush(true);
            }

            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return ExitCode.Success;
    }

    private static bool IsZip(SlicerNet.Core.Mdl.Zip.FileSource source)
    {
        Span<byte> sig = stackalloc byte[4];
        source.ReadExactly(0, sig);
        return sig[0] == 0x50 && sig[1] == 0x4B && sig[2] == 0x03 && sig[3] == 0x04;
    }
}
