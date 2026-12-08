using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>A window as the user sees it (3D view, toolpaths, panels, cards and sliders together), via Win32 PrintWindow with
/// PW_RENDERFULLCONTENT, which also renders the GPU surfaces and works while other windows cover it. A minimized window has no picture.</summary>
internal static class WindowCapture
{
    public static KernelResult<(int Width, int Height)> Save(Window window, string path)
    {
        if (!OperatingSystem.IsWindows()) return new(ErrorCode.Unsupported, default, "Window capture is Windows only.");
        if (window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero) return new(ErrorCode.Unsupported, default, "no_window");
        if (IsIconic(hwnd)) return new(ErrorCode.InvalidArgument, default, "window_minimized");
        if (!GetWindowRect(hwnd, out var rect)) return new(ErrorCode.IoError, default, "no_window");
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return new(ErrorCode.InvalidArgument, default, "window_minimized");
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var info = new BitmapInfo { Size = Marshal.SizeOf<BitmapInfo>(), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var dib = CreateDIBSection(screen, ref info, 0, out var bits, IntPtr.Zero, 0);
        try
        {
            if (dib == IntPtr.Zero) return new(ErrorCode.IoError, default, "capture_failed");
            var old = SelectObject(memory, dib);
            var printed = PrintWindow(hwnd, memory, 2 /* PW_RENDERFULLCONTENT */);
            SelectObject(memory, old);
            if (!printed) return new(ErrorCode.IoError, default, "capture_failed");
            using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (var locked = bitmap.Lock())
            {
                var row = new byte[width * 4];
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(bits + y * width * 4, row, 0, row.Length);
                    for (var x = 3; x < row.Length; x += 4) row[x] = 255;   // GDI leaves alpha undefined
                    Marshal.Copy(row, 0, locked.Address + y * locked.RowBytes, row.Length);
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            bitmap.Save(path);
            return new(ErrorCode.Success, (width, height));
        }
        finally
        {
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>The window with popups drawn over it where they are on screen (open menus are windows of their own that PrintWindow of the
    /// main window does not include).</summary>
    public static KernelResult<(int Width, int Height)> SaveWithPopups(Window window, IReadOnlyList<TopLevel> popups, string path)
    {
        if (!OperatingSystem.IsWindows()) return new(ErrorCode.Unsupported, default, "Window capture is Windows only.");
        if (window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero) return new(ErrorCode.Unsupported, default, "no_window");
        if (IsIconic(hwnd)) return new(ErrorCode.InvalidArgument, default, "window_minimized");
        if (Grab(hwnd) is not { } main) return new(ErrorCode.IoError, default, "capture_failed");
        int width = main.Rect.Right - main.Rect.Left, height = main.Rect.Bottom - main.Rect.Top;
        foreach (var popup in popups)
        {
            if (popup.TryGetPlatformHandle()?.Handle is not { } handle || handle == IntPtr.Zero || Grab(handle) is not { } over) continue;
            int ow = over.Rect.Right - over.Rect.Left, ox = over.Rect.Left - main.Rect.Left, oy = over.Rect.Top - main.Rect.Top;
            for (var y = Math.Max(0, -oy); y < over.Rect.Bottom - over.Rect.Top && y + oy < height; y++)
            {
                var from = Math.Max(0, -ox); var to = Math.Min(ow, width - ox);
                if (to > from) Buffer.BlockCopy(over.Pixels, (y * ow + from) * 4, main.Pixels, ((y + oy) * width + ox + from) * 4, (to - from) * 4);
            }
        }
        using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var locked = bitmap.Lock())
            for (var y = 0; y < height; y++) Marshal.Copy(main.Pixels, y * width * 4, locked.Address + y * locked.RowBytes, width * 4);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bitmap.Save(path);
        return new(ErrorCode.Success, (width, height));
    }

    /// <summary>The window and the given windows as they stand on the screen, in their common bounds (grey where none is): shows a window
    /// dragged outside the main window.</summary>
    public static KernelResult<(int Width, int Height)> SaveDesktop(Window window, IReadOnlyList<TopLevel> others, string path)
    {
        if (!OperatingSystem.IsWindows()) return new(ErrorCode.Unsupported, default, "Window capture is Windows only.");
        var grabs = new List<(Rect Rect, byte[] Pixels)>();
        foreach (var top in new TopLevel[] { window }.Concat(others))
            if (top.TryGetPlatformHandle()?.Handle is { } handle && handle != IntPtr.Zero && !IsIconic(handle) && Grab(handle) is { } g) grabs.Add(g);
        if (grabs.Count == 0) return new(ErrorCode.IoError, default, "capture_failed");
        int left = grabs.Min(g => g.Rect.Left), top0 = grabs.Min(g => g.Rect.Top), right = grabs.Max(g => g.Rect.Right), bottom = grabs.Max(g => g.Rect.Bottom);
        int width = right - left, height = bottom - top0;
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = pixels[i + 1] = pixels[i + 2] = 0x80; pixels[i + 3] = 0xFF; }
        foreach (var (rect, src) in grabs)
        {
            int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top, ox = rect.Left - left, oy = rect.Top - top0;
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var s = (y * w + x) * 4; var d = ((y + oy) * width + x + ox) * 4;
                    var a = src[s + 3];
                    if (a == 0) continue;   // the transparent shadow margin of a framed dialog
                    pixels[d] = src[s]; pixels[d + 1] = src[s + 1]; pixels[d + 2] = src[s + 2]; pixels[d + 3] = 0xFF;
                }
        }
        using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var locked = bitmap.Lock())
            for (var y = 0; y < height; y++) Marshal.Copy(pixels, y * width * 4, locked.Address + y * locked.RowBytes, width * 4);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bitmap.Save(path);
        return new(ErrorCode.Success, (width, height));
    }

    private static (Rect Rect, byte[] Pixels)? Grab(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect)) return null;
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return null;
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var info = new BitmapInfo { Size = Marshal.SizeOf<BitmapInfo>(), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var dib = CreateDIBSection(screen, ref info, 0, out var bits, IntPtr.Zero, 0);
        try
        {
            if (dib == IntPtr.Zero) return null;
            var old = SelectObject(memory, dib);
            var printed = PrintWindow(hwnd, memory, 2 /* PW_RENDERFULLCONTENT */);
            SelectObject(memory, old);
            if (!printed) return null;
            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            for (var x = 3; x < pixels.Length; x += 4) pixels[x] = 255;   // GDI leaves alpha undefined
            return (rect, pixels);
        }
        finally
        {
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        public int Colors;
    }
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
}
