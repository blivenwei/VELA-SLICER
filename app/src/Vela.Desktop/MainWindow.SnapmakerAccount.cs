using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Application.Device.Cloud;
using Vela.Application.Upload;
using Vela.Desktop.Device;
using Vela.Desktop.Web;

namespace Vela.Desktop;

/// <summary>
/// The Snapmaker account on the device page (D-DEV-004): sign-in through Snapmaker's own page (as Snapmaker Orca 2.4.0), PIN binding
/// from "+ Bind with PIN code", the printers bound to the account under "My Device" (marked cloud), the account window with Unbind
/// and Sign out. Nothing here sends a command to a printer: binding goes through the Snapmaker service, the printer screen asks the
/// user to agree, and the app keeps reaching the U1 over the local network.
/// </summary>
public sealed partial class MainWindow
{
    internal static readonly TimeSpan BindWaitTimeout = TimeSpan.FromMinutes(2), BindWaitInterval = TimeSpan.FromSeconds(3);
    private static readonly HttpClient SnapmakerHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private SnapmakerAccountService? snapmakerAccount;
    private OnlineImages? snapmakerImages;
    private readonly CancellationTokenSource snapmakerLife = new();

    /// <summary>The account service (tests give one on the fake cloud).</summary>
    internal SnapmakerAccountService SnapmakerAccount
    {
        get
        {
            if (snapmakerAccount is null)
            {
                var language = LocalText.Current.Language.Replace('_', '-');
                SnapmakerAccount = new SnapmakerAccountService(SnapmakerAccountStore.Default(),
                    region => new SnapmakerCloudClient(SnapmakerHttp, SnapmakerCloudEndpoints.ApiBase(region), language));
            }
            return snapmakerAccount!;
        }
        set
        {
            snapmakerAccount = value;
            value.SilentSignIn = async (region, ct) =>
                (await Dispatcher.UIThread.InvokeAsync(() => RunSnapmakerSignInAsync(region, regionLocked: true, silent: true, ct)))?.Token;
            value.Changed += () => Dispatcher.UIThread.Post(() => { if (!closing) RefreshDeviceSelector(); });
        }
    }

    /// <summary>Tests replace the sign-in window: (start region, region locked, silent) → region and token, or null.</summary>
    internal Func<SnapmakerRegion, bool, bool, CancellationToken, Task<(SnapmakerRegion Region, string Token)?>>? SnapmakerSignInDriver { get; set; }
    /// <summary>Tests show the account dialogs themselves (default: as workspace dialogs).</summary>
    internal Func<Window, Task>? SnapmakerDialogShow { get; set; }
    /// <summary>Tests answer the yes / no questions (title, text, yes button) → yes.</summary>
    internal Func<string, string, string, Task<bool>>? SnapmakerConfirm { get; set; }
    internal Task? SnapmakerTask { get; private set; }
    internal Window? SnapmakerOpenDialog { get; private set; }

    private void HookSnapmakerAccount(DeviceSelector selector)
    {
        selector.PinClicked += () => SelectorTask = BindWithPinAsync();
        selector.AccountClicked += () => SelectorTask = SnapmakerAccount.SignedIn ? ShowSnapmakerAccountAsync() : SignInFromSelectorAsync();
    }

    /// <summary>Default region: the stored account's, else the app region of the preferences ("Chinese Mainland" → CN).</summary>
    private static SnapmakerRegion DefaultSnapmakerRegion()
    {
        try
        {
            var path = System.IO.Path.Combine(Vela.Application.DataRoot.Root, "preferences.json");
            if (!File.Exists(path)) return SnapmakerRegion.International;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object && app.TryGetProperty("region", out var region)
                && region.ValueKind == JsonValueKind.String ? SnapmakerCloudEndpoints.FromAppRegion(region.GetString()) : SnapmakerRegion.International;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return SnapmakerRegion.International; }
    }

    private Task<(SnapmakerRegion Region, string Token)?> RunSnapmakerSignInAsync(SnapmakerRegion region, bool regionLocked, bool silent, CancellationToken ct) =>
        SnapmakerSignInDriver is { } driver ? driver(region, regionLocked, silent, ct)
            : SnapmakerSignInWindow.RunAsync(silent ? null : DialogOwner, region, regionLocked, silent, ct);

    /// <summary>Opens the sign-in page; a token is checked against the account service and kept. True when signed in.</summary>
    internal async Task<bool> SignInSnapmakerAsync()
    {
        var service = SnapmakerAccount;
        if (service.SignedIn) return true;
        var result = await RunSnapmakerSignInAsync(DefaultSnapmakerRegion(), regionLocked: false, silent: false, snapmakerLife.Token);
        if (result is not { } got || closing) return false;
        var outcome = await service.SignInAsync(got.Region, got.Token, snapmakerLife.Token);
        if (outcome.Ok) { RefreshDeviceSelector(); _ = service.RefreshDevicesAsync(snapmakerLife.Token); return true; }
        await ShowSelectorMessageAsync(LocalText.Get("Sign in to Snapmaker"), LocalText.Get("Login failed. Please try again.") + Detail(outcome));
        return false;
    }

    private async Task SignInFromSelectorAsync()
    {
        if (await SignInSnapmakerAsync()) await SnapmakerAccount.RefreshDevicesAsync(snapmakerLife.Token);
    }

    /// <summary>Lists the bound printers when the selector drops down (once per drop-down, as the LAN search; D-DEV-003 K7).</summary>
    private void RefreshSnapmakerDevices()
    {
        if (closing || !SnapmakerAccount.SignedIn || SnapmakerTask is { IsCompleted: false }) return;
        SnapmakerTask = SnapmakerAccount.RefreshDevicesAsync(snapmakerLife.Token).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            if (!closing && t.IsCompletedSuccessfully && t.Result.Result == SnapmakerResult.SignedOut)
                _ = ShowSelectorMessageAsync(LocalText.Get("Snapmaker account"), LocalText.Get("Login credentials have expired, please login again"));
        }), TaskScheduler.Default);
    }

    /// <summary>"+ Bind with PIN code": sign in first when needed, ask the PIN, send it, then wait (at most 2 minutes) until the printer is
    /// in the account's list: the printer screen asks the user to agree in between.</summary>
    internal async Task BindWithPinAsync()
    {
        var title = LocalText.Get("Bind with PIN code");
        var service = SnapmakerAccount;
        if (!service.SignedIn)
        {
            if (!await AskSnapmakerAsync(title, LocalText.Get(
                    "Please login first. Binding with a PIN code adds the Snapmaker U1 to your Snapmaker account: the printer (in cloud mode) shows the code on its account page.\n\n"
                    + "Bambu Lab printers connect with the access code (Bind with access code)."), LocalText.Get("Log in"))) return;
            if (!await SignInSnapmakerAsync()) return;
        }
        if (!service.DevicesListed) await service.RefreshDevicesAsync(snapmakerLife.Token);
        var before = service.Devices.Select(SnapmakerAccountService.Identity).ToArray();
        var pinDialog = SnapmakerAccountDialogs.Pin();
        await ShowSnapmakerDialogAsync(pinDialog);
        if (pinDialog.Tag is not string pin || closing) return;
        var (outcome, device) = await service.BindAsync(pin, snapmakerLife.Token);
        if (outcome.Result == SnapmakerResult.SignedOut) { await ShowSelectorMessageAsync(title, LocalText.Get("Login credentials have expired, please login again")); return; }
        if (!outcome.Ok) { await ShowSelectorMessageAsync(title, BindFailureText(outcome)); return; }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(snapmakerLife.Token);
        var waiting = SnapmakerAccountDialogs.Waiting(() => wait.Cancel());
        var shown = ShowSnapmakerDialogAsync(waiting);
        SnapmakerCloudDevice? found = null;
        try { found = await service.WaitForBoundAsync(device, before, BindWaitTimeout, BindWaitInterval, wait.Token); }
        catch (OperationCanceledException) { }
        var exited = wait.IsCancellationRequested;
        waiting.Close();
        await shown;
        RefreshDeviceSelector();
        if (closing || exited && found is null) return;
        await ShowSelectorMessageAsync(title, found is not null
            ? LocalText.Get("Binding successful") + "\n" + found.DisplayName + "  " + SnapmakerAccountDialogs.CloudDetail(found)
            : service.SignedIn ? LocalText.Get("The device authorization has expired to reinitiate the connection.") : LocalText.Get("Login credentials have expired, please login again"));
    }

    /// <summary>2.4.1 wording by the service's answer: region mismatch, else the PIN expired or wrong; the service's own text below.</summary>
    internal static string BindFailureText(SnapmakerOutcome outcome)
    {
        var text = outcome.Message.Contains("authCodeLocaleNotMatch", StringComparison.OrdinalIgnoreCase)
            ? LocalText.Get("Bind device failed, please check if device locale setting is not same as client.")
            : outcome.Status == 0 ? LocalText.Get("No network connection, please check whether the network environment of the software is normal.")
            : LocalText.Get("Device binding failed. The PIN may have expired or be incorrect. Please try again.");
        return text + Detail(outcome);
    }

    private static string Detail(SnapmakerOutcome outcome) => outcome.Code != 0 || outcome.Message.Length > 0
        ? "\n\n(" + (outcome.Code != 0 ? outcome.Code.ToString(CultureInfo.InvariantCulture) + (outcome.Message.Length > 0 ? ": " : "") : "") + outcome.Message + ")" : "";

    /// <summary>The account window: profile, bound printers with Unbind, Sign out.</summary>
    internal async Task ShowSnapmakerAccountAsync()
    {
        var service = SnapmakerAccount;
        if (service.Account is not { } account) return;
        if (!service.DevicesListed) await service.RefreshDevicesAsync(snapmakerLife.Token);
        if (service.Account is not { } current) { await ShowSelectorMessageAsync(LocalText.Get("Snapmaker account"), LocalText.Get("Login credentials have expired, please login again")); return; }
        account = current;
        Window? dialog = null;
        dialog = SnapmakerAccountDialogs.Account(account, service.Devices, service.DevicesListed, snapmakerImages ??= new OnlineImages(SnapmakerHttp),
            async device =>
            {
                var yes = await AskSnapmakerAsync(LocalText.Get("Unbind Device"), string.Format(CultureInfo.CurrentCulture, LocalText.Get("Do you want to unbind device {0}?"), device.DisplayName)
                    + "\n" + LocalText.Get("After unbinding, the printer no longer belongs to your Snapmaker account; this app still reaches it over the local network."), LocalText.Get("Unbind"));
                if (yes)
                {
                    var outcome = await service.UnbindAsync(device.DeviceId, snapmakerLife.Token);
                    if (!outcome.Ok) await ShowSelectorMessageAsync(LocalText.Get("Unbind Device"), LocalText.Get("Unbind failed, please try again later.") + Detail(outcome));
                }
                dialog?.Close();
                if (service.SignedIn && !closing) SnapmakerTask = ShowSnapmakerAccountAsync();
            },
            async () => await service.SignOutAsync(snapmakerLife.Token));
        await ShowSnapmakerDialogAsync(dialog);
    }

    private async Task ShowSnapmakerDialogAsync(Window dialog)
    {
        SnapmakerOpenDialog = dialog;
        try
        {
            if (SnapmakerDialogShow is { } show) await show(dialog);
            else await ShowWorkspaceDialogAsync(dialog);
        }
        finally { if (ReferenceEquals(SnapmakerOpenDialog, dialog)) SnapmakerOpenDialog = null; }
    }

    private async Task<bool> AskSnapmakerAsync(string title, string text, string yes)
    {
        if (SnapmakerConfirm is { } confirm) return await confirm(title, text, yes);
        var answer = false;
        var dialog = new Window { Title = title, Name = "SnapmakerQuestion", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont };
        var content = new Avalonia.Controls.StackPanel { Margin = new Avalonia.Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Name = "SnapmakerQuestionText" });
        var buttons = ShellStyles.DialogButtonRow(8);
        var cancel = new Button { Content = LocalText.Get("Cancel"), IsCancel = true, Name = "SnapmakerQuestionNo" };
        var ok = new Button { Content = yes, IsDefault = true, Name = "SnapmakerQuestionYes" };
        cancel.Click += (_, _) => dialog.Close();
        ok.Click += (_, _) => { answer = true; dialog.Close(); };
        buttons.Children.Add(cancel); buttons.Children.Add(ok);
        content.Children.Add(buttons); dialog.Content = content;
        await ShowWorkspaceDialogAsync(dialog);
        return answer;
    }

    /// <summary>The printers bound to the account, for the selector; a bound printer that is the U1 set up here is folded into its row.</summary>
    private IEnumerable<DeviceSelectorEntry> SnapmakerSelectorEntries(PrinterAddress? address, IReadOnlyCollection<LanPrinter> found)
    {
        var service = SnapmakerAccount;
        if (!service.SignedIn) yield break;
        foreach (var d in service.Devices)
        {
            if (IsConfiguredU1(d, address, found)) continue;
            yield return new("cloud:" + SnapmakerAccountService.Identity(d), d.DisplayName, SnapmakerAccountDialogs.CloudDetail(d),
                d.Online == true ? DeviceOnline.Online : DeviceOnline.Offline, Mine: true);
        }
    }

    /// <summary>The bound printer is the U1 whose address is set: same IP, or a printer found on the network with the same SN at that address.</summary>
    private static bool IsConfiguredU1(SnapmakerCloudDevice d, PrinterAddress? address, IReadOnlyCollection<LanPrinter> found) =>
        address is not null && (d.Ip.Length > 0 && string.Equals(d.Ip, address.Host, StringComparison.OrdinalIgnoreCase)
            || d.Sn.Length > 0 && found.Any(p => string.Equals(p.SerialNumber, d.Sn, StringComparison.OrdinalIgnoreCase) && string.Equals(p.Host, address.Host, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Whether a printer found on the network is one of the account's (then only the cloud row shows it).</summary>
    private bool IsBoundToAccount(LanPrinter p) => SnapmakerAccount.SignedIn && SnapmakerAccount.Devices.Any(d =>
        d.Sn.Length > 0 && string.Equals(d.Sn, p.SerialNumber, StringComparison.OrdinalIgnoreCase) || d.Ip.Length > 0 && string.Equals(d.Ip, p.Host, StringComparison.OrdinalIgnoreCase));

    /// <summary>A cloud row: this app reaches the U1 over the local network, so the printer's IP goes into the address dialog.</summary>
    private async Task ChooseCloudEntryAsync(string identity)
    {
        var device = SnapmakerAccount.Devices.FirstOrDefault(d => SnapmakerAccountService.Identity(d) == identity);
        if (device is null) return;
        string? host = device.Ip.Length > 0 ? device.Ip : null;
        lock (selectorFoundU1) host ??= selectorFoundU1.FirstOrDefault(p => device.Sn.Length > 0 && string.Equals(p.SerialNumber, device.Sn, StringComparison.OrdinalIgnoreCase))?.Host;
        if (host is null)
        {
            await ShowSelectorMessageAsync(device.DisplayName, LocalText.Get(
                "This printer is bound to your Snapmaker account. This app connects to the Snapmaker U1 over the local network: use Add by printer address with the IP address the printer screen shows."));
            return;
        }
        await EditDeviceAddressAsync(host);
        if (devicePage is { } page) page.ShowSection(DeviceSection.Status);
    }

    private void StopSnapmakerAccount()
    {
        snapmakerLife.Cancel();
        SnapmakerOpenDialog?.Close();
    }
}
