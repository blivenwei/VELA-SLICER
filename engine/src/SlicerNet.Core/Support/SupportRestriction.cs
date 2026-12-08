using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Pipeline.Stages;

namespace SlicerNet.Core.Support;

/// <summary>
/// 支撑耗材限定：<c>support_nozzle_diameter</c> 限定喷嘴直径，<c>support_base_material</c> / <c>support_interface_material</c> 限定基体 / 界面的耗材类型。
/// 某个角色的限定生效而该角色耗材为 0 时，解析为通过限定的第一个非可溶耗材，没有时取第一个通过的可溶耗材，都没有为 0
/// 〔Lix 3bd21e04：<c>UsedFilaments.cpp</c> <c>support_filament_passes</c> / <c>resolve_restricted_support_filament</c>，<c>PrintObject.cpp</c>〕。
/// 耗材的喷嘴取它的生效头（<see cref="FilamentMap"/>）；原版按耗材序号取 <c>nozzle_diameter</c> 的元素，恒等映射下相同。
/// </summary>
public sealed class SupportRestriction
{
    /// <summary>原版 <c>EPSILON</c>（mm）。</summary>
    private const double Epsilon = 1e-4;

    private readonly double[] _nozzle;
    private readonly string?[] _type;
    private readonly bool[] _soluble;

    private SupportRestriction(double nozzleMm, string baseMaterial, string interfaceMaterial, double[] nozzle, string?[] type, bool[] soluble)
    {
        NozzleMm = nozzleMm;
        BaseMaterial = baseMaterial;
        InterfaceMaterial = interfaceMaterial;
        _nozzle = nozzle;
        _type = type;
        _soluble = soluble;
    }

    /// <summary><c>support_nozzle_diameter</c>（mm；0 为不限定）。</summary>
    public double NozzleMm { get; }

    public string BaseMaterial { get; }

    public string InterfaceMaterial { get; }

    /// <summary>逻辑耗材数。</summary>
    public int FilamentCount => _nozzle.Length;

    internal bool SameAs(SupportRestriction other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return NozzleMm.Equals(other.NozzleMm) && string.Equals(BaseMaterial, other.BaseMaterial, StringComparison.Ordinal)
            && string.Equals(InterfaceMaterial, other.InterfaceMaterial, StringComparison.Ordinal) && _nozzle.AsSpan().SequenceEqual(other._nozzle)
            && _soluble.AsSpan().SequenceEqual(other._soluble) && SameTypes(_type, other._type);

        static bool SameTypes(string?[] a, string?[] b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// 读本视图的限定；三键都不限定时为 null。<paramref name="filamentHeads"/> 为各逻辑耗材（0 起）的生效头。
    /// 键读不出时 <paramref name="unreadable"/> 为该键名、返回 null（调用方按各自口径处理）。
    /// </summary>
    public static SupportRestriction? Read(ConfigView v, IReadOnlyList<int> filamentHeads, out string? unreadable)
    {
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(filamentHeads);
        unreadable = null;
        ConfigRead<string> nd = v.GetText("support_nozzle_diameter");
        double nozzle = 0;
        if (nd.Status != ReadStatus.Missing && (!nd.IsOk || !SupportRuleEval.TryNumber(SupportRuleEval.Elements(nd.Value)[0].Trim(), out nozzle, out _)))
        {
            unreadable = "support_nozzle_diameter";
            return null;
        }

        string? baseMaterial = Material(v, "support_base_material");
        string? interfaceMaterial = Material(v, "support_interface_material");
        if (baseMaterial is null || interfaceMaterial is null)
        {
            unreadable = baseMaterial is null ? "support_base_material" : "support_interface_material";
            return null;
        }

        if (nozzle <= 0 && baseMaterial.Length == 0 && interfaceMaterial.Length == 0)
        {
            return null;
        }

        int n = filamentHeads.Count;
        var nozzles = new double[n];
        var types = new string?[n];
        var soluble = new bool[n];
        string[] typeElements = Elements(v, "filament_type");
        string[] solubleElements = Elements(v, "filament_soluble");
        for (int f = 0; f < n; f++)
        {
            // 取不到或不能解析的喷嘴记 NaN：任何喷嘴限定都不通过（原版缺 nozzle_diameter 时不通过）。
            ConfigRead<string> e = v.GetHeadElementText("nozzle_diameter", filamentHeads[f]);
            nozzles[f] = e.IsOk && SupportRuleEval.TryNumber(e.Value.Trim(), out double d, out _) ? d : double.NaN;
            types[f] = At(typeElements, f);
            soluble[f] = IsTrue(At(solubleElements, f));
        }

        return new SupportRestriction(Math.Max(0, nozzle), baseMaterial, interfaceMaterial, nozzles, types, soluble);
    }

    /// <summary>
    /// 由原文构造（P1 按物体设置求已用耗材时用，那里没有配置视图）：<paramref name="nozzleText"/> 为 <c>support_nozzle_diameter</c>，
    /// <paramref name="nozzleDiameterText"/> 为 <c>nozzle_diameter</c>（按头）。三键都不限定或限定读不成时为 null（P2 另判）。
    /// </summary>
    public static SupportRestriction? FromText(
        string? nozzleText, string? baseMaterialText, string? interfaceMaterialText, string? nozzleDiameterText, string? filamentTypeText, string? solubleText,
        IReadOnlyList<int> filamentHeads)
    {
        ArgumentNullException.ThrowIfNull(filamentHeads);
        double nozzle = 0;
        if (nozzleText is not null && !SupportRuleEval.TryNumber(SupportRuleEval.Elements(nozzleText)[0].Trim(), out nozzle, out _))
        {
            return null;
        }

        string baseMaterial = Unquote(baseMaterialText), interfaceMaterial = Unquote(interfaceMaterialText);
        if (nozzle <= 0 && baseMaterial.Length == 0 && interfaceMaterial.Length == 0)
        {
            return null;
        }

        int n = filamentHeads.Count;
        var nozzles = new double[n];
        var types = new string?[n];
        var soluble = new bool[n];
        string[] nd = nozzleDiameterText is null ? [] : SupportRuleEval.Elements(nozzleDiameterText);
        string[] typeElements = filamentTypeText is null ? [] : SupportRuleEval.Elements(filamentTypeText);
        string[] solubleElements = solubleText is null ? [] : SupportRuleEval.Elements(solubleText);
        for (int f = 0; f < n; f++)
        {
            nozzles[f] = SupportRuleEval.ElementForHead(nd, filamentHeads[f]) is string e && SupportRuleEval.TryNumber(e.Trim(), out double d, out _) ? d : double.NaN;
            types[f] = At(typeElements, f);
            soluble[f] = IsTrue(At(solubleElements, f));
        }

        return new SupportRestriction(Math.Max(0, nozzle), baseMaterial, interfaceMaterial, nozzles, types, soluble);
    }

    /// <summary>角色的限定是否生效（界面角色 <paramref name="interfaceRole"/>）。</summary>
    public bool Active(bool interfaceRole) => NozzleMm > 0 || (interfaceRole ? InterfaceMaterial : BaseMaterial).Length > 0;

    /// <summary>耗材 <paramref name="filament1"/>（1 起；0 为跟随当前，恒通过）能否打该角色的支撑。</summary>
    public bool Passes(int filament1, bool interfaceRole)
    {
        if (filament1 <= 0)
        {
            return true;
        }

        int i = filament1 - 1;
        if (i >= _nozzle.Length)
        {
            return false;
        }

        if (NozzleMm > 0 && !(Math.Abs(_nozzle[i] - NozzleMm) <= Epsilon))
        {
            return false;
        }

        string material = interfaceRole ? InterfaceMaterial : BaseMaterial;
        return material.Length == 0 || string.Equals(_type[i], material, StringComparison.Ordinal);
    }

    /// <summary>逻辑耗材 <paramref name="filament0"/>（0 起）是否可溶。</summary>
    public bool Soluble(int filament0) => filament0 >= 0 && filament0 < _soluble.Length && _soluble[filament0];

    /// <summary>该角色为 0 时解析出的耗材（1 起）：通过限定的第一个非可溶耗材，否则第一个通过的可溶耗材；限定不生效或都不通过为 0。</summary>
    public int Resolve(bool interfaceRole)
    {
        if (!Active(interfaceRole))
        {
            return 0;
        }

        int solubleFallback = 0;
        for (int f = 1; f <= _nozzle.Length; f++)
        {
            if (Passes(f, interfaceRole))
            {
                if (!_soluble[f - 1])
                {
                    return f;
                }

                if (solubleFallback == 0)
                {
                    solubleFallback = f;
                }
            }
        }

        return solubleFallback;
    }

    /// <summary>喷嘴限定时，耗材 <paramref name="filament1"/>（1 起）的喷嘴是否不符（原版 Print.cpp 的显式耗材检查）。</summary>
    public bool NozzleMismatch(int filament1) =>
        NozzleMm > 0 && filament1 > 0 && (filament1 - 1 >= _nozzle.Length || !(Math.Abs(_nozzle[filament1 - 1] - NozzleMm) <= Epsilon));

    /// <summary>全部头中是否有喷嘴与限定相符（<paramref name="nozzleDiameterText"/> 为 <c>nozzle_diameter</c> 原文；原版 Print.cpp）。</summary>
    public bool AnyHeadMatches(string nozzleDiameterText)
    {
        foreach (string e in SupportRuleEval.Elements(nozzleDiameterText))
        {
            if (SupportRuleEval.TryNumber(e.Trim(), out double d, out _) && Math.Abs(d - NozzleMm) < Epsilon)
            {
                return true;
            }
        }

        return false;
    }

    private static string? Material(ConfigView v, string key)
    {
        ConfigRead<string> r = v.GetText(key);
        if (!r.IsOk)
        {
            return r.Status == ReadStatus.Missing ? string.Empty : null;
        }

        return Unquote(r.Value);
    }

    private static string Unquote(string? text)
    {
        string t = text?.Trim() ?? string.Empty;
        return SupportRuleEval.IsEmptyText(t) ? string.Empty : t.Length >= 2 && t[0] == '"' && t[^1] == '"' ? t[1..^1] : t;
    }

    private static bool IsTrue(string? s) => s is not null && (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase));

    private static string[] Elements(ConfigView v, string key)
    {
        ConfigRead<string> r = v.GetText(key);
        return r.IsOk ? SupportRuleEval.Elements(r.Value) : [];
    }

    /// <summary>原版 <c>get_at</c>：越界取第 0 个元素；没有元素为 null。</summary>
    private static string? At(string[] e, int i) => e.Length == 0 ? null : (i < e.Length ? e[i] : e[0]).Trim();
}
