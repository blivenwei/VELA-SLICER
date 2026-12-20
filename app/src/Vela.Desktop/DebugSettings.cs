using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop;

/// <summary>Optional diagnostic reports (import report window for 3MF, U1 conversion summary). Off unless the user turned it on;
/// missing or unreadable preferences mean off.</summary>
internal static class DebugSettings
{
    private static readonly PreferencesTransactionStore Store = new(Path.Combine(DataRoot.Root, "preferences.json"));
    private static bool loaded, enabled;
    internal static bool Enabled
    {
        get
        {
            if (!loaded)
            {
                var read = Store.Read();
                enabled = read.Value?.Document is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object
                    && app.TryGetProperty("debug", out var value) && value.ValueKind == JsonValueKind.True;
                loaded = true;
            }
            return enabled;
        }
    }

    // The command endpoint is on unless app.cli_disabled is true; it applies at the next start. Missing or unreadable = not disabled.
    internal const string CliDisabledKey = "cli_disabled";
    internal static bool CliDisabled
    {
        get
        {
            var read = Store.Read();
            return read.Value?.Document is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object
                && app.TryGetProperty(CliDisabledKey, out var value) && value.ValueKind == JsonValueKind.True;
        }
    }

    internal static async Task<KernelResult> SetCliDisabledAsync(bool value)
    {
        var saved = await Task.Run(() => Store.UpdateAsync(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            root["app"] ??= new JsonObject();
            root["app"]![CliDisabledKey] = value;
            return new(ErrorCode.Success);
        }));
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }

    // app.decal_solid "on" (default) or "off" (keeps the old mechanism: grey stand-in / projection / both). Missing, unreadable or any
    // other value: on.
    internal const string DecalSolidKey = "decal_solid";
    private static bool decalSolidLoaded, decalSolidOn = true;
    /// <summary>Tests: forces the switch (null: the stored value).</summary>
    internal static bool? DecalSolidOverride { get; set; }
    internal static bool DecalSolid
    {
        get
        {
            if (DecalSolidOverride is { } forced) return forced;
            if (!decalSolidLoaded)
            {
                var read = Store.Read();
                decalSolidOn = !(read.Value?.Document is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object
                    && app.TryGetProperty(DecalSolidKey, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == "off");
                decalSolidLoaded = true;
            }
            return decalSolidOn;
        }
    }

    // app.text_tool "decal" brings back the old text tool (the text and shapes tool, D-DCL-004/005) on the toolbar and in the menus;
    // missing, unreadable or any other value: the text tool after Bambu Studio (D-TXT-002). Debug mode only shows the preference; the
    // stored value alone decides. Kept switchable until the new tool is verified (owner 12-08).
    internal const string TextToolKey = "text_tool";
    private static bool textToolLoaded, oldTextTool;
    /// <summary>Tests: forces the switch (null: the stored value).</summary>
    internal static bool? OldTextToolOverride { get; set; }
    internal static bool OldTextTool
    {
        get
        {
            if (OldTextToolOverride is { } forced) return forced;
            if (!textToolLoaded)
            {
                var read = Store.Read();
                oldTextTool = read.Value?.Document is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object
                    && app.TryGetProperty(TextToolKey, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == "decal";
                textToolLoaded = true;
            }
            return oldTextTool;
        }
    }

    /// <summary>Raised after the text tool switch was saved.</summary>
    internal static event Action<bool>? OldTextToolChanged;

    internal static async Task<KernelResult> SetOldTextToolAsync(bool old)
    {
        var saved = await Task.Run(() => Store.UpdateAsync(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            root["app"] ??= new JsonObject();
            root["app"]![TextToolKey] = old ? "decal" : "text";
            return new(ErrorCode.Success);
        }));
        if (!saved.IsSuccess) return new(saved.ErrorCode, saved.Message);
        oldTextTool = old; textToolLoaded = true;
        OldTextToolChanged?.Invoke(old);
        return new(ErrorCode.Success);
    }

    internal static async Task<KernelResult> SetEnabledAsync(bool value)
    {
        var saved = await Store.UpdateAsync(root =>
        {
            root["app"] ??= new JsonObject();
            root["app"]!["debug"] = value;
            return new(ErrorCode.Success);
        });
        if (!saved.IsSuccess) return new(saved.ErrorCode, saved.Message);
        enabled = value; loaded = true;
        EnabledChanged?.Invoke(value);
        return new(ErrorCode.Success);
    }

    /// <summary>Raised after debug mode was saved on or off.</summary>
    internal static event Action<bool>? EnabledChanged;
}
