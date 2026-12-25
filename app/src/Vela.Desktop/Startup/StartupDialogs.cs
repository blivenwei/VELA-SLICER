using System.Globalization;
using System.Runtime.InteropServices;
using Vela.Application;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop.Startup;

/// <summary>Texts of the start-up dialogs, before the UI language session exists: the system language.</summary>
internal static class StartupText
{
    private static LocalizationService? service;
    internal static string Get(string source)
    {
        try
        {
            if (service is null)
            {
                var created = new LocalizationService(Vela.Contracts.PlatformFileNames.DataFolder(AppContext.BaseDirectory, "I18n"));
                created.Select(created.ResolveLanguage(CultureInfo.CurrentUICulture));
                service = created;
            }
            return service.Get(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException) { return source; }
    }
    internal static string Format(string source, params object[] values) => string.Format(CultureInfo.CurrentCulture, Get(source), values);
}

/// <summary>
/// Start-up dialogs shown before Avalonia runs: the system message box (Windows; elsewhere stderr only) and the system progress
/// dialog for the migration copy. Choices are Yes / No buttons whose meaning the text states (no custom button names).
/// </summary>
internal static class StartupDialogs
{
    internal const string StartFailedTitle = "Start-up failed";
    internal const string StartFailedText = "The software could not start (code {0}).";
    internal const string ArgumentsText = "The command line is not valid (code {0}).";
    internal const string StartingText = "The software is starting (it may be copying old data). Please try again in a moment.";
    internal const string OtherVersionText = "Another version of the software is running from this folder. Close it, then start again.";
    internal const string NotWritableTitle = "Cannot save user data";
    internal const string NotWritableText = "The software needs to save its settings in \"{0}\", but this folder cannot be written.";
    internal const string NotWritableHelp = "What you can do: 1. Unpack the software to a folder you can write to, for example D:\\Vela Slicer.NET. 2. Or give this folder the \"Modify\" permission.";
    internal const string OpenFolderQuestion = "Open the folder? (Yes: open it and quit. No: quit.)";
    internal const string TemporaryTitle = "Unpack the software first";
    internal const string TemporaryText = "The software runs from a temporary folder (\"{0}\"), for example straight from a zip file. It works, but its data is lost when that folder is cleaned up. Unpack the zip file first and start the software from there.";
    internal const string ContinueQuestion = "Continue anyway?";
    internal const string MigrationTitle = "Old data found";
    internal const string MigrationText = "Old data was found ({0}). Copy it to {1}?";
    internal const string MigrationChoice = "Yes: copy. No: do not copy (you will not be asked again).";
    internal const string MigrationProgress = "Copying old data";
    internal const string MigrationCancelling = "Stopping; nothing is kept from the copy.";
    internal const string MigrationFailed = "The old data was not copied (code {0}). It is unchanged; you will be asked again at the next start.";
    internal const string MigrationOldRunning = "An old version is still running ({0}). Close it to copy its data; you will be asked at the next start.";
    internal const string ProtocolTitle = "snapmaker-orca:// links";
    internal const string ProtocolQuestion = "snapmaker-orca:// links are opened by another program ({0}). Open them with this software instead? (You will not be asked again; you can change this later in Preferences, Links and files.)";

    private const uint Ok = 0x0, YesNo = 0x4, IconError = 0x10, IconQuestion = 0x20, IconWarning = 0x30, IconInfo = 0x40, Foreground = 0x10000, TopMost = 0x40000;
    private const int Yes = 6;

    /// <summary>A test instance (started with VELA_TEST_NO_ACTIVATE=1, docs/test-hooks.md; D-AUT-001 20.8): a box that ends the
    /// start would come up over the owner's windows (it has no owner window and asks for the foreground and the topmost place)
    /// and wait for a click nobody gives, while <c>slicer-cli instance start</c> waits for its time limit. Such a box is not shown
    /// there: its text goes where <see cref="Report"/> writes, a question counts as answered No, and the start ends with the exit
    /// code it has anyway. The questions that keep an answer (old data, link registration) are not among them; they are not asked
    /// on a data folder given on the command line or by the environment.</summary>
    internal static bool TestInstance => Variable(DesktopUiHost.NoActivateVariable) == "1";

    /// <summary>The environment and the system message box. Tests replace both: a unit test must never put a box on the desktop.</summary>
    internal static Func<string, string?> Variable { get; set; } = Environment.GetEnvironmentVariable;
    internal static Func<string, string, uint, int> Box { get; set; } = static (title, text, flags) => MessageBoxW(IntPtr.Zero, text, title, flags);

    internal static void Error(string title, string text) => Show(title, text, Ok | IconError, TestInstance);
    internal static void Info(string title, string text) => Show(title, text, Ok | IconInfo);
    /// <param name="noEndsStart">No ends the start and keeps nothing: a test instance is not asked.</param>
    internal static bool AskYesNo(string title, string text, bool warning = false, bool noEndsStart = false) =>
        Show(title, text, YesNo | (warning ? IconWarning : IconQuestion), noEndsStart && TestInstance) == Yes;
    internal static bool AskErrorYesNo(string title, string text) => Show(title, text, YesNo | IconError, TestInstance) == Yes;

    /// <summary>A start-up failure: the code only; the message goes to stderr and the trace.</summary>
    internal static int Fail(ErrorCode code, string? message, string? text = null)
    {
        Report(code + ": " + message);
        System.Diagnostics.Trace.WriteLine("startup: " + code + ": " + message);
        Error(ProductBrand.DisplayName + " - " + StartupText.Get(StartFailedTitle), text ?? StartupText.Format(StartFailedText, (int)code));
        return 1;
    }

    /// <summary>A line about a start-up failure: to stderr, and in a test instance also to the file <c>slicer-cli instance
    /// start</c> named (<see cref="CliProtocol.StartFailureFileVariable"/>, UTF-8), which is how the text reaches the one who
    /// started the instance. A process that is no test instance writes no file, whatever its environment holds: the variable
    /// may have come down from the shell slicer-cli ran in.</summary>
    internal static void Report(string line)
    {
        Console.Error.WriteLine(line);
        if (!TestInstance || Variable(CliProtocol.StartFailureFileVariable) is not { Length: > 0 } file) return;
        try { File.AppendAllText(file, line + Environment.NewLine, CliProtocol.StartFailureEncoding); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { System.Diagnostics.Trace.WriteLine("startup: failure file: " + ex.Message); }
    }

    private static int Show(string title, string text, uint flags, bool quiet = false)
    {
        if (!OperatingSystem.IsWindows() || quiet) { Report(title + ": " + text); return 0; }
        try { return Box(title, text, flags | Foreground | TopMost); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { Report(title + ": " + text); return 0; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    /// <summary>Runs <paramref name="work"/> on a background thread behind the system progress dialog (centred, with Cancel; the
    /// start-up has no window of its own yet). Cancel sets the token; the call returns when the work has ended.</summary>
    internal static KernelResult RunWithProgress(string title, Func<IProgress<double>, CancellationToken, KernelResult> work)
    {
        using var cancel = new CancellationTokenSource();
        var fraction = 0.0;
        var direct = new DirectProgress(v => Volatile.Write(ref fraction, v));
        var task = Task.Run(() => work(direct, cancel.Token));
        IProgressDialog? dialog = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                dialog = (IProgressDialog)new ProgressDialogClass();
                dialog.SetTitle(title);
                dialog.SetLine(1, title, false, IntPtr.Zero);
                dialog.SetCancelMsg(StartupText.Get(MigrationCancelling), IntPtr.Zero);
                dialog.StartProgressDialog(IntPtr.Zero, null, 0x2 | 0x8, IntPtr.Zero); // PROGDLG_AUTOTIME | PROGDLG_NOMINIMIZE
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or NotSupportedException)
            { System.Diagnostics.Trace.WriteLine("progress dialog: " + ex.Message); dialog = null; }
        }
        try
        {
            while (!task.Wait(100))
            {
                if (dialog is null) continue;
                dialog.SetProgress64((ulong)(Volatile.Read(ref fraction) * 1000), 1000);
                if (dialog.HasUserCancelled()) cancel.Cancel();
            }
        }
        finally
        {
            if (dialog is not null)
            {
                try { dialog.StopProgressDialog(); } catch (COMException) { }
                if (OperatingSystem.IsWindows()) Marshal.FinalReleaseComObject(dialog);
            }
        }
        return task.GetAwaiter().GetResult();
    }

    private sealed class DirectProgress(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }

    [ComImport, Guid("F8383852-FCD3-11d1-A6B9-006097DF5BD4")]
    private class ProgressDialogClass;

    [ComImport, Guid("EBBC7C04-315E-11d2-B62F-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProgressDialog
    {
        void StartProgressDialog(IntPtr parent, [MarshalAs(UnmanagedType.IUnknown)] object? enableModeless, uint flags, IntPtr reserved);
        void StopProgressDialog();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetAnimation(IntPtr instance, ushort animation);
        [PreserveSig][return: MarshalAs(UnmanagedType.Bool)] bool HasUserCancelled();
        void SetProgress(uint completed, uint total);
        void SetProgress64(ulong completed, ulong total);
        void SetLine(uint line, [MarshalAs(UnmanagedType.LPWStr)] string text, [MarshalAs(UnmanagedType.Bool)] bool compactPath, IntPtr reserved);
        void SetCancelMsg([MarshalAs(UnmanagedType.LPWStr)] string text, IntPtr reserved);
        void Timer(uint action, IntPtr reserved);
    }
}
