using Avalonia.Threading;
using Vela.Contracts;
using Vela.Desktop.Tco.Safety;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    internal TcoFallbackWindow? TcoFallbackPrompt { get; private set; }
    internal TcoDiagnosticWindow? TcoDiagnosticPrompt { get; private set; }

    internal void InitializeTcoSafety()
    {
        Dispatcher.UIThread.VerifyAccess();
        TcoFallbackAndReslice = RunTcoFallbackFromUiAsync;
        editor.TcoFallbackReslicer = SliceForTcoFallbackAsync;
    }

    internal async Task RunTcoFallbackFromUiAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing || SafeOutputLastVerdict is not { Allowed: false } verdict) return;
        var offer = await editor.TcoFallback.OfferAsync(verdict);
        if (closing) return;
        TcoFallbackPrompt?.Close();
        TcoFallbackPrompt = new TcoFallbackWindow(verdict, offer, plan => editor.TcoFallback.RunAsync(plan),
            () => editor.TcoFallback.ForcedOff, ShowTcoDiagnosticBundleAsync);
        _ = ShowWorkspaceModelessAsync(TcoFallbackPrompt);
    }

    internal Task ShowTcoDiagnosticBundleAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing) return Task.CompletedTask;
        TcoDiagnosticPrompt?.Close();
        TcoDiagnosticPrompt = new TcoDiagnosticWindow(ct => editor.CollectTcoDiagnosticsAsync(ct));
        _ = ShowWorkspaceModelessAsync(TcoDiagnosticPrompt);
        return Task.CompletedTask;
    }

    // The fallback slices through the normal UI slice (progress, preview, TCO panel refresh).
    private Task<KernelResult> SliceForTcoFallbackAsync(CancellationToken ct) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (closing) return new KernelResult(ErrorCode.Cancelled);
        if (busy) return new KernelResult(ErrorCode.Busy, "Another operation is running.");
        await Slice();
        if (editor.CurrentSlice is not null) return new KernelResult(ErrorCode.Success);
        // Slice() already reported the failure; only a user cancel maps to Cancelled.
        return status.Text == LocalText.Get("Cancel") ? new KernelResult(ErrorCode.Cancelled) : new KernelResult(ErrorCode.InternalError, status.Text);
    });
}
