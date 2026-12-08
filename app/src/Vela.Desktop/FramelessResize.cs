using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;

namespace Vela.Desktop;

/// <summary>Resizing a window without the system frame by its edges. <see cref="Window.BeginResizeDrag"/> on Windows is
/// DefWindowProc(WM_NCLBUTTONDOWN, HTLEFT...HTBOTTOMRIGHT); Windows turns that into the system resize loop only for a window with
/// WS_THICKFRAME, and Avalonia 11.3 drops WS_THICKFRAME from every <see cref="SystemDecorations.None"/> window, so the call alone
/// never resized. <see cref="Begin"/> gives the window WS_THICKFRAME for the length of the drag only (the loop runs inside the call,
/// and the style is put back when it returns). No frame change is announced, so nothing is redrawn and WM_NCCALCSIZE keeps the client
/// area the whole window; WM_GETMINMAXINFO still gives the minimum size.</summary>
internal static class FramelessResize
{
    private const int GwlStyle = -16;
    internal const int WsThickFrame = 0x00040000;

    internal static void Begin(Window window, WindowEdge edge, PointerPressedEventArgs e)
    {
        var handle = OperatingSystem.IsWindows() ? window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero : IntPtr.Zero;
        using (WithSizeFrame(handle)) window.BeginResizeDrag(edge, e);
    }

    /// <summary>WS_THICKFRAME on <paramref name="hwnd"/> until disposed, when it did not have it (else nothing changes).</summary>
    internal static IDisposable WithSizeFrame(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows()) return Nothing.Instance;
        var style = GetWindowLongW(hwnd, GwlStyle);
        if ((style & WsThickFrame) != 0) return Nothing.Instance;
        SetWindowLongW(hwnd, GwlStyle, style | WsThickFrame);
        return new Restore(hwnd);
    }

    private sealed class Nothing : IDisposable
    {
        internal static readonly Nothing Instance = new();
        public void Dispose() { }
    }

    private sealed class Restore(IntPtr hwnd) : IDisposable
    {
        private bool done;
        public void Dispose()
        {
            if (done) return;
            done = true;
            // the window's style of now (Avalonia may have rewritten it during the drag), less the frame
            var now = GetWindowLongW(hwnd, GwlStyle);
            if ((now & WsThickFrame) != 0) SetWindowLongW(hwnd, GwlStyle, now & ~WsThickFrame);
        }
    }

    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr window, int index, int value);
}
