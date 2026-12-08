using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>Per-key status of the configuration comparison.</summary>
public enum ConfigDiffStatus
{
    Equal,
    Missing,
    Extra,
    Different,
    NumericEqual,
}

/// <summary>One compared key; values are the raw single-line texts (null when absent).</summary>
public sealed record ConfigDiffEntry(string Key, ConfigDiffStatus Status, string? ReferenceValue, string? CandidateValue)
{
    /// <summary>The `b01_config_diff.csv` status literal; null for <see cref="ConfigDiffStatus.Equal"/> (not listed).</summary>
    public string? CsvStatus => Status switch
    {
        ConfigDiffStatus.Missing => "missing",
        ConfigDiffStatus.Extra => "extra",
        ConfigDiffStatus.Different => "different",
        ConfigDiffStatus.NumericEqual => "numeric_equal",
        _ => null,
    };
}

/// <summary>
/// Key-by-key comparison of two single-line configurations. Works on raw value texts from
/// <see cref="ConfigLineFormat.ReadRaw"/>: it shares only the carrier split, the key types and the number grammar
/// with the engine, so defects in the engine's codec, layering or expansion cannot mask themselves.
/// </summary>
public static class ConfigComparison
{
    /// <summary>|c − r| ≤ 1e-9·|r| counts as numerically equal.</summary>
    public const double RelativeTolerance = 1e-9;

    public static IReadOnlyList<ConfigDiffEntry> Compare(IReadOnlyList<RawLineEntry> reference, IReadOnlyList<RawLineEntry> candidate)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidate);
        var r = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var c = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (RawLineEntry e in reference)
        {
            r[e.Key] = e.RawValue;
        }

        foreach (RawLineEntry e in candidate)
        {
            c[e.Key] = e.RawValue;
        }

        var keys = new SortedSet<string>(r.Keys, StringComparer.Ordinal);
        keys.UnionWith(c.Keys);
        var result = new List<ConfigDiffEntry>(keys.Count);
        foreach (string key in keys)
        {
            bool hasR = r.TryGetValue(key, out string? rv);
            bool hasC = c.TryGetValue(key, out string? cv);
            ConfigDiffStatus status = !hasC ? ConfigDiffStatus.Missing
                : !hasR ? ConfigDiffStatus.Extra
                : string.Equals(rv, cv, StringComparison.Ordinal) ? ConfigDiffStatus.Equal
                : NumericEqual(key, rv!, cv!) ? ConfigDiffStatus.NumericEqual
                : ConfigDiffStatus.Different;
            // Status is computed on the real values; the reported values of a credential key are redacted.
            result.Add(new ConfigDiffEntry(key, status, ConfigBlockExclusion.RedactValue(key, rv), ConfigBlockExclusion.RedactValue(key, cv)));
        }

        return result;
    }

    /// <summary>Numeric keys only: same element count, `nil` and percent positions, and each element within tolerance.</summary>
    public static bool NumericEqual(string key, string reference, string candidate)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidate);
        KeyDefinition? def = KeyRegistry.Find(key);
        if (def is null || !def.IsNumeric)
        {
            return false;
        }

        string[] a = def.IsVector ? ConfigTextCodec.SplitElements(reference, ',') : [reference];
        string[] b = def.IsVector ? ConfigTextCodec.SplitElements(candidate, ',') : [candidate];
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (!ElementEqual(def, a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ElementEqual(KeyDefinition def, string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }

        if (!ConfigTypes.TryParseElement(def, a, def.IsVector, out TypedElement x, out _) || !ConfigTypes.TryParseElement(def, b, def.IsVector, out TypedElement y, out _) || x.Kind != y.Kind)
        {
            return false;
        }

        return x.Kind switch
        {
            TypedKind.Real or TypedKind.Percent => Close(x.Number, y.Number),
            TypedKind.Whole => Close(x.IntegerValue, y.IntegerValue),
            TypedKind.Point => Close(x.Points[0], y.Points[0]) && Close(x.Points[1], y.Points[1]),
            _ => x == y,
        };
    }

    private static bool Close(double reference, double candidate) => Math.Abs(candidate - reference) <= RelativeTolerance * Math.Abs(reference);
}
