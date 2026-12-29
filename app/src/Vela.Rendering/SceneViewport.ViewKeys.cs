using Avalonia.Input;

namespace Vela.Rendering;

// View shortcuts as the original: Ctrl + a digit of the main keyboard or the number pad picks a view, Ctrl+0 the plate view framing
// the bed, Ctrl+7 the isometric view (D-UI-032). A bare digit is left alone (the original gives the selected object that filament).
// The keys reach the viewport only while it has the keyboard focus (it takes it on a press), so a text box with the focus never triggers them.
public sealed partial class SceneViewport
{
    /// <summary>The view of Ctrl+<paramref name="digit"/>: the navigator's face centres; null for 0 (the plate view) and for digits
    /// without a view.</summary>
    internal static System.Numerics.Vector3? ShortcutDirection(int digit) => digit switch
    {
        1 => ViewNavigator.PanelDirection(4, 4),
        2 => ViewNavigator.PanelDirection(5, 4),
        3 => ViewNavigator.PanelDirection(0, 4),
        4 => ViewNavigator.PanelDirection(1, 4),
        5 => ViewNavigator.PanelDirection(3, 4),
        6 => ViewNavigator.PanelDirection(2, 4),
        7 => new(-.5f, -.5f, MathF.Sqrt(2) / 2),   // Camera::set_iso_orientation
        _ => null,
    };

    internal event Action? ViewShortcutPicked;

    private static int? Digit(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => key - Key.D0,
        >= Key.NumPad0 and <= Key.NumPad9 => key - Key.NumPad0,
        _ => null,
    };

    private bool ViewShortcut(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control || Digit(e.Key) is not { } digit || digit > 7) return false;
        ViewShortcutPicked?.Invoke();   // a running navigator animation must not take the view back
        if (digit == 0) ShowPlateView();
        else LookFrom(ShortcutDirection(digit)!.Value);
        return true;
    }

    /// <summary>The original's Ctrl+0: the plate view (front, raised 45 degrees) framing the bed (margin 2), the model without a bed.</summary>
    public void ShowPlateView()
    {
        Camera.SelectPlateView();
        var (width, height) = PixelViewport();
        if (bedBounds is { } bed) Camera.Fit(bed, width, height, 2);
        else if (modelBounds is { } model) Camera.Fit(model, width, height, 1.25);
        autoFit = null;
        RequestNextFrameRendering();
    }

    /// <summary>The view onto a plate picked in the preview: the plate view (front, raised 45 degrees) onto the middle of the selected
    /// plate, at the zoom the user has (PartPlateList::select_plate_view, D-UI-032).</summary>
    public void LookAtPlate()
    {
        if (bedBounds is not { } bed) return;
        ViewShortcutPicked?.Invoke();   // a running navigator animation must not take the view back
        Camera.SelectPlateView(new System.Numerics.Vector3(bed.Center.X, bed.Center.Y, 0));
        autoFit = null;
        RequestNextFrameRendering();
    }
}
