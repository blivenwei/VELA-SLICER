using Vela.Contracts;
namespace Vela.Application;

/// <summary>The two colours of a slice warning: red when the warning blocks printing, yellow for every other warning. The colour
/// follows <see cref="SliceWarning.BlocksPrint"/> only, never the level: an original CRITICAL warning that the original still
/// lets print is yellow.</summary>
public enum SliceWarningColour { Yellow, Red }

public static class SliceWarningColours
{
    public static SliceWarningColour Of(SliceWarning warning)
    {
        ArgumentNullException.ThrowIfNull(warning);
        return warning.BlocksPrint ? SliceWarningColour.Red : SliceWarningColour.Yellow;
    }

    public static IReadOnlyList<SliceWarning> Blocking(IReadOnlyList<SliceWarning>? warnings) =>
        warnings is null ? [] : warnings.Where(w => w.BlocksPrint).ToList();
}
