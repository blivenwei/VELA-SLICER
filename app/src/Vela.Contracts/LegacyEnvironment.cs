using System.Collections;
using System.Runtime.CompilerServices;
namespace Vela.Contracts;

/// <summary>The software's environment variables are named <c>VELA_*</c>; the old <c>ORCA_*</c> names stay valid: before anything
/// reads them, each <c>ORCA_X</c> without a <c>VELA_X</c> is copied to it in this process (a set <c>VELA_X</c> always wins). Likewise
/// <c>U1_ORCA_TEMP_RUN</c> to <c>VELA_TEMP_RUN</c>. Variables the native bridge or SliceCore reads under the old name (for example
/// <c>ORCA_PROFILE_DATA_DIR</c>) are only copied, never removed. Idempotent; runs from a module initializer and each Main.</summary>
public static class LegacyEnvironment
{
    public const string OldPrefix = "ORCA_";
    public const string NewPrefix = "VELA_";
    private static readonly (string Old, string New)[] Renamed = [("U1_ORCA_TEMP_RUN", "VELA_TEMP_RUN")];

    public static string? NewName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        foreach (var (old, renamed) in Renamed) if (string.Equals(name, old, StringComparison.OrdinalIgnoreCase)) return renamed;
        return name.Length > OldPrefix.Length && name.StartsWith(OldPrefix, StringComparison.OrdinalIgnoreCase) ? NewPrefix + name[OldPrefix.Length..] : null;
    }

    public static IReadOnlyList<(string Name, string Value)> Copies(IDictionary variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in variables)
            if (entry.Key is string key && entry.Value is string { Length: > 0 }) present.Add(key);
        var copies = new List<(string, string)>();
        foreach (DictionaryEntry entry in variables)
            if (entry.Key is string key && entry.Value is string { Length: > 0 } value && NewName(key) is { } target && !present.Contains(target))
                copies.Add((target, value));
        return copies;
    }

    public static void Apply()
    {
        foreach (var (name, value) in Copies(Environment.GetEnvironmentVariables())) Environment.SetEnvironmentVariable(name, value);
    }

#pragma warning disable CA2255 // the variables must be in place before any library code reads them, also in test hosts without a Main
    [ModuleInitializer]
    internal static void Initialize() => Apply();
#pragma warning restore CA2255
}
