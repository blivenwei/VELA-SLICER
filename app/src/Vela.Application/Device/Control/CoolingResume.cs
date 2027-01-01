using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vela.Application.Device.Control;

/// <summary>Lets a print go on after its head was changed (D-DEV-007 3.8). The printer's own resume routine primes the head over the
/// waste chute and cuts the strand off while it is still soft: it sticks to the nozzle and drops on the plate. These are the same
/// commands with the same values, with the fan on for some seconds before the cut. Only for the routine known here: its text is read
/// with the printer's settings, and for any other the printer resumes by itself.</summary>
/// <param name="Retract">What the printer retracts for a pause, in mm.</param>
/// <param name="Unretract">What it gives back when the print goes on, in mm.</param>
/// <param name="Speed">Speed of the way back to the part in mm/s.</param>
public sealed record CoolingResume(double Retract, double Unretract, double Speed)
{
    /// <summary>SHA-256 of the routine without comments, empty lines and indents.</summary>
    public const string KnownRoutine = "c640d7aade4af07e5847d45fb68fc0d19ccde0d686dca02710e62c3b2dbb35ad";
    public const int CoolingMilliseconds = 5000;
    private const double PausedTemperature = 40, LowestPrimingTemperature = 170;

    /// <summary>From <c>configfile.settings</c>; null: another routine, or a printer without one.</summary>
    public static CoolingResume? FromSettings(JsonElement settings)
    {
        if (Section("gcode_macro inner_resume") is not { } routine || !routine.TryGetProperty("gcode", out var text) || text.ValueKind != JsonValueKind.String || Fingerprint(text.GetString()!) != KnownRoutine
            || Section("gcode_macro _client_variable") is not { } client) return null;
        return Value("variable_retract") is { } retract && Value("variable_unretract") is { } unretract && Value("variable_speed_move") is { } speed
            && retract is >= 0 and <= 10 && unretract is >= 0 and <= 10 && speed is > 0 and <= 1000 ? new(retract, unretract, speed) : null;

        JsonElement? Section(string name) => settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty(name, out var section) && section.ValueKind == JsonValueKind.Object ? section : null;
        double? Value(string name) => client.TryGetProperty(name, out var value)
            && double.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;
    }

    public static string Fingerprint(string routine)
    {
        ArgumentNullException.ThrowIfNull(routine);
        var lines = routine.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    /// <summary>The commands; null when the status lacks something they need or the printer has to do more or something else (home again
    /// after an error, a head that is not hot enough to prime): it resumes by itself then.</summary>
    public string? Script(PrinterStatusSnapshot status, PrinterLimits limits)
    {
        ArgumentNullException.ThrowIfNull(status); ArgumentNullException.ThrowIfNull(limits);
        if (status is not { State: PrintJobState.Paused, HoldsPause: true, MachineMainState: 1, MachineAction: 0, FeedsBatch: false,
                PausedHeads: { AfterError: false, CountsRetract: { } counted, HeadTemperature: > LowestPrimingTemperature and var temperature } paused }
            || status.Toolhead is not { } toolhead || !"XYZ".All(toolhead.IsHomed) || status.Filament(paused.Head)?.Present != true
            || status.Heater(PrinterStatusSnapshot.HeaterObjectOf(paused.Head))?.Retracted is not { } retracted) return null;
        var c = CultureInfo.InvariantCulture;
        string head = paused.Head.ToString(c);
        // As the routine reckons: what the file itself has retracted is not given back by the resume, the file does that.
        double held = Math.Max(0, retracted - (counted ? Retract : 0));
        double back = held <= Retract ? Retract : held + Retract - Unretract, given = held <= Retract ? Math.Max(0, Unretract - held) : 0;
        var heads = Enumerable.Range(0, PrinterStatusSnapshot.MaximumHeads).ToArray();
        // The head in use ends at the temperature it was printing with, whatever is kept for that head.
        double After(int h) => h == paused.Head ? temperature : paused.Temperatures[h];
        if (heads.Any(h => limits.For(PrinterStatusSnapshot.HeaterObjectOf(h)) is not { MaxTemp: { } highest } || !(Math.Max(After(h), paused.Temperatures[h]) <= highest))) return null;
        string Heat(string command, int h, double celsius) => string.Create(c, $"{command} S{celsius:0.###} T{h} A0");
        List<string> lines =
        [
            // For a status out of date: the printer takes no notice of it while paused, refuses it when no print is left (nothing below is
            // done then), and pauses a print that went on meanwhile, which the rest lets go on again.
            "PAUSE",
            // These can fail. The heads are still at the low temperature of the pause then, and the printer is free for another resume.
            "INNER_CHECK_AND_RELOAD_FILAMENT_INFO EXTRUDER=" + head + " IS_RUNOUT=" + (paused.RanOut ? "1" : "0"),
            "T" + head + " A0",
            "SM_PRINT_AUTO_FEED EXTRUDER=" + head,
            "MOVE_TO_DISCARD_FILAMENT_POSITION",
            "G4 P200",
            "M400",
            "CHECK_FILAMENT_RUNOUT SENSOR=e" + head + "_filament",
            "SET_ACTION_CODE ACTION=PRINT_RESUMING",
            "M107",
            .. heads.Select(h => Heat("M104", h, paused.Temperatures[h])),
            .. heads.Where(h => paused.Temperatures[h] >= LowestPrimingTemperature).Select(h => Heat("M109", h, paused.Temperatures[h])),
            Heat("M109", paused.Head, temperature),
            "_CLIENT_EXTRUDE LENGTH=20 SPEED=2",
            string.Create(c, $"_CLIENT_RETRACT LENGTH={back:0.##########}"),
            "M400",
            "M106 S255",
            // The strand sets before it is cut off. The rest is as it was.
            "G4 P" + CoolingMilliseconds.ToString(c),
            "M400",
            "M204 S10000",
            "INNER_CUTOFF_BASE_DISCARD",
            "INNER_ROUGHLY_CLEAN_NOZZLE_BASE_DISCARD",
            "INNER_DISCARD_FILAMENT_BASE_DISCARD",
            "G90",
            "G1 Y250 F12000",
            "SET_ACTION_CODE ACTION=IDLE",
            // Out of filament here, the script ends at the check: the heads are set to the temperature of a pause for that moment.
            .. heads.Where(h => After(h) > 0).Select(h => Heat("M104", h, PausedTemperature)),
            "CHECK_FILAMENT_RUNOUT SENSOR=e" + head + "_filament",
            .. heads.Where(h => After(h) > 0).Select(h => Heat("M104", h, After(h))),
            string.Create(c, $"RESUME_BASE VELOCITY={Speed:0.###} MOVE_ACCEL=10000 EXTRUDE={given:0.##########}"),
            "SET_GCODE_VARIABLE MACRO=INNER_RESUME VARIABLE=is_pause_on_err VALUE=False",
            "SET_GCODE_VARIABLE MACRO=INNER_RESUME VARIABLE=pos_e_compensation VALUE=False",
            "SET_GCODE_VARIABLE MACRO=INNER_RESUME VARIABLE=is_runout VALUE=0",
        ];
        return string.Join('\n', lines);
    }

    /// <summary>The printer's own resume after <see cref="Script"/> ended with an error: a script that stops half-way leaves the printer
    /// "resuming", and then it takes no resume. Refused when no print is left or it goes on already.</summary>
    public const string OwnResumeAfterFailure = "SET_ACTION_CODE ACTION=IDLE MAIN_STATE=PRINTING\nRESUME";
}
