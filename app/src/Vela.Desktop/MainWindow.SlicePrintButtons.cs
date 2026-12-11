using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
namespace Vela.Desktop;

/// <summary>Two split buttons right of the notebook tabs: [v|Slice plate] and [v|Print plate]. The arrow opens a menu that only
/// selects the action and relabels the button; the label part runs it. Neither choice is remembered.</summary>
public sealed partial class MainWindow
{
    internal enum SliceAction { SlicePlate, SliceAll }
    internal enum PrintAction { PrintPlate, ExportGcode }
    internal SliceAction SliceSelection { get; private set; } = SliceAction.SlicePlate;
    internal PrintAction PrintSelection { get; private set; } = PrintAction.PrintPlate;
    internal Button? SliceOptionButton { get; private set; }
    internal Button? PrintOptionButton { get; private set; }
    internal Popup? SideMenu { get; private set; }

    internal static string SliceLabel(SliceAction action) => action == SliceAction.SliceAll ? "Slice all" : "Slice plate";
    internal static string PrintLabel(PrintAction action) => action == PrintAction.ExportGcode ? "Export G-code file" : "Print plate";

    /// <summary>"Print plate" is the upload to the printer (upload only), Export G-code file the existing export; there is no
    /// .gcode.3mf export, so that entry is left out rather than shown doing nothing.</summary>
    internal static readonly PrintAction[] PrintActions = [PrintAction.PrintPlate, PrintAction.ExportGcode];
    /// <summary>Every plate keeps its own result, so Slice all slices the plates without one in turn (EditorSession.SliceAllAsync).</summary>
    internal static readonly SliceAction[] SliceActions = [SliceAction.SliceAll, SliceAction.SlicePlate];

    /// <summary>The label part of a split button: text left at 15, extra size 38 x 10, a 12 corner on the right only; Body_14 is 11 pt
    /// on Windows.</summary>
    private Button SideLabelButton(string source, string name)
    {
        var button = new Button { Name = name, Padding = new Thickness(14, 5, 4, 5), MinHeight = 36, CornerRadius = new CornerRadius(8, 0, 0, 8),
            HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 15, FontWeight = Avalonia.Media.FontWeight.Bold };
        button.Classes.Add(SideClass);
        return localized.Bind(button, source, LocalizedTarget.Content);
    }

    /// <summary>The arrow part: 24 x 24, the corner on the left, icon offset 2.</summary>
    private static Button SideOptionButton(string name)
    {
        var arrow = new Avalonia.Controls.Shapes.Path { Data = Avalonia.Media.Geometry.Parse("M 0,0 L 4,4 L 8,0"),
            Stroke = name == "PrintOptionButton" ? ShellStyles.Ink : Avalonia.Media.Brushes.White, StrokeThickness = 1.6,
            Width = 10, Height = 6, Stretch = Avalonia.Media.Stretch.Uniform };
        var button = new Button { Name = name, Content = arrow, Padding = new Thickness(4, 0, 8, 0),
            MinWidth = 28, MinHeight = 36, CornerRadius = new CornerRadius(0, 8, 8, 0), VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        button.Classes.Add(SideClass);
        return button;
    }

    internal const string SideClass = "side";

    /// <summary>Arrow left of the label, 1 + 1 px apart on the notebook colour.</summary>
    private static Control SplitButton(Button option, Button label)
    {
        // Two real buttons rather than one continuous surface: selecting a scope must remain possible while its action is unavailable.
        label.Classes.Add("split-action"); option.Classes.Add("split-action");
        var print = label.Name == "PrintPlateButton";
        label.MinWidth = print ? 96 : 92;
        var divider = new Border { Width = 1, Height = 20, Background = ShellStyles.Surface,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var surface = new Border { Name = label.Name + "Surface", Background = ShellStyles.Accent, CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center, Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0,
                Children = { label, divider, option } } };
        // Both split buttons look the same: orange with white text while their action can run, grey with faded ink text while it
        // cannot. After a slice Print plate turns orange and Slice plate greys; the arrow stays usable.
        void Sync()
        {
            var enabled = label.IsEffectivelyEnabled;
            surface.Background = enabled ? ShellStyles.Accent : SliceDisabledSurface;
            var stroke = enabled ? Avalonia.Media.Brushes.White : SliceDisabledStroke;
            divider.Background = stroke;
            if (option.Content is Avalonia.Controls.Shapes.Shape arrow) arrow.Stroke = stroke;
        }
        label.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Input.InputElement.IsEffectivelyEnabledProperty) Sync(); };
        Sync();
        return surface;
    }

    // The same colours as the Print plate split button.
    internal static readonly Avalonia.Media.IBrush SliceDisabledSurface = ShellStyles.Outline;
    internal static readonly Avalonia.Media.IBrush SliceDisabledStroke = ShellStyles.Ink;

    private Control CreateSliceSplitButton()
    {
        SliceOptionButton = SideOptionButton("SliceOptionButton");
        localized.Bind(SliceOptionButton, "Choose slicing scope", LocalizedTarget.Tooltip);
        SliceOptionButton.Click += (_, _) => OpenSideMenu(sliceButton, SliceActions, a => SliceLabel(a), a => "Slice" + a + "MenuItem", SelectSliceAction);
        return SplitButton(SliceOptionButton, sliceButton);
    }

    private Control CreatePrintSplitButton(Button print)
    {
        PrintOptionButton = SideOptionButton("PrintOptionButton");
        localized.Bind(PrintOptionButton, "Choose output action", LocalizedTarget.Tooltip);
        PrintOptionButton.Click += (_, _) => OpenSideMenu(print, PrintActions, a => PrintLabel(a), a => a + "MenuItem", SelectPrintAction);
        return SplitButton(PrintOptionButton, print);
    }

    /// <summary>Under the label button, left edges aligned, one corner-less side button per entry, all as wide as the widest. In
    /// the window's overlay layer: it stays inside the main window like the button it belongs to.</summary>
    private void OpenSideMenu<T>(Button anchor, IReadOnlyList<T> actions, Func<T, string> label, Func<T, string> name, Action<T> select)
    {
        if (closing) return;
        SideMenu?.Close();
        var list = new StackPanel();
        foreach (var action in actions)
        {
            var item = SideLabelButton(label(action), name(action));
            item.Classes.Add("side-menu-item");
            item.CornerRadius = new CornerRadius(0); item.HorizontalAlignment = HorizontalAlignment.Stretch;
            item.Click += (_, _) => { select(action); SideMenu?.Close(); };
            list.Children.Add(item);
        }
        // attached directly to the split button, without a gap
        var popup = new Popup { Child = list, PlacementTarget = anchor, Placement = PlacementMode.BottomEdgeAlignedLeft, VerticalOffset = 0,
            IsLightDismissEnabled = true, ShouldUseOverlayLayer = true };
        popup.Closed += (_, _) => { if (ReferenceEquals(SideMenu, popup)) SideMenu = null; sideMenuHost.Children.Remove(popup); };
        sideMenuHost.Children.Add(popup);
        SideMenu = popup;
        popup.Open();
    }

    // The popups need a logical parent; a zero-size panel in the notebook row holds them.
    private readonly Panel sideMenuHost = new() { Width = 0, Height = 0 };

    /// <summary>The label and mode change, the enabled state is recomputed; nothing is sliced.</summary>
    internal void SelectSliceAction(SliceAction action)
    {
        SliceSelection = action;
        localized.Rebind(sliceButton, SliceLabel(action), LocalizedTarget.Content);
        UpdateAvailability();
    }

    internal void SelectPrintAction(PrintAction action)
    {
        PrintSelection = action;
        if (printButton is null) return;
        localized.Rebind(printButton, PrintLabel(action), LocalizedTarget.Content);
        if (action == PrintAction.PrintPlate) localized.Rebind(printButton, UploadTip, LocalizedTarget.Tooltip);
        else localized.Rebind(printButton, "Export G-code file", LocalizedTarget.Tooltip);
        UpdateAvailability();
    }

    /// <summary>Never while slicing; Slice plate also not while the plate's result is still valid. Slice plate slices the active
    /// plate (EditorSession.ActivePlateIndex), Slice all every plate without a current result.</summary>
    private bool SliceEnabled => !busy && !closing && !CutToolActive && !SurfaceToolActive && !AssemblyToolActive
        && editor.Meshes.Count > 0 && configuration.ValueKind == System.Text.Json.JsonValueKind.Object
        && configuration.EnumerateObject().Any() && HasComposedConfiguration
        && (SliceSelection == SliceAction.SliceAll || editor.CurrentSlice is null)
        // The plate failed its pre-slice check or the Cool Steel Plate refuses a filament of the plate (official MainFrame.cpp 2028-2045);
        // Slice all skips such plates.
        && (SliceSelection == SliceAction.SliceAll ? !AllPlatesBlocked : !ActivePlateBlocked);

    /// <summary>Both actions need the current owned slice: an edit moves the scene revision and the slice stops being current, so
    /// the button goes grey again.</summary>
    private bool PrintEnabled => !busy && !closing && editor.CurrentSlice is not null && !ActivePlateBlocked;

    private Task RunSliceSelection() => Slice();

    /// <summary>The state is checked again on the click, then the selected action runs.</summary>
    private async Task RunPrintSelection()
    {
        RefreshUploadAvailability();
        if (!PrintEnabled) return;
        if (PrintSelection == PrintAction.ExportGcode) await ExportGcode();
        else await OpenPrintPreprocessAsync();
    }
}
