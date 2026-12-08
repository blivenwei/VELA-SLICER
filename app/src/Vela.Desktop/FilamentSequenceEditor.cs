using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
namespace Vela.Desktop;

/// <summary>Numbered, coloured filament order (as Lix). Pointer dragging and explicit move buttons share the same permutation operation.</summary>
internal sealed class FilamentSequenceEditor : StackPanel
{
    private readonly List<int> order;
    private readonly IReadOnlyList<string> colours;
    private readonly WrapPanel chips = new() { ItemSpacing = 6, LineSpacing = 6 };
    private int dragged = -1;
    internal IReadOnlyList<int> Order => order.ToArray();
    internal FilamentSequenceEditor(IReadOnlyList<int> initial, IReadOnlyList<string> colours)
    {
        this.colours = colours; order = initial.ToList(); Children.Add(chips); Render();
        chips.PointerReleased += (_, e) =>
        {
            if (dragged < 0) return;
            var point = e.GetPosition(chips);
            var target = chips.Children.Select((c, i) => (c, i)).FirstOrDefault(x => x.c.Bounds.Contains(point));
            var from = dragged; dragged = -1; e.Pointer.Capture(null);
            if (target.c is not null) Move(from, target.i);
            e.Handled = true;
        };
        chips.PointerCaptureLost += (_, _) => { dragged = -1; chips.Opacity = 1; };
    }
    private void Move(int from, int to)
    {
        if (to < 0 || to >= order.Count || from == to) return;
        var value = order[from]; order.RemoveAt(from); order.Insert(to, value); Render();
    }
    private void Render()
    {
        chips.Children.Clear(); chips.Opacity = 1;
        for (var i = 0; i < order.Count; i++)
        {
            var index = i; var number = order[i];
            Color colour;
            try { colour = Color.Parse(number > 0 && number <= colours.Count ? colours[number - 1] : "#808080"); }
            catch (FormatException) { colour = Colors.Gray; }
            var ink = .299 * colour.R + .587 * colour.G + .114 * colour.B > 145 ? Brushes.Black : Brushes.White;
            var chip = new Border { Background = new SolidColorBrush(colour), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), Width = 38, Height = 32, Child = new TextBlock { Text = number.ToString(), Foreground = ink,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            ToolTip.SetTip(chip, LocalText.Get("Drag to reorder filaments"));
            chip.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) return;
                dragged = index; chips.Opacity = .75; e.Pointer.Capture(chips); e.Handled = true;
            };
            var previous = new Button { Content = "←", Padding = new Thickness(4, 0), MinHeight = 22, IsEnabled = i > 0 };
            var next = new Button { Content = "→", Padding = new Thickness(4, 0), MinHeight = 22, IsEnabled = i + 1 < order.Count };
            ToolTip.SetTip(previous, LocalText.Get("Move filament earlier") + " " + number);
            ToolTip.SetTip(next, LocalText.Get("Move filament later") + " " + number);
            previous.Click += (_, _) => Move(index, index - 1); next.Click += (_, _) => Move(index, index + 1);
            chips.Children.Add(new StackPanel { Spacing = 2, Children = { chip,
                new StackPanel { Orientation = Orientation.Horizontal, Children = { previous, next } } } });
        }
    }
}
