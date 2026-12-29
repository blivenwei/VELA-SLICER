using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

/// <summary>The plate's settings below the object list while its plate row is selected: bed type, print sequence, spiral vase and
/// the two filament sequence choices. Each change is one undoable plate settings step through the same path as the plate settings
/// dialog; a plate value shows the modified colour and the reset arrow that returns it to the global value.</summary>
public sealed partial class MainWindow
{
    internal const string SpiralVaseConsentText = "Enabling spiral vase sets one wall, no top layers, no infill and no supports on this plate's objects. It also disables enforced support layers, thin wall detection and reverse overhang printing, and uses traditional timelapse. Disabling spiral vase does not automatically restore these settings.";
    internal const string MixedSequenceText = "Custom filament sequences are unavailable with mixed filaments. Existing sequences are preserved.";

    internal Func<int, PlateSettingsEdit, long, Task<KernelResult>>? PlateSettingsCommitter { get; set; }
    internal Func<PlateSettingsDialog, Task<PlateSettingsEdit?>>? PlateSequenceDialogAnswer { get; set; }

    private Control CreatePlateSettingsPanel(int plateIndex)
    {
        var page = new StackPanel { Spacing = 0, Name = "PlateSettingsPanel", Margin = new Thickness(0, 4, 0, 0) };
        var tabs = new TabControl { Name = "PlateSettingsTabs", FontSize = ShellStyles.SidebarFontSize, Padding = new Thickness(0) };
        tabs.Classes.Add("parameter-tabs"); tabs.Classes.Add(SettingsControls.CheckScope);
        tabs.Items.Add(new TabItem { Header = LocalText.Get("Plate Settings"), Content = page });
        var captured = editor.GetPlateSettings(plateIndex);
        if (!captured.IsSuccess || captured.Value is not { } state)
        {
            var note = new TextBlock { Text = LocalText.Get("Plate settings are unavailable."), TextWrapping = TextWrapping.Wrap,
                Foreground = ShellStyles.MutedInk, Margin = new Thickness(24, 4, 0, 4), Name = "PlateSettingsUnavailable" };
            if (captured.Message is { Length: > 0 } reason) ToolTip.SetTip(note, LocalText.Get(reason));
            page.Children.Add(note);
            return tabs;
        }
        using var global = JsonDocument.Parse(state.GlobalConfigurationJson);
        string Global(string key) => global.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        var values = state.Values;
        var enabled = PlateSettingsAvailable;

        EnsureBedTypeSchema();
        var bedShown = values.BedType ?? Global(BedTypeKey);
        var beds = (bedTypeDefinition?.Enum ?? []).Select(v => (v.Value, Label: LocalText.Get(v.Label.Length != 0 ? v.Label : v.Value))).ToList();
        if (!beds.Any(b => b.Value == bedShown)) beds.Add((bedShown, LocalText.Get(bedShown)));
        page.Children.Add(PlateChoiceRow("PlateSettingsBedType", "Bed type", beds, bedShown, values.BedType is not null, enabled && bedTypeDefinition is not null,
            value => Commit(values with { BedType = value }), () => Commit(values with { BedType = null })));

        var sequenceShown = values.PrintSequence ?? Global("print_sequence");
        List<(string, string)> sequences = [("by layer", LocalText.Get("By layer")), ("by object", LocalText.Get("By object"))];
        if (!sequences.Any(s => s.Item1 == sequenceShown)) sequences.Add((sequenceShown, LocalText.Get(sequenceShown)));
        page.Children.Add(PlateChoiceRow("PlateSettingsPrintSequence", "Print sequence", sequences, sequenceShown, values.PrintSequence is not null, enabled,
            value => Commit(values with { PrintSequence = value }), () => Commit(values with { PrintSequence = null })));

        // Spiral vase: a check box; turning it on asks first.
        var spiralShown = values.SpiralMode ?? Global("spiral_mode") is "1" or "true";
        var spiral = new CheckBox { IsChecked = spiralShown, MinHeight = ResponsiveParameterRow.BoxHeight, Name = "PlateSettingsSpiralMode", IsEnabled = enabled };
        spiral.IsCheckedChanged += (_, _) =>
        {
            var on = spiral.IsChecked == true;
            if (on == spiralShown) return;
            PreparePlateOperation = on ? EnableSpiralAsync() : Commit(values with { SpiralMode = false });
            async Task EnableSpiralAsync()
            {
                if (!await Confirm(LocalText.Get("Spiral vase"), LocalText.Get(SpiralVaseConsentText))) { spiral.IsChecked = spiralShown; return; }
                await CommitPlateSettingsAsync(plateIndex, values with { SpiralMode = true }, state.SceneRevision);
            }
        };
        page.Children.Add(PlateRow("Spiral vase", spiral, values.SpiralMode is not null, enabled, () => Commit(values with { SpiralMode = null })));

        List<(string, string)> modes = [("Auto", LocalText.Get("Auto")), ("Customize", LocalText.Get("Customize"))];
        var sequenceEnabled = enabled && !state.HasMixedFilaments;
        var first = PlateChoiceRow("PlateSettingsFirstLayerSequence", "First layer filament sequence", modes, values.FirstLayerOrder.Count > 0 ? "Customize" : "Auto",
            values.FirstLayerOrder.Count > 0, sequenceEnabled,
            value => value == "Auto" ? Commit(values with { FirstLayerOrder = [] }) : CustomizeAsync(PlateSettingsDialog.PlateSequenceOnly.FirstLayer),
            () => Commit(values with { FirstLayerOrder = [] }));
        var other = PlateChoiceRow("PlateSettingsOtherLayersSequence", "Other layers filament sequence", modes, values.OtherLayers.Count > 0 ? "Customize" : "Auto",
            values.OtherLayers.Count > 0, sequenceEnabled,
            value => value == "Auto" ? Commit(values with { OtherLayers = [] }) : CustomizeAsync(PlateSettingsDialog.PlateSequenceOnly.OtherLayers),
            () => Commit(values with { OtherLayers = [] }));
        page.Children.Add(first); page.Children.Add(other);
        if (state.HasMixedFilaments) { ToolTip.SetTip(first, LocalText.Get(MixedSequenceText)); ToolTip.SetTip(other, LocalText.Get(MixedSequenceText)); }
        return tabs;

        Task Commit(PlateSettingsEdit edit) => PreparePlateOperation = CommitPlateSettingsAsync(plateIndex, edit, state.SceneRevision);

        async Task CustomizeAsync(PlateSettingsDialog.PlateSequenceOnly which)
        {
            var snapshot = editor.Document.Snapshot();
            var dialog = new PlateSettingsDialog(state, [], FilamentSlots.Colours(snapshot.ConfigurationJson), FilamentSlots.Count(snapshot.ConfigurationJson), which);
            var edit = PlateSequenceDialogAnswer is { } answer ? await answer(dialog) : await ShowWorkspaceDialogAsync<PlateSettingsEdit?>(dialog);
            // Cancelled: nothing changes and the row shows "Auto" again.
            if (edit is null) { if (!closing) RefreshProcessObjectDetails(force: true); return; }
            await CommitPlateSettingsAsync(plateIndex, values with { FirstLayerOrder = edit.FirstLayerOrder, OtherLayers = edit.OtherLayers }, state.SceneRevision);
        }
    }

    /// <summary>A label, a list of choices and the reset arrow while the plate has its own value.</summary>
    private Control PlateChoiceRow(string name, string label, IReadOnlyList<(string Value, string Label)> choices, string shown, bool own, bool enabled,
        Func<string, Task> choose, Func<Task> reset)
    {
        var items = choices.Select(c => new ComboBoxItem { Content = c.Label, Tag = c.Value }).ToList();
        var combo = new ComboBox { ItemsSource = items, SelectedItem = items.FirstOrDefault(x => (string)x.Tag! == shown), MinHeight = ResponsiveParameterRow.BoxHeight, Height = ResponsiveParameterRow.BoxHeight,
            Padding = new Thickness(6, 0), VerticalContentAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch,
            Name = name, IsEnabled = enabled };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: string value } && value != shown) PreparePlateOperation = choose(value);
        };
        return PlateRow(label, combo, own, enabled, () => PreparePlateOperation = reset());
    }

    /// <summary>Wide enough for the longest bed type name ("Textured PEI Plate").</summary>
    internal const double PlateFieldWidth = 190;

    private Control PlateRow(string label, Control editor, bool own, bool enabled, Action reset)
    {
        var text = new TextBlock { Text = LocalText.Get(label), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Foreground = own ? ModifiedBrush : ShellStyles.Ink };
        Button? restore = null;
        if (own)
        {
            if (editor is TemplatedControl styled) { styled.Foreground = ModifiedBrush; styled.BorderBrush = ModifiedBrush; }
            restore = new Button { Content = ShellStyles.Icon("undo", 14), Name = "Restore_" + editor.Name, Padding = new Thickness(2), MinWidth = 20,
                VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, BorderThickness = new Thickness(0), IsEnabled = enabled };
            restore.Classes.Add("tool");
            ToolTip.SetTip(restore, LocalText.Get("Click to reset current value and attach to the global value."));
            restore.Click += (_, _) => reset();
        }
        return new ResponsiveParameterRow(text, editor, restore, null, PlateFieldWidth);
    }

    /// <summary>One plate settings step: the edit against the revision it was read at (a changed scene cancels it).</summary>
    private async Task CommitPlateSettingsAsync(int index, PlateSettingsEdit edit, long revision)
    {
        if (closing) return;
        var result = await ApplyPlateSettingsAsync(index, edit, revision);
        if (closing || result.IsSuccess) return;
        RefreshProcessObjectDetails(force: true);
        await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Plate);
    }

    /// <summary>The plate settings step itself; a success redraws the scene. A failure (a changed scene included) goes back to the
    /// caller: the panel shows it in a dialog, the command line's plate.rename in its reply.</summary>
    private async Task<KernelResult> ApplyPlateSettingsAsync(int index, PlateSettingsEdit edit, long revision)
    {
        if (!PlateSettingsAvailable || editor.Document.Revision != revision) return new(ErrorCode.Cancelled, "Scene changed while editing plate settings.");
        KernelResult result;
        busy = true; UpdateAvailability();
        try { result = await (PlateSettingsCommitter is { } commit ? commit(index, edit, revision) : editor.SetPlateSettingsAsync(index, edit, revision)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return result;
        if (result.IsSuccess) { RefreshScene(); status.Text = ""; }
        else UpdateAvailability();
        return result;
    }
}
