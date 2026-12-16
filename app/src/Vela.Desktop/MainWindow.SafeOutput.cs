using Avalonia.Threading;
using Vela.Application.Tco;
using Vela.Contracts;
using Vela.Desktop.Tco;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    // Consumer of the central application output route. It never grants approval,
    // constructs a validation report or exposes an unsafe-output override.
    internal KernelResult<string>? SafeOutputLastResult { get; private set; }
    internal TcoUploadVerdict? SafeOutputLastVerdict { get; private set; }
    internal TcoUploadBlockedWindow? SafeOutputBlockedWindow { get; private set; }
    /// <summary>"Turn off the switches and re-slice". Not wired yet; the blocked window disables the button while null.</summary>
    internal Func<Task>? TcoFallbackAndReslice { get; set; }

    internal async Task<KernelResult<string>> ExportSafeGcodeFromUiAsync(string target, CancellationToken ct = default)
    {
        Dispatcher.UIThread.VerifyAccess();
        KernelResult<string> result;
        if (closing || ct.IsCancellationRequested) result = new(ErrorCode.Cancelled, null);
        else
        {
            try { result = await editor.ExportGcodeAsync(target, ct); }
            catch (OperationCanceledException) { result = new(ErrorCode.Cancelled, null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { result = new(ErrorCode.IoError, null, ex.Message); }
            catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        }
        if (!Enum.IsDefined(result.ErrorCode) || (result.IsSuccess && string.IsNullOrWhiteSpace(result.Value)))
            result = new(ErrorCode.ProtocolMismatch, null, "Invalid central output result.");
        SafeOutputLastResult = result;
        SafeOutputLastVerdict = editor.LastUploadVerdict;
        // A disk export that succeeded with a blocked verdict (validator findings) carries the not-printable mark; the status line says
        // so, no blocked window.
        if (!closing && !result.IsSuccess && SafeOutputLastVerdict is { Allowed: false } blocked) ShowUploadBlocked(blocked);
        else if (!closing && result.IsSuccess && TcoUploadWarningsWindow.ShouldShow(SafeOutputLastVerdict))
        {
            // D-UI-029: warnings of rules this version cannot explain mean nothing to a user and never block: the window is debug-only.
            if (DebugSettings.Enabled) ShowUploadWarnings(SafeOutputLastVerdict!);
            else
                Vela.Application.Diagnostics.AppLog.Info("upload", "safety check warnings of unknown rules (debug-only): "
                    + string.Join(" | ", SafeOutputLastVerdict!.UnknownRuleWarnings.Select(TcoUploadBlockedWindow.FindingText)));
        }
        if (!closing)
            status.Text = result.ErrorCode == ErrorCode.Cancelled ? LocalText.Get("Cancel")
                : result.IsSuccess ? result.Value : result.ErrorCode + ": " + result.Message;
        // Preserve an already committed service success after a late window close;
        // only the central service decides the transaction's terminal state.
        return result;
    }

    internal TcoUploadWarningsWindow? SafeOutputWarningsWindow { get; private set; }

    private void ShowUploadWarnings(TcoUploadVerdict verdict)
    {
        SafeOutputWarningsWindow?.Close();
        SafeOutputWarningsWindow = new TcoUploadWarningsWindow(verdict);
        _ = ShowWorkspaceModelessAsync(SafeOutputWarningsWindow);
    }

    private void ShowUploadBlocked(TcoUploadVerdict verdict)
    {
        SafeOutputBlockedWindow?.Close();
        SafeOutputBlockedWindow = new TcoUploadBlockedWindow(verdict, TcoFallbackAndReslice);
        _ = ShowWorkspaceModelessAsync(SafeOutputBlockedWindow);
    }
}
