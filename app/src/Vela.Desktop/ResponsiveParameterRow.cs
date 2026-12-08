using Avalonia;
using Avalonia.Controls;

namespace Vela.Desktop;

internal sealed class ResponsiveParameterRow : Grid
{
    private readonly Control label, editor;
    private readonly Control? restore, notes;
    private readonly double fieldWidth;
    private bool? stacked;
    internal ResponsiveParameterRow(Control label, Control editor, Control? restore, Control? notes, double fieldWidth = 152)
    {
        this.fieldWidth = fieldWidth;
        this.label = label; this.editor = editor; this.restore = restore; this.notes = notes;
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
        Margin = new Thickness(24, 1, 0, 1);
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
        }
        return base.MeasureOverride(availableSize);
    }
}
