using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
namespace Vela.Desktop;

internal sealed partial class MixedFilamentDialog
{
    private const int PaletteMode = 4;
    private readonly Grid paletteGrid = new() { Name = "MixedFilamentPaletteGrid", ColumnSpacing = 6, RowSpacing = 6 };
    private readonly TextBlock paletteDetail = Text("", 12, Hint), paletteConditions = Text("", 12, ShellStyles.AccentText);
    private readonly List<(Button Button, MixedFilamentPalette.Cell Cell)> paletteButtons = [];
    private MixedFilamentPalette.Cell? paletteSelected;
    private Border? paletteCard;

    private Border BuildPaletteCard(string? configurationJson)
    {
        paletteGrid.ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", MixedFilamentPalette.Columns)));
        paletteGrid.RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", MixedFilamentPalette.Rows)));
        foreach (var cell in MixedFilamentPalette.Cells)
        {
            var colour = Color.TryParse(cell.Measured, out var c) ? c : Colors.Gray;
            var swatch = new Border { Background = new SolidColorBrush(colour), Height = 26, CornerRadius = new CornerRadius(3),
                BorderBrush = Brush.Parse("#22000000"), BorderThickness = new Thickness(1),
                Opacity = cell.Kind == MixedFilamentPalette.CellKind.Virtual ? 1 : .45 };
            var coord = Text(cell.Coord + (cell.SameAsCard ? "" : " *"), 11, Hint); coord.HorizontalAlignment = HorizontalAlignment.Center; coord.TextWrapping = TextWrapping.NoWrap;
            var button = new Button { Name = "MixedFilamentPalette" + cell.Coord, Content = new StackPanel { Spacing = 2, Children = { swatch, coord } },
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(3), MinWidth = 0,
                Background = ShellStyles.Surface, BorderBrush = Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                IsEnabled = cell.Kind == MixedFilamentPalette.CellKind.Virtual };
            button.Classes.Add("mixed-palette");
            var tip = cell.Coord + " · " + MixedFilamentPalette.ShortLabel(cell) + " · " + LocalText.Get("Measured") + " " + cell.Measured;
            if (!cell.SameAsCard) tip += "\n" + LocalText.Get("The part's base differs from the card, so the colour will be off.");
            ToolTip.SetTip(button, tip); ToolTip.SetShowOnDisabled(button, true);
            Avalonia.Automation.AutomationProperties.SetName(button, tip);
            var captured = cell;
            button.Click += (_, _) => SelectPaletteCell(captured);
            Grid.SetColumn(button, cell.Column - 1); Grid.SetRow(button, cell.Row - 1); paletteGrid.Children.Add(button);
            paletteButtons.Add((button, cell));
        }
        var gaps = MixedFilamentPalette.ConditionGaps(configurationJson);
        var notes = new List<string>();
        if (gaps.Count > 0) notes.Add(LocalText.Get("This project differs from how the card was sliced:") + " " + string.Join("; ", gaps) + ".");
        if (MixedFilamentPalette.SlotsLookDifferent(state.PhysicalColors))
            notes.Add(LocalText.Get("The loaded filaments do not look like the card's black, red, orange and white; the colours may differ."));
        paletteConditions.Text = string.Join("\n", notes); paletteConditions.IsVisible = notes.Count > 0;
        paletteDetail.Text = LocalText.Get("Choose a colour on the palette.");
        return Card(new StackPanel { Spacing = 8, Children = {
            CardTitle("Card v2 palette", "color_palette"),
            paletteGrid, paletteDetail, paletteConditions,
            Text(LocalText.Get("Measured on the top face; side faces look different. Only for the card's four filaments (1 black, 2 red, 3 orange, 4 white)."), 12, Hint) } });
    }

    private void SelectPaletteCell(MixedFilamentPalette.Cell cell)
    {
        if (cell.Kind != MixedFilamentPalette.CellKind.Virtual) return;
        paletteSelected = cell;
        foreach (var (button, c) in paletteButtons)
        {
            var selected = ReferenceEquals(c, cell);
            button.BorderBrush = selected ? Accent : Edge; button.BorderThickness = new Thickness(selected ? 2 : 1);
        }
        paletteDetail.Text = cell.Coord + " · " + MixedFilamentPalette.ShortLabel(cell) + " · " + LocalText.Get("Measured") + " " + cell.Measured
            + (cell.SameAsCard ? "" : "\n" + LocalText.Get("The part's base differs from the card, so the colour will be off."));
        QueuePreview();
    }

    private MixedFilamentEdit CollectPalette()
    {
        if (paletteSelected?.Recipe is not { } row) throw new ArgumentException(LocalText.Get("Choose a colour on the palette."));
        return new("upsert", MixedFilamentPalette.Recipe(row, original) with { StableId = original.StableId }, original.StableId);
    }
}
