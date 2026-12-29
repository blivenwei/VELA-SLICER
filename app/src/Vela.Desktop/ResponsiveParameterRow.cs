using Avalonia;
using Avalonia.Controls;

namespace Vela.Desktop;

/// <summary>A parameter's name, its box and its reset arrow; the name goes above the box when the row is too narrow.</summary>
internal sealed class ResponsiveParameterRow : Grid
{
    /// <summary>Height of a one-line box, and from one row to the next (33 and 43 pixels at 150 %). The row's is a hair under
    /// 43 / 1.5, because the layout rounds a height up to the next whole pixel.</summary>
    internal const double BoxHeight = 22, RowHeight = 28.66;

    private readonly Control label, editor;
    private readonly Control? restore, notes;
    private readonly double fieldWidth;
    private bool? stacked;
    internal ResponsiveParameterRow(Control label, Control editor, Control? restore, Control? notes, double fieldWidth = 152)
    {
        this.fieldWidth = fieldWidth;
        this.label = label; this.editor = editor; this.restore = restore; this.notes = notes;
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
        Margin = new Thickness(24, 0, 0, 0);
        editor.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        Children.Add(label); Children.Add(editor);
        if (restore is not null) Children.Add(restore);
        if (notes is not null) Children.Add(notes);
    }
    protected override Size MeasureOverride(Size availableSize)
    {
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var needed = label.DesiredSize.Width + 8 + fieldWidth + 20;
        var stack = double.IsFinite(availableSize.Width) && needed > availableSize.Width;
        if (stacked != stack)
        {
            stacked = stack;
            ColumnDefinitions = new ColumnDefinitions(stack ? "*,0,20" : $"*,{fieldWidth.ToString(System.Globalization.CultureInfo.InvariantCulture)},20");
            SetRow(label, 0); SetColumn(label, 0); SetColumnSpan(label, stack ? 3 : 1);
            SetRow(editor, stack ? 1 : 0); SetColumn(editor, stack ? 0 : 1); SetColumnSpan(editor, stack ? 2 : 1);
            if (restore is not null) { SetRow(restore, stack ? 1 : 0); SetColumn(restore, 2); }
            if (notes is not null) { SetRow(notes, stack ? 2 : 1); SetColumnSpan(notes, 3); }
            RowSpacing = stack ? 4 : 0;
            RowDefinitions[0].MinHeight = stack ? 0 : RowHeight;
        }
        return base.MeasureOverride(availableSize);
    }
}
