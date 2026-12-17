using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>An element of `compatibilityChanges`.</summary>
public sealed record CompatibilityChange(string Kind, string Key, string? NewKey, string OldValue, string? NewValue, string Scope, string Rule);

/// <summary>The configuration part of the import report.</summary>
public sealed class ImportReport
{
    private readonly List<CompatibilityChange> changes = [];
    private readonly List<UnrecognizedKey> unrecognized = [];

    /// <summary>`u1tco_machine_calibration` was found and stripped.</summary>
    public bool CalibrationStripped { get; internal set; }

    /// <summary>In processing order: level order, then key byte order, then rule id.</summary>
    public IReadOnlyList<CompatibilityChange> CompatibilityChanges => changes;

    /// <summary>Keys the engine does not recognise; the count is the list length.</summary>
    public IReadOnlyList<UnrecognizedKey> UnrecognizedKeys => unrecognized;

    internal void Add(CompatibilityChange change) => changes.Add(change);

    internal void Add(UnrecognizedKey key) => unrecognized.Add(key);
}

/// <summary>Import-time handling.</summary>
public static class ConfigImport
{
    /// <summary>The interop error text for writing the calibration key.</summary>
    public const string NotWritableMessage = "Option is not writable: " + ConfigTables.MachineCalibration;

    /// <summary>
    /// Applies the import rules to a document read from a preset, 3MF project or override: strips `u1tco_machine_calibration`, lists
    /// unrecognized keys
    /// and replaces enum values the reference does not know by the reference default (<see cref="LixDefaults.ReplaceUnknownEnums"/>).
    /// Values are not otherwise changed.
    /// </summary>
    public static ConfigDocument Import(ConfigDocument document, string scope, ImportReport report)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(report);
        ConfigDocument.Builder b = document.ToBuilder();
        if (b.Remove(ConfigTables.MachineCalibration))
        {
            report.CalibrationStripped = true;
        }

        // 退役的宿主键 u1tco_bambu_overhang_totally_speed：同一份文档没有 overhang_totally_speed 时值搬过去；旧键照未认键列出。
        if (GCode.BambuOverhangKeys.CarriedLegacy(document.Contains, _ => string.Empty) is not null
            && document.TryGet(GCode.BambuOverhangKeys.LegacyTotallySpeed, out ConfigValue? legacy))
        {
            // 旧键是未认键，读入时按原文留存：取原文按新键的类型重新解析。
            string text = ConfigValueFactory.ToLineText(GCode.BambuOverhangKeys.LegacyTotallySpeed, legacy);
            b.Set(GCode.BambuOverhangKeys.TotallySpeed, ConfigValueFactory.FromLine(GCode.BambuOverhangKeys.TotallySpeed, text, scope, new ConfigDiagnostics(), ParseMode.Import));
        }

        foreach (string key in document.UnrecognizedKeys())
        {
            report.Add(new UnrecognizedKey(key, scope));
        }

        return LixDefaults.ReplaceUnknownEnums(b.Build(), scope, report);
    }

    /// <summary>Strict-mode write check: the calibration key is not writable.</summary>
    public static void CheckWritable(ConfigDocument document, string scope, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(diagnostics);
        if (document.Contains(ConfigTables.MachineCalibration))
        {
            diagnostics.AddMessage("E-CFG-NOT-WRITABLE.option", "S-CFG-001 3.10.2", ConfigTables.MachineCalibration, scope, -1, null, ("option", ConfigTables.MachineCalibration));
        }
    }

    /// <summary>u1tco_* switches at a non-default value make the task unsupported; one whole-key reason per switch.</summary>
    public static IReadOnlyList<ConfigUnsupportedReason> U1tcoUnsupported(EffectiveConfig effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        var reasons = new List<ConfigUnsupportedReason>();
        foreach (EffectiveValue v in effective.Values)
        {
            if (!ConfigTables.IsU1tco(v.Key) || v.Key == ConfigTables.MachineCalibration || v.Definition is null)
            {
                continue;
            }

            string? def = ConfigTables.U1tcoDefault(v.Key);
            bool isDefault = def is not null && !v.IsUnparsed && v.Count == 1
                && ConfigTypes.TryParseElement(v.Definition, v.Texts[0], false, out TypedElement a, out _)
                && ConfigTypes.TryParseElement(v.Definition, def, false, out TypedElement b, out _)
                && a == b;

            // S6（u1tco_dock_prime = 1）在 S6 闸门（TowerlessGate.DockPrimeOpen）打开后放行，交 P2 判；闸门关闭时照常不支持。
            bool dockPrimeOn = ToolChange.TowerlessGate.DockPrimeOpen && v.Key == ToolChange.ToolChangeSupportRules.DockPrimeKey && !v.IsUnparsed && v.Count == 1
                && ConfigTypes.TryParseElement(v.Definition, v.Texts[0], false, out TypedElement on, out _)
                && ConfigTypes.TryParseElement(v.Definition, "1", false, out TypedElement one, out _)
                && on == one;
            // 已实现的开关 0 / 1 都放行：S8（u1tco_progress_markers）、S7（u1tco_time_model）、S9（u1tco_adaptive_mesh，照 Core 移植）、
            // S1（u1tco_heater_planner）、S14（u1tco_lane_tower）、S4（u1tco_tower_change_layers_only）、S3、卸料封顶、擦够即止；
            // S5（u1tco_hidden_prime）照 Core 只做影子统计、正文不变。
            // 宿主开关：自动生成混色渐变（u1tco_auto_generate_gradients，照原版 auto_generate）、顶面填充线重排（u1tco_top_infill_reorder，照官方 2.4.2-alpha）、
            // 擦拭塔避让物体（u1tco_tower_object_avoid）、转换工程一次性挪塔（u1tco_tower_avoid_once）、换头省时两个试验开关（不起擦、换头回抽封顶）、有机树（照 Bambu）、塔宽线快起步、普通塔官方 2.4.1 写法、塔墙全塔统一耗材、塔首层填满墙内空隙。
            bool implemented = v.Key is GCode.ProgressMarkers.SwitchKey or GCode.GcodeWriteStage.TimeModelKey or GCode.AdaptiveMesh.SwitchKey or GCode.HeaterPlanner.SwitchKey
                    or ToolChange.ToolchangePlanStage.LaneSwitchKey or ToolChange.TowerS4.SwitchKey or ToolChange.TowerPrime.ByMaterialKey or ToolChange.TowerPrime.UnloadCapKey
                    or ToolChange.ToolchangePlanStage.PurgeExactKey or ToolChange.Report.JobReport.HiddenPrimeKey or Mixed.MixedFilamentManager.AutoGenerateKey or Infill.TopInfillReorder.Key
                    or Pipeline.Stages.TowerPreCheck.ObjectAvoidKey or Pipeline.Stages.TowerPreCheck.AvoidOnceKey or U1tcoSwitches.SkipTowerIroningKey or U1tcoSwitches.ShortToolchangeRetractKey
                    or U1tcoSwitches.BambuTreeSupportKey or U1tcoSwitches.TowerWideFastPurgeKey or U1tcoSwitches.TowerOfficial241Key
                    or U1tcoSwitches.TowerUnifiedWallFilamentKey or U1tcoSwitches.TowerFirstLayerFillKey
                    && !v.IsUnparsed && v.Count == 1
                && ConfigTypes.TryParseElement(v.Definition, v.Texts[0], false, out TypedElement s8, out _)
                && ConfigTypes.TryParseElement(v.Definition, "1", false, out TypedElement s8On, out _)
                && s8 == s8On;
            // 校准件参数（u1tco_calib，宿主键）：任何文本都放行，格式由 P9 写出时判（不对判不支持）。
            implemented |= v.Key == GCode.CalibParams.Key;
            // 塔冲刷数值开关：u1tco_prime_flow 任一非负数、u1tco_prime_first_speed ≥ 1（原版 min）放行，取值由 P2 TC_OPTIMIZER_SWITCH 再判。
            implemented |= v.Key is ToolChange.TowerPrime.FlowKey or ToolChange.TowerPrime.FirstSpeedKey && !v.IsUnparsed && v.Count == 1
                && ConfigTypes.TryParseElement(v.Definition, v.Texts[0], false, out TypedElement num, out _) && num.Kind == TypedKind.Real
                && double.IsFinite(num.Number) && num.Number >= (v.Key == ToolChange.TowerPrime.FlowKey ? 0 : 1);
            if (!isDefault && !dockPrimeOn && !implemented)
            {
                reasons.Add(new ConfigUnsupportedReason(v.Key, "S-CFG-001 3.10.5", ConfigUnsupportedReason.WholeKey, "switch is not at its default"));
            }
        }

        return reasons;
    }
}
