using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Vela.Desktop.Calibration;

/// <summary>One kind of calibration in the left column: key, title, the line under it, the function creating its view (on first
/// selection) and whether it needs a printer connection.</summary>
internal sealed record CalibrationKind(string Key, string Title, string Subtitle, Func<Control> Create, bool NeedsPrinter = false);

/// <summary>
/// The Calibration tab's page: kind buttons on the left, the selected kind's view on the right. Views are created on first selection and
/// only hidden afterwards, so a wizard half way through keeps its state.
/// </summary>
internal sealed class CalibrationPage : Grid, IDisposable
{
    private readonly IReadOnlyList<CalibrationKind> kinds;
    private readonly Dictionary<string, (Button Button, Control? View)> items = new(StringComparer.Ordinal);
    private readonly Panel views = new();

    public string SelectedKey { get; private set; }
    public event Action<string>? SelectionChanged;

    public CalibrationPage(IReadOnlyList<CalibrationKind> kinds, string? selected = null)
    {
        if (kinds.Count == 0) throw new ArgumentException("No calibration kinds.", nameof(kinds));
        this.kinds = kinds;
        Name = "CalibrationPage";
        Background = ShellStyles.Surface;
        ColumnDefinitions = new ColumnDefinitions("200,1,*");
        var buttons = new StackPanel { Spacing = 2, Margin = new Thickness(8, 12) };
        foreach (var kind in kinds)
        {
            var button = KindButton(kind.Title, kind.Subtitle);
            button.Name = "CalibrationKind_" + kind.Key;
            var key = kind.Key;
            button.Click += (_, _) => { Select(key); SelectionChanged?.Invoke(key); };
            buttons.Children.Add(button);
            items[kind.Key] = (button, null);
        }
        Children.Add(buttons);
        var divider = new Border { Background = ShellStyles.Outline };
        SetColumn(divider, 1);
        Children.Add(divider);
        SetColumn(views, 2);
        Children.Add(views);
        SelectedKey = kinds[0].Key;
        Select(selected is not null && items.ContainsKey(selected) ? selected : kinds[0].Key);
    }

    public IReadOnlyList<CalibrationKind> Kinds => kinds;

    internal Control? ViewOf(string key) => items.TryGetValue(key, out var item) ? item.View : null;
    internal Button? ButtonOf(string key) => items.TryGetValue(key, out var item) ? item.Button : null;

    public void Select(string key)
    {
        if (!items.TryGetValue(key, out var chosen)) return;
        if (chosen.View is null)
        {
            var view = kinds.First(k => k.Key == key).Create();
            items[key] = chosen = (chosen.Button, view);
            views.Children.Add(view);
        }
        SelectedKey = key;
        foreach (var (k, (button, view)) in items)
        {
            button.Background = k == key ? ShellStyles.AccentSoft : Brushes.Transparent;
            if (view is not null) view.IsVisible = k == key;
        }
    }

    public void Dispose()
    {
        foreach (var (_, view) in items.Values)
            if (view is IDisposable disposable) disposable.Dispose();
    }

    private static Button KindButton(string title, string subtitle)
    {
        var text = new StackPanel { Spacing = 2, Children =
        {
            new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = subtitle, FontSize = ShellStyles.SmallFontSize, Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap },
        } };
        var button = new Button { Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Content = text };
        Avalonia.Automation.AutomationProperties.SetName(button, title + " " + subtitle);
        return button;
    }
}
