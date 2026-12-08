using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
namespace Vela.Desktop;

internal sealed partial class MixedFilamentDialog
{
    // Desktop density: the artwork's full height is not a window-size specification. A 1080p desktop must retain the mixing
    // workflow at 150% DPI.
    private static readonly string[] ModeIcons = ["mixed_mode_ratio", "mixed_mode_cycle", "mixed_mode_match", "mixed_mode_gradient", "color_palette"];
    private static readonly BoxShadows CardShadow = BoxShadows.Parse("0 3 12 0 #0D1C2735");
    private static readonly IBrush ConfirmBrush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = new GradientStops { new GradientStop(Color.Parse("#FF7A14"), 0), new GradientStop(Color.Parse("#FF6B1C"), 1) }
    };
    private CancellationTokenSource? modeMotion;

    private static string IconCss(string colour) => $"* {{ stroke: {colour} !important; }} .solid, circle[fill] {{ fill: {colour} !important; }}";
    private static Control CardTitle(string label, string icon)
    {
        var title = Text(LocalText.Get(label), 15); title.FontWeight = FontWeight.SemiBold;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        header.Children.Add(ShellStyles.Icon(icon, 18, IconCss("#FF6B1C"))); Put(header, title, 1); return header;
    }

    private void AddReferenceButtonStyles()
    {
        void State(string name, string state, IBrush background, IBrush foreground, string? selected = null)
        {
            Window.Styles.Add(new Style(s =>
            {
                var selector = s.OfType<Button>().Class(name).Class(state);
                if (selected is not null) selector = selector.Class(selected);
                return selector.Template().OfType<ContentPresenter>().Name("PART_ContentPresenter");
            }) { Setters = { new Setter(ContentPresenter.BackgroundProperty, background), new Setter(ContentPresenter.ForegroundProperty, foreground) } });
        }
        foreach (var state in new[] { ":pointerover", ":pressed" })
        {
            State("mixed-tab", state, ShellStyles.AccentSoft, Ink);
            State("mixed-tab", state, Accent, Brushes.White, "selected");
            State("mixed-confirm", state, Brush.Parse(state == ":pressed" ? "#E75F13" : "#FF853A"), Brushes.White);
            State("mixed-cancel", state, ThemePalette.Brush("#F8F9FB"), Ink);
            State("mixed-icon", state, ShellStyles.AccentSoft, Ink);
            State("mixed-reference", state, ShellStyles.AccentSoft, Ink);
            State("mixed-recommendation", state, ShellStyles.AccentSoft, Ink);
            State("mixed-palette", state, ShellStyles.AccentSoft, Ink);
        }
    }

    private void UpdateModeMotion()
    {
        var enabled = UiMotionSettings.Enabled;
        foreach (var tab in tabs)
            tab.Transitions = enabled ? new Transitions {
                new BrushTransition { Property = Button.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(140) },
                new BrushTransition { Property = Button.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(140) }
            } : null;
        if (!enabled) CancelModeMotion();
    }

    private void CancelModeMotion()
    {
        modeMotion?.Cancel(); modeMotion?.Dispose(); modeMotion = null;
    }

    private async Task AnimateModeTransitionAsync(int direction)
    {
        CancelModeMotion();
        if (closed || !UiMotionSettings.Enabled) return;
        var motion = new CancellationTokenSource(); modeMotion = motion;
        try
        {
            var animation = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(180), Easing = new CubicEaseOut(), FillMode = FillMode.None,
                Children = {
                    new KeyFrame { Cue = new Cue(0), Setters = {
                        new Setter(TranslateTransform.XProperty, direction * 8d) } },
                    new KeyFrame { Cue = new Cue(1), Setters = {
                        new Setter(TranslateTransform.XProperty, 0d) } }
                }
            };
            await animation.RunAsync(scroller, motion.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(modeMotion, motion)) { modeMotion = null; motion.Dispose(); }
        }
    }
}
