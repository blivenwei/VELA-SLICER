using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>一个耗材槽的目标〔Lix NozzleFilamentPresets.hpp <c>SlotTarget</c> / <c>Reason</c>〕。</summary>
internal enum NozzleFilamentReason
{
    Unchanged,
    Switched,
    HomeVersionUsed,
    NoVersion,
    NoFamily,
    UserPresetKept,
    DirtyKept,
    Skipped,
}

/// <summary>一个耗材槽要换成的预设：<see cref="To"/> 与 <see cref="From"/> 不同且为 Switched / HomeVersionUsed 时才换。</summary>
internal sealed record NozzleFilamentTarget(int Slot, int Head, string From, string To, NozzleFilamentReason Reason)
{
    public bool Switches => Reason is NozzleFilamentReason.Switched or NozzleFilamentReason.HomeVersionUsed && !string.Equals(To, From, StringComparison.Ordinal);
}

/// <summary>按喷嘴换耗材（原版 NozzleFilamentPresets）：各槽耗材换成其头喷嘴尺寸的版本〔Lix NozzleFilamentPresets.cpp
/// <c>resolve_slot</c>；PresetBundle.cpp〕。select-presets 只有厂商系统耗材：没有会话记忆、未保存修改（DirtyKept）与用户预设分支，结果与新建 bundle 的原版相同。</summary>
internal static class NozzleFilamentPresets
{
    /// <summary>
    /// 各槽的目标。<paramref name="filaments"/> 为各槽耗材名；<paramref name="print"/> 为在编工艺（耗材须与它兼容）；<paramref name="printerName"/> 为所选打印机。
    /// 规则关时为空。
    /// </summary>
    internal static List<NozzleFilamentTarget> Targets(VendorPresets vendor, PerHeadState state, string printerName, IReadOnlyList<string> filaments, ResolvedPreset print,
        PresetConditionEvaluator evaluator, ConfigDiagnostics diagnostics)
    {
        var out_ = new List<NozzleFilamentTarget>();
        if (!state.RuleOn)
        {
            return out_;
        }

        for (int slot = 0; slot < filaments.Count; slot++)
        {
            out_.Add(ResolveSlot(vendor, state, printerName, filaments[slot], slot, print, evaluator, diagnostics));
        }

        return out_;
    }

    private static NozzleFilamentTarget ResolveSlot(VendorPresets vendor, PerHeadState state, string printerName, string from, int slot, ResolvedPreset print,
        PresetConditionEvaluator evaluator, ConfigDiagnostics diagnostics)
    {
        int head = slot < state.SlotHead.Length ? state.SlotHead[slot] : -1;
        if (head < 0 || head >= state.HeadMachine.Length || from.Length == 0 || vendor.Tree.Find(PresetCategory.Filament, from) is not { Instantiable: true } preset)
        {
            return new NozzleFilamentTarget(slot, head, from, from, NozzleFilamentReason.Skipped);
        }

        // HeadMachine 的 null 表示该头用所选打印机。
        string machine = state.HeadMachine[head]?.Name ?? printerName;
        if (Fits(vendor, preset, machine, print, evaluator, diagnostics))
        {
            return new NozzleFilamentTarget(slot, head, from, preset.Name, NozzleFilamentReason.Unchanged);
        }

        // 用户耗材照原版留用、不换成系统版本〔Lix NozzleFilamentPresets.cpp resolve_slot 的用户预设分支；原版有唯一合适的用户对应项时换过去，
        // 这里不找，已知差异〕。
        if (vendor.IsUserPreset(preset))
        {
            return new NozzleFilamentTarget(slot, head, from, preset.Name, NozzleFilamentReason.UserPresetKept);
        }

        if (SystemInherits(preset).Length == 0 || Alias(preset).Length == 0)
        {
            return new NozzleFilamentTarget(slot, head, from, preset.Name, NozzleFilamentReason.NoFamily);
        }

        ResolvedPreset? version = VersionFor(vendor, preset, machine);
        if (version is not null && !Fits(vendor, version, machine, print, evaluator, diagnostics))
        {
            version = null;
        }

        if (version is not null)
        {
            return new NozzleFilamentTarget(slot, head, from, version.Name, NozzleFilamentReason.Switched);
        }

        // 非 home 头没有该尺寸的版本时试打印机自己的版本〔Lix NozzleFilamentPresets.cpp〕。
        ResolvedPreset? home = state.HeadMachine[head] is null ? null : VersionFor(vendor, preset, printerName);
        if (home is not null && !string.Equals(home.Name, preset.Name, StringComparison.Ordinal) && Fits(vendor, home, printerName, print, evaluator, diagnostics))
        {
            return new NozzleFilamentTarget(slot, head, from, home.Name, NozzleFilamentReason.HomeVersionUsed);
        }

        return new NozzleFilamentTarget(slot, head, from, preset.Name, NozzleFilamentReason.NoVersion);
    }

    /// <summary>〔Lix NozzleFilamentPresets.cpp <c>fits</c>〕：与该头机器预设兼容、且与在编工艺兼容（Orca 耗材库的排除不适用：厂商目录不含该库）。</summary>
    private static bool Fits(VendorPresets vendor, ResolvedPreset filament, string machine, ResolvedPreset print, PresetConditionEvaluator evaluator, ConfigDiagnostics diagnostics) =>
        Contains(vendor.CompatiblePrinters(filament), machine) && PresetCompatibility.WithPrint(filament, print, evaluator, diagnostics).Compatible;

    /// <summary>〔Lix NozzleFilamentPresets.cpp <c>version_for</c>〕：同家族（系统预设、<c>system_inherits</c> 与 alias 都相同）、限定了打印机、与 <paramref
    /// name="machine"/> 兼容的成员；恰好一个时取它，多于一个时没有。</summary>
    private static ResolvedPreset? VersionFor(VendorPresets vendor, ResolvedPreset system, string machine)
    {
        string inherits = SystemInherits(system);
        string alias = Alias(system);
        if (inherits.Length == 0 || alias.Length == 0)
        {
            return null;
        }

        ResolvedPreset? version = null;
        foreach (ResolvedPreset candidate in vendor.Filaments)
        {
            // 版本只在系统预设里找；叠进来的用户耗材不算。
            if (vendor.IsUserPreset(candidate)
                || !string.Equals(SystemInherits(candidate), inherits, StringComparison.Ordinal) || !string.Equals(Alias(candidate), alias, StringComparison.Ordinal)
                || !RestrictsPrinters(candidate) || !Contains(vendor.CompatiblePrinters(candidate), machine))
            {
                continue;
            }

            if (version is not null)
            {
                return null;
            }

            version = candidate;
        }

        return version;
    }

    /// <summary>系统预设文件里的 <c>inherits</c>（原版 <c>Preset::system_inherits</c>〔Lix PresetBundle.cpp〕）：继承链上的直接父名。</summary>
    private static string SystemInherits(ResolvedPreset p) => p.Chain.Count >= 2 ? p.Chain[^2] : string.Empty;

    /// <summary>别名〔Lix PresetBundle.cpp〕：预设写了 <c>alias</c> 时取它；否则名字中第一个 "@" 之前的部分（去尾空白）；名字没有 "@" 时为名字本身。</summary>
    private static string Alias(ResolvedPreset p)
    {
        if (p.Document.Get("alias") is { } a && a.Shape != ValueShape.Vector && a.Text.Length > 0)
        {
            return a.Text;
        }

        int at = p.Name.IndexOf('@', StringComparison.Ordinal);
        return at < 0 ? p.Name : p.Name[..at].TrimEnd();
    }

    /// <summary>〔Lix NozzleFilamentPresets.cpp <c>restricts_printers</c>〕：有非空 <c>compatible_printers</c> 或非空条件。</summary>
    private static bool RestrictsPrinters(ResolvedPreset p)
    {
        bool list = p.Document.Get(PresetCompatibility.CompatiblePrinters) is { } l && (l.Shape == ValueShape.Vector ? l.Elements.Count > 0 : l.Text.Length > 0);
        bool condition = p.Document.Get(PresetCompatibility.CompatiblePrintersCondition) is { } c && (c.Shape == ValueShape.Vector ? c.Elements.Count > 0 && c.Elements[0].Length > 0 : c.Text.Length > 0);
        return list || condition;
    }

    private static bool Contains(IReadOnlyList<string> list, string s)
    {
        foreach (string x in list)
        {
            if (string.Equals(x, s, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
