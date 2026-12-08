using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.Calibration;
using Vela.Application.DimensionCalibration;

namespace Vela.Desktop.Calibration;

/// <summary>
/// The parameter dialogs of the calibration suite, field for field as OrcaSlicer <c>calib_dlg.cpp</c>. One addition: "Filament (head)",
/// because the original always prints with the first filament and the U1 has four heads.
/// </summary>
internal static class CalibrationDialogs
{
    private static string Tr(string text) => LocalText.Get(text);

    private sealed class Form
    {
        public readonly StackPanel Body = new() { Spacing = 8 };
        public readonly TextBlock Problem = new() { Foreground = ShellStyles.AccentText, TextWrapping = TextWrapping.Wrap };

        public TextBox Number(string label, string value, string unit, string name, bool enabled = true)
        {
            var box = new TextBox { Text = value, Width = 110, Name = name, IsEnabled = enabled };
            Body.Children.Add(Row(label, box, unit));
            return box;
        }

        public ComboBox Choice(string label, IReadOnlyList<string> items, int selected, string name)
        {
            var combo = new ComboBox { ItemsSource = items, SelectedIndex = selected, MinWidth = 200, Name = name };
            Body.Children.Add(Row(label, combo, ""));
            return combo;
        }

        public CheckBox Check(string text, bool value, string name, string? tip = null)
        {
            var box = new CheckBox { Content = text, IsChecked = value, Name = name };
            if (tip is not null) ToolTip.SetTip(box, tip);
            Body.Children.Add(box);
            return box;
        }

        public void Note(string text) => Body.Children.Add(DimensionCalibrationView.Note(text));

        private static Control Row(string label, Control field, string unit)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = label, Width = 200, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(field);
            if (unit.Length != 0) row.Children.Add(new TextBlock { Text = unit, VerticalAlignment = VerticalAlignment.Center, Foreground = ShellStyles.MutedInk });
            return row;
        }
    }

    internal static double? Read(TextBox box) =>
        double.TryParse((box.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    private static double[] List(TextBox box) =>
        (box.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN).Where(double.IsFinite).ToArray();

    internal static IReadOnlyList<(int Slot, string Text)> Slots(EditorSession editor)
    {
        var config = DimCalConfig.Configuration(editor.ActivePlateConfigurationJson());
        var (slots, _) = DimCalConfig.Counts(config);
        var list = new List<(int, string)>();
        for (var s = 1; s <= slots; s++)
        {
            var head = DimCalConfig.EffectiveHead(config, s);
            var name = DimCalConfig.PresetName(config, s) ?? "";
            list.Add((s, string.Format(CultureInfo.CurrentCulture, Tr("Filament {0} (head {1}): {2}"), s, head?.ToString(CultureInfo.InvariantCulture) ?? "?", name)));
        }
        return list;
    }

    public static async Task<CalibrationRequest?> AskAsync(CalibrationTest kind, EditorSession editor, Func<Window, Task> show)
    {
        var form = new Form();
        var slots = Slots(editor);
        var slot = form.Choice(Tr("Filament (head)"), slots.Select(s => s.Text).ToArray(), 0, "CalibrationSlot");
        Func<int, CalibrationRequest?> build = kind switch
        {
            CalibrationTest.Temperature => Temperature(form),
            CalibrationTest.MaxVolumetricSpeed => MaxVolumetricSpeed(form),
            CalibrationTest.PressureAdvance => PressureAdvance(form),
            CalibrationTest.FlowRatio => FlowRatio(form),
            CalibrationTest.Retraction => Retraction(form),
            CalibrationTest.Vfa => Vfa(form, await VfaContextAsync(editor)),
            CalibrationTest.InputShapingFrequency => InputShapingFrequency(form),
            CalibrationTest.InputShapingDamping => InputShapingDamping(form),
            CalibrationTest.Cornering => Cornering(form),
            _ => _ => null,
        };
        CalibrationRequest? result = null;
        var window = new Window
        {
            Title = Title(kind), SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, MinWidth = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Name = "CalibrationDialog_" + kind,
        };
        var ok = new Button { Content = Tr("OK"), Name = "CalibrationDialogOk", Padding = new Thickness(14, 3), IsDefault = true };
        var cancel = new Button { Content = Tr("Cancel"), Name = "CalibrationDialogCancel", Padding = new Thickness(14, 3), IsCancel = true };
        ok.Click += (_, _) =>
        {
            if (slots.Count == 0) { form.Problem.Text = Tr("The project has no filament."); return; }
            var request = build(slots[Math.Max(0, slot.SelectedIndex)].Slot);
            if (request is null) return;
            result = request with { ProjectTitle = ProjectTitle(request) };
            window.Close();
        };
        cancel.Click += (_, _) => window.Close();
        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        content.Children.Add(form.Body);
        content.Children.Add(form.Problem);
        content.Children.Add(buttons);
        window.Content = content;
        await show(window);
        return result;
    }

    internal static string Title(CalibrationTest kind) => kind switch
    {
        CalibrationTest.Temperature => Tr("Temperature calibration"),
        CalibrationTest.MaxVolumetricSpeed => Tr("Max volumetric speed test"),
        CalibrationTest.PressureAdvance => Tr("PA Calibration"),
        CalibrationTest.FlowRatio => Tr("Flow Ratio Calibration"),
        CalibrationTest.Retraction => Tr("Retraction"),
        CalibrationTest.Vfa => Tr("VFA test"),
        CalibrationTest.InputShapingFrequency => Tr("Input shaping Frequency test"),
        CalibrationTest.InputShapingDamping => Tr("Input shaping Damp test"),
        CalibrationTest.Cornering => Tr("Cornering speed test"),
        _ => kind.ToString(),
    };

    /// <summary>The name of the calibration project's tab: the original's new_project names, by what they do and without product names.</summary>
    internal static string ProjectTitle(CalibrationRequest r) => r.Kind switch
    {
        CalibrationTest.Temperature => Tr("Nozzle temperature test"),
        CalibrationTest.MaxVolumetricSpeed => Tr("Max volumetric speed test"),
        CalibrationTest.PressureAdvance => Tr("Pressure advance test"),
        CalibrationTest.FlowRatio => r.FlowTest switch
        {
            FlowRatioTest.Pass1 => Tr("Flow ratio test - pass 1"),
            FlowRatioTest.Pass2 => Tr("Flow ratio test - pass 2"),
            FlowRatioTest.Yolo => Tr("Flow ratio test - one pass"),
            _ => Tr("Flow ratio test - one pass, fine"),
        },
        CalibrationTest.Retraction => Tr("Retraction test"),
        CalibrationTest.Vfa => Tr("VFA test"),
        CalibrationTest.InputShapingFrequency => Tr("Input shaping frequency test"),
        CalibrationTest.InputShapingDamping => Tr("Input shaping damping test"),
        CalibrationTest.Cornering => Tr("Cornering speed test"),
        _ => r.Kind.ToString(),
    };

    /// <summary>As Orca Temp_Calibration_Dlg.</summary>
    private static Func<int, CalibrationRequest?> Temperature(Form f)
    {
        (int Start, int End)[] presets = [(230, 190), (270, 230), (250, 230), (280, 240), (240, 210), (320, 280), (320, 280), (230, 190)];
        var type = f.Choice(Tr("Filament type"), [Tr("PLA"), Tr("ABS/ASA"), Tr("PETG"), Tr("PCTG"), Tr("TPU"), Tr("PA-CF"), Tr("PET-CF"), Tr("Custom")], 0, "CalibrationTempType");
        var start = f.Number(Tr("Start temp: "), "230", "°C", "CalibrationTempStart");
        var end = f.Number(Tr("End temp: "), "190", "°C", "CalibrationTempEnd");
        f.Number(Tr("Temp step: "), "5", "°C", "CalibrationTempStep", enabled: false);
        var resize = f.Check(Tr("Auto-scale for nozzle"), true, "CalibrationTempResize",
            Tr("This model is designed around a 0.4 mm nozzle with a 0.2 mm layer height.\nWhen enabled, it is scaled to the nozzle diameter and the layer height is set to half of it."));
        type.SelectionChanged += (_, _) =>
        {
            var p = presets[Math.Max(0, type.SelectedIndex)];
            start.Text = p.Start.ToString(CultureInfo.InvariantCulture);
            end.Text = p.End.ToString(CultureInfo.InvariantCulture);
        };
        // The original snaps each value to 155…500 in 5 °C steps when the box loses focus.
        void Snap(TextBox box)
        {
            if (Read(box) is not double v || v < 0) return;
            var t = (ulong)v;
            if (t > 500 || t < 155) { f.Problem.Text = string.Format(CultureInfo.CurrentCulture, Tr("Supported range: 170%s - 500%s").Replace("%s", "{0}"), "°C"); t = t > 500 ? 500UL : 155UL; }
            box.Text = (t / 5 * 5).ToString(CultureInfo.InvariantCulture);
        }
        start.LostFocus += (_, _) => Snap(start);
        end.LostFocus += (_, _) => Snap(end);
        return s =>
        {
            Snap(start); Snap(end);
            if (Read(start) is not double a || Read(end) is not double b || a > 500 || b < 155 || b > a - 5)
            { f.Problem.Text = Tr("Please input valid values:\nStart temp: <= 500\nEnd temp: >= 155\nStart temp >= End temp + 5"); return null; }
            return new(CalibrationTest.Temperature, s) { Start = a, End = b, Step = 5, NozzleBasedResize = resize.IsChecked == true };
        };
    }

    /// <summary>As Orca MaxVolumetricSpeed_Test_Dlg.</summary>
    private static Func<int, CalibrationRequest?> MaxVolumetricSpeed(Form f)
    {
        var start = f.Number(Tr("Start volumetric speed: "), "5", "mm³/s", "CalibrationVolStart");
        var end = f.Number(Tr("End volumetric speed: "), "20", "mm³/s", "CalibrationVolEnd");
        var step = f.Number(Tr("step: "), "0.5", "mm³/s", "CalibrationVolStep");
        return s =>
        {
            if (Read(start) is not double a || Read(end) is not double b || Read(step) is not double c || a <= 0 || c <= 0 || b < a + c)
            { f.Problem.Text = Tr("Please input valid values:\nstart > 0\nstep >= 0\nend > start + step"); return null; }
            // the U1 standard hotend is rated 32 mm³/s; the end speed is capped at 30 to stay within it
            if (b > MaxVolumetricSpeedCap)
            { f.Problem.Text = string.Format(CultureInfo.InvariantCulture, Tr("The end speed is above what the nozzle can melt. Enter at most {0} mm³/s."), MaxVolumetricSpeedCap); return null; }
            return new(CalibrationTest.MaxVolumetricSpeed, s) { Start = a, End = b, Step = c };
        };
    }

    /// <summary>Highest end speed the dialog accepts (U1 hotend rated 32 mm³/s).</summary>
    internal const double MaxVolumetricSpeedCap = 30;

    /// <summary>As Orca PA_Calibration_Dlg: extruder type and method presets.</summary>
    private static Func<int, CalibrationRequest?> PressureAdvance(Form f)
    {
        var extruder = f.Choice(Tr("Extruder type"), [Tr("DDE"), Tr("Bowden")], 0, "CalibrationPaExtruder");
        var method = f.Choice(Tr("Method"), [Tr("PA Tower"), Tr("PA Line"), Tr("PA Pattern")], 0, "CalibrationPaMethod");
        var start = f.Number(Tr("Start PA: "), "0", "", "CalibrationPaStart");
        var end = f.Number(Tr("End PA: "), "0.1", "", "CalibrationPaEnd");
        var step = f.Number(Tr("PA step: "), "0.002", "", "CalibrationPaStep");
        var numbers = f.Check(Tr("Print numbers"), false, "CalibrationPaNumbers");
        var accels = f.Number(Tr("Accelerations: "), "", "", "CalibrationPaAccels");
        var speeds = f.Number(Tr("Speeds: "), "", "", "CalibrationPaSpeeds");
        ToolTip.SetTip(accels, Tr("Comma-separated list of printing accelerations"));
        ToolTip.SetTip(speeds, Tr("Comma-separated list of printing speeds"));
        f.Note(Tr("The PA line and PA pattern tests come in a later version; use the PA tower."));
        void Reset()
        {
            start.Text = "0";
            bool dde = extruder.SelectedIndex == 0;
            int m = Math.Max(0, method.SelectedIndex);
            if (dde)
            {
                end.Text = m == 2 ? "0.08" : "0.1";
                step.Text = m == 2 ? "0.005" : "0.002";
            }
            else
            {
                end.Text = "1";
                step.Text = m == 2 ? "0.05" : "0.02";
            }
            numbers.IsChecked = m != 0;
            accels.IsEnabled = speeds.IsEnabled = m == 2;
        }
        extruder.SelectionChanged += (_, _) => Reset();
        method.SelectionChanged += (_, _) => Reset();
        Reset();
        return s =>
        {
            if (Read(start) is not double a || Read(end) is not double b || Read(step) is not double c || a < 0 || c < 10 * 1e-4 || b < a + c)
            { f.Problem.Text = Tr("Please input valid values:\nStart PA: >= 0.0\nEnd PA: > Start PA\nPA step: >= 0.001"); return null; }
            var acc = List(accels);
            var spd = List(speeds);
            if (acc.Length != 0 && spd.Length != 0 && acc.Min() <= spd.Max())
            { f.Problem.Text = Tr("Acceleration values must be greater than speed values.\nPlease verify the inputs."); return null; }
            var m = (PressureAdvanceMethod)Math.Max(0, method.SelectedIndex);
            if (m != PressureAdvanceMethod.Tower) { f.Problem.Text = Tr("The PA line and PA pattern tests come in a later version; use the PA tower."); return null; }
            return new(CalibrationTest.PressureAdvance, s) { Start = a, End = b, Step = c, PaMethod = m, PrintNumbers = numbers.IsChecked == true, Accelerations = acc, Speeds = spd };
        };
    }

    /// <summary>As Orca FlowRateCalibrationDialog.</summary>
    private static Func<int, CalibrationRequest?> FlowRatio(Form f)
    {
        var type = f.Choice(Tr("Calibration Test Type"), [Tr("Pass 1 (Coarse)"), Tr("Pass 2 (Fine)"), Tr("YOLO (Recommended)"), Tr("YOLO (Perfectionist)")], 2, "CalibrationFlowType");
        var pattern = f.Choice(Tr("Top Surface Pattern"), [Tr("Archimedean Chords"), Tr("Monotonic")], 0, "CalibrationFlowPattern");
        return s => new(CalibrationTest.FlowRatio, s)
        {
            FlowTest = (FlowRatioTest)Math.Max(0, type.SelectedIndex),
            TopSurfacePattern = pattern.SelectedIndex == 1 ? "monotonic" : "archimedeanchords",
        };
    }

    /// <summary>What the VFA dialog's speed check reads: the project configuration and the layer heights of this printer's process presets.</summary>
    internal sealed record VfaContext(Dictionary<string, string> Config, double[] ProfileLayerHeights);

    private static async Task<VfaContext> VfaContextAsync(EditorSession editor)
    {
        var config = DimCalConfig.Configuration(editor.ActivePlateConfigurationJson());
        double[] heights = [];
        if (editor.DimensionCalibrationSelection() is { } selection)
        {
            var catalog = await editor.GetPresetCatalogAsync(selection.Vendor);
            if (catalog.IsSuccess && catalog.Value is { } c)
                heights = c.Processes.Where(p => p.CompatibleWith(selection.Printer))
                    .Select(p => double.TryParse(p.LayerHeight, NumberStyles.Float, CultureInfo.InvariantCulture, out var h) ? h : 0)
                    .Where(h => h > 0).ToArray();
        }
        return new(config, heights);
    }

    private static double ConfigNumber(Dictionary<string, string> config, string key, int index, double fallback)
    {
        if (!config.TryGetValue(key, out var text)) return fallback;
        var items = ParameterValues.Items(text);
        var item = items[Math.Min(Math.Max(index, 0), items.Length - 1)].Trim();
        return double.TryParse(item.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (item.EndsWith('%') ? -v : v) : fallback;
    }

    /// <summary>As Orca VFA_Test_Dlg: start 40, end 200, step 10 mm/s. The original's information / confirmation boxes are shown in the
    /// dialog: a second OK continues.</summary>
    private static Func<int, CalibrationRequest?> Vfa(Form f, VfaContext ctx)
    {
        var start = f.Number(Tr("Start speed: "), "40", "mm/s", "CalibrationVfaStart");
        var end = f.Number(Tr("End speed: "), "200", "mm/s", "CalibrationVfaEnd");
        var step = f.Number(Tr("step: "), "10", "mm/s", "CalibrationVfaStep");
        var adjust = f.Check(Tr("Auto-adjust to max volumetric speed"), true, "CalibrationVfaAdjust",
            Tr("If the end speed would exceed the filament's maximum volumetric speed, automatically lower the layer height (or the end speed) so the tower reaches it."));
        var resize = f.Check(Tr("Auto-scale for nozzle"), true, "CalibrationVfaResize");
        string? confirmed = null;
        return s =>
        {
            if (Read(start) is not double a || Read(end) is not double b || Read(step) is not double c || a <= 10 || c <= 0 || b < a + c)
            { f.Problem.Text = Tr("Please input valid values:\nstart > 10\nstep >= 0\nend > start + step"); return null; }
            var config = ctx.Config;
            int head = DimCalConfig.EffectiveHead(config, s) ?? s;
            double nozzle = ConfigNumber(config, "nozzle_diameter", head - 1, 0.4);
            double presetLh = ConfigNumber(config, "layer_height", 0, nozzle / 2);
            bool resizeOn = resize.IsChecked == true;
            double defaultLh = resizeOn ? nozzle / 2 : presetLh;
            double maxVol = double.TryParse(DimCalConfig.FilamentValue(config, "filament_max_volumetric_speed", s), NumberStyles.Float, CultureInfo.InvariantCulture, out var mv) ? mv : 0;
            double minLh = ConfigNumber(config, "min_layer_height", head - 1, 0), maxLh = ConfigNumber(config, "max_layer_height", head - 1, 0);
            double lw = ConfigNumber(config, "outer_wall_line_width", 0, 0);
            if (lw < 0) lw = -lw / 100 * nozzle;
            if (lw <= 0) { lw = ConfigNumber(config, "line_width", 0, 0); if (lw < 0) lw = -lw / 100 * nozzle; }
            if (lw <= 0) lw = nozzle;
            double Limit(double lh) { var m = CalibrationSuite.Mm3PerMm(lw, lh); return m > 0 ? maxVol / m : 1e9; }
            double vfaLh = 0, endSpeed = b;
            string? question = null;
            if (maxVol > 0 && nozzle > 0 && b > Limit(defaultLh))
            {
                if (adjust.IsChecked == true && resizeOn)
                {
                    var candidates = ctx.ProfileLayerHeights.Where(h => !(minLh > 0 && h < minLh - 1e-6) && !(maxLh > 0 && h > maxLh + 1e-6)).Distinct().OrderBy(h => h).ToArray();
                    var chosen = candidates.Reverse().FirstOrDefault(h => h <= defaultLh + 1e-6 && Limit(h) >= b);
                    if (chosen > 0)
                    {
                        vfaLh = chosen;
                        question = string.Format(CultureInfo.InvariantCulture, Tr("The end speed ({0:0} mm/s) exceeds the filament's maximum volumetric speed ({1:0.0} mm³/s) at the default layer height ({2:0.00} mm).\n\nThe layer height has been reduced to {3:0.00} mm (a value used by this printer's profiles) so the tower can reach the requested speed."), b, maxVol, defaultLh, chosen);
                    }
                    else if (candidates.Length != 0)
                    {
                        double min = candidates[0];
                        double newEnd = Math.Floor(Limit(min) / c) * c;
                        if (newEnd < a + c) newEnd = a + c;
                        question = string.Format(CultureInfo.InvariantCulture, Tr("Even at the smallest layer height used by this printer's profiles ({0:0.00} mm) the end speed ({1:0} mm/s) exceeds the filament's maximum volumetric speed ({2:0.0} mm³/s).\n\nThe layer height will be set to {3:0.00} mm and the end speed lowered to {4:0} mm/s.\n\nContinue?"), min, b, maxVol, min, newEnd);
                        endSpeed = newEnd; vfaLh = min;
                    }
                    else question = Clamp(Tr("Continue anyway?"));
                }
                else question = Clamp(resizeOn ? Tr("Enable \"Auto-adjust\" to fix this automatically, or continue anyway?")
                                               : Tr("Enable \"Auto-scale for nozzle\" and \"Auto-adjust\" to fix this automatically, or continue anyway?"));
            }
            string Clamp(string q) => string.Format(CultureInfo.InvariantCulture, Tr("The end speed ({0:0} mm/s) exceeds the filament's maximum volumetric speed ({1:0.0} mm³/s), which limits the outer wall to about {2:0} mm/s at this line width and layer height.\nSpeeds above this will be clamped, so the upper blocks of the tower will not print at the requested speed.\n\n{3}"), b, maxVol, Limit(defaultLh), q);
            if (question is not null && confirmed != question)
            {
                confirmed = question;
                f.Problem.Text = question + "\n" + Tr("Press OK again to continue.");
                return null;
            }
            return new(CalibrationTest.Vfa, s) { Start = a, End = endSpeed, Step = c, NozzleBasedResize = resizeOn, VfaLayerHeight = resizeOn ? vfaLh : 0 };
        };
    }

    /// <summary>Klipper's input shaper types, without Disable.</summary>
    internal static readonly string[] KlipperShapers = ["Default", "ZV", "MZV", "ZVD", "EI", "2HUMP_EI", "3HUMP_EI"];

    /// <summary>As Orca Input_Shaping_Freq_Test_Dlg: Klipper (U1).</summary>
    private static Func<int, CalibrationRequest?> InputShapingFrequency(Form f)
    {
        var model = f.Choice(Tr("Test model"), [Tr("Ringing Tower"), Tr("Fast Tower")], 0, "CalibrationIsModel");
        var type = f.Choice(Tr("Input shaper type"), KlipperShapers, 0, "CalibrationIsType");
        f.Note(Tr("Klipper version => 0.9.0"));
        var sx = f.Number(Tr("X Start / End: "), "15", "Hz", "CalibrationIsStartX");
        var ex = f.Number("", "110", "Hz", "CalibrationIsEndX");
        var sy = f.Number(Tr("Y Start / End: "), "15", "Hz", "CalibrationIsStartY");
        var ey = f.Number("", "110", "Hz", "CalibrationIsEndY");
        var damp = f.Number(Tr("Damp: "), "0.150", "", "CalibrationIsDamp");
        f.Note(Tr("Recommended: Set Damp to 0.\nThis will use the printer's default or saved value."));
        return s =>
        {
            if (Read(sx) is not double a || Read(ex) is not double b || Read(sy) is not double c || Read(ey) is not double d
                || a < 0 || b > 500 || c < 0 || d > 500 || a >= b || c >= d)
            { f.Problem.Text = Tr("Please input valid values:\n(0 < FreqStart < FreqEnd < 500)"); return null; }
            if (Read(damp) is not double z || z < 0 || z >= 1) { f.Problem.Text = Tr("Please input a valid damping factor (0 < Damping/zeta factor <= 1)"); return null; }
            return new(CalibrationTest.InputShapingFrequency, s)
            {
                Start = z, FreqStartX = a, FreqEndX = b, FreqStartY = c, FreqEndY = d,
                ShaperType = KlipperShapers[Math.Max(0, type.SelectedIndex)], TestModel = model.SelectedIndex == 0 ? 0 : 1,
            };
        };
    }

    /// <summary>As Orca Input_Shaping_Damp_Test_Dlg: Klipper (U1).</summary>
    private static Func<int, CalibrationRequest?> InputShapingDamping(Form f)
    {
        var model = f.Choice(Tr("Test model"), [Tr("Ringing Tower"), Tr("Fast Tower")], 0, "CalibrationIsModel");
        var type = f.Choice(Tr("Input shaper type"), KlipperShapers, 0, "CalibrationIsType");
        f.Note(Tr("Klipper version => 0.9.0"));
        var fx = f.Number(Tr("Frequency X / Y: "), "30", "Hz", "CalibrationIsFreqX");
        var fy = f.Number("", "30", "Hz", "CalibrationIsFreqY");
        var ds = f.Number(Tr("Damp (Start / End): "), "0.000", "", "CalibrationIsDampStart");
        var de = f.Number("", "0.400", "", "CalibrationIsDampEnd");
        f.Note(Tr("Note: Use previously calculated frequencies."));
        return s =>
        {
            if (Read(fx) is not double a || Read(fy) is not double b || a < 0 || a > 500 || b < 0 || b > 500)
            { f.Problem.Text = Tr("Please input valid values:\n(0 < Freq < 500)"); return null; }
            if (Read(ds) is not double z0 || Read(de) is not double z1 || z0 < 0 || z1 > 1 || z0 >= z1)
            { f.Problem.Text = Tr("Please input a valid damping factor (0 <= DampingStart < DampingEnd <= 1)"); return null; }
            return new(CalibrationTest.InputShapingDamping, s)
            {
                Start = z0, End = z1, FreqStartX = a, FreqStartY = b,
                ShaperType = KlipperShapers[Math.Max(0, type.SelectedIndex)], TestModel = model.SelectedIndex == 0 ? 0 : 1,
            };
        };
    }

    /// <summary>As Orca Cornering_Test_Dlg: Klipper classic jerk (square corner velocity), 1-15 mm/s.</summary>
    private static Func<int, CalibrationRequest?> Cornering(Form f)
    {
        var model = f.Choice(Tr("Test model"), [Tr("Ringing Tower"), Tr("Fast Tower"), "SCV-V2"], 0, "CalibrationCornerModel");
        var start = f.Number(Tr("Start: "), "1.000", "mm/s", "CalibrationCornerStart");
        var end = f.Number(Tr("End: "), "15.000", "mm/s", "CalibrationCornerEnd");
        f.Note(Tr("Note: Lower values = sharper corners but slower speeds."));
        string? warned = null;
        return s =>
        {
            const double maxEnd = 100.0, warning = 20.0;
            if (Read(start) is not double a || Read(end) is not double b || a < 0 || b > maxEnd || a >= b)
            { f.Problem.Text = string.Format(CultureInfo.InvariantCulture, Tr("Please input valid values:\n(0 <= Cornering <= %s)").Replace("%s", "{0:0.000}"), maxEnd); return null; }
            if (b > warning && warned != end.Text)
            {
                warned = end.Text;
                f.Problem.Text = string.Format(CultureInfo.InvariantCulture, Tr("NOTE: High values may cause Layer shift (>%s)").Replace("%s", "{0:0.000}"), warning) + "\n" + Tr("Press OK again to continue.");
                return null;
            }
            return new(CalibrationTest.Cornering, s) { Start = a, End = b, TestModel = Math.Max(0, model.SelectedIndex) };
        };
    }

    /// <summary>As Orca Retraction_Test_Dlg.</summary>
    private static Func<int, CalibrationRequest?> Retraction(Form f)
    {
        var start = f.Number(Tr("Start retraction length: "), "0", "mm", "CalibrationRetractStart");
        var end = f.Number(Tr("End retraction length: "), "2", "mm", "CalibrationRetractEnd");
        var step = f.Number(Tr("step: "), "0.1", "mm", "CalibrationRetractStep");
        return s =>
        {
            if (Read(start) is not double a || Read(end) is not double b || Read(step) is not double c || a < 0 || c <= 0 || b < a + c)
            { f.Problem.Text = Tr("Please input valid values:\nstart > 0\nstep >= 0\nend > start + step"); return null; }
            return new(CalibrationTest.Retraction, s) { Start = a, End = b, Step = c };
        };
    }
}
