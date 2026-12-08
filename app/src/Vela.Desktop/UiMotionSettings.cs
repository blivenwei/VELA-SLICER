using System.Runtime.InteropServices;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop;

// Avalonia exposes no cross-platform reduced-motion setting: the user preference plus Windows' client-area animation flag.
internal static class UiMotionSettings
{
    private static readonly PreferencesTransactionStore Store = new(Path.Combine(DataRoot.Root, "preferences.json"));
    private static bool loaded, reduced;
    internal static event Action? Changed;
    internal static bool Reduced
    {
        get
        {
            if (!loaded)
            {
                loaded = true;
                var read = Store.Read();
                reduced = read.Value?.Document is { } root && root.TryGetProperty("app", out var app)
                    && app.TryGetProperty("reduce_motion", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.True;
            }
            return reduced;
        }
    }
    internal static bool Enabled => !Reduced && (!OperatingSystem.IsWindows()
        || !SystemParametersInfo(0x1042, 0, out var enabled, 0) || enabled);

    internal static async Task<KernelResult> SetReducedAsync(bool value)
    {
        var saved = await Store.UpdateAsync(root =>
        {
            root["app"] ??= new System.Text.Json.Nodes.JsonObject();
            root["app"]!["reduce_motion"] = value;
            return new(ErrorCode.Success);
        });
        if (!saved.IsSuccess) return new(saved.ErrorCode, saved.Message);
        reduced = value; loaded = true; Changed?.Invoke();
        return new(ErrorCode.Success);
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, [MarshalAs(UnmanagedType.Bool)] out bool value, uint flags);
}
