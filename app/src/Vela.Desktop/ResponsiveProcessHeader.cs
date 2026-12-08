using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Vela.Desktop;

internal sealed class ResponsiveProcessHeader : Grid
{
    private Control visibility = null!;
    private bool? wrapped;

    internal void SetControls(Control scope, Control visibility)
    {
        this.visibility = visibility;
        var actions = Children[^1];
        SetColumn(Children[0], 0); SetColumn(Children[1], 1); SetColumn(actions, 5);
        Children.Remove(actions);
        Children.Add(scope); Children.Add(visibility); Children.Add(actions);
        SetColumn(scope, 2); SetColumn(visibility, 4);
        visibility.HorizontalAlignment = HorizontalAlignment.Right;
        RowDefinitions = new RowDefinitions("Auto,Auto");
        ColumnSpacing = 6; RowSpacing = 4;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var needed = Children.Sum(child => child.DesiredSize.Width) + 5 * ColumnSpacing;
        var wrap = double.IsFinite(availableSize.Width) && needed > availableSize.Width;
        if (wrapped != wrap)
        {
            wrapped = wrap;
            ColumnDefinitions = new ColumnDefinitions(wrap ? "Auto,Auto,Auto,*,0,Auto" : "Auto,Auto,Auto,*,Auto,Auto");
            SetRow(visibility, wrap ? 1 : 0); SetColumn(visibility, wrap ? 0 : 4); SetColumnSpan(visibility, wrap ? 6 : 1);
        }
        return base.MeasureOverride(availableSize);
    }
}
