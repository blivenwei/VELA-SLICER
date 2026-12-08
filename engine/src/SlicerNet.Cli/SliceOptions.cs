using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Cli;

/// <summary>配置基础层的来源（S-CLI-001 3.2.1）。</summary>
internal enum ConfigSource
{
    /// <summary><c>--config</c> 完整配置文件。</summary>
    ConfigFile,

    /// <summary><c>--printer</c> 一组预设名组合。</summary>
    Presets,

    /// <summary>3MF 工程内的配置段。</summary>
    Project,
}

/// <summary>
/// <c>slice</c> 的选项（S-CLI-001 3.1.3），全部语义检查在触碰文件系统之前完成（D-CLI-001 2.2），
/// 因此用法错误（退出码 2）时不创建、不改动任何文件。
/// </summary>
internal sealed record SliceOptions
{
    public static readonly IReadOnlyList<OptionSpec> Specs =
    [
        new("--out-dir", true),
        new("--config", true),
        new("--preset-root", true),
        new("--printer", true),
        new("--process", true),
        new("--filament", true, Repeatable: true),
        new("--set", true, Repeatable: true),
        new("--plate", true),
        new("--restrict-plate", true),
        new("--arrange", true),
        new("--allow-rotations", true),
        new("--machine-calibration", true),
        new("--object-configs", true),
        new("--dimension-calibration", true),
        new("--threads", true),
        new("--no-validate", false),
        new("--no-preview", false),
        new("--no-estimate", false),
        new("--overwrite", false),
        new("--progress", false),
        new("--fixed-time", true),
        new("--load-only", false),
        new("--resources", true),
        new("--language", true),
        new("--schedule", true),
        new("--software-name", true),
        new("--software-version", true),
        new("--gcode-thumbnail", true, Repeatable: true),
    ];

    /// <summary>最多 64 个逻辑耗材（S-CFG-001 3.6.1；v0.7h 起随原版 MAXIMUM_FILAMENT_NUMBER，此前 32）。</summary>
    public const int MaxFilaments = SlicerNet.Core.Model.FilamentId.MaxCount;

    public required string Input { get; init; }

    public required string OutDir { get; init; }

    public required ConfigSource Source { get; init; }

    public string? ConfigFile { get; init; }

    public string? PresetRoot { get; init; }

    public string? Printer { get; init; }

    public string? Process { get; init; }

    public IReadOnlyList<string> Filaments { get; init; } = [];

    /// <summary>按命令行顺序的覆盖；同键多次时 <see cref="EffectiveOverrides"/> 只保留最后一次。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Overrides { get; init; } = [];

    /// <summary>盘号（1 起）；给了 <see cref="RestrictPlate"/> 时为其 + 1（盘级配置层、按盘取值的键用它，D-MPL-002 第 3 节第 4 条）。</summary>
    public int Plate { get; init; } = 1;

    /// <summary><c>--restrict-plate</c>：模型场景盘序号（0 起，S-CLI-001 3.2.5c）；null = 没给。</summary>
    public int? RestrictPlate { get; init; }

    /// <summary><c>--arrange</c> / <c>--allow-rotations</c>（S-CLI-001 3.2；D-CLA-001 2.1）：非 3MF 输入的排布。</summary>
    public Core.Arrange.MeshArrangeOptions Arrange { get; init; } = Core.Arrange.MeshArrangeOptions.Default;

    public string? MachineCalibration { get; init; }

    /// <summary><c>--object-configs &lt;file&gt;</c>：切片请求的逐对象设置（S-CLI-001；D-OCF-001 2.2）；null = 没给。</summary>
    public string? ObjectConfigsFile { get; init; }

    /// <summary>读入并解析后的 <see cref="ObjectConfigsFile"/>（SliceCommand 读文件后填入）；没给为 null。</summary>
    public IReadOnlyList<Core.Pipeline.ObjectConfigEdit>? ObjectConfigs { get; init; }

    /// <summary><c>--dimension-calibration &lt;file&gt;</c>：尺寸校准套用表（S-CLI-001 3.2.13；D-DIM-003 4.4）；null = 没给。</summary>
    public string? DimensionCalibrationFile { get; init; }

    /// <summary>读入后的套用表（SliceCommand 读文件后填入；读不了或不合时为作废的表，不是用法错误）；没给或兜底重切时为 null。</summary>
    public Core.Pipeline.DimensionCalibrationTable? DimensionCalibration { get; init; }

    /// <summary>兜底重切（D-DIM-003 8.3）：不带表的这次尝试要按兜底写回报，给出原表与带表那次的失败码；其余为 null。</summary>
    public (Core.Pipeline.DimensionCalibrationTable Table, string Reason)? DimensionCalibrationFallback { get; init; }

    /// <summary>null = auto。</summary>
    public int? Threads { get; init; }

    public bool Validate { get; init; } = true;

    public bool Preview { get; init; } = true;

    /// <summary><c>--no-estimate</c> 时为 false：不写 estimate.json（S-CLI-001 v0.2 3.3.3）。</summary>
    public bool Estimate { get; init; } = true;

    public bool Overwrite { get; init; }

    public bool Progress { get; init; }

    /// <summary><c>--fixed-time</c> 的 UTC 时刻；null 时读系统时钟一次（3.2.7）。</summary>
    public DateTime? FixedTime { get; init; }

    public bool LoadOnly { get; init; }

    public string? Resources { get; init; }

    public string? Language { get; init; }

    public string? Schedule { get; init; }

    /// <summary><c>--software-name</c>：G-code 生成行的软件名（S-CLI-001 3.2.10；S-GC-000 3.3.2 第 2 条）；null 时写库名占位。</summary>
    public string? SoftwareName { get; init; }

    /// <summary><c>--software-version</c>：生成行的版本；null 时写本库的版本。</summary>
    public string? SoftwareVersion { get; init; }

    /// <summary><c>--gcode-thumbnail &lt;png&gt;</c>（可重复；S-CLI-001 3.2.11；D-THUMB-001）：写进 G-code 缩略图块的 PNG，按配置 <c>thumbnails</c> 的尺寸挑选。</summary>
    public IReadOnlyList<string> GcodeThumbnailFiles { get; init; } = [];

    /// <summary>读入的 <see cref="GcodeThumbnailFiles"/>（SliceCommand 读文件后填入）。</summary>
    public IReadOnlyList<Core.GCode.GcodeThumbnail> GcodeThumbnails { get; init; } = [];

    /// <summary>
    /// 去重后的覆盖：每个键只保留最后一次的值，位置取该键第一次出现的位置（S-CLI-001 3.3.4 <c>overrides[]</c>）。
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> EffectiveOverrides
    {
        get
        {
            var order = new List<string>();
            var last = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in Overrides)
            {
                if (!last.ContainsKey(kv.Key))
                {
                    order.Add(kv.Key);
                }

                last[kv.Key] = kv.Value;
            }

            var result = new List<KeyValuePair<string, string>>(order.Count);
            foreach (string k in order)
            {
                result.Add(new KeyValuePair<string, string>(k, last[k]));
            }

            return result;
        }
    }

    /// <summary>
    /// 由解析结果构造并做全部语义检查。<paramref name="projectConfigProbe"/> 只在既没有 <c>--config</c> 也没有
    /// <c>--printer</c> 时调用，判断输入是否是带工程配置的 3MF（3.2.1 第 3 条）；它读取输入文件，因此放在其余检查之后。
    /// </summary>
    public static bool TryCreate(ParsedArgs args, Func<string, bool> projectConfigProbe, out SliceOptions? options, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(projectConfigProbe);
        options = null;

        if (args.Positionals.Count != 1)
        {
            error = "slice expects exactly one input file.";
            return false;
        }

        string? outDir = args.Value("--out-dir");
        if (string.IsNullOrEmpty(outDir))
        {
            error = "slice requires --out-dir <directory>.";
            return false;
        }

        // 并行度。
        int? threads = null;
        string? threadsText = args.Value("--threads");
        if (threadsText is not null && !string.Equals(threadsText, "auto", StringComparison.Ordinal))
        {
            if (!int.TryParse(threadsText, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1)
            {
                error = Fmt($"--threads expects a positive integer or 'auto', got '{threadsText}'.");
                return false;
            }

            threads = n;
        }

        // 盘号。
        int plate = 1;
        string? plateText = args.Value("--plate");
        if (plateText is not null && (!int.TryParse(plateText, NumberStyles.None, CultureInfo.InvariantCulture, out plate) || plate < 1))
        {
            error = Fmt($"--plate expects a positive integer, got '{plateText}'.");
            return false;
        }

        // 排布（D-CLA-001 2.1）〔Lix 3bd21e04：Snapmaker_Orca.cpp 5057–5067、1587、1638–1640〕：--arrange 取整数（0 关、1 开、其他自动）；--allow-rotations 取布尔，缺省开。
        int? arrange = null;
        string? arrangeText = args.Value("--arrange");
        if (arrangeText is not null)
        {
            if (!int.TryParse(arrangeText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int a))
            {
                error = Fmt($"--arrange expects an integer (0 off, 1 on, other values auto), got '{arrangeText}'.");
                return false;
            }

            arrange = a;
        }

        bool allowRotations = true;
        string? rotationsText = args.Value("--allow-rotations");
        if (rotationsText is not null)
        {
            switch (rotationsText)
            {
                case "1" or "true":
                    allowRotations = true;
                    break;
                case "0" or "false":
                    allowRotations = false;
                    break;
                default:
                    error = Fmt($"--allow-rotations expects 0, 1, true or false, got '{rotationsText}'.");
                    return false;
            }
        }

        // 模型场景限盘（S-CLI-001 3.2.5c）：0 起；与 --plate 不并存。上限 999 防溢出，盘数另由盘阵判（至多 36）。
        int? restrictPlate = null;
        string? restrictText = args.Value("--restrict-plate");
        if (restrictText is not null)
        {
            if (plateText is not null)
            {
                error = "--restrict-plate cannot be combined with --plate.";
                return false;
            }

            if (restrictText.Length > 3 || !int.TryParse(restrictText, NumberStyles.None, CultureInfo.InvariantCulture, out int k))
            {
                error = Fmt($"--restrict-plate expects a plate index 0..999, got '{restrictText}'.");
                return false;
            }

            restrictPlate = k;
            plate = k + 1;
        }

        // 固定时刻：严格 YYYY-MM-DDTHH:MM:SSZ。
        DateTime? fixedTime = null;
        string? fixedText = args.Value("--fixed-time");
        if (fixedText is not null)
        {
            if (fixedText.Length != 20
                || !DateTime.TryParseExact(fixedText, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime t))
            {
                error = Fmt($"--fixed-time expects YYYY-MM-DDTHH:MM:SSZ, got '{fixedText}'.");
                return false;
            }

            fixedTime = DateTime.SpecifyKind(t, DateTimeKind.Utc);
        }

        // --set 键=值。
        var overrides = new List<KeyValuePair<string, string>>();
        foreach (string s in args.Values("--set"))
        {
            int eq = s.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                error = Fmt($"--set expects <key>=<value>, got '{s}'.");
                return false;
            }

            string key = s[..eq];
            if (string.Equals(key, "u1tco_machine_calibration", StringComparison.Ordinal))
            {
                error = "u1tco_machine_calibration cannot be set with --set; use --machine-calibration <file>.";
                return false;
            }

            overrides.Add(new KeyValuePair<string, string>(key, s[(eq + 1)..]));
        }

        // --language / --resources 保留为空操作（D-MSG-001 0.2：本库不做翻译）；非英文语言在运行时发 W-CLI-004。
        string? language = args.Value("--language");
        string? resources = args.Value("--resources");

        // 生成行软件名与版本（3.2.10）：可打印 ASCII；软件名可含空格（原版宿主名如 "Snapmaker Orca"）但首尾不是空格，版本不含空格。
        string? softwareName = args.Value("--software-name");
        if (softwareName is not null && !IsSoftwareText(softwareName, allowSpace: true, MaxSoftwareName))
        {
            error = Fmt($"--software-name expects 1-{MaxSoftwareName} printable ASCII characters without leading or trailing spaces, got '{softwareName}'.");
            return false;
        }

        string? softwareVersion = args.Value("--software-version");
        if (softwareVersion is not null && !IsSoftwareText(softwareVersion, allowSpace: false, MaxSoftwareVersion))
        {
            error = Fmt($"--software-version expects 1-{MaxSoftwareVersion} printable ASCII characters without spaces, got '{softwareVersion}'.");
            return false;
        }

        // 配置基础层三选一。
        string? config = args.Value("--config");
        string? printer = args.Value("--printer");
        string? presetRoot = args.Value("--preset-root");
        string? process = args.Value("--process");
        IReadOnlyList<string> filaments = args.Values("--filament");
        bool anyPreset = printer is not null || presetRoot is not null || process is not null || filaments.Count > 0;
        // 只给 --preset-root：只给工程配置的路径另带系统资源树（S-CLI-001 3.2.1 第 3 条，S-CFG-001 3.6.8a 第 4 款）。
        bool projectWithRoot = presetRoot is not null && printer is null && process is null && filaments.Count == 0;
        ConfigSource source;
        if (config is not null)
        {
            if (anyPreset)
            {
                error = "--config cannot be combined with --preset-root, --printer, --process or --filament.";
                return false;
            }

            source = ConfigSource.ConfigFile;
        }
        else if (anyPreset && !projectWithRoot)
        {
            if (printer is null || presetRoot is null || process is null || filaments.Count == 0)
            {
                error = "preset selection requires --preset-root, --printer, --process and at least one --filament.";
                return false;
            }

            if (filaments.Count > MaxFilaments)
            {
                error = Fmt($"at most {MaxFilaments} --filament presets are allowed.");
                return false;
            }

            source = ConfigSource.Presets;
        }
        else
        {
            string input = args.Positionals[0];
            if (!projectConfigProbe(input))
            {
                error = "no configuration: give --config <file> or preset names, or a 3MF project with project settings.";
                return false;
            }

            source = ConfigSource.Project;
        }

        options = new SliceOptions
        {
            Input = args.Positionals[0],
            OutDir = outDir,
            Source = source,
            ConfigFile = config,
            PresetRoot = presetRoot,
            Printer = printer,
            Process = process,
            Filaments = filaments,
            Overrides = overrides,
            Plate = plate,
            RestrictPlate = restrictPlate,
            Arrange = new Core.Arrange.MeshArrangeOptions(arrange, allowRotations),
            MachineCalibration = args.Value("--machine-calibration"),
            ObjectConfigsFile = args.Value("--object-configs"),
            DimensionCalibrationFile = args.Value("--dimension-calibration"),
            Threads = threads,
            Validate = !args.Has("--no-validate"),
            Preview = !args.Has("--no-preview"),
            Estimate = !args.Has("--no-estimate"),
            Overwrite = args.Has("--overwrite"),
            Progress = args.Has("--progress"),
            FixedTime = fixedTime,
            LoadOnly = args.Has("--load-only"),
            Resources = resources,
            Language = language,
            Schedule = args.Value("--schedule"),
            SoftwareName = softwareName,
            SoftwareVersion = softwareVersion,
            GcodeThumbnailFiles = args.Values("--gcode-thumbnail"),
        };
        error = null;
        return true;
    }

    /// <summary>生成行软件名、版本的长度上限（3.2.10）。</summary>
    public const int MaxSoftwareName = 64, MaxSoftwareVersion = 32;

    /// <summary>
    /// 生成行软件名 / 版本的字符检查（3.2.10）：1–<paramref name="max"/> 个可打印 ASCII（0x20–0x7E），首尾不是空格；
    /// <paramref name="allowSpace"/> 为 false 时不含空格。
    /// </summary>
    public static bool IsSoftwareText(string text, bool allowSpace, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || text.Length > max || text[0] == ' ' || text[^1] == ' ')
        {
            return false;
        }

        foreach (char c in text)
        {
            if (c < ' ' || c > '~' || (c == ' ' && !allowSpace))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>en</c> 及以 <c>en_</c> / <c>en-</c> 开头的标识表示英文（3.2.9 第 2 条）。</summary>
    public static bool IsEnglish(string language) =>
        string.Equals(language, "en", StringComparison.Ordinal)
        || language.StartsWith("en_", StringComparison.Ordinal)
        || language.StartsWith("en-", StringComparison.Ordinal);

    private static string Fmt(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
