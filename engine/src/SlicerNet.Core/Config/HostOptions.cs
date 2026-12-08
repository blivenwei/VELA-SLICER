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
    ];
}
