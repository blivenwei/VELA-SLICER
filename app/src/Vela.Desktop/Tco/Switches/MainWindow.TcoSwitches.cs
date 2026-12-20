using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Desktop.Tco.Switches;

namespace Vela.Desktop;

// The sidebar no longer shows the TCO section; the stored values still apply (slicer-cli tco get / set). The lane tower is paused and
// always off (owner 2026-12-11).
public sealed partial class MainWindow
{
    internal const string TcoSectionTitle = "Multi-color optimization";
    private TcoSwitchesViewModel? tcoSwitchesModel;

    private Vela.Application.Tco.Switches.TcoSwitchService? tcoSwitchServiceOverride;
    private TcoSwitchesViewModel TcoSwitchesModel => tcoSwitchesModel ??= new TcoSwitchesViewModel(tcoSwitchServiceOverride ?? editor.TcoSwitches);

    /// <summary>Tests: a switch service with a fixed catalog instead of the Worker's; the sidebar is rebuilt on it.</summary>
    internal void UseTcoSwitchService(Vela.Application.Tco.Switches.TcoSwitchService service)
    { DisposeTcoSwitchesPanel(); tcoSwitchServiceOverride = service; RefreshSidebar(); }

    private void WatchTcoSwitches()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing || tcoInputWatched is not null) return;
        tcoInputWatched = editor.TcoSwitches; tcoInputWatched.Changed += OnTcoInputChanged;
    }

    // A switch change outdates the slice: Slice plate lights again and Print greys out; a shown preview of that slice goes, as
    // after a parameter edit.
    private Vela.Application.Tco.Switches.TcoSwitchService? tcoInputWatched;
    private void OnTcoInputChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (closing) return;
        if (loadedPreviewJob is not null && editor.CurrentPreview is null) RefreshScene();
        else UpdateAvailability();
    });

    // Debug mode shows the debug-only switch rows (and the lane tower comparison card); turning it on or off re-evaluates the switches at once.
    private void OnDebugModeChanged(bool enabled) => Dispatcher.UIThread.Post(() => { if (closing) return; editor.TcoSwitches.DebugMode = enabled; tcoResultsView?.RefreshLaneComparisonVisibility(); Notifications.DebugModeChanged(); });

    private void DisposeTcoSwitchesPanel()
    {
        if (tcoInputWatched is not null) { tcoInputWatched.Changed -= OnTcoInputChanged; tcoInputWatched = null; }
        tcoSwitchesModel?.Dispose(); tcoSwitchesModel = null;
    }
}
