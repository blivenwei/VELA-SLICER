using System.Collections.Immutable;
using Vela.Contracts;

namespace Vela.Application.Tco.Safety;

/// <summary>Fallback: the B/C switches to turn off (with their off values) and the A switches that stay.</summary>
public sealed record TcoFallbackPlan(
    TcoBlockReason TriggerReason,
    ImmutableSortedDictionary<string, string> Overrides,
    ImmutableArray<string> KeptOn)
{
    public ImmutableArray<string> TurnedOff => Overrides.Keys.ToImmutableArray();
}

public enum TcoFallbackOutcome
{
    Passed,
    StillBlocked,
    ResliceFailed,
    NotApplied,
    Cancelled,
}

public sealed record TcoFallbackRecord(DateTimeOffset At, TcoBlockReason TriggerReason, ImmutableArray<string> TurnedOff,
    ImmutableArray<string> KeptOn, TcoFallbackOutcome Outcome, TcoUploadVerdict? Verdict, string? Message);

/// <summary>Operations the fallback needs from the editor. Validation must be the upload gate on the new slice.</summary>
public interface ITcoFallbackHost
{
    Task<KernelResult<ImmutableSortedDictionary<string, string>>> ReadSliceSwitchesAsync(CancellationToken cancellationToken);
    Task<KernelResult> ResliceAsync(ImmutableSortedDictionary<string, string> overrides, CancellationToken cancellationToken);
    Task<KernelResult<TcoUploadVerdict>> ValidateCurrentSliceAsync(CancellationToken cancellationToken);
}

/// <summary>Pure fallback rules. There is never an "upload anyway".</summary>
public static class TcoFallbackPolicy
{
    /// <summary>Plan for a blocked verdict: every B/C switch that is on goes to its off value; A switches stay. Null when the verdict passes or
    /// no B/C switch is on. A switch that does not change the G-code yet (<see cref="Switches.TcoSwitchMatrix.NotImplementedSwitches"/>) is neither
    /// offered nor counted.</summary>
    public static TcoFallbackPlan? Plan(TcoUploadVerdict verdict, IReadOnlyDictionary<string, string> sliceSwitches, TcoSwitchCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        ArgumentNullException.ThrowIfNull(sliceSwitches);
        if (verdict.Allowed) return null;
        catalog ??= TcoSwitchCatalog.Builtin;
        var overrides = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var kept = ImmutableArray.CreateBuilder<string>();
        foreach (var (key, value) in sliceSwitches.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (catalog.Find(key) is not { } info || !TcoSwitchCatalog.IsOn(info, value) || Switches.TcoSwitchMatrix.IsNotImplemented(key)) continue;
            if (info.Class == TcoSwitchClass.A) kept.Add(key);
            else overrides[key] = info.OffValue;
        }
        return overrides.Count == 0 ? null : new(verdict.Reason, overrides.ToImmutable(), kept.ToImmutable());
    }

    public static ImmutableArray<string> RiskySwitchesOn(IReadOnlyDictionary<string, string> sliceSwitches, TcoSwitchCatalog? catalog = null)
    {
        catalog ??= TcoSwitchCatalog.Builtin;
        return sliceSwitches.Where(p => catalog.Find(p.Key) is { Class: not TcoSwitchClass.A } info && TcoSwitchCatalog.IsOn(info, p.Value)
                && !Switches.TcoSwitchMatrix.IsNotImplemented(p.Key))
            .Select(p => p.Key).Order(StringComparer.Ordinal).ToImmutableArray();
    }
}

/// <summary>Offers and runs the single fallback re-slice. One run at a time; every run is recorded for the session.</summary>
public sealed class TcoFallbackService(ITcoFallbackHost host, TcoSwitchCatalog? catalog = null, TimeProvider? clock = null)
{
    private readonly ITcoFallbackHost host = host ?? throw new ArgumentNullException(nameof(host));
    private readonly TcoSwitchCatalog catalog = catalog ?? TcoSwitchCatalog.Builtin;
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly Lock gate = new();
    private ImmutableArray<TcoFallbackRecord> history = [];
    private ImmutableSortedSet<string> forcedOff = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);
    private int running;

    public ImmutableArray<TcoFallbackRecord> History { get { lock (gate) return history; } }
    public ImmutableSortedSet<string> ForcedOff { get { lock (gate) return forcedOff; } }
    public bool IsRunning => Volatile.Read(ref running) != 0;

    public async Task<KernelResult<TcoFallbackPlan>> OfferAsync(TcoUploadVerdict verdict, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        if (verdict.Allowed) return new(ErrorCode.InvalidArgument, null, "The verdict passed; no fallback is needed.");
        var switches = await host.ReadSliceSwitchesAsync(ct).ConfigureAwait(false);
        if (!switches.IsSuccess || switches.Value is null) return new(switches.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : switches.ErrorCode, null, switches.Message);
        return TcoFallbackPolicy.Plan(verdict, switches.Value, catalog) is { } plan
            ? new(ErrorCode.Success, plan)
            : new(ErrorCode.Unsupported, null, "No B/C switch is on in this slice; the fallback cannot change it. The block stands.");
    }

    public async Task<TcoFallbackRecord> RunAsync(TcoFallbackPlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Overrides.Count == 0 || plan.Overrides.Any(p => catalog.Find(p.Key) is not { Class: not TcoSwitchClass.A } info || info.OffValue != p.Value))
            throw new ArgumentException("A fallback plan only turns B/C switches to their off values.", nameof(plan));
        if (Interlocked.Exchange(ref running, 1) != 0)
            return new(clock.GetUtcNow(), plan.TriggerReason, plan.TurnedOff, plan.KeptOn, TcoFallbackOutcome.Cancelled, null, "A fallback re-slice is already running.");
        try
        {
            lock (gate) forcedOff = forcedOff.Union(plan.Overrides.Keys);
            TcoFallbackRecord record;
            try { record = await RunCoreAsync(plan, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { record = Record(plan, TcoFallbackOutcome.Cancelled, null, "Cancelled."); }
            lock (gate) history = history.Add(record);
            return record;
        }
        finally { Volatile.Write(ref running, 0); }
    }

    private async Task<TcoFallbackRecord> RunCoreAsync(TcoFallbackPlan plan, CancellationToken ct)
    {
        var sliced = await host.ResliceAsync(plan.Overrides, ct).ConfigureAwait(false);
        if (sliced.ErrorCode == ErrorCode.Cancelled) return Record(plan, TcoFallbackOutcome.Cancelled, null, sliced.Message);
        if (!sliced.IsSuccess) return Record(plan, TcoFallbackOutcome.ResliceFailed, null, sliced.ErrorCode + ": " + sliced.Message);
        // The new file must prove the switches are off; never trust that the overrides were applied.
        var after = await host.ReadSliceSwitchesAsync(ct).ConfigureAwait(false);
        if (!after.IsSuccess || after.Value is null)
            return Record(plan, TcoFallbackOutcome.NotApplied, null, "The re-sliced file's switches could not be read: " + after.ErrorCode + " " + after.Message);
        if (TcoFallbackPolicy.RiskySwitchesOn(after.Value, catalog) is { Length: > 0 } stillOn)
            return Record(plan, TcoFallbackOutcome.NotApplied, null, "The re-sliced file still has " + string.Join(", ", stillOn) + " on.");
        var validated = await host.ValidateCurrentSliceAsync(ct).ConfigureAwait(false);
        if (validated.ErrorCode == ErrorCode.Cancelled) return Record(plan, TcoFallbackOutcome.Cancelled, null, validated.Message);
        if (validated.Value is not { } verdict)
            return Record(plan, TcoFallbackOutcome.StillBlocked,
                TcoUploadVerdict.Block(TcoBlockReason.ValidatorError, "Validation after the fallback did not complete: " + validated.ErrorCode + " " + validated.Message), null);
        return verdict.Allowed
            ? Record(plan, TcoFallbackOutcome.Passed, verdict, null)
            : Record(plan, TcoFallbackOutcome.StillBlocked, verdict, verdict.Message);
    }

    private TcoFallbackRecord Record(TcoFallbackPlan plan, TcoFallbackOutcome outcome, TcoUploadVerdict? verdict, string? message) =>
        new(clock.GetUtcNow(), plan.TriggerReason, plan.TurnedOff, plan.KeptOn, outcome, verdict, message);
}
