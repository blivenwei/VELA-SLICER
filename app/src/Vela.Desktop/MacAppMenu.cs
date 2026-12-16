using Avalonia.Controls;
using Avalonia.Input;

namespace Vela.Desktop;

/// <summary>
/// The macOS app menu (the menu bar's first menu, titled with <see cref="Avalonia.Application.Name"/>), as OrcaSlicer's and Bambu
/// Studio's on the Mac: About, then Preferences with Command-comma; Avalonia adds Services, Hide, Hide Others, Show All and Quit
/// (Command-Q, which goes through the app's normal shutdown and its unsaved-changes questions). Without it the menu showed Avalonia's
/// own "About Avalonia" (owner 12-15).
/// </summary>
internal static class MacAppMenu
{
    internal static void Install(Avalonia.Application app, DesktopUiHost host)
    {
        var about = new NativeMenuItem(LocalText.Get("About %s").Replace("%s", AboutWindow.ProductName, StringComparison.Ordinal));
        about.Click += (_, _) => host.ShowAboutFromAppMenu();
        var settings = new NativeMenuItem(LocalText.Get("Preferences") + "…") { Gesture = new KeyGesture(Key.OemComma, KeyModifiers.Meta) };
        settings.Click += (_, _) => host.ShowSettingsFromAppMenu();
        var menu = new NativeMenu();
        menu.Items.Add(about);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(settings);
        NativeMenu.SetMenu(app, menu);
        LocalText.Current.Changed += () =>
        {
            about.Header = LocalText.Get("About %s").Replace("%s", AboutWindow.ProductName, StringComparison.Ordinal);
            settings.Header = LocalText.Get("Preferences") + "…";
        };
    }
}
