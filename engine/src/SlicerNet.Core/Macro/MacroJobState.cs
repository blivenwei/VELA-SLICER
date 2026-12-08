using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SlicerNet.Core.Macro;

/// <summary>Job time input; the engine never reads the clock.</summary>
public readonly record struct MacroTimestamp(int Year, int Month, int Day, int Hour, int Minute, int Second)
{
    internal string Text => string.Create(CultureInfo.InvariantCulture, $"{Year:D4}-{Month:D2}-{Day:D2}T{Hour:D2}:{Minute:D2}:{Second:D2}Z");
}

/// <summary>Per-job template state: globals, per-template occurrence counters (the k of <c>random</c>), the random seed, the time
/// input, the <c>~s</c> compile cache. Sequential writer path only (P8), not thread-safe; evaluate each insertion exactly once per
/// write.</summary>
public sealed class MacroJobState
{
    private readonly SortedDictionary<string, MacroValue> globals = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, ulong> occurrences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CompiledPattern> patternCache = new(StringComparer.Ordinal);

    public MacroJobState(ulong randomSeed, MacroTimestamp timestamp)
    {
        if (timestamp.Year is < 0 or > 9999 || timestamp.Month is < 1 or > 12 || timestamp.Day < 1
            || timestamp.Day > DateTime.DaysInMonth(Math.Max(1, timestamp.Year), timestamp.Month)
            || timestamp.Hour is < 0 or > 23 || timestamp.Minute is < 0 or > 59 || timestamp.Second is < 0 or > 59)
        {
            throw new ArgumentOutOfRangeException(nameof(timestamp), "not a valid UTC date and time");
        }

        RandomSeed = randomSeed;
        Timestamp = timestamp;
    }

    public ulong RandomSeed { get; }

    public MacroTimestamp Timestamp { get; }

    public MacroJobFacts? Facts { get; init; }

    public static MacroJobState CreateDefault() => new(0, new MacroTimestamp(2000, 1, 1, 0, 0, 0));

    internal SortedDictionary<string, MacroValue> Globals => globals;

    internal ulong NextOccurrence(string templateName)
    {
        occurrences.TryGetValue(templateName, out ulong k);
        occurrences[templateName] = k + 1;
        return k;
    }

    internal CompiledPattern GetPattern(string pattern)
    {
        if (!patternCache.TryGetValue(pattern, out CompiledPattern compiled))
        {
            compiled = CompiledPattern.Compile(pattern);
            patternCache[pattern] = compiled;
        }

        return compiled;
    }
}

/// <summary>Outcome of compiling a pattern (cached by text).</summary>
internal readonly record struct CompiledPattern(RegexCheck Check, Regex? Regex, string Error)
{
    public static CompiledPattern Compile(string pattern)
    {
        RegexCheck check = MacroRegex.TryCompile(pattern, out Regex? regex, out string error);
        return new CompiledPattern(check, regex, error);
    }
}
