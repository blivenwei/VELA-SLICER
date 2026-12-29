using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Tco.Switches;
using Vela.Desktop.ParamTips;
using Vela.Desktop.Tco;

namespace Vela.Desktop;

// The U1 switches (u1tco_*) as ordinary rows of the process pages, next to the original options they change. A row is a check
// box: it edits the current project's value (unsaved, undoable, saved with the project, the slice outdated), shows "modified"
// against this computer's default for new projects and carries the parameter hover card. The three trial switches are advanced
// rows; the debug-only tower switches show only in debug mode; the others show in every mode. Hidden while the switch list is unknown or the matrix hides the switch; any other gate
// that forbids the switch greys the box out and says why. The lane tower keeps its own row (MainWindow.LaneTowerRow.cs, debug mode).
public sealed partial class MainWindow
{
    internal static string SwitchRow(string key) => "\u0001" + key;

    internal static bool IsSwitchRowKey(string listed) =>
        listed.Length > 1 && listed[0] == '\u0001' && listed.AsSpan(1).StartsWith("u1tco_", StringComparison.Ordinal) && listed != LaneTowerRowKey;

    /// <summary>The switch keys the pages show as rows.</summary>
    internal static IEnumerable<string> SwitchRowKeys => ParameterPages.SelectMany(p => p.Groups).SelectMany(g => g.Lines)
        .Where(l => l.Keys is [var only] && IsSwitchRowKey(only)).Select(l => l.Keys[0][1..]);

    /// <summary>The visibility level of a switch row: the trial switches are "advanced", the others "simple" (every mode). The
    /// debug-only switches are "simple": debug mode alone decides whether they show.</summary>
    internal static string SwitchRowMode(string key) => TcoSwitchMatrix.IsTrial(key) ? "advanced" : "simple";

    private Control TcoSwitchRow(string key)
    {
        var model = TcoSwitchesModel;
        var label = new TextBlock { Name = "TcoSwitchLabel_" + key, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Foreground = ShellStyles.Ink, Text = TcoSwitchNames.DisplayName(key) };
        var box = new CheckBox { Name = "TcoSwitch_" + key, MinHeight = ResponsiveParameterRow.BoxHeight };
        var restore = new Button { Content = ShellStyles.Icon("undo", 14), Name = "TcoSwitchRestore_" + key, Padding = new Thickness(2), MinWidth = 20,
            VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, BorderThickness = new Thickness(0), IsVisible = false };
        restore.Classes.Add("tool");
        var note = new TextBlock { Name = "TcoSwitchNote_" + key, TextWrapping = TextWrapping.Wrap, FontSize = ShellStyles.SidebarSecondaryFontSize,
            Foreground = ShellStyles.ErrorText, IsVisible = false };
        var row = new ResponsiveParameterRow(label, box, restore, note) { Name = "TcoSwitchRow_" + key, IsVisible = false };
        // The same hover card as the option rows; the three trial switches add their picture.
        ParamTipCard.Attach(label, key, () => TcoSwitchNames.DisplayName(key), () => TcoSwitchNames.Description(key), () => TcoSwitchNames.Caution(key));
        var updating = false;
        void Sync()
        {
            var snapshot = model.Snapshot;
            var state = snapshot?.Matrix?.Find(key);
            row.IsVisible = state is not null && snapshot is not null && !TcoSwitchMatrix.IsHidden(state);
            if (state is null || snapshot is null) return;
            label.Text = TcoSwitchNames.DisplayName(key);
            updating = true;
            box.IsChecked = state.IsOn;
            box.IsEnabled = state.Gate != TcoGateStatus.Forbidden && !busy;
            updating = false;
            // The value a new project takes on this computer; the project's own value differs -> modified.
            var localDefault = TcoSwitchMatrix.LocalDefault(state.Info, snapshot.Settings.Overrides.TryGetValue(key, out var stored) ? stored : null);
            var projectValue = state.UserOverride is { } raw ? TcoSwitchMatrix.Normalize(state.Info, raw) : null;
            var modified = state.Gate != TcoGateStatus.Forbidden && projectValue is not null && projectValue != localDefault;
            var defaultText = TcoSwitchNames.State(key, localDefault);
            label.Foreground = modified ? ModifiedBrush : ShellStyles.Ink;
            if (modified) { box.Classes.Add("modified"); box.Foreground = ModifiedBrush; box.BorderBrush = ModifiedBrush; }
            else { box.Classes.Remove("modified"); box.ClearValue(TemplatedControl.ForegroundProperty); box.ClearValue(TemplatedControl.BorderBrushProperty); }
            ToolTip.SetTip(box, modified ? TcoText.Format(DefaultOnThisComputerSource, defaultText) : null);
            restore.IsVisible = modified;
            ToolTip.SetTip(restore, LocalText.Get("Click to reset current value and attach to the global value.") + " (" + defaultText + ")");
            // Only a gate that keeps the switch off is worth a line; "firmware unknown" leaves the value in effect.
            var gate = state.Gate == TcoGateStatus.Forbidden ? Tco.Switches.TcoSwitchesPanel.GateText(state, snapshot.Machine, elsewhere: true) : null;
            note.Text = gate;
            note.IsVisible = gate is not null;
        }
        box.IsCheckedChanged += (_, _) => { if (!updating) model.SetOverride(key, box.IsChecked == true ? "1" : "0"); };
        restore.Click += (_, _) => model.SetOverride(key, null);
        void OnChanged() => Dispatcher.UIThread.Post(() => { if (!closing) Sync(); });
        // As the lane tower row: inactive tabs are detached, so re-attach the subscription and read the project's value again.
        row.AttachedToVisualTree += (_, _) => { model.Changed += OnChanged; Sync(); _ = model.RefreshAsync(); };
        row.DetachedFromVisualTree += (_, _) => model.Changed -= OnChanged;
        Sync();
        if (model.Snapshot is null) _ = model.RefreshAsync();
        return row;
    }

    /// <summary>English source of the modified box's tip.</summary>
    internal const string DefaultOnThisComputerSource = "Default on this computer: %1%";

    private static void FollowRowVisibility(Control title, Panel rows)
    {
        void Update() => title.IsVisible = rows.IsVisible = rows.Children.Any(c => c.IsVisible);
        foreach (var child in rows.Children)
            child.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) Update(); };
        Update();
    }
}
