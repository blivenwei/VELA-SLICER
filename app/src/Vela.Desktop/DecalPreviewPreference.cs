using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop;

/// <summary>How the text and shapes tool previews an edit: the grey stand-in, the projected mask, or both. With the solid preview on
/// (app.decal_solid, the default) the first slot is the solid; the grey stand-in only stands in when no solid can be built.</summary>
internal enum DecalPreviewMode { Proxy, Projection, Both }

/// <summary>The remembered preview mode, app.decal_preview in preferences.json: "solid" (or the older "proxy"), "projection" or
/// "both". Missing or unreadable: the default.</summary>
internal static class DecalPreviewPreference
{
    internal const string Key = "decal_preview";
    /// <summary>The solid; with the solid preview off, both.</summary>
    internal static DecalPreviewMode Default => DebugSettings.DecalSolid ? DecalPreviewMode.Proxy : DecalPreviewMode.Both;
    internal static readonly string[] Values = ["proxy", "projection", "both"];

    private static PreferencesTransactionStore Store() => new(Path.Combine(DataRoot.Root, "preferences.json"));

    /// <summary>The stored word: the first slot is "solid" while the solid preview is on.</summary>
    internal static string Text(DecalPreviewMode mode) => mode == DecalPreviewMode.Proxy && DebugSettings.DecalSolid ? "solid" : Values[(int)mode];

    /// <summary>"solid" and the older "proxy" are both the first slot.</summary>
    internal static DecalPreviewMode Parse(string? value) => value == "solid" ? DecalPreviewMode.Proxy : Array.IndexOf(Values, value) is var i and >= 0 ? (DecalPreviewMode)i : Default;

    /// <summary>Reads the stored mode (call off the UI thread: the store reads the file synchronously).</summary>
    internal static DecalPreviewMode Load()
    {
        try
        {
            _ = DebugSettings.DecalSolid;   // read here, off the UI thread
            var read = Store().Read();
            if (!read.IsSuccess || read.Value is null) return Default;
            var app = JsonNode.Parse(read.Value.Document.GetRawText())?["app"] as JsonObject;
            return Parse(app?[Key] is JsonValue value && value.TryGetValue<string>(out var stored) ? stored : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return Default; }
    }

    internal static Task<KernelResult> SaveAsync(DecalPreviewMode mode) => Task.Run(async () =>
    {
        var saved = await Store().UpdateAsync(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            var app = root["app"] as JsonObject ?? (JsonObject)(root["app"] = new JsonObject());
            app[Key] = Text(mode);
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new KernelResult(ErrorCode.Success) : new KernelResult(saved.ErrorCode, saved.Message);
    });
}
