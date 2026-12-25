using Vela.Application;
using Vela.Application.PrintHistory;
using Vela.Application.Upload;
using Vela.Contracts;
using Vela.Desktop.Web;

namespace Vela.Desktop;

/// <summary>The Home page's recent files and print history (D-HOME-004) through this window: opening goes through the recent-project
/// path (unsaved changes asked first, foreign projects converted), dialogs and the status line are this window's.</summary>
public sealed partial class MainWindow
{
    private HomeLocal? homeLocal;
    internal IHomeLocalServices HomeLocalServices => homeLocal ??= new HomeLocal(this);

    /// <summary>Tests: answers the Home page's confirm dialogs instead of showing them.</summary>
    internal Func<string, string, Task<bool>>? HomeConfirmAction { get; set; }

    internal static PrintHistoryStore PrintHistory => PrintHistoryStore.For(DataRoot.Root);

    private sealed class HomeLocal(MainWindow window) : IHomeLocalServices
    {
        public RecentProjectStore RecentProjects => window.recentProjects;
        public PrintHistoryStore PrintHistory => MainWindow.PrintHistory;

        public async Task OpenProjectAsync(string path)
        {
            if (window.closing || window.busy || window.editor.IsSlicing) return;
            bool exists;
            try { exists = await Task.Run(() => File.Exists(path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { exists = false; }
            if (window.closing) return;
            if (!exists) { await window.ShowError(ErrorCode.IoError, LocalText.Get("The project is no longer available.")); return; }
            var open = window.OpenRecentProjectAsync(path);
            window.InputOperation = open;
            await open;
        }

        public Task<bool> ConfirmAsync(string title, string message) =>
            window.closing ? Task.FromResult(false) : window.HomeConfirmAction is { } answer ? answer(title, message) : window.ConfirmDialog(title, message);

        public void Notify(string text) { if (!window.closing) window.status.Text = text; }

        public PrinterAddress? ConfiguredPrinter() => window.LoadDeviceAddress();

        // The address may come from a printer key in the print history file: in a test instance the store's rule decides first
        // whether that printer is asked at all (Vela.Application.Upload.RealPrinterAccess).
        public bool ReadsJobHistory(PrinterAddress address) =>
            window.PrinterAddresses.Allows(address) && PrinterAgents.For(address) is Vela.Application.Device.Agents.MoonrakerPrinterAgent;

        public Task OpenOnlinePluginsAsync() => window.closing ? Task.CompletedTask : window.ShowWorkspacePluginsAsync(onlinePage: true);
    }
}
