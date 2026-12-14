using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace Vela.Desktop.Web;

internal enum WebView2InstallStage { Downloading, Verifying, Installing }

internal enum WebView2InstallStatus { Installed, DryRun, Cancelled, DownloadFailed, NotSigned, InstallerFailed, StillMissing }

internal sealed record WebView2InstallResult(WebView2InstallStatus Status, string? Detail = null);

/// <summary>
/// The Microsoft Edge WebView2 Runtime the web pages need (online models, sign-in, project pages; D-PKG-002): whether it is installed
/// and the install the user asks for, as OrcaSlicer 2.5.2 does it (WebView.cpp DownloadAndInstallWV2RT: Microsoft's Evergreen
/// Bootstrapper from the fwlink, run with /silent /install), plus a check that the download is signed by Microsoft before it runs,
/// and run without elevation (Microsoft: a per-user install; K-WV2-1).
/// </summary>
internal static partial class WebView2Runtime
{
    /// <summary>Tests: "1" makes <see cref="WebView2Host.RuntimeVersion"/> report no runtime, and the start-up offer is shown even in
    /// an isolated command-line instance.</summary>
    internal const string MissingTestVariable = "VELA_TEST_WEBVIEW2_MISSING";
    /// <summary>Tests: "1" stops the install after the download and the signature check (the installer is not run).</summary>
    internal const string DryRunTestVariable = "VELA_TEST_WEBVIEW2_DRY_RUN";
    /// <summary>Microsoft's link to the Evergreen Bootstrapper (the one OrcaSlicer downloads; Microsoft replaces the file behind it).</summary>
    internal const string BootstrapperUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
    /// <summary>Microsoft's download page for users.</summary>
    internal const string ManualDownloadUrl = "https://developer.microsoft.com/microsoft-edge/webview2/consumer/";
    internal const string BootstrapperName = "MicrosoftEdgeWebview2Setup.exe";
    /// <summary>The bootstrapper is about 2 MB; anything this large is not it.</summary>
    internal const long MaxDownloadBytes = 20L * 1024 * 1024;

    internal static bool SimulatedMissing => Environment.GetEnvironmentVariable(MissingTestVariable) == "1";
    internal static bool DryRun => Environment.GetEnvironmentVariable(DryRunTestVariable) == "1";
    internal static bool IsInstalled => WebView2Host.RuntimeVersion() is not null;

    /// <summary>Downloads the bootstrapper into a new folder of the app's temporary run directory, checks Microsoft's signature and runs it (the download can be
    /// cancelled; a running installer cannot). The folder is deleted afterwards.</summary>
    internal static async Task<WebView2InstallResult> InstallAsync(IProgress<WebView2InstallStage> progress, CancellationToken cancel,
        HttpMessageHandler? handler = null, Func<string, bool>? verify = null, Func<string, Task<int>>? run = null)
    {
        string? folder = null;
        try
        {
            folder = Vela.Contracts.AppTemp.CreateSubdirectory("webview2-");
            var file = Path.Combine(folder, BootstrapperName);
            progress.Report(WebView2InstallStage.Downloading);
            try { await DownloadAsync(file, cancel, handler).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return new(WebView2InstallStatus.Cancelled); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
            { return new(WebView2InstallStatus.DownloadFailed, ex.Message); }
            progress.Report(WebView2InstallStage.Verifying);
            var signed = await Task.Run(() => (verify ?? IsSignedByMicrosoft)(file), CancellationToken.None).ConfigureAwait(false);
            if (!signed) return new(WebView2InstallStatus.NotSigned);
            if (DryRun) return new(WebView2InstallStatus.DryRun);
            progress.Report(WebView2InstallStage.Installing);
            int code;
            try { code = await (run ?? RunBootstrapperAsync)(file).ConfigureAwait(false); }
            catch (Win32Exception ex) { return new(WebView2InstallStatus.InstallerFailed, ex.NativeErrorCode + " " + ex.Message); }
            if (code != 0) return new(WebView2InstallStatus.InstallerFailed, code.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return IsInstalled ? new(WebView2InstallStatus.Installed) : new(WebView2InstallStatus.StillMissing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(WebView2InstallStatus.DownloadFailed, ex.Message);
        }
        finally
        {
            try { if (folder is not null && Directory.Exists(folder)) Directory.Delete(folder, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Vela.Application.Diagnostics.AppLog.Warning("web", "WebView2 setup folder not removed: " + ex.Message); }
        }
    }

    /// <summary>Downloads <see cref="BootstrapperUrl"/> to <paramref name="target"/>, following redirects over https only, at most
    /// <see cref="MaxDownloadBytes"/>.</summary>
    internal static async Task DownloadAsync(string target, CancellationToken cancel, HttpMessageHandler? handler = null)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromMinutes(5);
        using var response = await http.GetAsync(BootstrapperUrl, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is not { Scheme: "https" } final) throw new InvalidDataException("the download did not come over https");
        if (response.Content.Headers.ContentLength is > MaxDownloadBytes) throw new InvalidDataException("the download is too large to be the WebView2 installer (" + final.Host + ")");
        await using var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxDownloadBytes) throw new InvalidDataException("the download is too large to be the WebView2 installer");
            await output.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
        }
        if (total == 0) throw new InvalidDataException("the download is empty");
    }

    /// <summary>The file has a valid Authenticode signature (WinVerifyTrust, whole chain, no UI) by a certificate of
    /// "O=Microsoft Corporation".</summary>
    internal static bool IsSignedByMicrosoft(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return false;
        if (!WinVerifyTrustFile(path)) return false;
        try
        {
#pragma warning disable SYSLIB0057 // the signer certificate of a signed file; X509CertificateLoader cannot read it
            using var signer = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return IsMicrosoftSubject(signer.Subject);
        }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
    }

    internal static bool IsMicrosoftSubject(string subject) => MicrosoftOrganization().IsMatch(subject);

    [GeneratedRegex(@"(^|,\s*)O=Microsoft Corporation(,|$)")]
    private static partial Regex MicrosoftOrganization();

    /// <summary>Runs the bootstrapper with /silent /install without elevation (when Windows says it needs elevation, with it) and
    /// waits for it on a worker thread.</summary>
    private static async Task<int> RunBootstrapperAsync(string file)
    {
        Process? process;
        try { process = Process.Start(new ProcessStartInfo(file, "/silent /install") { UseShellExecute = false, CreateNoWindow = true }); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 740) // ERROR_ELEVATION_REQUIRED
        { process = Process.Start(new ProcessStartInfo(file, "/silent /install") { UseShellExecute = true, Verb = "runas" }); }
        if (process is null) throw new Win32Exception(-1, "the installer did not start");
        using (process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    private static bool WinVerifyTrustFile(string path)
    {
        var fileInfo = new WintrustFileInfo { Size = (uint)Marshal.SizeOf<WintrustFileInfo>(), FilePath = path };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<WintrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePointer, false);
            var data = new WintrustData
            {
                Size = (uint)Marshal.SizeOf<WintrustData>(), UiChoice = 2 /* WTD_UI_NONE */, RevocationChecks = 0 /* WTD_REVOKE_NONE */,
                UnionChoice = 1 /* WTD_CHOICE_FILE */, File = filePointer, StateAction = 1 /* WTD_STATEACTION_VERIFY */,
            };
            var action = GenericVerifyV2;
            var result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            data.StateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            return result == 0;
        }
        finally
        {
            Marshal.DestroyStructure<WintrustFileInfo>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }
    }

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WintrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string FilePath;
        public IntPtr File;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WintrustData data);
}
