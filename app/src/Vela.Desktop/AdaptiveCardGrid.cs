using Avalonia;
using Avalonia.Controls;

namespace Vela.Desktop;

internal sealed class AdaptiveCardGrid(int maximumColumns, double minimumWidth, bool measureContent = false) : Grid
{
    private int columns;
    protected override Size MeasureOverride(Size availableSize)
    {
        var itemWidth = minimumWidth;
        if (measureContent)
            foreach (var child in Children)
            {
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                itemWidth = Math.Max(itemWidth, child.DesiredSize.Width);
            }
        var count = Math.Max(1, Math.Min(maximumColumns, Children.Count));
        if (double.IsFinite(availableSize.Width))
            while (count > 1 && itemWidth * count + ColumnSpacing * (count - 1) > availableSize.Width) count--;
        if (columns != count || RowDefinitions.Count != (Children.Count + count - 1) / count)
        {
            columns = count; ColumnDefinitions.Clear(); RowDefinitions.Clear();
            for (var i = 0; i < count; i++) ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            for (var i = 0; i < (Children.Count + count - 1) / count; i++) RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }
        // Async recommendation loading can add a child without changing the row/column counts, so every child's cell is assigned on each measure.
        for (var i = 0; i < Children.Count; i++) { SetRow(Children[i], i / count); SetColumn(Children[i], i % count); }
        return base.MeasureOverride(availableSize);
    }
}
