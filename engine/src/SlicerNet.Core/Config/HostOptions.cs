using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>
/// 宿主补登的原版选项：参照版本（Lix）没有、照另一原版定义补进选项表的键。
/// <see cref="LixDefaults"/> 与 <see cref="OptionSchema"/> 装表时把它们并进去，于是缺省预设、文档会话缺省集合、option-schema 导出都带这些键。
/// </summary>
internal static class HostOptions
{
    /// <summary>一个补登选项：缺省值表的一项与选项定义的文字、模式、可编辑范围、下限。</summary>
    internal sealed record Option(LixDefaults.Entry Entry, string Label, string FullLabel, string Tooltip, string Sidetext, string Category, string Mode,
        bool HeadEditable, bool ObjectEditable, bool PartEditable, double? Min);

    /// <summary>
    /// 完全悬空墙速度〔Bambu Studio <c>PrintConfig.cpp</c>：coFloats，可空，缺省 10，最小 0，advanced，Speed，"100%"，mm/s；
    /// <c>PrintRegionConfig</c> 成员；工艺预设键〕。每头一列，与 overhang_4_4_speed 同为工艺变体键。
    /// </summary>
    internal static readonly IReadOnlyList<Option> All =
    [
        new(new LixDefaults.Entry(GCode.BambuOverhangKeys.TotallySpeed, "coFloats", "10", InFullPrintConfig: true, EnumValues: null, PresetTypes: ["print"], ProjectOption: false,
                new LixDefaults.LoadSets("print", false, false, false, false), ScalarWhenUniform: false, Nullable: true),
            "100%", "100%", "Speed of 100% overhang wall which has 0 overlap with the lower layer.", "mm/s", "Speed", "advanced",
            HeadEditable: true, ObjectEditable: true, PartEditable: true, Min: 0),

        // Z 向冲击强度〔Bambu Studio PrintConfig.cpp：coFloats，develop，无提示；耗材预设键〕：只有 Bambu 版有机树读它定双圈墙门槛。
        // 缺省取 10 而非定义的 0：Bambu 全部耗材都从 fdm_filament_common.json 继承 10，0 在 Bambu 里不会出现；
        // U1 预设由 scripts/patch-u1-impact-strength.py 补实值，没写此键的耗材仍按 10。
        new(new LixDefaults.Entry("impact_strength_z", "coFloats", "10", InFullPrintConfig: true, EnumValues: null, PresetTypes: ["filament"], ProjectOption: false,
                new LixDefaults.LoadSets(string.Empty, false, false, false, false), ScalarWhenUniform: false, Nullable: false),
            "Impact Strength Z", "Impact Strength Z", string.Empty, string.Empty, string.Empty, "develop",
            HeadEditable: false, ObjectEditable: false, PartEditable: false, Min: null),

        // ---- Snapmaker Orca 2.4.2 新增的打印参数（D-CFG-015）：定义照 v2.4.2 PrintConfig.cpp，文字照原文（翻译由 .mo / 补充文件给）。----

        // 参与冷却降速的悬垂门槛〔2.4.2 PrintConfig.cpp 1080–1100：coEnums，缺省 Overhang_threshold_participating_cooling_bridge（写作 "95%"），advanced；
        // 耗材预设键（Preset.cpp 1012）；GCode.cpp 8357–8374 读〕。Bambu Studio 同名同义。界面取值表原文写 "100%"，存盘与读入的写法是 "95%"，两者都认。
        new(new LixDefaults.Entry(OverhangCoolingThreshold.Key, "coEnums", "95%", InFullPrintConfig: true, EnumValues: ["0%", "10%", "25%", "50%", "75%", "95%"], PresetTypes: ["filament"],
                ProjectOption: false, new LixDefaults.LoadSets(string.Empty, false, false, false, false), ScalarWhenUniform: false, Nullable: false),
            "Overhang threshold for participating cooling", "Overhang threshold for participating cooling",
            "Decide which overhang part join the cooling function to slow down the speed. Expressed as percentage which indicates how much width of the line is without support from the lower layer. 100% means forcing cooling for all outer wall no matter how much overhang degree.",
            string.Empty, string.Empty, "advanced", HeadEditable: false, ObjectEditable: false, PartEditable: false, Min: null),

        // 冷却降速方式〔2.4.2 PrintConfig.cpp 1556–1570：coEnums uniform_cooling / consistent_surface，缺省 uniform_cooling，develop；耗材预设键（Preset.cpp 1011）〕。
        new(new LixDefaults.Entry("cooling_slowdown_logic", "coEnums", "uniform_cooling", InFullPrintConfig: true, EnumValues: ["uniform_cooling", "consistent_surface"], PresetTypes: ["filament"],
                ProjectOption: false, new LixDefaults.LoadSets(string.Empty, false, false, false, false), ScalarWhenUniform: false, Nullable: false),
            "Cooling slowdown logic", "Cooling slowdown logic",
            "Determines how the printer slows down when minimum layer time isn't reached.\n\n'Uniform cooling' slows down all print features equally (current default behavior).\n\n'Consistent surface' prioritizes slowing infill and internal perimeters first, preserving external perimeter speed for better surface finish on glossy filaments. This helps reduce VFA (Vertical Fine Artifacts) and maintains consistent surface shine.",
            string.Empty, string.Empty, "develop", HeadEditable: false, ObjectEditable: false, PartEditable: false, Min: null),

        // 外墙速度恢复距离〔2.4.2 PrintConfig.cpp 1572–1581：coFloats，缺省 10，0–50 mm，develop；耗材预设键〕。
        new(new LixDefaults.Entry("cooling_perimeter_transition_distance", "coFloats", "10", InFullPrintConfig: true, EnumValues: null, PresetTypes: ["filament"],
                ProjectOption: false, new LixDefaults.LoadSets(string.Empty, false, false, false, false), ScalarWhenUniform: false, Nullable: false),
            "Perimeter transition distance", "Perimeter transition distance",
            "Distance in millimeters before the end of slowed perimeters where the original print speed is gradually restored. This prevents visible speed transitions at the end of perimeters.\n\nOnly applies when 'Consistent surface' cooling logic is selected.",
            "mm", string.Empty, "develop", HeadEditable: false, ObjectEditable: false, PartEditable: false, Min: 0),

        // 短空驶加速度〔2.4.2 PrintConfig.cpp 2785–2796：coFloats，缺省 250，develop；工艺变体键（process_flow_variant_options 7626）〕。只读入保存（D-CFG-015 2.3）。
        new(new LixDefaults.Entry("travel_short_distance_acceleration", "coFloats", "250", InFullPrintConfig: true, EnumValues: null, PresetTypes: ["print"], ProjectOption: false,
                new LixDefaults.LoadSets("print", false, false, false, false), ScalarWhenUniform: false, Nullable: true),
            "Short travel", "Short travel",
            "Acceleration used for short travel moves near external perimeters. Short travels are moves shorter than the 'Retraction minimum travel' distance.\n\nLower values (e.g., 250-500 mm/s²) reduce ringing artifacts on sharp corners without significantly impacting print time.\n\nSet to 0 to disable (uses normal travel acceleration).",
            "mm/s²", string.Empty, "develop", HeadEditable: false, ObjectEditable: false, PartEditable: false, Min: 0),

        // 实心填充锚入宽度〔2.4.2 PrintConfig.cpp 3600–3610：coFloatOrPercent，缺省 0，advanced，Strength；工艺预设键（Preset.cpp 959）〕。只读入保存（D-CFG-015 2.3）。
        new(new LixDefaults.Entry("external_infill_margin", "coFloatOrPercent", "0", InFullPrintConfig: true, EnumValues: null, PresetTypes: ["print"], ProjectOption: false,
                new LixDefaults.LoadSets(string.Empty, false, false, false, false), ScalarWhenUniform: false, Nullable: false),
            "Anchor solid infill by X mm", "Anchor solid infill by X mm",
            "This parameter grows the top/bottom/solid layers by the specified mm to anchor them into the sparse infill and support the perimeters above. Can be a % of the width of the perimeters.",
            "mm or %", "Strength", "advanced", HeadEditable: false, ObjectEditable: false, PartEditable: false, Min: 0),

        // 按每层面积切重叠〔2.4.2 PrintConfig.cpp 5428–5435：coBool，缺省 0，develop，Other；PrintConfig 成员，不在预设键表，只随工程保存；PrintObjectSlice.cpp 432–478 读〕。
        new(new LixDefaults.Entry(OverlapAreaCarving.Key, "coBool", "0", InFullPrintConfig: true, EnumValues: null, PresetTypes: [], ProjectOption: true,
                new LixDefaults.LoadSets(string.Empty, false, false, false, false), ScalarWhenUniform: false, Nullable: false),
            "Carve overlaps by per-layer slice area", "Carve overlaps by per-layer slice area",
            "When enabled, overlaps between multi-extruder parts are carved with the new algorithm: on each layer, the part with the smaller slice area owns the overlap, keeping small details intact inside larger bodies. Developer option.",
            string.Empty, "Other", "develop", HeadEditable: false, ObjectEditable: false, PartEditable: false, Min: null),
    ];
}
