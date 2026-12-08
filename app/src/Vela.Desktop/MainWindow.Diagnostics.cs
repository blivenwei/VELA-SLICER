using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Application.Diagnostics;
using Vela.Desktop.Tco.Safety;
namespace Vela.Desktop;

/// <summary>Top menu "Export diagnostic bundle…": available at any time, with or without a slice. Adds recent logs, device
/// sessions and the time-table index as attachments (<see cref="Vela.Application.EditorSession.CollectDiagnosticsAsync"/>).
/// The G-code option needs a current slice.</summary>
public sealed partial class MainWindow
{
    internal TcoDiagnosticWindow? DiagnosticsExportWindow { get; private set; }

    private MenuItem CreateDiagnosticsMenuItem()
    {
        var item = new MenuItem { Name = "ExportDiagnosticsMenu", Header = LocalText.Get("Export diagnostic bundle…") };
        item.Click += (_, _) => ShowDiagnosticsExport();
        return item;
    }

    internal void ShowDiagnosticsExport()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing) return;
        AppLog.Info("diagnostics", "export window opened");
        DiagnosticsExportWindow?.Close();
        var window = new TcoDiagnosticWindow(ct => editor.CollectDiagnosticsAsync(ct)) { Title = LocalText.Get("Export diagnostic bundle") };
        window.IncludeGcode.IsEnabled = editor.CurrentSlice is not null;
        window.Status.Text = LocalText.Get("Also attached: recent application logs, the last 3 device sessions and the time-table index.");
        window.Closed += (_, _) => { if (ReferenceEquals(DiagnosticsExportWindow, window)) DiagnosticsExportWindow = null; };
        DiagnosticsExportWindow = window;
        _ = ShowWorkspaceModelessAsync(window);
    }
}
