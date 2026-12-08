using Vela.Contracts;

namespace Vela.Application;

/// <summary>Lix's two nozzle size preferences (both on by default): "filament_follows_nozzle" (each slot gets the preset made
/// for the nozzle size of the tool head that prints it) and "process_follows_nozzle" (a head of another size prints with the
/// speeds and line widths of the process preset for its size).</summary>
public sealed record NozzleRules(bool ProcessFollowsNozzle, bool FilamentFollowsNozzle)
{
    public static NozzleRules Lix { get; } = new(true, true);
}

public sealed partial class EditorSession
{
    /// <summary>The preferences every preset selection and project open carries, read when they are sent (so a session opened
    /// before any window exists follows them too). Null: a selection keeps its own flags, a project opens with
    /// <see cref="NozzleRules.Lix"/>. A project keeps the rules it was opened with (native fixes them at open).</summary>
    public NozzleRules? NozzleRules
    {
        get => NozzleRulesSource?.Invoke();
        set => NozzleRulesSource = value is null ? null : () => value;
    }

    public Func<NozzleRules>? NozzleRulesSource { get; set; }

    internal PresetSelection WithNozzleRules(PresetSelection selection) => NozzleRules is { } rules
        ? selection with { ProcessFollowsNozzle = rules.ProcessFollowsNozzle, NozzleFilamentEnabled = rules.FilamentFollowsNozzle }
        : selection;
}
