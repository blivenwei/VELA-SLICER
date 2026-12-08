namespace SlicerNet.Core.Macro;

internal enum MacroSubscriptClass
{
    PerFilament,

    MachineLimits,

    SetIndexed,

    Other,
}

internal enum MacroAccess
{
    ReadOnly,

    Writable,
}

internal enum MacroAvailability
{
    Available,

    NotAtThisPoint,

    /// <summary>
    /// Not provided by this engine version or an unusable configuration key: evaluation ends with a not-supported
    /// outcome carrying <see cref="MacroBinding.UnsupportedReason"/> (code and placeholder alike).
    /// </summary>
    Unsupported,
}

/// <summary>One configuration key or injected variable as seen by the evaluator.</summary>
internal readonly record struct MacroBinding(
    MacroValue Value,
    MacroSubscriptClass SubscriptClass,
    MacroAccess Access = MacroAccess.ReadOnly,
    MacroAvailability Availability = MacroAvailability.Available,
    string? UnsupportedReason = null);

/// <summary>
/// Variable environment of one evaluation below the local and global tiers (lookup order: local, global, injected, configuration). An
/// interface so the scope can also answer the reserved-name and head questions.
/// <para><c>current_extruder</c> and <c>current_head</c> are synthesised by the evaluator; a scope must not return them from <see
/// cref="TryLookup"/>.</para>
/// </summary>
internal interface IMacroScope
{
    public int? CurrentFilament { get; }

    /// <summary>Injected variables of this insertion point, then configuration keys (in that order).</summary>
    public bool TryLookup(string name, out MacroBinding binding);

    /// <summary>E-REDECL check: every known configuration key, every key of the combined configuration and every table 3-1 name,
    /// regardless of the insertion point.</summary>
    public bool IsReservedName(string name);

    public int HeadOfFilament(int filament);
}
