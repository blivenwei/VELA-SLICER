using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// 作业的混色设置与行表，照原版 <c>Print::apply</c> 的读键与建表顺序〔Lix PrintApply.cpp〕：
/// 读键（缺键取原版缺省）并夹值，物理耗材颜色按 N 截补（缺补 <c>#26A69A</c>），再依次 <c>clear_custom_entries</c>、<c>auto_generate</c>、
/// <c>load_custom_entries</c>、<c>apply_gradient_settings</c>。<c>auto_generate</c> 的开关取宿主开关 <c>u1tco_auto_generate_gradients</c>。点彩两键已失效，不读。
/// </summary>
internal sealed class MixedFilamentSetup
{
    /// <summary>读的键（供调用阶段声明）。</summary>
    internal static readonly string[] Keys =
    [
        "mixed_filament_gradient_mode", "mixed_filament_height_lower_bound", "mixed_filament_height_upper_bound",
        "mixed_filament_advanced_dithering", "mixed_filament_surface_indentation", "mixed_filament_definitions", "filament_colour",
        "mixed_filament_region_collapse", MixedFilamentManager.AutoGenerateKey,
    ];

    private const string FallbackColour = "#26A69A";

    private MixedFilamentSetup(MixedFilamentManager manager, int numPhysical, float surfaceIndentation, bool regionCollapse)
    {
        Manager = manager;
        NumPhysical = numPhysical;
        RegionCollapse = regionCollapse;
        SurfaceIndentation = surfaceIndentation;
    }

    public MixedFilamentManager Manager { get; }

    /// <summary>物理耗材数 N。</summary>
    public int NumPhysical { get; }

    /// <summary><c>mixed_filament_surface_indentation</c>，夹到 ±2 mm。</summary>
    public float SurfaceIndentation { get; }

    /// <summary>
    /// <c>mixed_filament_region_collapse</c>（缺省 true〔Lix PrintConfig.cpp〕）：false 时涂色虚拟通道一律不按层收缩到物理耗材，
    /// 保留为虚拟号的涂色区域〔Lix PrintObjectSlice.cpp：<c>collapse_this_channel</c> 为假时取 <c>channel_id</c>〕。
    /// 只认 0 / false 为关；值读不出由 MixGuard 判不支持（<c>.setup</c>）。
    /// </summary>
    public bool RegionCollapse { get; }

    internal bool SameAs(MixedFilamentSetup other) =>
        NumPhysical == other.NumPhysical && SurfaceIndentation.Equals(other.SurfaceIndentation) && RegionCollapse == other.RegionCollapse && Manager.SameAs(other.Manager);

    /// <summary>总耗材数 = N + 启用的混色行数（虚拟号上限）。</summary>
    public int TotalFilaments => Manager.TotalFilaments(NumPhysical);

    /// <summary>
    /// 按 <paramref name="effective"/> 建表；<paramref name="numPhysical"/> 为物理耗材数（原版 <c>num_extruders</c>）。
    /// 某键有值但读不出时返回 null 并给出 <paramref name="badKey"/>（原版读不进配置即不切）。
    /// </summary>
    public static MixedFilamentSetup? FromConfig(EffectiveConfig effective, int numPhysical, out string? badKey)
    {
        ArgumentNullException.ThrowIfNull(effective);
        badKey = null;
        int gradientMode = 0;
        float lower = 0.04f;
        float upper = 0.16f;
        bool advanced = false;
        float indentation = 0f;
        string definitions = string.Empty;

        if (Element(effective, "mixed_filament_gradient_mode", ref badKey) is TypedElement gm)
        {
            gradientMode = gm.Kind == TypedKind.Bool ? (gm.IntegerValue != 0 ? 1 : 0) : (int)Number(gm);
        }

        if (Element(effective, "mixed_filament_height_lower_bound", ref badKey) is TypedElement lo)
        {
            lower = (float)Number(lo);
        }

        if (Element(effective, "mixed_filament_height_upper_bound", ref badKey) is TypedElement hi)
        {
            upper = (float)Number(hi);
        }

        if (Element(effective, "mixed_filament_advanced_dithering", ref badKey) is TypedElement ad)
        {
            advanced = ad.Kind == TypedKind.Bool ? ad.IntegerValue != 0 : Number(ad) != 0;
        }

        if (Element(effective, "mixed_filament_surface_indentation", ref badKey) is TypedElement si)
        {
            indentation = (float)Number(si);
        }

        if (badKey is not null)
        {
            return null;
        }

        if (effective.Get("mixed_filament_definitions") is { IsUnparsed: false, Count: > 0 } defs)
        {
            definitions = defs.Texts[0];
        }

        gradientMode = Math.Clamp(gradientMode, 0, 1);
        lower = Math.Max(0.01f, lower);
        upper = Math.Max(lower, upper);
        indentation = Math.Clamp(indentation, -2f, 2f);

        var colours = new List<string>(numPhysical);
        if (effective.Get("filament_colour") is { IsUnparsed: false } fc)
        {
            for (int i = 0; i < fc.Count && i < numPhysical; i++)
            {
                colours.Add(fc.Texts[i]);
            }
        }

        while (colours.Count < numPhysical)
        {
            colours.Add(FallbackColour);
        }

        var manager = new MixedFilamentManager();
        manager.ClearCustomEntries();
        manager.AutoGenerate(colours, AutoGenerateOn(effective));
        manager.LoadCustomEntries(definitions, colours);
        manager.ApplyGradientSettings(gradientMode, lower, upper, advanced);
        bool collapse = !(effective.Get("mixed_filament_region_collapse") is { IsUnparsed: false, Count: > 0 } rc
            && rc.Texts[0].Trim('"') is var t && (t == "0" || string.Equals(t, "false", StringComparison.OrdinalIgnoreCase)));
        return new MixedFilamentSetup(manager, numPhysical, indentation, collapse);
    }

    /// <summary>宿主开关 <c>u1tco_auto_generate_gradients</c>：只认 1 / true 为开，缺键或其他写法为关。</summary>
    public static bool AutoGenerateOn(EffectiveConfig effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        return effective.Get(MixedFilamentManager.AutoGenerateKey) is { IsUnparsed: false, Count: > 0 } v && MixedFilamentManager.AutoGenerateOn(v.Texts[0]);
    }

    /// <summary>Local-Z 计划读的键（供调用阶段声明）。</summary>
    internal static readonly string[] LocalZKeys =
    [
        "dithering_local_z_mode", "dithering_local_z_whole_objects", "dithering_local_z_infill", "dithering_local_z_direct_multicolor",
        "local_z_wipe_tower_purge_lines", "mixed_color_layer_height_a", "mixed_color_layer_height_b",
        "mixed_filament_height_lower_bound", "mixed_filament_height_upper_bound",
    ];

    /// <summary>
    /// 读 Local-Z 设置〔Lix PrintObjectSlice.cpp <c>bool_from_full_config</c> / <c>float_from_full_config</c>；缺省见 PrintConfig.cpp〕：
    /// 首选层高 a / b 为 0、四个开关为 false、塔小擦线数 3。高度上下界按配置的 double 原值读（缺省 0.04 / 0.16），夹值留给计划（同原版）。
    /// 开关接受 1 / 0 / true / false。某键有值但读不出时返回 null 并给出 <paramref name="badKey"/>。本函数不改 <see cref="FromConfig"/> 的行为，守卫暂不调用。
    /// </summary>
    public static MixedLocalZSettings? ReadLocalZ(EffectiveConfig effective, out string? badKey)
    {
        ArgumentNullException.ThrowIfNull(effective);
        badKey = null;
        bool mode = Flag(effective, "dithering_local_z_mode", false, ref badKey);
        bool wholeObjects = Flag(effective, "dithering_local_z_whole_objects", false, ref badKey);
        bool infill = Flag(effective, "dithering_local_z_infill", false, ref badKey);
        bool direct = Flag(effective, "dithering_local_z_direct_multicolor", false, ref badKey);
        float purgeLines = 3f;
        double lower = 0.04;
        double upper = 0.16;
        double preferredA = 0.0;
        double preferredB = 0.0;
        if (Element(effective, "local_z_wipe_tower_purge_lines", ref badKey) is TypedElement pl)
        {
            purgeLines = (float)Number(pl); // WipeTower2.cpp：float(config.local_z_wipe_tower_purge_lines)
        }

        if (Element(effective, "mixed_filament_height_lower_bound", ref badKey) is TypedElement lo)
        {
            lower = Number(lo);
        }

        if (Element(effective, "mixed_filament_height_upper_bound", ref badKey) is TypedElement hi)
        {
            upper = Number(hi);
        }

        if (Element(effective, "mixed_color_layer_height_a", ref badKey) is TypedElement ha)
        {
            preferredA = Number(ha);
        }

        if (Element(effective, "mixed_color_layer_height_b", ref badKey) is TypedElement hb)
        {
            preferredB = Number(hb);
        }

        return badKey is null ? new MixedLocalZSettings(mode, wholeObjects, infill, direct, purgeLines, lower, upper, preferredA, preferredB) : null;
    }

    /// <summary>开关键：缺键取 <paramref name="absent"/>；1 / true 为真，0 / false 为假；其余记下键名（同守卫的读法）。</summary>
    private static bool Flag(EffectiveConfig effective, string key, bool absent, ref string? badKey)
    {
        EffectiveValue? v = effective.Get(key);
        if (v is null || v.Count == 0)
        {
            if (effective.GetUnrecognizedText(key) is not null)
            {
                badKey ??= key;
            }

            return absent;
        }

        string t = v.IsUnparsed ? string.Empty : v.Texts[0].Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
        {
            t = t[1..^1].Trim();
        }

        if (t == "1" || string.Equals(t, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (t == "0" || string.Equals(t, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        badKey ??= key;
        return absent;
    }

    /// <summary>标量键的类型化值；缺键返回 null；读不出时记下键名并返回 null。</summary>
    private static TypedElement? Element(EffectiveConfig effective, string key, ref string? badKey)
    {
        if (effective.Get(key) is not EffectiveValue v || v.Count == 0 || v.HasMissingSlots)
        {
            return null;
        }

        if (v.IsUnparsed || v.Definition is not KeyDefinition def || !ConfigTypes.TryParseElement(def, v.Texts[0], false, out TypedElement e, out _))
        {
            badKey ??= key;
            return null;
        }

        return e;
    }

    private static double Number(TypedElement e) => e.Kind switch
    {
        TypedKind.Whole => e.IntegerValue,
        TypedKind.Bool => e.IntegerValue,
        _ => e.Number,
    };
}
