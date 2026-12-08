namespace Vela.Application.Device;

/// <summary>What a U1 printer is doing, from <c>machine_state_manager.action_code</c>. The start sequence showed only "Preparing
/// to print" while a head was being flow-calibrated for minutes, which looked like a hung printer; the action code says which
/// step runs. Text keys are English (LocalText); <see cref="Head"/> is 1-based where the step is per head.</summary>
public static class U1ActionCode
{
    public readonly record struct Step(string TextKey, int? Head)
    {
        public string Text(Func<string, string> localize) => Head is { } head
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, localize(TextKey), head) : localize(TextKey);
    }

    public static Step? Describe(int? code) => code switch
    {
        1 => new("Homing", null),
        2 => new("Checking the build plate", null),
        3 => new("Preheating the chamber", null),
        128 => new("Restoring the print after a power loss", null), // PRINT_PL_RESTORE
        130 => new("Resuming the print", null),
        131 => new("Replenishing filament", null),
        132 => new("Checking the heads", null),
        133 => new("Feeding filament", null),
        134 => new("Pre-extruding", null),
        135 => new("Unloading filament", null),
        136 => new("Checking the bed", null),
        >= 192 and <= 195 => new("Cleaning head {0}", code - 191),
        >= 196 and <= 199 => new("Measuring the offset of head {0}", code - 195),
        200 => new("Cleaning the nozzle", null),
        201 => new("Waiting for the nozzle to cool", null),
        256 => new("Leveling the bed", null),
        257 => new("Preheating the bed", null),
        258 => new("Scanning the bed", null),
        >= 320 and <= 323 => new("Calibrating the flow of head {0}", code - 319),
        384 => new("Calibrating input shaping", null),
        576 or 704 => new("Loading filament", null),                // AUTO_LOADING, MANUAL_LOADING
        640 => new("Unloading filament", null),
        769 => new("Checking the head pick-up", null),
        770 => new("Checking the head parking", null),
        _ => null,
    };
}
