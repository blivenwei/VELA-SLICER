using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core;
using SlicerNet.Core.Config;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Validation;
using SlicerNet.Core.Validation.Rules;

namespace SlicerNet.Cli;

/// <summary><c>slice</c> 子命令：用法检查、生成时刻、输出目录预检 / 暂存 / 原子移入、失败写出规则、CLI 警告、<c>report.json</c>、退出码。运行后端为 <see cref="PipelineBackend"/>。</summary>
internal static class SliceCommand
{
    internal const string PipelineUnavailableCode = "E-SUP-PIPELINE-UNAVAILABLE";

    public static int Run(ParsedArgs args, TextWriter stderr, CancellationToken cancellationToken) =>
        Run(args, stderr, PipelineBackend.Instance, new SliceOutcome(), cancellationToken);

    /// <summary>测试注入：在 slice 路径进入任何关口之前调用（外层兜底的门禁）；为 null 时不调用。</summary>
    internal static readonly AsyncLocal<Action?> FaultBeforeGate = new();

    /// <summary>可注入运行后端的入口（测试锁住各退出码的写出文件集；流水线接入后由真实后端代替）。</summary>
    internal static int Run(ParsedArgs args, TextWriter stderr, ISliceBackend backend, SliceOutcome outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        FaultBeforeGate.Value?.Invoke();

        // 退出码按各自的本义（2、4、3、6、70）。已定的不回退结局（5、E-SAFETY-REJECT）在写报告或标准错误时出的异常保留已定的码。
        try
        {
            return RunCore(args, stderr, backend, outcome, cancellationToken);
        }
        catch (Exception e) when (!(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            if (outcome.Decided is int decided)
            {
                return decided;
            }

            Exception cause = e is BackendFailedException { InnerException: { } inner } ? inner : e;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
            throw;
        }
    }

    private static int RunCore(ParsedArgs args, TextWriter stderr, ISliceBackend backend, SliceOutcome outcome, CancellationToken cancellationToken)
    {
        // 用法检查全部在触碰文件系统之前完成。参数不成立或输出目录已有产品而未给 --overwrite 时只写标准错误，不写文件。
        if (!SliceOptions.TryCreate(args, ProjectConfig.HasProjectSettings, out SliceOptions? options, out string? error))
        {
            return Usage(stderr, error!);
        }

        string? existing = OutputStaging.CheckExisting(options!.OutDir, options.Overwrite);
        if (existing is not null)
        {
            return Usage(stderr, existing);
        }

        // 覆盖运行：在读入任何输入之前删除上一次的产品文件集；--load-only 不读输入、不写文件，不删。
        if (options.Overwrite && !options.LoadOnly)
        {
            OutputStaging.DeleteProducts(options.OutDir);
        }

        DateTime generated = options.FixedTime ?? ReadClockOnce();

        IReadOnlyList<CliWarning> cliWarnings = CollectCliWarnings(options, stderr);
        cancellationToken.ThrowIfCancellationRequested();

        // --load-only：只完成参数解析即退出。带 --machine-calibration 时照常读入该文件，读不到按配置阶段错误（4）；CALIBRATION_FILE_UNSUPPORTED 属 P2，不判。
        if (options.LoadOnly)
        {
            if (options.MachineCalibration is not null)
            {
                try
                {
                    _ = File.ReadAllBytes(options.MachineCalibration);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // --load-only 不写文件。
                    var io = RunError.Io("cannot read machine calibration file: " + Path.GetFileName(options.MachineCalibration));
                    stderr.WriteLine("error " + io.Code + " " + io.Message);
                    return ExitCode.InputError;
                }
            }

            return ExitCode.Success;
        }

        // 缺省原生而 snclipper 不可用时，在读入任何输入之前报 E-GEO-NATIVE（前置条件，退出码 5），不退回托管；显式托管（SLICERNET_GEO_NATIVE=0）时不探测。
        if (Core.Geo.GeoBackendSelection.NativeLoadError is { } nativeError)
        {
            RunError[] nat = [new RunError(nativeError.Code, nativeError.Message)];
            return Finish(options, stderr, ExitCode.Precondition, null, generated, nat, cancellationToken);
        }

        // 4. 读模型字节（不可读 → 4）。
        byte[] model;
        try
        {
            model = File.ReadAllBytes(options.Input);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 超过一个字节数组的容量（约 2 GB）时在原句后注明"文件太大"（同 import 的 fileBytes 句），退出码不变。
            string why = e is IOException && new FileInfo(options.Input) is { Exists: true, Length: > Core.Session.DocumentImport.MaxFileBytes } big
                ? " (" + Core.Session.DocumentImport.FileTooLarge(big.Length) + ")" : string.Empty;
            RunError[] io = [RunError.Io("cannot read input file: " + Path.GetFileName(options.Input) + why)];
            return Finish(options, stderr, ExitCode.InputError, null, generated, io, cancellationToken);
        }

        // --config 与 --machine-calibration 文件各读一次（不可读 → 4）：配置字节交后端，二者的 SHA-256 进 report.json。
        byte[]? configFile = null;
        byte[]? calibration = null;
        try
        {
            if (options.ConfigFile is not null)
            {
                configFile = File.ReadAllBytes(options.ConfigFile);
            }

            if (options.MachineCalibration is not null)
            {
                calibration = File.ReadAllBytes(options.MachineCalibration);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            string which = configFile is null && options.ConfigFile is not null ? "config file: " + Path.GetFileName(options.ConfigFile) : "machine calibration file: " + Path.GetFileName(options.MachineCalibration);
            RunError[] io = [RunError.Io("cannot read " + which)];
            var readInputs = new ReportInputs(options, Path.GetFileName(options.Input), model);
            return Finish(options, stderr, ExitCode.InputError, readInputs, generated, io, cancellationToken);
        }

        // --object-configs：读不到 → 4；形状不合 → 用法错误 2，不写文件。
        if (options.ObjectConfigsFile is not null)
        {
            byte[] edits;
            try
            {
                edits = File.ReadAllBytes(options.ObjectConfigsFile);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                RunError[] io = [RunError.Io("cannot read object configs file: " + Path.GetFileName(options.ObjectConfigsFile))];
                return Finish(options, stderr, ExitCode.InputError, new ReportInputs(options, Path.GetFileName(options.Input), model), generated, io, cancellationToken);
            }

            if (Core.Pipeline.ObjectConfigEdits.Parse(edits, out string? editError) is not { } parsed)
            {
                return Usage(stderr, editError!);
            }

            options = options with { ObjectConfigs = parsed };
        }

        // --dimension-calibration：读不了或不合都不是用法错误，整张表不用（table-invalid），照不带表切片。
        if (options.DimensionCalibrationFile is not null)
        {
            Core.Pipeline.DimensionCalibrationTable read;
            try
            {
                read = Core.Pipeline.DimensionCalibrationTable.Read(File.ReadAllBytes(options.DimensionCalibrationFile));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                read = Core.Pipeline.DimensionCalibrationTable.Invalid("unreadable");
            }

            options = options with { DimensionCalibration = read };
        }

        // --gcode-thumbnail：读不到 → 4；不是 PNG → 用法错误 2，不写文件。
        if (options.GcodeThumbnailFiles.Count > 0)
        {
            var pictures = new List<Core.GCode.GcodeThumbnail>(options.GcodeThumbnailFiles.Count);
            foreach (string file in options.GcodeThumbnailFiles)
            {
                byte[] png;
                try
                {
                    png = File.ReadAllBytes(file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    RunError[] io = [RunError.Io("cannot read G-code thumbnail: " + Path.GetFileName(file))];
                    return Finish(options, stderr, ExitCode.InputError, new ReportInputs(options, Path.GetFileName(options.Input), model), generated, io, cancellationToken);
                }

                if (!Core.GCode.GcodeThumbnails.TryReadPngSize(png, out int width, out int height))
                {
                    return Usage(stderr, "--gcode-thumbnail expects a PNG file: " + Path.GetFileName(file));
                }

                pictures.Add(new Core.GCode.GcodeThumbnail(width, height, png));
            }

            options = options with { GcodeThumbnails = pictures };
        }

        cancellationToken.ThrowIfCancellationRequested();
        var inputs = new ReportInputs(options, Path.GetFileName(options.Input), model, configFile, calibration);

        // 5–7. 一次完整尝试：后端运行加 U1 校验器。不带套用表（或表已作废）时只有这一次。
        if (options.DimensionCalibration is not { Problem: null } table)
        {
            return Attempt(options, stderr, backend, model, configFile, calibration, generated, cliWarnings, cancellationToken).Complete(options, stderr, inputs, generated, outcome, cancellationToken);
        }

        // 带可用的表：这一次没成功且不能证明表没改变作业时，不带表从头再做一次完整尝试，以它的结局为准（挪塔、校验状态都不沿用），回报按兜底写。取消照旧直接抛出，不重切。
        AttemptResult first;
        try
        {
            first = Attempt(options, stderr, backend, model, configFile, calibration, generated, cliWarnings, cancellationToken);
        }
        catch (Exception e) when (!(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            first = AttemptResult.Thrown(e, null);
        }

        if (first.Succeeded || first.ProvenUnchanged)
        {
            return first.Complete(options, stderr, inputs, generated, outcome, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        SliceOptions fallback = options with { DimensionCalibration = null, DimensionCalibrationFallback = (table, first.FailureCode) };
        return Attempt(fallback, stderr, backend, model, configFile, calibration, generated, cliWarnings, cancellationToken).Complete(fallback, stderr, inputs, generated, outcome, cancellationToken);
    }

    /// <summary>一次完整尝试：运行后端，按结果类别定结局，成功时再运行 U1 校验器。只定结局、不写任何文件；内部错误（后端异常、后端报 70 或 6）以异常交出。</summary>
    private static AttemptResult Attempt(SliceOptions options, TextWriter stderr, ISliceBackend backend, byte[] model, byte[]? configFile, byte[]? calibration, DateTime generated,
        IReadOnlyList<CliWarning> cliWarnings, CancellationToken cancellationToken)
    {
        // 校验与 G-code 定稿之后的工作（P9 余下部分、P10 等）流水重叠：定稿时在后台先校验，后端成功后在原位置取用（字节不同则重算）；没有取用的在本次尝试结束前停下并等它结束。只改先后，结论与输出次序不变。
        EarlyValidation? early = options.Validate ? new EarlyValidation() : null;
        try
        {
            return AttemptCore(options, stderr, backend, model, configFile, calibration, generated, cliWarnings, early, cancellationToken);
        }
        finally
        {
            early?.Dispose();
        }
    }

    private static AttemptResult AttemptCore(SliceOptions options, TextWriter stderr, ISliceBackend backend, byte[] model, byte[]? configFile, byte[]? calibration, DateTime generated,
        IReadOnlyList<CliWarning> cliWarnings, EarlyValidation? early, CancellationToken cancellationToken)
    {
        // 读入模型后才能判定的用法错误（盘号越界、--set 与盘级同键等）以 2 返回或抛 ConfigUsageException：不写任何文件。内部错误原样抛出（顶层 70）。
        BackendResult r;
        try
        {
            r = backend.Run(options, model, configFile, generated, cliWarnings, calibration, early is null ? null : early.Start, cancellationToken);
        }
        catch (ConfigUsageException e)
        {
            return AttemptResult.Usage(e.Message, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (r.ExitCode == ExitCode.Usage)
        {
            if (r.Products is { Count: > 0 })
            {
                throw new InvalidOperationException("product files must not be written for exit code 2");
            }

            return AttemptResult.Usage(r.Errors.Count > 0 ? r.Errors[0].Message : "usage error reported by the slicing backend", r);
        }

        // 后端以结果形式给出的内部错误（P1 出口的 70，如 STL 施加 T 后仍沉入）：与后端异常同样交顶层（70），原错误照原样带出。
        if (r.ExitCode == ExitCode.Internal)
        {
            return AttemptResult.Thrown(new InvalidOperationException(r.Errors.Count > 0 ? r.Errors[0].Code + " " + r.Errors[0].Message : "internal error reported by the slicing backend"), r);
        }

        // 6 只由 CLI 的校验结果得出；后端的结果类别只有 0/3/4/5。
        if (r.ExitCode == ExitCode.ValidationFailed)
        {
            throw new InvalidOperationException("backend reported exit code 6; only the CLI validator decides validation failure");
        }

        if (r.ExitCode != ExitCode.Success)
        {
            // 已是不回退的结局（5、E-SAFETY-REJECT）：写报告失败也保留原退出码，不落到可回退的 70。
            bool keeping = r.ExitCode == ExitCode.Precondition || (r.Errors.Count > 0 && string.Equals(r.Errors[0].Code, "E-SAFETY-REJECT", StringComparison.Ordinal));
            return AttemptResult.Finished(r.ExitCode, r.Errors, r.Products, r, keeping);
        }

        SliceProgress.Report(SliceProgress.CollectingPercent, SliceProgress.CollectingSliceResults);
        List<KeyValuePair<string, byte[]>> products = CheckProducts(r.Products);
        int exitCode = ExitCode.Success;
        IReadOnlyList<RunError> errors = r.Errors;
        string? summary = null;
        if (options.Validate)
        {
            // 产品去掉了配置块时（gcode_skip_config_block）校验未去掉的字节：校验器只收带配置块的文件。
            ValidationReport report = early?.Take(products, r.EffectiveConfig, r.ValidationGcode)
                ?? (r.ValidationGcode is { } vg ? RunValidator(vg, r.EffectiveConfig, CancellationToken.None) : RunValidator(products, r.EffectiveConfig));
            cancellationToken.ThrowIfCancellationRequested();
            products.Add(new KeyValuePair<string, byte[]>(OutputStaging.Validation, ValidationReportWriter.ToUtf8(report)));

            SlicerNet.Core.GCode.TcoHeader.Finalize(products.Find(p => string.Equals(p.Key, OutputStaging.Gcode, StringComparison.Ordinal)).Value, r.TcoTowerJson, report, SlicerNet.Core.Machine.MachineCalibration.Label(calibration));
            using (var lines = new StringWriter() { NewLine = stderr.NewLine })
            {
                ValidateCommand.WriteSummary(lines, report, withErrorLine: false);
                summary = lines.ToString();
            }

            if (!report.Pass)
            {
                exitCode = ExitCode.ValidationFailed;
                errors = [ValidateCommand.BlockedRecord(report)];
            }
        }

        return AttemptResult.Finished(exitCode, errors, products, r, false) with { ValidationSummary = summary };
    }

    private sealed record AttemptResult(int Exit, IReadOnlyList<RunError> Errors, IReadOnlyList<KeyValuePair<string, byte[]>>? Products, BackendResult? Backend, bool Keeping,
        string? UsageMessage, System.Runtime.ExceptionServices.ExceptionDispatchInfo? Exception)
    {
        /// <summary>校验器的摘要行（标准错误；写出时才输出，丢弃的尝试不输出）。</summary>
        public string? ValidationSummary { get; init; }

        public static AttemptResult Finished(int exitCode, IReadOnlyList<RunError> errors, IReadOnlyList<KeyValuePair<string, byte[]>>? products, BackendResult backend, bool keeping) =>
            new(exitCode, errors, products, backend, keeping, null, null);

        public static AttemptResult Usage(string message, BackendResult? backend) => new(ExitCode.Usage, [], null, backend, false, message, null);

        public static AttemptResult Thrown(Exception e, BackendResult? backend) =>
            new(ExitCode.Internal, [], null, backend, false, null, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e));

        /// <summary>成功（0）。</summary>
        public bool Succeeded => Exception is null && UsageMessage is null && Exit == ExitCode.Success;

        /// <summary>能证明套用表没有改变作业（表作废，或没有要写的键、判定与不带表相同）：失败也不重切。</summary>
        public bool ProvenUnchanged => Backend?.DimCal is { ProvenUnchanged: true };

        public string FailureCode =>
            Backend?.DimCal is { InternalMismatch: true } ? Core.Pipeline.DimensionCalibrationReport.InternalMismatchReason
            : UsageMessage is not null ? "E-CLI-USAGE"
            : Exception is not null ? (Backend is { Errors.Count: > 0 } b ? b.Errors[0].Code : "E-INTERNAL")
            : Errors.Count > 0 ? Errors[0].Code
            : "exit-" + Exit.ToString(CultureInfo.InvariantCulture);

        /// <summary>按结局写出（或抛出 / 报用法错误），返回退出码。</summary>
        public int Complete(SliceOptions options, TextWriter stderr, ReportInputs inputs, DateTime generated, SliceOutcome outcome, CancellationToken cancellationToken)
        {
            Exception?.Throw();
            if (UsageMessage is not null)
            {
                return SliceCommand.Usage(stderr, UsageMessage);
            }

            if (ValidationSummary is not null)
            {
                stderr.Write(ValidationSummary);
            }

            return Keeping
                ? FinishKeeping(options, stderr, Exit, inputs, generated, Errors, Backend!, outcome, cancellationToken)
                : Finish(options, stderr, Exit, inputs, generated, Errors, cancellationToken, Products, Backend);
        }
    }

    private static int FinishKeeping(SliceOptions options, TextWriter stderr, int exitCode, ReportInputs inputs, DateTime generated, IReadOnlyList<RunError> errors, BackendResult backend, SliceOutcome outcome, CancellationToken cancellationToken)
    {
        outcome.Decided = exitCode; // 结局先定，后做 IO
        try
        {
            // 产品文件照交 Finish：后端对 5 / 安全拒绝交来产品属引擎缺陷，Finish 照常拒写（不写任何文件），这里捕获后仍以原退出码结束。
            return Finish(options, stderr, exitCode, inputs, generated, errors, cancellationToken, backend.Products, backend);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // 不回退的结局不得因写报告失败而变成可回退的 70。
        catch (Exception e)
#pragma warning restore CA1031
        {
            TryWriteLine(stderr, "error " + (errors.Count > 0 ? errors[0].Code + " " + errors[0].Message : "exit " + exitCode.ToString(CultureInfo.InvariantCulture))
                + " (report.json not written: " + e.GetType().Name + ": " + e.Message + ")");
            return exitCode;
        }
    }

    private static void TryWriteLine(TextWriter stderr, string line)
    {
        try
        {
            stderr.WriteLine(line);
        }
#pragma warning disable CA1031 // 标准错误写失败只丢这一行。
        catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary><c>slice</c> 内部校验：<c>full</c> 模式，后端给出生效配置时以它为 <c>configIni</c>，否则取 G-code 配置块。校验器报输入错误是引擎缺陷 → 抛出（顶层 70）。</summary>
    private static ValidationReport RunValidator(List<KeyValuePair<string, byte[]>> products, byte[]? effectiveConfig) =>
        RunValidator(products.Find(p => string.Equals(p.Key, OutputStaging.Gcode, StringComparison.Ordinal)).Value, effectiveConfig, CancellationToken.None);

    private static ValidationReport RunValidator(byte[] gcode, byte[]? effectiveConfig, CancellationToken cancellationToken)
    {
        try
        {
            // 直接读产品数组，不先拷贝；令牌只供丢弃提前校验。
            return U1Validator.ValidateOwn(gcode, ValidationMode.Full, effectiveConfig, cancellationToken);
        }
        catch (ValidationInputException e)
        {
            throw new InvalidOperationException("U1 validator rejected the engine's own output as input: " + e.Message, e);
        }
    }

    /// <summary>提前开始的 U1 校验（G-code 定稿即起跑）。后台任务自己捕获异常，<see cref="Take"/> 在原校验位置返回结论或重抛原异常；不取用的一律取消并等它结束（<see cref="Discard"/>）。</summary>
    private sealed class EarlyValidation : IDisposable
    {
        private CancellationTokenSource? _cts;
        private byte[]? _gcode;
        private System.Threading.Tasks.Task<(ValidationReport? Report, System.Runtime.ExceptionServices.ExceptionDispatchInfo? Error)>? _task;

        /// <summary>在后台起跑；同一次尝试已有前一份时先丢弃（只核对最后一份）。</summary>
        public void Start(byte[] gcode)
        {
            Discard();
            var cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            _cts = cts;
            _gcode = gcode;
            _task = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    return ((ValidationReport?)RunValidator(gcode, null, token), (System.Runtime.ExceptionServices.ExceptionDispatchInfo?)null);
                }
#pragma warning disable CA1031 // 异常在原校验位置重抛（Take），这里只捕获、不吞掉。
                catch (Exception e)
#pragma warning restore CA1031
                {
                    return (null, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e));
                }
            });
        }

        /// <summary>后台校验所用字节与最终 output.gcode 逐字节相同、且没有另给生效配置时返回其结论；否则丢弃后台校验并返回 null，由调用方照原样校验。</summary>
        public ValidationReport? Take(List<KeyValuePair<string, byte[]>> products, byte[]? effectiveConfig, byte[]? validationGcode)
        {
            byte[] gcode = validationGcode ?? products.Find(p => string.Equals(p.Key, OutputStaging.Gcode, StringComparison.Ordinal)).Value;
            if (_task is not { } task || effectiveConfig is not null || _gcode is null || !gcode.AsSpan().SequenceEqual(_gcode))
            {
                Discard();
                return null;
            }

            (ValidationReport? report, System.Runtime.ExceptionServices.ExceptionDispatchInfo? error) = task.Result;
            Discard(); // 已结束：只释放
            error?.Throw();
            return report;
        }

        /// <summary>取消本地令牌（未结束时）、等后台结束，结果与异常丢弃；没有起跑时什么也不做。</summary>
        public void Discard()
        {
            if (_task is { } task)
            {
                if (!task.IsCompleted)
                {
                    _cts!.Cancel();
                }

                task.Wait(); // 后台自己捕获全部异常，这里不抛
            }

            _task = null;
            _gcode = null;
            _cts?.Dispose();
            _cts = null;
        }

        public void Dispose() => Discard();
    }

    private static int Finish(SliceOptions options, TextWriter stderr, int exitCode, ReportInputs? inputs, DateTime generated, IReadOnlyList<RunError> errors, CancellationToken cancellationToken, IReadOnlyList<KeyValuePair<string, byte[]>>? products = null, BackendResult? backend = null)
    {
        if (exitCode is ExitCode.Internal or ExitCode.Cancelled or ExitCode.Usage)
        {
            throw new InvalidOperationException("Finish must not be reached for exit code " + exitCode.ToString(CultureInfo.InvariantCulture));
        }

        bool productsAllowed = exitCode is ExitCode.Success or ExitCode.ValidationFailed;
        if (!productsAllowed && products is { Count: > 0 })
        {
            throw new InvalidOperationException("product files must not be written for exit code " + exitCode.ToString(CultureInfo.InvariantCulture));
        }

        // 成功（0 / 6）时核对产品集：不合格一律内部错误（70），不写任何文件。
        // 0 / 6 的产品集已在 Run 中核对（validation.json 由 CLI 加入，不经后端白名单）。
        IReadOnlyList<KeyValuePair<string, byte[]>> checkedProducts = productsAllowed ? products ?? [] : [];

        // 退出码 6：G-code 不写为 output.gcode，改名 output.gcode.rejected，字节不变（红线类，只收紧）。
        // 写盘名只用常量；改名后再核对一次：6 时不得留下 output.gcode，0 时不得出现 .rejected。
        if (exitCode == ExitCode.ValidationFailed)
        {
            checkedProducts = [.. checkedProducts.Select(p => string.Equals(p.Key, OutputStaging.Gcode, StringComparison.Ordinal)
                ? new KeyValuePair<string, byte[]>(OutputStaging.GcodeRejected, p.Value)
                : p)];
        }

        string forbidden = exitCode == ExitCode.ValidationFailed ? OutputStaging.Gcode : OutputStaging.GcodeRejected;
        if (checkedProducts.Any(p => string.Equals(p.Key, forbidden, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("'" + forbidden + "' must not be written for exit code " + exitCode.ToString(CultureInfo.InvariantCulture));
        }

        OutputStaging staging = OutputStaging.Begin(options.OutDir);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (KeyValuePair<string, byte[]> p in checkedProducts)
            {
                staging.Write(p.Key, p.Value);
            }

            byte[]? warnings = productsAllowed ? checkedProducts.FirstOrDefault(p => string.Equals(p.Key, OutputStaging.Warnings, StringComparison.Ordinal)).Value : null;
            byte[] report = RunReport.Write(exitCode, inputs ?? new ReportInputs(options, Path.GetFileName(options.Input), null), errors, backend, warnings);
            staging.Write(OutputStaging.Report, report);

            staging.Write(OutputStaging.BuildInfo, BuildInfo.Write(generated, options.Threads));
            cancellationToken.ThrowIfCancellationRequested();
            staging.Commit(options.Overwrite);
        }
        catch
        {
            staging.Discard();
            throw;
        }

        if (productsAllowed)
        {
            byte[]? warningsJson = checkedProducts.FirstOrDefault(p => string.Equals(p.Key, OutputStaging.Warnings, StringComparison.Ordinal)).Value;
            if (warningsJson is not null)
            {
                WriteWarningSummary(stderr, warningsJson);
            }
        }

        if (errors.Count > 0)
        {
            stderr.WriteLine("error " + errors[0].Code + " " + errors[0].Message);
        }

        return exitCode;
    }

    /// <summary>每个警告码一行 <c>warning &lt;code&gt; count=&lt;n&gt; first=&lt;层号&gt;/&lt;行号&gt;</c>，从 <c>warnings.json</c>
    /// 同一数据生成；<c>first</c> 不适用时写 <c>-</c>。</summary>
    internal static void WriteWarningSummary(TextWriter stderr, byte[] warningsJson)
    {
        using var doc = JsonDocument.Parse(warningsJson);
        foreach (JsonElement w in doc.RootElement.GetProperty("warnings").EnumerateArray())
        {
            string layer = "-";
            string line = "-";
            foreach (JsonElement o in w.GetProperty("occurrences").EnumerateArray())
            {
                if (o.TryGetProperty("layer", out JsonElement l))
                {
                    layer = l.GetRawText();
                }

                if (o.TryGetProperty("line", out JsonElement n))
                {
                    line = n.GetRawText();
                }

                break;
            }

            stderr.WriteLine("warning " + w.GetProperty("code").GetString() + " count=" + w.GetProperty("count").GetRawText() + " first=" + layer + "/" + line);
        }
    }

    /// <summary>
    /// 核对后端交来的产品集：非空；每个名字逐字属于 <see cref="OutputStaging.BackendProductNames"/>、不重名；必有非空的 <c>output.gcode</c>。
    /// 返回以白名单常量为键的副本——后端给的名字字符串从不进入路径拼接。任何一项不满足 → 抛出（顶层映射为 70）。
    /// </summary>
    private static List<KeyValuePair<string, byte[]>> CheckProducts(IReadOnlyList<KeyValuePair<string, byte[]>>? products)
    {
        if (products is null || products.Count == 0)
        {
            throw new InvalidOperationException("successful run produced no product files");
        }

        var result = new List<KeyValuePair<string, byte[]>>(products.Count);
        bool hasGcode = false;
        foreach (KeyValuePair<string, byte[]> p in products)
        {
            string? name = null;
            foreach (string allowed in OutputStaging.BackendProductNames)
            {
                if (string.Equals(p.Key, allowed, StringComparison.Ordinal))
                {
                    name = allowed;
                    break;
                }
            }

            if (name is null)
            {
                throw new InvalidOperationException("backend offered a product file name outside the product file set");
            }

            foreach (KeyValuePair<string, byte[]> q in result)
            {
                if (string.Equals(q.Key, name, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("backend offered product file '" + name + "' twice");
                }
            }

            ArgumentNullException.ThrowIfNull(p.Value);
            if (string.Equals(name, OutputStaging.Gcode, StringComparison.Ordinal))
            {
                if (p.Value.Length == 0)
                {
                    throw new InvalidOperationException("successful run produced an empty G-code file");
                }

                hasGcode = true;
            }

            result.Add(new KeyValuePair<string, byte[]>(name, p.Value));
        }

        if (!hasGcode)
        {
            throw new InvalidOperationException("successful run produced no G-code");
        }

        if (!result.Exists(p => string.Equals(p.Key, OutputStaging.Warnings, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("successful run produced no warnings.json");
        }

        return result;
    }

    /// <summary>CLI 发出的警告：每条在标准错误写一行，同一条按同一顺序进入返回的列表，交给后端并入 <c>warnings.json</c>。顺序：W-CLI-002，然后语言（W-CLI-004）。</summary>
    internal static IReadOnlyList<CliWarning> CollectCliWarnings(SliceOptions options, TextWriter stderr)
    {
        var list = new List<CliWarning>();
        void Emit(WarningCode code, SlicerNet.Core.Messages.MessageText message)
        {
            stderr.WriteLine("warning " + code.Code + " " + message.Text);
            list.Add(new CliWarning(code, message));
        }

        if (!options.Validate)
        {
            Emit(CliWarnings.TransitionSwitch, SlicerNet.Core.Messages.MessageTable.Text("W-CLI-002.no_validate"));
        }

        if (!options.Preview)
        {
            Emit(CliWarnings.TransitionSwitch, SlicerNet.Core.Messages.MessageTable.Text("W-CLI-002.no_preview"));
        }

        if (!options.Estimate)
        {
            // "出厂表未用于估算"不写：收下的表只给 TCO 头标签与写回的 M73 / 预计时间，
            // 不收即 CALIBRATION_FILE_UNSUPPORTED，不会被悄悄忽略。
            Emit(CliWarnings.TransitionSwitch, SlicerNet.Core.Messages.MessageTable.Text("W-CLI-002.no_estimate"));
        }

        string? language = options.Language;
        if (language is not null && !SliceOptions.IsEnglish(language))
        {
            Emit(CliWarnings.LanguageNotTranslated, SlicerNet.Core.Messages.MessageTable.Text("W-CLI-004", ("language", language)));
        }

        return list;
    }

    private static int Usage(TextWriter stderr, string message)
    {
        stderr.WriteLine("error usage " + message);
        stderr.WriteLine("Run 'slicecore --help' for usage.");
        return ExitCode.Usage;
    }

#pragma warning disable RS0030 // 唯一的时钟读取点（ADR-004 P1-9 豁免；S-CLI-001 3.2.7）
    private static DateTime ReadClockOnce() => DateTime.UtcNow;
#pragma warning restore RS0030
}

/// <summary>一次运行后端的结果：退出码（0/2/3/4/5；6 只由 CLI 的校验结果得出，70、130 以异常表示）、错误记录、产品文件（只在 0 时有，必含 <c>output.gcode</c> 与 <c>warnings.json</c>，不含
/// <c>validation.json</c>）、可选的生效配置（<c>key = value</c> 单行文本，供 CLI 运行校验器），以及 report.json 的 support / validation / import 三段。</summary>
internal sealed record BackendResult(
    int ExitCode,
    IReadOnlyList<RunError> Errors,
    IReadOnlyList<KeyValuePair<string, byte[]>>? Products = null,
    byte[]? EffectiveConfig = null,
    SupportResult? Support = null,
    SceneValidationResult? Validation = null,
    BackendImport? Import = null,
    BackendConflict? Conflict = null,
    string? TcoTowerJson = null,
    byte[]? ValidationGcode = null,
    Core.ToolChange.TowerRelocation? TowerRelocation = null,
    Core.Pipeline.ShrinkReport? Shrinkage = null,
    BackendDimCal? DimCal = null,
    string? OutputName = null,
    string? OutputNamePattern = null);

/// <summary>尺寸校准的后端结论：回报、能否证明套用表没有改变作业（失败时据此决定是否不带表重切）、校准路径自身是否内部不一致（兜底原因 <c>internal-mismatch</c>）。</summary>
internal sealed record BackendDimCal(Core.Pipeline.DimensionCalibrationReport? Report, bool ProvenUnchanged, bool InternalMismatch);

/// <summary>report.json 的 <c>conflict</c>：P7c 的第一处路径冲突，物体序号已换算为报给调用方的序号（不限盘为去物体之前的序号，限盘为整个场景的序号；塔与裙边为 null）。</summary>
internal sealed record BackendConflict(string Object1, string Object2, long HeightNm, int Layer, int? Object1Index, int? Object2Index);

/// <summary>后端以内部错误结束（顶层 70）。</summary>
internal sealed class BackendFailedException(Exception inner)
    : Exception("slicing backend failed: " + inner.Message, inner)
{
}

/// <summary>report.json 的 <c>import</c> 段来源：物体数与三角形数、模型导入报告（字段不写出）、配置导入报告。<c>fileBytes</c> 由 CLI 取模型字节数。</summary>
internal sealed record BackendImport(int ObjectCount, long TriangleCount, SlicerNet.Core.Mdl.ImportReport Model, SlicerNet.Core.Config.ImportReport Config);

internal interface ISliceBackend
{
    public BackendResult Run(SliceOptions options, byte[] model, byte[]? configFile, DateTime generatedUtc, IReadOnlyList<CliWarning> cliWarnings, byte[]? machineCalibration, CancellationToken cancellationToken);

    /// <summary>
    /// 同上，另在 G-code 定稿时以定稿字节调用 <paramref name="gcodeFinalized"/>（流水重叠，见 <c>SliceRequest.GcodeFinalized</c>）。
    /// 不支持的后端照常运行、不调用。
    /// </summary>
    public BackendResult Run(SliceOptions options, byte[] model, byte[]? configFile, DateTime generatedUtc, IReadOnlyList<CliWarning> cliWarnings, byte[]? machineCalibration, Action<byte[]>? gcodeFinalized, CancellationToken cancellationToken) =>
        Run(options, model, configFile, generatedUtc, cliWarnings, machineCalibration, cancellationToken);
}

/// <summary>不可用的后端：一律不支持（3），"不确定时一律回退"。测试与回退用。</summary>
internal sealed class UnavailableBackend : ISliceBackend
{
    public static readonly UnavailableBackend Instance = new();

    public BackendResult Run(SliceOptions options, byte[] model, byte[]? configFile, DateTime generatedUtc, IReadOnlyList<CliWarning> cliWarnings, byte[]? machineCalibration, CancellationToken cancellationToken) =>
        new(ExitCode.Unsupported, [RunError.Of(SliceCommand.PipelineUnavailableCode, Core.Messages.MessageTable.Text("E-SUP-PIPELINE-UNAVAILABLE"))]);
}

/// <summary>report.json 中的一条错误记录；<paramref name="Text"/> 为消息表条目代入参数后的消息，给出时另写 message_id 与 params。</summary>
internal sealed record RunError(string Code, string Message, Core.Messages.MessageText? Text = null)
{
    /// <summary>消息为表条目渲染文本的错误记录。</summary>
    public static RunError Of(string code, Core.Messages.MessageText text) => new(code, text.Text, text);

    public static RunError Io(string detail) =>
        Of("E-IO", Core.Messages.MessageTable.Text("E-IO.detail", ("part", null), ("position", null), ("detail", detail)));
}

internal sealed class ReportInputs
{
    public ReportInputs(SliceOptions options, string modelFileName, byte[]? model, byte[]? configFile = null, byte[]? calibration = null)
    {
        Options = options;
        ModelFileName = modelFileName;
        if (model is not null)
        {
            ModelSha256 = Convert.ToHexStringLower(SHA256.HashData(model));
            ModelByteCount = model.LongLength;
        }

        if (configFile is not null)
        {
            ConfigSha256 = Convert.ToHexStringLower(SHA256.HashData(configFile));
        }

        if (calibration is not null)
        {
            CalibrationSha256 = Convert.ToHexStringLower(SHA256.HashData(calibration));
        }
    }

    public string? ConfigSha256 { get; }

    public string? CalibrationSha256 { get; }

    public SliceOptions Options { get; }

    public string ModelFileName { get; }

    public string? ModelSha256 { get; }

    public long ModelByteCount { get; }
}

internal static class ProjectConfig
{
    public const string EntryName = "Metadata/project_settings.config";

    public static bool HasProjectSettings(string path)
    {
        if (!File.Exists(path))
        {
            return true;
        }

        try
        {
            using var source = new SlicerNet.Core.Mdl.Zip.FileSource(path);
            if (source.Length < 4)
            {
                return false;
            }

            Span<byte> sig = stackalloc byte[4];
            source.ReadExactly(0, sig);
            if (sig[0] != 0x50 || sig[1] != 0x4B || sig[2] != 0x03 || sig[3] != 0x04)
            {
                return false;
            }

            foreach (SlicerNet.Core.Mdl.Zip.ZipEntry e in SlicerNet.Core.Mdl.Zip.ZipDirectory.Read(source).Entries)
            {
                if (string.Equals(e.Name, EntryName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
#pragma warning disable CA1031 // 探测失败（损坏的 zip、不可读）一律视为"没有工程配置"；文件本身的问题在读模型时以退出码 4 报告
        catch (Exception)
#pragma warning restore CA1031
        {
            return true;
        }
    }
}

/// <summary>
/// build_info.json 的写出（S-CLI-001 3.3.5、3.3.6）。易变文件，不参与任何比对。
/// TODO(D-PIPE-001 §2.12)：流水线的 BuildInfoWriter 合入后改为调用它，删去本类。
/// </summary>
internal static class BuildInfo
{
    /// <summary>
    /// 是否为 NativeAOT 产物（S-CLI-001 3.3.5 <c>build</c>）。<c>RuntimeFeature.IsDynamicCodeSupported</c> 不能单独判定：
    /// 工程设了 PublishAot，JIT 运行（<c>dotnet slicecore.dll</c>）时 runtimeconfig 同样把它置为 false。
    /// NativeAOT 下程序集没有文件位置（<c>Assembly.Location</c> 为空串，文档行为）；本工程不发布单文件 JIT 形态，二者合取即可区分。
    /// </summary>
    /// <remarks>
    /// IL3000 用 <see cref="System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessageAttribute"/> 抑制：<c>#pragma</c> 只对 C# 编译器有效，
    /// NativeAOT 编译器（ILC）照样报 IL3000 并使 AOT 发布失败（R-0052 M-1）。有意读取：空位置正是 NativeAOT 的判据。
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000:Avoid accessing Assembly file path when publishing as a single file",
        Justification = "An empty Assembly.Location is the intended NativeAOT signal (R-0052 M-1).")]
    internal static bool IsNativeAot()
    {
        bool noLocation = string.IsNullOrEmpty(typeof(object).Assembly.Location);
        return noLocation && !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;
    }

    public static byte[] Write(DateTime generatedUtc, int? threads)
    {
        string full = EngineInfo.Version;
        int plus = full.IndexOf('+', StringComparison.Ordinal);
        string version = plus < 0 ? full : full[..plus];
        string? commit = plus < 0 ? null : full[(plus + 1)..];

        using var json = new CanonicalJson();
        json.BeginObject();
        json.Key("build").String(IsNativeAot() ? "aot" : "jit");
        if (!string.IsNullOrEmpty(commit))
        {
            json.Key("commit").String(commit);
        }

        json.Key("format").Integer(1);
        json.Key("generated_utc").String(generatedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        if (SlicerNet.Core.Geo.GeoBackendSelection.Clipper2Notice is { } c2)
        {
            json.Key("geo_clipper2").String(c2);
        }

        if (SlicerNet.Core.Geo.GeoBackendSelection.NativeNotice is { } notice)
        {
            json.Key("geo_native").String(notice);
        }

        if (SlicerNet.Core.Geo.GeoBackendSelection.SuspectHoleCount is > 0 and long suspect)
        {
            json.Key("geo_suspect_holes").Integer(suspect);
        }

        json.Key("platform").String(System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier);
        json.Key("product").String(EngineInfo.Name);
        json.Key("runtime").String(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription.Trim());
#pragma warning disable RS0030 // auto 的解析值只用于记录实际并行度（3.3.5 threads），不进入计算；与并行调度入口同口径
        json.Key("threads").Integer(threads ?? Environment.ProcessorCount);
#pragma warning restore RS0030
        json.Key("version").String(version);
        json.EndObject();
        return json.ToBytes();
    }
}

internal static class RunReport
{
    private static CanonicalJson NullableInt(CanonicalJson json, int? value) => value is int v ? json.Integer(v) : json.Null();

    private static CanonicalJson NullableString(CanonicalJson json, string? value) => value is string v ? json.String(v) : json.Null();

    /// <summary><c>dimension_calibration</c>：成员名用下划线，键按字节序。Worker 应答照抄这一对象。</summary>
    internal static void WriteDimensionCalibration(CanonicalJson json, Core.Pipeline.DimensionCalibrationReport d)
    {
        json.BeginObject().Key("objects").BeginArray();
        foreach (Core.Pipeline.DimensionCalibrationObjectReport o in d.Objects)
        {
            json.BeginObject().Key("applied").Bool(o.Applied);
            if (o.BadEntries is { } bad)
            {
                json.Key("bad_entries").BeginArray();
                foreach ((int filament, int head) in bad)
                {
                    json.BeginObject().Key("filament").Integer(filament).Key("head").Integer(head).EndObject();
                }

                json.EndArray();
            }

            if (o.Applied)
            {
                json.Key("filament_shrink").String(o.FilamentShrink!);
                json.Key("manual").BeginArray();
                foreach (string key in o.Manual ?? [])
                {
                    json.String(key);
                }

                json.EndArray();
            }

            json.Key("object").Integer(o.Index).Key("reason");
            NullableString(json, o.Reason);
            if (o.Applied)
            {
                json.Key("values").BeginObject();
                foreach (KeyValuePair<string, string> kv in (o.Values ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    json.Key(kv.Key).String(kv.Value);
                }

                json.EndObject();
            }

            json.EndObject();
        }

        json.EndArray().Key("plate").BeginObject().Key("fallback_reason");
        NullableString(json, d.FallbackReason).Key("filament_shrink");
        NullableString(json, d.PlateFilamentShrink).Key("outcome").String(d.Outcome).EndObject();
        json.Key("schema").String(Core.Pipeline.DimensionCalibrationTable.Schema).Key("table").String(d.Table).Key("table_problem");
        NullableString(json, d.TableProblem).EndObject();
    }

    public static byte[] Write(int exitCode, ReportInputs inputs, IReadOnlyList<RunError> errors, BackendResult? backend = null, byte[]? warningsJson = null)
    {
        SliceOptions o = inputs.Options;
        bool success = exitCode is ExitCode.Success or ExitCode.ValidationFailed;
        if (success && warningsJson is null)
        {
            throw new InvalidOperationException("successful run without warnings.json");
        }

        using var json = new CanonicalJson();
        json.BeginObject();

        json.Key("conflict");
        if (backend?.Conflict is { } c)
        {
            json.BeginObject().Key("height_nm").Integer(c.HeightNm).Key("layer").Integer(c.Layer).Key("object1").String(c.Object1).Key("object1_index");
            NullableInt(json, c.Object1Index).Key("object2").String(c.Object2).Key("object2_index");
            NullableInt(json, c.Object2Index).EndObject();
        }
        else
        {
            json.Null();
        }

        if (success && backend?.DimCal?.Report is { } dimcal)
        {
            WriteDimensionCalibration(json.Key("dimension_calibration"), dimcal);
        }

        json.Key("errors").BeginArray();
        foreach (RunError e in errors)
        {
            json.BeginObject().Key("code").String(e.Code).Key("message").String(e.Message);
            if (e.Text is not null)
            {
                WriteMessageId(json, e.Text);
            }

            json.EndObject();
        }

        json.EndArray();
        json.Key("format").Integer(1);
        if (SlicerNet.Core.Geo.GeoBackendSelection.Clipper2Notice is { } c2)
        {
            json.Key("geo_clipper2").String(c2);
        }

        if (SlicerNet.Core.Geo.GeoBackendSelection.NativeNotice is { } notice)
        {
            json.Key("geo_native").String(notice);
        }

        json.Key("import");
        WriteImport(json, backend?.Import, inputs);

        json.Key("inputs").BeginObject();
        if (o.ConfigFile is not null)
        {
            json.Key("config_file").BeginObject().Key("file_name").String(Path.GetFileName(o.ConfigFile));
            if (inputs.ConfigSha256 is not null)
            {
                json.Key("sha256").String(inputs.ConfigSha256);
            }

            json.EndObject();
        }

        json.Key("config_source").String(o.Source switch
        {
            ConfigSource.ConfigFile => "config_file",
            ConfigSource.Presets => "presets",
            _ => "project",
        });
        json.Key("estimate").Bool(o.Estimate);
        json.Key("language").String("en");
        json.Key("machine_calibration").String(o.MachineCalibration is null ? "builtin" : "file");
        if (inputs.CalibrationSha256 is not null)
        {
            json.Key("machine_calibration_sha256").String(inputs.CalibrationSha256);
        }

        json.Key("model").BeginObject();
        if (inputs.ModelSha256 is not null)
        {
            json.Key("byte_count").Integer(inputs.ModelByteCount);
        }

        json.Key("file_name").String(inputs.ModelFileName);
        if (inputs.ModelSha256 is not null)
        {
            json.Key("sha256").String(inputs.ModelSha256);
        }

        json.EndObject();
        json.Key("overrides").BeginArray();
        foreach (KeyValuePair<string, string> kv in o.EffectiveOverrides)
        {
            json.BeginObject().Key("key").String(kv.Key).Key("value").String(kv.Value).EndObject();
        }

        json.EndArray();
        json.Key("plate").Integer(o.Plate);
        if (o.Source == ConfigSource.Presets)
        {
            json.Key("presets").BeginObject().Key("filaments").BeginArray();
            foreach (string f in o.Filaments)
            {
                json.String(f);
            }

            json.EndArray().Key("printer").String(o.Printer!).Key("process").String(o.Process!).EndObject();
        }

        json.Key("preview").Bool(o.Preview);
        if (o.RestrictPlate is int restrict)
        {
            json.Key("restrict_plate").Integer(restrict);
        }

        json.Key("validate").Bool(o.Validate);
        json.EndObject();

        if (backend?.OutputName is { } outputName)
        {
            json.Key("output_name").String(outputName);
        }

        if (backend?.OutputNamePattern is { } outputNamePattern)
        {
            json.Key("output_name_pattern").String(outputNamePattern);
        }

        json.Key("result").String(exitCode switch
        {
            ExitCode.Success => "ok",
            ExitCode.Unsupported => "unsupported",
            ExitCode.InputError => "input_error",
            ExitCode.Precondition => "precondition_failed",
            ExitCode.ValidationFailed => "validation_failed",
            _ => throw new InvalidOperationException("report.json is not written for exit code " + exitCode.ToString(CultureInfo.InvariantCulture)),
        });
        if (backend?.Shrinkage is { } shrink)
        {
            // 施加的收缩补偿：成功运行总写。系数 = 100 / 值（未施加时 1），按 17 位有效数字写成字符串（规范 JSON 只写整数）。
            static string Factor(double v)
            {
                Span<byte> b = stackalloc byte[SlicerNet.Core.Numerics.NumberFormatter.MaxSignificantLength];
                return System.Text.Encoding.ASCII.GetString(b[..SlicerNet.Core.Numerics.NumberFormatter.FormatSignificant(v, 17, b)]);
            }

            json.Key("shrinkage").BeginObject()
                .Key("mismatch").Bool(shrink.Mismatch)
                .Key("xy_factor").String(Factor(shrink.XyFactor))
                .Key("z_factor").String(Factor(shrink.ZFactor)).EndObject();
        }

        json.Key("slicing").Null();
        json.Key("support");
        WriteSupport(json, backend?.Support);
        if (backend?.TowerRelocation is { } moved)
        {
            static long Nm(double mm) => SlicerNet.Core.Numerics.LengthConversion.FromMm(mm).Value;
            json.Key("tower_relocation").BeginObject()
                .Key("from_x_nm").Integer(Nm(moved.OriginX)).Key("from_y_nm").Integer(Nm(moved.OriginY))
                .Key("plate_index").Integer(moved.PlateIndex)
                .Key("reason").String(moved.Reason == SlicerNet.Core.ToolChange.TowerRelocationReason.Head || moved.Previous?.Reason == SlicerNet.Core.ToolChange.TowerRelocationReason.Head ? "head" : moved.Reason == SlicerNet.Core.ToolChange.TowerRelocationReason.Bed ? "bed" : "objects") // 机头避让优先告知（D-TCO-005 0.4）
                .Key("x_nm").Integer(Nm(moved.ToX)).Key("y_nm").Integer(Nm(moved.ToY)).EndObject();
        }

        json.Key("validation");
        WriteValidation(json, backend?.Validation);

        if (success)
        {
            json.Key("warning_counts").BeginObject();
            foreach ((string code, long count) in WarningCounts(warningsJson!))
            {
                json.Key(code).Integer(count);
            }

            json.EndObject();
        }

        json.EndObject();
        return json.ToBytes();
    }

    private static void WriteImport(CanonicalJson json, BackendImport? import, ReportInputs inputs)
    {
        if (import is null || inputs.ModelSha256 is null)
        {
            json.Null();
            return;
        }

        SlicerNet.Core.Config.ImportReport c = import.Config;
        json.BeginObject();
        json.Key("calibrationStripped").Bool(c.CalibrationStripped);
        json.Key("compatibilityChanges").BeginArray();
        foreach (CompatibilityChange ch in c.CompatibilityChanges)
        {
            json.BeginObject().Key("key").String(ch.Key).Key("kind").String(ch.Kind);
            if (ch.NewKey is not null)
            {
                json.Key("newKey").String(ch.NewKey);
            }

            if (ch.NewValue is not null)
            {
                json.Key("newValue").String(ch.NewValue);
            }

            json.Key("oldValue").String(ch.OldValue).Key("rule").String(ch.Rule).Key("scope").String(ch.Scope).EndObject();
        }

        json.EndArray();
        json.Key("fileBytes").Integer(inputs.ModelByteCount);
        json.Key("objectCount").Integer(import.ObjectCount);
        json.Key("triangleCount").Integer(import.TriangleCount);
        json.Key("unrecognizedKeys").BeginArray();
        foreach (UnrecognizedKey k in c.UnrecognizedKeys)
        {
            json.BeginObject().Key("key").String(k.Key).Key("scope").String(k.Scope).EndObject();
        }

        json.EndArray();
        json.EndObject();
    }

    /// <summary><c>message_id</c> 与 <c>params</c>：与 warnings.json 同一写法，键按字节序，缺值的可选参数省略，没有参数时不写 params。</summary>
    private static void WriteMessageId(CanonicalJson json, Core.Messages.MessageText text)
    {
        json.Key("message_id").String(text.Code);
        WriteParams(json, text);
    }

    /// <summary>只写 <c>params</c>（其后另有键时，由调用方按键序分开写 message_id）。</summary>
    private static void WriteParams(CanonicalJson json, Core.Messages.MessageText text)
    {
        var given = new SortedDictionary<string, Core.Messages.MessageArg>(StringComparer.Ordinal);
        AddParams(given, string.Empty, text);

        if (given.Count > 0)
        {
            json.Key("params").BeginObject();
            foreach (KeyValuePair<string, Core.Messages.MessageArg> p in given)
            {
                json.Key(p.Key);
                if (p.Value.Items is not { } items)
                {
                    json.String(p.Value.Value!);
                    continue;
                }

                json.BeginArray();
                foreach (Core.Messages.MessageArg[] item in items)
                {
                    var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    foreach (Core.Messages.MessageArg f in item)
                    {
                        if (f.Value is not null)
                        {
                            fields[f.Name] = f.Value;
                        }
                    }

                    json.BeginObject();
                    foreach (KeyValuePair<string, string> f in fields)
                    {
                        json.Key(f.Key).String(f.Value);
                    }

                    json.EndObject();
                }

                json.EndArray();
            }

            json.EndObject();
        }
    }

    /// <summary>参数按名收集；引了另一条消息的参数（<see cref="Core.Messages.MessageArg.Nested"/>）另写 <c>&lt;name&gt;.@id</c> 与
    /// <c>&lt;name&gt;.&lt;参数&gt;</c>（可再嵌套），应用据此分别翻译外层与内层。</summary>
    private static void AddParams(SortedDictionary<string, Core.Messages.MessageArg> given, string prefix, Core.Messages.MessageText text)
    {
        foreach (Core.Messages.MessageArg a in text.Params)
        {
            if (a.Value is not null || a.Items is not null)
            {
                given[prefix + a.Name] = a;
            }

            if (a.Nested is { } nested)
            {
                string inner = prefix + a.Name + ".";
                given[inner + "@id"] = new(inner + "@id", nested.Code);
                AddParams(given, inner, nested);
            }
        }
    }

    private static void WriteSupport(CanonicalJson json, SupportResult? support)
    {
        if (support is null)
        {
            json.Null();
            return;
        }

        json.BeginObject().Key("reasons").BeginArray();
        foreach (SupportReason r in support.Reasons)
        {
            json.BeginObject().Key("category").String(r.Category);
            if (r.Hint is { } h)
            {
                json.Key("hint").BeginObject().Key("key").String(h.Key).Key("params").BeginObject();
                foreach (KeyValuePair<string, string> p in h.Params)
                {
                    json.Key(p.Key).String(p.Value);
                }

                json.EndObject().Key("text").String(h.Text).EndObject();
            }

            json.Key("key").String(r.Key).Key("message").String(r.Message);
            WriteMessageId(json, r.Text);
            json.Key("value").String(r.Value).EndObject();
        }

        json.EndArray().Key("supported").Bool(support.Supported).EndObject();
    }

    private static void WriteValidation(CanonicalJson json, SceneValidationResult? validation)
    {
        if (validation is null)
        {
            json.Null();
            return;
        }

        json.BeginObject();
        json.Key("errors");
        WriteIssues(json, validation.Errors);
        json.Key("ok").Bool(validation.Ok);
        json.Key("warnings");
        WriteIssues(json, validation.Warnings);
        json.EndObject();
    }

    private static void WriteIssues(CanonicalJson json, IReadOnlyList<SceneIssue> issues)
    {
        json.BeginArray();
        foreach (SceneIssue i in issues)
        {
            json.BeginObject().Key("message").String(i.Message).Key("message_id").String(i.Text.Code);
            if (i.ObjectName is not null)
            {
                json.Key("objectName").String(i.ObjectName);
            }

            if (i.OptKey is not null)
            {
                json.Key("optKey").String(i.OptKey);
            }

            WriteParams(json, i.Text);
            json.EndObject();
        }

        json.EndArray();
    }

    /// <summary>从后端交来的 warnings.json 取各警告码的次数，次序同文件。形状不符是构造不一致 → 抛出（70）。</summary>
    internal static List<(string Code, long Count)> WarningCounts(byte[] warningsJson)
    {
        var result = new List<(string, long)>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(warningsJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("warnings", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("warnings.json has no warnings array");
            }

            foreach (JsonElement w in list.EnumerateArray())
            {
                if (w.ValueKind != JsonValueKind.Object
                    || !w.TryGetProperty("code", out JsonElement code) || code.ValueKind != JsonValueKind.String
                    || !w.TryGetProperty("count", out JsonElement count) || !count.TryGetInt64(out long n))
                {
                    throw new InvalidOperationException("warnings.json entry without code and count");
                }

                result.Add((code.GetString()!, n));
            }
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("warnings.json from the backend is not valid JSON: " + e.Message, e);
        }

        return result;
    }
}

internal sealed class SliceOutcome
{
    /// <summary>已定的不回退退出码；之后的 IO 异常不改变它。</summary>
    public int? Decided { get; set; }

    public int Final(int code) => code == ExitCode.Cancelled ? code : Decided ?? code;
}
