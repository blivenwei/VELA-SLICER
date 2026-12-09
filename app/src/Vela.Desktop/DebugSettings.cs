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

    // Top surface line reorder (app.top_infill_reorder). Debug mode only shows the preference; the stored value alone decides, also
    // while debug mode is off.
    private static bool reorderLoaded, reorderOn;
    internal const string TopInfillReorderKey = "top_infill_reorder";
    internal static bool TopInfillReorder
    {
        get
        {
            if (!reorderLoaded)
            {
                var read = Store.Read();
                reorderOn = read.Value?.Document is { } root && root.TryGetProperty("app", out var app)
                    && app.TryGetProperty(TopInfillReorderKey, out var value) && value.ValueKind == JsonValueKind.True;
                reorderLoaded = true;
            }
            return reorderOn;
        }
    }

    /// <summary>Reads the stored value once on a background thread, so the first slice or Preferences window does not read the file on
    /// the UI thread.</summary>
    internal static Task WarmTopInfillReorderAsync() => Task.Run(() => _ = TopInfillReorder);

    internal static async Task<KernelResult> SetTopInfillReorderAsync(bool value)
    {
        // Off the UI thread: the transaction reads and parses the file synchronously before its first await.
        var saved = await Task.Run(() => Store.UpdateAsync(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            root["app"] ??= new JsonObject();
            root["app"]![TopInfillReorderKey] = value;
            return new(ErrorCode.Success);
        }));
        if (!saved.IsSuccess) return new(saved.ErrorCode, saved.Message);
        reorderOn = value; reorderLoaded = true;
        return new(ErrorCode.Success);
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

    // app.decal_commit "close" (default) or "pause" (the old path, kept to switch back to). Debug mode only shows the preference; the
    // stored value alone decides.
    private static bool decalCommitLoaded, decalCommitClose = true;
    internal static bool DecalCommitClose
    {
        get
        {
            if (!decalCommitLoaded)
            {
                var read = Store.Read();
                string? stored = read.Value?.Document is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object
                    && app.TryGetProperty(Vela.Application.Decals.DecalCommitMode.Key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                decalCommitClose = Vela.Application.Decals.DecalCommitMode.IsClose(stored);
                decalCommitLoaded = true;
            }
            return decalCommitClose;
        }
    }

    /// <summary>Reads the stored value once off the UI thread (as <see cref="WarmTopInfillReorderAsync"/>).</summary>
    internal static Task WarmDecalCommitAsync() => Task.Run(() => _ = DecalCommitClose);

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

    // app.filament_edit "window" (default, Bambu's dialog) or "panel" (the old sidebar panel). The stored value alone decides.
    // Missing, unreadable or any other value: window.
    internal const string FilamentEditKey = "filament_edit";
    private static bool filamentEditLoaded, filamentEditInPanel;
    internal static bool FilamentEditInPanel
    {
        get
        {
            if (!filamentEditLoaded)
            {
                var read = Store.Read();
                filamentEditInPanel = read.Value?.Document is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object
                    && app.TryGetProperty(FilamentEditKey, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == "panel";
                filamentEditLoaded = true;
            }
            return filamentEditInPanel;
        }
    }

    /// <summary>Reads the stored value once off the UI thread (as <see cref="WarmTopInfillReorderAsync"/>).</summary>
    internal static Task WarmFilamentEditAsync() => Task.Run(() => _ = FilamentEditInPanel);

    internal static async Task<KernelResult> SetFilamentEditInPanelAsync(bool panel)
    {
        var saved = await Task.Run(() => Store.UpdateAsync(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            root["app"] ??= new JsonObject();
            root["app"]![FilamentEditKey] = panel ? "panel" : "window";
            return new(ErrorCode.Success);
        }));
        if (!saved.IsSuccess) return new(saved.ErrorCode, saved.Message);
        filamentEditInPanel = panel; filamentEditLoaded = true;
        return new(ErrorCode.Success);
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

    internal static async Task<KernelResult> SetDecalCommitCloseAsync(bool close)
    {
        var saved = await Task.Run(() => Store.UpdateAsync(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            root["app"] ??= new JsonObject();
            root["app"]![Vela.Application.Decals.DecalCommitMode.Key] = close ? Vela.Application.Decals.DecalCommitMode.Close : Vela.Application.Decals.DecalCommitMode.Pause;
            return new(ErrorCode.Success);
        }));
        if (!saved.IsSuccess) return new(saved.ErrorCode, saved.Message);
        decalCommitClose = close; decalCommitLoaded = true;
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
