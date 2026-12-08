using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>Only caller-supplied actions are offered. The dialog returns a choice; it never retries an operation itself.</summary>
internal enum ErrorRecoveryResult { Close, Retry, ChooseFile }

internal sealed class ErrorRecoveryDialog : Window
{
    internal ErrorRecoveryResult Result { get; private set; } = ErrorRecoveryResult.Close;

    internal ErrorRecoveryDialog(ErrorCode code, string? originalMessage, string? title = null, string? reason = null,
        string? suggestion = null, IReadOnlyList<ErrorRecoveryResult>? actions = null, string? chooseFileLabel = null,
        SceneOperation operation = SceneOperation.None)
    {
        // Plain words for what failed and what to try (OperationFailureText); the code and the engine's own text only in
        // the collapsed details below.
        var explanation = OperationFailureText.Explain(operation, code, originalMessage);
        // The engine refused automatic mixed rows: what to do is the preference (the original message stays in the details).
        if (EngineText.AutoGradientsHintFor(originalMessage) is { } hint) suggestion = hint + "\n" + (suggestion ?? explanation.Suggestion);
        Title = title ?? explanation.Title;
        Name = "ErrorRecoveryDialog"; Width = 600; Height = 500; MinWidth = 380; MinHeight = 300;
        CanResize = true; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = ShellStyles.BodyFontSize; Background = ShellStyles.Surface;
        var body = new StackPanel { Margin = new Thickness(24), Spacing = 16 };
        body.Children.Add(new TextBlock { Name = "ErrorRecoveryTitle", Text = Title, FontSize = 22, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new SelectableTextBlock { Name = "ErrorRecoveryReason", Text = reason ?? explanation.Reason, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = LocalText.Get("What you can do"), FontWeight = FontWeight.SemiBold });
        body.Children.Add(new SelectableTextBlock { Name = "ErrorRecoverySuggestion", Text = suggestion ?? explanation.Suggestion, TextWrapping = TextWrapping.Wrap });

        // Keep the exact original message for support. The human explanation above does not depend on parsing it.
        var diagnosticText = code + (string.IsNullOrWhiteSpace(originalMessage) ? "" : Environment.NewLine + originalMessage);
        var details = new TextBox { Name = "ErrorRecoveryDetails", Text = diagnosticText, IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 100, MaxHeight = 220 };
        ScrollViewer.SetVerticalScrollBarVisibility(details, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(details, LocalText.Get("Error details"));
        var copied = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, Name = "ErrorRecoveryCopyStatus" };
        var copy = new Button { Content = LocalText.Get("Copy details"), MinHeight = 32, MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(copy, LocalText.Get("Copy error details to clipboard"));
        copy.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is not { } clipboard) { copied.Text = LocalText.Get("Copy is unavailable. Select the details and copy them manually."); return; }
                await clipboard.SetTextAsync(diagnosticText);
                copied.Text = LocalText.Get("Details copied.");
            }
            catch (Exception)
            { copied.Text = LocalText.Get("Could not copy the details. Select them and copy them manually."); }
            AutomationProperties.SetItemStatus(copy, copied.Text ?? "");
        };
        body.Children.Add(new Expander { Name = "ErrorRecoveryDetailsExpander", Header = LocalText.Get("Error details"),
            HorizontalAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Spacing = 10, Children = { details, copy, copied } } });

        var offered = (actions ?? []).Where(x => x is ErrorRecoveryResult.Retry or ErrorRecoveryResult.ChooseFile).Distinct().ToArray();
        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var action in offered)
        {
            var button = ActionButton(action, action == ErrorRecoveryResult.Retry ? "Retry" : chooseFileLabel ?? "Choose another file");
            // The caller is responsible for providing only actions it can actually perform.
            button.IsDefault = action == offered[0]; buttons.Children.Add(button);
        }
        var close = ActionButton(ErrorRecoveryResult.Close, "Close"); close.IsCancel = true; close.IsDefault = offered.Length == 0;
        buttons.Children.Add(close);
        var footer = new Border { Padding = new Thickness(24, 14), BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0, 1, 0, 0), Child = buttons };
        var root = new DockPanel { LastChildFill = true }; DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }); Content = root;
    }
    private Button ActionButton(ErrorRecoveryResult result, string text)
    {
        var button = new Button { Name = "ErrorRecovery" + result, Content = LocalText.Get(text), MinWidth = 84, MinHeight = 36, Padding = new Thickness(16, 6) };
        AutomationProperties.SetName(button, LocalText.Get(text));
        button.Click += (_, _) => { Result = result; Close(result); };
        return button;
    }
}
