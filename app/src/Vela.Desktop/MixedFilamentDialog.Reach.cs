using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>Mixing hints: side stripes, lightness contrast, and (target-colour mode only) the nearest reachable colour plus a
/// filament to load. Advisory only; never blocks saving.</summary>
internal sealed partial class MixedFilamentDialog
{
    private readonly StackPanel reachPanel = new() { Name = "MixedFilamentReachHints", Spacing = 4, IsVisible = false };
    private sealed record ReachInfo(MixedFilamentHint? Hint, MixedFilamentReach? Reach);
    private readonly Dictionary<string, ReachInfo> reachCache = new(StringComparer.Ordinal);

    private string ReachKey(MixedFilamentEdit edit) => PreviewKey(edit) + "|" + string.Join(';', state.PhysicalColors);

    private void RememberReach(MixedFilamentEdit edit, MixedFilamentState result, MixedFilamentRecipe resolved)
    {
        if (reachCache.Count >= 256) reachCache.Clear();
        var hint = result.Hints?.FirstOrDefault(h => h.StableId == resolved.StableId);
        reachCache[ReachKey(edit)] = new(hint, edit.TargetColor is null ? null : result.Reach);
    }

    private void ShowReach(MixedFilamentEdit edit)
    {
        reachPanel.Children.Clear();
        if (!reachCache.TryGetValue(ReachKey(edit), out var info)) { reachPanel.IsVisible = false; return; }
        if (info.Hint is { Stripes: true } stripesHint)
            reachPanel.Children.Add(Text(LocalText.Get("Side walls will show stripes: the same filament 3 or more layers in a row shows up.")
                + (stripesHint.TwoComponent ? " " + LocalText.Get("Ratios between 2:1 and 1:2 read as one colour.") : ""), 12, Hint));
        if (info.Hint is { Contrast: true })
            reachPanel.Children.Add(Text(LocalText.Get("These filaments differ a lot in lightness; stripes show up close. Fine for large models or viewing from afar."), 12, Hint));
        if (edit.TargetColor is not null && info.Reach is { Reachable: false } reach)
        {
            var nearest = reach.Side.DeltaE <= reach.Top.DeltaE ? reach.Side.Color : reach.Top.Color;
            reachPanel.Children.Add(SwatchLine(LocalText.Get("The loaded filaments cannot mix this colour. Closest:"), nearest));
            if (reach.Suggestion is { } s)
            {
                var name = LocalText.Get("Filament colour: " + s.Name);
                var text = s.CloseEnough
                    ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("To get closer, load {0} filament:"), name)
                    : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Loading {0} filament gets closer (still off by {1:0}):"), name, s.DeltaE);
                reachPanel.Children.Add(SwatchLine(text, s.Color));
            }
        }
        reachPanel.IsVisible = reachPanel.Children.Count > 0;
    }

    private static Control SwatchLine(string text, string hex) => new StackPanel
    {
        Orientation = Orientation.Horizontal, Spacing = 6,
        Children =
        {
            Text(text, 12, Hint),
            new Border { Width = 18, Height = 14, BorderBrush = ThemePalette.Brush("#B4B4B4"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
                Background = Color.TryParse(hex, out var c) ? new SolidColorBrush(c) : Brushes.Transparent },
            Text(hex, 12, Hint),
        }
    };
}
