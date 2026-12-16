using Avalonia.Controls;

namespace Vela.Desktop.Web;

/// <summary>
/// A sign-in window run without being seen: borderless, off screen, not in the task bar, not activated. It still loads the
/// sign-in page with the site's stored browser sign-in; a token closes it as usual. Closed after the time-out.
/// </summary>
internal static class OffscreenSignIn
{
    internal static readonly TimeSpan SilentSignIn = TimeSpan.FromSeconds(20);

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static void MacHide(Window window)
    {
        if (window.TryGetPlatformHandle() is not { Handle: var handle } platform || handle == IntPtr.Zero) return;
        var ns = platform.HandleDescriptor switch { "NSWindow" => handle, "NSView" => Mac.ObjC.Send(handle, Mac.ObjC.Sel("window")), _ => IntPtr.Zero };
        if (ns == IntPtr.Zero) return;
        Mac.ObjC.SendVoid(ns, Mac.ObjC.Sel("setAlphaValue:"), 0.0);
        Mac.ObjC.SendVoid(ns, Mac.ObjC.Sel("setIgnoresMouseEvents:"), true);
        var frame = Mac.ObjC.SendRect(ns, Mac.ObjC.Sel("frame"));
        Vela.Application.Diagnostics.AppLog.Info("signin", $"off-screen sign-in window at {frame.X:0},{frame.Y:0} {frame.W:0}x{frame.H:0} (asked {window.Position}), hidden");
    }

    internal static async Task<string?> RunAsync(Window window, Func<string?> token, TimeSpan timeout, CancellationToken ct)
    {
        window.SystemDecorations = SystemDecorations.None;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new Avalonia.PixelPoint(-20000, -20000);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        // macOS keeps part of a window on the screen: the off-screen window showed as a one-pixel strip of its page at the screen's
        // edge (owner 12-15, a column of single letters). There it is made fully transparent and click-through as well.
        window.Opened += (_, _) => { if (OperatingSystem.IsMacOS()) MacHide(window); };
        window.Show();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        await Task.WhenAny(closed.Task, Task.Delay(Timeout.Infinite, limit.Token));
        if (!closed.Task.IsCompleted) window.Close();
        return token();
    }
}
