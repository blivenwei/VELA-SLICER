using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>How a stage reads a declared key.</summary>
public enum ConfigAccess
{
    /// <summary>Effective value text only (CONFIG_BLOCK, reports); dimension confirmation not required.</summary>
    Text,

    /// <summary>Kernel value (nm, binary64, int, bool, enum literal); dimension must be confirmed.</summary>
    Typed,
}

/// <summary>Task-level inputs that are not configuration keys. Closed set.</summary>
public enum TaskInput
{
    RunMode,
}

/// <summary>Run mode: a task-level input that enters the fingerprint of stages declaring it.</summary>
public enum RunMode
{
    Cli,
    Worker,
}

/// <summary>
/// Values of the task-level inputs. Thread count and the cancellation token are scheduler parameters and have no
/// place here.
/// </summary>
public sealed record TaskInputs(RunMode RunMode);

/// <summary>Base of the configuration access errors: an engine defect, reported as an internal error (exit 70).</summary>
public class ConfigAccessException : InvalidOperationException
{
    public ConfigAccessException()
    {
    }

    public ConfigAccessException(string message)
        : base(message)
    {
    }

    public ConfigAccessException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>A stage read a key or task input it did not declare: an error in every build.</summary>
public sealed class UndeclaredConfigReadException : ConfigAccessException
{
    public UndeclaredConfigReadException()
    {
    }

    public UndeclaredConfigReadException(string message)
        : base(message)
    {
    }

    public UndeclaredConfigReadException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>An invalid stage declaration (unknown key, unconfirmed dimension, duplicate): a registry error.</summary>
public sealed class ConfigDeclarationException : ConfigAccessException
{
    public ConfigDeclarationException()
    {
    }

    public ConfigDeclarationException(string message)
        : base(message)
    {
    }

    public ConfigDeclarationException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The configuration keys and task-level inputs a stage reads.</summary>
public sealed class ConfigReadDeclaration
{
    private readonly SortedDictionary<string, (ConfigAccess Access, KeyDimension Dimension)> keys;
    private readonly SortedSet<TaskInput> inputs;
    private readonly SortedDictionary<string, string> percentBases;

    private readonly SortedSet<string> percentUnsupported = new(StringComparer.Ordinal);

    private ConfigReadDeclaration(string owner, SortedDictionary<string, (ConfigAccess, KeyDimension)> keys, SortedSet<TaskInput> inputs, bool allKeysText, SortedDictionary<string, string>? percentBases = null)
    {
        Owner = owner;
        this.keys = keys;
        this.inputs = inputs;
        this.percentBases = percentBases ?? new SortedDictionary<string, string>(StringComparer.Ordinal);
        AllKeysText = allKeysText;
    }

    /// <summary>Name of the declaring stage, used in messages.</summary>
    public string Owner { get; }

    /// <summary>
    /// The whole-configuration text declaration of P2, the P8 config block and macro evaluation:
    /// all known and unrecognized keys except u1tco_machine_calibration, u1tco_* switches included, in text
    /// and fingerprint.
    /// </summary>
    public bool AllKeysText { get; }

    public IEnumerable<string> Keys => keys.Keys;

    public IEnumerable<TaskInput> Inputs => inputs;

    public static ConfigReadDeclaration Create(string owner, IEnumerable<(string Key, ConfigAccess Access)> keys, IEnumerable<TaskInput> inputs, ConfirmedDimensions dimensions)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(dimensions);
        var map = new SortedDictionary<string, (ConfigAccess, KeyDimension)>(StringComparer.Ordinal);
        foreach ((string key, ConfigAccess access) in keys)
        {
            if (!KeyRegistry.IsKnown(key))
            {
                throw new ConfigDeclarationException(owner + ": declares unknown key " + key);
            }

            if (string.Equals(key, ConfigTables.MachineCalibration, StringComparison.Ordinal))
            {
                throw new ConfigDeclarationException(owner + ": " + key + " is never a configuration input (S-CFG-001 3.10.2)");
            }

            KeyDimension dim = KeyDimension.Undetermined;
            if (access == ConfigAccess.Typed && !dimensions.TryGet(key, out dim))
            {
                throw new ConfigDeclarationException(owner + ": typed read of " + key + " whose dimension no functional spec confirms (S-CFG-001 5.6)");
            }

            if (!map.TryAdd(key, (access, dim)))
            {
                throw new ConfigDeclarationException(owner + ": declares " + key + " twice");
            }
        }

        // A "mm or a percentage" key reads its confirmed base key at the same head; the base must be declared
        // for typed reads too, so the stage cannot read a percentage against anything else.
        var bases = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, (ConfigAccess Access, KeyDimension Dimension)> kv in map)
        {
            if (kv.Value.Access != ConfigAccess.Typed || kv.Value.Dimension is not (KeyDimension.LengthOrPercent or KeyDimension.NonLengthOrPercent))
            {
                continue;
            }

            string b = dimensions.PercentBaseOf(kv.Key) ?? throw new ConfigDeclarationException(owner + ": " + kv.Key + " has no confirmed percentage base (S-CFG-001 5.6)");
            if (!map.TryGetValue(b, out (ConfigAccess Access, KeyDimension Dimension) baseDecl) || baseDecl.Access != ConfigAccess.Typed)
            {
                throw new ConfigDeclarationException(owner + ": " + kv.Key + " is a percentage of " + b + ", which must be declared for typed reads too");
            }

            bases.Add(kv.Key, b);
        }

        var set = new SortedSet<TaskInput>();
        foreach (TaskInput t in inputs)
        {
            if (!set.Add(t))
            {
                throw new ConfigDeclarationException(owner + ": declares task input " + t.ToString() + " twice");
            }
        }

        var declaration = new ConfigReadDeclaration(owner, map, set, false, bases);
        foreach (string key in bases.Keys)
        {
            if (dimensions.IsPercentUnsupported(key))
            {
                declaration.percentUnsupported.Add(key);
            }
        }

        return declaration;
    }

    public static ConfigReadDeclaration CreateAllKeysText(string owner, IEnumerable<TaskInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(inputs);
        return new ConfigReadDeclaration(owner, new SortedDictionary<string, (ConfigAccess, KeyDimension)>(StringComparer.Ordinal), new SortedSet<TaskInput>(inputs), true);
    }

    /// <summary>The confirmed base key of a typed "mm or a percentage" key; null otherwise.</summary>
    internal string? PercentBaseOf(string key) => percentBases.TryGetValue(key, out string? b) ? b : null;

    internal bool IsPercentUnsupported(string key) => percentUnsupported.Contains(key);

    internal bool TryGet(string key, out ConfigAccess access, out KeyDimension dimension)
    {
        if (keys.TryGetValue(key, out (ConfigAccess Access, KeyDimension Dimension) e))
        {
            access = e.Access;
            dimension = e.Dimension;
            return true;
        }

        access = ConfigAccess.Text;
        dimension = KeyDimension.Undetermined;
        // The whole-text declaration covers every known key and every unrecognized key,
        // u1tco_* switches included; only the calibration key is never a configuration input.
        // CONFIG_BLOCK writing applies its own exclusions.
        return AllKeysText && !string.Equals(key, ConfigTables.MachineCalibration, StringComparison.Ordinal);
    }

    internal bool Declares(TaskInput input) => inputs.Contains(input);
}

/// <summary>Status of a view read.</summary>
public enum ReadStatus
{
    Ok,

    /// <summary>No layer sets the key, or the slot (a nil overlay over a missing key): the stage takes the support-range table value
    /// or reports unsupported.</summary>
    Missing,

    /// <summary>The element is a written `nil` (a base-layer value); never a slot without a value.</summary>
    Nil,

    /// <summary>The value was recorded as W-CFG-UNPARSED, or does not convert.</summary>
    Unparsed,
}

public readonly record struct ConfigRead<T>(ReadStatus Status, T Value)
{
    public bool IsOk => Status == ReadStatus.Ok;

    /// <summary>
    /// Per-filament reads only: the filament has no slot for its head's variant and its first slot was taken. The value is still
    /// returned; the reading stage
    /// records W-CFG-ASSUMED, since the mapping it reads with may be one slicing decided (`Auto For Flush`) that the expansion did not check.
    /// </summary>
    public bool AssumedFirstSlot { get; init; }

    internal static ConfigRead<T> Of(ReadStatus s) => new(s, default!);
}

/// <summary>A number with its percent flag (percent and float_or_percent keys).</summary>
public readonly record struct ConfigNumberValue(double Value, bool IsPercent);
