namespace Vela.Desktop;

// Closing the window with unsaved changes asks Save / Don't save / Cancel. Cancel keeps the window, Don't save closes, Save closes
// only after a successful save. The choice is injectable: a window seam for tests, and a host default (HostUnsavedCloseChoice)
// that headless test hosts set so closing never waits for a dialog.
public sealed partial class MainWindow
{
    internal Func<Task<UnsavedChangesChoice>>? CloseUnsavedChangesPrompt { get; set; }
    internal static Func<MainWindow, Task<UnsavedChangesChoice>>? HostUnsavedCloseChoice { get; set; }
    internal Task? UnsavedCloseOperation { get; private set; }
    private bool unsavedCloseConfirmed, unsavedCloseDialogOpen;

    private bool drainingForClose;

    private bool settlingDecalForClose;

    private bool InterceptCloseForUnsavedChanges()
    {
        // the text tool closes and its text is generated first; a failure keeps the window open. Changes kept from an earlier failure
        // are asked about; then the usual unsaved-changes question.
        if (!unsavedCloseConfirmed && !preserveManagedSessionOnClose && (DecalSettling || DecalToolOpen && decalCloseMode && DecalSessionChanged || DecalRetainedCount > 0))
        {
            if (!settlingDecalForClose) { settlingDecalForClose = true; _ = SettleDecalThenCloseAsync(); }
            return true;
        }
        // Moves still on their way first: they make the project unsaved.
        if (!unsavedCloseConfirmed && !preserveManagedSessionOnClose && TransformsPending)
        {
            if (!drainingForClose) { drainingForClose = true; _ = DrainThenCloseAsync(); }
            return true;
        }
        if (unsavedCloseConfirmed || preserveManagedSessionOnClose || !HasUnsavedProject()) return false;
        if (!unsavedCloseDialogOpen) { unsavedCloseDialogOpen = true; UnsavedCloseOperation = ConfirmCloseWithUnsavedChangesAsync(); }
        return true;
    }

    private async Task SettleDecalThenCloseAsync()
    {
        bool go;
        try { go = await SettleDecalAndConfirmAsync(); }
        finally { settlingDecalForClose = false; }
        // Nothing left in the tool (closed without changes leaves nothing to ask either): the close goes on.
        if (go && !closing && !DecalSettling && !(DecalToolOpen && decalCloseMode && DecalSessionChanged) && DecalRetainedCount == 0) Close();
    }

    private async Task DrainThenCloseAsync()
    {
        try { await DrainTransformsAsync(); }
        finally { drainingForClose = false; }
        Close();
    }

    private async Task ConfirmCloseWithUnsavedChangesAsync()
    {
        try
        {
            var choice = await (CloseUnsavedChangesPrompt
                ?? (HostUnsavedCloseChoice is { } host ? () => host(this) : () => AskUnsavedChangesAsync("Close")))();
            if (choice == UnsavedChangesChoice.Cancel) return;
            if (choice == UnsavedChangesChoice.Save && !(await SaveBeforeDiscardAsync()).IsSuccess) return;
            unsavedCloseConfirmed = true;
        }
        finally { unsavedCloseDialogOpen = false; }
        Close();
    }
}
