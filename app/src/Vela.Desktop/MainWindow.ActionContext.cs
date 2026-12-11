using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;

namespace Vela.Desktop;

public sealed partial class MainWindow
{

    private string ActivePlateScope => string.Format(CultureInfo.CurrentCulture, LocalText.Get("Plate {0}"), editor.ActivePlateIndex + 1);

    private string CurrentResultExplanation()
    {
        var availability = editor.GetPlateResultAvailability(editor.ActivePlateIndex);
        return availability.State switch
        {
            PlateResultAvailabilityState.Current => LocalText.Get("Current slice is ready."),
            PlateResultAvailabilityState.Stale when availability.Changes.HasFlag(PlateResultChange.Tco)
                => LocalText.Get("Multi-color settings or other inputs changed. Slice again before output."),
            PlateResultAvailabilityState.Stale => LocalText.Get("Model or settings changed. Slice again before output."),
            _ => LocalText.Get("No complete slice is available for this plate.")
        };
    }

    private void RefreshActionContext()
    {
        var plate = ActivePlateScope;
        var scope = SliceSelection == SliceAction.SliceAll ? LocalText.Get("All plates") : plate;
        var common = closing ? LocalText.Get("This project is closing.") : busy ? LocalText.Get("Wait for the current operation to finish.")
            : StretchToolActive ? LocalText.Get("Apply or cancel the local stretch before continuing.")
            : CutToolActive ? LocalText.Get("Apply or cancel the cut before continuing.") : null;
        var sliceReason = common ?? (editor.Meshes.Count == 0 ? LocalText.Get("Add a model to slice.")
            : !HasComposedConfiguration ? LocalText.Get("Select a printer and print settings first.")
            : (SliceSelection == SliceAction.SliceAll ? AllPlatesBlocked : ActivePlateBlocked) ? BlockedReasonText ?? LocalText.Get(BedRefusedFallback)
            : !SliceEnabled ? LocalText.Get("This plate already has a current slice.") : LocalText.Get("Ready to slice."));
        var outputReason = common ?? (ActivePlateBlocked && editor.CurrentSlice is not null ? BlockedReasonText ?? LocalText.Get(BedRefusedFallback) : CurrentResultExplanation());
        var sliceTip = WorkspaceTabTitle + " · " + scope + "\n" + sliceReason;
        var outputTip = WorkspaceTabTitle + " · " + plate + "\n" + outputReason
            + (PrintEnabled && PrintSelection == PrintAction.PrintPlate ? "\n" + LocalText.Get(UploadTip) : "");
        ToolTip.SetTip(sliceButton, sliceTip);
        ToolTip.SetShowOnDisabled(sliceButton, true);
        if (SliceOptionButton is { } sliceOption) ToolTip.SetTip(sliceOption, LocalText.Get("Choose slicing scope") + "\n" + sliceTip);
        if (printButton is { } output) { ToolTip.SetTip(output, outputTip); ToolTip.SetShowOnDisabled(output, true); }
        if (PrintOptionButton is { } printOption) ToolTip.SetTip(printOption, LocalText.Get("Choose output action") + "\n" + outputTip);
        if (exportMenuItem is { } export) { ToolTip.SetTip(export, outputTip); ToolTip.SetShowOnDisabled(export, true); }
    }
}
