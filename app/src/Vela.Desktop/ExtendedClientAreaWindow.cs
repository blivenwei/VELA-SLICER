using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Vela.Desktop;

internal static class ExtendedClientAreaWindow
{
    internal static void UseClientMinimumSize(Window owner)
    {
        if (!OperatingSystem.IsWindows()) return;
        Win32Properties.AddWndProcHookCallback(owner, MinimumTrackSize);

        IntPtr MinimumTrackSize(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message != 0x0024) return IntPtr.Zero; // WM_GETMINMAXINFO
            var scale = GetDpiForWindow(window) / 96.0;
            if (scale <= 0) return IntPtr.Zero;
            // Avalonia adds a system caption/frame to the minimum, although these windows extend
            // their client area into that space. MINMAXINFO.ptMinTrackSize is at offsets 24/28.
            Marshal.WriteInt32(lParam, 24, (int)Math.Ceiling(owner.MinWidth * scale));
            Marshal.WriteInt32(lParam, 28, (int)Math.Ceiling(owner.MinHeight * scale));
            handled = true;
            return IntPtr.Zero;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
