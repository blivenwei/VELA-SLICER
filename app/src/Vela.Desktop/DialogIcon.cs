using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
namespace Vela.Desktop;

/// <summary>Window icons. The main windows (project window, tab host) and the start-up splash carry the app icon (owner 12-08:
/// orange tile with a white V, tools/AppIcon/make_icon.py) in the title bar and the taskbar. Dialogs show no caption icon: a fully
/// transparent icon draws nothing and keeps the title where it is. (Clearing the icon with the dialog frame style does not work on
/// Avalonia windows.) A window that sets its own Icon keeps it.</summary>
internal static class DialogIcon
{
    internal const string AppIconIco = "avares://Vela.Desktop/Assets/Icon/vela.ico";
    internal const string AppIconSvg = "avares://Vela.Desktop/Assets/Icon/vela.svg";

    internal static Style Style() => new(x => x.Is<Window>()) { Setters = { new Setter(Window.IconProperty, Blank()) } };

    private static WindowIcon? appIcon;

    /// <summary>The app icon, set as a local value by the main windows and the splash (a local value beats the blank style).</summary>
    internal static WindowIcon AppIcon()
    {
        if (appIcon is not null) return appIcon;
        using var stream = AssetLoader.Open(new Uri(AppIconIco));
        return appIcon = new WindowIcon(stream);
    }

    private static WindowIcon Blank()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var pixels = bitmap.Lock()) System.Runtime.InteropServices.Marshal.Copy(new byte[pixels.RowBytes * 16], 0, pixels.Address, pixels.RowBytes * 16);
        var png = new MemoryStream();
        bitmap.Save(png);
        png.Position = 0;
        return new WindowIcon(png);
    }
}
