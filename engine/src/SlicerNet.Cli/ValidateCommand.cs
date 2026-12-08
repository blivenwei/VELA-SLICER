using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Validation;
using SlicerNet.Core.Validation.Data;
using SlicerNet.Core.Validation.Rules;

namespace SlicerNet.Cli;

/// <summary>
/// <c>validate</c> 子命令（S-CLI-001 v0.8 3.9；Q-0209；D-CLI-001 v0.3 2.7.1）：对一份已有的 G-code 独立运行 U1 校验器。
/// 退出码为校验工具的约定：0 通过、1 有拦截项、2 用法或输入错误、70 内部错误、130 取消（3.9.5）。
/// 不创建目录，不写 report.json / build_info.json / warnings.json。
/// </summary>
internal static class ValidateCommand
{
    /// <summary>有拦截项（3.9.5；与 S-VAL-001 §2 相同）。</summary>
    public const int Blocked = 1;

    /// <summary>slice 校验未通过（退出码 6）时 report.json 的错误码（S-CLI-001 v0.8a 3.3.4）。</summary>
    public const string BlockedCode = "E-CLI-001";

    /// <summary>选项表（3.9.1）。</summary>
    public static readonly IReadOnlyList<OptionSpec> Specs = [new("--config", true), new("--mode", true), new("--out", true), new("--machine-calibration", true)];

    public static int Run(ParsedArgs args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        // 1. 用法检查：全部在读入任何文件之前完成。
        if (args.Positionals.Count != 1)
        {
            return Usage(stderr, "validate expects exactly one G-code file.");
        }

        ValidationMode mode;
        switch (args.Value("--mode"))
        {
            case null:
            case "full":
                mode = ValidationMode.Full;
                break;
            case "safety-only":
                mode = ValidationMode.SafetyOnly;
                break;
            case "dry-run":
                // S-VAL-001 0.2d 3.13（补订二）：空跑模式推后实现期间按用法错误结束（退出码 2），不运行任何规则，
                // 不得静默按 full 或 safety-only 运行。
                return Usage(stderr, "--mode dry-run: the dry-run mode is not implemented yet (S-VAL-001 3.11; 空跑模式尚未实现).");
            default:
                return Usage(stderr, "--mode expects 'full' or 'safety-only', got '" + args.Value("--mode") + "'.");
        }

        string? outFile = args.Value("--out");
        string? outFull = null;
        if (outFile is not null)
        {
            if (outFile.Length == 0)
            {
                return Usage(stderr, "--out expects a file path.");
            }

            outFull = Path.GetFullPath(outFile);
            string? dir = Path.GetDirectoryName(outFull);
            if (dir is null || !Directory.Exists(dir) || Directory.Exists(outFull))
            {
                return Usage(stderr, "--out must name a file in an existing directory: " + outFile);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 2. 读入（不存在 / 不可读 → 2）。
        string input = args.Positionals[0];
        if (!TryReadAll(input, out byte[] gcode))
        {
            return InputError(stderr, "cannot read G-code file: " + input);
        }

        byte[]? configIni = null;
        if (args.Value("--config") is string configPath)
        {
            if (!TryReadAll(configPath, out byte[] configBytes))
            {
                return InputError(stderr, "cannot read configuration file: " + configPath);
            }

            if (!ConfigFileCarrier.TryRead(configBytes, out IReadOnlyList<KeyValuePair<string, string>> entries, out string? parseError))
            {
                return InputError(stderr, "configuration file cannot be parsed: " + parseError);
            }

            if (entries.Count == 0)
            {
                stderr.WriteLine("warning W-CLI-001 the configuration file has no keys; if it is a G-code config block, remove the leading '; ' from each line");
            }

            configIni = ConfigFileCarrier.ToIniBytes(entries);
        }

        // 2a. 标定表（E-12；S-MCH-001 3.3 第 3、5 条）：tco.calibration/1 作内置 U1 档案的覆盖层，只收紧；不可读或格式错误 → 2，从不静默忽略。
        ValRulesData rules = ValRulesData.LoadEmbedded();
        if (args.Value("--machine-calibration") is string calibrationPath)
        {
            if (calibrationPath.Length == 0)
            {
                return Usage(stderr, "--machine-calibration expects a file path.");
            }

            if (!TryReadAll(calibrationPath, out byte[] calibration))
            {
                return InputError(stderr, "cannot read machine calibration file: " + calibrationPath);
            }

            if (!ValidatorCalibration.TryApply(calibration, rules, out rules, out IReadOnlyList<CalibrationItem> items, out string? calibrationError))
            {
                return InputError(stderr, "machine calibration file is invalid: " + calibrationError);
            }

            WriteCalibration(stderr, items);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 3. 校验（ValidationInputException → 2）。
        ValidationReport report;
        try
        {
            using var g = new MemoryStream(gcode, writable: false);
            using MemoryStream? c = configIni is null ? null : new MemoryStream(configIni, writable: false);
            report = U1Validator.Validate(g, mode, rules, c);
        }
        catch (ValidationInputException e)
        {
            return InputError(stderr, e.Message);
        }

        byte[] bytes = ValidationReportWriter.ToUtf8(report);
        cancellationToken.ThrowIfCancellationRequested();

        // 4. 输出：缺省标准输出；--out 时原子替换该文件，标准输出不写报告（3.9.4）。
        if (outFull is not null)
        {
            WriteFileAtomically(outFull, bytes);
        }
        else
        {
            stdout.Write(Encoding.UTF8.GetString(bytes));
            stdout.Flush();
        }

        WriteSummary(stderr, report);
        return report.Pass ? ExitCode.Success : Blocked;
    }

    /// <summary>标准错误摘要（3.5，只供人工）：一行 info；<paramref name="withErrorLine"/> 时有拦截项另写第一个拦截项（slice 的失败行改由 E-CLI-001 记录写）。</summary>
    internal static void WriteSummary(TextWriter stderr, ValidationReport report, bool withErrorLine = true)
    {
        int block = 0;
        int warn = 0;
        Finding? first = null;
        foreach (Finding f in report.Failures)
        {
            if (f.Severity == Severity.Block)
            {
                block++;
                first ??= f;
            }
            else
            {
                warn++;
            }
        }

        stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"info validate mode={ValidationReport.ModeName(report.Mode)} pass={(report.Pass ? "true" : "false")} block={block} warn={warn}"));
        if (withErrorLine && first is Finding b)
        {
            stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"error {b.Rule} line {b.Line}: {b.Message}"));
        }
    }

    /// <summary>标定表各项的处理结果（标准错误，3.5）：生效、放宽被忽略（W-MCH-002，S-MCH-001 3.3 第 3 条）、现行规则不用。</summary>
    private static void WriteCalibration(TextWriter stderr, IReadOnlyList<CalibrationItem> items)
    {
        foreach (CalibrationItem i in items)
        {
            string line = i.Outcome switch
            {
                CalibrationOutcome.Applied => string.Create(CultureInfo.InvariantCulture, $"info calibration {i.Key} = {i.Given} applied (built-in {i.Builtin})"),
                CalibrationOutcome.IgnoredLooser => string.Create(CultureInfo.InvariantCulture, $"warning W-MCH-002 calibration {i.Key} = {i.Given} does not tighten the built-in {i.Builtin}; ignored"),
                _ => string.Create(CultureInfo.InvariantCulture, $"info calibration {i.Key} = {i.Given} is not used by any validator rule"),
            };
            stderr.WriteLine(line);
        }
    }

    /// <summary>
    /// 退出码 6 时 report.json 的唯一错误记录（S-CLI-001 v0.8a 3.3.4）：拦截项总数与按 <c>failures</c> 顺序第一条 <c>block</c> 的规则号、行号、消息；不带 location。
    /// </summary>
    internal static RunError BlockedRecord(ValidationReport report)
    {
        int block = 0;
        Finding? first = null;
        foreach (Finding f in report.Failures)
        {
            if (f.Severity == Severity.Block)
            {
                block++;
                first ??= f;
            }
        }

        Finding b = first ?? throw new InvalidOperationException("validation failed without a blocking item");
        return RunError.Of(BlockedCode, Core.Messages.MessageTable.Text(
            "E-CLI-001.blocked",
            ("count", block.ToString(CultureInfo.InvariantCulture)),
            ("rule", b.Rule),
            ("line", b.Line.ToString(CultureInfo.InvariantCulture)),
            Core.Messages.MessageArg.Quote("message", b.Text)));
    }

    private static bool TryReadAll(string path, out byte[] bytes)
    {
        try
        {
            bytes = File.ReadAllBytes(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            bytes = [];
            return false;
        }
    }

    /// <summary>同目录临时文件 → 落盘 → 替换（已存在时覆盖，3.9.4）。失败时删除临时文件并照常抛出（顶层 70）。</summary>
    private static void WriteFileAtomically(string full, byte[] bytes)
    {
        string temp = Path.Combine(Path.GetDirectoryName(full)!, "." + Path.GetFileName(full) + ".tmp");
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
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
    }

    private static int Usage(TextWriter stderr, string message)
    {
        stderr.WriteLine("error usage " + message);
        stderr.WriteLine("Run 'slicecore --help' for usage.");
        return ExitCode.Usage;
    }

    private static int InputError(TextWriter stderr, string message)
    {
        stderr.WriteLine("error input " + message);
        return ExitCode.Usage; // 3.9.5：输入错误与用法错误同为 2
    }
}

/// <summary>
/// <c>--config</c> 文件的载体层读取（S-CLI-001 3.2.2；D-CLI-001 v0.3 2.7.1）：去 BOM；首个非空白字符为 <c>{</c> 时为配置 JSON
/// （每个值为字符串），否则为逐行 <c>key = value</c> 文本。只拆出键与值文本，不解释值（值由使用方按自己的口径读取）。
/// </summary>
internal static class ConfigFileCarrier
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryRead(ReadOnlySpan<byte> utf8, out IReadOnlyList<KeyValuePair<string, string>> entries, out string? error)
    {
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8 = utf8[3..];
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(utf8);
        }
        catch (DecoderFallbackException)
        {
            entries = [];
            error = "not valid UTF-8";
            return false;
        }

        return text.TrimStart().StartsWith('{') ? TryReadJson(utf8, out entries, out error) : TryReadLines(text, out entries, out error);
    }

    /// <summary>以 <c>key = value</c> 逐行文本（LF）交给校验器的 <c>configIni</c>。</summary>
    public static byte[] ToIniBytes(IReadOnlyList<KeyValuePair<string, string>> entries)
    {
        var sb = new StringBuilder();
        foreach (KeyValuePair<string, string> kv in entries)
        {
            sb.Append(kv.Key).Append(" = ").Append(kv.Value).Append('\n');
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static bool TryReadLines(string text, out IReadOnlyList<KeyValuePair<string, string>> entries, out string? error)
    {
        var collected = new Collector();
        entries = [];
        int lineNo = 0;
        int pos = 0;
        while (pos < text.Length)
        {
            int nl = text.IndexOf('\n', pos);
            int end = nl < 0 ? text.Length : nl;
            int contentEnd = end > pos && text[end - 1] == '\r' ? end - 1 : end;
            string line = text[pos..contentEnd];
            pos = nl < 0 ? text.Length : nl + 1;
            lineNo++;
            if (string.IsNullOrWhiteSpace(line) || line[0] == '#' || line[0] == ';')
            {
                continue;
            }

            string key;
            string value;
            int sep = line.IndexOf(" = ", StringComparison.Ordinal);
            if (sep >= 0)
            {
                key = line[..sep];
                value = line[(sep + 3)..];
            }
            else if (line.EndsWith(" =", StringComparison.Ordinal))
            {
                key = line[..^2];
                value = string.Empty;
            }
            else
            {
                error = "line " + lineNo.ToString(CultureInfo.InvariantCulture) + ": expected 'key = value'";
                return false;
            }

            if (key.Length == 0)
            {
                error = "line " + lineNo.ToString(CultureInfo.InvariantCulture) + ": empty key";
                return false;
            }

            collected.Add(key, value, lineNo);
        }

        return collected.TryFinish(out entries, out error);
    }

    private static bool TryReadJson(ReadOnlySpan<byte> utf8, out IReadOnlyList<KeyValuePair<string, string>> entries, out string? error)
    {
        var collected = new Collector();
        entries = [];
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 64,
        });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                error = "top level is not a JSON object";
                return false;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string key = reader.GetString()!;
                if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    error = "value of '" + key + "' is not a string";
                    return false;
                }

                string value = reader.GetString()!;
                int lineNo = utf8[..(int)reader.TokenStartIndex].Count((byte)'\n') + 1;
                if (key.Length == 0 || value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal))
                {
                    error = "key '" + key + "' is empty or its value is not single-line text";
                    return false;
                }

                collected.Add(key, value, lineNo);
            }

            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            {
                error = "malformed JSON object";
                return false;
            }
        }
        catch (JsonException e)
        {
            error = "invalid JSON: " + e.Message;
            return false;
        }

        return collected.TryFinish(out entries, out error);
    }

    /// <summary>
    /// 按首次出现顺序收集键值与行号；重复键（S-CLI-001 v0.8a 3.9.2，只用于 <c>validate</c>）：各次的值都按 S-CFG-001 3.2.8 数文法
    /// 读成有限数且数值相同时接受、取第一次的值，否则不可解析（消息给出键名与各次行号）。
    /// </summary>
    private sealed class Collector
    {
        private readonly List<string> _order = [];
        private readonly Dictionary<string, List<(string Value, int Line)>> _byKey = new(StringComparer.Ordinal);

        public void Add(string key, string value, int line)
        {
            if (!_byKey.TryGetValue(key, out List<(string Value, int Line)>? list))
            {
                list = [];
                _byKey.Add(key, list);
                _order.Add(key);
            }

            list.Add((value, line));
        }

        public bool TryFinish(out IReadOnlyList<KeyValuePair<string, string>> entries, out string? error)
        {
            var result = new List<KeyValuePair<string, string>>(_order.Count);
            entries = result;
            foreach (string key in _order)
            {
                List<(string Value, int Line)> all = _byKey[key];
                if (all.Count > 1 && !SameNumber(all))
                {
                    var lines = new StringBuilder();
                    foreach ((string _, int line) in all)
                    {
                        lines.Append(lines.Length == 0 ? string.Empty : ", ").Append(line.ToString(CultureInfo.InvariantCulture));
                    }

                    error = "duplicate key '" + key + "' with different values at lines " + lines;
                    return false;
                }

                result.Add(new KeyValuePair<string, string>(key, all[0].Value));
            }

            error = null;
            return true;
        }

        private static bool SameNumber(List<(string Value, int Line)> all)
        {
            if (!SlicerNet.Core.Config.ConfigNumber.TryParseDouble(all[0].Value, out double first))
            {
                return false;
            }

            for (int i = 1; i < all.Count; i++)
            {
                if (!SlicerNet.Core.Config.ConfigNumber.TryParseDouble(all[i].Value, out double v) || v != first)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
