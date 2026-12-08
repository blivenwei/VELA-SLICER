using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 校准模式（照 OrcaSlicer calib.hpp <c>CalibMode</c>）。不含 Bambu 专用的 <c>Calib_Auto_PA_Line</c> 与已由 2.5 取消的流量比模式
/// （流量比校准只改模型与参数，不经切片时的校准参数）。
/// </summary>
internal enum CalibMode
{
    None = 0,
    PaLine,
    PaPattern,
    PaTower,
    TempTower,
    VolSpeedTower,
    VfaTower,
    RetractionTower,
    InputShapingFreq,
    InputShapingDamp,
    Cornering,
}

/// <summary>
/// 校准参数（照 OrcaSlicer <c>Calib_Params</c>，缺省值同原版）。由宿主键 <see cref="Key"/> 的文本解析：
/// <c>键=值</c> 以 <c>;</c> 分隔，数为不变区域格式。原版不存盘、新建工程清掉；本库由应用每次切片叠入。
/// </summary>
internal sealed record CalibParams
{
    public const string Key = "u1tco_calib";

    public CalibMode Mode { get; init; }
    public double Start { get; init; }
    public double End { get; init; } = 1.0;
    public double Step { get; init; } = 0.1;
    public bool PrintNumbers { get; init; }
    public double FreqStartX { get; init; }
    public double FreqEndX { get; init; } = 1.0;
    public double FreqStartY { get; init; }
    public double FreqEndY { get; init; } = 1.0;
    public int TestModel { get; init; }
    public string ShaperType { get; init; } = string.Empty;
    public IReadOnlyList<double> Accelerations { get; init; } = [];
    public IReadOnlyList<double> Speeds { get; init; } = [];

    public bool IsPa => Mode is CalibMode.PaLine or CalibMode.PaPattern or CalibMode.PaTower;

    private static readonly Dictionary<string, CalibMode> Modes = new(StringComparer.Ordinal)
    {
        ["pa_line"] = CalibMode.PaLine,
        ["pa_pattern"] = CalibMode.PaPattern,
        ["pa_tower"] = CalibMode.PaTower,
        ["temp_tower"] = CalibMode.TempTower,
        ["vol_speed_tower"] = CalibMode.VolSpeedTower,
        ["vfa_tower"] = CalibMode.VfaTower,
        ["retraction_tower"] = CalibMode.RetractionTower,
        ["input_shaping_freq"] = CalibMode.InputShapingFreq,
        ["input_shaping_damp"] = CalibMode.InputShapingDamp,
        ["cornering"] = CalibMode.Cornering,
    };

    /// <summary>解析宿主键的文本；空文本为 null（不是校准件）。格式不对时抛 <see cref="FormatException"/>，消息含出错的项。</summary>
    public static CalibParams? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var p = new CalibParams();
        bool hasMode = false;
        foreach (string raw in text.Split(';'))
        {
            string item = raw.Trim();
            if (item.Length == 0)
            {
                continue;
            }

            int eq = item.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                throw new FormatException("calibration item without '=': " + item);
            }

            string k = item[..eq].Trim();
            string v = item[(eq + 1)..].Trim();
            p = k switch
            {
                "mode" => Modes.TryGetValue(v, out CalibMode m) ? p with { Mode = m } : throw new FormatException("unknown calibration mode: " + v),
                "start" => p with { Start = Num(k, v) },
                "end" => p with { End = Num(k, v) },
                "step" => p with { Step = Num(k, v) },
                "print_numbers" => p with { PrintNumbers = v switch { "1" => true, "0" => false, _ => throw new FormatException("print_numbers must be 0 or 1: " + v) } },
                "freq_start_x" => p with { FreqStartX = Num(k, v) },
                "freq_end_x" => p with { FreqEndX = Num(k, v) },
                "freq_start_y" => p with { FreqStartY = Num(k, v) },
                "freq_end_y" => p with { FreqEndY = Num(k, v) },
                "test_model" => p with { TestModel = (int)Num(k, v) },
                "shaper_type" => p with { ShaperType = v },
                "accelerations" => p with { Accelerations = List(k, v) },
                "speeds" => p with { Speeds = List(k, v) },
                _ => throw new FormatException("unknown calibration item: " + k),
            };
            hasMode |= k == "mode";
        }

        return hasMode ? p : throw new FormatException("calibration text has no mode");
    }

    private static double Num(string key, string v) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d)
            ? d
            : throw new FormatException("calibration item " + key + " is not a number: " + v);

    private static double[] List(string key, string v)
    {
        if (v.Length == 0)
        {
            return [];
        }

        string[] parts = v.Split(',');
        var r = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            r[i] = Num(key, parts[i].Trim());
        }

        return r;
    }
}

/// <summary>
/// 一次写出中校准的逐层改值（照原版 <c>m_calib_config</c>：外墙速度；回抽塔改写出器的 <c>retraction_length</c>）。
/// 同一份实例挂在本次写出的全部写出设置上，写出器在每层开头改它；改值对其后所有路径生效、不分物体，同原版。
/// </summary>
internal sealed class CalibState
{
    public CalibState(CalibParams parameters) => Params = parameters ?? throw new ArgumentNullException(nameof(parameters));

    public CalibParams Params { get; }

    /// <summary>外墙速度改值（mm/s；VFA 与最大体积速度塔）；null 为不改。首层仍取首层速度（原版先判首层）。</summary>
    public double? OuterWallSpeed { get; set; }

    /// <summary>回抽长度改值（nm；回抽塔）；null 为不改。</summary>
    public long? RetractLengthNm { get; set; }
}
