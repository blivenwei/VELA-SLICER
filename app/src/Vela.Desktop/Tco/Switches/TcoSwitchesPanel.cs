using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Tco.Switches;
using Vela.Contracts;

namespace Vela.Desktop.Tco.Switches;

/// <summary>Settings panel: printer facts, calibration data, and one row per native switch with a plain-language name, a risk
/// badge, an "edited"/"unavailable" tag, the editor and a one-sentence description. Internal keys only appear in tooltips.
/// Editing a row changes only the user override.</summary>
public sealed class TcoSwitchesPanel : UserControl, IDisposable
{
    private static readonly IBrush Muted = ThemePalette.Brush("#666666");
    private static readonly IBrush Warning = ThemePalette.Brush("#B35900");
    private static readonly IBrush Caution = ThemePalette.Brush("#7A6200");
    private static readonly (TcoFactoryTableChoice Value, string Label)[] TableChoices =
    [
        (TcoFactoryTableChoice.Automatic, "Automatic"), (TcoFactoryTableChoice.Official, "Official firmware"), (TcoFactoryTableChoice.PaxxStock, "Paxx (standard speed)"),
        (TcoFactoryTableChoice.PaxxBalanced, "Paxx Balanced"), (TcoFactoryTableChoice.PaxxAggressive, "Paxx Aggressive"),
    ];
    private static readonly (TcoFirmwareFamily Value, string Label)[] Families =
        [(TcoFirmwareFamily.Unknown, "Not set"), (TcoFirmwareFamily.Official, "Official firmware"), (TcoFirmwareFamily.Paxx, "Paxx firmware")];
    private static readonly (bool? Value, string Label)[] HotendChoices = [(null, "Not set"), (true, "Yes"), (false, "No")];

    private readonly TcoSwitchesViewModel model;
    private readonly StackPanel body;
    private readonly Expander expander;
    private bool rendering, disposed;

    public TcoSwitchesPanel(TcoSwitchesViewModel model)
    {
        Dispatcher.UIThread.VerifyAccess();
        this.model = model;
        Name = "TcoSwitchesPanel"; FontFamily = ShellStyles.SourceFont; FontSize = 12;
        // Shared label column: the printer and calibration grids line up whatever the language.
        body = new StackPanel { Spacing = 4, Margin = new Thickness(12, 2) };
        Grid.SetIsSharedSizeScope(body, true);
        expander = new Expander { Header = "Multi-color optimization", HorizontalAlignment = HorizontalAlignment.Stretch, Content = body };
        expander.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty && expander.IsExpanded && !disposed) _ = model.RefreshAsync(); };
        Content = expander;
        model.Changed += OnChanged;
        Render();
    }

    public TcoSwitchesViewModel Model => model;
    public object? Header { get => expander.Header; set => expander.Header = value; }
    public bool IsExpanded { get => expander.IsExpanded; set => expander.IsExpanded = value; }

    public void RefreshLanguage() { if (!disposed) Render(); }

    private void OnChanged()
    {
        if (disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) Render(); else Dispatcher.UIThread.Post(Render);
    }

    private static string T(string source) => TcoText.Get(source);

    private void Render()
    {
        if (disposed) return;
        rendering = true;
        try
        {
            body.Children.Clear();
            if (model.Error is { } error) AddProblem(T("Could not read the options."), error);
            if (model.Snapshot is not { } snapshot) { body.Children.Add(Line(T("Reading the options…"), Muted)); return; }
            RenderMachine(snapshot);
            RenderTable(snapshot);
            if (snapshot.CatalogError is { } catalogError)
                AddProblem(TcoText.Format("Options unavailable: %1%. All options stay off.", CatalogCause(catalogError.ErrorCode)), catalogError.Message);
            if (snapshot.Matrix is { } matrix)
            {
                // Not released switches are hidden: sliced off, stored override kept, no row. So is a shelved switch outside debug mode.
                var shown = matrix.Switches.Where(s => !TcoSwitchMatrix.IsHidden(s, snapshot.DebugMode)).ToArray();
                if (shown.Length != 0) body.Children.Add(Heading(T("Options")));
                foreach (var state in shown) body.Children.Add(Row(state, snapshot.Machine));
            }
        }
        finally { rendering = false; }
    }

    private void RenderMachine(TcoSwitchSnapshot snapshot)
    {
        var s = snapshot.Settings;
        var family = Combo("TcoSwitchesFirmwareFamily", Families.Select(f => T(f.Label)), Array.FindIndex(Families, f => f.Value == s.FirmwareFamily),
            i => model.SetFirmwareFamily(Families[i].Value));
        var version = new TextBox { Name = "TcoSwitchesFirmwareVersion", Text = s.FirmwareVersion ?? "", Width = 110, Watermark = T("e.g. 2.0.0") };
        Commit(version, model.SetFirmwareVersion);
        var hotends = Combo("TcoSwitchesIndependentHotends", HotendChoices.Select(h => T(h.Label)), Array.FindIndex(HotendChoices, h => h.Value == s.IndependentHotends),
            i => model.SetIndependentHotends(HotendChoices[i].Value));
        ToolTip.SetTip(hotends, T("Choose Yes when every print head has its own heater (the U1 does)."));
        body.Children.Add(Heading(T("Your printer")));
        body.Children.Add(Line(T("Some options depend on the printer's firmware and print heads. Fill these in; those options stay off until you do."), Muted));
        body.Children.Add(Settings((T("Firmware"), family), (T("Firmware version"), version), (T("Each head heats on its own"), hotends)));
    }

    private static Grid Settings(params (string Label, Control Control)[] rows)
    {
        var grid = new Grid { Name = "TcoSwitchesSettings" };
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "TcoLabel" });
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (int i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = Label(rows[i].Label);
            label.Margin = new Thickness(0, 2, 8, 2);
            rows[i].Control.Margin = new Thickness(0, 2);
            rows[i].Control.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetRow(label, i); Grid.SetRow(rows[i].Control, i); Grid.SetColumn(rows[i].Control, 1);
            grid.Children.Add(label); grid.Children.Add(rows[i].Control);
        }
        return grid;
    }

    private void AddProblem(string summary, string? detail)
    {
        body.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, Foreground = Warning, FontWeight = FontWeight.SemiBold });
        if (!string.IsNullOrWhiteSpace(detail))
            body.Children.Add(new TextBlock { Text = TcoText.Format("(%1%)", detail), TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 10 });
    }

    internal static string TableCause(ErrorCode code) => code switch
    {
        ErrorCode.IoError => T("the slicing engine's calibration files could not be read"),
        ErrorCode.ConfigurationInvalid => T("the calibration data is missing or damaged"),
        ErrorCode.Unsupported => T("the chosen calibration data is not included"),
        _ => TcoText.Format("read error (%1%)", code.ToString()),
    };

    internal static string CatalogCause(ErrorCode code) => code switch
    {
        ErrorCode.NativeUnavailable => T("the slicing engine is not loaded"),
        ErrorCode.Unsupported or ErrorCode.InvalidArgument => T("this slicing engine has no options list"),
        ErrorCode.Busy => T("the slicing engine is busy, try again shortly"),
        ErrorCode.WorkerExited => T("the slicing engine stopped"),
        ErrorCode.ProtocolMismatch => T("the options list does not fit this version"),
        _ => TcoText.Format("read error (%1%)", code.ToString()),
    };

    internal static string TableText(TcoTableReason reason) => reason switch
    {
        TcoTableReason.Manual => T("Using the calibration data you chose."),
        TcoTableReason.NeverConnected => T("Using the standard calibration data until the firmware is set above."),
        TcoTableReason.NoFamilyTable => T("No calibration data for this firmware yet: using the standard data, so head change times are estimates."),
        TcoTableReason.SpeedsUnknown => T("Picked by firmware. Connect the printer once so its speed settings can be read; until then head change times are estimates."),
        TcoTableReason.ByFamily => T("Picked automatically for your firmware."),
        TcoTableReason.Exact => T("Picked automatically to match your printer's speed settings."),
        _ => T("No calibration data matches your printer exactly: using the closest, so head change times are estimates."),
    };

    private void RenderTable(TcoSwitchSnapshot snapshot)
    {
        var choice = Combo("TcoSwitchesTableChoice", TableChoices.Select(t => T(t.Label)), Array.FindIndex(TableChoices, t => t.Value == snapshot.Settings.TableChoice),
            i => model.SetTableChoice(TableChoices[i].Value));
        ToolTip.SetTip(choice, T("Head change timings measured for each firmware and speed setting. Automatic picks the one for your printer."));
        body.Children.Add(Settings((T("Calibration data"), choice)));
        if (snapshot.Table is { } table)
        {
            var line = Line(TableText(table.Kind), table.Estimated ? Warning : Muted);
            line.Name = "TcoSwitchesTableNote";
            ToolTip.SetTip(line, table.Table.FileName);
            body.Children.Add(line);
        }
        else if (snapshot.TableError is { } tableError)
            AddProblem(TcoText.Format("Calibration data unavailable: %1%. Slicing uses the built-in values and leaves all options off.", TableCause(tableError.ErrorCode)), tableError.Message);
    }

    /// <summary>Actionable sentence for one gate issue. The firmware facts are entered in this panel: "above" here, the section's
    /// name when shown elsewhere.</summary>
    internal static string GateText(TcoGateIssue issue, TcoMachineCapabilities machine, bool elsewhere = false) => issue switch
    {
        TcoGateIssue.FirmwareUnknown => T(elsewhere ? "Set your printer's firmware in the Multi-color optimization section to use this." : "Set your printer's firmware above to use this."),
        TcoGateIssue.FirmwareVersionUnknown => T(elsewhere ? "Enter your printer's firmware version in the Multi-color optimization section to use this."
            : "Enter your printer's firmware version above to use this."),
        TcoGateIssue.FirmwareTooOld => TcoText.Format("Needs firmware %1% or newer (yours: %2%). Update the printer firmware to use this.",
            TcoSwitchMatrix.MinimumFirmwareVersion.ToString(3), machine.FirmwareVersion ?? "?"),
        TcoGateIssue.HotendShared => T("Not available: this printer has a print head without its own heater."),
        TcoGateIssue.NotImplemented => T(NotImplementedText),
        TcoGateIssue.NotReleased => T(NotReleasedText),
        TcoGateIssue.NotU1 => T("Made for the Snapmaker U1: off for other printers."),
        _ => T(elsewhere ? "Set \"Each head heats on its own\" to Yes in the Multi-color optimization section to use this."
            : "Set \"Each head heats on its own\" to Yes above to use this."),
    };

    /// <summary>English source of the note on a switch that does not change the print file yet.</summary>
    internal const string NotImplementedText = "Not implemented yet: turning it on does not change the print file.";

    /// <summary>English source of the note on a switch the product does not release.</summary>
    internal const string NotReleasedText = "Not available. Without a prime tower, every head change leaves a blob and strings where printing resumes. Use the prime tower for multi-color prints.";

    private static string LockedOffText(string key) => TcoSwitchMatrix.IsNotReleased(key) ? NotReleasedText : NotImplementedText;

    internal static string? GateText(TcoSwitchState state, TcoMachineCapabilities machine, bool elsewhere = false)
        => state.GateIssues.IsDefaultOrEmpty ? null : string.Join(" ", state.GateIssues.Select(i => GateText(i, machine, elsewhere)));

    internal static string? NoteText(TcoSwitchState state, TcoMachineCapabilities machine) => state.NoteKind switch
    {
        TcoSwitchNoteKind.OverrideBlocked => TcoText.Format("Your setting is not applied. %1%", GateText(state, machine) ?? ""),
        TcoSwitchNoteKind.OverrideInvalid => TcoText.Format("\"%1%\" is not a valid value and was ignored.", state.UserOverride ?? ""),
        TcoSwitchNoteKind.UnknownClass => null,  // the "New" badge says it
        _ => null,
    };

    private Control Row(TcoSwitchState state, TcoMachineCapabilities machine)
    {
        var info = state.Info;
        // Not implemented yet, or not released: shown disabled with one plain note; the stored override stays as it is and the slice
        // sends it off.
        bool lockedOff = TcoSwitchMatrix.IsLockedOff(info.Key);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        var title = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock { Name = "TcoSwitchName_" + info.Key, Text = TcoSwitchNames.Name(info.Key), TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        ToolTip.SetTip(name, TcoSwitchNames.SupportId(info.Key));
        title.Children.Add(name);
        var (badge, badgeTip) = TcoSwitchNames.Badge(info.RiskClass);
        title.Children.Add(Chip("TcoSwitchBadge_" + info.Key, badge, BadgeBrush(info.RiskClass), badgeTip));
        if (state.Source == TcoSwitchSource.User)
            title.Children.Add(Chip("TcoSwitchEdited_" + info.Key, T("Edited"), ThemePalette.Brush("#2F6FB3"), T("You changed this option. Choose Auto (or clear the box) to go back to the default.")));
        else if (state.Source == TcoSwitchSource.Gate)
            title.Children.Add(Chip("TcoSwitchUnavailable_" + info.Key, T("Unavailable"), Warning,
                lockedOff ? T(LockedOffText(info.Key)) : T("This option cannot be used with the printer described above.")));
        grid.Children.Add(title);
        var editor = Editor(state);
        editor.VerticalAlignment = VerticalAlignment.Top; editor.Margin = new Thickness(6, 0, 0, 0);
        if (lockedOff) editor.IsEnabled = false;
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        var panel = new StackPanel { Name = "TcoSwitch_" + info.Key, Spacing = 1, Children = { grid } };
        var description = Line(TcoSwitchNames.Description(info.Key), Muted);
        description.Name = "TcoSwitchDescription_" + info.Key;
        panel.Children.Add(description);
        if (!lockedOff && TcoSwitchNames.Caution(info.Key) is { } caution) panel.Children.Add(Line(caution, Caution));
        var gate = GateText(state, machine);
        var note = lockedOff ? null : NoteText(state, machine);
        if (note is not null) panel.Children.Add(Line(note, Warning));
        else if (gate is not null) panel.Children.Add(Line(gate, state.Gate == TcoGateStatus.Forbidden ? Warning : Muted));
        return panel;
    }

    private static IBrush BadgeBrush(TcoRiskClass risk) => risk switch
    {
        TcoRiskClass.A => ThemePalette.Brush("#2E7D32"), TcoRiskClass.B => ThemePalette.Brush("#9A6700"), TcoRiskClass.C => ThemePalette.Brush("#B23B3B"), _ => ThemePalette.Brush("#666666"),
    };

    private static Border Chip(string name, string text, IBrush brush, string tip)
    {
        var tag = new Border
        {
            Name = name, BorderBrush = brush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 0),
            Margin = new Thickness(0, 1, 4, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = text, Foreground = brush, FontSize = 10 },
        };
        ToolTip.SetTip(tag, tip);
        return tag;
    }

    private Control Editor(TcoSwitchState state)
    {
        var key = state.Info.Key;
        if (state.Info.IsBool)
        {
            // A locked-off switch (not implemented / not released) shows what the slice really uses (Off); the stored override stays on disk.
            int index = TcoSwitchMatrix.IsLockedOff(key) ? 2
                : TcoSwitchMatrix.Normalize(state.Info, state.UserOverride ?? "") switch { "1" => 1, "0" => 2, _ => 0 };
            // "Auto" shows what the default currently is; the effective value is the selected item.
            bool autoOn = state.Source == TcoSwitchSource.Default ? state.IsOn : state.Info.RiskClass == TcoRiskClass.A && state.Gate == TcoGateStatus.Allowed;
            string[] items = [TcoText.Format("Auto (%1%)", autoOn ? TcoSwitchNames.On : TcoSwitchNames.Off), TcoSwitchNames.On, TcoSwitchNames.Off];
            return Combo("TcoSwitchEdit_" + key, items, index, i => model.SetOverride(key, i switch { 1 => "1", 2 => "0", _ => null }));
        }
        var box = new TextBox { Name = "TcoSwitchEdit_" + key, Text = state.UserOverride ?? "", Width = 80, Watermark = TcoText.Format("Default %1%", state.Info.Default) };
        Commit(box, text => model.SetOverride(key, text));
        return box;
    }

    private ComboBox Combo(string name, IEnumerable<string> items, int selected, Action<int> changed)
    {
        var combo = new ComboBox { Name = name, ItemsSource = items.ToArray(), SelectedIndex = Math.Max(0, selected), MinWidth = 70 };
        combo.SelectionChanged += (_, _) => { if (!rendering && !disposed && combo.SelectedIndex >= 0) changed(combo.SelectedIndex); };
        return combo;
    }

    private void Commit(TextBox box, Action<string?> commit)
    {
        string? last = box.Text;
        void Apply() { if (rendering || disposed || box.Text == last) return; last = box.Text; commit(box.Text); }
        box.LostFocus += (_, _) => Apply();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Apply(); };
    }

    private static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 6, 0, 0) };
    private static TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
    private static TextBlock Line(string text, IBrush brush) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = brush, FontSize = 11 };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.Changed -= OnChanged;
    }
}
