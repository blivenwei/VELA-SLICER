using System.Collections.Immutable;
using System.Globalization;

namespace Vela.Application.Device.Control;

public enum DeviceCommandKind { Pause, Resume, Cancel, SetTemperature, SetFan, SetSpeedFactor, SetLed, Home, Jog, Extrude, LoadFilament, UnloadFilament, SetFilament, SkipParts, ChangeHeads, PauseAtLayer, SetAutoRefill }

/// <summary>Filament settings of one head as Snapmaker Orca writes them (colour RRGGBBAA).</summary>
public sealed record FilamentSetting(string Vendor, string Type, string SubType, string ColorRgba);

public sealed record DeviceCommand(DeviceCommandKind Kind, string? Target = null, double Value = 0, char Axis = '\0', bool Confirmed = false)
{
    public FilamentSetting? Filament { get; init; }
    /// <summary>The printer's names of the parts to skip (<see cref="SkipParts"/>).</summary>
    public ImmutableArray<string> Parts { get; init; } = [];
    /// <summary>The new heads of a paused print (<see cref="ChangeHeads"/>).</summary>
    public HeadChangePlan? Heads { get; init; }
    /// <summary>Gives the filaments of the paused print other heads. <paramref name="again"/>: the same plan once more after it failed
    /// half-way (the printer then reports no paused print).</summary>
    public static DeviceCommand ChangeHeads(HeadChangePlan plan, bool again = false) => new(DeviceCommandKind.ChangeHeads, plan.File, Confirmed: again) { Heads = plan };
    /// <summary>The printer pauses by itself before it prints <paramref name="layer"/> (1-based); 0 takes that back. It keeps one layer.</summary>
    public static DeviceCommand PauseAtLayer(int layer) => new(DeviceCommandKind.PauseAtLayer, Value: layer);
    /// <summary>The printer's own refill from another head on or off (the whole printer; it keeps the setting).</summary>
    public static DeviceCommand SetAutoRefill(bool on) => new(DeviceCommandKind.SetAutoRefill, Value: on ? 1 : 0);
    public static DeviceCommand SetFilament(int head, FilamentSetting setting) =>
        new(DeviceCommandKind.SetFilament, head.ToString(CultureInfo.InvariantCulture), head) { Filament = setting };
    public static DeviceCommand Pause() => new(DeviceCommandKind.Pause);
    public static DeviceCommand Resume() => new(DeviceCommandKind.Resume);
    /// <summary>Lets the print go on after its head was changed: the purge is cooled before it is cut off (<see cref="CoolingResume"/>)
    /// where the printer's own routine is known, else as <see cref="Resume"/>.</summary>
    public static DeviceCommand ResumeCooled() => new(DeviceCommandKind.Resume) { Cools = true };
    public bool Cools { get; init; }
    /// <summary>The printer's own resume after <see cref="ResumeCooled"/> failed.</summary>
    public static DeviceCommand ResumeAfterFailure() => new(DeviceCommandKind.Resume) { AfterFailure = true };
    public bool AfterFailure { get; init; }
    /// <summary>What the printer answers in the end counts, however long it takes.</summary>
    public bool WaitsForAnswer => Cools || AfterFailure;
    public static DeviceCommand Cancel(bool confirmed) => new(DeviceCommandKind.Cancel, Confirmed: confirmed);
    /// <summary>Heater object (extruder, extruder1..3, heater_bed) and target °C (0 = off).</summary>
    public static DeviceCommand SetTemperature(string heater, double celsius) => new(DeviceCommandKind.SetTemperature, heater, celsius);
    public static DeviceCommand SetFan(string fan, double speed) => new(DeviceCommandKind.SetFan, fan, speed);
    public static DeviceCommand SetSpeedFactor(double percent) => new(DeviceCommandKind.SetSpeedFactor, Value: percent);
    public static DeviceCommand SetLed(string led, double white) => new(DeviceCommandKind.SetLed, led, white);
    public static DeviceCommand Home() => new(DeviceCommandKind.Home);
    public static DeviceCommand Jog(char axis, double millimetres) => new(DeviceCommandKind.Jog, Value: millimetres, Axis: char.ToUpperInvariant(axis));
    /// <summary>Extrude (positive) or retract (negative) on head 0..3; only the head in use (picked) can extrude.</summary>
    public static DeviceCommand Extrude(int head, double millimetres) => new(DeviceCommandKind.Extrude, head.ToString(CultureInfo.InvariantCulture), millimetres);
    /// <summary>U1 feeder load / unload of head 0..3 (firmware AUTO_FEEDING); only sent when confirmed.</summary>
    public static DeviceCommand Load(int head, bool confirmed) => new(DeviceCommandKind.LoadFilament, head.ToString(CultureInfo.InvariantCulture), head, Confirmed: confirmed);
    /// <summary>Skips parts of the running file <paramref name="file"/> for the rest of the print; only sent when confirmed (the printer
    /// has no way back in the app).</summary>
    public static DeviceCommand SkipParts(string? file, ImmutableArray<string> parts, bool confirmed) =>
        new(DeviceCommandKind.SkipParts, file, parts.Length, Confirmed: confirmed) { Parts = parts };
    public static DeviceCommand Unload(int head, bool confirmed) => new(DeviceCommandKind.UnloadFilament, head.ToString(CultureInfo.InvariantCulture), head, Confirmed: confirmed);

    public override string ToString() => Kind + (Target is null ? "" : " " + Target) + (Axis == '\0' ? "" : " " + Axis)
        + (Kind is DeviceCommandKind.Pause or DeviceCommandKind.ChangeHeads or DeviceCommandKind.Resume or DeviceCommandKind.Home or DeviceCommandKind.Cancel ? "" : " " + Value.ToString("0.###", CultureInfo.InvariantCulture));
}

public enum GateRefusal
{
    None, Disconnected, Stale, NotReady, Busy, PrintActive, NotPrinting, NotPaused, NeedsConfirmation, UnknownTarget, LimitUnknown,
    OutOfRange, NotHomed, AxisLimitUnknown, AtAxisLimit, TooCold, InvalidValue, NotSupported, ActiveHeadOff, NotActiveHead,
    FilamentNotLoaded, OfficialFilament, NoPartInformation, LastPart, SkipUnconfirmed, JobChanged,
    OtherMaterial, OtherNozzle, InSkippedPart, NothingChanged, ActiveFilamentUnknown, NoHeldPause, FileGone,
}

/// <summary>What is sent: a POST to <see cref="Path"/> with <see cref="Script"/> as G-code, or, when <see cref="Path"/> is
/// <see cref="RpcPath"/>, the websocket JSON-RPC method <see cref="Script"/> with <see cref="RpcParams"/>.</summary>
public sealed record DeviceRequest(string Path, string? Script, string? RpcParams = null)
{
    /// <summary>G-code posted instead when the JSON-RPC call fails (older firmware without the method, an error answer, no answer).
    /// Only for idempotent settings: sending both leaves the printer in the same state.</summary>
    public string? FallbackScript { get; init; }
    public const string PausePath = "/printer/print/pause", ResumePath = "/printer/print/resume", CancelPath = "/printer/print/cancel", ScriptPath = "/printer/gcode/script";
    public const string RpcPath = "rpc";
    public bool IsRpc => Path == RpcPath;
}

public sealed record GateDecision(bool Allowed, GateRefusal Refusal, string Reason, DeviceRequest? Request)
{
    public static GateDecision Refuse(GateRefusal refusal, string reason) => new(false, refusal, reason, null);
}

/// <summary>The single decision point for every device page command (safety). Commands need a fresh status of the same printer with
/// Klipper "ready". Pause / resume / cancel follow the print state (cancel only when confirmed). Speed, fans, light and temperature
/// setpoints are allowed while printing, but the active head is never switched off mid-print. Homing, jogging, extruding and
/// load/unload only on an idle printer with a known print state; extrude / load also need min_extrude_temp, can_extrude and the
/// active head. Other heads are given to a print only while it is paused and homed, at the very place the change was made for, and only
/// heads with the same material and nozzle; that script holds no move, no heating and no extrusion. The resume after it does what the printer's
/// own resume does, and only on a printer whose own routine is known. Parts are skipped only in the running file they were chosen from, and never the last one. Jogs stay inside the reported axis limits, at most 50 mm per step. Pure: same command + snapshot + time = same
/// decision.</summary>
public static partial class DeviceCommandGate
{
    public static readonly TimeSpan MaximumStatusAge = TimeSpan.FromSeconds(10);
    /// <summary>Print speed range of Snapmaker Orca's U1 device page ("Print speed must be set between 50% and 150%"); the firmware
    /// itself has no cap.</summary>
    public const double MinimumSpeedPercent = 50, MaximumSpeedPercent = 150, StandardSpeedPercent = 100;
    public const double MaximumJogMillimetres = 50, MaximumExtrudeMillimetres = 50;
    /// <summary>Speed levels of the device page: 70-150 % in 10 % steps (owner 12-14), 100 % = standard.</summary>
    public static readonly System.Collections.Immutable.ImmutableArray<int> SpeedLevels = [70, 80, 90, 100, 110, 120, 130, 140, 150];
    public const string PrintSpeedMethod = "printer.control.print_speed";
    public const double XyFeedrate = 6000, ZFeedrate = 600, ExtrudeFeedrate = 300, DefaultMinExtrudeTemp = 170;

    public static GateDecision Evaluate(DeviceCommand command, DeviceSnapshot? snapshot, DateTimeOffset now, Upload.PrinterAddress? printer = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!double.IsFinite(command.Value)) return GateDecision.Refuse(GateRefusal.InvalidValue, "value is not a number");
        if (snapshot is null || snapshot.Connection != DeviceConnectionState.Connected || snapshot.Status is not { } status)
            return GateDecision.Refuse(GateRefusal.Disconnected, "printer not connected");
        if (printer is not null && snapshot.Address != printer) return GateDecision.Refuse(GateRefusal.Disconnected, "status is from another printer");
        if (snapshot.LastUpdate is not { } at || now - at > MaximumStatusAge || at - now > MaximumStatusAge)
            return GateDecision.Refuse(GateRefusal.Stale, "printer status is out of date");
        if (status.KlippyState != "ready") return GateDecision.Refuse(GateRefusal.NotReady, "Klipper is not ready (" + (status.KlippyState ?? "unknown") + ")");
        bool printing = status.State == PrintJobState.Printing, paused = status.State == PrintJobState.Paused;
        switch (command.Kind)
        {
            case DeviceCommandKind.Pause:
                return printing ? Allow(DeviceRequest.PausePath, null) : GateDecision.Refuse(GateRefusal.NotPrinting, "no print is running");
            case DeviceCommandKind.Resume:
                if (!paused) return GateDecision.Refuse(GateRefusal.NotPaused, "the print is not paused");
                return snapshot.Limits is { Resume: { } resume } known && (command.Cools ? resume.Script(status, known) : command.AfterFailure && status is { HoldsPause: true, MachineMainState: MachinePrinting } ? CoolingResume.OwnResumeAfterFailure : null) is { } text
                    ? Script(text) : Allow(DeviceRequest.ResumePath, null);
            case DeviceCommandKind.Cancel:
                if (!printing && !paused) return GateDecision.Refuse(GateRefusal.NotPrinting, "no print to stop");
                return command.Confirmed ? Allow(DeviceRequest.CancelPath, null) : GateDecision.Refuse(GateRefusal.NeedsConfirmation, "stopping needs a confirmation");
            case DeviceCommandKind.PauseAtLayer:
                if (status.PausesAtLayer is null) return GateDecision.Refuse(GateRefusal.NotSupported, "the printer has no pause at a layer");
                if (!printing && !paused) return GateDecision.Refuse(GateRefusal.NotPrinting, "no print is running");
                if (command.Value == 0) return Script("SET_PAUSE_AT_LAYER ENABLE=0 LAYER=0");
                // It stops at the line that begins the layer: one already begun would never come.
                if (command.Value != Math.Floor(command.Value) || command.Value <= (status.CurrentLayer ?? 0) || command.Value > (status.TotalLayers ?? 0))
                    return GateDecision.Refuse(GateRefusal.OutOfRange, "the layer is not ahead");
                return Script("SET_PAUSE_AT_LAYER ENABLE=1 LAYER=" + Number(command.Value, "0"));
            case DeviceCommandKind.ChangeHeads:
                return ChangeHeads(command, status);
            case DeviceCommandKind.SetAutoRefill:
                return status.AutoRefill is null ? GateDecision.Refuse(GateRefusal.NotSupported, "the printer reports no automatic refill")
                    : Script("SET_PRINT_PREFERENCES AUTO_REPLENISH_FILAMENT=" + (command.Value != 0 ? "1" : "0"));
            case DeviceCommandKind.SkipParts:
                return printing || paused ? SkipParts(command, status) : GateDecision.Refuse(GateRefusal.NotPrinting, "no print is running");
            case DeviceCommandKind.SetSpeedFactor:
            {
                double percent = Math.Round(command.Value);
                if (percent < MinimumSpeedPercent || percent > MaximumSpeedPercent) return GateDecision.Refuse(GateRefusal.OutOfRange, "speed must be 50-150 %");
                // Snapmaker Orca's U1 page: printer.control.print_speed {"percentage": n} (firmware handle_control_print_speed, the same
                // speed factor as M220 S, also kept for power-loss resume). Moonraker defaults a missing percentage to 0, so n is always
                // sent. M220 when the call fails (older firmware).
                return new(true, GateRefusal.None, "ok", new DeviceRequest(DeviceRequest.RpcPath, PrintSpeedMethod, "{\"percentage\":" + Number(percent, "0") + "}")
                { FallbackScript = "M220 S" + Number(percent, "0") });
            }
            case DeviceCommandKind.SetFan:
            {
                if (command.Target is not { } fan || !PrinterStatusSnapshot.FanObjects.Contains(fan) || status.Fan(fan) is null)
                    return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown fan");
                if (command.Value is < 0 or > 1) return GateDecision.Refuse(GateRefusal.OutOfRange, "fan speed must be 0-100 %");
                return Script(fan == "fan" ? "M106 S" + Number(Math.Round(command.Value * 255), "0") : "SET_FAN_SPEED FAN=" + fan["fan_generic ".Length..] + " SPEED=" + Number(command.Value, "0.00"));
            }
            case DeviceCommandKind.SetTemperature:
            {
                // Setpoints also while printing or paused, but the printing head is never switched off mid-print.
                if (command.Target is not { } heater || !PrinterStatusSnapshot.HeaterObjects.Contains(heater) || status.Heater(heater) is null)
                    return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown heater");
                if (snapshot.Limits?.For(heater)?.MaxTemp is not { } max || max <= 0) return GateDecision.Refuse(GateRefusal.LimitUnknown, "maximum temperature of " + heater + " unknown");
                double target = Math.Round(command.Value);
                if (target < 0 || target > max) return GateDecision.Refuse(GateRefusal.OutOfRange, "target must be 0-" + Number(max, "0") + " °C");
                if (target == 0 && (printing || paused) && heater != "heater_bed" && PrinterStatusSnapshot.HeadIndexOf(heater) == status.ActiveHead)
                    return GateDecision.Refuse(GateRefusal.ActiveHeadOff, "the printing head cannot be switched off during a print");
                return Script("SET_HEATER_TEMPERATURE HEATER=" + heater + " TARGET=" + Number(target, "0"));
            }
            case DeviceCommandKind.SetFilament:
                return Filament(command, status);
            case DeviceCommandKind.SetLed:
            {
                if (command.Target is not { } led || !PrinterStatusSnapshot.LedObjects.Contains(led) || status.Leds.IsDefaultOrEmpty || status.Leds.All(l => l.Name != led))
                    return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown light");
                if (command.Value is < 0 or > 1) return GateDecision.Refuse(GateRefusal.OutOfRange, "light level must be 0-100 %");
                // Snapmaker Orca's light switch: printer.control.led over the websocket, not a queued G-code, so it answers during a print.
                return new(true, GateRefusal.None, "ok", new DeviceRequest(DeviceRequest.RpcPath, "printer.control.led",
                    "{\"name\":\"" + led["led ".Length..] + "\",\"white\":" + (command.Value >= 0.5 ? "1" : "0") + "}"));
            }
        }
        if (printing || paused) return GateDecision.Refuse(GateRefusal.PrintActive, "not allowed while a print is running or paused");
        if (status.State == PrintJobState.Unknown) return GateDecision.Refuse(GateRefusal.NotReady, "print state unknown");
        if (status.IdleState == "Printing" || status.MachineMainState is { } main && main != 0 || status.MachineAction is { } action && action != 0)
            return GateDecision.Refuse(GateRefusal.Busy, "the printer is busy");
        var limits = snapshot.Limits;
        switch (command.Kind)
        {
            case DeviceCommandKind.Home:
                return Script("G28");
            case DeviceCommandKind.Jog:
                return Jog(command, status, limits);
            case DeviceCommandKind.Extrude:
            {
                if (command.Value == 0 || Math.Abs(command.Value) > MaximumExtrudeMillimetres) return GateDecision.Refuse(GateRefusal.OutOfRange, "extrude 0-50 mm");
                if (status.ActiveHead < 0) return GateDecision.Refuse(GateRefusal.UnknownTarget, "active head unknown");
                // The page names the head; extruding another head would need a tool change (motion), so only the head
                // in use is allowed.
                if (command.Target is not { } target || !int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var head) || head is < 0 or >= PrinterStatusSnapshot.MaximumHeads)
                    return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown head");
                if (head != status.ActiveHead) return GateDecision.Refuse(GateRefusal.NotActiveHead, "only the head in use can extrude");
                if (Cold(status, limits, status.ActiveHead) is { } cold) return cold;
                return Script("SAVE_GCODE_STATE NAME=orca_device_extrude\nM83\nG1 E" + Number(command.Value, "0.###") + " F" + Number(ExtrudeFeedrate, "0")
                    + "\nRESTORE_GCODE_STATE NAME=orca_device_extrude");
            }
            case DeviceCommandKind.LoadFilament or DeviceCommandKind.UnloadFilament:
            {
                int head = (int)command.Value;
                if (head != command.Value || head is < 0 or >= PrinterStatusSnapshot.MaximumHeads || status.Heater(PrinterStatusSnapshot.HeaterObjectOf(head)) is null)
                    return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown head");
                if (status.MachineMainState is null) return GateDecision.Refuse(GateRefusal.NotSupported, "filament load/unload needs the U1 feeder");
                if (Cold(status, limits, head) is { } cold) return cold;
                if (!command.Confirmed) return GateDecision.Refuse(GateRefusal.NeedsConfirmation, "load/unload needs a confirmation");
                return Script("AUTO_FEEDING EXTRUDER=" + head.ToString(CultureInfo.InvariantCulture) + (command.Kind == DeviceCommandKind.LoadFilament ? " LOAD=1" : " UNLOAD=1"));
            }
            default:
                return GateDecision.Refuse(GateRefusal.NotSupported, "unknown command");
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9 +._-]{0,32}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex FilamentName();

    /// <summary>Snapmaker Orca's filament edit: one SET_PRINT_FILAMENT_CONFIG G-code. Needs filament in the head and is refused for
    /// official (RFID) filament, which the U1 itself refuses without FORCE. A config write: no motion or heating. Names are limited to
    /// letters, digits, space and + . _ - (no quotes).</summary>
    private static GateDecision Filament(DeviceCommand command, PrinterStatusSnapshot status)
    {
        int head = (int)command.Value;
        if (head != command.Value || head is < 0 or >= PrinterStatusSnapshot.MaximumHeads || status.Heater(PrinterStatusSnapshot.HeaterObjectOf(head)) is null)
            return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown head");
        if (status.MachineMainState is null) return GateDecision.Refuse(GateRefusal.NotSupported, "filament settings need the U1");
        if (command.Filament is not { } f || f.Type.Length == 0 || !FilamentName().IsMatch(f.Vendor) || !FilamentName().IsMatch(f.Type) || !FilamentName().IsMatch(f.SubType)
            || f.Vendor.Length == 0 || f.ColorRgba.Length != 8 || !f.ColorRgba.All(char.IsAsciiHexDigit))
            return GateDecision.Refuse(GateRefusal.InvalidValue, "invalid filament settings");
        var present = status.Filament(head);
        if (present?.Present != true) return GateDecision.Refuse(GateRefusal.FilamentNotLoaded, "no filament in this head");
        if (present.Official == true) return GateDecision.Refuse(GateRefusal.OfficialFilament, "official filament is read from its tag");
        return Script("SET_PRINT_FILAMENT_CONFIG CONFIG_EXTRUDER='" + head.ToString(CultureInfo.InvariantCulture) + "' FILAMENT_TYPE='" + f.Type
            + "' FILAMENT_SUBTYPE='" + f.SubType + "' FILAMENT_COLOR_RGBA='" + f.ColorRgba.ToUpperInvariant() + "' SAVE='1' VENDOR='" + f.Vendor + "'");
    }

    /// <summary>False for a part name Klipper's parameter parser would cut or misread.</summary>
    public static bool IsSendablePartName(string name) => !name.Any(c => char.IsControl(c) || c is '"' or '\\' or '#' or '*' or ';');

    /// <summary>Klipper's EXCLUDE_OBJECT, one line per part. Names come from the printer's own list; a name Klipper's parameter parser
    /// would cut or misread is refused.</summary>
    private static GateDecision SkipParts(DeviceCommand command, PrinterStatusSnapshot status)
    {
        if (status.Parts.IsDefaultOrEmpty) return GateDecision.Refuse(GateRefusal.NoPartInformation, "the file has no part labels");
        if (command.Target is null || command.Target != status.Filename) return GateDecision.Refuse(GateRefusal.JobChanged, "the printer prints another file");
        var left = status.Parts.Where(p => !p.Skipped).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (left.Count <= 1) return GateDecision.Refuse(GateRefusal.LastPart, "only one part is left");
        var names = command.Parts.IsDefault ? [] : command.Parts.Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0 || names.Any(n => !left.Contains(n))) return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown or already skipped part");
        if (names.Count >= left.Count) return GateDecision.Refuse(GateRefusal.LastPart, "one part must stay; stop the print instead");
        if (!names.All(IsSendablePartName)) return GateDecision.Refuse(GateRefusal.NotSupported, "part name cannot be sent");
        if (!command.Confirmed) return GateDecision.Refuse(GateRefusal.NeedsConfirmation, "skipping needs a confirmation");
        return Script(string.Join('\n', names.Select(n => "EXCLUDE_OBJECT NAME=\"" + n + "\"")));
    }

    private const int MachinePrinting = 1;

    private static GateDecision ChangeHeads(DeviceCommand command, PrinterStatusSnapshot status)
    {
        if (command.Heads is not { Heads.IsDefaultOrEmpty: false } plan) return GateDecision.Refuse(GateRefusal.InvalidValue, "no heads given");
        if (status.MachineMainState is null || status.ExtruderMap.IsDefaultOrEmpty) return GateDecision.Refuse(GateRefusal.NotSupported, "changing heads needs the U1");
        // After a plan that failed half-way the file is selected (or none is) and nothing runs; the printer kept the pause.
        bool again = command.Confirmed && status.State == PrintJobState.Standby && (status.Filename is null || status.Filename == plan.File);
        if (!again)
        {
            if (status.State != PrintJobState.Paused) return GateDecision.Refuse(GateRefusal.NotPaused, "the print is not paused");
            if (status.Filename != plan.File || status.FileSize != plan.FileSize || status.FilePosition != plan.Position)
                return GateDecision.Refuse(GateRefusal.JobChanged, "the print is not where the change was made for");
            // Another window, the printer itself or its screen changed the heads meanwhile: the plan was made for the state before.
            if (!plan.Paused.Same(status.PausedHeads) || plan.Heads.Any(a => a.Filament < plan.Before.Length && a.Filament < status.ExtruderMap.Length && plan.Before[a.Filament] != status.ExtruderMap[a.Filament]))
                return GateDecision.Refuse(GateRefusal.JobChanged, "the heads changed since the plan was made");
            if (status.MachineMainState != MachinePrinting) return GateDecision.Refuse(GateRefusal.Busy, "the printer is busy");
            if (status.InSkippedPart) return GateDecision.Refuse(GateRefusal.InSkippedPart, "paused inside a skipped part");
        }
        // Without the pause the printer keeps (position, fans, speed) it could never go on; a plain M25 or a cleared pause has none.
        if (!status.HoldsPause) return GateDecision.Refuse(GateRefusal.NoHeldPause, "the printer holds no pause to resume from");
        if (status.MachineAction is { } action && action != 0) return GateDecision.Refuse(GateRefusal.Busy, "the printer is busy");
        if (status.Toolhead is not { } toolhead || !"XYZ".All(toolhead.IsHomed)) return GateDecision.Refuse(GateRefusal.NotHomed, "not homed");
        if (!plan.Changes) return GateDecision.Refuse(GateRefusal.NothingChanged, "every filament keeps its head");
        if (!IsSendableFileName(plan.File) || plan.Parts.Any(p => !IsSendablePartName(p.Name)) || plan.CurrentPart is { } current && !IsSendablePartName(current))
            return GateDecision.Refuse(GateRefusal.NotSupported, "a name cannot be sent");
        if (plan.Heads.Any(a => a.Filament is < 0 or > 31 || a.Head is < 0 or >= PrinterStatusSnapshot.MaximumHeads) || plan.Heads.Select(a => a.Filament).Distinct().Count() != plan.Heads.Length)
            return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown filament or head");
        foreach (var a in plan.Changed)
            if (HeadRefill.Check(status, a.Type, a.Filament < plan.Before.Length ? plan.Before[a.Filament] : a.Filament, a.Head) is not GateRefusal.None and var refusal)
                return GateDecision.Refuse(refusal, "head " + (a.Head + 1).ToString(CultureInfo.InvariantCulture) + " cannot print this filament");
        if (plan.NeedsActiveFilament) return GateDecision.Refuse(GateRefusal.ActiveFilamentUnknown, "the filament in use is unknown");
        return Script(plan.Script());
    }

    /// <summary>False for a file name M23 would cut or misread, and for a file in a folder: M23 closes the printing file first and then
    /// looks for the name only at the top.</summary>
    private static bool IsSendableFileName(string name) => name.Length > 0 && name.Trim() == name && !name.Contains('/') && IsSendablePartName(name);

    private static GateDecision Jog(DeviceCommand command, PrinterStatusSnapshot status, PrinterLimits? limits)
    {
        int index = command.Axis switch { 'X' => 0, 'Y' => 1, 'Z' => 2, _ => -1 };
        if (index < 0) return GateDecision.Refuse(GateRefusal.UnknownTarget, "unknown axis");
        if (command.Value == 0 || Math.Abs(command.Value) > MaximumJogMillimetres) return GateDecision.Refuse(GateRefusal.OutOfRange, "jog 0-50 mm");
        if (status.Toolhead is not { } toolhead || !toolhead.IsHomed(command.Axis)) return GateDecision.Refuse(GateRefusal.NotHomed, command.Axis + " is not homed");
        if (!toolhead.HasLimits) return GateDecision.Refuse(GateRefusal.AxisLimitUnknown, "axis limits unknown");
        double distance = JogDistance(toolhead.Position[index], command.Value, toolhead.Minimum[index], toolhead.Maximum[index]);
        if (Math.Abs(distance) < 0.01) return GateDecision.Refuse(GateRefusal.AtAxisLimit, command.Axis + " is at its limit");
        double feed = index == 2 ? ZFeedrate : XyFeedrate;
        if ((index == 2 ? limits?.MaxZVelocity : limits?.MaxVelocity) is { } velocity && velocity > 0) feed = Math.Min(feed, velocity * 60);
        return Script("SAVE_GCODE_STATE NAME=orca_device_jog\nG91\nG1 " + command.Axis + Number(distance, "0.###") + " F" + Number(feed, "0")
            + "\nRESTORE_GCODE_STATE NAME=orca_device_jog");
    }

    /// <summary>The part of a relative move <paramref name="requested"/> from <paramref name="position"/> that stays
    /// inside [<paramref name="minimum"/>, <paramref name="maximum"/>] (0 when already at or beyond the limit in that
    /// direction). Rounded down to 0.001 mm so rounding never crosses a limit.</summary>
    public static double JogDistance(double position, double requested, double minimum, double maximum)
    {
        if (!double.IsFinite(position) || !double.IsFinite(requested) || !double.IsFinite(minimum) || !double.IsFinite(maximum) || maximum < minimum) return 0;
        // Bound only the side the move goes to, so a position already outside the range can step back in by at most
        // the requested distance and never further out.
        double target = requested > 0 ? Math.Min(position + requested, maximum) : Math.Max(position + requested, minimum);
        double distance = target - position;
        if (Math.Sign(distance) != Math.Sign(requested)) return 0;
        return Math.Sign(distance) * Math.Floor(Math.Abs(distance) * 1000) / 1000;
    }

    private static GateDecision? Cold(PrinterStatusSnapshot status, PrinterLimits? limits, int head)
    {
        var heater = status.Heater(PrinterStatusSnapshot.HeaterObjectOf(head));
        double minimum = limits?.For(PrinterStatusSnapshot.HeaterObjectOf(head))?.MinExtrudeTemp ?? DefaultMinExtrudeTemp;
        if (heater?.Temperature is not { } t || t < minimum || heater.CanExtrude == false)
            return GateDecision.Refuse(GateRefusal.TooCold, "head " + (head + 1).ToString(CultureInfo.InvariantCulture) + " is below " + Number(minimum, "0") + " °C");
        return null;
    }

    private static GateDecision Allow(string path, string? script) => new(true, GateRefusal.None, "ok", new DeviceRequest(path, script));
    private static GateDecision Script(string script) => Allow(DeviceRequest.ScriptPath, script);
    private static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
}
