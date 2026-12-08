using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Macro;

/// <summary>
/// The variable environment of one writer call (lookup order below locals/globals: injected, then configuration). Table 3-1 names are answered from
/// <see cref="MacroProvision"/>: not available here → unknown; not provided → not supported; J from the job; W from the injection or
/// the state; M derived here.
/// A W name provided at this point but not injected is a writer bug (<see cref="InvalidOperationException"/>, exit 70).
/// </summary>
internal sealed class MacroCallScope : IMacroScope
{

    private readonly MacroConfigScope config;
    private readonly MacroCall call;
    private readonly MacroJobState job;
    private readonly Dictionary<string, MacroBinding> derived = new(StringComparer.Ordinal);

    public MacroCallScope(MacroConfigScope config, MacroCall call, MacroJobState job)
    {
        this.config = config;
        this.call = call;
        this.job = job;
    }

    public int? CurrentFilament => call.CurrentFilament;

    public int HeadOfFilament(int filament) => config.HeadOf(filament);

    public bool IsReservedName(string name) => MacroProvision.Contains(name) || config.IsReserved(name);

    public bool TryLookup(string name, out MacroBinding binding)
    {
        if (!MacroProvision.TryGet(name, out ProvisionEntry? e))
        {
            if (call.TempOverride is not null && name is "nozzle_temperature" or "nozzle_temperature_initial_layer")
            {
                binding = Overridden(Config(name));
                return true;
            }

            return config.TryLookup(name, out binding);
        }

        MacroAccess access = e!.Writable ? MacroAccess.Writable : MacroAccess.ReadOnly;
        if (!e.IsAvailableAt(call.Point))
        {
            binding = new MacroBinding(MacroValue.Nil, e.Subscript, access, MacroAvailability.NotAtThisPoint);
            return true;
        }

        switch (e.Class)
        {
            case ProvisionClass.NotProvided:
                binding = MacroConfigScope.Unavailable(MacroCodes.UnsupportedVar);
                return true;
            case ProvisionClass.Job:
                binding = JobBinding(name);
                return true;
            case ProvisionClass.Writer when call.Point == InsertionPoint.TimeLapse && !call.Injection.TryGet(name, out _) && !e.IsAvailableAt(InsertionPoint.LayerChange):
                // 延时摄影的普通路径不注入取位变量（原版不定义）：按不支持的变量报告。
                binding = MacroConfigScope.Unavailable(MacroCodes.UnsupportedVar);
                return true;
            case ProvisionClass.Writer when call.Point == InsertionPoint.ChangeFilament && name is "next_wipe_x" or "next_wipe_y" && !call.Injection.TryGet(name, out _):
                // 塔路径换料原版不定义 next_wipe_x/y（只在 set_extruder 设）：按不支持的变量报告。
                binding = MacroConfigScope.Unavailable(MacroCodes.UnsupportedVar);
                return true;
            case ProvisionClass.Writer when call.Point == InsertionPoint.PrintingByObject && name is "layer_num" or "layer_z" or "max_layer_z":
                // printing_by_object_gcode 原版不带层变量：按不支持的变量报告。
                binding = MacroConfigScope.Unavailable(MacroCodes.UnsupportedVar);
                return true;
            case ProvisionClass.Writer:
                binding = new MacroBinding(WriterValue(name), e.Subscript, access);
                return true;
            default:
                if (!derived.TryGetValue(name, out binding))
                {
                    binding = Derive(name, e);
                    derived[name] = binding;
                }

                return true;
        }
    }

    private MacroBinding JobBinding(string name)
    {
        MacroTimestamp t = job.Timestamp;
        switch (name)
        {
            case "timestamp":
                return Value(MacroValue.String(t.Text));
            case "year":
                return Value(MacroValue.Int(t.Year));
            case "month":
                return Value(MacroValue.Int(t.Month));
            case "day":
                return Value(MacroValue.Int(t.Day));
            case "hour":
                return Value(MacroValue.Int(t.Hour));
            case "minute":
                return Value(MacroValue.Int(t.Minute));
            case "second":
                return Value(MacroValue.Int(t.Second));
        }

        // 作业级事实：没有事实、原版不设该变量或不能照原版算准时按"本引擎不提供"，执行到才失败，不给替身值。
        MacroJobFacts? facts = job.Facts;
        if (facts is null)
        {
            return MacroConfigScope.Unavailable(MacroCodes.UnsupportedVar);
        }

        switch (name)
        {
            case "plate_name":
                return Value(MacroValue.String(facts.PlateName));
            case "input_filename_base":
                return facts.InputFilenameBase is { } b ? Value(MacroValue.String(b)) : MacroConfigScope.Unavailable(MacroCodes.UnsupportedVar);
        }

        if (facts.FirstLayer is not { Unsupported: null } f)
        {
            return MacroConfigScope.Unavailable(MacroCodes.UnsupportedVar);
        }

        return name switch
        {
            "first_layer_print_min" => Value(Floats(f.MinX, f.MinY)),
            "first_layer_print_max" => Value(Floats(f.MaxX, f.MaxY)),
            "first_layer_print_size" => Value(Floats(f.MaxX - f.MinX, f.MaxY - f.MinY)),
            "adaptive_bed_mesh_min" => Value(Floats(f.MeshMinX, f.MeshMinY)),
            "adaptive_bed_mesh_max" => Value(Floats(f.MeshMaxX, f.MeshMaxY)),
            "bed_mesh_probe_count" => Value(MacroValue.Vector([MacroValue.Int(f.ProbeCountX), MacroValue.Int(f.ProbeCountY)])),
            "bed_mesh_algo" => Value(MacroValue.String(f.MeshAlgo)),
            "first_layer_center_no_wipe_tower" => f.CenterNoWipeTower is { } c ? Value(Floats(c.X, c.Y)) : MacroConfigScope.Unavailable(MacroCodes.UnsupportedVar),
            _ => throw new InvalidOperationException("no job value for '" + name + "'"),
        };
    }

    /// <summary>原版 <c>ConfigOptionFloats</c> 的两元素向量：代码块中按数值，旧式占位符按 <c>ostream</c> 缺省写法（%g，6 位有效数字）。</summary>
    private static MacroValue Floats(double a, double b) =>
        MacroValue.Vector([MacroValue.Float(a, GCode.FileFrame.OstreamG6(a)), MacroValue.Float(b, GCode.FileFrame.OstreamG6(b))]);

    private MacroValue WriterValue(string name)
    {
        MacroStateIn s = call.State;
        switch (name)
        {
            case "position":
                return MacroStateIn.Position(s.PositionNm);
            case "e_retracted":
                return MacroStateIn.Lengths(s.ERetractedNm);
            case "e_restart_extra":
                return MacroStateIn.Lengths(s.ERestartExtraNm);
            case "e_position":
                return MacroStateIn.Lengths(s.EPositionNm);
            case "x_after_toolchange":
            case "y_after_toolchange":
            case "z_after_toolchange":
                {
                    long? nm = (s.AfterToolchangeNm ?? s.PositionNm)[name[0] - 'x'];
                    return nm is long v ? MacroInjection.Mm(v) : MacroValue.Unknown;
                }
        }

        return call.Injection.TryGet(name, out MacroValue value)
            ? value
            : throw new InvalidOperationException("writer did not inject '" + name + "' at " + call.Point.ToString() + " (ADR-020 4.3: provided W-class variable)");
    }

    private MacroBinding Config(string key) =>
        config.TryLookup(key, out MacroBinding b) ? b : MacroConfigScope.Unavailable();

    private static MacroBinding Value(MacroValue v, MacroSubscriptClass cls = MacroSubscriptClass.Other) => new(v, cls);

    private static bool Usable(MacroBinding b) => b.Availability == MacroAvailability.Available;

    private MacroBinding Derive(string name, ProvisionEntry e)
    {
        switch (name)
        {
            case "current_extruder":
                return Value(MacroValue.Int(call.CurrentFilament));
            case "current_head":
                return Value(MacroValue.Int(config.HeadOf(call.CurrentFilament)));
            case "initial_tool":
                return Value(WriterValue("initial_extruder"));
            case "num_extruders":
                return Value(MacroValue.Int(config.Config.HeadCount));
            case "first_layer_height":
                return Config("initial_layer_print_height");
            case "temperature":
                return Overridden(Alias("nozzle_temperature"));
            case "first_layer_temperature":
                return Overridden(Alias("nozzle_temperature_initial_layer"));
            case "retract_length":
                return Alias("retraction_length");
            case "curr_bed_type":
                return Config("curr_bed_type");
            case "print_preset":
                return Config("print_settings_id");
            case "printer_preset":
                return Config("printer_settings_id");
            case "relative_e_axis":
                return Config("use_relative_e_distances");
            case "fan_speed":
                return Value(MacroValue.Int(0));
            case "max_print_height":
                {
                    MacroBinding h = Config("printable_height");
                    return Usable(h) && h.Value.IsNumeric ? Value(MacroValue.Float(Math.Floor(MacroOps.AsDouble(h.Value)))) : MacroConfigScope.Unavailable();
                }

            case "print_bed_min":
            case "print_bed_max":
            case "print_bed_size":
                return PrintBed(name);
            case "bed_temperature":
            case "bed_temperature_initial_layer":
            case "first_layer_bed_temperature":
            case "bed_temperature_initial_layer_single":
                return BedTemperature(name);
            case "chamber_cooling_mode":
                return ChamberCoolingMode();
            case "overall_chamber_temperature":
                return OverallChamberTemperature();
            case "next_head":
            case "next_nozzle_id":
            case "next_hotend":
                return Value(MacroValue.Int(config.HeadOf((int)WriterValue("next_extruder").IntValue)));
            case "next_filament_id":
                return Value(WriterValue("next_extruder"));
            case "current_filament_id":
                return Value(MacroValue.Int(CurrentFilamentId()));
            case "current_extruder_id":
            case "current_nozzle_id":
            case "current_hotend":
                return Value(MacroValue.Int(config.HeadOf(CurrentFilamentId())));
            case "old_retract_length":
                return Element("retraction_length", "previous_extruder");
            case "new_retract_length":
                return Element("retraction_length", "next_extruder");
            case "old_retract_length_toolchange":
                return Element("retract_length_toolchange", "previous_extruder");
            case "new_retract_length_toolchange":
                return Element("retract_length_toolchange", "next_extruder");
            case "old_filament_temp":
                return Element("nozzle_temperature", "previous_extruder");
            case "new_filament_temp":
                return call.TempOverride is { } nt ? Value(MacroValue.Int(nt.TempC)) : Element("nozzle_temperature", "next_extruder");
            default:
                throw new InvalidOperationException("no derivation for module-class variable '" + e.Name + "'");
        }
    }

    /// <summary>
    /// 原版 <c>current_filament_id</c>：耗材起止模板取 <c>filament_extruder_id</c>（收尾时逐耗材的 filament_end 取该耗材），
    /// 其余取写出器当前耗材（换料模板即旧耗材）。
    /// </summary>
    private int CurrentFilamentId() =>
        call.Point is InsertionPoint.FilamentStart or InsertionPoint.FilamentEnd ? (int)WriterValue("filament_extruder_id").IntValue : call.CurrentFilament;

    /// <summary>塔接口层温度覆盖（<see cref="MacroTempOverride"/>）：可用的按耗材向量把换入耗材的元素换成覆盖温度；无覆盖或不可用时原样。</summary>
    private MacroBinding Overridden(MacroBinding b)
    {
        if (call.TempOverride is not { } o || !Usable(b) || b.Value.Kind != MacroValueKind.Vector || o.Filament < 0 || o.Filament >= b.Value.Length)
        {
            return b;
        }

        var elements = new MacroValue[b.Value.Length];
        for (int i = 0; i < elements.Length; i++)
        {
            elements[i] = i == o.Filament ? MacroValue.Int(o.TempC) : b.Value.Elements[i];
        }

        return b with { Value = MacroValue.Vector(elements) };
    }

    private MacroBinding Alias(string key)
    {
        MacroBinding b = Config(key);
        return Usable(b) ? b with { SubscriptClass = MacroSubscriptClass.PerFilament } : b;
    }

    private MacroBinding Element(string key, string filamentVariable)
    {
        MacroBinding b = Config(key);
        long f = WriterValue(filamentVariable).IntValue;
        if (!Usable(b) || b.Value.Kind != MacroValueKind.Vector || f < 0 || f >= b.Value.Length)
        {
            return MacroConfigScope.Unavailable();
        }

        return Value(b.Value.Elements[(int)f]);
    }

    private MacroBinding PrintBed(string name)
    {
        EffectiveValue? v = config.Config.Effective.Get("printable_area");
        if (v is null || v.IsUnparsed || v.Count == 0)
        {
            return MacroConfigScope.Unavailable();
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (string text in v.Texts)
        {
            if (!ConfigTypes.TryParsePoint(text, out double x, out double y))
            {
                return MacroConfigScope.Unavailable();
            }

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        (double a, double b) = name switch
        {
            "print_bed_min" => (minX, minY),
            "print_bed_max" => (maxX, maxY),
            _ => (maxX - minX, maxY - minY),
        };
        return Value(MacroValue.Vector([MacroValue.Float(a), MacroValue.Float(b)]));
    }

    /// <summary>The bed types of <see cref="BedTypeTable"/> with <c>by_highest_temp</c>; any other bed type or formula makes the
    /// variables not supported (MACRO_UNSUPPORTED_VALUE), never a substitute value.</summary>
    private MacroBinding BedTemperature(string name)
    {
        MacroBinding bed = Config("curr_bed_type");
        MacroBinding formula = Config("bed_temperature_formula");
        if (!Usable(bed) || bed.Value.Kind != MacroValueKind.String
            || !BedTypeTable.TryGetKeys(bed.Value.StringValue, out string temperatureKey, out string initialLayerKey)
            || !Usable(formula) || formula.Value.Kind != MacroValueKind.String
            || !string.Equals(formula.Value.StringValue, BedTypeTable.SupportedFormula, StringComparison.Ordinal))
        {
            return MacroConfigScope.Unavailable(MacroCodes.UnsupportedValue);
        }

        MacroBinding plate = Alias(name == "bed_temperature" ? temperatureKey : initialLayerKey);
        if (name != "bed_temperature_initial_layer_single" || !Usable(plate))
        {
            return plate;
        }

        MacroValue used = WriterValue("is_extruder_used");
        long? max = null;
        for (int i = 0; i < plate.Value.Length && i < used.Length; i++)
        {
            MacroValue t = plate.Value.Elements[i];
            if (used.Elements[i].BoolValue && t.Kind == MacroValueKind.Int)
            {
                max = max is long m ? Math.Max(m, t.IntValue) : t.IntValue;
            }
        }

        return max is long result ? Value(MacroValue.Int(result)) : MacroConfigScope.Unavailable(MacroCodes.UnsupportedValue);
    }

    /// <summary>
    /// 〔Lix 3bd21e04 GCode.cpp〕: over the used filaments whose <c>filament_is_high_temperature</c> is false, any
    /// <c>temperature_vitrification</c> ≤ 50 → 2,
    /// else any ≤ 70 → 1, else 0. A missing or unparsable <c>filament_is_high_temperature</c> counts as not high-temperature; a missing or unparsable
    /// <c>temperature_vitrification</c> of a counted filament counts as ≤ 50 (never falls to 0). No used filament → not supported. A
    /// configuration key
    /// of the same name is ignored (this lookup precedes the configuration) and recorded as W-CFG by <see cref="MacroConfigScope.Diagnostics"/>.
    /// </summary>
    private MacroBinding ChamberCoolingMode()
    {
        MacroBinding high = Alias("filament_is_high_temperature");
        MacroBinding vitrification = Alias("temperature_vitrification");
        MacroValue used = WriterValue("is_extruder_used");
        bool any = false;
        long mode = 0;
        for (int i = 0; i < used.Length; i++)
        {
            if (!used.Elements[i].BoolValue)
            {
                continue;
            }

            any = true;
            MacroValue? h = ElementOf(high, i);
            if (h is { Kind: MacroValueKind.Bool } hv && hv.BoolValue)
            {
                continue;
            }

            // The key is coInts in the original; appendix A types it as a float, so the binding may hold either number kind.
            MacroValue? v = ElementOf(vitrification, i);
            double t = v is { Kind: MacroValueKind.Int } iv ? iv.IntValue : v is { Kind: MacroValueKind.Float } fv ? fv.FloatValue : double.NaN;
            if (!(t > 50))
            {
                mode = 2;
                break;
            }

            if (t <= 70)
            {
                mode = 1;
            }
        }

        return !any ? MacroConfigScope.Unavailable(MacroCodes.UnsupportedValue) : Value(MacroValue.Int(mode));
    }

    /// <summary>
    /// 原版 <c>overall_chamber_temperature</c>：各已用耗材 <c>chamber_temperature</c> 的最大值，起点 0（照 OrcaSlicer GCode.cpp：遍历
    /// <c>m_writer.extruders()</c>，即本作业用到的耗材）。
    /// 键缺失、读不出或某已用耗材没有元素时按"本引擎不提供"（不给替身值）。
    /// </summary>
    private MacroBinding OverallChamberTemperature()
    {
        MacroBinding temps = Alias("chamber_temperature");
        MacroValue used = WriterValue("is_extruder_used");
        long max = 0;
        for (int i = 0; i < used.Length; i++)
        {
            if (!used.Elements[i].BoolValue)
            {
                continue;
            }

            if (ElementOf(temps, i) is not { Kind: MacroValueKind.Int } t)
            {
                return MacroConfigScope.Unavailable(MacroCodes.UnsupportedValue);
            }

            max = Math.Max(max, t.IntValue);
        }

        return Value(MacroValue.Int(max));
    }

    /// <summary>Element <paramref name="i"/> of a usable vector binding; null when the binding or the element is missing.</summary>
    private static MacroValue? ElementOf(MacroBinding b, int i) =>
        Usable(b) && b.Value.Kind == MacroValueKind.Vector && i < b.Value.Length ? b.Value.Elements[i] : null;
}
