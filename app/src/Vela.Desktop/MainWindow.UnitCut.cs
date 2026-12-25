using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.ContextMenus;

namespace Vela.Desktop;

// The four unit conversion rows of the object, part and multi-selection menus and Invalidate cut info of the object menu. Each
// runs on the scene card at the lower right (cancellable until the engine commits), one operation at a time, one undo step.
public sealed partial class MainWindow
{
    /// <summary>Test seams: the conversion and invalidate commands (default EditorSession.ConvertUnitsAsync / InvalidateCutAsync).</summary>
    internal Func<UnitConversion, CancellationToken, Task<KernelResult>>? UnitConverter { get; set; }
    internal Func<CancellationToken, Task<KernelResult>>? CutInvalidator { get; set; }

    /// <summary>The unit rows (each when it applies to the selection and the engine serves the conversion) and Invalidate cut info
    /// (when the selection touches a cut object).</summary>
    private ContextMenuFacts UnitCutFacts(ContextMenuFacts facts)
    {
        var scene = editor.Document.Snapshot().Geometry?.Json;
        var selection = editor.Selection;
        var served = editor.UnitConversionServed;
        var free = !busy && !closing && !editor.IsSlicing;
        bool Applies(UnitConversion c) => served && EditorSession.UnitConversionApplies(scene, selection, c);
        return facts with
        {
            CanConvertFromInches = Applies(UnitConversion.FromInches),
            CanRestoreToInches = Applies(UnitConversion.ToInches),
            CanConvertFromMeters = Applies(UnitConversion.FromMeters),
            CanRestoreToMeters = Applies(UnitConversion.ToMeters),
            CanConvertUnits = free,
            IsCutObject = EditorSession.SelectionHasCutObject(scene, selection),
            CanInvalidateCut = free && editor.InvalidateCutServed,
        };
    }

    /// <summary>A unit row on the current selection. One undo step, on the scene card.</summary>
    internal async Task ConvertUnitsFromMenuAsync(UnitConversion conversion)
    {
        if (busy || closing) return;
        await RunVolumeEditAsync(ct => (UnitConverter ?? editor.ConvertUnitsAsync)(conversion, ct), SceneOperation.UnitConversion);
    }

    /// <summary>Every object of the same cut. One undo step, on the scene card.</summary>
    internal async Task InvalidateCutFromMenuAsync()
    {
        if (busy || closing) return;
        await RunVolumeEditAsync(ct => (CutInvalidator ?? editor.InvalidateCutAsync)(ct), SceneOperation.InvalidateCut);
    }
}
