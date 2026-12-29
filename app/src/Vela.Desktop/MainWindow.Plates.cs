using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// Multi-plate scenes: every plate is drawn on the plate grid, the active plate carries the bed model. Plate selection keeps the
// camera fixed; new plates do not become active automatically. A plate is chosen by clicking it in the view (OnBedClicked) or,
// in the preview, in the plate toolbar.
public sealed partial class MainWindow
{
    internal Func<int, Task<KernelResult>>? PlateSelector { get; set; }
    internal Task? PlateOperation { get; private set; }

    private void AttachPlateEvents()
    {
        editor.ActivePlateChanged += () => Dispatcher.UIThread.Post(() => { if (!closing) OnActivePlateChanged(); });
        editor.SliceAllProgressed += OnSliceAllProgressed;
        viewport.BedClicked += point => { if (!closing) OnBedClicked(point); };
    }

    internal static string PlateTabText(PlateView plate) =>
        (plate.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + (string.IsNullOrWhiteSpace(plate.Name) ? "" : "  " + plate.Name);

    private void RefreshPlateBar() => RefreshPreparePlateControls();

    internal void OnBedClicked(Vector2 point)
    {
        if (busy || IsPreviewMode || EmptyClickKeepsTool || viewport.BedBounds is not { } active) return;
        var plates = editor.Plates;
        if (plates.Count <= 1) return;
        var current = plates[Math.Clamp(editor.ActivePlateIndex, 0, plates.Count - 1)];
        float minX = active.Minimum.X - (float)current.OriginX, minY = active.Minimum.Y - (float)current.OriginY;
        float maxX = active.Maximum.X - (float)current.OriginX, maxY = active.Maximum.Y - (float)current.OriginY;
        foreach (var plate in plates)
            if (point.X >= minX + plate.OriginX && point.X <= maxX + plate.OriginX && point.Y >= minY + plate.OriginY && point.Y <= maxY + plate.OriginY)
            {
                if (plate.Index != current.Index && viewport.PlatesShown.Includes(plate.Index)) PlateOperation = SelectPlate(plate.Index);
                return;
            }
    }

    internal async Task SelectPlate(int index)
    {
        if (busy || closing) return;
        var drafts = await PrepareWorkspaceNavigationAsync();
        if (!drafts.IsSuccess) { ReportPresentationError(drafts); return; }
        var result = await (PlateSelector ?? (i => editor.SelectPlateAsync(i)))(index);
        if (closing) return;
        if (!result.IsSuccess) { status.Text = result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + LocalText.Get(result.Message)); return; }
        if (PlateSelector is not null) OnActivePlateChanged();
    }

    /// <summary>Turns the view to plate <paramref name="index"/> after it was picked in the preview, also when it was the active one
    /// already (Plater::select_sliced_plate). Picking a plate in Prepare leaves the camera alone.</summary>
    internal async Task LookAtPickedPlate(int index)
    {
        // The plate change refreshes the scene, and with it the bed to look at, on its own turn of the UI thread.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (!closing && editor.ActivePlateIndex == index) viewport.LookAtPlate();
    }

    private (IReadOnlyList<Vector2> Origins, int Active) PlateGrid()
    {
        var plates = editor.Plates;
        if (plates.Count <= 1) return ([Vector2.Zero], 0);
        return (plates.Select(p => new Vector2((float)p.OriginX, (float)p.OriginY)).ToArray(), Math.Clamp(editor.ActivePlateIndex, 0, plates.Count - 1));
    }
}
