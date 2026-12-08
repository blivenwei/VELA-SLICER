using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Macro;

/// <summary>State handed to a template. A null element means the axis is unknown. All values are kernel nm; injected as nm / 10^6
/// binary64. <c>*_after_toolchange</c> (change_filament_gcode only) equal the corresponding <c>position</c> elements when <paramref
/// name="afterToolchangeNm"/> is null.</summary>
public sealed class MacroStateIn
{
    public MacroStateIn(long?[] positionNm, long[] eRetractedNm, long[] eRestartExtraNm, long[] ePositionNm, long?[]? afterToolchangeNm)
    {
        ArgumentNullException.ThrowIfNull(positionNm);
        ArgumentNullException.ThrowIfNull(eRetractedNm);
        ArgumentNullException.ThrowIfNull(eRestartExtraNm);
        ArgumentNullException.ThrowIfNull(ePositionNm);
        if (positionNm.Length != 3 || (afterToolchangeNm is not null && afterToolchangeNm.Length != 3))
        {
            throw new ArgumentException("position and after-toolchange need 3 elements (X, Y, Z)");
        }

        if (eRetractedNm.Length != eRestartExtraNm.Length || eRetractedNm.Length != ePositionNm.Length)
        {
            throw new ArgumentException("the E state vectors need one element per logical filament");
        }

        PositionNm = (long?[])positionNm.Clone();
        ERetractedNm = (long[])eRetractedNm.Clone();
        ERestartExtraNm = (long[])eRestartExtraNm.Clone();
        EPositionNm = (long[])ePositionNm.Clone();
        AfterToolchangeNm = (long?[]?)afterToolchangeNm?.Clone();
    }

    /// <summary>Length 3 (X, Y, Z), print coordinates.</summary>
    public IReadOnlyList<long?> PositionNm { get; }

    /// <summary>Length N.</summary>
    public IReadOnlyList<long> ERetractedNm { get; }

    /// <summary>Length N.</summary>
    public IReadOnlyList<long> ERestartExtraNm { get; }

    public IReadOnlyList<long> EPositionNm { get; }

    /// <summary>Length 3, change_filament_gcode only; null = equal to <see cref="PositionNm"/>.</summary>
    public IReadOnlyList<long?>? AfterToolchangeNm { get; }

    public static MacroStateIn StartOfPrint(int filamentCount) =>
        new([null, null, null], new long[filamentCount], new long[filamentCount], new long[filamentCount], null);

    internal static MacroValue Position(IReadOnlyList<long?> nm)
    {
        var e = new MacroValue[nm.Count];
        for (int i = 0; i < e.Length; i++)
        {
            e[i] = nm[i] is long v ? MacroInjection.Mm(v) : MacroValue.Unknown;
        }

        return MacroValue.VectorOwned(e);
    }

    internal static MacroValue Lengths(IReadOnlyList<long> nm)
    {
        var e = new MacroValue[nm.Count];
        for (int i = 0; i < e.Length; i++)
        {
            e[i] = MacroInjection.Mm(nm[i]);
        }

        return MacroValue.VectorOwned(e);
    }
}

/// <summary>Read-back after a successful evaluation: unassigned elements keep the input nm bit-exactly; assigned ones are nm =
/// r(exact(v) × 10^6) through <see cref="LengthConversion.FromMm(double)"/>.</summary>
public sealed class MacroStateOut
{
    internal MacroStateOut(long?[] position, bool[] positionAssigned, long[] eRetracted, bool[] eRetractedAssigned, long[] eRestart, bool[] eRestartAssigned, long?[]? after, bool[]? afterAssigned)
    {
        PositionNm = position;
        PositionAssigned = positionAssigned;
        ERetractedNm = eRetracted;
        ERetractedAssigned = eRetractedAssigned;
        ERestartExtraNm = eRestart;
        ERestartExtraAssigned = eRestartAssigned;
        AfterToolchangeNm = after;
        AfterToolchangeAssigned = afterAssigned;
    }

    public IReadOnlyList<long?> PositionNm { get; }

    public IReadOnlyList<bool> PositionAssigned { get; }

    public IReadOnlyList<long> ERetractedNm { get; }

    public IReadOnlyList<bool> ERetractedAssigned { get; }

    public IReadOnlyList<long> ERestartExtraNm { get; }

    public IReadOnlyList<bool> ERestartExtraAssigned { get; }

    /// <summary>change_filament_gcode only (null elsewhere).</summary>
    public IReadOnlyList<long?>? AfterToolchangeNm { get; }

    public IReadOnlyList<bool>? AfterToolchangeAssigned { get; }
}

internal static class MacroReadBack
{
    private const long Limit = 1L << 31;

    // 原版 EPSILON = 1e-4 mm（libslic3r.h），set_retracted 的容差。
    private const long EpsilonNm = 100;

    private enum Domain
    {
        Signed,

        /// <summary>不低于 −EPSILON（原版 set_retracted：低于即报错）。</summary>
        NotBelowEpsilon,
    }

    public static MacroStateOut Read(IReadOnlyList<MacroAssignment> assignments, MacroStateIn state, bool changeFilament)
    {
        long?[] position = [.. state.PositionNm];
        bool[] positionAssigned = new bool[3];
        long[] eRetracted = [.. state.ERetractedNm];
        bool[] eRetractedAssigned = new bool[eRetracted.Length];
        long[] eRestart = [.. state.ERestartExtraNm];
        bool[] eRestartAssigned = new bool[eRestart.Length];
        long?[]? after = changeFilament ? [.. state.AfterToolchangeNm ?? state.PositionNm] : null;
        bool[]? afterAssigned = changeFilament ? new bool[3] : null;
        foreach (MacroAssignment a in assignments)
        {
            switch (a.Name)
            {
                case "position":
                    Vector(a, position, positionAssigned, Domain.Signed);
                    break;
                case "e_retracted":
                    Vector(a, eRetracted, eRetractedAssigned, Domain.NotBelowEpsilon);
                    break;
                case "e_restart_extra":
                    Vector(a, eRestart, eRestartAssigned, Domain.NotBelowEpsilon);
                    break;
                case "x_after_toolchange":
                case "y_after_toolchange":
                case "z_after_toolchange":
                    if (after is not null)
                    {
                        int axis = a.Name[0] - 'x';
                        after[axis] = Nm(a.Name, a.Value, a.ElementLastPos[0], Domain.Signed);
                        afterAssigned![axis] = true;
                    }

                    break;
            }
        }

        // 照原版 Extruder::set_retracted：任一被赋值的头，e_retracted ≤ EPSILON 时两者都取 0，否则 e_restart_extra < EPSILON 取 0；改动的元素记为已赋值，写出器照读回值接管。
        for (int f = 0; f < eRetracted.Length; f++)
        {
            if (!eRetractedAssigned[f] && !(f < eRestart.Length && eRestartAssigned[f]))
            {
                continue;
            }

            if (eRetracted[f] <= EpsilonNm)
            {
                eRetracted[f] = 0;
                eRetractedAssigned[f] = true;
                if (f < eRestart.Length)
                {
                    eRestart[f] = 0;
                    eRestartAssigned[f] = true;
                }
            }
            else if (f < eRestart.Length && eRestart[f] < EpsilonNm)
            {
                eRestart[f] = 0;
                eRestartAssigned[f] = true;
            }
        }

        return new MacroStateOut(position, positionAssigned, eRetracted, eRetractedAssigned, eRestart, eRestartAssigned, after, afterAssigned);
    }

    private static void Vector(MacroAssignment a, long?[] target, bool[] assigned, Domain domain)
    {
        if (a.Value.Kind != MacroValueKind.Vector || a.Value.Length != target.Length)
        {
            throw new MacroError(MacroCodes.State, a.ElementLastPos[0], string.Create(CultureInfo.InvariantCulture,
                $"'{a.Name}' must stay a vector of {target.Length} elements"));
        }

        for (int i = 0; i < target.Length; i++)
        {
            if (a.AssignedElements![i])
            {
                target[i] = Nm(a.Name, a.Value.Elements[i], a.ElementLastPos[i], domain);
                assigned[i] = true;
            }
        }
    }

    private static void Vector(MacroAssignment a, long[] target, bool[] assigned, Domain domain)
    {
        var boxed = new long?[target.Length];
        for (int i = 0; i < boxed.Length; i++)
        {
            boxed[i] = target[i];
        }

        Vector(a, boxed, assigned, domain);
        for (int i = 0; i < boxed.Length; i++)
        {
            target[i] = boxed[i]!.Value;
        }
    }

    private static long Nm(string name, MacroValue v, SourcePos pos, Domain domain)
    {
        double mm;
        switch (v.Kind)
        {
            case MacroValueKind.Float:
                mm = v.FloatValue;
                break;
            case MacroValueKind.Int:
                if (Math.Abs((double)v.IntValue) >= Limit)
                {
                    throw OutOfDomain(name, pos);
                }

                mm = v.IntValue;
                break;
            default:
                throw new MacroError(MacroCodes.State, pos, "'" + name + "' was assigned a " + v.TypeName + ", not a number");
        }

        if (!double.IsFinite(mm))
        {
            throw new MacroError(MacroCodes.State, pos, "'" + name + "' was assigned a non-finite value");
        }

        ConversionResult r = LengthConversion.FromMm(mm);
        if (!r.IsOk || r.Value >= Limit || r.Value <= -Limit || (domain == Domain.NotBelowEpsilon && r.Value < -EpsilonNm))
        {
            throw OutOfDomain(name, pos);
        }

        return r.Value;
    }

    private static MacroError OutOfDomain(string name, SourcePos pos) =>
        new(MacroCodes.State, pos, "'" + name + "' is outside the allowed range");
}
