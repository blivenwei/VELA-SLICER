using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Vela.Desktop;

/// <summary>
/// What differs between the Windows and the macOS look (owner 12-15, "macbook上的ui尺寸不对"). Windows keeps everything as it was.
/// <para>Text size: the app's sizes were set on Windows, where OrcaSlicer and Bambu Studio make their fonts 4/5 of the nominal size in
/// points (Label::sysFont: 14 becomes 11 pt = 14.7 DIP) and the app's body text is 16 DIP. On the Mac they use the nominal size itself
/// (Label::sysFont has no 4/5 there; 14 = 14 pt), macOS's own body text is 13 pt (Finder, System Settings) and a point is one DIP. So on
/// the Mac every font size is scaled by <see cref="MacFontScale"/>: body 16 becomes 14.08, as OrcaSlicer's Body_14 on the Mac; control
/// sizes stay (OrcaSlicer's are the same DIP on both). Sizes of <see cref="MinScaledFontSize"/> or less are left as they are, and none is
/// scaled below it.</para>
/// <para>The scale is a coercion of <see cref="TextElement.FontSizeProperty"/>, so every size set in code, in a style or by a plugin
/// layout is covered at once. An inherited size is already scaled at the element that set it: a value equal to the inheritance parent's
/// is taken as inherited and passed through (scaled sizes are not round numbers, so a size set in code practically never equals one).</para>
/// </summary>
internal static class PlatformUi
{
    internal static readonly bool Mac = OperatingSystem.IsMacOS();
    internal const double MacFontScale = 0.88;
    internal const double MinScaledFontSize = 10;

    /// <summary>The size drawn for <paramref name="size"/> set in code with <paramref name="scale"/>.</summary>
    internal static double ScaledFontSize(double size, double scale) =>
        scale == 1 || !(size > MinScaledFontSize) ? size : Math.Max(MinScaledFontSize, Math.Round(size * scale, 2));

    private static PropertyInfo? inheritanceParent;
    private static double fontScale = 1;
    internal static double FontScale => fontScale;

    /// <summary>Installs the font scale (macOS; tests pass their own). Once per process, before the first element is made.</summary>
    internal static void InstallFontScale(double scale)
    {
        if (fontScale != 1 || scale == 1) return;
        // AvaloniaObject.InheritanceParent is internal; without it an inherited size could not be told from a set one.
        inheritanceParent = typeof(AvaloniaObject).GetProperty("InheritanceParent", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (inheritanceParent is null) { Vela.Application.Diagnostics.AppLog.Warning("platform-ui", "no InheritanceParent: font sizes not scaled"); return; }
        fontScale = scale;
        TextElement.FontSizeProperty.OverrideMetadata(typeof(StyledElement),
            new StyledPropertyMetadata<double>(TextElement.FontSizeProperty.GetDefaultValue(typeof(StyledElement)), coerce: Coerce));
    }

    private static double Coerce(AvaloniaObject element, double size)
    {
        if (inheritanceParent?.GetValue(element) is AvaloniaObject parent && parent.GetValue(TextElement.FontSizeProperty).Equals(size)) return size;
        return ScaledFontSize(size, fontScale);
    }

    /// <summary>macOS: a window never opens larger than the screen's working area (the app's default size and several dialogs were
    /// made for a Windows desktop; at 1280 x 720 they ran off the screen, the dialogs' buttons with them). It is shrunk and kept on the
    /// screen; its content scrolls or wraps as on a small Windows screen.</summary>
    internal static void FitWindowsToScreen()
    {
        if (!Mac) return;
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            FitToScreen(window);
            // a window sized to its content knows its size only after the first layout
            Avalonia.Threading.Dispatcher.UIThread.Post(() => FitToScreen(window), Avalonia.Threading.DispatcherPriority.Loaded);
        });
    }

    /// <summary>Height of the macOS title bar of a window with the system frame (outside Avalonia's client area).</summary>
    private const double MacTitleBarHeight = 28;

    internal static void FitToScreen(Window window)
    {
        if (!window.IsVisible || window.Screens.ScreenFromWindow(window) is not { } screen) return;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1;
        var area = screen.WorkingArea;
        var titleBar = window.SystemDecorations == SystemDecorations.Full && !window.ExtendClientAreaToDecorationsHint ? MacTitleBarHeight : 0;
        double maxW = area.Width / scaling, maxH = area.Height / scaling - titleBar;
        if (maxW <= 0 || maxH <= 0) return;
        // the size asked for: macOS keeps the window on the screen but Avalonia still lays it out at the size it asked for (the main
        // window's 992 DIP on a 971 DIP working area cut off its status bar)
        double w = double.IsNaN(window.Width) ? window.Bounds.Width : window.Width, h = double.IsNaN(window.Height) ? window.Bounds.Height : window.Height;
        var changed = false;
        if (w > maxW) { window.MinWidth = Math.Min(window.MinWidth, maxW); window.Width = w = maxW; changed = true; }
        if (h > maxH) { window.MinHeight = Math.Min(window.MinHeight, maxH); window.Height = h = maxH; changed = true; }
        // a window sized to its content would grow past the screen again
        if (window.MaxHeight > maxH && window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight) window.MaxHeight = maxH;
        if (window.MaxWidth > maxW && window.SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight) window.MaxWidth = maxW;
        if (!changed) return;
        Vela.Application.Diagnostics.AppLog.Info("platform-ui", $"{window.GetType().Name} fitted to the screen: {w:0} x {h:0} DIP (working area {area}, x{scaling})");
        var size = new PixelSize((int)Math.Ceiling(w * scaling), (int)Math.Ceiling((h + titleBar) * scaling));
        window.Position = new PixelPoint(Math.Clamp(window.Position.X, area.X, Math.Max(area.X, area.Right - size.Width)),
            Math.Clamp(window.Position.Y, area.Y, Math.Max(area.Y, area.Bottom - size.Height)));
    }

    /// <summary>The app font: Segoe UI on Windows; on the Mac Helvetica Neue. "Segoe UI" is not on a Mac (Avalonia then fell back to
    /// Helvetica); the system font San Francisco (".AppleSystemUIFont", a variable font) came out without bold in Avalonia, Helvetica
    /// Neue has real Medium and Bold faces.</summary>
    internal static FontFamily AppFont() => new(Mac ? "Helvetica Neue" : "Segoe UI");

    /// <summary>Symbols the app font lacks: Segoe UI Symbol on Windows, Apple Symbols on the Mac.</summary>
    internal static FontFamily SymbolFont() => new(Mac ? "Apple Symbols" : "Segoe UI Symbol");
}
