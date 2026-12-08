using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vela.Desktop.PluginUi;

/// <summary>
/// An attribute value: a literal, <c>@key</c> (the plugin's strings, then the app's), or a binding <c>{path}</c> / <c>{!path}</c> /
/// <c>{path|format}</c> to the page state or, in a list template, <c>{item.x}</c>. Paths read object fields and <c>.length</c>;
/// no other expressions (computed values are put into the state by Python).
/// </summary>
internal sealed class UiBinding
{
    internal static readonly string[] Formats = ["count", "duration", "grams", "bytes", "date"];
    private static readonly Regex Path = new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)*$", RegexOptions.CultureInvariant);

    private UiBinding() { }

    internal string? Literal { get; private init; }
    internal string? Key { get; private init; }
    internal string[]? Segments { get; private init; }
    internal bool Negate { get; private init; }
    internal string? Format { get; private init; }

    internal bool IsPath => Segments is not null;
    internal string? StateKey => Segments is { } s && s[0] is not ("item" or "cell") ? s[0] : null;
    internal bool ReadsItem => Segments is { } s && s[0] == "item";
    /// <summary>Reads the drawn item's own state ({cell.lifted} ...), which changes without the page state.</summary>
    internal bool ReadsCell => Segments is { } s && s[0] == "cell";
    internal string? WritableKey => Segments is { Length: 1 } s && s[0] is not ("item" or "cell") && !Negate && Format is null ? s[0] : null;

    internal static UiBinding Of(string value)
    {
        if (TryParse(value, out var binding, out _)) return binding!;
        return new UiBinding { Literal = value };
    }

    internal static bool TryParse(string value, out UiBinding? binding, out string? why)
    {
        why = null;
        if (value.StartsWith("@@", StringComparison.Ordinal)) { binding = new UiBinding { Literal = value[1..] }; return true; }
        if (value.Length > 1 && value[0] == '@') { binding = new UiBinding { Key = value[1..] }; return true; }
        if (!(value.Length >= 2 && value[0] == '{' && value[^1] == '}')) { binding = new UiBinding { Literal = value }; return true; }
        var inner = value[1..^1].Trim();
        var negate = inner.StartsWith('!');
        if (negate) inner = inner[1..].Trim();
        string? format = null;
        var bar = inner.IndexOf('|');
        if (bar >= 0) { format = inner[(bar + 1)..].Trim(); inner = inner[..bar].Trim(); }
        binding = null;
        if (!Path.IsMatch(inner)) { why = "a binding is {path}, {!path} or {path|format}; \"" + inner + "\" is not a path."; return false; }
        if (format is not null && !Formats.Contains(format, StringComparer.Ordinal)) { why = "unknown format " + format + " (use " + string.Join(", ", Formats) + ")."; return false; }
        if (negate && format is not null) { why = "{!path} takes no format."; return false; }
        binding = new UiBinding { Segments = inner.Split('.'), Negate = negate, Format = format };
        return true;
    }

    internal object? Evaluate(UiState state, UiScope? scope, Func<string, string> translate)
    {
        if (Literal is not null) return Literal;
        if (Key is not null) return translate("@" + Key);
        var node = Read(Segments![0] switch { "item" => scope?.Item, "cell" => scope?.Cell, _ => state.Get(Segments[0]) }, Segments.Skip(1));
        if (Negate) return !Truthy(node);
        if (Format is not null) return Formatted(node, Format);
        return node;
    }

    private static JsonNode? Read(JsonNode? node, IEnumerable<string> rest)
    {
        foreach (var part in rest)
        {
            if (part == "length")
            {
                node = node switch
                {
                    JsonArray a => JsonValue.Create(a.Count),
                    JsonObject o => JsonValue.Create(o.Count),
                    JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonValue.Create(v.GetValue<string>().Length),
                    _ => null,
                };
                continue;
            }
            node = node is JsonObject o2 && o2.TryGetPropertyValue(part, out var next) ? next
                : node is JsonArray arr && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < arr.Count ? arr[i] : null;
            if (node is null) return null;
        }
        return node;
    }

    internal static bool Truthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0 && s != "false",
        JsonArray a => a.Count > 0,
        JsonObject => true,
        JsonValue v when v.GetValueKind() == JsonValueKind.True => true,
        JsonValue v when v.GetValueKind() == JsonValueKind.False => false,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => Num(v) != 0,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>() is { Length: > 0 } s2 && s2 != "false",
        _ => false,
    };

    internal static string Text(object? value, Func<string, string> translate)
    {
        var text = value switch
        {
            null => "",
            string s => s,
            bool b => b ? "true" : "false",
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => NumberText(Num(v)),
            JsonValue v when v.GetValueKind() is JsonValueKind.True => "true",
            JsonValue v when v.GetValueKind() is JsonValueKind.False => "false",
            JsonNode n => n.ToJsonString(),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        };
        return text.Length > 1 && text[0] == '@' && text[1] != '@' && value is not string ? translate(text) : text;
    }

    internal static double? Number(object? value) => value switch
    {
        double d => d,
        int i => i,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => Num(v),
        JsonValue v when v.GetValueKind() == JsonValueKind.String && double.TryParse(v.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };

    internal static double Num(JsonValue v) => double.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    internal static string NumberText(double d) => d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>count 1.1k, duration 1h 23m, grams 312g, bytes 1.2 MB, date 2026-11-20.</summary>
    internal static string Formatted(JsonNode? node, string format)
    {
        var number = Number(node);
        switch (format)
        {
            case "count":
                if (number is not { } n) return Text(node, k => k);
                var a = Math.Abs(n);
                return a < 1000 ? NumberText(Math.Round(n)) : a < 1_000_000 ? (n / 1000).ToString("0.#", CultureInfo.InvariantCulture) + "k" : (n / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture) + "m";
            case "duration":
                if (number is not { } s) return Text(node, k => k);
                var t = TimeSpan.FromSeconds(Math.Max(0, s));
                return t.TotalHours >= 1 ? string.Format(CultureInfo.InvariantCulture, "{0}h {1}m", (int)t.TotalHours, t.Minutes)
                    : t.TotalMinutes >= 1 ? string.Format(CultureInfo.InvariantCulture, "{0}m", t.Minutes) : string.Format(CultureInfo.InvariantCulture, "{0}s", (int)t.TotalSeconds);
            case "grams":
                if (number is not { } g) return Text(node, k => k);
                return g.ToString(g < 1 ? "0.#" : "0", CultureInfo.InvariantCulture) + "g";
            case "bytes":
                if (number is not { } b) return Text(node, k => k);
                string[] units = ["B", "KB", "MB", "GB", "TB"];
                var u = 0; var size = Math.Max(0, b);
                while (size >= 1024 && u < units.Length - 1) { size /= 1024; u++; }
                return (u == 0 ? NumberText(size) : size.ToString("0.#", CultureInfo.InvariantCulture)) + " " + units[u];
            case "date":
                if (number is { } stamp)
                {
                    var when = stamp > 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)stamp) : DateTimeOffset.FromUnixTimeSeconds((long)stamp);
                    return when.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                var text = Text(node, k => k);
                return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                    ? parsed.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : text;
            default:
                return Text(node, k => k);
        }
    }
}

/// <summary>What a template is drawn for: the item ({item.x}) and, in an ItemGrid, the item's own drawing state ({cell.x}).</summary>
internal sealed class UiScope(JsonNode? item, JsonObject? cell = null)
{
    internal JsonNode? Item { get; } = item;
    internal JsonObject? Cell { get; } = cell;
    internal event Action? CellChanged;

    private List<Action>? disposers;

    internal void OnDispose(Action stop) => (disposers ??= []).Add(stop);

    internal void Dispose()
    {
        CellChanged = null;
        if (disposers is null) return;
        foreach (var stop in disposers) stop();
        disposers = null;
    }

    internal void SetCell(string key, bool value)
    {
        if (Cell is null || Cell[key]?.GetValueKind() == (value ? System.Text.Json.JsonValueKind.True : System.Text.Json.JsonValueKind.False)) return;
        Cell[key] = value;
        CellChanged?.Invoke();
    }
}

internal enum UiChangeKind { Set, Append, Delete }

/// <summary>
/// The state of a page or dialog: JSON values by top-level key. Plugin changes arrive as operations after the generation
/// check of the session; controls follow the keys they bind, so only affected controls update. UI thread only.
/// </summary>
internal sealed class UiState
{
    internal const string AccountKey = "account", AppKey = "app";
    internal static readonly string[] Reserved = [AccountKey, AppKey];
    private readonly JsonObject values = new();

    internal event Action<string, UiChangeKind, JsonArray?>? Changed;

    internal JsonNode? Get(string key) => values.TryGetPropertyValue(key, out var v) ? v : null;

    internal IEnumerable<string> Keys => values.Select(p => p.Key);

    internal string SnapshotJson() => values.ToJsonString();

    internal void Set(string key, JsonNode? value)
    {
        var old = Get(key);
        if (old is not null && value is not null && JsonNode.DeepEquals(old, value)) return;
        if (old is null && value is null && values.ContainsKey(key)) return;
        values[key] = value?.DeepClone();
        Changed?.Invoke(key, UiChangeKind.Set, null);
    }

    internal void Append(string key, JsonArray items)
    {
        if (items.Count == 0) return;
        if (Get(key) is not JsonArray list)
        {
            values[key] = items.DeepClone();
            Changed?.Invoke(key, UiChangeKind.Set, null);
            return;
        }
        var added = new JsonArray();
        foreach (var item in items) { list.Add(item?.DeepClone()); added.Add(item?.DeepClone()); }
        Changed?.Invoke(key, UiChangeKind.Append, added);
    }

    internal void Delete(string key)
    {
        if (!values.Remove(key)) return;
        Changed?.Invoke(key, UiChangeKind.Delete, null);
    }

    internal IReadOnlyList<string> Apply(JsonArray ops)
    {
        var ignored = new List<string>();
        foreach (var op in ops.OfType<JsonArray>())
        {
            if (op.Count < 2 || op[0]?.GetValue<string>() is not { } kind || op[1]?.GetValue<string>() is not { } key) continue;
            if (Reserved.Contains(key)) { ignored.Add(key); continue; }
            switch (kind)
            {
                case "set": Set(key, op.Count > 2 ? op[2] : null); break;
                case "append": if (op.Count > 2 && op[2] is JsonArray items) Append(key, items); break;
                case "del": Delete(key); break;
            }
        }
        return ignored;
    }
}
