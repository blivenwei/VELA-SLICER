using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop.Web;

/// <summary>
/// Card size of the online model libraries: large (the full card) or small (half size, only download and like counts until hovered).
/// One setting for every library view, kept in preferences.json as app.home_cards_small; missing or unreadable = large.
/// </summary>
internal static class HomeCardSettings
{
    internal const string Key = "home_cards_small";
    private static readonly PreferencesTransactionStore Store = new(Path.Combine(DataRoot.Root, "preferences.json"));
    private static bool loaded, small;

    internal static event Action? Changed;

    internal static bool Small
    {
        get
        {
            if (!loaded)
            {
                var read = Store.Read();
                small = read.Value?.Document is { } root && root.TryGetProperty("app", out var app)
                    && app.TryGetProperty(Key, out var value) && value.ValueKind == JsonValueKind.True;
                loaded = true;
            }
            return small;
        }
    }

    internal static async Task<KernelResult> SetSmallAsync(bool value)
    {
        small = value; loaded = true;
        Changed?.Invoke();
        var saved = await Task.Run(() => Store.UpdateAsync(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            root["app"] ??= new JsonObject();
            root["app"]![Key] = value;
            return new(ErrorCode.Success);
        }));
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }
}
