using Avalonia.Controls;
using Avalonia.Interactivity;
using Vela.Application.Diagnostics;

namespace Vela.Desktop;

// Test hooks (VELA_TEST_*, docs/test-hooks.md): they do what the user would, through the same control, without real input or focus.
public sealed partial class MainWindow
{
    internal const string AutoSliceVariable = "VELA_TEST_AUTOSLICE";
    private bool autoSliceStarted;
    private bool viewportSelfCheckStarted;

    private void StartPresentationTestHooks()
    {
        // A borrowed MainWindow never opens: its native host must be visible and this project's workspace active before driving controls.
        if (closing || !IsPresentationActive || !DialogOwner.IsVisible || editor.Document.Snapshot().Geometry is null) return;
        if (!viewportSelfCheckStarted && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VELA_VIEWPORT_SELF_CHECK")))
        {
            viewportSelfCheckStarted = true;
            _ = ViewportSelfCheckAsync();
        }
        _ = TestAutoSliceAsync();
        _ = TestLivePrintAsync();
        _ = TestPreviewBenchAsync();
    }

    /// <summary>VELA_TEST_AUTOSLICE=1: after the first model load, clicks "Slice plate" once as soon as the button is enabled and a
    /// configuration is composed (session presets or a complete project's own settings).</summary>
    private async Task TestAutoSliceAsync()
    {
        if (autoSliceStarted || Environment.GetEnvironmentVariable(AutoSliceVariable) != "1") return;
        autoSliceStarted = true;
        AppLog.Warning("test-hook", "test hook active: " + AutoSliceVariable + "=1 clicks Slice plate after the load");
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var leftHome = false;
        while (!closing && (!IsPresentationActive || !DialogOwner.IsVisible || busy || !sliceButton.IsEffectivelyEnabled || !sliceButton.IsEffectivelyVisible || !HasComposedConfiguration))
        {
            // the first window opens on Home, which hides the button: go to Prepare once, as the user would
            if (!leftHome && !busy && IsPresentationActive && homeHost is { IsVisible: true } && editor.Meshes.Count > 0) { leftHome = true; SelectMode(false); }
            if (DateTime.UtcNow > deadline)
            {
                AppLog.Warning("test-hook", AutoSliceVariable + ": Slice plate did not become available (home " + (homeHost?.IsVisible == true) + ", enabled "
                    + sliceButton.IsEffectivelyEnabled + ", visible " + sliceButton.IsEffectivelyVisible + ", configuration " + HasComposedConfiguration + ", busy " + busy + ")");
                return;
            }
            await Task.Delay(250);
        }
        if (closing) return;
        sliceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
