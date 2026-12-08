using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Vela.Application.Device.Agents;

/// <summary>A text a plugin agent pushes (setup title / detail / info / action labels, a printer row's detail, status labels),
/// kept as the plugin sent it and put into the UI language each time it is shown, so a language switch needs no new push. A text
/// is a string ("@key" of the plugin's strings, or plain text shown as it is) or a list ["@key" or a format, arg, ...] whose
/// args are texts too and replace {0}, {1}... and %1%, %2%... of the first item once it is localized.</summary>
public sealed class PluginText : IEquatable<PluginText>
{
    public static PluginText Empty { get; } = new("", []);

    private PluginText(string format, ImmutableArray<PluginText> args) { Format = format; Args = args; }

    public string Format { get; }
    public ImmutableArray<PluginText> Args { get; }

    public static PluginText Plain(string? text) => string.IsNullOrEmpty(text) ? Empty : new(text, []);

    public static PluginText Read(JsonNode? node) => node switch
    {
        null => Empty,
        JsonArray a when a.Count == 0 => Empty,
        JsonArray a => new(Read(a[0]).Format, [.. a.Skip(1).Select(Read)]),
        _ => Plain(AgentPrinterStatus.Str(node)),
    };

    /// <summary>The text in the UI language of the moment: <paramref name="localize"/> turns "@key" into the plugin's text (plain
    /// text passes through); without it the text shows as given.</summary>
    public string Show(Func<string, string>? localize)
    {
        var shown = localize is null || Format.Length == 0 ? Format : localize(Format);
        for (var i = 0; i < Args.Length; i++)
        {
            var arg = Args[i].Show(localize);
            shown = shown.Replace("%" + (i + 1) + "%", arg, StringComparison.Ordinal).Replace("{" + i + "}", arg, StringComparison.Ordinal);
        }
        return shown;
    }

    public override string ToString() => Show(null);

    public bool Equals(PluginText? other) => other is not null && Format == other.Format && Args.SequenceEqual(other.Args);
    public override bool Equals(object? obj) => obj is PluginText t && Equals(t);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Format, StringComparer.Ordinal);
        foreach (var a in Args) hash.Add(a);
        return hash.ToHashCode();
    }
}
