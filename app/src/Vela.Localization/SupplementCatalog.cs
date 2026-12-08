using System.Text.Json;

namespace Vela.Localization;

/// <summary>Per-feature UI text supplements: <c>I18n/&lt;lang&gt;/supplements/&lt;feature&gt;.json</c>, schema
/// <c>orca.ui_supplement/1</c>. The base MO catalog wins; a supplement only fills sources the MO does not translate. Files load
/// in ordinal file-name order; on a key defined twice the first file wins and a warning is recorded. A malformed file is skipped
/// with a warning (the UI then shows the English source).</summary>
public sealed class SupplementCatalog
{
    public const string Schema = "orca.ui_supplement/1";
    public const string DirectoryName = "supplements";
    public const long MaximumFileBytes = 1024 * 1024;
    private readonly Dictionary<string, string> messages;
    public IReadOnlyList<string> Warnings { get; }
    public IReadOnlyList<string> Features { get; }
    public int Count => messages.Count;
    public static SupplementCatalog Empty { get; } = new(new(StringComparer.Ordinal), [], []);

    private SupplementCatalog(Dictionary<string, string> messages, IReadOnlyList<string> features, IReadOnlyList<string> warnings)
    { this.messages = messages; Features = features; Warnings = warnings; }

    public static SupplementCatalog Load(string directory)
    {
        if (!Directory.Exists(directory)) return Empty;
        var messages = new Dictionary<string, string>(StringComparer.Ordinal);
        var origins = new Dictionary<string, string>(StringComparer.Ordinal);
        var features = new List<string>();
        var warnings = new List<string>();
        var files = Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly);
        Array.Sort(files, StringComparer.Ordinal);
        foreach (var file in files)
        {
            string name = Path.GetFileName(file);
            Dictionary<string, string> entries;
            try { entries = Parse(file); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            { warnings.Add(name + ": skipped (" + ex.Message + ")"); continue; }
            features.Add(Path.GetFileNameWithoutExtension(name));
            foreach (var (key, value) in entries)
            {
                if (messages.TryGetValue(key, out var existing))
                {
                    if (existing != value) warnings.Add(name + ": \"" + Printable(key) + "\" already defined by " + origins[key] + "; kept the first.");
                    continue;
                }
                messages[key] = value; origins[key] = name;
            }
        }
        return new(messages, features, warnings);
    }

    public bool TryGet(string source, string? context, out string translation)
    {
        translation = "";
        if (source.Length == 0) return false;
        string key = context is null ? source : context + '\u0004' + source;
        return messages.TryGetValue(key, out translation!) && translation.Length > 0;
    }

    /// <summary>Checks one supplement file with the parser <see cref="Load"/> uses. Null = valid; otherwise the reason the loader
    /// would skip the file.</summary>
    public static string? Validate(string file)
    {
        try { Parse(file); return null; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    /// <summary>Every supplement problem under an I18n root (all languages): invalid files and cross-file conflicts.</summary>
    public static IReadOnlyList<string> ValidateTree(string i18nRoot)
    {
        var problems = new List<string>();
        if (!Directory.Exists(i18nRoot)) return problems;
        var languages = Directory.GetDirectories(i18nRoot);
        Array.Sort(languages, StringComparer.Ordinal);
        foreach (var language in languages)
        {
            var catalog = Load(Path.Combine(language, DirectoryName));
            problems.AddRange(catalog.Warnings.Select(w => Path.GetFileName(language) + "/" + DirectoryName + "/" + w));
        }
        return problems;
    }

    private static Dictionary<string, string> Parse(string file)
    {
        var info = new FileInfo(file);
        if (info.Length > MaximumFileBytes) throw new InvalidDataException("file exceeds " + MaximumFileBytes + " bytes");
        using var document = JsonDocument.Parse(File.ReadAllBytes(file), new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String || schema.GetString() != Schema)
            throw new InvalidDataException(LooksFlat(root)
                ? "flat key/value map; the loader needs {\"schema\": \"" + Schema + "\", \"feature\": \"<name>\", \"messages\": { \"English source\": \"translation\" }} (docs/ui-text-supplements.md)"
                : "schema must be " + Schema);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("messages", out var plain)) Add(entries, plain, null);
        if (root.TryGetProperty("contexts", out var contexts))
        {
            if (contexts.ValueKind != JsonValueKind.Object) throw new InvalidDataException("contexts must be an object");
            foreach (var context in contexts.EnumerateObject())
            {
                if (context.Name.Length == 0) throw new InvalidDataException("empty context");
                Add(entries, context.Value, context.Name);
            }
        }
        return entries;
    }

    private static bool LooksFlat(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("schema", out _) && !root.TryGetProperty("messages", out _)
        && root.EnumerateObject().Any() && root.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.String);

    private static void Add(Dictionary<string, string> entries, JsonElement map, string? context)
    {
        if (map.ValueKind != JsonValueKind.Object) throw new InvalidDataException("messages must be an object");
        foreach (var item in map.EnumerateObject())
        {
            if (item.Name.Length == 0 || item.Value.ValueKind != JsonValueKind.String || item.Value.GetString()!.Length == 0)
                throw new InvalidDataException("every message needs a non-empty source and translation");
            string key = context is null ? item.Name : context + '\u0004' + item.Name;
            if (!entries.TryAdd(key, item.Value.GetString()!)) throw new InvalidDataException("duplicate source \"" + Printable(item.Name) + "\"");
        }
    }

    private static string Printable(string key) => key.Replace('\u0004', '|');
}
