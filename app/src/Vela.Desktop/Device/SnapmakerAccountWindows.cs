using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using Vela.Application.Device.Cloud;
using Vela.Desktop.Web;

namespace Vela.Desktop.Device;

/// <summary>
/// The Snapmaker ID sign-in window (D-DEV-004 §3.1): a region choice over Snapmaker's own sign-in page, as Snapmaker Orca 2.4.0's
/// <c>SMUserLogin</c> (<c>WebSMUserLoginDialog.cpp</c>): the token is taken from a <c>token=</c> address of a Snapmaker host or from the
/// OAuth callback page text (read at most 60 times). The browser profile is the app's shared one, so a Snapmaker ID sign-in the model
/// library already made lets the page through without a password.
/// </summary>
internal sealed class SnapmakerSignInWindow : Window
{
    internal const int MaxBodyReads = 60;
    private readonly WebView2Host browser;
    private readonly ComboBox region;
    private readonly TextBlock message = new() { Name = "SnapmakerSignInMessage", IsVisible = false, Margin = new Thickness(24), TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int bodyReads;
    private bool reading;

    internal SnapmakerSignInWindow(SnapmakerRegion start, string profileFolder, bool regionLocked)
    {
        Title = LocalText.Get("Sign in to Snapmaker");
        Name = "SnapmakerSignIn";
        Width = 560; Height = 760; CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont;
        Region = start;
        region = new ComboBox
        {
            Name = "SnapmakerSignInRegion", MinWidth = 160, IsEnabled = !regionLocked,
            ItemsSource = new[] { LocalText.Get("Chinese Mainland"), LocalText.Get("Other regions") },
            SelectedIndex = start == SnapmakerRegion.China ? 0 : 1,
        };
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 8),
            Children = { new TextBlock { Text = LocalText.Get("Region") + ":", VerticalAlignment = VerticalAlignment.Center }, region },
        };
        ToolTip.SetTip(region, LocalText.Get("The Snapmaker account service of this region. Sign out first to change it."));
        browser = new WebView2Host(profileFolder) { Name = "SnapmakerSignInBrowser" };
        var body = new Grid { Children = { browser, message } };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar); root.Children.Add(body);
        Content = root;
        browser.Failed += reason => { message.Text = reason; message.IsVisible = true; browser.IsVisible = false; };
        browser.Ready += core =>
        {
            core.Settings.AreDevToolsEnabled = false;
            core.NavigationStarting += (_, e) => Take(SnapmakerTokenCapture.FromAddress(e.Uri));
            core.SourceChanged += (_, _) => Take(SnapmakerTokenCapture.FromAddress(core.Source));
            core.NewWindowRequested += (_, e) => { e.Handled = true; if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps) core.Navigate(e.Uri); };
        };
        region.SelectionChanged += (_, _) =>
        {
            Region = region.SelectedIndex == 0 ? SnapmakerRegion.China : SnapmakerRegion.International;
            browser.Navigate(SnapmakerCloudEndpoints.SignInPage(Region));
        };
        timer.Tick += async (_, _) => await ReadCallbackAsync();
        timer.Start();
        Closed += (_, _) => timer.Stop();
        browser.Navigate(SnapmakerCloudEndpoints.SignInPage(start));
    }

    internal SnapmakerRegion Region { get; private set; }
    internal string? Token { get; private set; }

    private void Take(string? token)
    {
        if (token is null || Token is not null) return;
        Token = token;
        timer.Stop();
        Dispatcher.UIThread.Post(Close);
    }

    /// <summary>The callback page may show the token JSON instead of redirecting (2.4.0 <c>try_complete_oauth_callback</c>).</summary>
    private async Task ReadCallbackAsync()
    {
        if (Token is not null || reading || browser.Core is not { } core) return;
        var address = core.Source ?? "";
        if (!address.Contains(SnapmakerCloudEndpoints.CallbackPath, StringComparison.Ordinal) || bodyReads >= MaxBodyReads) return;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        reading = true; bodyReads++;
        try { Take(SnapmakerTokenCapture.FromCallbackBody(JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync("document.body ? document.body.innerText : ''")))); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or JsonException or ArgumentException) { }
        finally { reading = false; }
    }

    /// <summary>Shows the window (or, <paramref name="silent"/>, runs it off screen for 20 s as the model library's silent sign-in) and
    /// returns the region and token, or null when the user closed it without signing in.</summary>
    internal static async Task<(SnapmakerRegion Region, string Token)?> RunAsync(Window? owner, SnapmakerRegion start, bool regionLocked, bool silent, CancellationToken ct)
    {
        var window = new SnapmakerSignInWindow(start, System.IO.Path.Combine(Vela.Application.DataRoot.Root, "WebView2"), regionLocked || silent);
        if (silent)
        {
            var token = await OffscreenSignIn.RunAsync(window, () => window.Token, OffscreenSignIn.SilentSignIn, ct);
            return token is null ? null : (window.Region, token);
        }
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(window.Close));
        DialogChrome.Apply(window);
        if (owner is not null) await window.ShowDialog(owner);
        else
        {
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            window.Show();
            await closed.Task;
        }
        return window.Token is { } t && !ct.IsCancellationRequested ? (window.Region, t) : null;
    }
}

/// <summary>The dialogs of the Snapmaker account (D-DEV-004 §3.4-3.5), with the 2.4.1 Flutter wording.</summary>
internal static class SnapmakerAccountDialogs
{
    internal const int PinLength = 8;

    private static Window Dialog(string title, string name, double width) => new()
    {
        Title = title, Name = name, Width = width, SizeToContent = SizeToContent.Height, CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Background = ShellStyles.Surface,
    };

    private static Button Button(string text, string name, bool primary = false)
    {
        var b = new Button { Content = text, Name = name, MinWidth = 80, Padding = new Thickness(12, 4), HorizontalContentAlignment = HorizontalAlignment.Center };
        if (primary) { b.Background = ShellStyles.Accent; b.Foreground = Brushes.White; b.IsDefault = true; }
        return b;
    }

    /// <summary>"Bind with PIN code" (2.4.1 <c>showInputPinCodeDialog</c>): the hint, an 8-digit field, Cancel / OK. The window's
    /// <see cref="Window.Tag"/> holds the PIN after OK.</summary>
    internal static Window Pin()
    {
        var dialog = Dialog(LocalText.Get("Bind with PIN code"), "SnapmakerPinDialog", 440);
        var hint = new TextBlock { Text = LocalText.Get("Please locate the PIN code on the account page of the device screen and enter it in the box below."), TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText };
        var box = new TextBox { Name = "SnapmakerPinBox", MaxLength = PinLength, FontSize = 20, Watermark = new string('0', PinLength), HorizontalContentAlignment = HorizontalAlignment.Center };
        var error = new TextBlock { Name = "SnapmakerPinError", Foreground = ThemePalette.Brush("#E14747"), FontSize = 12, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var ok = Button(LocalText.Get("OK"), "SnapmakerPinOk", primary: true);
        var cancel = Button(LocalText.Get("Cancel"), "SnapmakerPinCancel");
        ok.IsEnabled = false;
        box.TextChanged += (_, _) =>
        {
            var digits = new string((box.Text ?? "").Where(char.IsAsciiDigit).ToArray());
            if (digits != box.Text) { box.Text = digits; box.CaretIndex = digits.Length; }
            ok.IsEnabled = digits.Length == PinLength;
            error.IsVisible = false;
        };
        ok.Click += (_, _) =>
        {
            if ((box.Text ?? "").Length != PinLength) { error.Text = LocalText.Get("Please enter an 8-digit PIN code."); error.IsVisible = true; return; }
            dialog.Tag = box.Text; dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(cancel); buttons.Children.Add(ok);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children = { hint, new TextBlock { Text = LocalText.Get("PIN code"), FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.DialogText }, box, error, buttons },
        };
        dialog.Opened += (_, _) => box.Focus();
        return dialog;
    }

    /// <summary>While the bound printer is awaited: "Please authorize on the device screen to continue binding" / "Waiting for device
    /// authorization..." and "Exit authorizing" (2.4.1).</summary>
    internal static Window Waiting(Action exit)
    {
        var dialog = Dialog(LocalText.Get("Bind with PIN code"), "SnapmakerBindWaiting", 420);
        var leave = Button(LocalText.Get("Exit authorizing"), "SnapmakerBindExit");
        leave.Click += (_, _) => { exit(); dialog.Close(); };
        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(leave);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = LocalText.Get("Please authorize on the device screen to continue binding"), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText },
                new TextBlock { Text = LocalText.Get("Waiting for device authorization..."), Foreground = ShellStyles.MutedInk, Name = "SnapmakerBindWaitingText" },
                new ProgressBar { IsIndeterminate = true, Height = 4 },
                buttons,
            },
        };
        return dialog;
    }

    /// <summary>The account window: avatar, nickname, account, region; the bound printers with Unbind; Sign out and Close.</summary>
    internal static Window Account(SnapmakerAccount account, IReadOnlyList<SnapmakerCloudDevice> devices, bool listed, OnlineImages? images,
        Func<SnapmakerCloudDevice, Task> unbind, Func<Task> signOut)
    {
        var dialog = Dialog(LocalText.Get("Snapmaker account"), "SnapmakerAccountDialog", 460);
        var avatar = new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(24), ClipToBounds = true, Background = ShellStyles.AccentSoft,
            Child = new TextBlock { Text = account.DisplayName.Length > 0 ? account.DisplayName[..1].ToUpper(CultureInfo.CurrentCulture) : "S", FontSize = 22,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = ShellStyles.Accent } };
        if (images is not null && Uri.TryCreate(account.Icon, UriKind.Absolute, out var icon) && icon.Scheme == Uri.UriSchemeHttps)
            _ = LoadAvatarAsync(images, icon, avatar);
        var who = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, Spacing = 2,
            Children =
            {
                new TextBlock { Text = account.DisplayName, FontSize = 15, FontWeight = FontWeight.SemiBold, Name = "SnapmakerAccountName", Foreground = ShellStyles.DialogText },
                new TextBlock { Text = account.Account, Foreground = ShellStyles.MutedInk, IsVisible = account.Account.Length > 0 && account.Account != account.DisplayName },
                new TextBlock { Text = LocalText.Get("Region") + ": " + LocalText.Get(account.Region == SnapmakerRegion.China ? "Chinese Mainland" : "Other regions"), Foreground = ShellStyles.MutedInk, FontSize = 11 },
            },
        };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { avatar, who } };
        var list = new StackPanel { Name = "SnapmakerAccountDevices", Spacing = 4 };
        if (devices.Count == 0)
            list.Children.Add(new TextBlock { Text = LocalText.Get(listed ? "No printer is bound to this account." : "The bound printers could not be read."), Foreground = ShellStyles.MutedInk });
        foreach (var d in devices)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8, Name = "SnapmakerAccountDevice_" + d.DeviceId };
            row.Children.Add(new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Fill = d.Online == true ? DeviceVisuals.GreenText : ThemePalette.Brush("#C4C8C8") });
            var texts = new StackPanel { Children =
            {
                new TextBlock { Text = d.DisplayName, Foreground = ShellStyles.DialogText },
                new TextBlock { Text = CloudDetail(d), Foreground = ShellStyles.MutedInk, FontSize = 11 },
            } };
            Grid.SetColumn(texts, 1); row.Children.Add(texts);
            var unbindButton = Button(LocalText.Get("Unbind"), "SnapmakerUnbind_" + d.DeviceId);
            unbindButton.VerticalAlignment = VerticalAlignment.Center;
            unbindButton.Click += async (_, _) => { unbindButton.IsEnabled = false; await unbind(d); };
            Grid.SetColumn(unbindButton, 2); row.Children.Add(unbindButton);
            list.Children.Add(row);
        }
        var signOutButton = Button(LocalText.Get("Sign out"), "SnapmakerSignOut");
        var close = Button(LocalText.Get("Close"), "SnapmakerAccountClose", primary: true);
        signOutButton.Click += async (_, _) => { signOutButton.IsEnabled = false; await signOut(); dialog.Close(); };
        close.Click += (_, _) => dialog.Close();
        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(signOutButton); buttons.Children.Add(close);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 14,
            Children =
            {
                head,
                new TextBlock { Text = LocalText.Get("Bound printers"), FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.DialogText },
                new ScrollViewer { Content = list, MaxHeight = 260 },
                buttons,
            },
        };
        return dialog;
    }

    private static async Task LoadAvatarAsync(OnlineImages images, Uri icon, Border avatar)
    {
        try
        {
            if (await images.GetAsync(icon.AbsoluteUri, 96) is { } picture)
                avatar.Child = new Image { Source = picture, Stretch = Stretch.UniformToFill, Width = 48, Height = 48 };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { }
    }

    /// <summary>"Cloud · SN …last 6 · ip".</summary>
    internal static string CloudDetail(SnapmakerCloudDevice d)
    {
        var parts = new List<string> { LocalText.Get("Cloud") };
        if (d.Sn.Length > 0) parts.Add("SN " + (d.Sn.Length > 6 ? "…" + d.Sn[^6..] : d.Sn));
        if (d.Ip.Length > 0) parts.Add(d.Ip);
        return string.Join(" · ", parts);
    }
}
