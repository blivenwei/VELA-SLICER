using Vela.Contracts;
namespace Vela.Application;

/// <summary>
/// Who a slice warning is for (D-UI-029, owner 12-15): a warning is shown to the user only when it is about something real in their
/// print and a beginner can understand it and act on it. Every other warning — the engine's internal self-checks, the safety check's
/// notes on what it could not judge, settings the engine did not use — is debug-only: in the log and the diagnostics bundle always,
/// as a card only while debug mode is on. The slice result (slicer-cli <c>slice</c>) lists every warning with this flag.
/// <para>Always shown: a warning that blocks printing; a warning with no SliceCore message id (the original engine's own); a warning
/// SliceCore forwards in the original's place (source <c>validate</c> / <c>print</c> / <c>object</c>, kept as the original shows it).
/// Of SliceCore's own warnings (source <c>engine</c>) only the families in <see cref="ShownEngineFamilies"/> are shown; a new or
/// unknown engine id is debug-only until it is given plain words.</para>
/// </summary>
public static class WarningAudience
{
    /// <summary>SliceCore's own message id families a user is shown: the toolhead collision simulation. The validator's tower-on-part
    /// cells (X-OVERLAP.1 / .3) are debug-only since owner 12-16: the user is told by the original's own "Prime Tower is too close to
    /// others" (W-TC-023) and path-conflict warnings, which fire on the same plates, and a real hit is stopped by the collision check.</summary>
    public static readonly string[] ShownEngineFamilies = ["X-COLLIDE."];

    public static bool IsUserVisible(SliceWarning warning)
    {
        ArgumentNullException.ThrowIfNull(warning);
        if (warning.BlocksPrint || warning.EngineMessageId is not { } id || warning.Source != SliceWarning.EngineSource) return true;
        foreach (var family in ShownEngineFamilies)
            if (id.StartsWith(family, StringComparison.Ordinal)) return true;
        return false;
    }
}
