using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Tco;

namespace Vela.Desktop.Tco;

/// <summary>Allowed output with report warnings whose rule id this Application does not know. Warnings never block; the window
/// only tells the user what the validator reported.</summary>
public sealed class TcoUploadWarningsWindow : Window
{
    public const int MaximumListedWarnings = 50;
    public Button CloseButton { get; }

    public static bool ShouldShow(TcoUploadVerdict? verdict) => verdict is { Allowed: true } && verdict.UnknownRuleWarnings.Length != 0;

    public TcoUploadWarningsWindow(TcoUploadVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        if (!ShouldShow(verdict)) throw new ArgumentException("Only allowed verdicts with unknown-rule warnings are shown.", nameof(verdict));
        var warnings = verdict.UnknownRuleWarnings;
        Title = TcoText.Get("Safety check warnings"); Width = 520; SizeToContent = SizeToContent.Height; MaxHeight = 640; CanResize = false;
        FontFamily = ShellStyles.SourceFont; FontSize = 12; Name = "TcoUploadWarnings";
        var root = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = TcoText.Get("Safety check passed, with warnings this version does not know"), FontWeight = FontWeight.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = TcoText.Get("The safety check reported warnings this version cannot explain. They do not block the output, but please review them before printing; a newer version explains them.") });
        var list = new StackPanel { Spacing = 2, Name = "TcoUnknownWarnings" };
        foreach (var w in warnings.Take(MaximumListedWarnings))
            list.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ThemePalette.Brush("#B26A00"),
                Text = TcoUploadBlockedWindow.FindingText(w) });
        if (warnings.Length > MaximumListedWarnings)
            list.Children.Add(new TextBlock { Text = TcoUploadBlockedWindow.MoreText(warnings.Length - MaximumListedWarnings) });
        root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360 });
        CloseButton = new Button { Name = "TcoWarningsClose", Content = TcoText.Get("Close") };
        CloseButton.Click += (_, _) => Close();
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { CloseButton } });
        Content = root;
    }
}
