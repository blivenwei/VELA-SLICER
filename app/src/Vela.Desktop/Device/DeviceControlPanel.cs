using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Device;
using Vela.Application.Device.Control;
using static Vela.Desktop.Device.DeviceVisuals;

namespace Vela.Desktop.Device;

/// <summary>Right column of the device page: machine (bed, chamber, fans, bed lift row), motion (XY jog wheel with home) and tool
/// heads (head tabs joined to the selected head's panel, filament slots per head). Every control asks the command gate whether its
/// command is allowed now; a refused one is dimmed with the reason as tooltip. Values with a box are sent with Enter (clamped
/// first). The page owns the one selected head.</summary>
internal sealed class DeviceControlPanel : UserControl
{
    /// <summary>U1 kinematics: X/Y move the toolhead, Z moves the bed. Z homes to its maximum (the bed's lowest point) and Z 0 is the
    /// bed against the nozzle, so "bed up" is Z− and "bed down" is Z+.</summary>
    public const bool BedUpIsZMinus = true;
    // Two groups of rows in a wrap panel: side by side when wide enough, else stacked. Columns size to content and the groups share
    // widths, so a value such as "80 °C" is never cut.
    private readonly WrapPanel rows = new() { Name = "DeviceControlRows", Orientation = Orientation.Horizontal };
    private readonly Grid[] halves = [ControlGroup("DeviceControlRows_0"), ControlGroup("DeviceControlRows_1")];
    private readonly Button[] tabs = new Button[PrinterStatusSnapshot.MaximumHeads];
    private readonly Dictionary<string, TextBlock> values = new(StringComparer.Ordinal);
    private readonly List<(Control Control, Func<DeviceCommand?> Command)> gated = [];
    private readonly TextBlock status = new() { Name = "DeviceCommandStatus", FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private readonly Button[] slots = new Button[PrinterStatusSnapshot.MaximumHeads];
    private readonly Border bedNote, xyNote;
    private readonly TextBlock bedNoteText = new() { Name = "DeviceBedNoteText", FontSize = 12, Foreground = Ink, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock xyNoteText = new() { Name = "DeviceXyNoteText", FontSize = 12, Foreground = Ink, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border speedNote;
    private PrinterStatusSnapshot? last;
    private PrinterLimits? limits;
    private int selected;
    private int pendingSpeedLevel = -1;
    private long pendingSpeedUntil;

    public Button HomeButton { get; }
    public IReadOnlyList<(char Axis, double Distance, Button Button)> JogButtons { get; }
    public Button ExtrudeButton { get; } = ActionButton("DeviceExtrude");
    public Button RetractButton { get; } = ActionButton("DeviceRetract");
    public Button LoadButton { get; } = ActionButton("DeviceLoad");
    public Button UnloadButton { get; } = ActionButton("DeviceUnload");
    public TextBox HeadTarget { get; } = Editor("DeviceHeadTargetEdit");
    public Button BedHomeButton { get; } = NoteButton("DeviceBedHome");
    public Button XyHomeButton { get; } = NoteButton("DeviceXyHome");
    public event Action<int>? FilamentSlotClicked;
    public TextBox BedTarget { get; } = Editor("DeviceTargetEdit_heater_bed");
    public TextBox SpeedEdit { get; } = Editor("DeviceSpeedEdit");
    /// <summary>Bambu's speed button (StatusPanel m_switch_speed): the printer's speed, opens <see cref="SpeedPopup"/>.</summary>
    public Button SpeedLevelsButton { get; } = new()
    {
        Name = "DeviceSpeedLevels", Padding = new Thickness(6, 1, 4, 1), MinWidth = 0, MinHeight = 0, HorizontalAlignment = HorizontalAlignment.Right,
        Background = ThemePalette.Brush("#F2F3F3"), BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
    };
    public Popup SpeedPopup { get; } = new() { Name = "DeviceSpeedPopup", Placement = PlacementMode.Bottom, IsLightDismissEnabled = true, VerticalOffset = 6 };
    public SpeedStepControl SpeedSteps { get; } = new(DeviceCommandGate.SpeedLevels, (int)DeviceCommandGate.StandardSpeedPercent,
        LocalText.Get("This only takes effect during printing"), LocalText.Get("Standard", "speed-level"));
    private readonly TextBlock speedStepsNote = new() { Name = "DeviceSpeedStepsNote", FontSize = 11, Foreground = AmberText, TextWrapping = TextWrapping.Wrap, MaxWidth = 380, IsVisible = false };
    public TextBox PartFanEdit { get; } = Editor("DeviceFanEdit_part");
    public TextBox ChamberFanEdit { get; } = Editor("DeviceFanEdit_cavity");
    public Button LedToggle { get; } = new()
    {
        Name = "DeviceLedToggle", Padding = new Thickness(8, 1), MinWidth = 46, MinHeight = 0, FontSize = 11, HorizontalContentAlignment = HorizontalAlignment.Center,
        Background = ThemePalette.Brush("#F2F3F3"), BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
    };
    public event Action<DeviceCommand>? CommandRequested;
    public event Action<int>? HeadPicked;
    public int SelectedHead => selected;

    public DeviceControlPanel()
    {
        Grid.SetIsSharedSizeScope(rows, true);
        rows.Children.Add(halves[0]);
        rows.Children.Add(halves[1]);
        AddRow(0, 0, "monitor_bed_temp", LocalText.Get("Bed"), "DeviceControl_bed", BedTarget, "°C");
        AddRow(0, 1, "monitor_speed", LocalText.Get("Speed"), "DeviceControl_speed", SpeedEdit, "%", SpeedButton);
        AddRow(1, 0, "monitor_frame_temp", LocalText.Get("Chamber"), "DeviceControl_chamber", null, null);
        AddRow(1, 1, "monitor_fan", LocalText.Get("Part fan"), "DeviceControl_fan", PartFanEdit, "%");
        AddRow(2, 0, "monitor_lamp_on", LocalText.Get("Lamp"), "DeviceControl_led", LedToggle, null);
        AddRow(2, 1, "monitor_fan", LocalText.Get("Chamber fan"), "DeviceControl_cavity_fan", ChamberFanEdit, "%");
        OnEnter(BedTarget, v => DeviceCommand.SetTemperature("heater_bed", Math.Clamp(v, 0, limits?.For("heater_bed")?.MaxTemp ?? 0)));
        OnEnter(HeadTarget, v =>
        {
            string heater = PrinterStatusSnapshot.HeaterObjectOf(selected);
            return DeviceCommand.SetTemperature(heater, Math.Clamp(Math.Round(v), 0, limits?.For(heater)?.MaxTemp ?? 0));
        });
        OnEnter(SpeedEdit, v => DeviceCommand.SetSpeedFactor(Math.Clamp(v, DeviceCommandGate.MinimumSpeedPercent, DeviceCommandGate.MaximumSpeedPercent)));
        OnEnter(PartFanEdit, v => DeviceCommand.SetFan(PartFanOf(Math.Max(0, last?.ActiveHead ?? 0)), Math.Clamp(v, 0, 100) / 100));
        OnEnter(ChamberFanEdit, v => DeviceCommand.SetFan("fan_generic cavity_fan", Math.Clamp(v, 0, 100) / 100));
        LedToggle.Click += (_, _) => CommandRequested?.Invoke(LedCommand());
        gated.Add((BedTarget, () => DeviceCommand.SetTemperature("heater_bed", 1)));
        // Checked with a heating value: the box stays usable during a print; switching the printing head off is refused on Enter.
        gated.Add((HeadTarget, () => DeviceCommand.SetTemperature(PrinterStatusSnapshot.HeaterObjectOf(selected), 1)));
        gated.Add((SpeedEdit, () => DeviceCommand.SetSpeedFactor(DeviceCommandGate.StandardSpeedPercent)));
        gated.Add((SpeedLevelsButton, () => DeviceCommand.SetSpeedFactor(DeviceCommandGate.StandardSpeedPercent)));
        SpeedLevelsButton.Click += (_, _) => SpeedPopup.IsOpen = !SpeedPopup.IsOpen;
        SpeedPopup.PlacementTarget = SpeedLevelsButton;
        string fasterText = LocalText.Get("Faster than sliced: may exceed the filament's maximum flow and under-extrude; acceleration does not change.");
        speedStepsNote.Text = fasterText;
        SpeedPopup.Child = new Border
        {
            Name = "DeviceSpeedPopupBody", Background = ThemePalette.Brush("#EEEEEE"), BorderBrush = ThemePalette.Brush("#D3D3D3"), BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 8), Child = new StackPanel { Spacing = 2, Children = { SpeedSteps, speedStepsNote } },
        };
        SpeedSteps.Picked += index =>
        {
            pendingSpeedLevel = index;
            pendingSpeedUntil = Environment.TickCount64 + 3000; // StatusPanel's speed_lvl_timeout hold: later polls may still show the old speed
            CommandRequested?.Invoke(DeviceCommand.SetSpeedFactor(DeviceCommandGate.SpeedLevels[index]));
        };
        SpeedSteps.ShownChanged += () => speedStepsNote.IsVisible = SpeedSteps.Shown >= 0 && DeviceCommandGate.SpeedLevels[SpeedSteps.Shown] > DeviceCommandGate.StandardSpeedPercent;
        speedNote = new Border
        {
            Name = "DeviceSpeedNote", IsVisible = false, Background = AmberBackground, BorderBrush = AmberBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 5),
            Child = SpeedNoteBody(fasterText),
        };
        gated.Add((PartFanEdit, () => DeviceCommand.SetFan(PartFanOf(Math.Max(0, last?.ActiveHead ?? 0)), 0)));
        gated.Add((ChamberFanEdit, () => DeviceCommand.SetFan("fan_generic cavity_fan", 0)));
        gated.Add((LedToggle, LedCommand));

        var jogs = new List<(char, double, Button)>();
        var wheel = new Panel { Width = 124, Height = 124, Name = "DeviceJogWheel", HorizontalAlignment = HorizontalAlignment.Center };
        wheel.Children.Add(new Ellipse { Width = 124, Height = 124, Fill = ThemePalette.Brush("#F2F3F3"), Stroke = CardBorder, StrokeThickness = 1 });
        wheel.Children.Add(new Ellipse { Width = 76, Height = 76, Fill = ShellStyles.Surface, Stroke = CardBorder, StrokeThickness = 1, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        // Outer ring ±10 mm, inner ring ±1 mm; screen up = +Y, right = +X.
        foreach (var (axis, sign, dx, dy, angle) in new[] { ('Y', 1, 0, -1, 0), ('Y', -1, 0, 1, 180), ('X', 1, 1, 0, 90), ('X', -1, -1, 0, 270) })
            foreach (var (distance, radius) in new[] { (10.0, 49.0), (1.0, 26.0) })
            {
                var button = JogButton(axis, sign * distance, angle, distance >= 10);
                button.RenderTransform = new TranslateTransform(dx * radius, dy * radius);
                wheel.Children.Add(button);
                jogs.Add((axis, sign * distance, button));
            }
        HomeButton = new Button
        {
            Name = "DeviceHome", Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
            Background = ShellStyles.Surface, BorderBrush = CardBorder, BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Content = ShellStyles.Icon("monitor_axis_home", 24),
        };
        wheel.Children.Add(HomeButton);
        wheel.Children.Add(new TextBlock { Text = "Y", FontSize = 10, Foreground = Muted, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(26, 2, 0, 0) });
        wheel.Children.Add(new TextBlock { Text = "X", FontSize = 10, Foreground = Muted, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 26, 3, 0) });

        // Up = toward the nozzle = Z− on the U1 (BedUpIsZMinus).
        var bedRow = new StackPanel { Name = "DeviceBedRow", Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (up, step) in new[] { (true, 10.0), (true, 1.0), (false, 1.0), (false, 10.0) })
        {
            double z = (up == BedUpIsZMinus ? -1 : 1) * step;
            var button = BedButton(JogName('Z', z), up, step);
            if (bedRow.Children.Count == 2)
                bedRow.Children.Add(new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0), Spacing = 0,
                    Children = { ShellStyles.Icon("monitor_bed_temp", 16), Center(Label(LocalText.Get("Bed"), Muted, 11)) },
                });
            bedRow.Children.Add(button);
            jogs.Add(('Z', z, button));
            ToolTip.SetTip(button, Format(LocalText.Get(up ? "Bed up {0} mm" : "Bed down {0} mm"), step.ToString(CultureInfo.InvariantCulture)));
        }
        JogButtons = jogs;
        foreach (var (axis, distance, button) in jogs)
        {
            button.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Jog(axis, distance));
            gated.Add((button, () => DeviceCommand.Jog(axis, distance)));
        }
        HomeButton.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Home());
        gated.Add((HomeButton, DeviceCommand.Home));

        BedHomeButton.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Home());
        XyHomeButton.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Home());
        gated.Add((BedHomeButton, DeviceCommand.Home));
        gated.Add((XyHomeButton, DeviceCommand.Home));
        bedNote = Note("DeviceBedNote", bedNoteText, BedHomeButton);
        xyNote = Note("DeviceXyNote", xyNoteText, XyHomeButton);

        var tabStrip = new Grid { Name = "DeviceHeadTabs", ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 3 };
        for (int head = 0; head < tabs.Length; head++)
        {
            int pick = head;
            var tab = new Button
            {
                Name = "DeviceHeadTab_" + head.ToString(CultureInfo.InvariantCulture), Padding = new Thickness(4, 6), MinWidth = 0, MinHeight = 0,
                CornerRadius = new CornerRadius(6, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            tab.Click += (_, _) => HeadPicked?.Invoke(pick);
            tabs[head] = tab;
            Grid.SetColumn(tab, head); tabStrip.Children.Add(tab);
        }
        ExtrudeButton.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Extrude(selected, 10));
        RetractButton.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Extrude(selected, -10));
        LoadButton.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Load(selected, false));
        UnloadButton.Click += (_, _) => CommandRequested?.Invoke(DeviceCommand.Unload(selected, false));
        gated.Add((ExtrudeButton, () => DeviceCommand.Extrude(selected, 10)));
        gated.Add((RetractButton, () => DeviceCommand.Extrude(selected, -10)));
        // Load / unload ask first (MainWindow), so they are checked as confirmed.
        gated.Add((LoadButton, () => DeviceCommand.Load(selected, true)));
        gated.Add((UnloadButton, () => DeviceCommand.Unload(selected, true)));
        var target = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { ShellStyles.Icon("monitor_nozzle_temp", 16), Label(LocalText.Get("Target"), Muted, 12), HeadTarget, Label("°C", Muted, 11) } };
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 6, RowSpacing = 6 };
        foreach (var (button, column, row) in new[] { (RetractButton, 0, 0), (ExtrudeButton, 1, 0), (LoadButton, 0, 1), (UnloadButton, 1, 1) })
        { Grid.SetColumn(button, column); Grid.SetRow(button, row); actions.Children.Add(button); }
        var selectedArea = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14 };
        selectedArea.Children.Add(target);
        Grid.SetColumn(actions, 1); selectedArea.Children.Add(actions);
        var headPanel = new Border
        {
            Name = "DeviceHeadPanel", BorderBrush = Accent, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(0, 0, 6, 6),
            Padding = new Thickness(10), Background = Selected, Child = selectedArea,
        };

        var slotGrid = new Grid { Name = "DeviceFilamentSlots", ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 8 };
        for (int head = 0; head < slots.Length; head++)
        {
            int pick = head;
            var slot = new Button
            {
                Name = "DeviceSlot_" + head.ToString(CultureInfo.InvariantCulture), Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            slot.Click += (_, _) => { HeadPicked?.Invoke(pick); FilamentSlotClicked?.Invoke(pick); };
            slots[head] = slot;
            Grid.SetColumn(slot, head); slotGrid.Children.Add(slot);
        }

        var bedLift = new StackPanel
        {
            Name = "DeviceBedLift", Spacing = 6,
            Children = { Label(LocalText.Get("Bed lift"), Muted, 12), bedRow, bedNote },
        };
        var machine = Card(LocalText.Get("Machine", "device-region"), new StackPanel
        {
            Margin = new Thickness(12, 10), Spacing = 10,
            Children = { rows, speedNote, new Border { Height = 1, Background = CardBorder }, bedLift },
        }, "DeviceMachineCard");
        var motion = Card(LocalText.Get("Motion", "device-region"), new StackPanel { Margin = new Thickness(12, 8), Spacing = 8, Children = { wheel, xyNote } }, "DeviceMotionCard");
        var toolHeads = Card(LocalText.Get("Tool heads", "device-region"), new StackPanel
        {
            Margin = new Thickness(12, 10), Spacing = 10,
            Children =
            {
                new StackPanel { Children = { tabStrip, headPanel } },
                Label(LocalText.Get("Filaments"), Muted, 12), slotGrid,
            },
        }, "DeviceToolHeadsCard");
        var statusBox = new Border { Margin = new Thickness(2, 0), Child = status };
        Content = new StackPanel { Name = "DeviceControlCard", Spacing = 10, Children = { machine, motion, toolHeads, statusBox } };
        ApplyGate(_ => GateDecision.Refuse(GateRefusal.Disconnected, ""));
    }

    private DeviceCommand LedCommand() => last is { Leds.IsDefaultOrEmpty: false } s
        ? DeviceCommand.SetLed(s.Leds[0].Name, s.Leds[0].White is > 0.001 ? 0 : 1)
        : DeviceCommand.SetLed(PrinterStatusSnapshot.LedObjects[0], 1);

    private static Grid SpeedNoteBody(string text)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        grid.Children.Add(Label("!", AmberText, 13, FontWeight.Bold));
        var body = new TextBlock { Name = "DeviceSpeedNoteText", Text = text, FontSize = 12, Foreground = Ink, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(body, 1); grid.Children.Add(body);
        return grid;
    }

    private Control SpeedButton(TextBlock value)
    {
        SpeedLevelsButton.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 3,
            Children =
            {
                value,
                new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M0,0 L4,4 L8,0"), Stroke = Muted, StrokeThickness = 1.4, Width = 8, Height = 5, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        return new Panel { Children = { SpeedLevelsButton, SpeedPopup } };
    }

    private void AddRow(int row, int column, string icon, string label, string name, Control? editor, string? unit, Func<TextBlock, Control>? wrapValue = null)
    {
        var grid = halves[column];
        while (grid.RowDefinitions.Count <= row) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        const int c = 0;
        var image = ShellStyles.Icon(icon, 16);
        var key = Label(label, Muted);
        var value = Label("—", Ink, 12, FontWeight.SemiBold, name);
        value.HorizontalAlignment = HorizontalAlignment.Right;
        void Put(Control control, int col) { Grid.SetRow(control, row); Grid.SetColumn(control, col); grid.Children.Add(control); }
        Put(image, c); Put(key, c + 1); Put(wrapValue?.Invoke(value) ?? value, c + 2);
        if (editor is not null) Put(editor, c + 3);
        if (unit is not null) Put(Label(unit, Muted, 11), c + 4);
        values[name] = value;
    }

    private static Grid ControlGroup(string name)
    {
        var grid = new Grid { Name = name, RowSpacing = 6, ColumnSpacing = 6, Margin = new Thickness(0, 0, 16, 6) };
        foreach (var part in new[] { "Icon", "Label", "Value", "Editor", "Unit" })
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "DeviceControl" + part });
        return grid;
    }

    private static TextBox Editor(string name) => new()
    {
        Name = name, Width = 46, MinWidth = 0, Height = 24, MinHeight = 0, Padding = new Thickness(4, 2), FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Right,
        VerticalContentAlignment = VerticalAlignment.Center,
    };

    private static Button ActionButton(string name) => new()
    {
        Name = name, Padding = new Thickness(4, 4), MinWidth = 0, MinHeight = 0, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center, Background = ThemePalette.Brush("#F2F3F3"), BorderBrush = CardBorder, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
    };

    /// <summary>Enter sends the typed value (clamped to the allowed range, shown in the box); Escape restores the
    /// printer's value. Nothing is sent on focus loss.</summary>
    private void OnEnter(TextBox box, Func<double, DeviceCommand> command)
    {
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus(); Render(last, limits, selected); return; }
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            { SetStatus(RefusalText(GateRefusal.InvalidValue), true); return; }
            var c = command(value);
            box.Text = (c.Kind == DeviceCommandKind.SetFan ? c.Value * 100 : c.Value).ToString("0", CultureInfo.InvariantCulture);
            CommandRequested?.Invoke(c);
        };
    }

    private static TextBlock Center(TextBlock block) { block.HorizontalAlignment = HorizontalAlignment.Center; return block; }

    private static Avalonia.Controls.Shapes.Path Arrow(bool outer, double angle) => new()
    {
        Data = Geometry.Parse(outer ? "M0,9 L6,2 L12,9 M0,14 L6,7 L12,14" : "M1,9 L6,3 L11,9"), Stroke = Ink, StrokeThickness = 1.6,
        StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, Width = 12, Height = 15, Stretch = Stretch.None,
        RenderTransform = new RotateTransform(angle), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private static Button JogButton(char axis, double distance, double angle, bool outer) => new()
    {
        Name = JogName(axis, distance), Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, Content = Arrow(outer, angle),
    };

    private static Button BedButton(string name, bool up, double step) => new()
    {
        Name = name, Height = 32, MinWidth = 64, MinHeight = 0, Padding = new Thickness(6, 0), FontSize = 12,
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        Background = ThemePalette.Brush("#F2F3F3"), BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4,
            // distance in mm - no axis signs.
            Children = { ShellStyles.Icon(up ? "monitor_bed_up" : "monitor_bed_down", 18), Label(step.ToString(CultureInfo.InvariantCulture) + " mm", Ink, 12) },
        },
    };

    /// <summary>"DeviceJog_Xp10", "DeviceJog_Zm1", …</summary>
    public static string JogName(char axis, double distance) => "DeviceJog_" + axis + (distance > 0 ? "p" : "m") + Math.Abs(distance).ToString(CultureInfo.InvariantCulture);

    public static string ToolLabel(int head) => Format(LocalText.Get("Tool {0}"), head + 1);

    public void ApplyGate(Func<DeviceCommand, GateDecision> check)
    {
        foreach (var (control, command) in gated)
        {
            var decision = command() is { } c ? check(c) : GateDecision.Refuse(GateRefusal.UnknownTarget, "");
            bool on = decision.Allowed;
            if (control.IsEnabled != on) control.IsEnabled = on;
            if (control == SpeedLevelsButton && !on) SpeedPopup.IsOpen = false;
            control.Opacity = on ? 1 : 0.45;
            ToolTip.SetTip(control, on ? Tip(control) : RefusalText(decision.Refusal));
        }
        Explain(check);
    }

    private void Explain(Func<DeviceCommand, GateDecision> check)
    {
        var bed = check(DeviceCommand.Jog('Z', BedUpIsZMinus ? -1 : 1));
        var bedDown = check(DeviceCommand.Jog('Z', BedUpIsZMinus ? 1 : -1));
        var xy = check(DeviceCommand.Jog('X', 1));
        var xyBack = check(DeviceCommand.Jog('X', -1));
        static bool Off(GateDecision a, GateDecision b) => !a.Allowed && !b.Allowed && a.Refusal is not (GateRefusal.AtAxisLimit or GateRefusal.Disconnected or GateRefusal.Stale);
        Show(bedNote, bedNoteText, BedHomeButton, Off(bed, bedDown) ? bed.Refusal : null, LocalText.Get("Bed lift needs homing first."));
        Show(xyNote, xyNoteText, XyHomeButton, Off(xy, xyBack) ? xy.Refusal : null, LocalText.Get("Moving the toolhead needs homing first."));
    }

    private static void Show(Border note, TextBlock text, Button home, GateRefusal? refusal, string notHomed)
    {
        note.IsVisible = refusal is not null;
        if (refusal is not { } r) return;
        text.Text = r == GateRefusal.NotHomed ? notHomed : RefusalText(r);
        home.IsVisible = r == GateRefusal.NotHomed;
    }

    private static Border Note(string name, TextBlock text, Button button)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        var icon = Label("!", AmberText, 13, FontWeight.Bold);
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(button, 2); grid.Children.Add(button);
        return new Border
        {
            Name = name, IsVisible = false, Background = AmberBackground, BorderBrush = AmberBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 5), Child = grid,
        };
    }

    private static Button NoteButton(string name) => new()
    {
        Name = name, Padding = new Thickness(10, 2), MinWidth = 0, MinHeight = 0, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { ShellStyles.Icon("monitor_axis_home", 16), Label(LocalText.Get("Home", "device-action"), Ink, 12) } },
    };

    private string? Tip(Control control)
    {
        if (control == HomeButton) return LocalText.Get("Home all axes");
        if (control == SpeedLevelsButton) return LocalText.Get("Choose a print speed level");
        if (control is TextBox) return LocalText.Get("Type a value and press Enter");
        foreach (var (axis, distance, button) in JogButtons)
            if (button == control)
                return axis == 'Z'
                    ? Format(LocalText.Get((distance < 0) == BedUpIsZMinus ? "Bed up {0} mm" : "Bed down {0} mm"), Math.Abs(distance).ToString(CultureInfo.InvariantCulture))
                    : axis + " " + (distance > 0 ? "+" : "−") + Math.Abs(distance).ToString(CultureInfo.InvariantCulture) + " mm";
        return null;
    }

    public void SetStatus(string text, bool error) { status.Text = text; status.Foreground = error ? RedText : Muted; }

    public void Render(PrinterStatusSnapshot? state, PrinterLimits? printerLimits, int selectedHead)
    {
        last = state;
        limits = printerLimits;
        selected = Math.Clamp(selectedHead, 0, PrinterStatusSnapshot.MaximumHeads - 1);
        RenderTabs(state);
        var bed = state?.Heater("heater_bed");
        values["DeviceControl_bed"].Text = bed is null ? "—" : Degrees(bed.Temperature) + " °C"; // the target is in the box
        values["DeviceControl_chamber"].Text = state?.ChamberTemperature is { } chamber ? Degrees(chamber) + " °C" : "—";
        values["DeviceControl_speed"].Text = state?.SpeedFactor is { } speed ? SpeedPercent(speed) : "—";
        RenderSpeedLevel(state?.SpeedFactor);
        var partFan = state is null ? null : state.Fan(PartFanOf(Math.Max(0, state.ActiveHead)));
        values["DeviceControl_fan"].Text = partFan?.Speed is { } p ? Percent(p) : "—";
        values["DeviceControl_cavity_fan"].Text = state?.Fan("fan_generic cavity_fan")?.Speed is { } c ? Percent(c) : "—";
        var led = state is null || state.Leds.IsDefaultOrEmpty ? null : state.Leds[0];
        values["DeviceControl_led"].Text = led?.White is { } w ? (w > 0.001 ? LocalText.Get("On") + (w < 0.999 ? " " + Percent(w) : "") : LocalText.Get("Off")) : "—";
        LedToggle.Content = led?.White is > 0.001 ? LocalText.Get("Turn off") : LocalText.Get("Turn on");
        Fill(BedTarget, bed?.Target);
        Fill(HeadTarget, state?.Heater(PrinterStatusSnapshot.HeaterObjectOf(selected))?.Target);
        Fill(SpeedEdit, state?.SpeedFactor * 100);
        Fill(PartFanEdit, partFan?.Speed * 100);
        Fill(ChamberFanEdit, state?.Fan("fan_generic cavity_fan")?.Speed * 100);
        string tool = ToolLabel(selected);
        RetractButton.Content = Format(LocalText.Get("Retract ({0})"), tool);
        ExtrudeButton.Content = Format(LocalText.Get("Extrude ({0})"), tool);
        LoadButton.Content = Format(LocalText.Get("Load ({0})"), tool);
        UnloadButton.Content = Format(LocalText.Get("Unload ({0})"), tool);
        RenderSlots(state);
    }

    /// <summary>Highlights the level the printer runs at (none for a speed between the levels; the box shows the exact value). A level
    /// just picked stays shown for up to 3 s until the printer reports it. The note shows while the speed is above 100 %.</summary>
    private void RenderSpeedLevel(double? factor)
    {
        int actual = factor is { } f && double.IsFinite(f) ? DeviceCommandGate.SpeedLevels.IndexOf((int)Math.Round(f * 100)) : -1;
        if (pendingSpeedLevel >= 0 && (actual == pendingSpeedLevel || Environment.TickCount64 > pendingSpeedUntil)) pendingSpeedLevel = -1;
        SpeedSteps.Selected = pendingSpeedLevel >= 0 ? pendingSpeedLevel : actual;
        speedNote.IsVisible = factor is { } g && double.IsFinite(g) && Math.Round(g * 100) > DeviceCommandGate.StandardSpeedPercent;
    }

    private void RenderTabs(PrinterStatusSnapshot? state)
    {
        for (int head = 0; head < PrinterStatusSnapshot.MaximumHeads; head++)
        {
            var reading = state?.Heater(PrinterStatusSnapshot.HeaterObjectOf(head));
            var filament = state?.Filament(head);
            var color = filament?.Present != false ? Rgba(filament?.ColorRgba) : null;
            bool active = state is not null && state.ActiveHead == head, isSelected = head == selected;
            string h = head.ToString(CultureInfo.InvariantCulture);
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center, Children = { Dot(color, 11), Label(ToolLabel(head), isSelected ? Ink : Muted, 12, FontWeight.SemiBold) } };
            if (active) title.Children.Add(Label(LocalText.Get("In use"), GreenText, 10, FontWeight.SemiBold, "DeviceHeadInUse_" + h));
            var temperature = Center(Label(Degrees(reading?.Temperature) + " / " + (reading?.Target is > 0 ? Degrees(reading.Target) : "0") + " °C",
                reading?.IsHeating() == true ? AmberText : isSelected ? Ink : Muted, 11, FontWeight.Normal, "DeviceHeadTempText_" + h));
            tabs[head].Content = new StackPanel { Spacing = 2, Children = { title, temperature } };
            tabs[head].Background = isSelected ? Selected : ThemePalette.Brush("#F2F3F3");
            tabs[head].BorderBrush = isSelected ? Accent : CardBorder;
            tabs[head].BorderThickness = isSelected ? new Thickness(2, 2, 2, 0) : new Thickness(1, 1, 1, 0);
            ToolTip.SetTip(tabs[head], active ? LocalText.Get("In use") : null);
        }
    }

    private void RenderSlots(PrinterStatusSnapshot? state)
    {
        for (int head = 0; head < slots.Length; head++)
        {
            var filament = state?.Filament(head);
            bool present = filament?.Present == true;
            var color = present ? Rgba(filament!.ColorRgba) : null;
            string h = head.ToString(CultureInfo.InvariantCulture);
            var fill = color is { } c ? new SolidColorBrush(c) : (IBrush)ThemePalette.Brush("#F2F3F3");
            var text = Label(present ? filament!.Type ?? "?" : LocalText.Get("Empty"), color is { } t ? ShellStyles.BadgeText(t) : Muted, 13, FontWeight.SemiBold, "DeviceSlotMaterial_" + h);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            var pencil = new Border
            {
                Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = ShellStyles.Surface, BorderBrush = CardBorder, BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 4, 0),
                Child = ShellStyles.Icon("ams_editable", 11), IsVisible = present && filament!.Official != true,
            };
            var tile = new Grid
            {
                Height = 46,
                Children =
                {
                    new Border
                    {
                        CornerRadius = new CornerRadius(6), Background = fill, BorderThickness = new Thickness(color is null ? 1 : 0), BorderBrush = ThemePalette.Brush("#C4C8C8"),
                        Child = text,
                    },
                    pencil,
                },
            };
            var caption = Center(Label(ToolLabel(head), Ink, 11, FontWeight.SemiBold));
            var detail = Center(Label(present ? (filament!.Official == true ? "RFID · " : "") + (filament.Vendor ?? "") + (filament.SubType is { Length: > 0 } st ? " " + st : "") : " ",
                Muted, 10, FontWeight.Normal, "DeviceSlotDetail_" + h));
            detail.TextTrimming = TextTrimming.CharacterEllipsis;
            slots[head].Content = new StackPanel { Spacing = 3, Children = { tile, caption, detail } };
            ToolTip.SetTip(slots[head], LocalText.Get("Material settings"));
        }
    }

    private static Control Dot(Color? color, double size) => new Ellipse
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, Fill = color is { } c ? new SolidColorBrush(c) : Brushes.White,
        Stroke = color is null ? ThemePalette.Brush("#B0B4B4") : new SolidColorBrush(Color.FromRgb((byte)(color.Value.R * 0.65), (byte)(color.Value.G * 0.65), (byte)(color.Value.B * 0.65))),
        StrokeThickness = 1, StrokeDashArray = color is null ? [2, 1.5] : null,
    };

    private static void Fill(TextBox box, double? value)
    {
        if (box.IsFocused) return;
        box.Text = value is { } v ? Math.Round(v).ToString("0", CultureInfo.InvariantCulture) : "";
    }

    /// <summary>U1: head 1's part fan is <c>fan</c>, heads 2-4 have <c>fan_generic eN_fan</c> (printer.cfg).</summary>
    public static string PartFanOf(int head) => head <= 0 ? "fan" : "fan_generic e" + head.ToString(CultureInfo.InvariantCulture) + "_fan";

    internal static string RefusalText(GateRefusal refusal) => refusal switch
    {
        GateRefusal.Disconnected => LocalText.Get("The printer is not connected."),
        GateRefusal.Stale => LocalText.Get("The printer status is out of date."),
        GateRefusal.NotReady => LocalText.Get("Klipper is not ready."),
        GateRefusal.Busy => LocalText.Get("The printer is busy."),
        GateRefusal.PrintActive => LocalText.Get("Not available while a print is running or paused."),
        GateRefusal.NotPrinting => LocalText.Get("No print is running."),
        GateRefusal.NotPaused => LocalText.Get("The print is not paused."),
        GateRefusal.NeedsConfirmation => LocalText.Get("Needs a confirmation."),
        GateRefusal.UnknownTarget => LocalText.Get("The printer does not report this."),
        GateRefusal.LimitUnknown => LocalText.Get("The maximum temperature is unknown."),
        GateRefusal.OutOfRange => LocalText.Get("Outside the allowed range."),
        GateRefusal.NotHomed => LocalText.Get("Home the axes first."),
        GateRefusal.AxisLimitUnknown => LocalText.Get("The axis limits are unknown."),
        GateRefusal.AtAxisLimit => LocalText.Get("The axis is at its limit."),
        GateRefusal.TooCold => LocalText.Get("The nozzle is below the minimum extrusion temperature."),
        GateRefusal.InvalidValue => LocalText.Get("Enter a number."),
        GateRefusal.NotSupported => LocalText.Get("This printer does not support it."),
        GateRefusal.ActiveHeadOff => LocalText.Get("The printing head cannot be switched off during a print."),
        GateRefusal.FilamentNotLoaded => LocalText.Get("Current filament not loaded, please load filament first"),
        GateRefusal.OfficialFilament => LocalText.Get("Official filament is identified by its tag and cannot be edited."),
        GateRefusal.NotActiveHead => LocalText.Get("Only the head in use can extrude; change the tool on the printer first."),
        GateRefusal.NoPartInformation => LocalText.Get("This file has no part information, so parts cannot be skipped."),
        GateRefusal.LastPart => LocalText.Get("Only one part is left. Use Stop to end the print."),
        GateRefusal.SkipUnconfirmed => LocalText.Get("Earlier skipped parts are not confirmed yet; with these, no part might be left. Wait, or use Stop to end the print."),
        GateRefusal.JobChanged => LocalText.Get("The printer is printing something else now."),
        GateRefusal.OtherMaterial => LocalText.Get("The nozzle holds another material than the sliced one."),
        GateRefusal.OtherNozzle => LocalText.Get("The nozzle has another diameter than the sliced one."),
        GateRefusal.InSkippedPart => LocalText.Get("The print paused inside a skipped part. Let it go on for a few seconds and pause again."),
        GateRefusal.NoHeldPause => LocalText.Get("The printer holds no pause it can go on from, so the heads cannot be changed."),
        GateRefusal.FileGone => LocalText.Get("The printing file is no longer on the printer, so nothing was changed."),
        GateRefusal.NothingChanged => LocalText.Get("Every color keeps its nozzle: there is nothing to sync."),
        GateRefusal.ActiveFilamentUnknown => LocalText.Get("Which color is being printed could not be read from the file on the printer."),
        _ => "",
    };
}

/// <summary>Snapmaker's filament list (filament.json, copied to Assets/Device): vendor → material → series.</summary>
internal static class FilamentCatalog
{
    private static readonly Lazy<IReadOnlyList<(string Vendor, IReadOnlyList<(string Material, IReadOnlyList<string> Series)> Materials)>> Data = new(Load);
    public static IReadOnlyList<(string Vendor, IReadOnlyList<(string Material, IReadOnlyList<string> Series)> Materials)> Vendors => Data.Value;

    public static IEnumerable<(string Material, IReadOnlyList<string> Series)> MaterialsOf(string vendor) =>
        Vendors.FirstOrDefault(v => v.Vendor == vendor).Materials ?? [];

    /// <summary>Series of a material ("" = none, as an empty sub type).</summary>
    public static IEnumerable<string> SeriesOf(string vendor, string material)
    {
        var all = MaterialsOf(vendor).Where(m => m.Material == material).SelectMany(m => m.Series).Distinct().ToList();
        return all.Count == 0 ? [""] : all;
    }

    private static IReadOnlyList<(string, IReadOnlyList<(string, IReadOnlyList<string>)>)> Load()
    {
        try
        {
            using var stream = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Vela.Desktop/Assets/Device/filament.json"));
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            var result = new List<(string, IReadOnlyList<(string, IReadOnlyList<string>)>)>();
            foreach (var vendor in doc.RootElement.GetProperty("filament").EnumerateArray())
            {
                var materials = new List<(string, IReadOnlyList<string>)>();
                foreach (var material in vendor.GetProperty("materials").EnumerateArray())
                    materials.Add((material.GetProperty("material").GetString() ?? "",
                        material.TryGetProperty("series", out var series) ? series.EnumerateArray().Select(x => x.GetProperty("serie").GetString() ?? "").ToList() : []));
                result.Add((vendor.GetProperty("vendor").GetString() ?? "", materials));
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or FileNotFoundException)
        {
            System.Diagnostics.Trace.WriteLine(Vela.Contracts.ErrorCode.IoError + ": filament list: " + ex.Message);
            return [("Generic", [("PLA", [""]), ("PETG", [""]), ("ABS", [""]), ("TPU", [""])])];
        }
    }
}
