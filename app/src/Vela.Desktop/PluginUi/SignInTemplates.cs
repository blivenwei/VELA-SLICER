using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using Vela.Application.OnlineModels;
using Vela.Contracts;
using Vela.Desktop.Plugins;
using Vela.Desktop.Web;

namespace Vela.Desktop.PluginUi;

/// <summary>
/// One web sign-in (ctx.ui.sign_in_web): snapshots of the sign-in page taken on the UI thread (address, cookies of the declared
/// sites, the page text when the address contains read_body_when, at most 60 reads) are judged one at a time by the plugin's
/// judge on a background thread; the cookies it deletes are deleted on the UI thread.
/// </summary>
internal sealed class WebSignIn
{
    internal const int MaxBodyReads = 60;
    private readonly UiSession session;
    private readonly string callback;
    private int bodyReads;

    internal WebSignIn(UiSession session, JsonObject options, string callback)
    {
        this.session = session; this.callback = callback;
        Title = session.Translate((string?)options["title"] ?? "");
        Start = (string?)options["start"] ?? "";
        CookieSites = (options["cookie_sites"] as JsonArray ?? []).Select(s => (string?)s ?? "").Where(s => s.Length > 0).ToArray();
        ReadBodyWhen = (string?)options["read_body_when"] ?? "";
        Silent = options["silent"] is JsonValue silent && silent.TryGetValue<bool>(out var on) && on;
    }

    internal bool Silent { get; }

    internal string Title { get; }
    internal string Start { get; }
    internal IReadOnlyList<string> CookieSites { get; }
    internal string ReadBodyWhen { get; }
    internal UiSession Session => session;

    internal bool TakeBodyRead(string address)
    {
        if (ReadBodyWhen.Length == 0 || !address.Contains(ReadBodyWhen, StringComparison.Ordinal) || bodyReads >= MaxBodyReads) return false;
        bodyReads++;
        return true;
    }

    /// <summary>Runs the judge on a background thread (the call that opened the window waits without the interpreter lock).</summary>
    internal async Task<(string? Token, IReadOnlyList<string> Delete)> JudgeAsync(JsonObject snapshot)
    {
        var args = new JsonObject { ["kind"] = "judge", ["snapshot"] = snapshot }.ToJsonString();
        var answer = await Task.Run(() => PluginPython.Call("callback", callback, args)).ConfigureAwait(true);
        if (!answer.Ok)
        {
            if (answer.Code != ErrorCode.Cancelled)
                session.Instance.Entry.Log.Error(Plugins.PluginLog.L("The sign-in check failed (code {0}).", (int)answer.Code), answer.Detail + (answer.Trace.Length > 0 ? "\n" + answer.Trace.TrimEnd() : ""));
            return (null, []);
        }
        var token = answer.Value.ValueKind == JsonValueKind.Object && answer.Value.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var delete = answer.Value.ValueKind == JsonValueKind.Object && answer.Value.TryGetProperty("delete", out var d) && d.ValueKind == JsonValueKind.Array
            ? d.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray() : [];
        return (string.IsNullOrWhiteSpace(token) ? null : token.Trim(), delete);
    }
}

internal static class SignInTemplates
{
    /// <summary>Test seam: drives a web sign-in instead of its window (headless tests have no WebView2).</summary>
    internal static Func<WebSignIn, CancellationToken, Task<string?>>? WebDriver { get; set; }

    internal static async Task<string?> WebAsync(UiSession session, JsonObject options, string callback, CancellationToken ct)
    {
        var signIn = new WebSignIn(session, options, callback);
        if (!Uri.TryCreate(signIn.Start, UriKind.Absolute, out var start) || start.Scheme != Uri.UriSchemeHttps)
        {
            session.Instance.Entry.Log.Error(Plugins.PluginLog.L("The sign-in page must be an https address."), "sign_in_web: start must be an https address.");
            return null;
        }
        if (WebDriver is { } driver) return await driver(signIn, ct);
        // After the user's own sign-out the sign-in site's cookies go too, or the site would sign the same account in again without
        // asking (owner 12-11); a silent renew does nothing then.
        var source = PluginSourceContext.For(session.Instance, session.UserData);
        var forget = source.SignedOutByUser;
        if (forget && signIn.Silent) return null;
        var window = new WebSignInWindow(signIn, start, SignInProfile(session), forget ? SignInSites(start, signIn.CookieSites) : []);
        if (signIn.Silent) return await Web.OffscreenSignIn.RunAsync(window, () => window.Token, Web.OffscreenSignIn.SilentSignIn, ct);
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(window.Close));
        if (session.Window.Owner is Window owner) await window.ShowDialog(owner);
        else
        {
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            window.Show();
            await closed.Task;
        }
        return ct.IsCancellationRequested ? null : window.Token;
    }

    /// <summary>The sign-in page's site (its last two host labels, e.g. snapmaker.com for id.snapmaker.com) and the plugin's cookie sites.</summary>
    internal static IReadOnlyList<string> SignInSites(Uri start, IEnumerable<string> cookieSites)
    {
        static string? Site(string address) => Uri.TryCreate(address, UriKind.Absolute, out var u) ? string.Join('.', u.Host.Split('.').TakeLast(2)) : null;
        return new[] { Site(start.AbsoluteUri) }.Concat(cookieSites.Select(Site)).OfType<string>().Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string SignInProfile(UiSession session) => session.Component.Profile == "own"
        ? Path.Combine(session.PluginDataDirectory, "WebView2")
        : Path.Combine(session.UserData, "WebView2");

    internal static async Task<string?> FormAsync(UiSession session, JsonObject options, string callback, CancellationToken ct)
    {
        if (options["silent"] is JsonValue silent && silent.TryGetValue<bool>(out var on) && on) return null;
        var form = new SignInFormWindow(session, options, callback);
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(form.Close));
        DialogChrome.Apply(form);
        if (session.Window.Owner is Window owner) await form.ShowDialog(owner);
        else
        {
            var closed = new TaskCompletionSource();
            form.Closed += (_, _) => closed.TrySetResult();
            form.Show();
            await closed.Task;
        }
        return ct.IsCancellationRequested ? null : form.Token;
    }

    internal static async Task<bool> ConfirmAsync(TopLevel? owner, string text, string yes, CancellationToken ct)
    {
        var result = false;
        var window = new Window { Title = LocalText.Get("Plugins"), Name = "PluginConfirmDialog", Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = ShellStyles.Surface };
        var ok = new Button { Content = yes.Length > 0 ? yes : LocalText.Get("OK"), IsDefault = true, Name = "PluginConfirmYes" };
        var cancel = new Button { Content = LocalText.Get("Cancel"), IsCancel = true, Name = "PluginConfirmNo" };
        ok.Click += (_, _) => { result = true; window.Close(); };
        cancel.Click += (_, _) => window.Close();
        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        window.Content = new StackPanel { Margin = new Thickness(20), Spacing = 14, Children =
        {
            new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText }, buttons,
        } };
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(window.Close));
        DialogChrome.Apply(window);
        if (owner is Window w) await window.ShowDialog(w);
        else
        {
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            window.Show();
            await closed.Task;
        }
        return result && !ct.IsCancellationRequested;
    }
}

/// <summary>
/// The web sign-in window (560 × 760, centred, a load failure shown as text, closing gives up): a snapshot every 0.5 s and at
/// every navigation goes to the plugin's judge; a token closes the window.
/// </summary>
internal sealed class WebSignInWindow : Window
{
    private readonly WebSignIn signIn;
    private readonly WebView2Host browser;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Queue<string> addresses = new();
    private bool judging;

    internal WebSignInWindow(WebSignIn signIn, Uri start, string profileFolder, IReadOnlyList<string> forgetSites)
    {
        this.signIn = signIn;
        Title = signIn.Title;
        Name = "PluginWebSignIn";
        Width = 560; Height = 760; CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        browser = new WebView2Host(profileFolder);
        var message = new TextBlock { Name = "PluginSignInMessage", IsVisible = false, Margin = new Thickness(24), TextWrapping = TextWrapping.Wrap };
        Content = new Grid { Children = { browser, message } };
        browser.Failed += reason => { message.Text = reason; message.IsVisible = true; browser.IsVisible = false; };
        browser.Ready += core =>
        {
            core.Settings.AreDevToolsEnabled = false;
            core.NavigationStarting += (_, e) => Address(e.Uri);
            core.SourceChanged += (_, _) => Address(core.Source);
            if (forgetSites.Count > 0) _ = ForgetThenOpenAsync(core, start, forgetSites);
        };
        timer.Tick += async (_, _) => await PollAsync(null);
        timer.Start();
        Closed += (_, _) => timer.Stop();
        if (forgetSites.Count == 0) browser.Navigate(start);
    }

    /// <summary>Deletes the cookies of <paramref name="sites"/> (and their subdomains) in this profile, then opens the sign-in page.</summary>
    private static async Task ForgetThenOpenAsync(CoreWebView2 core, Uri start, IReadOnlyList<string> sites)
    {
        try
        {
            foreach (var cookie in await core.CookieManager.GetCookiesAsync(""))
            {
                var domain = cookie.Domain.TrimStart('.');
                if (sites.Any(site => domain.Equals(site, StringComparison.OrdinalIgnoreCase) || domain.EndsWith("." + site, StringComparison.OrdinalIgnoreCase)))
                    core.CookieManager.DeleteCookie(cookie);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException) { }
        core.Navigate(start.AbsoluteUri);
    }

    internal string? Token { get; private set; }

    private void Address(string? address)
    {
        if (string.IsNullOrEmpty(address) || Token is not null) return;
        addresses.Enqueue(address);
        _ = PollAsync(null);
    }

    private async Task PollAsync(object? _)
    {
        if (Token is not null || judging || browser.Core is not { } core) return;
        judging = true;
        try
        {
            // Addresses seen at navigations first (a token in an address may be gone by the next tick), then the page as it is.
            var snapshot = addresses.Count > 0 ? new JsonObject { ["address"] = addresses.Dequeue(), ["cookies"] = new JsonArray(), ["body"] = null } : await TakeAsync(core);
            var (token, delete) = await signIn.JudgeAsync(snapshot);
            foreach (var id in delete) if (cookies.TryGetValue(id, out var cookie)) core.CookieManager.DeleteCookie(cookie);
            if (token is not null && Token is null) { Token = token; timer.Stop(); Dispatcher.UIThread.Post(Close); }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or JsonException or ArgumentException) { }
        finally { judging = false; }
        if (addresses.Count > 0 && Token is null) _ = PollAsync(null);
    }

    private readonly Dictionary<string, CoreWebView2Cookie> cookies = new(StringComparer.Ordinal);

    private async Task<JsonObject> TakeAsync(CoreWebView2 core)
    {
        cookies.Clear();
        var list = new JsonArray();
        var n = 0;
        foreach (var site in signIn.CookieSites)
            foreach (var cookie in await core.CookieManager.GetCookiesAsync(site))
            {
                var id = "c" + (++n).ToString(CultureInfo.InvariantCulture);
                cookies[id] = cookie;
                list.Add(new JsonObject { ["id"] = id, ["name"] = cookie.Name, ["value"] = cookie.Value, ["domain"] = cookie.Domain, ["path"] = cookie.Path, ["site"] = site });
            }
        var address = core.Source ?? "";
        string? body = null;
        if (signIn.TakeBodyRead(address))
        {
            var raw = await core.ExecuteScriptAsync("document.body ? document.body.innerText : ''");
            body = JsonSerializer.Deserialize<string>(raw);
        }
        return new JsonObject { ["address"] = address, ["cookies"] = list, ["body"] = body };
    }
}

/// <summary>
/// The sign-in form template (ctx.ui.sign_in_form): the plugin's fields, "Remember me", an error line and a busy state while the
/// plugin's submit runs on a background thread. Closing gives up.
/// </summary>
internal sealed class SignInFormWindow : Window
{
    private readonly UiSession session;
    private readonly string callback;
    private readonly List<(string Name, TextBox Box)> fields = [];
    private readonly CheckBox? remember;
    private readonly TextBlock error = new() { Name = "PluginSignInError", Foreground = PluginStyles.ErrorInk, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ProgressBar busy = new() { IsIndeterminate = true, Height = 4, MinHeight = 4, IsVisible = false, Name = "PluginSignInBusy" };
    private readonly Button submit;

    internal SignInFormWindow(UiSession session, JsonObject options, string callback)
    {
        this.session = session; this.callback = callback;
        Title = session.Translate((string?)options["title"] ?? "");
        Name = "PluginSignInForm";
        Width = 420; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = ShellStyles.SmallFontSize; Background = ShellStyles.Surface;
        var panel = new StackPanel { Margin = new Thickness(24, 20), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = Title, FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink, Margin = new Thickness(0, 0, 0, 6) });
        foreach (var f in (options["fields"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = (string?)f["name"] ?? "";
            if (name.Length == 0) continue;
            var type = (string?)f["type"] ?? "text";
            var label = session.Translate((string?)f["label"] ?? name);
            var box = new TextBox { Name = "PluginSignInField:" + name, Watermark = session.Translate((string?)f["placeholder"] ?? ""), PasswordChar = type == "password" ? '•' : default };
            panel.Children.Add(new TextBlock { Text = label, Foreground = ShellStyles.MutedInk });
            panel.Children.Add(box);
            fields.Add((name, box));
        }
        if (options["remember"]?.GetValueKind() == JsonValueKind.True)
        {
            remember = new CheckBox { Name = "PluginSignInRemember", Content = LocalText.Get("Remember me"), IsChecked = true };
            panel.Children.Add(remember);
        }
        panel.Children.Add(error);
        panel.Children.Add(busy);
        submit = new Button { Name = "PluginSignInSubmit", Content = LocalText.Get("Sign in"), IsDefault = true };
        var cancel = new Button { Name = "PluginSignInCancel", Content = LocalText.Get("Cancel"), IsCancel = true };
        submit.Click += async (_, _) => await SubmitAsync();
        cancel.Click += (_, _) => Close();
        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(submit); buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
        Opened += (_, _) => fields.FirstOrDefault().Box?.Focus();
    }

    internal string? Token { get; private set; }
    internal string Error => error.IsVisible ? error.Text ?? "" : "";

    internal async Task SubmitAsync()
    {
        if (!submit.IsEnabled) return;
        submit.IsEnabled = false; busy.IsVisible = true; error.IsVisible = false;
        foreach (var (_, box) in fields) box.IsEnabled = false;
        try
        {
            var values = new JsonObject();
            foreach (var (name, box) in fields) values[name] = box.Text ?? "";
            if (remember is not null) values["remember"] = remember.IsChecked == true;
            var args = new JsonObject { ["kind"] = "submit", ["values"] = values }.ToJsonString();
            var answer = await Task.Run(() => PluginPython.Call("callback", callback, args));
            string? token = null;
            if (answer.Ok && answer.Value.ValueKind == JsonValueKind.Object && answer.Value.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String) token = t.GetString();
            if (answer.Ok && !string.IsNullOrWhiteSpace(token)) { Token = token.Trim(); Close(); return; }
            if (!answer.Ok && answer.Code == ErrorCode.Cancelled) { Close(); return; }
            if (!answer.Ok) session.Instance.Entry.Log.Warning(Plugins.PluginLog.L("The sign-in form failed (code {0}).", (int)answer.Code), answer.Detail);
            error.Text = answer.Ok ? LocalText.Get("Sign-in failed.") : Describe(answer);
            error.IsVisible = true;
        }
        finally
        {
            submit.IsEnabled = true; busy.IsVisible = false;
            foreach (var (_, box) in fields) box.IsEnabled = true;
        }
    }

    private string Describe(PythonAnswer answer)
    {
        if (answer.Detail.StartsWith('@') && answer.Detail.Length > 1 && !answer.Detail.Contains(' ', StringComparison.Ordinal)) return session.Translate(answer.Detail);
        var reason = OnlineModelHelpers.ReasonOf(answer.Detail) ?? ((int)answer.Code).ToString(CultureInfo.InvariantCulture);
        return string.Format(CultureInfo.CurrentCulture, LocalText.Get("Sign-in failed ({0})."), reason switch
        {
            OnlineModelHelpers.TimeoutReason => LocalText.Get("timed out"),
            OnlineModelHelpers.NetworkReason => LocalText.Get("network"),
            _ => reason,
        });
    }

    internal TextBox? Field(string name) => fields.FirstOrDefault(f => f.Name == name).Box;
}
