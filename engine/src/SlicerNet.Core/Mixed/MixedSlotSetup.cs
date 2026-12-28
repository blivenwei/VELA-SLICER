using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 槽位式混色（B 套）的设置：七个逐槽键与 <c>enable_mixed_color_sublayer</c>。
/// 混色槽是普通耗材槽（号在 1…N 之内，N = <c>filament_colour</c> 元素数），切片期按层换成其物理分量，不另占虚拟号（A 套的 N + 1 …）。
/// </summary>
internal sealed class MixedSlotSetup
{
    /// <summary>读的键（供调用阶段声明）。</summary>
    internal static readonly string[] Keys =
    [
        "filament_is_mixed", "filament_mixed_components", "filament_mixed_sublayer_ratios", "filament_mixed_gradient",
        "filament_mixed_gradient_range", "filament_mixed_gradient_curve", "filament_mixed_gradient_per_part", "enable_mixed_color_sublayer",
    ];

    private MixedSlotSetup(bool[] isMixed, string[] components, string[] ratios, bool[] gradient, string[] range, string[] curve, bool[] perPart, bool sublayer)
    {
        IsMixed = isMixed;
        Components = components;
        Ratios = ratios;
        Gradient = gradient;
        GradientRange = range;
        GradientCurve = curve;
        GradientPerPart = perPart;
        SublayerEnabled = sublayer;
    }

    /// <summary><c>filament_is_mixed</c>（逐槽）。</summary>
    public IReadOnlyList<bool> IsMixed { get; }

    /// <summary><c>filament_mixed_components</c>（逐槽，1 起的分量号，逗号分隔）。</summary>
    public IReadOnlyList<string> Components { get; }

    /// <summary><c>filament_mixed_sublayer_ratios</c>（逐槽）。</summary>
    public IReadOnlyList<string> Ratios { get; }

    /// <summary><c>filament_mixed_gradient</c>（逐槽）。</summary>
    public IReadOnlyList<bool> Gradient { get; }

    /// <summary><c>filament_mixed_gradient_range</c>（逐槽）。</summary>
    public IReadOnlyList<string> GradientRange { get; }

    /// <summary><c>filament_mixed_gradient_curve</c>（逐槽）。</summary>
    public IReadOnlyList<string> GradientCurve { get; }

    /// <summary><c>filament_mixed_gradient_per_part</c>（逐槽）。</summary>
    public IReadOnlyList<bool> GradientPerPart { get; }

    /// <summary><c>enable_mixed_color_sublayer</c>：开时混色槽按子层拆分，关时每层整层取一个分量（亏额轮转）。</summary>
    public bool SublayerEnabled { get; }

    /// <summary>逐件打印（<c>print_sequence</c> 读得出且为 by object，同 P1 切片口径）：混色槽按各物体各自的层表解析。只有一个物体时与逐层解析相同。</summary>
    public bool Sequential { get; private init; }

    internal bool SameAs(MixedSlotSetup other) =>
        SublayerEnabled == other.SublayerEnabled && Sequential == other.Sequential
        && Pipeline.SliceBase.Items(IsMixed, other.IsMixed) && Pipeline.SliceBase.Items(Components, other.Components) && Pipeline.SliceBase.Items(Ratios, other.Ratios)
        && Pipeline.SliceBase.Items(Gradient, other.Gradient) && Pipeline.SliceBase.Items(GradientRange, other.GradientRange)
        && Pipeline.SliceBase.Items(GradientCurve, other.GradientCurve) && Pipeline.SliceBase.Items(GradientPerPart, other.GradientPerPart);

    /// <summary>任一槽位为混色〔FilamentMixer.cpp 425–431〕。</summary>
    public bool AnyMixed => FilamentMixer.HasAnyMixedFilament(IsMixed);

    /// <summary>0 起的槽号是否标为混色（越界为否）。</summary>
    public bool IsMixedSlot(int slot) => slot >= 0 && slot < IsMixed.Count && IsMixed[slot];

    /// <summary>
    /// 读键：缺键取原版缺省（单元素 false / 空串），写成空值为空数组；某键有值但读不出时返回 null 并给出 <paramref name="badKey"/>（原版读不进配置即不切）。
    /// 字符串数组按配置层已解码的逐元素文本取。
    /// </summary>
    public static MixedSlotSetup? FromConfig(EffectiveConfig effective, out string? badKey)
    {
        ArgumentNullException.ThrowIfNull(effective);
        badKey = null;
        bool[] isMixed = Bools(effective, "filament_is_mixed", ref badKey);
        string[] components = Strings(effective, "filament_mixed_components", ref badKey);
        string[] ratios = Strings(effective, "filament_mixed_sublayer_ratios", ref badKey);
        bool[] gradient = Bools(effective, "filament_mixed_gradient", ref badKey);
        string[] range = Strings(effective, "filament_mixed_gradient_range", ref badKey);
        string[] curve = Strings(effective, "filament_mixed_gradient_curve", ref badKey);
        bool[] perPart = Bools(effective, "filament_mixed_gradient_per_part", ref badKey);
        bool[] sublayer = Bools(effective, "enable_mixed_color_sublayer", ref badKey);
        bool sequential = effective.Get("print_sequence") is { IsUnparsed: false, Count: > 0 } seq && seq.Texts[0].Trim().Trim('"') == "by object";
        return badKey is null ? new MixedSlotSetup(isMixed, components, ratios, gradient, range, curve, perPart, sublayer.Length > 0 && sublayer[0]) { Sequential = sequential } : null;
    }

    /// <summary>参数校验：非空即原版不切。</summary>
    public SortedDictionary<string, string> Validate() =>
        FilamentMixer.ValidateMixedFilamentParams(IsMixed, Components, Ratios, Gradient, GradientRange, GradientCurve);

    /// <summary>
    /// 逐层跟踪的槽集合（1 起）：<paramref name="mixed"/> 为分量（宽松读法）不少于 2 个的混色槽，
    /// <paramref name="gradient"/> 为其中恰 2 个分量且开渐变的，<paramref name="perPart"/> 为再开逐零件渐变的。
    /// </summary>
    public void TrackedSlots(out SortedSet<int> mixed, out SortedSet<int> gradient, out SortedSet<int> perPart)
    {
        mixed = [];
        gradient = [];
        perPart = [];
        for (int i = 0; i < IsMixed.Count; ++i)
        {
            if (!IsMixed[i])
            {
                continue;
            }

            List<uint> comps = FilamentMixer.ParseMixedComponents(i < Components.Count ? Components[i] : string.Empty);
            if (comps.Count < 2)
            {
                continue;
            }

            mixed.Add(i + 1);
            if (comps.Count != 2 || i >= Gradient.Count || !Gradient[i])
            {
                continue;
            }

            gradient.Add(i + 1);
            if (i < GradientPerPart.Count && GradientPerPart[i])
            {
                perPart.Add(i + 1);
            }
        }
    }

    private static bool[] Bools(EffectiveConfig effective, string key, ref string? badKey)
    {
        EffectiveValue? v = effective.Get(key);
        if (v is null)
        {
            if (effective.GetUnrecognizedText(key) is not null)
            {
                badKey ??= key;
            }

            return [false]; // 缺键：原版缺省
        }

        if (v.Count == 0)
        {
            return []; // 写成空值：空数组（原版反序列化空串同）
        }

        if (v.IsUnparsed)
        {
            badKey ??= key;
            return [false];
        }

        var output = new bool[v.Count];
        for (int i = 0; i < v.Count; i++)
        {
            string t = v.Texts[i].Trim();
            if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
            {
                t = t[1..^1].Trim();
            }

            if (t == "1" || string.Equals(t, "true", StringComparison.OrdinalIgnoreCase))
            {
                output[i] = true;
            }
            else if (!(t == "0" || string.Equals(t, "false", StringComparison.OrdinalIgnoreCase)))
            {
                badKey ??= key;
            }
        }

        return output;
    }

    private static string[] Strings(EffectiveConfig effective, string key, ref string? badKey)
    {
        EffectiveValue? v = effective.Get(key);
        if (v is null)
        {
            if (effective.GetUnrecognizedText(key) is not null)
            {
                badKey ??= key;
            }

            return [string.Empty]; // 缺键：原版缺省
        }

        if (v.Count == 0)
        {
            return []; // 写成空值：空数组（原版反序列化空串同）
        }

        if (v.IsUnparsed)
        {
            badKey ??= key;
            return [string.Empty];
        }

        return [.. v.Texts];
    }
}
