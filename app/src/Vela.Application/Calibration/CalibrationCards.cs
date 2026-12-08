namespace Vela.Application.Calibration;

public sealed record CalibrationCard(CalibrationTest Test, string Title, string Subtitle, string Description);

/// <summary>The calibration suite's cards in the order of the original's Calibration menu, with its menu texts as titles so
/// they take the original Chinese catalog names; each has a zh_CN and zh_TW translation.</summary>
public static class CalibrationCards
{
    public static IReadOnlyList<CalibrationCard> All { get; } =
    [
        new(CalibrationTest.Temperature, "Temperature", "Temperature tower",
            "Prints a tower whose blocks step the nozzle temperature down by 5 °C, to find the temperature that prints this filament best."),
        new(CalibrationTest.MaxVolumetricSpeed, "Max flowrate", "Max volumetric speed",
            "Prints a vase whose speed rises with height, to find the highest volumetric speed this filament can be extruded at."),
        new(CalibrationTest.PressureAdvance, "Pressure advance", "PA tower",
            "Prints a tower whose pressure advance rises with height, to find the value that gives sharp corners without gaps."),
        new(CalibrationTest.FlowRatio, "Flow ratio", "Top surface flow",
            "Prints squares with different flow ratios, to find the one with the smoothest top surface."),
        new(CalibrationTest.Retraction, "Retraction", "Retraction tower",
            "Prints two towers whose retraction length rises with height, to find the shortest length without stringing."),
        new(CalibrationTest.Cornering, "Cornering", "Square corner velocity",
            "Prints a vase whose cornering speed rises with height, to find the highest corner speed that keeps corners sharp."),
        new(CalibrationTest.InputShapingFrequency, "Input Shaping Frequency", "Ringing frequency",
            "Prints a fast vase whose input shaper frequency rises with height, to find the frequency that removes ringing."),
        new(CalibrationTest.InputShapingDamping, "Input shaping damping", "Damping ratio",
            "Prints a fast vase whose input shaper damping rises with height, with the frequency found before, to find the damping that removes ringing."),
        new(CalibrationTest.Vfa, "VFA test", "Vertical fine artifacts",
            "Prints a tower whose outer wall speed rises in steps, to find the speeds that leave fine vertical marks on walls."),
    ];
}
