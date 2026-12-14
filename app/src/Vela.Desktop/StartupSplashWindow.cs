using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>Orca's startup splash (480 x 480): shown at once while the first session starts its Worker; the main window opens after it.
/// Closing it during startup quits the program (the normal shutdown releases the Worker).</summary>
internal sealed class StartupSplashWindow : Window
{
    internal const string StartingText = "Starting the slicing engine";
    private const double Size = 480;
    private readonly TextBlock action;
    private bool finished;

    public event Action? ClosedByUser;
    public string ActionText => action.Text ?? "";

    public StartupSplashWindow() : this(ProductRelease.Current) { }

    /// <summary>The product version this build carries (ADR-061), without the "+commit" of a development build.</summary>
    internal static string BuildVersion =>
        (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(StartupSplashWindow).Assembly)
            ?.InformationalVersion ?? "").Split('+')[0];

    /// <summary>Version and stage lines: from release.json; a development build (no release.json) shows the version it was built with
    /// (owner 12-12: "启动页也加上版本号"), never a "Development build" tag (owner 12-10). A release version has no stage line.</summary>
    internal static (string Version, string? Stage) Labels(ProductRelease? release)
    {
        if (release is null) return (BuildVersion.Length > 0 ? "V" + BuildVersion : "", null);
        var stage = release.Version.Contains("-alpha.", StringComparison.Ordinal) ? LocalText.Get("Alpha version")
            : release.Version.Contains("-beta.", StringComparison.Ordinal) ? LocalText.Get("Beta version") : null;
        return ("V" + release.Version, stage);
    }

    internal StartupSplashWindow(ProductRelease? release)
    {
        var (versionText, stageText) = Labels(release);
        Name = "StartupSplash"; Title = ProductBrand.DisplayName; Icon = DialogIcon.AppIcon();
        Classes.Add(ShellStyles.OwnLook);   // Orca's splash, not a dialog
        Width = Size; Height = Size; CanResize = false;
        SystemDecorations = SystemDecorations.None;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brushes.White; FontFamily = ShellStyles.SourceFont;
        ShowActivated = Environment.GetEnvironmentVariable(DesktopUiHost.NoActivateVariable) != "1";
        var canvas = new Canvas { Width = Size, Height = Size };
        var icon = new Avalonia.Svg.Skia.Svg(new Uri("avares://Vela.Desktop/"))
        { Path = DialogIcon.AppIconSvg, Width = 140, Height = 140 };
        Canvas.SetLeft(icon, 170); Canvas.SetTop(icon, 80);
        canvas.Children.Add(icon);
        // Brand and version tag centred as a group.
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
        brand.Children.Add(new TextBlock { Text = ProductBrand.DisplayName, FontSize = 32, Foreground = new SolidColorBrush(Color.FromRgb(23, 23, 23)) });
        brand.Children.Add(new TextBlock { Name = "StartupSplashVersion", Text = versionText, IsVisible = versionText.Length > 0, FontSize = 21, Margin = new Thickness(0, 10, 0, 0),
            MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis,   // a long development version stays inside the 480 width
            Foreground = new SolidColorBrush(Color.FromRgb(143, 143, 143)) });
        var group = new Panel { Width = Size, Children = { brand } };
        Canvas.SetTop(group, 241);
        canvas.Children.Add(group);
        var beta = new TextBlock { Name = "StartupSplashStage", Text = stageText ?? "", IsVisible = stageText is not null, FontSize = 21, Width = Size, TextAlignment = TextAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(143, 143, 143)) };
        Canvas.SetTop(beta, 279);
        canvas.Children.Add(beta);
        action = new TextBlock { Name = "StartupSplashAction", Text = LocalText.Get(StartingText), FontSize = 17, Width = Size,
            TextAlignment = TextAlignment.Center, Foreground = Brush.Parse("#6B6A6A") };
        Canvas.SetTop(action, Size * 0.85);
        canvas.Children.Add(action);
        Content = canvas;
    }

    /// <summary>Startup ended: close without quitting.</summary>
    public void Finish()
    {
        finished = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!finished) { finished = true; ClosedByUser?.Invoke(); }
    }

    /// <summary>Shows <paramref name="splash"/> while <paramref name="start"/> runs, then closes it.</summary>
    /// <summary>Raised as a startup splash is shown (tests observe the App's own startup through it).</summary>
    internal static event Action<StartupSplashWindow>? Showing;

    internal static async Task<KernelResult> RunAsync(StartupSplashWindow splash, Func<Task<KernelResult>> start)
    {
        splash.Show();
        Showing?.Invoke(splash);
        try { return await start(); }
        finally { if (splash.IsVisible) splash.Finish(); }
    }
}
