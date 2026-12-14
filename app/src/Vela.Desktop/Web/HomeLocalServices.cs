using Vela.Application;
using Vela.Application.PrintHistory;
using Vela.Application.Upload;

namespace Vela.Desktop.Web;

/// <summary>What the Home page's local pages (recent files, print history; D-HOME-004) need of the project window that shows Home:
/// the recent project list and the print history, opening a project through the window's own open flow (unsaved changes asked first),
/// its confirm dialog and status line, and the configured printer.</summary>
internal interface IHomeLocalServices
{
    RecentProjectStore RecentProjects { get; }
    PrintHistoryStore PrintHistory { get; }
    /// <summary>Opens a project like File &gt; Recent projects; nothing happens while the window is busy. A missing file is said so.</summary>
    Task OpenProjectAsync(string path);
    Task<bool> ConfirmAsync(string title, string message);
    void Notify(string text);
    /// <summary>The printer of the print dialog / device page (null when none is configured).</summary>
    PrinterAddress? ConfiguredPrinter();
    /// <summary>Whether the job history of <paramref name="address"/> can be read (a Moonraker printer).</summary>
    bool ReadsJobHistory(PrinterAddress address);
    /// <summary>The plugin manager on its Online plugins page (Home's hint while no plugin gives an online source; owner 12-14: the
    /// packages carry no plugins).</summary>
    Task OpenOnlinePluginsAsync() => Task.CompletedTask;
}
