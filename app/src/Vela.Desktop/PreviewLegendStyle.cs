using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;

namespace Vela.Desktop;

// Compact dark legend, aligned columns, visible/hidden eye icons, filament meters/grams on two lines. Scoped to the preview overlay.
internal static class PreviewLegendStyle
{
    internal const double FontSize = 40d / 3;
    internal static readonly IBrush TextBrush = Brush.Parse("#F0F0F0"), MutedBrush = Brush.Parse("#ACACAC"),
        Background = Brush.Parse("#CC222222"), Frame = Brush.Parse("#353535"), Rule = Brush.Parse("#888888"), RowChosen = Brush.Parse("#585858");

    internal static TextBlock Text(string value, bool bold = false) => new()
    {
        Text = value, FontSize = FontSize, Foreground = TextBrush, FontWeight = bold ? FontWeight.Bold : FontWeight.Normal,
        VerticalAlignment = VerticalAlignment.Center, LineHeight = 16
    };

    internal static Border Heading(string source) => new()
    {
        Child = Text(LocalText.Get(source), true), BorderBrush = Rule, BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(0, 4, 0, 3), Margin = new Thickness(0, 4, 0, 2)
    };

    internal static Button Visibility(bool visible, string label, Action<bool> changed)
    {
        var button = new Button { Content = ShellStyles.Icon(visible ? "im_visible" : "im_hidden", 16),
            Width = 22, MinWidth = 22, Height = 20, MinHeight = 20, Padding = new Thickness(2, 0),
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
        button.Classes.Add("tool");
        void Tip() => ToolTip.SetTip(button, LocalText.Get(visible ? "Hide" : "Show") + " · " + label);
        Tip();
        button.Click += (_, _) => { visible = !visible; button.Content = ShellStyles.Icon(visible ? "im_visible" : "im_hidden", 16); Tip(); changed(visible); };
        return button;
    }

    internal static Control FilamentTable(AllPlatesStatistics stats)
    {
        var table = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,Auto,Auto"), Margin = new Thickness(0, 3, 0, 4) };
        void Cell(string text, int row, int column, bool bold = false)
        {
            var cell = Text(text, bold); cell.Margin = new Thickness(4, 2);
            cell.TextAlignment = column == 0 ? TextAlignment.Left : TextAlignment.Right;
            Grid.SetRow(cell, row); Grid.SetColumn(cell, column); table.Children.Add(cell);
        }
        static string Quantity(FilamentQuantity? value) => value is null ? "—" :
            value.Meters.ToString("0.00", CultureInfo.InvariantCulture) + " m\n" + value.Grams.ToString("0.00", CultureInfo.InvariantCulture) + " g";
        table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        // A category column shows only when some filament has an amount in it.
        static bool Any(IEnumerable<FilamentQuantity?> values) => values.Any(q => q is { } v && (v.Meters > 0 || v.Grams > 0));
        Func<AllPlatesFilament, FilamentQuantity?>[] categories = [f => f.Model, f => f.Support, f => f.Tower];
        string[] categoryNames = ["Model", "Support", "Prime tower"];
        var shown = Enumerable.Range(0, 3).Where(c => Any(stats.Filaments.Select(categories[c]))).ToArray();
        Cell(LocalText.Get("Filament"), 0, 0, true);
        for (var c = 0; c < shown.Length; c++) Cell(LocalText.Get(categoryNames[shown[c]]), 0, c + 1, true);
        Cell(LocalText.Get("Total"), 0, shown.Length + 1, true);
        var row = 1;
        foreach(var filament in stats.Filaments)
        {
            table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(4, 2), Children =
            {
                new Border { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(Color.TryParse(filament.Color, out var color) ? color : Colors.Gray) },
                Text((filament.Index + 1).ToString(CultureInfo.InvariantCulture))
            } };
            Grid.SetRow(label, row); table.Children.Add(label);
            for (var c = 0; c < shown.Length; c++) Cell(Quantity(categories[shown[c]](filament)), row, c + 1);
            Cell(Quantity(new(filament.UsedMeters, filament.UsedGrams)), row, shown.Length + 1);
            // The eye is a display indicator for filament rows (the original renders it with an empty callback), not a fake toggle button.
            var visible = ShellStyles.Icon("im_visible", 16); visible.Margin = new Thickness(3, 0);
            Grid.SetRow(visible, row); Grid.SetColumn(visible, shown.Length + 2); table.Children.Add(visible);
            row++;
        }
        table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        var rule = new Border { BorderBrush = Rule, BorderThickness = new Thickness(0, 1, 0, 0) };
        Grid.SetRow(rule, row); Grid.SetColumnSpan(rule, shown.Length + 3); table.Children.Add(rule);
        FilamentQuantity? Sum(Func<AllPlatesFilament, FilamentQuantity?> select)
        {
            var values = stats.Filaments.Select(select).ToArray();
            return values.Any(q => q is null) ? null : new(values.Sum(q => q!.Meters), values.Sum(q => q!.Grams));
        }
        Cell(LocalText.Get("Total"), row, 0);
        for (var c = 0; c < shown.Length; c++) Cell(Quantity(Sum(categories[shown[c]])), row, c + 1);
        Cell(Quantity(new(stats.Filaments.Sum(f => f.UsedMeters), stats.Filaments.Sum(f => f.UsedGrams))), row, shown.Length + 1);
        var body = new StackPanel { Spacing = 2, Children = { table } };
        body.Children.Add(Text(LocalText.Get("Filament change times") + ": " + (stats.FilamentChanges?.ToString(CultureInfo.InvariantCulture) ?? "—")));
        body.Children.Add(Text(LocalText.Get("Tool changes") + ": " + (stats.ToolChanges?.ToString(CultureInfo.InvariantCulture) ?? "—")));
        body.Children.Add(Text(LocalText.Get("Cost") + ": " + stats.TotalCost.ToString("0.00", CultureInfo.InvariantCulture)));
        return body;
    }
}
