using System;
using System.Globalization;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Slicing;

/// <summary>P3 读取的配置值。全部字段必填、没有缺省值：只能由 <see cref="FromView"/> 从 P3 声明键的 <see cref="ConfigView"/> 填写，或由测试显式给出。</summary>
public sealed record SliceParameters
{
    /// <summary>`slicing_mode`。</summary>
    public required SlicingMode Mode { get; init; }

    /// <summary>`slice_closing_radius`，nm。</summary>
    public required long ClosingRadiusNm { get; init; }

    /// <summary>`initial_layer_print_height`，nm。</summary>
    public required long FirstLayerNm { get; init; }

    /// <summary>`layer_height`，nm。</summary>
    public required long LayerNm { get; init; }

    /// <summary>截面简化容差，nm：`resolution` &gt; 0.001 mm 时为固定 2 500 nm（0.0025 mm），否则 0（不简化）〔照 Lix PrintObjectSlice.cpp〕。测试不给时为 0。</summary>
    public long SimplifyNm { get; init; }

    /// <summary>`spiral_mode`：阈值层以上的可打印零件按 <see cref="SlicingMode.PositiveLargestContour"/> 切。</summary>
    public bool Spiral { get; init; }

    /// <summary>`bottom_shell_layers`（螺旋阈值层的起点）。</summary>
    public int SpiralBottomLayers { get; init; }

    /// <summary>`bottom_shell_thickness`，nm（螺旋阈值层：切片高度低于它时继续往上推）。</summary>
    public long SpiralBottomThicknessNm { get; init; }

    /// <summary>在 P3 阶段体入口从视图读取。键缺失、为 nil 或不可解析时**不取 0**：以"不支持"结束，原因码 <see cref="SliceErrorCode.ConfigMissing"/>，消息带键名。</summary>
    public static SliceParameters FromView(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new SliceParameters
        {
            Mode = ModeOf(view),
            ClosingRadiusNm = Require(view.GetLengthNm("slice_closing_radius"), "slice_closing_radius"),
            FirstLayerNm = Require(view.GetLengthNm("initial_layer_print_height"), "initial_layer_print_height"),
            LayerNm = Require(view.GetLengthNm("layer_height"), "layer_height"),
            SimplifyNm = Require(view.GetLengthMm("resolution"), "resolution").Value > ResolutionFloorMm ? SectionSimplifyNm : 0,
            Spiral = view.GetText("spiral_mode") is { IsOk: true } sm && sm.Value.Trim() is "1" or "true",
            SpiralBottomLayers = view.GetText("spiral_mode") is { IsOk: true } sm2 && sm2.Value.Trim() is "1" or "true" ? (int)Require(view.GetInt("bottom_shell_layers"), "bottom_shell_layers") : 0,
            SpiralBottomThicknessNm = view.GetText("spiral_mode") is { IsOk: true } sm3 && sm3.Value.Trim() is "1" or "true" ? Require(view.GetLengthNm("bottom_shell_thickness"), "bottom_shell_thickness") : 0,
        };
    }

    /// <summary>物体的切片参数：只换 <c>slicing_mode</c> 与 <c>slice_closing_radius</c> 两个物体类键，从该物体所在区域表项的 P3 视图读；层高不在此换〔照 Lix
    /// PrintObject.cpp，切片按物体配置〕。</summary>
    internal SliceParameters WithObjectFrom(ConfigView objectView)
    {
        ArgumentNullException.ThrowIfNull(objectView);
        return this with
        {
            Mode = ModeOf(objectView),
            ClosingRadiusNm = Require(objectView.GetLengthNm("slice_closing_radius"), "slice_closing_radius"),
        };
    }

    /// <summary>原版截面简化的固定容差 0.0025 mm 与开关下限 0.001 mm（`resolution` 的 mm 值 ≤ 下限时不简化，按换算前的 binary64 比较）。</summary>
    internal const long SectionSimplifyNm = 2_500;
    internal const double ResolutionFloorMm = 0.001;

    private static SlicingMode ModeOf(ConfigView view)
    {
        string mode = Require(view.GetEnum("slicing_mode"), "slicing_mode");
        return mode switch
        {
            "regular" => SlicingMode.Regular,
            "even_odd" => SlicingMode.EvenOdd,
            "close_holes" => SlicingMode.CloseHoles,
            _ => throw SlicingException.Of("E-SLC-CONFIG-MISSING.slicing_mode", ("mode", mode)),
        };
    }

    internal static T Require<T>(ConfigRead<T> read, string key) =>
        read.IsOk ? read.Value : throw SlicingException.Of("E-SLC-CONFIG-MISSING.status", ("key", key), ("status", read.Status.ToString()));
}

/// <summary>P4 读取的配置值（尺寸补偿）。全部字段必填、没有缺省值；只能由 <see cref="FromView"/> 从 P4 声明键（按区域的）视图填写，或由测试显式给出。</summary>
public sealed record RegionParameters
{
    /// <summary>`elefant_foot_compensation` e，nm。</summary>
    public required long ElephantFootNm { get; init; }

    /// <summary>`elefant_foot_compensation_layers` N（0 按 1）。</summary>
    public required int ElephantFootLayers { get; init; }

    /// <summary>`xy_contour_compensation` a，nm。</summary>
    public required long XyContourNm { get; init; }

    /// <summary>`xy_hole_compensation` h，nm。</summary>
    public required long XyHoleNm { get; init; }

    /// <summary>`initial_layer_line_width` 按区域组物理头解析，nm（象脚 w_min）；0 表示未给出（测试），此时 w_min = 0。</summary>
    public long FirstLayerOuterWidthNm { get; init; }

    /// <summary>`outer_wall_line_width` 按区域组物理头解析，nm（象脚 w_min，N &gt; 1 时第 1 层起）；0 表示未给出。</summary>
    public long OuterWallWidthNm { get; init; }

    /// <summary><c>inner_wall_line_width</c> 按区域组物理头解析，nm（表面浮雕夺取的壳厚）；0 表示未给出。</summary>
    public long InnerWallWidthNm { get; init; }

    /// <summary>首层的内墙线宽（<c>initial_layer_line_width</c>，按区域组物理头解析），nm；0 表示未给出。</summary>
    public long FirstLayerInnerWidthNm { get; init; }

    /// <summary><c>wall_loops</c>（表面浮雕壳厚）；未读（测试）为 0。</summary>
    public int WallLoops { get; init; }

    public bool ConicalOverhang { get; init; }

    /// <summary><c>make_overhang_printable_angle</c>（度，物体类）。</summary>
    public double ConicalAngleDeg { get; init; } = 55;

    /// <summary><c>make_overhang_printable_hole_size</c>（mm²，物体类）。</summary>
    public double ConicalHoleMm2 { get; init; }

    /// <summary>锥体距离用的 <c>layer_height</c>（nm，物体的配置值，不取各层实际层厚）。</summary>
    public long ConicalLayerHeightNm { get; init; }

    /// <summary><c>interface_shells</c>（物体类键）：开启的物体在正式 P4 也给出墙组成员单独补偿后的截面（<see cref="FillPart.MemberCompensated"/> / <see
    /// cref="FillPart.MemberXyCompensated"/>），供逐打印区域判顶底壳。</summary>
    public bool InterfaceShells { get; init; }

    /// <summary>在 P4 阶段体入口从视图读取；缺失同 <see cref="SliceParameters.FromView"/>，不取 0。</summary>
    public static RegionParameters FromView(ConfigView view) => FromView(view, -1);

    /// <summary>同上；<paramref name="head"/> ≥ 0 时另读象脚 w_min 用的两种外墙线宽（百分比按该头的 <c>nozzle_diameter</c>）。</summary>
    public static RegionParameters FromView(ConfigView view, int head)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new RegionParameters
        {
            // 区域外墙流量的线宽：首层线宽值 > 0 才覆盖首层，外墙 0 → line_width → 自动 1.125 × 喷嘴。
            FirstLayerOuterWidthNm = head < 0 ? 0 : SliceParameters.Require(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.ExternalPerimeter, head, true), "initial_layer_line_width"),
            OuterWallWidthNm = head < 0 ? 0 : SliceParameters.Require(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.ExternalPerimeter, head, false), "outer_wall_line_width"),
            InnerWallWidthNm = head < 0 ? 0 : SliceParameters.Require(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.Perimeter, head, false), "inner_wall_line_width"),
            FirstLayerInnerWidthNm = head < 0 ? 0 : SliceParameters.Require(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.Perimeter, head, true), "initial_layer_line_width"),
            WallLoops = head < 0 ? 0 : SliceParameters.Require(view.GetInt("wall_loops"), "wall_loops"),
            ElephantFootNm = SliceParameters.Require(view.GetLengthNm("elefant_foot_compensation"), "elefant_foot_compensation"),
            ElephantFootLayers = SliceParameters.Require(view.GetInt("elefant_foot_compensation_layers"), "elefant_foot_compensation_layers"),
            XyContourNm = SliceParameters.Require(view.GetLengthNm("xy_contour_compensation"), "xy_contour_compensation"),
            XyHoleNm = SliceParameters.Require(view.GetLengthNm("xy_hole_compensation"), "xy_hole_compensation"),
            InterfaceShells = Infill.InfillConfig.ReadBool(view, Infill.InfillConfig.InterfaceShellsKey, false),
        }.WithConicalFrom(view);
    }

    /// <summary>组合物体按打印区域做锥体时：区域组本身的开关可能关着、某表项开着，仍需物体类的角度、孔面积与层高；开关值保持 <paramref name="p"/> 的。</summary>
    internal static RegionParameters WithConicalKeys(RegionParameters p, ConfigView view) => p.ConicalOverhang ? p : p with
    {
        ConicalAngleDeg = SliceParameters.Require(view.GetNumber("make_overhang_printable_angle"), "make_overhang_printable_angle").Value,
        ConicalHoleMm2 = SliceParameters.Require(view.GetNumber("make_overhang_printable_hole_size"), "make_overhang_printable_hole_size").Value,
        ConicalLayerHeightNm = SliceParameters.Require(view.GetLengthNm("layer_height"), "layer_height"),
    };

    /// <summary>只含悬垂可打印化三键与 <c>layer_height</c> 的参数（补偿各项为 0）：多头独立层高时 P3 规划在细层上做锥体。</summary>
    internal static RegionParameters ConeOnlyFrom(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new RegionParameters { ElephantFootNm = 0, ElephantFootLayers = 1, XyContourNm = 0, XyHoleNm = 0 }.WithConicalFrom(view);
    }

    /// <summary>只换悬垂可打印化开关（区域类键，按区域所在表项读）；角度、孔面积与层高是物体类，开关打开时从同一视图读。</summary>
    internal RegionParameters WithConicalSwitchFrom(ConfigView view) => WithConicalFrom(view);

    /// <summary>悬垂可打印化三键与 <c>layer_height</c>；开关关着时不读其余三键。</summary>
    private RegionParameters WithConicalFrom(ConfigView view)
    {
        bool on = SliceParameters.Require(view.GetBool("make_overhang_printable"), "make_overhang_printable");
        return !on ? this with { ConicalOverhang = false } : this with
        {
            ConicalOverhang = true,
            ConicalAngleDeg = SliceParameters.Require(view.GetNumber("make_overhang_printable_angle"), "make_overhang_printable_angle").Value,
            ConicalHoleMm2 = SliceParameters.Require(view.GetNumber("make_overhang_printable_hole_size"), "make_overhang_printable_hole_size").Value,
            ConicalLayerHeightNm = SliceParameters.Require(view.GetLengthNm("layer_height"), "layer_height"),
        };
    }

    /// <summary>物体的尺寸补偿：只换象脚与 XY 补偿四个物体类键，从该物体所在区域表项的 P4 视图读；线宽仍按 <see cref="FromView(ConfigView, int)"/> 的视图〔照 Lix PrintObject.cpp〕。</summary>
    internal RegionParameters WithCompensationFrom(ConfigView objectView)
    {
        ArgumentNullException.ThrowIfNull(objectView);
        return (this with
        {
            ElephantFootNm = SliceParameters.Require(objectView.GetLengthNm("elefant_foot_compensation"), "elefant_foot_compensation"),
            ElephantFootLayers = SliceParameters.Require(objectView.GetInt("elefant_foot_compensation_layers"), "elefant_foot_compensation_layers"),
            XyContourNm = SliceParameters.Require(objectView.GetLengthNm("xy_contour_compensation"), "xy_contour_compensation"),
            XyHoleNm = SliceParameters.Require(objectView.GetLengthNm("xy_hole_compensation"), "xy_hole_compensation"),
            InterfaceShells = Infill.InfillConfig.ReadBool(objectView, Infill.InfillConfig.InterfaceShellsKey, false),
        }).WithConicalFrom(objectView); // 悬垂可打印化与物体层高同按物体所在表项
    }
}

/// <summary>涂色分割读取的配置值。只在物体带涂色、耗材数 &gt; 1 时由 <see cref="FromView"/> 读取，其余物体不读这些键。</summary>
internal sealed record PaintParameters
{
    /// <summary><c>mmu_segmented_region_max_width</c>，nm。</summary>
    public required long MaxWidthNm { get; init; }

    public required long InterlockingDepthNm { get; init; }

    /// <summary><c>top_color_penetration_layers</c>（原值，未钳）。</summary>
    public required int TopPenetration { get; init; }

    /// <summary><c>bottom_color_penetration_layers</c>（原值，未钳）。</summary>
    public required int BottomPenetration { get; init; }

    /// <summary><c>outer_wall_line_width</c> 按外墙耗材的头解析（0 → <c>line_width</c> → 自动），nm。</summary>
    public required long OuterWallWidthNm { get; init; }

    /// <summary>外墙耗材的头的 <c>gap_infill_speed</c> &gt; 0。</summary>
    public required bool GapFill { get; init; }

    /// <summary><paramref name="head"/> 为区域外墙耗材所在的物理头〔照 Lix MultiMaterialSegmentation.cpp layer_color_stat〕。</summary>
    public static PaintParameters FromView(ConfigView view, int head)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new PaintParameters
        {
            MaxWidthNm = SliceParameters.Require(view.GetLengthNm("mmu_segmented_region_max_width"), "mmu_segmented_region_max_width"),
            InterlockingDepthNm = SliceParameters.Require(view.GetLengthNm("mmu_segmented_region_interlocking_depth"), "mmu_segmented_region_interlocking_depth"),
            TopPenetration = SliceParameters.Require(view.GetInt("top_color_penetration_layers"), "top_color_penetration_layers"),
            BottomPenetration = SliceParameters.Require(view.GetInt("bottom_color_penetration_layers"), "bottom_color_penetration_layers"),
            OuterWallWidthNm = SliceParameters.Require(Config.LineWidthResolver.RegionNm(view, Config.LineWidthRole.ExternalPerimeter, head, false), "outer_wall_line_width"), // 〔照 Lix MultiMaterialSegmentation.cpp〕外墙 0 → line_width → 自动
            GapFill = SliceParameters.Require(view.GetNumber("gap_infill_speed", head), "gap_infill_speed").Value > 0,
        };
    }
}
