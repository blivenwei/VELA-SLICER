using System.Collections.Immutable;
using System.Text.Json;

namespace Vela.Application;

/// <summary>SliceCore's own identity and capability table, read from the <c>sliceCore</c> member the SliceCore front Worker
/// appends to the hello / engine reply data (schema <c>slicecore.worker-identity/1</c>). The original Worker's fields keep their
/// meaning; this only says which engine fronts the session and which commands it serves. <see cref="Handling"/> per command:
/// self, partial, forwarded or unsupported; a command not in the table takes <see cref="DefaultHandling"/>.</summary>
public sealed record SliceCoreIdentity(string Engine, string Version, string? Commit, long? ValidatorVersion, string? RulesVersion,
    string Upstream, string DefaultHandling, ImmutableDictionary<string, string> Commands)
{
    public const string Schema = "slicecore.worker-identity/1";
    public const string Unsupported = "unsupported";

    public string Handling(string command) => Commands.TryGetValue(command, out var handling) ? handling : DefaultHandling;

    public bool Serves(string command) => Handling(command) != Unsupported;

    /// <summary>The <c>sliceCore</c> member of hello / engine data; null when absent or of another schema. A malformed member is null
    /// too: the session then behaves as without it.</summary>
    public static SliceCoreIdentity? TryRead(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } d || !d.TryGetProperty("sliceCore", out var s) || s.ValueKind != JsonValueKind.Object
            || Text(s, "schema") != Schema || Text(s, "engine") is not { } engine || Text(s, "version") is not { } version
            || Text(s, "upstream") is not { } upstream || Text(s, "defaultHandling") is not { } fallback
            || !s.TryGetProperty("commands", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return null;
        var commands = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            if (Text(row, "command") is not { } command || Text(row, "handling") is not { } handling || !commands.TryAdd(command, handling)) return null;
        }
        long? validator = null; string? rules = null;
        if (s.TryGetProperty("validator", out var v) && v.ValueKind == JsonValueKind.Object)
        {
            validator = v.TryGetProperty("validatorVersion", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var number) ? number : null;
            rules = Text(v, "rulesVersion");
        }
        return new(engine, version, Text(s, "commit"), validator, rules, upstream, fallback, commands.ToImmutable());
        static string? Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>No reference Worker behind SliceCore (upstream "none"): only commands it serves succeed.</summary>
    public bool Standalone => Upstream == "none";

    public override string ToString() =>
        Engine + " " + Version + (Commit is { } c ? " (" + c + ")" : "") + (ValidatorVersion is { } n ? " validator " + n + " / " + RulesVersion : "")
        + (Standalone ? ", standalone" : "");
}
