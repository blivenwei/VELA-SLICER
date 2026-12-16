using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;

namespace Vela.Desktop.Web;

/// <summary>
/// Edge WebView2 inside the Avalonia tree: a child HWND from <see cref="NativeControlHost"/> with a
/// <see cref="CoreWebView2Controller"/> on it, resized with the control. Windows only; the native window always draws above
/// Avalonia content in its area. <see cref="Failed"/> carries the reason when the runtime is missing or start-up fails.
/// </summary>
internal sealed class WebView2Host : WebHost
{
    private readonly string userDataFolder;
    private IntPtr window;
    private CoreWebView2Controller? controller;
    private Uri? pending;
    private string? baseUserAgent;

    /// <summary>As Bambu's WebView the user agent says "dark" in dark mode, which the pages' globalapi.js ExecuteDarkMode polls to
    /// add their dark.css; the preferred colour scheme and the background follow.</summary>
    private void ApplyTheme()
    {
        if (controller?.CoreWebView2 is not { } wv || baseUserAgent is null) return;
        try
        {
            var dark = ThemePalette.Dark;
            wv.Settings.UserAgent = dark ? baseUserAgent + " dark" : baseUserAgent;
            wv.Profile.PreferredColorScheme = dark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
            controller.DefaultBackgroundColor = dark ? System.Drawing.Color.FromArgb(0x24, 0x24, 0x28) : System.Drawing.Color.White;
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or NotImplementedException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("web", "theme not applied: " + ex.Message);
        }
    }
    private Uri? last; // re-created when the control re-enters the tree (workspace tabs move the page): reopen where it was

    public WebView2Host(string userDataFolder) => this.userDataFolder = userDataFolder;

    internal const string MissingText = "Online models and sign-in need the Microsoft WebView2 component, which is not installed.";

    private WebView2Core? core;

    public override IWebCore? Core => core;

    public override void Navigate(Uri uri)
    {
        last = uri;
        if (controller?.CoreWebView2 is { } c) c.Navigate(uri.AbsoluteUri);
        else pending = uri;
    }

    /// <summary>The installed runtime's version, null without one (or with <see cref="WebView2Runtime.MissingTestVariable"/>).</summary>
    public static string? RuntimeVersion()
    {
        if (WebView2Runtime.SimulatedMissing || !OperatingSystem.IsWindows()) return null;
        try { return CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException) { return null; }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsWindows()) return base.CreateNativeControlCore(parent);
        window = CreateWindowExW(0, "Static", null, WsChild | WsVisible | WsClipChildren, 0, 0, 1, 1, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) { OnFailed("CreateWindowEx failed: " + Marshal.GetLastWin32Error()); return base.CreateNativeControlCore(parent); }
        _ = StartAsync(window);
        return new PlatformHandle(window, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        ThemePalette.Changed -= ApplyTheme;
        controller?.Close();
        controller = null;
        core = null;
        if (window != IntPtr.Zero && control.Handle == window) { DestroyWindow(window); window = IntPtr.Zero; }
        else base.DestroyNativeControlCore(control);
    }

    private TopLevel? scaledBy;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        scaledBy = TopLevel.GetTopLevel(this);
        if (scaledBy is not null) scaledBy.ScalingChanged += OnScalingChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (scaledBy is not null) scaledBy.ScalingChanged -= OnScalingChanged;
        scaledBy = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnScalingChanged(object? sender, EventArgs e) => Resize();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) Resize();
        else if (change.Property == IsVisibleProperty && controller is { } c) c.IsVisible = IsVisible;
    }

    private async Task StartAsync(IntPtr hwnd)
    {
        try
        {
            if (RuntimeVersion() is null)
            {
                // the page says what is missing in plain words; the app offers to install it (D-PKG-002)
                OnFailed(LocalText.Get(MissingText));
                WebView2Prompt.OfferForPage(this);
                return;
            }
            Directory.CreateDirectory(userDataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            var created = await environment.CreateCoreWebView2ControllerAsync(hwnd);
            if (window != hwnd) { created.Close(); return; } // the control left the tree while the browser started
            controller = created;
            controller.IsVisible = IsVisible;
            Resize();
            var c = controller.CoreWebView2;
            c.SourceChanged += (_, _) => { if (Uri.TryCreate(c.Source, UriKind.Absolute, out var at) && at.Scheme == Uri.UriSchemeHttps) last = at; };
            baseUserAgent = c.Settings.UserAgent;
            ApplyTheme();
            ThemePalette.Changed += ApplyTheme;
            core = new WebView2Core(c);
            OnReady(core);
            if ((pending ?? last) is { } uri) { pending = null; c.Navigate(uri.AbsoluteUri); }
        }
        catch (Exception ex) when (ex is COMException or WebView2RuntimeNotFoundException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            OnFailed(ex.Message);
        }
    }

    private void Resize()
    {
        if (controller is null) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        controller.Bounds = new System.Drawing.Rectangle(0, 0, Math.Max(1, (int)Math.Round(Bounds.Width * scale)), Math.Max(1, (int)Math.Round(Bounds.Height * scale)));
    }

    private const uint WsChild = 0x40000000, WsVisible = 0x10000000, WsClipChildren = 0x02000000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string? windowName, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr window);
}
