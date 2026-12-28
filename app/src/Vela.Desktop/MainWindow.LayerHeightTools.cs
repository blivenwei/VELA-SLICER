using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;
public sealed partial class MainWindow
{
    private Button? layerHeightButton;
    private Border? layerHeightPanel;
    private Slider? layerHeightDetail, layerHeightSmoothing;
    private TextBlock? layerHeightFeedback;
    private long layerHeightRevision;
    private SceneSelection? layerHeightSelection;
    private bool layerHeightReset, layerHeightApplying;

    private Button CreateLayerHeightButton(Panel host)
    {
        var button = layerHeightButton = Tool("toolbar_variable_layer_height", "Variable layer height", size: 32);
        button.Name = "VariableLayerHeightButton";
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(localized.Bind(new TextBlock { FontWeight = FontWeight.Bold }, "Variable layer height", LocalizedTarget.Text));
        body.Children.Add(localized.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap }, "Detail", LocalizedTarget.Text));
        layerHeightDetail = new Slider { Minimum = 0, Maximum = 1, Value = .5, SmallChange = .05, MinWidth = 240 };
        body.Children.Add(layerHeightDetail);
        body.Children.Add(localized.Bind(new TextBlock(), "Smoothing", LocalizedTarget.Text));
        layerHeightSmoothing = new Slider { Minimum = 0, Maximum = 10, Value = 0, TickFrequency = 1, IsSnapToTickEnabled = true };
        body.Children.Add(layerHeightSmoothing);
        layerHeightFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk };
        body.Children.Add(layerHeightFeedback);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        // Each of the three carries a name: the command line presses a button by its name, and their texts are no names (other panels
        // have an "Apply" too, and the text follows the language).
        static Button Named(Button button, string name) { button.Name = name; return button; }
        actions.Children.Add(Named(TextButton("Auto", () => { layerHeightReset = false; layerHeightFeedback.Text = LocalText.Get("Apply to generate the adaptive layer-height profile."); return Task.CompletedTask; }), "VariableLayerHeightAuto"));
        actions.Children.Add(Named(TextButton("Reset", () => { layerHeightReset = true; layerHeightFeedback.Text = LocalText.Get("Apply to restore the default layer-height profile."); return Task.CompletedTask; }), "VariableLayerHeightReset"));
        actions.Children.Add(Named(TextButton("Apply", () => ModelEditOperation = ApplyLayerHeightToolAsync()), "VariableLayerHeightApply"));
        body.Children.Add(actions);
        layerHeightPanel = new Border { Child = body, Width = 320, Padding = new Thickness(16), CornerRadius = new CornerRadius(10),
            Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1),
            Name = "VariableLayerHeightPanel", IsVisible = false };
        // under its icon as Bambu's dialog
        host.Children.Add(AnchoredToolPanelLayer("VariableLayerHeightLayer", layerHeightPanel, () => layerHeightButton));
        EventHandler<Avalonia.Interactivity.RoutedEventArgs>? open = null;
        open = (sender, args) =>
        {
            if (layerHeightPanel.IsVisible) { CloseLayerHeightTool(); return; }
            if (!OpenAfterTransformFlush(() => open!(sender, args))) return;
            if (!CloseOtherModelTools(ModelToolOwner.LayerHeight, () => open!(sender, args))) return;
            if (SurgerySelectionReason(true) is { } reason) { status.Text = reason; return; }
            CloseGizmo(); CloseCutPanel();
            layerHeightRevision = editor.Document.Revision; layerHeightSelection = editor.Selection; layerHeightReset = false;
            layerHeightFeedback.Text = LocalText.Get("Apply to generate the adaptive layer-height profile.");
            layerHeightPanel.IsVisible = true;
        };
        button.Click += open;
        return button;
    }
    private async Task ApplyLayerHeightToolAsync()
    {
        if (layerHeightApplying || layerHeightRevision != editor.Document.Revision || !Equals(layerHeightSelection, editor.Selection)) { CloseLayerHeightTool(); return; }
        if (SurgerySelectionReason(true) is { } reason) { status.Text = reason; return; }
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess) return;
        layerHeightApplying = true; busy = true; UpdateAvailability();
        KernelResult result;
        try
        {
            var (detail, smoothing, reset) = (layerHeightDetail!.Value, (int)Math.Round(layerHeightSmoothing!.Value), layerHeightReset);
            result = await SceneWorkAsync(ApplyingEditText, () => editor.ApplyLayerHeightAsync(detail, smoothing, reset));
        }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { layerHeightApplying = false; busy = false; }
        if (closing) return;
        if (!result.IsSuccess)
        {
            Vela.Application.Diagnostics.AppLog.Warning("ui-error", "LayerHeight failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
            var failure = OperationFailureText.Explain(SceneOperation.LayerHeight, result.ErrorCode, result.Message);
            layerHeightFeedback!.Text = failure.Reason + "\n" + failure.Suggestion; UpdateAvailability(); return;
        }
        layerHeightPanel!.IsVisible = false;
        ApplySceneChange();
        if (IsPresentationActive) status.Text = LocalText.Get("Variable layer height");
    }
    private void RefreshLayerHeightAvailability()
    {
        if (layerHeightButton is not null)
        {
            var reason = EngineReason("layer-height-model", null) ?? SurgerySelectionReason(true);
            layerHeightButton.IsEnabled = reason is null;
            // the item's additional tooltip "Please select single object." when the selection is the cause
            if (reason is not null && EngineReason("layer-height-model", null) is null && !busy && !closing && !IsPreviewMode && !PaintModeActive)
                reason = LocalText.Get("Please select single object.");
            ToolTip.SetTip(layerHeightButton, LocalText.Get("Variable layer height") + (reason is null ? "" : ":\n" + reason));
            ToolTip.SetShowOnDisabled(layerHeightButton, true);
        }
        if (layerHeightPanel?.IsVisible == true && (layerHeightRevision != editor.Document.Revision || !Equals(layerHeightSelection, editor.Selection) || SurgerySelectionReason(true) is not null)) CloseLayerHeightTool();
    }
    private void CloseLayerHeightTool() { if (!layerHeightApplying && layerHeightPanel is not null) { layerHeightPanel.IsVisible = false; ReleaseHeldTower(); } }
    private bool TryHandleLayerHeightToolKey(Key key)
    {
        if (key != Key.Escape || layerHeightPanel?.IsVisible != true) return false;
        CloseLayerHeightTool(); return true;
    }
}
