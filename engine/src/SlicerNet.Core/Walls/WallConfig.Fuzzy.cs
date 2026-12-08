using System;
using SlicerNet.Core.Config;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls.Fuzzy;

namespace SlicerNet.Core.Walls;

/// <summary>绒毛皮的配置读取（12 个区域键，文本读取）。</summary>
public static partial class WallConfig
{
    /// <summary>原版缺省值的区域设置（<c>disabled_fuzzy</c>）。</summary>
    internal static FuzzySkinRegionSettings FuzzyDefaults { get; } = new(
        FuzzySkinType.DisabledFuzzy, 0.2, 0.3, false, FuzzyNoiseType.Classic, 1.0, 4, 0.5, FuzzySkinMode.Displacement, 15, 50, 1);

    internal static FuzzySkinRegionSettings ReadFuzzy(ConfigView view, RegionDescriptor d)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(d);
        ConfigRead<string> t = view.GetText(FuzzyKeys[0]);
        if (t.Status == ReadStatus.Missing)
        {
            return FuzzyDefaults;
        }

        string tv = t.IsOk ? t.Value.Trim() : string.Empty;
        if (!FuzzySkinRegionSettings.TryParseType(tv, out FuzzySkinType type))
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, FuzzyKeys[0], tv, FuzzyKeys[0] + " = " + tv + " is not supported");
        }

        if (type == FuzzySkinType.DisabledFuzzy)
        {
            return FuzzyDefaults;
        }

        double thickness = FuzzyNumber(view, d, FuzzyKeys[1], 0.2, double.MinValue, 2, false);
        double pointDistance = FuzzyNumber(view, d, FuzzyKeys[2], 0.3, double.MinValue, 5, false);
        bool firstLayer = TextBool(view, d, FuzzyKeys[3]);
        FuzzySkinMode mode = FuzzyEnum(view, d, FuzzyKeys[4], FuzzySkinMode.Displacement, FuzzySkinRegionSettings.TryParseMode);
        FuzzyNoiseType noise = FuzzyEnum(view, d, FuzzyKeys[5], FuzzyNoiseType.Classic, FuzzySkinRegionSettings.TryParseNoiseType);
        double scale = FuzzyNumber(view, d, FuzzyKeys[6], 1, 0.1, 500, false);
        int octaves = FuzzyInt(view, d, FuzzyKeys[7], 4, 1, 10);
        double persistence = FuzzyNumber(view, d, FuzzyKeys[8], 0.5, 0.01, 1, false);
        int ripples = FuzzyInt(view, d, FuzzyKeys[9], 15, 1, int.MaxValue);
        double rippleOffset = FuzzyNumber(view, d, FuzzyKeys[10], 50, 0, 100, true);
        int between = FuzzyInt(view, d, FuzzyKeys[11], 1, 1, int.MaxValue);
        if (type != FuzzySkinType.None && (pointDistance < 0.01 || thickness < 0.001))
        {
            type = FuzzySkinType.None;
        }

        return new FuzzySkinRegionSettings(type, thickness, pointDistance, firstLayer, noise, scale, octaves, persistence, mode, ripples, rippleOffset, between);
    }

    private delegate bool FuzzyParser<T>(string text, out T value);

    private static T FuzzyEnum<T>(ConfigView view, RegionDescriptor d, string key, T missing, FuzzyParser<T> parse)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return missing;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        return parse(v, out T value) ? value : throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " = " + v + " is not supported");
    }

    /// <summary>数值键（文本读取）：<paramref name="percent"/> 时可带 %（百分数键，取百分数的数值）；缺键取 <paramref name="missing"/>；须在 [lo, hi]。</summary>
    private static double FuzzyNumber(ConfigView view, RegionDescriptor d, string key, double missing, double lo, double hi, bool percent)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            return missing;
        }

        string v = t.IsOk ? t.Value.Trim() : string.Empty;
        bool ok = Pipeline.Stages.SupportRuleEval.TryNumber(v, out double x, out bool hasPercent);
        if (hasPercent && !percent && Pipeline.Stages.SupportRuleEval.PercentReadsAsNumber(key))
        {
            hasPercent = false; // 普通浮点键带 % 照原版按数读
        }

        if (!ok || (hasPercent && !percent) || !double.IsFinite(x) || x < lo || x > hi)
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, v, key + " is out of range (fuzzy skin)");
        }

        return x;
    }

    private static int FuzzyInt(ConfigView view, RegionDescriptor d, string key, int missing, int lo, int hi)
    {
        double x = FuzzyNumber(view, d, key, missing, lo, hi, false);
        if (x != Math.Floor(x))
        {
            throw WallReasons.Fail(d, WallReasons.CategoryConfig, WallReasons.ConfigRead, key, WallReasons.Dec((long)x), key + " must be an integer (fuzzy skin)");
        }

        return (int)x;
    }
}
