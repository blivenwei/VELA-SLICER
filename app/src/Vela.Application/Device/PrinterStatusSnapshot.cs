using System.Collections.Immutable;
using System.Text.Json;

namespace Vela.Application.Device;

public enum PrintJobState { Unknown, Standby, Printing, Paused, Complete, Cancelled, Error }

public sealed record HeaterReading(string Name, double? Temperature, double? Target, double? Power)
{
    public bool? CanExtrude { get; init; }
    public double? NozzleDiameter { get; init; }
    /// <summary>The pressure advance K the head uses now (heads only).</summary>
    public double? PressureAdvance { get; init; }
    public int HeadIndex => PrinterStatusSnapshot.HeadIndexOf(Name);
    public bool IsHeating(double margin = 2) => Target is > 0 && Temperature is { } t && t < Target.Value - margin;
}

public sealed record FanReading(string Name, double? Speed);

public sealed record LedReading(string Name, double? White);

public sealed record HeadFilament(int Head, string? Type, string? Vendor, string? SubType, string? ColorRgba, bool? Present)
{
    /// <summary>print_task_config.filament_official: read from the official RFID tag; the U1 refuses edits (no FORCE).</summary>
    public bool? Official { get; init; }
}

public sealed record ToolheadReading(string? HomedAxes, ImmutableArray<double> Minimum, ImmutableArray<double> Maximum, ImmutableArray<double> Position)
{
    public bool IsHomed(char axis) => HomedAxes is { } h && h.Contains(char.ToLowerInvariant(axis), StringComparison.Ordinal);
    public bool HasLimits => Minimum.Length == 3 && Maximum.Length == 3 && Position.Length == 3;
}

/// <summary>One labelled part of the running file (Klipper exclude_object): the printer's name, its outline on the bed in mm (empty when
/// the file gives none) and whether the printer skips it.</summary>
public sealed record PrintPart(string Name, ImmutableArray<(double X, double Y)> Outline, bool Skipped);

/// <summary>One read-only status poll (whitelist objects only). Every field is optional; the UI shows "—" for what is missing.</summary>
public sealed record PrinterStatusSnapshot(
    PrintJobState State,
    string? RawState,
    string? KlippyState,
    string? KlippyMessage,
    string? Filename,
    long? FilePosition,
    long? FileSize,
    double? Progress,
    double? PrintDuration,
    double? TotalDuration,
    int? CurrentLayer,
    int? TotalLayers,
    string? ActiveTool,
    ImmutableArray<HeaterReading> Heaters,
    ImmutableArray<int> ExtruderMap,
    string? DisplayMessage,
    string? PrintMessage)
{
    public const int MaximumHeads = 4;
    public static readonly string[] HeaterObjects = ["extruder", "extruder1", "extruder2", "extruder3", "heater_bed"];
    /// <summary>U1 fans: part fan of head 1 (<c>fan</c>), part fans of heads 2-4 and the chamber fan. Klipper leaves unknown objects
    /// out of the answer, so other printers simply report fewer.</summary>
    public static readonly string[] FanObjects = ["fan", "fan_generic e1_fan", "fan_generic e2_fan", "fan_generic e3_fan", "fan_generic cavity_fan"];
    public static readonly string[] LedObjects = ["led cavity_led"];
    public const string ChamberSensor = "temperature_sensor cavity";

    public static IReadOnlyDictionary<string, IReadOnlyList<string>?> Query { get; } = BuildQuery();

    private static Dictionary<string, IReadOnlyList<string>?> BuildQuery()
    {
        var query = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal)
        {
            ["webhooks"] = ["state", "state_message"],
            ["print_stats"] = ["state", "filename", "print_duration", "total_duration", "info", "message"],
            ["virtual_sdcard"] = ["file_position", "file_size", "progress", "is_active"],
            ["toolhead"] = ["extruder", "homed_axes", "axis_minimum", "axis_maximum", "position"],
            ["display_status"] = ["message", "progress"],
            ["print_task_config"] = ["extruder_map_table", "filament_type", "filament_vendor", "filament_sub_type", "filament_color_rgba", "filament_exist", "filament_official",
                "flow_calibrate", "flow_calib_extruders", "extruders_used", "auto_bed_leveling"],
            ["gcode_move"] = ["speed_factor"],
            ["idle_timeout"] = ["state"],
            ["machine_state_manager"] = ["main_state", "action_code"],
            [ChamberSensor] = ["temperature"],
            ["exclude_object"] = ["objects", "excluded_objects"],
        };
        foreach (var heater in HeaterObjects) query[heater] = heater == "heater_bed" ? ["temperature", "target", "power"] : ["temperature", "target", "power", "can_extrude", "nozzle_diameter", "pressure_advance"];
        foreach (var fan in FanObjects) query[fan] = ["speed"];
        foreach (var led in LedObjects) query[led] = ["color_data"];
        return query;
    }

    public ImmutableArray<FanReading> Fans { get; init; } = [];
    public ImmutableArray<LedReading> Leds { get; init; } = [];
    public ImmutableArray<HeadFilament> Filaments { get; init; } = [];
    public double? ChamberTemperature { get; init; }
    public ToolheadReading? Toolhead { get; init; }
    public double? SpeedFactor { get; init; }
    public string? IdleState { get; init; }
    public int? MachineMainState { get; init; }
    public int? MachineAction { get; init; }
    /// <summary>display_status.progress: the file's M73 P value (slicer time progress, 0..1) while M73 is set; Klipper
    /// reports the byte progress (<see cref="Progress"/>) instead when the file has no M73 or the print is paused.</summary>
    public double? DisplayProgress { get; init; }
    /// <summary>The running job's start options from print_task_config (flow_calibrate; heads in extruders_used and
    /// flow_calib_extruders; auto_bed_leveling). Null when the firmware does not report flow_calibrate. Only meaningful while a job
    /// is active (the U1 resets them when idle).</summary>
    public PrintStartFlags? JobStartFlags { get; init; }
    /// <summary>The parts of the file the printer runs, in the file's order; empty for a file without part labels.</summary>
    public ImmutableArray<PrintPart> Parts { get; init; } = [];

    public int ActiveHead => HeadIndexOf(ActiveTool);
    public bool IsJobActive => State is PrintJobState.Printing or PrintJobState.Paused;
    public HeaterReading? Heater(string name) => Heaters.IsDefaultOrEmpty ? null : Heaters.FirstOrDefault(h => h.Name == name);
    public FanReading? Fan(string name) => Fans.IsDefaultOrEmpty ? null : Fans.FirstOrDefault(f => f.Name == name);
    public HeadFilament? Filament(int head) => Filaments.IsDefaultOrEmpty ? null : Filaments.FirstOrDefault(f => f.Head == head);

    public static int HeadIndexOf(string? name)
    {
        if (name == "extruder") return 0;
        if (name is { Length: 9 } && name.StartsWith("extruder", StringComparison.Ordinal) && name[8] is >= '1' and <= '9') return name[8] - '0';
        return -1;
    }

    public static string HeaterObjectOf(int head) => head == 0 ? "extruder" : "extruder" + head.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static PrinterStatusSnapshot Parse(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
            throw new JsonException("Objects query result has no status object.");
        var stats = Object(status, "print_stats");
        var sd = Object(status, "virtual_sdcard");
        var webhooks = Object(status, "webhooks");
        var display = Object(status, "display_status");
        var info = stats is { } s ? Object(s, "info") : null;
        string? raw = String(stats, "state");
        var heaters = ImmutableArray.CreateBuilder<HeaterReading>();
        foreach (var name in HeaterObjects)
            if (Object(status, name) is { } heater)
                heaters.Add(new(name, Number(heater, "temperature"), Number(heater, "target"), Number(heater, "power")) { CanExtrude = Bool(heater, "can_extrude"), NozzleDiameter = Number(heater, "nozzle_diameter") is > 0 and < 10 and var d ? d : null,
                    PressureAdvance = Number(heater, "pressure_advance") });
        var map = ImmutableArray<int>.Empty;
        var filaments = ImmutableArray<HeadFilament>.Empty;
        PrintStartFlags? startFlags = null;
        if (Object(status, "print_task_config") is { } config)
        {
            if (Bool(config, "flow_calibrate") is { } flow)
            {
                var used = Items(config, "extruders_used"); var allowed = Items(config, "flow_calib_extruders");
                static bool? Flag(List<JsonElement>? items, int i) => items is not null && i < items.Count && items[i].ValueKind is JsonValueKind.True or JsonValueKind.False ? items[i].GetBoolean() : null;
                int heads = Enumerable.Range(0, MaximumHeads).Count(h => Flag(used, h) == true && Flag(allowed, h) != false);
                startFlags = new(flow, heads, Bool(config, "auto_bed_leveling") == true, PrintStartFlagsSource.Printer);
            }
            if (config.TryGetProperty("extruder_map_table", out var table) && table.ValueKind == JsonValueKind.Array)
            {
                var builder = ImmutableArray.CreateBuilder<int>();
                foreach (var item in table.EnumerateArray().Take(32))
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var head)) builder.Add(head);
                map = builder.ToImmutable();
            }
            var types = Items(config, "filament_type");
            var colors = Items(config, "filament_color_rgba");
            if (types is not null || colors is not null)
            {
                var vendors = Items(config, "filament_vendor"); var subs = Items(config, "filament_sub_type"); var exist = Items(config, "filament_exist");
                var official = Items(config, "filament_official");
                filaments = Enumerable.Range(0, MaximumHeads).Select(h => new HeadFilament(h, Item(types, h), Item(vendors, h), Item(subs, h),
                    Item(colors, h) is { } c && c.Length is 6 or 8 && c.All(char.IsAsciiHexDigit) ? c.ToUpperInvariant() : null,
                    exist is { } e && h < e.Count && e[h].ValueKind is JsonValueKind.True or JsonValueKind.False ? e[h].GetBoolean() : null)
                {
                    Official = official is { } o && h < o.Count && o[h].ValueKind is JsonValueKind.True or JsonValueKind.False ? o[h].GetBoolean() : null,
                }).ToImmutableArray();
            }
        }
        var fans = FanObjects.Where(f => Object(status, f) is not null).Select(f => new FanReading(f, Number(Object(status, f), "speed"))).ToImmutableArray();
        var leds = LedObjects.Where(l => Object(status, l) is not null).Select(l => new LedReading(l, LedWhite(Object(status, l)!.Value))).ToImmutableArray();
        ToolheadReading? toolhead = null;
        if (Object(status, "toolhead") is { } th && (th.TryGetProperty("homed_axes", out _) || th.TryGetProperty("position", out _)))
            toolhead = new(String(th, "homed_axes"), Vector(th, "axis_minimum"), Vector(th, "axis_maximum"), Vector(th, "position"));
        var machine = Object(status, "machine_state_manager");
        return new(ParseState(raw), raw, String(webhooks, "state"), String(webhooks, "state_message"),
            String(stats, "filename") is { Length: > 0 } file ? file : null,
            Integer(sd, "file_position"), Integer(sd, "file_size"), Number(sd, "progress"),
            Number(stats, "print_duration"), Number(stats, "total_duration"),
            (int?)Integer(info, "current_layer"), (int?)Integer(info, "total_layer"),
            String(Object(status, "toolhead"), "extruder"), heaters.ToImmutable(), map,
            String(display, "message") is { Length: > 0 } m ? m : null,
            String(stats, "message") is { Length: > 0 } pm ? pm : null)
        {
            Fans = fans, Leds = leds, Filaments = filaments, ChamberTemperature = Number(Object(status, ChamberSensor), "temperature"), Toolhead = toolhead,
            SpeedFactor = Number(Object(status, "gcode_move"), "speed_factor"), IdleState = String(Object(status, "idle_timeout"), "state"),
            MachineMainState = (int?)Integer(machine, "main_state"), MachineAction = (int?)Integer(machine, "action_code"),
            DisplayProgress = Number(display, "progress"), JobStartFlags = startFlags,
            Parts = ReadParts(Object(status, "exclude_object")),
        };
    }

    private static ImmutableArray<PrintPart> ReadParts(JsonElement? exclude)
    {
        if (exclude is not { } e || !e.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array) return [];
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        if (e.TryGetProperty("excluded_objects", out var excluded) && excluded.ValueKind == JsonValueKind.Array)
            foreach (var item in excluded.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) skipped.Add(item.GetString()!);
        var parts = ImmutableArray.CreateBuilder<PrintPart>();
        foreach (var item in objects.EnumerateArray())
        {
            if (String(item, "name") is not { Length: > 0 } name || parts.Any(p => p.Name == name)) continue;
            var outline = ImmutableArray.CreateBuilder<(double, double)>();
            if (item.TryGetProperty("polygon", out var polygon) && polygon.ValueKind == JsonValueKind.Array)
                foreach (var point in polygon.EnumerateArray())
                    if (point.ValueKind == JsonValueKind.Array && point.GetArrayLength() >= 2 && point[0].ValueKind == JsonValueKind.Number && point[1].ValueKind == JsonValueKind.Number)
                        outline.Add((point[0].GetDouble(), point[1].GetDouble()));
            parts.Add(new(name, outline.Count >= 3 ? outline.ToImmutable() : [], skipped.Contains(name)));
        }
        return parts.ToImmutable();
    }

    public static PrintJobState ParseState(string? state) => state switch
    {
        "standby" => PrintJobState.Standby,
        "printing" => PrintJobState.Printing,
        "paused" => PrintJobState.Paused,
        "complete" => PrintJobState.Complete,
        "cancelled" => PrintJobState.Cancelled,
        "error" => PrintJobState.Error,
        _ => PrintJobState.Unknown,
    };

    private static List<JsonElement>? Items(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Take(MaximumHeads).ToList() : null;

    private static string? Item(List<JsonElement>? items, int index) =>
        items is not null && index < items.Count && items[index].ValueKind == JsonValueKind.String && items[index].GetString() is { Length: > 0 and <= 64 } s ? s : null;

    private static double? LedWhite(JsonElement led)
    {
        if (!led.TryGetProperty("color_data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
        foreach (var first in data.EnumerateArray())
        {
            if (first.ValueKind != JsonValueKind.Array) return null;
            var channels = first.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.Number && c.TryGetDouble(out var v) && double.IsFinite(v) ? v : 0).ToList();
            if (channels.Count == 0) return null;
            return Math.Clamp(channels.Count >= 4 ? Math.Max(channels[3], channels.Take(3).Min()) : channels.Max(), 0, 1);
        }
        return null;
    }

    private static ImmutableArray<double> Vector(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) return [];
        var items = value.EnumerateArray().Take(4).ToList();
        if (items.Count < 3 || items.Take(3).Any(i => i.ValueKind != JsonValueKind.Number || !double.IsFinite(i.GetDouble()))) return [];
        return items.Take(3).Select(i => i.GetDouble()).ToImmutableArray();
    }

    private static JsonElement? Object(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? String(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? Bool(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static double? Number(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    private static long? Integer(JsonElement? parent, string name) =>
        Number(parent, name) is { } number && number >= long.MinValue && number <= long.MaxValue ? (long)Math.Round(number) : null;
}
