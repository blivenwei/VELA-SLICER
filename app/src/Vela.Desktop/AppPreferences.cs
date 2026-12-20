using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop;

/// <summary>The Preferences options aligned with Bambu Studio, kept in the "app" section of preferences.json. Read once (off the UI
/// thread at start-up), written at once through the shared transaction authority; every change raises <see cref="Changed"/>.</summary>
internal static class AppPreferences
{
    internal const string ZoomToMouseKey = "zoom_to_mouse", ReverseWheelZoomKey = "reverse_mouse_wheel_zoom", DragToMoveKey = "canvas_drag_to_move",
        RotateSensitivityKey = "rotate_sensitivity", GrabberSizeKey = "grabber_size_factor", TooltipOffsetXKey = "3d_middle_tooltip_offset_x",
        TooltipOffsetYKey = "3d_middle_tooltip_offset_y", RememberColorSchemeKey = "enable_record_gcodeviewer_option_item",
        ColorSchemeKey = "gcodeviewer_option_item", Use12hKey = "use_12h_time_format", AutoTransferKey = "auto_transfer_when_switch_preset",
        MaxRecentKey = "max_recent_count", DarkModeKey = "dark_color_mode";
    // The drop prompt's remembered choice for a 3MF (true: open as project = 替换, false: geometry only = 添加). Bambu has no Preferences
    // row for it and Reset preferences does not touch it.
    internal const string Import3mfAsProjectKey = "import_3mf_as_project";
    /// <summary>D-PKG-003 5: the update check after start-up (missing = on); the same key Updates.UpdatePreferences reads.</summary>
    internal const string CheckForUpdatesKey = Vela.Desktop.Updates.UpdatePreferences.CheckKey;
    internal const double GrabberMinimum = 1.0, GrabberMaximum = 3.5, GrabberDefault = 1.5, TooltipOffsetMinimum = 0, TooltipOffsetMaximum = 150;
    internal const int RecentMinimum = 0, RecentMaximum = 999, RecentDefault = 18;
    internal static readonly string[] RotateLevels = ["low", "medium", "high"];

    /// <summary>The stored values; defaults as Bambu AppConfig.cpp.</summary>
    internal sealed record Values(bool ZoomToMouse, bool ReverseWheelZoom, bool DragToMove, string RotateSensitivity, double GrabberSize,
        double TooltipOffsetX, double TooltipOffsetY, bool RememberColorScheme, uint? ColorScheme, bool Use12h, bool AutoTransfer, int MaxRecent,
        bool DarkMode = false, bool Import3mfAsProject = true, bool CheckForUpdates = true)
    {
        internal static readonly Values Defaults = new(true, false, true, "medium", GrabberDefault, 0, 0, false, null, false, true, RecentDefault);
    }

    /// <summary>Preferences of removed options (owner 2026-12-18): top surface line reorder, generating text when the tool closes, filament
    /// settings in the sidebar. Old files may still hold them; nothing reads or writes them, and "Reset preferences" removes them.</summary>
    // Declared before ResetKeys: static fields initialise in text order.
    internal static readonly string[] RetiredKeys = ["top_infill_reorder", "decal_commit", "filament_edit"];

    /// <summary>Keys "Reset preferences" removes; the remembered colour scheme switch is not in the original list.</summary>
    internal static readonly string[] ResetKeys =
    [
        "language", DarkModeKey, DownloadFolderSetting.Key, Use12hKey, AutoTransferKey, ZoomToMouseKey, ReverseWheelZoomKey, DragToMoveKey, RotateSensitivityKey,
        GrabberSizeKey, TooltipOffsetXKey, TooltipOffsetYKey, MaxRecentKey, GcodeWarningPreferenceStore.Key, "debug",
        "reduce_motion", NozzleRulePreferenceStore.FilamentKey, NozzleRulePreferenceStore.ProcessKey, AutoGradientPreferenceStore.Key,
        DebugSettings.CliDisabledKey, WebView2PromptPreferenceStore.Key, CheckForUpdatesKey, Vela.Desktop.Updates.UpdatePreferences.SkipKey,
        .. RetiredKeys,
    ];

    private static readonly object gate = new();
    private static PreferencesTransactionStore? store;
    private static Values? current;
    private static PreferencesTransactionStore Store { get { lock (gate) return store ??= new(Path.Combine(DataRoot.Root, "preferences.json")); } }

    /// <summary>Raised on the thread that stored a change (callers post to the UI thread).</summary>
    internal static event Action? Changed;

    internal static Values Current
    {
        get
        {
            lock (gate) if (current is { } known) return known;
            var read = Store.Read();
            var parsed = read.Value is { } snapshot ? Parse(snapshot.Document) : Values.Defaults;
            lock (gate) return current ??= parsed;
        }
    }

    /// <summary>The values once read (null before: callers on the UI thread wait for <see cref="WarmAsync"/> instead of reading the file).</summary>
    internal static Values? Loaded { get { lock (gate) return current; } }

    /// <summary>Reads the stored values once on a background thread.</summary>
    internal static Task WarmAsync() => Task.Run(() => _ = Current);

    /// <summary>Tests: forget the cached values and use <paramref name="path"/> (null: the data root's file).</summary>
    internal static void ResetForTests(string? path)
    {
        lock (gate) { current = null; store = path is null ? null : new PreferencesTransactionStore(path); }
    }

    internal static Values Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("app", out var app) || app.ValueKind != JsonValueKind.Object) return Values.Defaults;
        var d = Values.Defaults;
        bool Bool(string key, bool fallback) => app.TryGetProperty(key, out var v) ? v.ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false,
            JsonValueKind.String when v.GetString() is "true" or "1" => true, JsonValueKind.String when v.GetString() is "false" or "0" => false,
            _ => fallback
        } : fallback;
        // A stored value outside the range (or unreadable: atof gives 0) is taken as the minimum; missing is the default (as Bambu).
        double Number(string key, double fallback, double min, double max)
        {
            if (!app.TryGetProperty(key, out var v)) return fallback;
            double value = v.ValueKind == JsonValueKind.Number ? v.GetDouble()
                : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : double.NaN;
            return double.IsFinite(value) && value >= min && value <= max ? Math.Round(value, 1) : min;
        }
        var level = app.TryGetProperty(RotateSensitivityKey, out var r) && r.ValueKind == JsonValueKind.String && RotateLevels.Contains(r.GetString()) ? r.GetString()! : d.RotateSensitivity;
        uint? scheme = app.TryGetProperty(ColorSchemeKey, out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetUInt32(out var u) ? u : null;
        var recent = app.TryGetProperty(MaxRecentKey, out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var n) ? ClampRecent(n) : d.MaxRecent;
        return new(Bool(ZoomToMouseKey, d.ZoomToMouse), Bool(ReverseWheelZoomKey, d.ReverseWheelZoom), Bool(DragToMoveKey, d.DragToMove), level,
            Number(GrabberSizeKey, d.GrabberSize, GrabberMinimum, GrabberMaximum),
            Number(TooltipOffsetXKey, d.TooltipOffsetX, TooltipOffsetMinimum, TooltipOffsetMaximum),
            Number(TooltipOffsetYKey, d.TooltipOffsetY, TooltipOffsetMinimum, TooltipOffsetMaximum),
            Bool(RememberColorSchemeKey, d.RememberColorScheme), scheme, Bool(Use12hKey, d.Use12h), Bool(AutoTransferKey, d.AutoTransfer), recent,
            Bool(DarkModeKey, d.DarkMode), Bool(Import3mfAsProjectKey, d.Import3mfAsProject), Bool(CheckForUpdatesKey, d.CheckForUpdates));
    }

    internal static double ClampRange(double value, double min, double max) => Math.Round(Math.Clamp(value, min, max), 1);
    internal static int ClampRecent(long value) => (int)Math.Clamp(value, RecentMinimum, RecentMaximum);

    /// <summary>std::atof as Bambu reads the input: the leading number, 0 when there is none.</summary>
    internal static double LeadingNumber(string? text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"^\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?");
        return m.Success && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : 0;
    }

    /// <summary>low / medium / high = 0.2 / 0.4 / 0.8 degrees per logical pixel (DIP), as Bambu.</summary>
    internal static double RadiansPerDip(string level) => (level switch { "low" => 0.2, "high" => 0.8, _ => 0.4 }) * Math.PI / 180;

    /// <summary>As Bambu format_time_hm: "hh:mmAM" / "hh:mmPM" (12 for midnight and noon) or "HH:mm".</summary>
    internal static string Clock(DateTime time, bool use12h)
    {
        if (!use12h) return time.ToString("HH:mm", CultureInfo.InvariantCulture);
        var hour = time.Hour % 12 == 0 ? 12 : time.Hour % 12;
        return hour.ToString("00", CultureInfo.InvariantCulture) + ":" + time.Minute.ToString("00", CultureInfo.InvariantCulture) + (time.Hour >= 12 ? "PM" : "AM");
    }

    /// <summary>Stores one value (null removes the key) and publishes the new values.</summary>
    /// <param name="after">Runs once the value is stored, before the next write starts (the recent trim: each limit cuts the list
    /// in the order the limits were stored).</param>
    internal static Task<KernelResult> SetAsync(string key, JsonNode? value, Func<KernelResult>? after = null) => UpdateAsync(app =>
    {
        if (value is null) app.Remove(key); else app[key] = value;
    }, after);

    /// <summary>Removes <see cref="ResetKeys"/> in one transaction; the values of this class apply at once, the other rows at the next start.</summary>
    internal static Task<KernelResult> ResetAsync() => UpdateAsync(app => { foreach (var key in ResetKeys) app.Remove(key); });

    // One write at a time, so the cached values are published in the order the file was written.
    private static readonly SemaphoreSlim Writes = new(1, 1);

    private static async Task<KernelResult> UpdateAsync(Action<JsonObject> change, Func<KernelResult>? after = null)
    {
        await Writes.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = await UpdateCoreAsync(change).ConfigureAwait(false);
            if (result.IsSuccess && after is not null)
            {
                var done = await Task.Run(after).ConfigureAwait(false);
                if (!done.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("preferences", "after storing: " + done.ErrorCode + " " + done.Message);
            }
            return result;
        }
        finally { Writes.Release(); }
    }

    private static async Task<KernelResult> UpdateCoreAsync(Action<JsonObject> change)
    {
        // Off the UI thread: the transaction reads and parses the file synchronously before its first await.
        var saved = await Task.Run(() => Store.UpdateAsync(root =>
        {
            if (root["app"] is not null and not JsonObject) return new(ErrorCode.ConfigurationInvalid, "Preferences app section must be an object.");
            var app = (JsonObject)(root["app"] ??= new JsonObject());
            change(app);
            return new(ErrorCode.Success);
        }));
        if (!saved.IsSuccess) return new(saved.ErrorCode, saved.Message);
        lock (gate) current = Parse(saved.Value!.Document);
        Changed?.Invoke();
        return new(ErrorCode.Success);
    }
}
