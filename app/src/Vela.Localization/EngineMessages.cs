using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vela.Localization;

public interface IEngineTextCatalog
{
    string Language { get; }
    string Get(string source, string? context = null);
    string GetPlural(string singular, string plural, long count, string? context = null);
}

/// <summary>One entry of SliceCore's message table. <see cref="Msgid"/> is the libslic3r original (positional placeholders) for
/// <c>origin.kind = libslic3r</c>; <see cref="Fallback"/> is the whole sentence used when a parameter is missing. Params carry
/// their name and, for a sentence taken from another item of the same reply, its static <c>ref</c>. A composite entry has an
/// empty template and its <see cref="Parts"/> instead.</summary>
public sealed record EngineMessageEntry(string Code, string Template, IReadOnlyList<(string Name, string? Ref)> Params,
    string OriginKind, string? Msgid, string? Msgctxt, string? MsgidPlural, string? Fallback,
    IReadOnlyList<EngineMessagePart>? Parts = null);

/// <summary>One part of a composite entry, rendered in order, each followed by its <see cref="Suffix"/>. A part with
/// <see cref="Repeat"/> is rendered once for each of the first <see cref="Max"/> items of that list parameter; the other parts
/// take the whole message's params.</summary>
public sealed record EngineMessagePart(string Template, IReadOnlyList<string> Params, string Suffix, string OriginKind, string? Msgid,
    string? Repeat, int? Max);

/// <summary>SliceCore's message table, <c>&lt;slicecore dir&gt;/assets/i18n/messages.json</c>, format 1. The engine does not
/// translate: each message comes with <c>message_id</c> + <c>params</c> and the application renders it in the UI language.
/// Translations ship next to it, <c>messages.&lt;language&gt;.json</c>, by message id with the English each translates; a
/// translation whose English is not the table's current text is not used.</summary>
public sealed class EngineMessageTable
{
    public const string RelativePath = "assets/i18n/messages.json";
    public const long MaximumBytes = 4 * 1024 * 1024;
    private readonly Dictionary<string, EngineMessageEntry> entries;
    private readonly Dictionary<string, Dictionary<string, (string[] En, string[] Text)>> translations = new(StringComparer.Ordinal);
    private EngineMessageTable(Dictionary<string, EngineMessageEntry> entries) => this.entries = entries;
    public int Count => entries.Count;
    public bool TryGet(string code, out EngineMessageEntry entry) => entries.TryGetValue(code, out entry!);
    public IReadOnlyCollection<string> TranslatedLanguages => translations.Keys;

    public IReadOnlyList<string>? Translation(string language, EngineMessageEntry entry)
    {
        if (!translations.TryGetValue(language, out var byCode) || !byCode.TryGetValue(entry.Code, out var t)) return null;
        string[] english = entry.Parts is { } parts ? [.. parts.Select(p => p.Template)] : [entry.Template];
        return english.SequenceEqual(t.En, StringComparer.Ordinal) && t.Text.Length == english.Length ? t.Text : null;
    }

    /// <summary>Adds one <c>messages.&lt;language&gt;.json</c>; values are strings or (composite entries) lists of strings. A
    /// malformed file throws.</summary>
    public void AddTranslations(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format) || !format.TryGetInt32(out int f) || f != 1
            || !root.TryGetProperty("language", out var lang) || lang.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("not a format 1 message translation");
        var byCode = new Dictionary<string, (string[], string[])>(StringComparer.Ordinal);
        foreach (var m in messages.EnumerateObject())
        {
            if (m.Value.ValueKind != JsonValueKind.Object || !m.Value.TryGetProperty("en", out var en) || !m.Value.TryGetProperty("text", out var text))
                throw new InvalidDataException(m.Name + ": translation without en or text");
            byCode[m.Name] = (Strings(m.Name, en), Strings(m.Name, text));
        }
        translations[lang.GetString()!] = byCode;

        static string[] Strings(string code, JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.String => [e.GetString()!],
            JsonValueKind.Array when e.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String) => [.. e.EnumerateArray().Select(x => x.GetString()!)],
            _ => throw new InvalidDataException(code + ": translation is not a string or a list of strings"),
        };
    }

    /// <summary>Loads the table next to <paramref name="executable"/>. The package's <c>BUILD.txt</c> sha256 line must match when
    /// present; without it (development builds) the table loads unchecked and <paramref name="note"/> says so. Any defect drops the
    /// whole table (null).</summary>
    public static EngineMessageTable? Load(string executable, out string note)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        string path = Path.Combine(directory, RelativePath);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { note = "no message table at " + path; return null; }
            if (info.Length > MaximumBytes) { note = "message table exceeds " + MaximumBytes + " bytes"; return null; }
            byte[] bytes = File.ReadAllBytes(path);
            string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            string? expected = ExpectedSha(Path.Combine(directory, "BUILD.txt"));
            if (expected is not null && expected != sha) { note = "message table SHA-256 " + sha + " differs from BUILD.txt " + expected; return null; }
            var table = Parse(bytes);
            note = (expected is null ? "message table loaded without a BUILD.txt check (sha256 " : "message table verified (sha256 ") + sha + ", " + table.Count + " entries)";
            // Translations: a missing or malformed file only drops that language (its messages show in English).
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, "messages.*.json").Order(StringComparer.Ordinal))
            {
                try
                {
                    if (new FileInfo(file).Length > MaximumBytes) throw new InvalidDataException("exceeds " + MaximumBytes + " bytes");
                    table.AddTranslations(File.ReadAllBytes(file));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
                { note += "; " + Path.GetFileName(file) + " skipped (" + ex.Message + ")"; }
            }
            note += "; translations: " + (table.translations.Count == 0 ? "none" : string.Join(", ", table.translations.Keys.Order(StringComparer.Ordinal)));
            return table;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        { note = "message table rejected: " + ex.Message; return null; }
    }

    private static string? ExpectedSha(string buildFile)
    {
        if (!File.Exists(buildFile)) return null;
        const string prefix = "messages: " + RelativePath + " sha256 ";
        foreach (var line in File.ReadLines(buildFile))
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..].Trim().ToLowerInvariant();
        return null;
    }

    public static EngineMessageTable Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format) || !format.TryGetInt32(out int f) || f != 1
            || !root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("not a format 1 message table");
        var entries = new Dictionary<string, EngineMessageEntry>(StringComparer.Ordinal);
        foreach (var m in messages.EnumerateArray())
        {
            string code = Text(m, "code") ?? throw new InvalidDataException("entry without code");
            string template = Text(m, "template") ?? throw new InvalidDataException(code + ": no template");
            if (!m.TryGetProperty("origin", out var origin) || Text(origin, "kind") is not { } kind) throw new InvalidDataException(code + ": no origin");
            if (kind != "composite" && Text(m, "syntax") != "named") throw new InvalidDataException(code + ": syntax must be named");
            if (!m.TryGetProperty("params", out var ps) || ps.ValueKind != JsonValueKind.Array) throw new InvalidDataException(code + ": no params");
            var parameters = new List<(string, string?)>();
            foreach (var p in ps.EnumerateArray())
                parameters.Add((Text(p, "name") ?? throw new InvalidDataException(code + ": parameter without name"), Text(p, "ref")));
            string? msgid = kind == "libslic3r" ? Text(origin, "msgid") ?? throw new InvalidDataException(code + ": libslic3r entry without msgid") : null;
            List<EngineMessagePart>? parts = null;
            if (kind == "composite")
            {
                if (!m.TryGetProperty("parts", out var ps2) || ps2.ValueKind != JsonValueKind.Array || ps2.GetArrayLength() == 0)
                    throw new InvalidDataException(code + ": composite entry without parts");
                parts = [];
                foreach (var part in ps2.EnumerateArray())
                {
                    string partTemplate = Text(part, "template") ?? throw new InvalidDataException(code + ": part without template");
                    if (!part.TryGetProperty("origin", out var po) || Text(po, "kind") is not ("libslic3r" or "slicernet") || !part.TryGetProperty("params", out var pp)
                        || pp.ValueKind != JsonValueKind.Array) throw new InvalidDataException(code + ": malformed part");
                    string partKind = Text(po, "kind")!;
                    string? partMsgid = partKind == "libslic3r" ? Text(po, "msgid") ?? throw new InvalidDataException(code + ": libslic3r part without msgid") : null;
                    int? max = part.TryGetProperty("max", out var mx) && mx.TryGetInt32(out int mv) && mv > 0 ? mv : null;
                    string? repeat = Text(part, "repeat");
                    if (repeat is not null && (max is null || !parameters.Any(x => x.Item1 == repeat))) throw new InvalidDataException(code + ": repeat without list parameter or max");
                    parts.Add(new(partTemplate, pp.EnumerateArray().Select(x => Text(x, "name") ?? throw new InvalidDataException(code + ": part parameter without name")).ToList(),
                        Text(part, "suffix") ?? "", partKind, partMsgid, repeat, max));
                }
            }
            var entry = new EngineMessageEntry(code, template, parameters, kind, msgid, Text(origin, "msgctxt"), Text(origin, "msgid_plural"), Text(m, "fallback"), parts);
            if (!entries.TryAdd(code, entry)) throw new InvalidDataException("duplicate code " + code);
        }
        return new(entries);
        static string? Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}

/// <summary>message_id + params → text in the UI language. Each failing step falls back: translation → English template with the
/// params → the engine's English message. Never throws; the upload gate reads rule ids only, never this text.</summary>
public static class EngineMessageRenderer
{
    public const string SupplementContext = "slicecore";

    public static string Render(EngineMessageTable? table, IEngineTextCatalog catalog, string? messageId, JsonElement? parameters, string english,
        Func<string, string?>? resolveRef = null)
    {
        if (table is null || messageId is null || catalog.Language == "en" || !table.TryGet(messageId, out var entry)) return english;
        var translation = table.Translation(catalog.Language, entry);
        if (entry.Parts is { } parts) return Composite(parts, catalog, parameters, english, translation);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parameters is { ValueKind: JsonValueKind.Object } given)
            foreach (var p in given.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) values[p.Name] = p.Value.GetString()!;
        foreach (var (name, reference) in entry.Params)
        {
            if (reference is not null && values.ContainsKey(name) && resolveRef?.Invoke(reference) is { } rendered) values[name] = rendered;
            else if (values.TryGetValue(name, out var quoted) && values.TryGetValue(name + NestedId, out var nestedId))
                values[name] = Render(table, catalog, nestedId, Nested(values, name), quoted, resolveRef);
        }
        if (entry.Fallback is not null && entry.Params.Any(p => !values.ContainsKey(p.Name)))
            return catalog.Get(entry.Fallback, SupplementContext);
        // The engine's English must be this entry rendered in English, possibly behind a leading frame ("<code>: " + sentence); the
        // frame is kept. Anything else shows the English.
        if (entry.Fallback is null)
        {
            var expected = FillNamed(entry.Template, OriginalValues(parameters, entry));
            if (expected is null || expected.Length == 0 || !english.EndsWith(expected, StringComparison.Ordinal)) return english;
            var frame = english[..^expected.Length];
            return Localized(entry, catalog, values, translation?[0]) is { } text ? frame + text : english;
        }
        return Localized(entry, catalog, values, translation?[0]) ?? english;
    }

    /// <summary>A parameter that quotes another message comes with <c>&lt;name&gt;.@id</c> (that message's id) and
    /// <c>&lt;name&gt;.&lt;param&gt;</c> (its params, possibly nested); the quoted message is rendered on its own and put into this one.</summary>
    public const string NestedId = ".@id";

    private static JsonElement Nested(Dictionary<string, string> values, string name)
    {
        string prefix = name + ".";
        var inner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
            if (key.StartsWith(prefix, StringComparison.Ordinal) && key != name + NestedId) inner[key[prefix.Length..]] = value;
        return JsonSerializer.SerializeToElement(inner);
    }

    /// <summary>A composite entry: the engine's English must be the parts rendered in English (possibly behind a frame); then each
    /// part is localized on its own and joined with its suffix. Anything that does not match shows the English.</summary>
    private static string Composite(IReadOnlyList<EngineMessagePart> parts, IEngineTextCatalog catalog, JsonElement? parameters, string english,
        IReadOnlyList<string>? translation)
    {
        var expected = Compose(parts, parameters, null, null);
        if (expected is null || expected.Length == 0 || !english.EndsWith(expected, StringComparison.Ordinal)) return english;
        return Compose(parts, parameters, catalog, translation) is { } text ? english[..^expected.Length] + text : english;
    }

    private static string? Compose(IReadOnlyList<EngineMessagePart> parts, JsonElement? parameters, IEngineTextCatalog? catalog, IReadOnlyList<string>? translation)
    {
        var whole = Strings(parameters);
        var sb = new StringBuilder();
        for (int index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            var translated = translation?[index];
            if (part.Repeat is { } list)
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } given || !given.TryGetProperty(list, out var items)) continue;
                if (items.ValueKind != JsonValueKind.Array) return null;
                foreach (var item in items.EnumerateArray().Take(part.Max!.Value))
                {
                    if (item.ValueKind != JsonValueKind.Object || Part(part, Strings(item), catalog, translated) is not { } text) return null;
                    sb.Append(text).Append(part.Suffix);
                }
                continue;
            }
            if (Part(part, whole, catalog, translated) is not { } rendered) return null;
            sb.Append(rendered).Append(part.Suffix);
        }
        return sb.ToString();
    }

    private static string? Part(EngineMessagePart part, Dictionary<string, string> values, IEngineTextCatalog? catalog, string? translation)
    {
        if (catalog is null) return FillNamed(part.Template, values);
        if (part.OriginKind == "libslic3r")
        {
            string translated = catalog.Get(part.Msgid!);
            if (translated != part.Msgid && SamePositional(translated, part.Msgid!)
                && FillPositional(translated, part.Params.Select(values.GetValueOrDefault).ToList()) is { } positional)
                return LikeTemplate(positional, part.Msgid!, part.Template);
        }
        return Named(part.Template, translation, catalog, values);
    }

    /// <summary>A named template in the UI language: SliceCore's translation by message id, else the "slicecore" supplement, else
    /// the English. A translation that drops, adds or cannot fill a parameter is not used, so a value is never lost.</summary>
    private static string? Named(string template, string? translation, IEngineTextCatalog catalog, Dictionary<string, string> values)
    {
        foreach (var candidate in new[] { translation, catalog.Get(template, SupplementContext) })
            if (candidate is { Length: > 0 } && candidate != template && NamesOf(candidate).SetEquals(NamesOf(template)) && FillNamed(candidate, values) is { } text)
                return text;
        return FillNamed(template, values);
    }

    /// <summary>A msgid may end in line breaks the table's template drops; the translation follows the template there, so the shown
    /// text has no extra empty line.</summary>
    private static string LikeTemplate(string translated, string msgid, string template) =>
        msgid.EndsWith('\n') && !template.EndsWith('\n') ? translated.TrimEnd('\n') : translated;

    private static Dictionary<string, string> Strings(JsonElement? parameters)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parameters is { ValueKind: JsonValueKind.Object } given)
            foreach (var p in given.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) values[p.Name] = p.Value.GetString()!;
        return values;
    }

    private static Dictionary<string, string> OriginalValues(JsonElement? parameters, EngineMessageEntry entry)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parameters is { ValueKind: JsonValueKind.Object } given)
            foreach (var p in given.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) values[p.Name] = p.Value.GetString()!;
        return values;
    }

    private static string? Localized(EngineMessageEntry entry, IEngineTextCatalog catalog, Dictionary<string, string> values, string? translation)
    {
        if (entry.OriginKind == "libslic3r")
        {
            long count = values.TryGetValue("count", out var n) && long.TryParse(n, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var c) ? c : 1;
            string translated = entry.MsgidPlural is { } plural ? catalog.GetPlural(entry.Msgid!, plural, count, entry.Msgctxt) : catalog.Get(entry.Msgid!, entry.Msgctxt);
            if (translated != entry.Msgid && translated != entry.MsgidPlural && SamePositional(translated, entry.Msgid!)
                && FillPositional(translated, entry.Params.Select(p => values.GetValueOrDefault(p.Name)).ToList()) is { } positional)
                return LikeTemplate(positional, entry.Msgid!, entry.Template);
        }
        return Named(entry.Template, translation, catalog, values);
    }

    /// <summary>Named syntax: <c>{name}</c>; <c>[…]</c> optional segment written only when all its parameters have values; doubled
    /// <c>{ } [ ]</c> are literal. In a run of <c>[</c> of odd length the first opens a segment, the rest pair up as literals; in a
    /// segment the last <c>]</c> of the first odd run closes it. Null on a missing required parameter or a malformed template.</summary>
    public static string? FillNamed(string template, IReadOnlyDictionary<string, string> values)
    {
        var sb = new StringBuilder(template.Length + 32);
        int i = 0;
        while (i < template.Length)
        {
            if (template[i] == '[' && Run(template, i) % 2 == 1)
            {
                int close = OddRunEnd(template, i + 1, ']');
                if (close < 0) return null;
                var optional = Fill(template[(i + 1)..close], values, out bool complete);
                if (optional is null) return null;
                if (complete) sb.Append(optional);
                i = close + 1;
                continue;
            }
            int next = NextOptional(template, i);
            var part = Fill(template[i..next], values, out bool all);
            if (part is null || !all) return null;
            sb.Append(part);
            i = next;
        }
        return sb.ToString();
    }

    private static string? Fill(string t, IReadOnlyDictionary<string, string> values, out bool complete)
    {
        complete = true;
        var sb = new StringBuilder(t.Length + 16);
        for (int i = 0; i < t.Length;)
        {
            char c = t[i];
            if (c is '{' or '}' or '[' or ']' && i + 1 < t.Length && t[i + 1] == c) { sb.Append(c); i += 2; }
            else if (c == '{')
            {
                int close = t.IndexOf('}', i + 1);
                if (close < 0) return null;
                if (values.TryGetValue(t[(i + 1)..close], out var value)) sb.Append(value); else complete = false;
                i = close + 1;
            }
            else { sb.Append(c); i++; }
        }
        return sb.ToString();
    }

    private static int Run(string t, int i)
    {
        int j = i;
        while (j < t.Length && t[j] == t[i]) j++;
        return j - i;
    }

    private static int OddRunEnd(string t, int from, char c)
    {
        for (int i = from; i < t.Length;)
        {
            if (t[i] != c) { i++; continue; }
            int n = Run(t, i);
            if (n % 2 == 1) return i + n - 1;
            i += n;
        }
        return -1;
    }

    private static int NextOptional(string t, int from)
    {
        for (int i = from; i < t.Length;)
        {
            if (t[i] != '[') { i++; continue; }
            int n = Run(t, i);
            if (n % 2 == 1) return i;
            i += n;
        }
        return t.Length;
    }

    private static HashSet<string> NamesOf(string t)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < t.Length;)
        {
            if (t[i] is '{' or '}' && i + 1 < t.Length && t[i + 1] == t[i]) { i += 2; continue; }
            if (t[i] == '{' && t.IndexOf('}', i + 1) is var close and > 0) { names.Add(t[(i + 1)..close]); i = close + 1; continue; }
            i++;
        }
        return names;
    }

    private static List<string> Positional(string t)
    {
        var result = new List<string>();
        for (int i = 0; i < t.Length; i++)
        {
            if (t[i] != '%' || i + 1 >= t.Length) continue;
            if (t[i + 1] == '%') { i++; continue; }
            if (Placeholder(t, i, out int end, out int number)) { result.Add(number > 0 ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : "*"); i = end - 1; }
        }
        return result;
    }

    private static bool SamePositional(string translated, string msgid)
    {
        var a = Positional(translated); var b = Positional(msgid);
        return a.Count == b.Count && a.Order(StringComparer.Ordinal).SequenceEqual(b.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    /// <summary>Positional fill: <c>%N%</c> takes parameter N, printf conversions take the next in order (a translation cannot
    /// reorder them, as in the original); <c>%%</c> is a literal %. Null on a missing value.</summary>
    private static string? FillPositional(string t, IReadOnlyList<string?> values)
    {
        var sb = new StringBuilder(t.Length + 32);
        int next = 0;
        for (int i = 0; i < t.Length;)
        {
            if (t[i] != '%' || i + 1 >= t.Length) { sb.Append(t[i++]); continue; }
            if (t[i + 1] == '%') { sb.Append('%'); i += 2; continue; }
            if (!Placeholder(t, i, out int end, out int number)) { sb.Append(t[i++]); continue; }
            int k = number > 0 ? number - 1 : next++;
            if (k >= values.Count || values[k] is not { } value) return null;
            sb.Append(value);
            i = end;
        }
        return sb.ToString();
    }

    private static bool Placeholder(string t, int i, out int end, out int number)
    {
        number = 0;
        int j = i + 1;
        while (j < t.Length && char.IsAsciiDigit(t[j])) j++;
        if (j > i + 1 && j < t.Length && t[j] == '%')
        {
            number = int.Parse(t.AsSpan(i + 1, j - i - 1), System.Globalization.CultureInfo.InvariantCulture);
            end = j + 1;
            return number > 0;
        }
        j = i + 1;
        while (j < t.Length && "-+ #0123456789.lhzjt".Contains(t[j], StringComparison.Ordinal)) j++;
        end = j + 1;
        return j < t.Length && "sdiufFeEgGxXc".Contains(t[j], StringComparison.Ordinal);
    }
}
