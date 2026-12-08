using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Macro;

namespace SlicerNet.Core.Pipeline;

/// <summary>A <c>--printer</c> request: the preset tree's files and the requested names in request order.</summary>
public sealed record PresetRequest(IReadOnlyList<PresetSource> Sources, string Printer, string Process, IReadOnlyList<string> Filaments);

/// <summary>The CLI's preset path: resolve the tree, look the presets up, check the process against the printer as the original
/// CLI does, then combine (<see cref="PresetCombiner"/>). Failures are <c>E-CMB-*</c>.</summary>
internal static class PresetComposition
{
    /// <summary><paramref name="project"/> is the 3MF project configuration the presets are layered over, null for STL and other
    /// inputs without one.</summary>
    public static ConfigDocument? Compose(PresetRequest request, ConfigDocument? project, ConfigDiagnostics diagnostics, List<(string Code, Messages.MessageText Message)> errors)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(errors);
        if (request.Filaments.Count is < 1 or > Model.FilamentId.MaxCount) // 上限随逻辑耗材数 64（原版没有本库的 32 上限）
        {
            errors.Add((ConfigCodes.CombineFilaments, Messages.MessageTable.Text("E-CMB-FILAMENTS.count", ("count", request.Filaments.Count.ToString(CultureInfo.InvariantCulture)))));
            return null;
        }

        PresetTree tree = PresetResolver.Resolve(request.Sources);
        ResolvedPreset? printer = Find(tree, PresetCategory.Machine, request.Printer, errors);
        ResolvedPreset? process = Find(tree, PresetCategory.Process, request.Process, errors);
        var filaments = new List<ResolvedPreset>(request.Filaments.Count);
        foreach (string name in request.Filaments)
        {
            if (Find(tree, PresetCategory.Filament, name, errors) is { } f)
            {
                filaments.Add(f);
            }
        }

        if (printer is null || process is null || filaments.Count != request.Filaments.Count)
        {
            return null;
        }

        // 只报所选预设继承链上的读入诊断；资源树中别的预设出错不妨碍组合，所选预设出错已由查找报告。
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (ResolvedPreset p in (ResolvedPreset[])[printer, process, .. filaments])
        {
            foreach (string name in p.Chain)
            {
                scopes.Add("preset:" + name);
            }
        }

        foreach (ConfigDiagnostic d in tree.Diagnostics)
        {
            if (!d.IsError && scopes.Contains(d.Scope))
            {
                diagnostics.Add(d);
            }
        }

        // 资源树中的预设都是系统预设。
        CompatibilityOutcome c = PresetCompatibility.ProcessWithPrinterCli(process, printer, printerIsSystem: true, PresetConditions.Evaluator, diagnostics);
        if (!c.Compatible)
        {
            errors.Add((ConfigCodes.CombineIncompatible, Messages.MessageTable.Text("E-CMB-INCOMPAT.printer", ("process", process.Name), ("printer", printer.Name), ("reason", c.Reason))));
            return null;
        }

        // 原版命令行的叠层：工程配置为底，打印机、工艺整值叠上，各耗材写自己的槽与变体列。
        CliPresetLayering.Outcome layered = CliPresetLayering.Apply(project, printer, process, filaments, tree, diagnostics);
        if (layered.Document is null)
        {
            errors.Add((ConfigCodes.CombineFilaments, Messages.MessageTable.Text(layered.ErrorId!, layered.ErrorArgs)));
            return null;
        }

        // 耗材数为叠层后的 filament_settings_id 元素数（工程耗材数），不是载入的预设个数。
        int count = layered.Document.Get("filament_settings_id") is { Shape: ValueShape.Vector, Elements.Count: > 0 } ids ? ids.Elements.Count : filaments.Count;
        return WithCliFilamentDefaults(layered.Document, count);
    }

    /// <summary>原版命令行纯预设路线的映射与颜色〔Lix Snapmaker_Orca.cpp〕：耗材数为 <c>--filament</c> 的个数；组合没有给出的 <c>filament_map</c> 按耗材数补
    /// 1，<c>filament_colour</c> 取缺省颜色、每个耗材一个元素（原版只有一个，已知差异）。3MF 工程写了的这两键随后照工程覆盖。</summary>
    private static ConfigDocument WithCliFilamentDefaults(ConfigDocument combined, int filaments)
    {
        bool map = !combined.Contains(ConfigTables.FilamentMap);
        bool colour = !combined.Contains("filament_colour") && LixDefaults.DefaultValue("filament_colour") is { Shape: ValueShape.Vector, Elements.Count: > 0 };
        if (!map && !colour)
        {
            return combined;
        }

        ConfigDocument.Builder b = combined.ToBuilder();
        if (map)
        {
            b.Set(ConfigTables.FilamentMap, ConfigValue.Vector(Repeat("1", filaments)));
        }

        if (colour)
        {
            b.Set("filament_colour", ConfigValue.Vector(Repeat(LixDefaults.DefaultValue("filament_colour")!.Elements[0], filaments)));
        }

        return b.Build();
    }

    private static string[] Repeat(string value, int count)
    {
        var a = new string[count];
        Array.Fill(a, value);
        return a;
    }

    private static ResolvedPreset? Find(PresetTree tree, PresetCategory category, string name, List<(string Code, Messages.MessageText Message)> errors)
    {
        string cat = category switch
        {
            PresetCategory.Machine => "machine",
            PresetCategory.Process => "process",
            _ => "filament",
        };
        if (tree.Find(category, name) is { } p)
        {
            if (p.Instantiable)
            {
                return p;
            }

            errors.Add((ConfigCodes.CombinePreset, Messages.MessageTable.Text("E-CMB-PRESET.not_instantiable", ("category", cat), ("name", name))));
            return null;
        }

        foreach (UnavailablePreset u in tree.Unavailable)
        {
            if (u.Category == category && string.Equals(u.Name, name, StringComparison.Ordinal))
            {
                errors.Add((ConfigCodes.CombinePreset, Messages.MessageTable.Text("E-CMB-PRESET.unavailable", ("category", cat), ("name", name), ("code", u.Code))));
                return null;
            }
        }

        errors.Add((ConfigCodes.CombinePreset, Messages.MessageTable.Text("E-CMB-PRESET.not_found", ("category", cat), ("name", name))));
        return null;
    }
}
