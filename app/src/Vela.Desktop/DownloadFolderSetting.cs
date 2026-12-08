using Vela.Application;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop;

/// <summary>Where Home, plugin pages and the online model library put downloaded models: <c>user-data\downloads</c> unless the user
/// chose another folder (<c>app.download_folder</c> in preferences.json).</summary>
internal static class DownloadFolderSetting
{
    internal const string Key = "download_folder";
    private static PreferencesTransactionStore Store() => new(DataRoot.Preferences);

    /// <summary>The chosen folder (a full path), or null for the default.</summary>
    internal static string? Chosen
    {
        get
        {
            var read = Store().Read();
            return read.Value?.Document is { } root && root.TryGetProperty("app", out var app) && app.TryGetProperty(Key, out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String && value.GetString() is { Length: > 0 } path && Path.IsPathFullyQualified(path)
                ? path : null;
        }
    }

    internal static string Current => Chosen ?? DataRoot.Downloads;

    /// <summary>Stores <paramref name="folder"/> (null: back to the default).</summary>
    internal static async Task<KernelResult> SetAsync(string? folder)
    {
        if (folder is not null && !Path.IsPathFullyQualified(folder)) return new(ErrorCode.InvalidArgument, "A full folder path is required.");
        var saved = await Store().UpdateAsync(root =>
        {
            var app = root["app"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
            root["app"] = app;
            if (folder is null) app.Remove(Key); else app[Key] = Path.GetFullPath(folder);
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
