using System.Text.Json;
using Vela.Contracts;

namespace Vela.Desktop.FirstRunParity;

public sealed record FirstRunStartupDecision(bool RequiresSetup, string? Region);

/// <summary>Reads the existing preferences authority. Does not install presets or write completion.</summary>
public static class FirstRunStartupPolicy
{
    public const int MaximumPreferenceBytes = 1024 * 1024;
    public static KernelResult<FirstRunStartupDecision> Read(string preferencesPath)
    {
        if (string.IsNullOrWhiteSpace(preferencesPath)) return new(ErrorCode.InvalidArgument, null);
        try
        {
            using var stream = new FileStream(preferencesPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumPreferenceBytes) return new(ErrorCode.ConfigurationInvalid, null, "Preferences exceed the supported size.");
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
            var root = json.RootElement;
            if (!UniqueObject(root)) return new(ErrorCode.ConfigurationInvalid, null);
            string? region = null;
            if (root.TryGetProperty("app", out var app))
            {
                if (!UniqueObject(app)) return new(ErrorCode.ConfigurationInvalid, null);
                if (app.TryGetProperty("region", out var value))
                {
                    if (value.ValueKind != JsonValueKind.String) return new(ErrorCode.ConfigurationInvalid, null);
                    region = value.GetString();
                }
            }
            bool finished = false;
            if (root.TryGetProperty("firstguide", out var guide))
            {
                if (!UniqueObject(guide)) return new(ErrorCode.ConfigurationInvalid, null);
                if (guide.TryGetProperty("finish", out var value))
                {
                    if (value.ValueKind != JsonValueKind.String) return new(ErrorCode.ConfigurationInvalid, null);
                    string? marker = value.GetString();
                    if (marker is not ("0" or "1" or "")) return new(ErrorCode.ConfigurationInvalid, null);
                    finished = marker == "1";
                }
            }
            return new(ErrorCode.Success, new(!finished, region));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return new(ErrorCode.Success, new(true, null)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
    }
    private static bool UniqueObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => keys.Add(property.Name));
    }
}
