using System;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Macro;

/// <summary>The <see cref="PresetConditionEvaluator"/> of the macro module: a <c>*_condition</c> is evaluated in the compared preset's
/// resolved configuration, with the original's extra variables (Lix Preset.cpp: <c>printer_preset</c>, <c>num_extruders</c>) looked up
/// first. Errors return null; the caller judges compatible.</summary>
public static class PresetConditions
{
    public static readonly PresetConditionEvaluator Evaluator = Evaluate;

    public static bool? Evaluate(string conditionKey, string condition, ResolvedPreset against, PresetConditionExtras? extras)
    {
        ArgumentNullException.ThrowIfNull(conditionKey);
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(against);
        MacroParseResult parsed = MacroCondition.Parse("preset:" + against.Name + "." + conditionKey, condition);
        if (parsed.Template is null)
        {
            return null;
        }

        ExpandedConfig env = ConfigExpansion.Build(ConfigLayering.Resolve(
            [new ConfigLayer(ConfigLevel.Combined, "preset:" + against.Name, against.Document, LayerOrigin.CombineRequest)]));
        (bool value, MacroDiagnostic? diagnostic) = MacroCondition.Evaluate(parsed.Template, new ExtrasScope(MacroConfigScope.ForConditions(env), extras));
        return diagnostic is null ? value : null;
    }

    /// <summary>Extra variables first, then the condition environment (the original's <c>config_override</c> wins).</summary>
    private sealed class ExtrasScope(MacroConfigScope config, PresetConditionExtras? extras) : IMacroScope
    {
        public int? CurrentFilament => null;

        public bool TryLookup(string name, out MacroBinding binding)
        {
            if (extras is not null)
            {
                if (string.Equals(name, "printer_preset", StringComparison.Ordinal))
                {
                    binding = new MacroBinding(MacroValue.String(extras.PrinterPreset), MacroSubscriptClass.Other);
                    return true;
                }

                if (extras.NumExtruders is int n && string.Equals(name, "num_extruders", StringComparison.Ordinal))
                {
                    binding = new MacroBinding(MacroValue.Int(n), MacroSubscriptClass.Other);
                    return true;
                }
            }

            return config.TryLookup(name, out binding);
        }

        public bool IsReservedName(string name) => config.IsReserved(name);

        public int HeadOfFilament(int filament) => config.HeadOf(filament);
    }
}
