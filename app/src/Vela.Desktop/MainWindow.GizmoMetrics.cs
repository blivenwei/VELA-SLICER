using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
namespace Vela.Desktop;

// Panel sizes: Bambu Studio draws the Move / Rotate / Scale windows with ImGui at a font of em_unit x 1.5 = 15 px at 100 %, ImGui's
// default FramePadding (4, 3), the toolbar style (window padding 20 x 10, rounding 3, frame rounding 2, border 1) and item spacing
// 0 x 6. One ImGui pixel at 100 % is one DIP. ImGui's font size is the font's ascent + descent; for Bambu's ImGui font HarmonyOS Sans SC
// (hhea 928 + 244 per 1000) that is 15 / 1.172 em. The app's own font (Segoe UI + Noto Sans SC since 12-08) keeps that em size, so its glyphs are
// as large as Bambu's. Colours stay the app's.
public sealed partial class MainWindow
{
    internal const double GizmoImGuiFont = 15;
    /// <summary>The em size (DIP) whose line is Bambu's 15 px ImGui font.</summary>
    internal const double GizmoFontSize = GizmoImGuiFont * 1000 / 1172;
    internal const double GizmoFrameHeight = GizmoImGuiFont + 2 * 3;
    internal const double GizmoRowSpacing = 6;
    internal static readonly Thickness GizmoWindowPadding = new(20, 10);
    internal const double GizmoHelpWidth = GizmoImGuiFont * 1.8, GizmoHelpHeight = GizmoImGuiFont * 1.3;

    internal static double GizmoTextWidth(string text) =>
        new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(ShellStyles.SourceFont), GizmoFontSize, Brushes.Black).WidthIncludingTrailingWhitespace;

    internal (double Space, double Input, double Caption, double Combo) GizmoLayout()
    {
        var max = GizmoTextWidth("9999.99");
        switch (ActiveGizmo)
        {
            case GizmoKind.Move:
            {
                // space 12; inputs (MAX_SIZE + space) x 2; combo 1.2 x the wider of the two captions + "xxx" + 3.
                const double space = 12;
                var combo = Math.Max(GizmoTextWidth(GizmoText("Object coordinates")), GizmoTextWidth(GizmoText("Align selected"))) * 1.2 + GizmoTextWidth("xxx") + 3;
                var caption = Math.Max(combo, GizmoTextWidth(" " + gizmoRowLabels[0].Text)) + space;
                return (space, (max + space) * 2, caption, combo);
            }
            case GizmoKind.Rotate:
            {
                // space 8; caption_max = the wider of the captions + space, + 2 space; inputs MAX_SIZE + space.
                const double space = 8;
                var captionMax = Math.Max(GizmoTextWidth(GizmoText("Rotate (relative)")), GizmoTextWidth(GizmoText("World coordinates"))) + space + 2 * space;
                captionMax = Math.Max(captionMax, Math.Max(GizmoTextWidth(gizmoRowLabels[0].Text ?? ""), GizmoTextWidth(gizmoRowLabels[1].Text ?? "")) + space);
                return (space, max + space, captionMax + space, 0);
            }
            default:
            {
                // space 8; combo 1.2 x "Object coordinates" + "xxx" + 3.
                const double space = 8;
                var combo = GizmoTextWidth(GizmoText("Object coordinates")) * 1.2 + GizmoTextWidth("xxx") + 3;
                var caption = Math.Max(combo, Math.Max(GizmoTextWidth(gizmoRowLabels[0].Text ?? ""), GizmoTextWidth(gizmoRowLabels[1].Text ?? ""))) + space;
                return (space, max + space, caption, combo);
            }
        }
    }

    private void ApplyGizmoPanelStyle(StackPanel content)
    {
        GizmoPanel.Padding = GizmoWindowPadding;
        GizmoPanel.CornerRadius = new CornerRadius(3);
        TextElement.SetFontSize(GizmoPanel, GizmoFontSize);
        content.Spacing = GizmoRowSpacing;
        foreach (var control in new Control[] { gizmoCoordinateChoice, uniformScale, oppositeScale })
        {
            control.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize);
            control.MinHeight = 0;
        }
        gizmoCoordinateChoice.MinWidth = 0; gizmoCoordinateChoice.Height = GizmoFrameHeight; gizmoCoordinateChoice.Padding = new Thickness(4, 0);
        gizmoCoordinateChoice.VerticalContentAlignment = VerticalAlignment.Center;
        uniformScale.Height = GizmoFrameHeight;
        foreach (var row in gizmoBoxes)
            foreach (var box in row)
            {
                box.FontSize = GizmoFontSize; box.MinHeight = 0; box.MinWidth = 0; box.Height = GizmoFrameHeight;
                box.Padding = new Thickness(4, 0); box.VerticalContentAlignment = VerticalAlignment.Center; box.CornerRadius = new CornerRadius(2);
            }
        foreach (var reset in gizmoResets)
        {
            reset.Width = reset.Height = GizmoFrameHeight; reset.MinHeight = 0; reset.MinWidth = 0; reset.Padding = new Thickness(3);
            reset.Content = ShellStyles.Icon(ReferenceEquals(reset, gizmoResets[0]) ? "toolbar_reset" : "toolbar_reset_zero", GizmoImGuiFont);
        }
    }

    /// <summary>Bambu Studio Move window: window padding 16 x 16, FramePadding 4 x 2 (frame 19 at the 15 px font), the combo's visible
    /// box max(80, widest label + arrow + 12) in the header row, the inputs at that width + 8, each max(62, value text + 12) wide, 8
    /// apart, the unit 8 after, the input row 4 below the header, 16 below it the help icon.</summary>
    internal (double Combo, double AxisX, double Input) GizmoMoveLayout()
    {
        const double frame = GizmoImGuiFont + 4, gap = 8;
        var combo = 80.0;
        void Widen(string label) => combo = Math.Max(combo, GizmoTextWidth(label) + frame + 12);
        Widen(gizmoRowLabels[0].Text ?? "");
        Widen(GizmoText("Align"));
        foreach (var item in gizmoCoordinateChoice.Items.OfType<ComboBoxItem>()) Widen(item.Content as string ?? "");
        foreach (var label in new[] { "Align objects", "Align Object", "Align Plate" }) Widen(GizmoText(label));
        var input = 62.0;
        foreach (var box in gizmoBoxes[0]) input = Math.Max(input, GizmoTextWidth(box.Text ?? "") + 4 * 2 + 1 * 2 + 2);
        return (combo, combo + gap, input);
    }

    private void ApplyGizmoMetrics()
    {
        var content = (StackPanel)GizmoPanel.Child!;
        var help = gizmoHelp;
        if (ActiveGizmo == GizmoKind.Move)
        {
            var (combo, axisX, input) = GizmoMoveLayout();
            const double frame = GizmoImGuiFont + 4, gap = 8;
            GizmoPanel.Padding = new Thickness(16);
            content.Spacing = 4;
            help.Margin = new Thickness(0, 12, 0, 0);
            gizmoCoordinateChoice.Width = combo; gizmoCoordinateChoice.Height = frame; gizmoCoordinateChoice.MaxWidth = double.PositiveInfinity;
            gizmoCoordinateChoice.HorizontalAlignment = HorizontalAlignment.Left; gizmoCoordinateChoice.Margin = default;
            foreach (var label in gizmoRowLabels) { label.Width = axisX; label.Margin = default; }
            foreach (var header in gizmoHeaderAxes) { header.Width = input; header.Margin = new Thickness(0, 0, gap, 0); }
            foreach (var row in gizmoBoxes) foreach (var box in row) { box.Width = input; box.Height = frame; box.Margin = new Thickness(0, 0, gap, 0); }
            foreach (var unit in gizmoUnits) unit.Margin = default;
            SetCaptionColumn(axisX);
            return;
        }
        // Rotate and Scale are drawn alike in both Bambu versions.
        GizmoPanel.Padding = GizmoWindowPadding;
        content.Spacing = GizmoRowSpacing;
        help.Margin = default;
        var (space, inputWidth, caption, comboWidth) = GizmoLayout();
        gizmoCoordinateChoice.Width = comboWidth > 0 ? comboWidth : double.NaN; gizmoCoordinateChoice.Height = GizmoFrameHeight;
        gizmoCoordinateChoice.HorizontalAlignment = HorizontalAlignment.Left;
        gizmoWorldCaption.Width = caption; gizmoCoordinateChoice.Margin = default;
        foreach (var label in gizmoRowLabels) { label.Width = caption; label.Margin = default; }
        gizmoCoordinateChoice.MaxWidth = caption;
        foreach (var header in gizmoHeaderAxes) { header.Width = inputWidth; header.Margin = new Thickness(0, 0, space, 0); }
        foreach (var row in gizmoBoxes) foreach (var box in row) { box.Width = inputWidth; box.Height = GizmoFrameHeight; box.Margin = new Thickness(0, 0, space, 0); }
        foreach (var unit in gizmoUnits) unit.Margin = new Thickness(0, 0, space, 0);
        SetCaptionColumn(caption);
    }

    private void SetCaptionColumn(double width)
    {
        if (gizmoHeaderAxes[0].Parent is Grid header0) header0.ColumnDefinitions[0].Width = new GridLength(width);
        foreach (var grid in new[] { gizmoRowLabels[0].Parent, gizmoRowLabels[1].Parent }.OfType<Grid>()) grid.ColumnDefinitions[0].Width = new GridLength(width);
    }
}
