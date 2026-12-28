using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Vela.Desktop;

// The "return" pill at the top left of the 3D view, after Bambu Studio 2.9.2.62 (_render_return_toolbar, GLCanvas3D.cpp 10602-10720; D-UI-031
// section 8). In the prepare view it shows while any tool is open (GLGizmoBase.cpp 399-401) and deselects everything, which closes the
// tool; in the assembly view it always shows, closes the open tool first and then leaves the view.
public sealed partial class MainWindow
{
    internal const string ExitToolTip = "Exit the current tool (Esc)", LeaveAssemblyTip = "Return to prepare view";
    private Button? returnButton;
    private string? returnTip;

    private Control CreateReturnButton(Control scene)
    {
        var label = localized.Bind(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White }, "Return", LocalizedTarget.Text);
        var arrow = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M5,0.8 L1,4.8 L5,8.8 M1,4.8 H10.5 A4,4 0 0 1 10.5,12.8 H4"), Stroke = Brushes.White,
            StrokeThickness = 1.4, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, Width = 16, Height = 14, VerticalAlignment = VerticalAlignment.Center };
        returnButton = new Button { Name = "ViewReturn", Padding = new Thickness(12, 5), CornerRadius = new CornerRadius(16), MinHeight = 0, BorderThickness = default,
            Background = Pill(0.3), IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { arrow, label } } };
        foreach (var (state, opacity) in new[] { (":pointerover", 0.15), (":pressed", 0.5) })
            returnButton.Styles.Add(new Style(x => x.OfType<Button>().Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(ContentPresenter.BackgroundProperty, Pill(opacity)) } });
        returnButton.Click += (_, _) => ReturnFromTool();
        returnButton.LayoutUpdated += (_, _) => PlaceReturnButton(scene);
        return returnButton;

        static SolidColorBrush Pill(double opacity) => new(Color.FromRgb(38, 46, 48), opacity);
    }

    private void ReturnFromTool()
    {
        if (!AssemblyViewActive) { CloseToolsAndDeselect(null); return; }
        if (assemblyActive) CloseAssemblyTool();
        else if (ActiveGizmo != GizmoKind.None) CloseGizmo();
        else if (SurfaceToolActive) CloseSurfaceTool();
        else if (PaintModeActive) SetPaintMode(false);
        else CloseAssemblyView();
        UpdateAvailability();
    }

    private void RefreshReturnButton()
    {
        if (returnButton is null) return;
        var toolOpen = ActiveGizmo != GizmoKind.None || EditToolOpen;
        returnButton.IsVisible = AssemblyViewActive || toolOpen;
        var tip = toolOpen ? ExitToolTip : LeaveAssemblyTip;
        if (tip == returnTip) return;
        returnTip = tip;
        localized.Rebind(returnButton, tip, LocalizedTarget.Tooltip);
        AutomationProperties.SetName(returnButton, LocalText.Get(tip));
    }

    /// <summary>The top of a tool panel that would go to (<paramref name="x"/>, <paramref name="y"/>) under the toolbar: below the return
    /// button when that one is there, so that the panel does not cover it.</summary>
    private double ClearOfReturnButton(double x, double y) => returnButton is { IsVisible: true } back && back.Margin.Top >= y
        && x < back.Margin.Left + back.Bounds.Width ? back.Margin.Top + back.Bounds.Height + 4 : y;

    /// <summary>Beside the toolbar when there is room, else below its left end.</summary>
    private void PlaceReturnButton(Control scene)
    {
        if (returnButton is not { IsVisible: true } button || prepareToolbar is not { IsVisible: true } toolbar
            || toolbar.TranslatePoint(default, scene) is not { } corner) return;
        var margin = corner.X >= 30 + button.Bounds.Width + 15 ? new Thickness(30, 14, 0, 0) : new Thickness(5, corner.Y + toolbar.Bounds.Height + 2, 0, 0);
        if (button.Margin != margin) button.Margin = margin;
    }
}
