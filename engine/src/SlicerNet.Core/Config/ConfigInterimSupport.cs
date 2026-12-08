using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>
/// Interim P2 support checks: until original samples confirm how non-default values are used, the writer never derives them from text
/// and P2 sends any non-default value back to the fallback. <c>print_flow_ratio</c> is applied by the writer as the original does;
/// P2 only keeps the original key range [0.01, 2] (a missing key is fine).
/// </summary>
public static class ConfigInterimSupport
{
    /// <summary>Clause of the print_flow_ratio reason.</summary>
    public const string FlowRatioClause = "D-CFL-001 原版键范围";

    private const string FlowRatioKey = "print_flow_ratio";

    /// <summary>原版键范围（min 0.01f、max 2.f）；按 binary32 的下限取 0.01f 的值。</summary>
    private const double MinFlowRatio = 0.01f, MaxFlowRatio = 2.0;

    /// <summary>Reasons the region is unsupported under the interim rules; empty when it passes. Pure and ordered (key, clause, slot).</summary>
    public static IReadOnlyList<ConfigUnsupportedReason> Check(ExpandedConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var reasons = new List<ConfigUnsupportedReason>();
        EffectiveValue? ratio = config.Effective.Get(FlowRatioKey);
        if (ratio is not null && (ratio.IsUnparsed || ratio.Count != 1
            || !double.TryParse(ratio.Texts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double k)
            || !(k >= MinFlowRatio && k <= MaxFlowRatio)))
        {
            reasons.Add(new ConfigUnsupportedReason(FlowRatioKey, FlowRatioClause, ConfigUnsupportedReason.WholeKey, "must be a number in the original key range [0.01, 2]"));
        }

        return ConfigUnsupportedReason.Merge(reasons);
    }
}
