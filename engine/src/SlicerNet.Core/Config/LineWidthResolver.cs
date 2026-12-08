using System.Collections.Generic;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline.Stages;

namespace SlicerNet.Core.Config;

/// <summary>线宽的流量角色（原版 <c>FlowRole</c>），决定自动线宽的倍数。</summary>
internal enum LineWidthRole
{
    /// <summary>外墙（<c>frExternalPerimeter</c>，自动 1.125 × 喷嘴）。</summary>
    ExternalPerimeter,

    /// <summary>内墙（<c>frPerimeter</c>，自动 1.125 × 喷嘴；裙边、brim 也用此角色）。</summary>
    Perimeter,

    /// <summary>稀疏填充（<c>frInfill</c>，自动 1.125 × 喷嘴）。</summary>
    Infill,

    /// <summary>内部实心（<c>frSolidInfill</c>，自动 1.125 × 喷嘴）。</summary>
    SolidInfill,

    /// <summary>顶面（<c>frTopSolidInfill</c>，自动 1 × 喷嘴）。</summary>
    TopSolidInfill,

    /// <summary>支撑与支撑接触面（<c>frSupportMaterial</c>，自动 1 × 喷嘴）。</summary>
    Support,
}

/// <summary>
/// 线宽解析〔Lix `PrintRegion.cpp`、`LayerRegion.cpp`、`Flow.cpp`、`Print.cpp` 的区域 / 支撑 / brim / 裙边线宽〕：
/// 首层 <c>initial_layer_line_width</c> 的值 &gt; 0 时覆盖；角色键值为 0（含 <c>0%</c>）时取 <c>line_width</c>；
/// 不是百分数且 ≤ 0 时取自动线宽（单精度 倍数 × 喷嘴直径，按 nm 一次 HalfUp），否则按 <see cref="ConfigView.GetLengthOrPercentNm"/> 换算（百分数按该头喷嘴）。
/// 结果可能 ≤ 0（如 <c>line_width = 0%</c>）：原版此时抛负线距，由调用方照旧拒绝。取值按头 <c>head</c>。原文读法（不回落）的读者不走本类。
/// </summary>
internal static class LineWidthResolver
{
    /// <summary>默认线宽键。</summary>
    public const string LineWidthKey = "line_width";

    /// <summary>首层线宽键。</summary>
    public const string InitialLayerKey = "initial_layer_line_width";

    /// <summary>支撑线宽键。</summary>
    public const string SupportKey = "support_line_width";

    /// <summary>角色键（区域流量的五个角色）。</summary>
    public static string KeyOf(LineWidthRole role) => role switch
    {
        LineWidthRole.ExternalPerimeter => "outer_wall_line_width",
        LineWidthRole.Perimeter => "inner_wall_line_width",
        LineWidthRole.Infill => "sparse_infill_line_width",
        LineWidthRole.SolidInfill => "internal_solid_infill_line_width",
        LineWidthRole.TopSolidInfill => "top_surface_line_width",
        _ => SupportKey,
    };

    /// <summary>区域线宽（墙、稀疏、内部实心、顶面）：<paramref name="firstLayer"/> 且首层线宽值 &gt; 0 时取首层线宽，否则取角色键；值为 0 时取 <c>line_width</c>；再按 <see
    /// cref="FromConfigWidth"/> 求线宽。</summary>
    public static ConfigRead<long> RegionNm(ConfigView view, LineWidthRole role, int head, bool firstLayer) =>
        FromConfigWidth(view, RegionKey(view, role, head, firstLayer), role, head);

    /// <summary><see cref="RegionNm"/> 所取的键（首层线宽、角色键或 <c>line_width</c>）；只读原文。</summary>
    public static string RegionKey(ConfigView view, LineWidthRole role, int head, bool firstLayer)
    {
        string key = firstLayer && Set(view, InitialLayerKey, head) ? InitialLayerKey : KeyOf(role);
        return Raw(view, key, head) is { Number: 0 } ? LineWidthKey : key;
    }

    /// <summary>
    /// 支撑线宽〔Lix `Print.cpp`（SupportCommon）<c>support_width</c>、<c>support_material_flow</c>、<c>support_material_1st_layer_flow</c>〕：
    /// <c>support_line_width</c> 值 &gt; 0 时取它，否则 <c>line_width</c>；首层且首层线宽值 &gt; 0 时取首层线宽；不是百分数且 ≤ 0 取自动（1 × 喷嘴）。
    /// </summary>
    public static ConfigRead<long> SupportNm(ConfigView view, int head, bool firstLayer) =>
        FromConfigWidth(view, SupportWidthKey(view, head, firstLayer), LineWidthRole.Support, head);

    /// <summary><see cref="SupportNm"/> 所取的键；只读原文。</summary>
    public static string SupportWidthKey(ConfigView view, int head, bool firstLayer) =>
        firstLayer && Set(view, InitialLayerKey, head) ? InitialLayerKey
            : Set(view, SupportKey, head) ? SupportKey : LineWidthKey;

    /// <summary>第一个物体所在区域配置表项的视图（物体 0 在 <paramref name="objectViews"/> 中时取它，否则全局视图 <paramref name="print"/>）：对应原版
    /// <c>m_objects.front()-&gt;config()</c> 与 <c>m_print_regions.front()-&gt;config()</c>〔Lix
    /// `PrintApply.cpp`〕；表项取该物体第一个可打印零件、第一段、不含修饰体的组合，物体类键（<c>line_width</c>）同一物体各表项同值。</summary>
    public static ConfigView FirstObjectView(ConfigView print, IReadOnlyDictionary<int, ConfigView>? objectViews) =>
        objectViews is not null && objectViews.TryGetValue(0, out ConfigView? v) ? v : print;

    /// <summary>
    /// 裙边线宽〔Lix `Print.cpp` <c>skirt_flow</c>〕：首层线宽（全局 <paramref name="print"/>）值 &gt; 0 时取它，否则第一个物体（<paramref name="firstObject"/>）的
    /// <c>line_width</c>；不是百分数且 ≤ 0 取自动（内墙角色 1.125 × 喷嘴）。
    /// </summary>
    public static ConfigRead<long> SkirtNm(ConfigView print, ConfigView firstObject, int head)
    {
        (ConfigView v, string k) = SkirtSource(print, firstObject, head);
        return FromConfigWidth(v, k, LineWidthRole.Perimeter, head);
    }

    /// <summary><see cref="SkirtNm"/> 所取的视图与键；只读原文。</summary>
    public static (ConfigView View, string Key) SkirtSource(ConfigView print, ConfigView firstObject, int head) =>
        Set(print, InitialLayerKey, head) ? (print, InitialLayerKey) : (firstObject, LineWidthKey);

    /// <summary>brim 线宽〔Lix `Print.cpp` <c>brim_flow</c>〕：首层线宽（全局 <paramref name="print"/>）→ 第一个区域的内墙线宽 → 第一个物体的 <c>line_width</c>（各取值
    /// &gt; 0 的第一个，最后一个照取）；后两者同一视图 <paramref name="firstObject"/>。不是百分数且 ≤ 0 取自动（内墙角色 1.125 × 喷嘴）。</summary>
    public static ConfigRead<long> BrimNm(ConfigView print, ConfigView firstObject, int head)
    {
        (ConfigView v, string k) = BrimSource(print, firstObject, head);
        return FromConfigWidth(v, k, LineWidthRole.Perimeter, head);
    }

    /// <summary><see cref="BrimNm"/> 所取的视图与键；只读原文。</summary>
    public static (ConfigView View, string Key) BrimSource(ConfigView print, ConfigView firstObject, int head) =>
        Set(print, InitialLayerKey, head) ? (print, InitialLayerKey)
            : Set(firstObject, KeyOf(LineWidthRole.Perimeter), head) ? (firstObject, KeyOf(LineWidthRole.Perimeter)) : (firstObject, LineWidthKey);

    /// <summary>
    /// 原版 <c>Flow::new_from_config_width</c>：<paramref name="key"/> 的值不是百分数且 ≤ 0 时取 <paramref name="role"/> 的自动线宽，
    /// 否则按 <see cref="ConfigView.GetLengthOrPercentNm"/> 换算（百分数按该头喷嘴；<c>0%</c> 得 0）。
    /// </summary>
    public static ConfigRead<long> FromConfigWidth(ConfigView view, string key, LineWidthRole role, int head) =>
        IsAuto(view, key, head) ? AutoNm(view, role, head) : view.GetLengthOrPercentNm(key, head);

    /// <summary>键值不是百分数且 ≤ 0（原版取自动线宽）；只读原文。</summary>
    public static bool IsAuto(ConfigView view, string key, int head) => Raw(view, key, head) is { Percent: false, Number: <= 0 };

    /// <summary>自动线宽〔Lix `Flow.cpp` <c>auto_extrusion_width</c>〕：顶面、支撑 1 × 喷嘴，其余 1.125 × 喷嘴；单精度计算（<c>1.125f * (float)nozzle</c>），结果按
    /// nm 一次 HalfUp。</summary>
    public static ConfigRead<long> AutoNm(ConfigView view, LineWidthRole role, int head)
    {
        ConfigRead<ConfigNumberValue> n = view.GetLengthMm("nozzle_diameter", head);
        if (!n.IsOk)
        {
            return ConfigRead<long>.Of(n.Status);
        }

        return AutoOfNozzleMm(role, n.Value.Value) is long nm ? new ConfigRead<long>(ReadStatus.Ok, nm) : ConfigRead<long>.Of(ReadStatus.Unparsed);
    }

    /// <summary>自动线宽（nm），喷嘴直径给 mm（binary64）；越界时 null。文本读取的模块以喷嘴 nm ÷ 10⁶ 传入（≤ 6 位小数的直径与按文本解析的 binary64 相同）。</summary>
    public static long? AutoOfNozzleMm(LineWidthRole role, double nozzleMm)
    {
        float nozzle = (float)nozzleMm;
        float w = role is LineWidthRole.TopSolidInfill or LineWidthRole.Support ? nozzle : 1.125f * nozzle;
        ConversionResult nm = LengthConversion.FromMm(w);
        return nm.IsOk ? nm.Value : null;
    }

    /// <summary>键值 &gt; 0（原版 <c>width.value &gt; 0</c>），或原文读不出（取该键，由类型化读取报原状态，不静默回落）。</summary>
    private static bool Set(ConfigView view, string key, int head) => Raw(view, key, head) is not { } r || r.Number > 0;

    /// <summary>
    /// 键在 <paramref name="head"/> 的原文值（数，是否百分数）；读不出或不是数时 null（调用方不回落，由类型化读取报原状态）。
    /// 文本读取，声明为文本或类型化均可。
    /// </summary>
    public static RawWidth? Raw(ConfigView view, string key, int head)
    {
        ConfigRead<string> t = view.GetHeadElementText(key, head);
        return t.IsOk && SupportRuleEval.TryNumber(t.Value.Trim().Trim('"'), out double v, out bool p) ? new RawWidth(v, p) : null;
    }
}

/// <summary>线宽键的原文值：数与是否百分数（<c>0%</c> 为 0、百分数）。</summary>
internal readonly record struct RawWidth(double Number, bool Percent);
