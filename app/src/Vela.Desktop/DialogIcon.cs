using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
namespace Vela.Desktop;

/// <summary>Dialogs show no caption icon. The app has no icon of its own, so Win32 draws its generic one in every decorated title bar;
/// a fully transparent icon draws nothing and keeps the title where it is. (Clearing the icon with the dialog frame style does not
/// work on Avalonia windows.) An application style gives it to every window but the main one; a window that sets its own Icon keeps
/// it.</summary>
internal static class DialogIcon
{
    internal static Style Style() => new(x => x.Is<Window>().Not(y => y.OfType<MainWindow>()))
    {
        Setters = { new Setter(Window.IconProperty, Blank()) },
    };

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
