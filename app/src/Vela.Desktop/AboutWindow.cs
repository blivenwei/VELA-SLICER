using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.Tco.Safety;
namespace Vela.Desktop;

/// <summary>"About": product version, the four release components (release.json written by scripts/package-internal.ps1) and the
/// identity the running engine reported. Component names and hashes stay untranslated.</summary>
internal sealed class AboutWindow : Window
{
    public const string ProductName = ProductBrand.DisplayName;
    private static readonly FontFamily Mono = new("Consolas, Cascadia Mono, monospace");
    internal string Summary { get; }
    internal TextBlock VersionText { get; }

    public AboutWindow(ProductRelease? release, TcoDiagnosticIdentity engine, SliceCoreIdentity? sliceCore = null)
    {
        Name = "AboutWindow"; Width = 640; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = 12;
        Title = Format(LocalText.Get("About %s"), ProductName);
        var version = release?.Version ?? "dev " + ProductRelease.AssemblyVersion;
        VersionText = new TextBlock { Name = "AboutVersion", Text = version, FontSize = 15 };

        var rows = new List<(string Label, string Value)>();
        if (release is not null)
        {
            rows.Add(("C#", release.CSharpCommit));
            rows.Add(("orca-core", release.Core + "  (native " + Short(release.NativeCommit) + ")"));
            rows.Add(("", "manifest " + release.CoreManifestSha256));
            rows.Add(("orca-deps", release.Deps));
            rows.Add(("", "manifest " + release.DepsManifestSha256));
            rows.Add(("orca-resources", release.Resources));
            rows.Add(("", "manifest " + release.ResourcesManifestSha256));
            rows.Add(("packaged_utc", release.PackagedUtc));
        }
        else rows.Add(("C#", ProductRelease.AssemblyVersion));
        // What the running engine actually reported (may differ from the record only if tampered).
        rows.Add(("hello", "core manifest " + (engine.CoreManifestSha256 ?? "-")));
        rows.Add(("", "bridge " + (engine.BridgeSha256 ?? "-")));
        if (sliceCore is not null) rows.Add(("SliceCore", sliceCore.ToString()));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 3, ColumnSpacing = 14 };
        for (var i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = rows[i].Label, Foreground = ThemePalette.Brush("#6B6B6B") };
            var value = new SelectableTextBlock { Text = rows[i].Value, FontFamily = Mono, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(label, i); Grid.SetRow(value, i); Grid.SetColumn(value, 1);
            grid.Children.Add(label); grid.Children.Add(value);
        }

        var mismatch = release is not null && engine.CoreManifestSha256 is { } running
            && !string.Equals(running, release.CoreManifestSha256, StringComparison.OrdinalIgnoreCase);
        Summary = string.Join(Environment.NewLine, new[] { ProductName + " " + version }
            .Concat(rows.Select(r => (r.Label.Length == 0 ? "  " : r.Label + " ") + r.Value)));

        var copy = new Button { Name = "AboutCopy", Content = LocalText.Get("Copy to clipboard") };
        copy.Click += async (_, _) => { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(Summary); };
        var close = new Button { Name = "AboutClose", Content = LocalText.Get("Close") };
        close.Click += (_, _) => Close();

        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children =
        {
            new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(8), Background = ShellStyles.Accent,
                Child = new TextBlock { Text = "U1", Foreground = Brushes.White, FontWeight = FontWeight.Bold, FontSize = 16,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } },
            new StackPanel { Spacing = 2, Children =
            {
                new TextBlock { Text = ProductName, FontSize = 20, FontWeight = FontWeight.SemiBold },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
                    { new TextBlock { Text = LocalText.Get("Version:"), FontSize = 15 }, VersionText } },
            } },
        } };
        var body = new StackPanel { Margin = new Thickness(20, 18), Spacing = 14, Children = { heading, grid } };
        // An engine that differs from the packaged record is shown, never hidden (red marker, no extra wording).
        if (mismatch) grid.Children.OfType<SelectableTextBlock>().Where(t => t.Text!.StartsWith("core manifest", StringComparison.Ordinal))
            .ToList().ForEach(t => t.Foreground = ThemePalette.Brush("#D93025"));
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { copy, close } });
        Content = body;
    }

    private static string Short(string commit) => commit.Length > 10 ? commit[..10] : commit;

    // Catalog strings keep the native printf placeholder.
    private static string Format(string template, string value) => template.Replace("%s", value, StringComparison.Ordinal);
}
