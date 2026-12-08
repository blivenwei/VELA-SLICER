using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Macro;

/// <summary>
/// Injected values of one evaluation. Only writer-class (W) names of <see cref="MacroProvision"/> available at <see cref="Point"/> can
/// be set, with their declared type; anything else is a
/// programming error (<see cref="ArgumentException"/>). Per-filament vectors are indexed by the logical filament number, 0-based (the
/// n of <c>T{n}</c>); lengths are given in nm and injected as nm / 10^6.
/// </summary>
public sealed class MacroInjection
{
    private static readonly HashSet<string> StateNames = new(StringComparer.Ordinal)
    {
        "position", "e_retracted", "e_restart_extra", "e_position", "x_after_toolchange", "y_after_toolchange", "z_after_toolchange",
    };

    private readonly Dictionary<string, MacroValue> values = new(StringComparer.Ordinal);

    public MacroInjection(InsertionPoint point) => Point = point;

    public InsertionPoint Point { get; }

    internal bool TryGet(string name, out MacroValue value) => values.TryGetValue(name, out value);

    public void SetInt(string name, long value) => Put(name, ProvisionType.Int, MacroValue.Int(value));

    public void SetFloat(string name, double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), name + ": value must be finite");
        }

        Put(name, ProvisionType.Float, MacroValue.Float(value));
    }

    public void SetLengthNm(string name, long nm) => Put(name, ProvisionType.Length, Mm(nm));

    public void SetBool(string name, bool value) => Put(name, ProvisionType.Bool, MacroValue.Bool(value));

    public void SetString(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Put(name, ProvisionType.String, MacroValue.String(value));
    }

    public void SetIntVector(string name, ReadOnlySpan<long> values)
    {
        var e = new MacroValue[values.Length];
        for (int i = 0; i < e.Length; i++)
        {
            e[i] = MacroValue.Int(values[i]);
        }

        Put(name, ProvisionType.IntVector, MacroValue.VectorOwned(e));
    }

    public void SetFloatVector(string name, ReadOnlySpan<double> values)
    {
        var e = new MacroValue[values.Length];
        for (int i = 0; i < e.Length; i++)
        {
            if (!double.IsFinite(values[i]))
            {
                throw new ArgumentOutOfRangeException(nameof(values), name + ": values must be finite");
            }

            e[i] = MacroValue.Float(values[i]);
        }

        Put(name, ProvisionType.FloatVector, MacroValue.VectorOwned(e));
    }

    public void SetLengthNmVector(string name, ReadOnlySpan<long> nm)
    {
        var e = new MacroValue[nm.Length];
        for (int i = 0; i < e.Length; i++)
        {
            e[i] = Mm(nm[i]);
        }

        Put(name, ProvisionType.LengthVector, MacroValue.VectorOwned(e));
    }

    public void SetBoolVector(string name, ReadOnlySpan<bool> values)
    {
        var e = new MacroValue[values.Length];
        for (int i = 0; i < e.Length; i++)
        {
            e[i] = MacroValue.Bool(values[i]);
        }

        Put(name, ProvisionType.BoolVector, MacroValue.VectorOwned(e));
    }

    /// <summary>nm → binary64 mm: the exact quotient rounded once (|nm| &lt; 2^53 converts exactly).</summary>
    internal static MacroValue Mm(long nm) => MacroValue.Float(nm / 1e6);

    private void Put(string name, ProvisionType type, MacroValue value)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!MacroProvision.TryGet(name, out ProvisionEntry? entry))
        {
            throw new ArgumentException("'" + name + "' is not an injected variable of S-MACRO-001 table 3-1", nameof(name));
        }

        if (StateNames.Contains(name))
        {
            throw new ArgumentException("'" + name + "' is set through MacroStateIn (3.3.7)", nameof(name));
        }

        if (entry!.Class != ProvisionClass.Writer)
        {
            string who = entry.Class switch
            {
                ProvisionClass.Module => "derived by the macro module from the configuration and the call",
                ProvisionClass.Job => "taken from MacroJobState",
                _ => "not provided in this version",
            };
            throw new ArgumentException("'" + name + "' is " + who + "; the writer must not inject it (ADR-020 4.3)", nameof(name));
        }

        if (!entry.IsAvailableAt(Point))
        {
            throw new ArgumentException("'" + name + "' is not injected at " + Point.ToString() + " (table 3-1)", nameof(name));
        }

        if (entry.Type != type)
        {
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"'{name}' has type {entry.Type}, not {type}"), nameof(name));
        }

        values[name] = value;
    }
}
