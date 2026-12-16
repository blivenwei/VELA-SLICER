using System.Diagnostics;

namespace Vela.Desktop.Platform;

/// <summary>Shows a file or folder in the system file manager: Windows Explorer (<c>explorer.exe /select,</c>), macOS Finder
/// (<c>/usr/bin/open -R</c> selects the item, <c>/usr/bin/open</c> opens a folder), other systems <c>xdg-open</c> on the folder.
/// Failures go to the caller (Win32Exception / InvalidOperationException from Process.Start).</summary>
internal static class ShellFolders
{
    /// <summary>Opens the folder's window with the file selected.</summary>
    internal static void Reveal(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
            Start(new ProcessStartInfo("explorer.exe", "/select,\"" + full + "\"") { UseShellExecute = true });
        else if (OperatingSystem.IsMacOS())
            Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-R", full }, UseShellExecute = false });
        else if (Path.GetDirectoryName(full) is { } folder)
            Open(folder);
    }

    /// <summary>Opens the folder in the file manager.</summary>
    internal static void Open(string folder)
    {
        var full = Path.GetFullPath(folder);
        if (OperatingSystem.IsWindows())
            Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { full }, UseShellExecute = false });
        else if (OperatingSystem.IsMacOS())
            Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { full }, UseShellExecute = false });
        else
            Start(new ProcessStartInfo("xdg-open") { ArgumentList = { full }, UseShellExecute = false });
    }

    private static void Start(ProcessStartInfo start) => Process.Start(start)?.Dispose();
}
