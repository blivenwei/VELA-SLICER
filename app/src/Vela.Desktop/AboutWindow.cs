using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.Tco.Safety;
namespace Vela.Desktop;

/// <summary>"About" with the AGPL §5(d) Appropriate Legal Notices (owner 12-08): product name and version, the project's copyright,
/// the free-software / no-warranty statement, the projects this software is based on with their licences, and links to the licence
/// and the source code. The release components (release.json written by scripts/package-internal.ps1 or, in the public packages, by
/// packaging/build-packages.ps1) and the identity the running
/// engine reported are not shown; "Copy diagnostics" puts them on the clipboard (<see cref="Summary"/>). The logo is the app's own icon
/// (<see cref="DialogIcon.AppIconSvg"/>), never the Snapmaker logo (trademark).</summary>
internal sealed class AboutWindow : Window
{
    public const string ProductName = ProductBrand.DisplayName;
    internal const string CopyrightLine = "Copyright © 2026 Vela Slicer.NET contributors";
    internal const string WarrantyText = "This program is free software under the GNU AGPL v3.0 and comes with ABSOLUTELY NO WARRANTY.";
    internal const string BasedOnText = "Based on these projects:";
    internal const string LicenseLinkText = "View license (GNU AGPL v3.0)";
    internal const string SourceLinkText = "Get the source code";
    internal const string CopyDiagnosticsText = "Copy diagnostics";
    internal const string AgplUrl = "https://www.gnu.org/licenses/agpl-3.0.html";

    /// <summary>The projects this software derives from, with their licences (all AGPL-3.0).</summary>
    internal static readonly IReadOnlyList<(string Name, string License, string Url)> Credits = Array.AsReadOnly(new[]
    {
        ("OrcaSlicer", "AGPL-3.0", "https://github.com/OrcaSlicer/OrcaSlicer"),
        ("Bambu Studio", "AGPL-3.0", "https://github.com/bambulab/BambuStudio"),
        ("PrusaSlicer", "AGPL-3.0", "https://github.com/prusa3d/PrusaSlicer"),
        ("Slic3r", "AGPL-3.0", "https://github.com/slic3r/Slic3r"),
        ("Snapmaker Orca", "AGPL-3.0", "https://github.com/Snapmaker/OrcaSlicer"),
    });

    internal string Summary { get; }
    internal TextBlock VersionText { get; }
    /// <summary>True when the running engine's core manifest differs from the packaged record (the copy button turns red).</summary>
    internal bool EngineMismatch { get; }

    internal const string CheckUpdatesText = "Check for updates";
    internal const string CheckingText = "Checking for updates...";
    internal const string LatestText = "You have the latest version (%1%).";
    internal const string NewerText = "Version %1% is available.";
    internal const string CheckFailedText = "Could not check for updates. %1%";
    internal const string ReleasePageText = "Open release page";

    /// <summary>"Check for updates" (D-PKG-003 5): shown when <paramref name="checkForUpdates"/> is given (the app gives
    /// <see cref="Updates.UpdateCoordinator.CheckManuallyAsync"/>).</summary>
    public AboutWindow(ProductRelease? release, TcoDiagnosticIdentity engine, SliceCoreIdentity? sliceCore = null)
        : this(release, engine, sliceCore, null) { }

    internal AboutWindow(ProductRelease? release, TcoDiagnosticIdentity engine, SliceCoreIdentity? sliceCore, Func<Window, Task<Updates.CheckResult>>? checkForUpdates)
    {
        Name = "AboutWindow"; Width = 560; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = 13;
        Title = Format(LocalText.Get("About %s"), ProductName);
        var version = release?.Version ?? "dev " + ProductRelease.AssemblyVersion;
        VersionText = new TextBlock { Name = "AboutVersion", Text = version, FontSize = 15 };

        var rows = new List<(string Label, string Value)>();
        if (release is not null)
        {
            // Internal packages carry the libslic3r components; the public packages the SliceCore engine commit (owner 12-14).
            if (release.CSharpCommit is { } app) rows.Add(("C#", app));
            if (release.EngineCommit is { } engineCommit) rows.Add(("engine", engineCommit));
            if (release.HasNativeComponents)
            {
                rows.Add(("orca-core", release.Core + "  (native " + Short(release.NativeCommit ?? "") + ")"));
                rows.Add(("", "manifest " + release.CoreManifestSha256));
                rows.Add(("orca-deps", release.Deps ?? ""));
                rows.Add(("", "manifest " + release.DepsManifestSha256));
                rows.Add(("orca-resources", release.Resources ?? ""));
                rows.Add(("", "manifest " + release.ResourcesManifestSha256));
            }
            rows.Add(("packaged_utc", release.PackagedUtc));
        }
        else rows.Add(("C#", ProductRelease.AssemblyVersion));
        // What the running engine actually reported (may differ from the record only if tampered).
        rows.Add(("hello", "core manifest " + (engine.CoreManifestSha256 ?? "-")));
        rows.Add(("", "bridge " + (engine.BridgeSha256 ?? "-")));
        if (sliceCore is not null) rows.Add(("SliceCore", sliceCore.ToString()));
        EngineMismatch = release?.CoreManifestSha256 is { } recorded && engine.CoreManifestSha256 is { } running
            && !string.Equals(running, recorded, StringComparison.OrdinalIgnoreCase);
        Summary = string.Join(Environment.NewLine, new[] { ProductName + " " + version }
            .Concat(rows.Select(r => (r.Label.Length == 0 ? "  " : r.Label + " ") + r.Value)));

        var muted = ShellStyles.MutedInk;
        var logo = new Avalonia.Svg.Skia.Svg(new Uri("avares://Vela.Desktop/")) { Name = "AboutLogo", Path = DialogIcon.AppIconSvg, Width = 56, Height = 56,
            VerticalAlignment = VerticalAlignment.Center };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children =
        {
            logo,
            new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children =
            {
                new TextBlock { Name = "AboutProductName", Text = ProductName, FontSize = 22, FontWeight = FontWeight.SemiBold },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
                    { new TextBlock { Text = LocalText.Get("Version:"), FontSize = 15 }, VersionText } },
            } },
        } };
        var legal = new StackPanel { Spacing = 4, Children =
        {
            new SelectableTextBlock { Name = "AboutCopyright", Text = CopyrightLine },
            new TextBlock { Name = "AboutWarranty", Text = LocalText.Get(WarrantyText), TextWrapping = TextWrapping.Wrap },
        } };
        var credits = new StackPanel { Name = "AboutCredits", Spacing = 2 };
        credits.Children.Add(new TextBlock { Text = LocalText.Get(BasedOnText), Foreground = muted, Margin = new Thickness(0, 0, 0, 2) });
        foreach (var (name, license, url) in Credits)
            credits.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
            {
                Link("AboutCredit:" + name, name, url),
                new TextBlock { Text = "(" + license + ")", Foreground = muted, VerticalAlignment = VerticalAlignment.Center },
            } });
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, Children =
        {
            Link("AboutLicense", LocalText.Get(LicenseLinkText), LicenseTarget()),
            Link("AboutSource", LocalText.Get(SourceLinkText), ProductBrand.SourceCodeUrl),
        } };

        var copy = new Button { Name = "AboutCopy", Content = LocalText.Get(CopyDiagnosticsText) };
        // An engine that differs from the packaged record is never hidden: the copy button is red (no extra wording).
        if (EngineMismatch) copy.Foreground = ThemePalette.Brush("#D93025");
        copy.Click += async (_, _) => { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(Summary); };
        var close = new Button { Name = "AboutClose", Content = LocalText.Get("Close") };
        close.Click += (_, _) => Close();

        var panel = new StackPanel { Margin = new Thickness(24, 20), Spacing = 16, Children = { heading, legal, credits, links } };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { copy, close } };
        if (checkForUpdates is not null)
        {
            UpdateStatus = new TextBlock { Name = "AboutUpdateStatus", TextWrapping = TextWrapping.Wrap, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
            var page = Link("AboutReleasePage", LocalText.Get(ReleasePageText), Updates.UpdateEndpoints.Current.ReleasesPage);
            page.IsVisible = false;
            var check = new Button { Name = "AboutCheckUpdates", Content = LocalText.Get(CheckUpdatesText) };
            check.Click += (_, _) => _ = StartUpdateCheck();
            startCheck = async () =>
            {
                if (!check.IsEnabled) return;
                check.IsEnabled = false; page.IsVisible = false;
                UpdateStatus.Text = LocalText.Get(CheckingText); UpdateStatus.IsVisible = true;
                try
                {
                    var result = await checkForUpdates(this);
                    UpdateStatus.Text = DescribeCheck(result);
                    page.IsVisible = result.Kind == Updates.CheckKind.Failed;
                }
                finally { check.IsEnabled = true; }
            };
            actions.Children.Insert(0, check);
            panel.Children.Add(new StackPanel { Spacing = 6, Children = { UpdateStatus, page } });
        }
        panel.Children.Add(actions);
        Content = panel;
    }

    internal TextBlock? UpdateStatus { get; }
    private readonly Func<Task>? startCheck;

    /// <summary>Runs "Check for updates" as its button does (the menu item opens this window and starts it).</summary>
    internal Task StartUpdateCheck() => startCheck?.Invoke() ?? Task.CompletedTask;

    internal static string DescribeCheck(Updates.CheckResult result)
    {
        string F(string template, string value) => LocalText.Get(template).Replace("%1%", value, StringComparison.Ordinal);
        return result.Kind switch
        {
            Updates.CheckKind.Available or Updates.CheckKind.Skipped => F(NewerText, result.Release!.Version.ToString()),
            Updates.CheckKind.Failed => F(CheckFailedText, Plugins.PluginManagerWindow.ProblemText(result.Problem, result.Status, result.RetryAfter)),
            _ => F(LatestText, Updates.AppUpdateService.Current.CurrentVersion.ToString()),
        };
    }

    /// <summary>The licence: the LICENSE file shipped beside the program (or in the folder above it), else the AGPL text online.</summary>
    internal static string LicenseTarget()
    {
        var folder = AppContext.BaseDirectory;
        foreach (var dir in new[] { folder, Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            foreach (var name in new[] { "LICENSE", "LICENSE.txt" })
                if (Path.Combine(dir, name) is var path && File.Exists(path)) return path;
        }
        return AgplUrl;
    }

    private static Button Link(string name, string text, string target)
    {
        var link = new Button
        {
            Name = name, Content = new TextBlock { Text = text, TextDecorations = ShellStyles.Underline(), Foreground = ShellStyles.AccentText },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), MinWidth = 0,
            HorizontalContentAlignment = HorizontalAlignment.Left, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        ToolTip.SetTip(link, target);
        link.Click += (_, _) => Open(target);
        return link;
    }

    private static void Open(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("about", "open " + target + ": " + ex.Message); }
    }

    private static string Short(string commit) => commit.Length > 10 ? commit[..10] : commit;

    // Catalog strings keep the native printf placeholder.
    private static string Format(string template, string value) => template.Replace("%s", value, StringComparison.Ordinal);
}
