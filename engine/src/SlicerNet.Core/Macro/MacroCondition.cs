using System;

namespace SlicerNet.Core.Macro;

/// <summary>Compatibility conditions: a single <c>expr</c> without braces, statements or text. The empty string means "no condition"
/// (true); any other text must be an expression.</summary>
public static class MacroCondition
{
    public static MacroParseResult Parse(string name, string text) => MacroParser.ParseCondition(name, text);

    public static (bool Value, MacroDiagnostic? Diagnostic) Evaluate(MacroTemplate condition, MacroConfigScope config)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(config);
        return MacroEvaluator.EvaluateCondition(condition, new ConditionScope(config), 0);
    }

    private sealed class ConditionScope(MacroConfigScope config) : IMacroScope
    {
        public int? CurrentFilament => null;

        public bool TryLookup(string name, out MacroBinding binding) => config.TryLookup(name, out binding);

        public bool IsReservedName(string name) => config.IsReserved(name);

        public int HeadOfFilament(int filament) => config.HeadOf(filament);
    }

    internal static (bool Value, MacroDiagnostic? Diagnostic) Evaluate(MacroTemplate condition, IMacroScope scope, ulong randomSeed = 0) =>
        MacroEvaluator.EvaluateCondition(condition, scope, randomSeed);
}
