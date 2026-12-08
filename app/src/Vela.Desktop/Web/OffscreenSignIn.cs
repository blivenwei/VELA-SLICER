using Avalonia.Controls;

namespace Vela.Desktop.Web;

/// <summary>
/// A sign-in window run without being seen: borderless, off screen, not in the task bar, not activated. It still loads the
/// sign-in page with the site's stored browser sign-in; a token closes it as usual. Closed after the time-out.
/// </summary>
internal static class OffscreenSignIn
{
    internal static readonly TimeSpan SilentSignIn = TimeSpan.FromSeconds(20);

    internal static async Task<string?> RunAsync(Window window, Func<string?> token, TimeSpan timeout, CancellationToken ct)
    {
        window.SystemDecorations = SystemDecorations.None;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new Avalonia.PixelPoint(-20000, -20000);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        await Task.WhenAny(closed.Task, Task.Delay(Timeout.Infinite, limit.Token));
        if (!closed.Task.IsCompleted) window.Close();
        return token();
    }
}
