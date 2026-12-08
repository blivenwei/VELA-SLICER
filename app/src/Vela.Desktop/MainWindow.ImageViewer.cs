namespace Vela.Desktop;

/// <summary>The picture viewer over the main window (<see cref="ImageViewerOverlay"/>).</summary>
public partial class MainWindow
{
    private void InitializeImageViewerCover() => ImageViewerOverlay.OpenChanged += CoverForImageViewer;

    private void CoverForImageViewer() => homePage?.SetCovered(ShownBusyTask is not null || ImageViewerOverlay.AnyOpen);
}
