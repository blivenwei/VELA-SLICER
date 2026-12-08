using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Tco;

namespace Vela.Desktop.Tco;

/// <summary>Blocked output: shows reason, rules, lines and messages from the native report. The only actions are "fall back and
/// re-slice" (turn off the B/C switches and slice again) and "close". There is deliberately no "upload anyway":
/// <see cref="TcoUploadVerdict.OverrideAvailable"/> is always false.</summary>
public sealed class TcoUploadBlockedWindow : Window
{
    public const int MaximumListedFailures = 50;
    public Button FallbackButton { get; }
    public Button CloseButton { get; }

    public TcoUploadBlockedWindow(TcoUploadVerdict verdict, Func<Task>? fallbackAndReslice)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        if (verdict.Allowed) throw new ArgumentException("Only blocked verdicts are shown.", nameof(verdict));
        Title = TcoText.Get("Output blocked"); Width = 520; SizeToContent = SizeToContent.Height; MaxHeight = 640; CanResize = false;
        FontFamily = ShellStyles.SourceFont; FontSize = 12; Name = "TcoUploadBlocked";
        var root = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = ReasonText(verdict.Reason), FontWeight = FontWeight.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(new TextBlock { Name = "TcoBlockedExplanation", Text = Explanation(verdict), TextWrapping = TextWrapping.Wrap });
        // The blocking warnings are listed below in the UI language; the English summary would only repeat them.
        if (!string.IsNullOrWhiteSpace(verdict.Message) && verdict.BlockingWarnings.Length == 0) root.Children.Add(Technical(verdict.Message));
        if (verdict.NonOverridableRules.Length != 0)
            root.Children.Add(new TextBlock { Name = "TcoNonOverridable", Foreground = ThemePalette.Brush("#C62828"), TextWrapping = TextWrapping.Wrap,
                Text = TcoText.Format("Rules that cannot be overridden: %1%", string.Join(", ", verdict.NonOverridableRules)) });
        if (verdict.BlockingWarnings.Length != 0)
        {
            // The slice's own blocking warnings, in plain words in the UI language (never their message codes).
            var reasons = new StackPanel { Name = "TcoBlockingWarnings", Spacing = 2 };
            foreach (var w in verdict.BlockingWarnings.Take(MaximumListedFailures))
                reasons.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ThemePalette.Brush("#C62828"), Text = "• " + WarningText(w) });
            if (verdict.BlockingWarnings.Length > MaximumListedFailures)
                reasons.Children.Add(new TextBlock { Text = MoreText(verdict.BlockingWarnings.Length - MaximumListedFailures) });
            root.Children.Add(new ScrollViewer { Content = reasons, MaxHeight = 360 });
        }
        if (verdict.Failures.Length != 0)
        {
            var list = new StackPanel { Spacing = 2 };
            foreach (var f in verdict.Failures.Take(MaximumListedFailures))
                list.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = FindingText(f) });
            if (verdict.Failures.Length > MaximumListedFailures)
                list.Children.Add(new TextBlock { Text = MoreText(verdict.Failures.Length - MaximumListedFailures) });
            root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360 });
        }
        FallbackButton = new Button { Name = "TcoFallbackReslice", Content = TcoText.Get("Turn off advanced options and slice again"), IsEnabled = fallbackAndReslice is not null && verdict.CanFallBackAndReslice };
        if (fallbackAndReslice is null) ToolTip.SetTip(FallbackButton, TcoText.Get("Not available in this version yet."));
        FallbackButton.Click += async (_, _) => { if (fallbackAndReslice is null) return; FallbackButton.IsEnabled = false; Close(); await fallbackAndReslice(); };
        CloseButton = new Button { Name = "TcoBlockedClose", Content = TcoText.Get("Close") };
        CloseButton.Click += (_, _) => Close();
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { FallbackButton, CloseButton } });
        Content = root;
    }

    public static string FindingText(string? rule, long? line, string? message)
        => TcoText.Format("%1%  line %2%  %3%", rule ?? "", line?.ToString(CultureInfo.InvariantCulture) ?? "—", message ?? "");
    public static string FindingText(Vela.Contracts.Tco.TcoValidationFinding finding)
        => FindingText(finding.Rule, finding.Line, finding.Message is { } message ? EngineText.Render(finding.EngineMessageId, finding.EngineParams, message) : null);
    public static string WarningText(Vela.Contracts.SliceWarning warning) => EngineText.Render(warning.EngineMessageId, warning.EngineParams, warning.Message);
    public static string MoreText(int count) => TcoText.Format("…and %1% more", count.ToString(CultureInfo.InvariantCulture));

    public static string Explanation(TcoUploadVerdict verdict) => verdict.Reason switch
    {
        TcoBlockReason.NonOverridableRule => verdict.NonOverridableRules.Length == 0
            ? TcoText.Get("A safety rule blocked the output. This kind of rule cannot be overridden.")
            : TcoText.Format("Safety rule %1% blocked the output. This kind of rule cannot be overridden.", string.Join(", ", verdict.NonOverridableRules)),
        TcoBlockReason.ValidationFailed => TcoText.Get("The safety check found problems, so the output is blocked. Change the settings listed below and slice again."),
        TcoBlockReason.HeaderMissing => TcoText.Get("The file uses multi-color options but its safety check record is missing. Slice again."),
        TcoBlockReason.Unvalidated => TcoText.Get("This file was never checked. Slice again."),
        TcoBlockReason.HeaderInvalid => TcoText.Get("The file's safety check record cannot be read or is incomplete. Slice again."),
        TcoBlockReason.HeaderReportsFail => TcoText.Get("The file records a failed safety check, so the output is blocked."),
        TcoBlockReason.VersionMismatch => TcoText.Get("The file was checked by a different version of the safety check. Slice again."),
        TcoBlockReason.BindingMismatch => TcoText.Get("The file to send does not match this slice. Slice again."),
        TcoBlockReason.ValidatorError => TcoText.Get("The safety check could not finish, so the output is blocked."),
        TcoBlockReason.NoTcoJob => TcoText.Get("This file has no safety check result. Slice again."),
        TcoBlockReason.BlockingSliceWarning => TcoText.Get("Slicing found problems that would damage the printer or the print, so this file cannot be uploaded or printed. Fix the reasons below and slice again."),
        _ => TcoText.Get("The output is blocked."),
    };

    public static TextBlock Technical(string text) => new()
    { Name = "TcoTechnicalDetail", Text = TcoText.Format("(%1%)", text), TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = ThemePalette.Brush("#666666") };

    public static string ReasonText(TcoBlockReason reason) => reason switch
    {
        TcoBlockReason.NoTcoJob => TcoText.Get("No safety check result for this file"),
        TcoBlockReason.BindingMismatch => TcoText.Get("The file does not match the slice"),
        TcoBlockReason.HeaderMissing => TcoText.Get("The file is incomplete"),
        TcoBlockReason.Unvalidated => TcoText.Get("Not checked: slice again"),
        TcoBlockReason.HeaderInvalid => TcoText.Get("The safety check record is invalid"),
        TcoBlockReason.HeaderReportsFail => TcoText.Get("The file records a failed safety check"),
        TcoBlockReason.ValidatorError => TcoText.Get("This file could not be checked"),
        TcoBlockReason.ValidationFailed => TcoText.Get("Safety check failed"),
        TcoBlockReason.NonOverridableRule => TcoText.Get("Blocked by a safety rule (cannot be overridden)"),
        TcoBlockReason.VersionMismatch => TcoText.Get("Checked by a different safety check version"),
        TcoBlockReason.BlockingSliceWarning => TcoText.Get("This slice cannot be printed"),
        _ => reason.ToString(),
    };
}
