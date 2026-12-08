using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>Variables the original adds to a printer-compatibility condition.</summary>
/// <summary><see cref="NumExtruders"/> is null when the printer has no <c>nozzle_diameter</c>: the original then binds no such variable.</summary>
public sealed record PresetConditionExtras(string PrinterPreset, int? NumExtruders);

/// <summary>
/// Evaluates a <c>*_condition</c> with <paramref name="against"/>'s configuration as the environment and <paramref name="extras"/>
/// first; null when it cannot be parsed or evaluated.
/// Injected because the macro module depends on the configuration module.
/// </summary>
public delegate bool? PresetConditionEvaluator(string conditionKey, string condition, ResolvedPreset against, PresetConditionExtras? extras);

/// <summary>Outcome of one compatibility check: whether compatible, which key decided it, and why.</summary>
public readonly record struct CompatibilityOutcome(bool Compatible, string Key, string Reason);

/// <summary>Preset compatibility as the original judges it〔Lix `Preset.cpp`〕: a non-empty name list decides alone; an empty list lets
/// the condition decide, and a condition that fails to evaluate is compatible.</summary>
public static class PresetCompatibility
{
    public const string CompatiblePrinters = "compatible_printers";
    public const string CompatiblePrintersCondition = "compatible_printers_condition";
    public const string CompatiblePrints = "compatible_prints";
    public const string CompatiblePrintsCondition = "compatible_prints_condition";

    /// <summary>
    /// Process or filament with printer（`is_compatible_with_printer`）. <paramref name="printerIsSystem"/> false enables the
    /// direct-parent match; <c>--preset-root</c> presets are system presets.
    /// </summary>
    public static CompatibilityOutcome WithPrinter(ResolvedPreset subject, ResolvedPreset printer, bool printerIsSystem, PresetConditionEvaluator evaluator, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(printer);
        return WithPrinter(subject, printer, printer.Name, printerIsSystem, evaluator, diagnostics);
    }

    /// <summary>The CLI's process check〔Lix `Snapmaker_Orca.cpp`〕: the printer goes in under its system name as a non-system shell, so
    /// its direct parent can still match. Filaments are not checked.</summary>
    public static CompatibilityOutcome ProcessWithPrinterCli(ResolvedPreset process, ResolvedPreset printer, bool printerIsSystem, PresetConditionEvaluator evaluator, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(printer);
        string systemName = printerIsSystem ? printer.Name : Inherits(printer);
        return WithPrinter(process, printer, systemName, printerIsSystem: false, evaluator, diagnostics);
    }

    public static CompatibilityOutcome WithPrint(ResolvedPreset filament, ResolvedPreset print, PresetConditionEvaluator evaluator, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(filament);
        ArgumentNullException.ThrowIfNull(print);
        ArgumentNullException.ThrowIfNull(evaluator);
        ArgumentNullException.ThrowIfNull(diagnostics);
        IReadOnlyList<string> list = Names(filament.Document.Get(CompatiblePrints));
        string condition = Text(filament.Document.Get(CompatiblePrintsCondition));
        if (list.Count == 0 && condition.Length > 0)
        {
            // 条件只在工艺配置上求，不带附加变量。
            return Condition(filament, print, CompatiblePrintsCondition, condition, null, evaluator, diagnostics);
        }

        if (print.Name.Length == 0 || list.Count == 0 || Contains(list, print.Name))
        {
            return new CompatibilityOutcome(true, CompatiblePrints, string.Empty);
        }

        return new CompatibilityOutcome(false, CompatiblePrints, "'" + print.Name + "' is not in " + CompatiblePrints);
    }

    private static CompatibilityOutcome WithPrinter(ResolvedPreset subject, ResolvedPreset printer, string printerName, bool printerIsSystem, PresetConditionEvaluator evaluator, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(evaluator);
        ArgumentNullException.ThrowIfNull(diagnostics);

        // Orca 耗材库的排除名单不实现。
        IReadOnlyList<string> list = Names(subject.Document.Get(CompatiblePrinters));
        string condition = Text(subject.Document.Get(CompatiblePrintersCondition));
        if (list.Count == 0 && condition.Length > 0)
        {
            var extras = new PresetConditionExtras(printerName, NozzleCount(printer));
            return Condition(subject, printer, CompatiblePrintersCondition, condition, extras, evaluator, diagnostics);
        }

        // 名单非空时不看条件；缺省预设一支不出现（树中预设都不是缺省预设）。
        if (printerName.Length == 0 || list.Count == 0 || Contains(list, printerName))
        {
            return new CompatibilityOutcome(true, CompatiblePrinters, string.Empty);
        }

        if (!printerIsSystem && Inherits(printer) is var parent && Contains(list, parent))
        {
            return new CompatibilityOutcome(true, CompatiblePrinters, "matched through the printer's parent '" + parent + "'");
        }

        return new CompatibilityOutcome(false, CompatiblePrinters, "'" + printerName + "' is not in " + CompatiblePrinters);
    }

    private static CompatibilityOutcome Condition(ResolvedPreset subject, ResolvedPreset against, string key, string condition, PresetConditionExtras? extras, PresetConditionEvaluator evaluator, ConfigDiagnostics diagnostics)
    {
        if (evaluator(key, condition, against, extras) is bool value)
        {
            return value
                ? new CompatibilityOutcome(true, key, string.Empty)
                : new CompatibilityOutcome(false, key, key + " is false for '" + against.Name + "'");
        }

        // 求值出错照原版判兼容（"in case of an error, return compatible with everything"），只记诊断。
        diagnostics.AddMessage("W-CFG-ASSUMED.condition_not_evaluated", "S-CFG-001 3.5.3", key, "preset:" + subject.Name, -1, condition, new Messages.MessageArg("option", key), new Messages.MessageArg("preset", against.Name));
        return new CompatibilityOutcome(true, key, "condition could not be evaluated; compatible");
    }

    /// <summary>The preset's own `inherits` text as written (empty for a root), as the original's `Preset::inherits()` returns it.</summary>
    private static string Inherits(ResolvedPreset preset) => Text(preset.Document.GetMeta("inherits"));

    /// <summary>`num_extruders` = element count of the printer's `nozzle_diameter`; not bound without the key.</summary>
    private static int? NozzleCount(ResolvedPreset printer) => printer.Document.Get("nozzle_diameter") is { } v ? v.Count : null;

    /// <summary>List elements as written: `[""]` is a one-element (non-empty) list, as the original's `values.empty()` sees it.</summary>
    private static IReadOnlyList<string> Names(ConfigValue? v) =>
        v is null ? [] : v.Shape == ValueShape.Vector ? v.Elements : v.Text.Length == 0 ? [] : [v.Text];

    private static string Text(ConfigValue? v) => v is null ? string.Empty : v.Shape == ValueShape.Vector ? string.Join(";", v.Elements) : v.Text;

    private static bool Contains(IReadOnlyList<string> list, string name)
    {
        foreach (string n in list)
        {
            if (string.Equals(n, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
