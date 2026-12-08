using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Macro;

namespace SlicerNet.Core.Pipeline;

/// <summary>文件名模板用的打印统计〔照官方 <c>PrintStatistics::config</c>〕：与尾部统计段同一账本、同一估时文字，不取两位小数；<paramref name="Toolchanges"/> 照官方 <c>max(0,
/// number_of_toolchanges)</c>（无塔为 0）；<paramref name="InitialTool"/> 0 起。</summary>
public sealed record OutputStatistics(string NormalTime, double LengthMm, double VolumeMm3, double WeightG, double Cost, int Toolchanges, int InitialTool);

/// <summary>文件名模板的物体与盘占位〔照官方 PrintBase.cpp <c>update_object_placeholders</c>〕：第一个有可打印实例的物体名称（未去扩展名）、物体数、实例数、盘名、盘号（1 起）等。</summary>
public sealed record OutputNameInputs(string FirstObjectName, int NumObjects, int NumInstances, IReadOnlyList<string> Scales, string PlateName, int PlateNumber);

/// <summary>照官方 <c>Print::output_filename</c> 用 <c>filename_format</c> 求输出文件名：变量先取文件名占位，再取配置键；模板为空时取 <c>input_filename_base</c> +
/// <c>.gcode</c>，无扩展名时补 <c>.gcode</c>。求值失败返回错误说明，不抛。</summary>
internal static class OutputFileName
{
    public const string Key = "filename_format";

    private const string DefaultExtension = ".gcode";

    /// <summary>官方 <c>PrintStatistics::placeholders</c> 的 11 个统计变量（没有统计时照字面 <c>{名字}</c>）。</summary>
    private static readonly string[] StatisticNames =
    [
        "print_time", "normal_print_time", "silent_print_time", "used_filament", "extruded_volume", "total_cost", "total_weight",
        "initial_tool", "total_toolchanges", "total_wipe_tower_cost", "total_wipe_tower_filament",
    ];

    public static (string? Name, string? Error) Evaluate(ExpandedConfig config, OutputNameInputs inputs, OutputStatistics? statistics, string version, DateTime localNow, string user)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(inputs);
        Dictionary<string, MacroValue> vars = Variables(inputs, statistics, version, localNow, user, config.HeadCount);
        string format = config.Effective.Get(Key)?.Texts is { Count: > 0 } t ? t[0] : string.Empty;
        string name;
        if (format.Length == 0)
        {
            name = Base(inputs.FirstObjectName) + DefaultExtension;
        }
        else
        {
            MacroParseResult parse = MacroParser.Parse(Key, format);
            if (parse.Diagnostic is { } pd)
            {
                return (null, pd.Message);
            }

            var scope = new Scope(MacroConfigScope.ForTemplates(config), vars);
            // 文件名不是 G-code：不做换刀命令检查（toolchangeCheck 为假）。
            MacroEvaluation e = MacroEvaluator.EvaluateCore(parse.Template!, scope, MacroJobState.CreateDefault(), null, toolchangeCheck: false);
            if (e.Diagnostic is { } ed)
            {
                return (null, ed.Message);
            }

            name = (e.Text ?? string.Empty).TrimEnd('\n', '\r');
        }

        if (name.Length == 0)
        {
            return (null, "the template gives an empty name");
        }

        // 照 boost::filesystem <c>path::extension()</c>：最后一个路径分量中最后一个点起的部分（分量为 "." 或 ".." 时为空）；为空时补默认扩展名。
        // 因此 "a-0.2mm" 的扩展名是 ".2mm"，照原版不补。
        string last = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        if (last.LastIndexOf('.') < 0 || last is "." or "..")
        {
            name += DefaultExtension;
        }

        return (name, null);
    }

    /// <summary>官方 <c>short_time</c>：dhms 文字 → <c>1d2h3m</c> / <c>2h5m</c> / <c>20m55s</c> / <c>9s</c> / <c>&lt;1s</c> / <c>0s</c>。</summary>
    internal static string ShortTime(string time)
    {
        ArgumentNullException.ThrowIfNull(time);
        int days = 0, hours = 0, minutes = 0, seconds = 0;
        double fSeconds = 0;
        string[] parts = time.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int Part(int i, char unit) => i < parts.Length && parts[i].EndsWith(unit) && int.TryParse(parts[i][..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
        if (time.Contains('d', StringComparison.Ordinal))
        {
            (days, hours, minutes, seconds) = (Part(0, 'd'), Part(1, 'h'), Part(2, 'm'), Part(3, 's'));
        }
        else if (time.Contains('h', StringComparison.Ordinal))
        {
            (hours, minutes, seconds) = (Part(0, 'h'), Part(1, 'm'), Part(2, 's'));
        }
        else if (time.Contains('m', StringComparison.Ordinal))
        {
            (minutes, seconds) = (Part(0, 'm'), Part(1, 's'));
        }
        else if (time.Contains('s', StringComparison.Ordinal))
        {
            string s = time.Trim();
            if (s.EndsWith('s') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double f))
            {
                fSeconds = f;
                seconds = (int)f;
            }
        }

        if (days + hours > 0 && seconds >= 30 && ++minutes == 60)
        {
            minutes = 0;
            if (++hours == 24)
            {
                hours = 0;
                ++days;
            }
        }

        CultureInfo c = CultureInfo.InvariantCulture;
        return days > 0 ? string.Format(c, "{0}d{1}h{2}m", days, hours, minutes)
            : hours > 0 ? string.Format(c, "{0}h{1}m", hours, minutes)
            : minutes > 0 ? string.Format(c, "{0}m{1}s", minutes, seconds)
            : seconds >= 1 ? string.Format(c, "{0}s", seconds)
            : fSeconds is > 0 and < 1 ? "<1s"
            : "0s";
    }

    /// <summary>官方 <c>path(input_file).filename()</c> 再去掉最后一个点起的部分。</summary>
    private static string Base(string name)
    {
        string file = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        int dot = file.LastIndexOf('.');
        return dot >= 0 ? file[..dot] : file;
    }

    private static Dictionary<string, MacroValue> Variables(OutputNameInputs inputs, OutputStatistics? s, string version, DateTime now, string user, int heads)
    {
        var v = new Dictionary<string, MacroValue>(StringComparer.Ordinal);
        if (s is null)
        {
            foreach (string n in StatisticNames)
            {
                v[n] = MacroValue.String("{" + n + "}");
            }
        }
        else
        {
            string time = ShortTime(s.NormalTime);
            v["print_time"] = MacroValue.String(time);
            v["normal_print_time"] = MacroValue.String(time);
            v["silent_print_time"] = MacroValue.String(ShortTime(string.Empty));
            v["used_filament"] = MacroValue.Float(s.LengthMm / 1000.0);
            v["extruded_volume"] = MacroValue.Float(s.VolumeMm3);
            v["total_cost"] = MacroValue.Float(s.Cost);
            v["total_weight"] = MacroValue.Float(s.WeightG);
            v["initial_tool"] = MacroValue.Int(s.InitialTool);
            v["total_toolchanges"] = MacroValue.Int(s.Toolchanges);
            v["total_wipe_tower_cost"] = MacroValue.Float(0);
            v["total_wipe_tower_filament"] = MacroValue.Float(0);
        }

        v["num_filaments"] = MacroValue.Int(heads);
        v["num_extruders"] = MacroValue.Int(heads);
        v["plate_name"] = MacroValue.String(inputs.PlateName);
        v["plate_number"] = MacroValue.String(inputs.PlateNumber.ToString("00", CultureInfo.InvariantCulture));
        v["model_name"] = MacroValue.String(string.Empty);
        v["version"] = MacroValue.String(version);
        v["timestamp"] = MacroValue.String(now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        v["year"] = MacroValue.Int(now.Year);
        v["month"] = MacroValue.Int(now.Month);
        v["day"] = MacroValue.Int(now.Day);
        v["hour"] = MacroValue.Int(now.Hour);
        v["minute"] = MacroValue.Int(now.Minute);
        v["second"] = MacroValue.Int(now.Second);
        v["user"] = MacroValue.String(user);
        v["num_objects"] = MacroValue.Int(inputs.NumObjects);
        v["num_instances"] = MacroValue.Int(inputs.NumInstances);
        var scales = new MacroValue[inputs.Scales.Count];
        for (int i = 0; i < scales.Length; i++)
        {
            scales[i] = MacroValue.String(inputs.Scales[i]);
        }

        v["scale"] = MacroValue.VectorOwned(scales);
        if (inputs.FirstObjectName.Length > 0)
        {
            string b = Base(inputs.FirstObjectName);
            v["input_filename"] = MacroValue.String(b + DefaultExtension);
            v["input_filename_base"] = MacroValue.String(b);
        }

        return v;
    }

    private sealed class Scope(MacroConfigScope config, Dictionary<string, MacroValue> variables) : IMacroScope
    {
        public int? CurrentFilament => null;

        public int HeadOfFilament(int filament) => config.HeadOf(filament);

        public bool IsReservedName(string name) => variables.ContainsKey(name) || MacroProvision.Contains(name) || config.IsReserved(name);

        public bool TryLookup(string name, out MacroBinding binding)
        {
            if (variables.TryGetValue(name, out MacroValue value))
            {
                binding = new MacroBinding(value, MacroSubscriptClass.Other);
                return true;
            }

            return config.TryLookup(name, out binding);
        }
    }
}
