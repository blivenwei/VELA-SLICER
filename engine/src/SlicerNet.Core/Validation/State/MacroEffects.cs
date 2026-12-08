using System;
using System.Linq;
using SlicerNet.Core.Validation.Data;

namespace SlicerNet.Core.Validation.State;

public sealed class MacroEffects
{
    public MacroEffects(CommandSet known, CommandSet switchesTool, CommandSet preheatBounded, CommandSet tempUnknown, long preheatDefault, CommandSet? recheckAfter = null, CommandSet? zPreserving = null)
    {
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(switchesTool);
        ArgumentNullException.ThrowIfNull(preheatBounded);
        ArgumentNullException.ThrowIfNull(tempUnknown);
        Known = known;
        SwitchesTool = switchesTool;
        PreheatBounded = preheatBounded;
        TempUnknown = tempUnknown;
        PreheatDefault = preheatDefault;
        RecheckAfter = recheckAfter ?? new CommandSet([]);
        ZPreserving = zPreserving ?? new CommandSet([]);
    }

    public CommandSet ZPreserving { get; }

    public CommandSet FirmwarePause { get; init; } = new([]);

    public CommandSet LevelMoving { get; init; } = new([]);

    /// <summary><c>commands.recheck_after</c>（<c>M600</c>）：其后的同号 T 也做换刀检查。</summary>
    public CommandSet RecheckAfter { get; }

    /// <summary><c>commands.known</c>：不在其中且会移动的宏，当前工具与全部温度未知。</summary>
    public CommandSet Known { get; }

    /// <summary><c>commands.switches_tool</c>。</summary>
    public CommandSet SwitchesTool { get; }

    /// <summary><c>commands.preheat_bounded</c>。</summary>
    public CommandSet PreheatBounded { get; }

    /// <summary><c>commands.temp_unknown</c>。</summary>
    public CommandSet TempUnknown { get; }

    /// <summary><c>machine.preheat_temp_default_c</c>（10⁻⁶ °C）。</summary>
    public long PreheatDefault { get; }

    /// <summary>宏行为登记；null 表示登记未投放，不生效。登记的例外（不改温度 / 不改模式）按登记维持；<c>PRINT_START</c> 不得登记为例外，即使数据中有也不采用。</summary>
    public System.Collections.Generic.IReadOnlyDictionary<string, Data.MacroBehavior>? Registry { get; init; }

    public CommandSet Registered { get; init; } = new([]);

    /// <summary>由数据文件构造。</summary>
    public static MacroEffects From(ValRulesData rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return new MacroEffects(
            new CommandSet(rules.KnownCommands),
            new CommandSet(rules.ToolSwitchingCommands),
            new CommandSet(rules.PreheatBoundedCommands),
            new CommandSet(rules.TempUnknownCommands),
            rules.Machine("preheat_temp_default_c").Micros,
            new CommandSet(rules.RecheckAfterCommands),
            new CommandSet(rules.ZPreservingCommands))
        {
            FirmwarePause = new CommandSet(rules.FirmwarePauseCommands),
            LevelMoving = new CommandSet(rules.LevelMovingCommands),
            Registry = rules.MacroEffectsMovingEnabled ? rules.MacroEffectsRegistry : null,
            Registered = new CommandSet(rules.MacroEffectsRegistry?.Keys.OrderBy(k => k, StringComparer.Ordinal) ?? Enumerable.Empty<string>()),
        };
    }
}
