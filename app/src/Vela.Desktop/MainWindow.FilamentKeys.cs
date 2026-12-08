using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Application;

namespace Vela.Desktop;

// A digit sets the filament of the selected objects and parts, as Bambu Studio GLCanvas3D (on_set_color_timer) and
// GUI_ObjectList set_extruder_for_selected_items. Plain 0-9 only (Ctrl + digit picks a view, SceneViewport.ViewKeys.cs); every
// digit restarts a 500 ms timer and the number is taken when it runs out, so 1 then 2 is filament 12; a 0 starting a sequence
// is filament 10 at once. A number above the filament count does nothing. While a painting tool is open its digits stay its
// own (MainWindow.Paint.cs); a text box keeps its digits.
public sealed partial class MainWindow
{
    internal const int FilamentKeyDelayMilliseconds = 500;
    private DispatcherTimer? filamentKeyTimer;
    private int filamentKeyValue = -1;
    internal Task? FilamentKeyOperation { get; private set; }
    internal Control CliWorkspaceRoot => workspaceRoot;

    private bool TryHandleFilamentKey(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || !IsPresentationActive || IsPreviewMode || PaintModeActive) return false;
        var digit = e.Key is >= Key.D0 and <= Key.D9 ? e.Key - Key.D0 : e.Key is >= Key.NumPad0 and <= Key.NumPad9 ? e.Key - Key.NumPad0 : -1;
        if (digit < 0) return false;
        if (DialogOwner.FocusManager?.GetFocusedElement() is TextBox || e.Source is TextBox
            || e.Source is Avalonia.Visual source && source.GetVisualAncestors().OfType<TextBox>().Any()) return false;
        e.Handled = true;
        var timer = filamentKeyTimer ??= CreateFilamentKeyTimer();
        var startsSequence = filamentKeyValue < 0 || !timer.IsEnabled;
        if (startsSequence && digit == 0)
        {
            timer.Stop(); filamentKeyValue = -1;
            FilamentKeyOperation = SetFilamentFromKeys(10);
            return true;
        }
        filamentKeyValue = startsSequence ? digit : filamentKeyValue * 10 + digit;
        timer.Stop(); timer.Start();
        return true;
    }

    private DispatcherTimer CreateFilamentKeyTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FilamentKeyDelayMilliseconds) };
        timer.Tick += (_, _) => FinishFilamentKeys();
        return timer;
    }

    /// <summary>The typed number, when there is one (Bambu on_set_color_timer).</summary>
    internal void FinishFilamentKeys()
    {
        filamentKeyTimer?.Stop();
        var value = filamentKeyValue;
        filamentKeyValue = -1;
        if (value > 0) FilamentKeyOperation = SetFilamentFromKeys(value);
    }

    /// <summary>Nothing above the filament count; a selected height range row takes the number itself, the "Layers" row nothing;
    /// otherwise the selection as the menu's "Change filament" (an instance stands for its object, parts and modifiers only, one
    /// undo step).</summary>
    internal Task SetFilamentFromKeys(int filament)
    {
        if (closing || PaintModeActive || IsPreviewMode) return Task.CompletedTask;
        if (filament > FilamentSlots.Count(editor.Document.Snapshot().ConfigurationJson))
            return Task.CompletedTask;
        if (ActiveLayerRow() is { } layer)
        {
            if (layer.Range < 0) return Task.CompletedTask;
            return LayerRangeOperation = EditLayerRangesAsync(layer.Object, table => layer.Range < table.Count
                ? LayerRangeRules.SetConfig(table, layer.Range, new Dictionary<string, string?> { ["extruder"] = filament.ToString(CultureInfo.InvariantCulture) })
                : null);
        }
        var selection = editor.Selection;
        if (!selection.IsEmpty && AssemblyModelShown) return SetAssemblyModelFilamentAsync(selection, filament);
        return selection.IsEmpty ? Task.CompletedTask : SetSelectionFilamentAsync(selection, filament);
    }
}
