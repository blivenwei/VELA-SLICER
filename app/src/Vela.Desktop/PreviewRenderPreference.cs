using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Rendering;
namespace Vela.Desktop;

/// <summary>The WebGPU preview style and quality the user chose, kept in preview-render.json in the user data directory.
/// VELA_PREVIEW_WEBGPU_STYLE (a style id: layers, smooth, matte, clay, realistic, or the file name of a user style) and
/// VELA_PREVIEW_WEBGPU_QUALITY (low, medium, high, ultra) override them for the session; an overridden value is not saved.</summary>
internal static class PreviewRenderPreference
{
    public const string StyleVariable = "VELA_PREVIEW_WEBGPU_STYLE";
    public const string QualityVariable = "VELA_PREVIEW_WEBGPU_QUALITY";
    private static string FilePath => Path.Combine(Vela.Application.DataRoot.Root, "preview-render.json");

    public static bool StyleOverridden => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(StyleVariable));
    public static bool QualityOverridden => ParseQuality(Environment.GetEnvironmentVariable(QualityVariable), out _);

    /// <summary>Style id: the override, the saved one, or "layers". A user style as its file name (resolved by <see cref="Resolve"/>).</summary>
    public static string LoadStyle()
    {
        if (Environment.GetEnvironmentVariable(StyleVariable) is { Length: > 0 } forced) return forced.Trim().ToLowerInvariant();
        return Field("style") ?? "layers";
    }

    public static PreviewQuality? LoadQuality()
    {
        if (ParseQuality(Environment.GetEnvironmentVariable(QualityVariable), out var forced)) return forced;
        return ParseQuality(Field("quality"), out var saved) ? saved : null;
    }

    /// <summary>The catalog entry of <paramref name="id"/> ("user:name", or the file name with or without .json), or layers.</summary>
    public static PreviewStyleEntry Resolve(IReadOnlyList<PreviewStyleEntry> catalog, string id) => ResolveName(catalog,
        id.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? id[..^5] : id);

    private static PreviewStyleEntry ResolveName(IReadOnlyList<PreviewStyleEntry> catalog, string id) =>
        Find(catalog, id) ?? Find(catalog, "user:" + id)
        ?? (PreviewStyleCatalog.LegacyIds.TryGetValue(id.StartsWith("user:", StringComparison.OrdinalIgnoreCase) ? id : "user:" + id, out var successor)
            ? Find(catalog, successor) : null)
        ?? catalog[0];

    private static PreviewStyleEntry? Find(IReadOnlyList<PreviewStyleEntry> catalog, string id) =>
        catalog.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static void SaveStyle(string id) { if (!StyleOverridden) Write("style", id); }
    public static void SaveQuality(PreviewQuality? quality) { if (!QualityOverridden) Write("quality", quality?.ToString().ToLowerInvariant() ?? "auto"); }

    private static bool ParseQuality(string? text, out PreviewQuality? quality)
    {
        quality = text?.Trim().ToLowerInvariant() switch
        { "low" => PreviewQuality.Low, "medium" => PreviewQuality.Medium, "high" => PreviewQuality.High, "ultra" => PreviewQuality.Ultra, _ => null };
        return quality is not null;
    }

    internal static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A string field of the file, or null when missing, of another type, or the file is broken.</summary>
    private static string? Field(string key)
    {
        try { return Text(Read()?[key]); }
        catch (ArgumentException error)
        {
            Vela.Application.Diagnostics.AppLog.Warning("preview", "preview-render.json unreadable, using defaults: " + error.Message);
            return null;
        }
    }

    private static JsonObject? Read()
    {
        try { return File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("preview", "preview-render.json unreadable, using defaults: " + error.Message);
            return null;
        }
    }

    private static void Write(string key, string value)
    {
        try
        {
            JsonObject root;
            try { root = Read() ?? []; root[key] = value; }
            catch (ArgumentException) { root = new JsonObject { [key] = value }; }
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, root.ToJsonString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("preview", "preview-render.json not saved: " + error.Message);
        }
    }
}
