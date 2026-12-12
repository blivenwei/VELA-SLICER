using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Tco;
using Vela.Application.Tco.Switches;
using Vela.Desktop.Tco;

namespace Vela.Desktop;

// The lane tower switch as a check box at the end of the process page's prime tower group. It is a switch, not a config option: the
// box edits the same override as the "Multi-color optimization" section, so both always show the same state. Shown only in debug
// mode; outside it the slice uses the normal prime tower. Paused (owner 2026-12-11): no page lists the row and the switch is always sliced
// off; kept to come back with the lane tower work.
public sealed partial class MainWindow
{
    internal const string LaneTowerRowKey = "\u0001" + LaneComparisonView.SwitchKey;

    private Control LaneTowerRow()
    {
        var model = TcoSwitchesModel;
        var box = new CheckBox { Name = "LaneTowerSwitch", MinHeight = 26 };
        var note = new TextBlock { Name = "LaneTowerNote", FontSize = 11, Foreground = ThemePalette.Brush("#8A8A8A"), TextWrapping = TextWrapping.Wrap };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,150,22"), RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Thickness(12, 4) };
        var label = Label(TcoSwitchNames.Name(LaneComparisonView.SwitchKey));
        ToolTip.SetTip(label, TcoSwitchNames.SupportId(LaneComparisonView.SwitchKey));
        row.Children.Add(label);
        AddAt(row, box, column: 1);
        AddAt(row, note, row: 1, column: 0);
        Grid.SetColumnSpan(note, 3);
        var updating = false;
        void Sync()
        {
            var state = model.Snapshot?.Matrix?.Find(LaneComparisonView.SwitchKey);
            row.IsVisible = state is not null && !TcoSwitchMatrix.IsHidden(state);
            updating = true;
            box.IsChecked = state?.IsOn == true;
            box.IsEnabled = state is not null && state.Gate != TcoGateStatus.Forbidden && !busy;
            updating = false;
            var gate = state is not null && model.Snapshot is { } snapshot ? Tco.Switches.TcoSwitchesPanel.GateText(state, snapshot.Machine, elsewhere: true) : null;
            note.Text = gate ?? TcoText.Format("Multi-color optimization option: %1%", TcoSwitchNames.Description(LaneComparisonView.SwitchKey));
            note.Foreground = state?.Gate == TcoGateStatus.Forbidden ? ThemePalette.Brush("#C0392B") : ThemePalette.Brush("#8A8A8A");
        }
        box.IsCheckedChanged += (_, _) => { if (!updating) model.SetOverride(LaneComparisonView.SwitchKey, box.IsChecked == true ? "1" : "0"); };
        // A refresh posted before the window closed runs after it: skip it then (the window's texts are gone with it).
        void OnChanged() => Dispatcher.UIThread.Post(() => { if (!closing) Sync(); });
        // TabControl detaches inactive content. Re-entering a category must restore its live subscription and catch up with changes made
        // while the row was not on screen. The value belongs to the shown project: read it again on every attach.
        row.AttachedToVisualTree += (_, _) => { model.Changed += OnChanged; Sync(); _ = model.RefreshAsync(); };
        row.DetachedFromVisualTree += (_, _) => model.Changed -= OnChanged;
        Sync();
        if (model.Snapshot is null) _ = model.RefreshAsync();
        return row;
    }
}
