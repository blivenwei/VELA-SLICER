using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
namespace Vela.Desktop;

/// <summary>How a native drag that no drop target accepted ended. Windows' DoDragDrop reports the same "no effect" for Escape and
/// for a release over a window that refuses the drop, so the dialog asks the system afterwards: Escape cancels while the mouse
/// button is still held; a release has let it go. Other platforms (and headless tests) answer "not released outside".</summary>
internal static class NativeDragEnd
{
    /// <summary>The drag ended with the button released and the cursor outside <paramref name="window"/>'s rectangle.</summary>
    public static bool ReleasedOutside(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) return false;
        if (!GetCursorPos(out var cursor) || !GetWindowRect(handle.Handle, out var rect)) return false;
        var button = GetSystemMetrics(SmSwapButton) != 0 ? VkRButton : VkLButton;
        return ReleasedOutside(new PixelPoint(cursor.X, cursor.Y),
            new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top),
            buttonHeld: (GetAsyncKeyState(button) & 0x8000) != 0);
    }

    internal static bool ReleasedOutside(PixelPoint cursor, PixelRect window, bool buttonHeld) =>
        !buttonHeld && !window.Contains(cursor);

    private const int SmSwapButton = 23, VkLButton = 0x01, VkRButton = 0x02;
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
