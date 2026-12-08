using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls;

/// <summary><c>seam_position</c> 的取值〔Lix `PrintConfig.hpp` SeamPosition：nearest / aligned / aligned_back / back / random〕。</summary>
public enum SeamMode : byte
{
    Aligned = 0,
    Nearest = 1,
    AlignedBack = 2,
    Back = 3,
    Random = 4,
}

/// <summary>墙组内的打印次序〔Lix `PerimeterGenerator.cpp`〕：本层生效的取值，首层与裙边的特例已在读键时解出。</summary>
public enum WallSequenceMode : byte
{
    /// <summary>内墙先、外墙后（<c>inner wall/outer wall</c>，U1 缺省）：k = N, N − 1, …, 1。</summary>
    InnerOuter = 0,

    /// <summary>外墙先（<c>outer wall/inner wall</c>；或首层外侧裙边）：k = 1, 2, …, N。</summary>
    OuterInner = 1,

    /// <summary>内—外—内（<c>inner-outer-inner wall</c>，首层以上）：N ≥ 3 时 k = N, …, 3，再 1，再 2；N ≤ 2 时同外墙先。</summary>
    InnerOuterInner = 2,
}

/// <summary>墙与填充的打印次序设置（P5 读出，P7 排序用）。</summary>
/// <param name="InfillFirst"><c>is_infill_first</c>：本区域的岛先打填充、后打墙（首层不施加，由 P7 按首层判断）。</param>
public readonly record struct WallOrder(WallSequenceMode Sequence, bool InfillFirst);

/// <summary>一个区域的墙线参数。全部长度为整数 nm。</summary>
/// <param name="Loops">本层生效圈数 N：<c>wall_loops</c>，交替额外墙的奇数层再加 1；首层 / 顶面单墙在此之后施加。</param>
/// <param name="OuterWidthNm">w₁（首层为 <c>initial_layer_line_width</c>）。</param>
/// <param name="InnerWidthNm">w_i（同上）。</param>
/// <param name="LayerHeightNm">h = Layer.TopNm − Layer.BottomNm。</param>
/// <param name="ResolutionNm">简化容差，0 表示不简化。</param>
/// <param name="DetectOverhang">悬垂检测（首层恒为 false，由调用方或 <see cref="WallConfig"/> 保证）。</param>
public readonly record struct WallParameters(
    int Loops,
    long OuterWidthNm,
    long InnerWidthNm,
    long LayerHeightNm,
    long ResolutionNm,
    long SeamGapNm,
    bool OnlyOneWallTop,
    bool DetectOverhang,
    RunMode Mode)
{
    /// <summary><c>seam_position</c>（S-WAL-000 3.8）。</summary>
    public SeamMode Seam { get; init; }

    /// <summary>原版物体坐标系原点在本引擎坐标中的位置（<see cref="Slicing.SlicePlan.ObjectFrameOrigin"/>）：Arachne 与中轴线的线段 Voronoi
    /// 在该坐标系里构造与检出（原版各层多边形在物体坐标系）；缺省 0 为本引擎坐标。</summary>
    public Geo.Point2 FrameOrigin { get; init; }

    /// <summary><c>detect_thin_wall</c>：classic 墙首圈改用 offset2，被去掉的窄带取中轴按外墙变宽出线。arachne 不读。</summary>
    public bool DetectThinWall { get; init; }

    /// <summary>螺旋花瓶层：恒用经典墙，F₁ 多块时只留面积最大的一块，不出悬垂额外外墙。</summary>
    public bool Spiral { get; init; }

    /// <summary>螺旋花瓶模式（全局 <c>spiral_mode</c>，不论本层是否为螺旋层）：原版此时全部层的墙环都不用接缝放置，从当前位置的最近点切开〔Lix `GCode.cpp`〕；Arachne 墙不用。</summary>
    public bool SpiralMode { get; init; }

    /// <summary><c>interface_shells</c>（物体类键）：顶面单墙判上层时取本区域（墙组取领头区域）的上层同区域截面，不取上层 lslices，不看 <c>spiral_mode</c>〔2.5.2
    /// `PerimeterGenerator.cpp`〕。</summary>
    public bool InterfaceShells { get; init; }

    /// <summary>小周长墙环的长度上限 2π·<c>small_perimeter_threshold</c>（nm），0 为不起作用；阈值取外墙头的元素，给外墙角色的墙环。</summary>
    public double SmallPerimeterLengthNm { get; init; }

    /// <summary>同上，阈值取内墙头的元素，给内墙角色的墙环。</summary>
    public double SmallPerimeterInnerLengthNm { get; init; }

    public WallOrder Order { get; init; }

    /// <summary><c>precise_outer_wall</c> 生效：开且 <c>wall_sequence</c> 为 <c>inner wall/outer wall</c>（看设置值，首层外侧裙边改外墙先时仍生效）；第 2 圈起的中心距见
    /// <see cref="WallSpacing.CenterDistanceNm"/>。</summary>
    public bool PreciseOuterWall { get; init; }

    /// <summary><c>only_one_wall_first_layer</c> 生效：首层、开且 <c>bottom_shell_layers</c> &gt; 0〔Lix `PerimeterGenerator.cpp`〕。</summary>
    public bool OneWallFirstLayer { get; init; }

    /// <summary><c>wall_direction</c> = <c>cw</c>：轮廓型环顺时针、孔型环逆时针。</summary>
    public bool Clockwise { get; init; }

    public bool StaggeredInnerSeams { get; init; }

    /// <summary><c>wipe_before_external_loop</c>：外墙环先在接缝内侧恢复回抽，再不挤出地走到接缝。</summary>
    public bool WipeBeforeExternalLoop { get; init; }

    /// <summary><c>wipe_inward</c>：外墙环打完后的擦嘴改走向已写出的内墙。</summary>
    public bool WipeInward { get; init; }

    /// <summary>斜接缝；<c>seam_slope_type</c> = none 时为 null。</summary>
    public ScarfSettings? Scarf { get; init; }

    /// <summary>出墙头的喷嘴直径 n（nm），Overhang wall 界线 U⁻ ⊕ n/2 用；0 表示未读（不切分）。</summary>
    public long NozzleNm { get; init; }

    /// <summary>层号 k（区域组内从 0 起）；物体首层等判定用。奇偶判定用 <see cref="LayerId"/>。</summary>
    public int LayerIndex { get; init; }

    /// <summary>物体的筏层数 <c>raft_layers</c>（无筏为 0）：原版层号 <c>layer_id</c> 从它起编。</summary>
    public int RaftLayers { get; init; }

    /// <summary>原版层号 <c>layer_id</c> = 物体层号 + 筏层数（多头按区域合层时物体层号取细网格层号 <see
    /// cref="Slicing.RegionDescriptor.FineLayerIndex"/>，未给出时为组层号）：交替额外墙与悬垂反向都按它的奇偶判〔v2.5.2〕。</summary>
    public int LayerId
    {
        get => layerId ?? (LayerIndex + RaftLayers);
        init => layerId = value;
    }

    private readonly int? layerId;

    private readonly int? wallLoopsSetting;

    /// <summary><c>unsupported_wall_last</c>：P5 给墙实体标悬空环与分组。</summary>
    public bool UnsupportedLast { get; init; }

    /// <summary>生墙批次（悬空墙最后打印的分组）：主算 0，分割墙粗段算 1。</summary>
    public int DeferBatch { get; init; }

    /// <summary><c>wall_loops</c> 原值（不含交替额外墙）：悬垂额外外墙的开关与圈数照原版读原值。未给出时同 <see cref="Loops"/>。</summary>
    public int WallLoopsSetting
    {
        get => wallLoopsSetting ?? Loops;
        init => wallLoopsSetting = value;
    }

    /// <summary>打印首层（组层 0 且层底为 0）；有筏时物体首层不是。</summary>
    public bool PrintFirstLayer { get; init; }

    public bool OverhangReverse { get; init; }

    /// <summary><c>overhang_reverse_internal_only</c>：只反向不含外墙的环。</summary>
    public bool ReverseInternalOnly { get; init; }

    /// <summary><c>overhang_reverse_threshold</c> 为百分比时的百分数（相对该环线宽）；为 mm 时为 null。</summary>
    public double? ReverseThresholdPercent { get; init; }

    /// <summary><c>overhang_reverse_threshold</c> 为长度时的 nm。</summary>
    public long ReverseThresholdNm { get; init; }

    /// <summary>墙间间隙填充：出外墙的头 <c>gap_infill_speed</c> &gt; 0〔Lix `PerimeterGenerator.cpp`〕。</summary>
    public bool GapFillEnabled { get; init; }

    /// <summary>最后一圈之后再找一次间隙：<c>sparse_infill_density</c> ≠ 0〔Lix `PerimeterGenerator.cpp`〕。</summary>
    public bool GapExtraPass { get; init; }

    /// <summary><c>filter_out_gap_fill</c>（nm）：更短的间隙线不出；0 不滤。</summary>
    public double GapFilterNm { get; init; }

    /// <summary>间隙区的简化容差（nm）：<c>resolution</c>，开 <c>enable_arc_fitting</c> 时取 0.2 倍〔Lix `PerimeterGenerator.cpp`〕。</summary>
    public double GapSimplifyNm { get; init; }

    /// <summary>圆弧拟合：<c>enable_arc_fitting</c> 开且 <c>spiral_mode</c> 关：出线后的路径简化改为拟合并简化，区域先简化取 0.2·resolution（<see
    /// cref="SurfaceResolutionNm"/>）。</summary>
    public bool ArcFitting { get; init; }

    /// <summary><c>enable_arc_fitting</c> 原值（不看 <c>spiral_mode</c>），只用于 <see cref="SurfaceResolutionNm"/>。</summary>
    public bool ArcFittingKey { get; init; }

    /// <summary>区域先简化的容差（nm）：<see cref="ArcFittingKey"/> 时为 0.2·<see cref="ResolutionNm"/>，否则 <see cref="ResolutionNm"/>（开
    /// enable_arc_fitting 且本层无外轮廓绒毛时 0.2 倍，不看 spiral_mode）。</summary>
    public long SurfaceResolutionNm => ArcFittingKey && ResolutionNm > 0 && Fuzzy is not { HasFuzzySkin: true } ? (long)(0.2 * ResolutionNm) : ResolutionNm;

    public CounterboreMode Counterbore { get; init; }

    /// <summary>沉孔桥检测器的给定方向（弧度）：固定桥角时为 <c>bridge_angle</c>，自动与相对时为 0（自动检测）〔Lix `PerimeterGenerator.cpp`〕。</summary>
    public double CounterboreAngleRad { get; init; }

    /// <summary><c>extra_perimeters_on_overhangs</c>：悬空区另出逐圈 Overhang wall；只在 <see cref="DetectOverhang"/> 时生效。</summary>
    public bool ExtraOverhangPerimeters { get; init; }

    /// <summary>悬垂额外外墙的线距（nm，原版 <c>ext_overhang_flow.scaled_spacing()</c>，向零截断）；未开时为 0。</summary>
    public long OverhangSpacingNm { get; init; }

    /// <summary>悬垂额外外墙的线宽（nm，原版 <c>ext_overhang_flow.scaled_width()</c>，向零截断）；未开时为 0。</summary>
    public long OverhangWidthNm { get; init; }

    /// <summary>悬垂额外外墙所用填充区的参数（与 P6 同一公式）：稀疏 / 内部实心线宽与 N = 1、N ≥ 2 的重叠量 o（nm）。只在 <see cref="ExtraOverhangPerimeters"/> 时读，否则为 0。</summary>
    public long FillSparseWidthNm { get; init; }

    /// <inheritdoc cref="FillSparseWidthNm"/>
    public long FillSolidWidthNm { get; init; }

    /// <inheritdoc cref="FillSparseWidthNm"/>
    public long FillOverlapOneWallNm { get; init; }

    /// <inheritdoc cref="FillSparseWidthNm"/>
    public long FillOverlapNm { get; init; }

    /// <summary>顶面填充区的外扩量 o_top = <c>top_bottom_infill_wall_overlap</c> × (s_in/2 + s_sol/2)（首层为 0）。只在 <see
    /// cref="ExtraOverhangPerimeters"/> 时读（P5 按 P6 同一口径求悬垂额外外墙所用的填充区），否则为 0。</summary>
    public long FillTopOverlapNm { get; init; }

    /// <summary><c>top_shell_layers</c>（&gt; 0 才施加顶面单墙）。由 <see cref="WallConfig.Read"/> 读出；直接构造（单元测试）时缺省 1，即只看 <see
    /// cref="OnlyOneWallTop"/>。</summary>
    public int TopShellLayers { get; init; } = 1;

    /// <summary>顶面拆分的 <c>min_width_top_surface</c> 绝对值（nm；百分比按内墙线宽 w_i 换算，记号 m；U1 200% × 0.45 = 0.9 mm）。</summary>
    public long TopMinWidthNm { get; init; }

    /// <summary>顶面拆分填充裁剪 K 所用的稀疏名义线宽 w_sp（<c>sparse_infill_line_width</c>，本区域外墙头；0 时 1.125 × 喷嘴直径）。</summary>
    public long TopClipSparseWidthNm { get; init; }

    /// <summary>顶面填充替代内墙〔Lix `PerimeterGenerator.cpp`〕：拆分可施加且 <c>top_surface_density</c> &gt; 0、<c>top_surface_expansion</c> &gt; 0
    /// 时，内墙在整个区域上生成，再删去越入顶面单墙区的内墙；否则内墙只在非顶面区生成。</summary>
    public bool TopFillReplacesInnerWalls { get; init; }

    /// <summary>变线宽墙打印首层因 brim 外墙先打（OrcaSlicer 2.5.2 outer_walls_first_for_brim）。classic 墙不读（classic 首层只认 outer_only，见 <see
    /// cref="WallOrder"/>）。</summary>
    public bool BrimOuterWallsFirst { get; init; }

    /// <summary><c>wall_generator</c> = arachne 时的变线宽墙参数（D-ARA-001）；classic 为 null。</summary>
    public Arachne.ArachneSettings? Arachne { get; init; }

    /// <summary>
    /// 本区域本层的绒毛皮上下文（原版 <c>PerimeterGenerator</c> 中 <c>group_region_by_fuzzify</c> 写入的成员与随机源）；null 为本层没有任何墙要加绒毛
    /// （未开绒毛皮、或首层未开首层绒毛）。由 <see cref="WallStage"/> 按区域填写。
    /// </summary>
    internal Fuzzy.FuzzyPerimeterContext? Fuzzy { get; init; }

    /// <summary>顶面拆分（S-WAL-000 3.12.1）是否可能施加：<c>only_one_wall_top</c>、<c>top_shell_layers</c> &gt; 0、N ≥ 2。</summary>
    public bool TopSplitEnabled => OnlyOneWallTop && TopShellLayers > 0 && Loops >= 2;

    /// <summary>第 N 圈墙之内的填充区内缩（i₀ − o，含墙带保护）与开运算半宽 m/2（<see cref="Infill.InfillSpacing.FillInset(int, long, long, long, long, long, long, long, long)"/>）。</summary>
    public (long Inset, double HalfOpening) FillInset(int loops, long innerWidthNm)
    {
        (long inset, _, double halfOpening) = Infill.InfillSpacing.FillInset(
            loops, innerWidthNm, OuterWidthNm, InnerWidthNm, FillSparseWidthNm, FillSolidWidthNm, LayerHeightNm, FillOverlapOneWallNm, FillOverlapNm);
        return (inset, halfOpening);
    }
}

/// <summary>相邻层窗口。同一单元内的各区域共用一份。</summary>
/// <param name="UpperUnion">U⁺_{k+1}：同实例层 k+1 全部区域的补偿后区域之并；没有上一层时为空集。</param>
/// <param name="LowerGrown">U⁻_{k−1} ⊕ τ：层 k−1 全部区域的未补偿区域之并外扩 τ = 100 nm；首层或未启用检测时为空集。</param>
public readonly record struct AdjacentLayers(PolygonSet UpperUnion, PolygonSet LowerGrown)
{
    /// <summary>
    /// Overhang wall 界线 L = U⁻_{k−1} ⊕ (n/2)（miter，限 3）的边格网〔Lix `PerimeterGenerator.cpp`〕；
    /// null 表示本单元不切分（首层、未开 <c>detect_overhang_wall</c>）。
    /// </summary>
    internal EdgeTree? OverhangLimit { get; init; }

    /// <summary>与 <see cref="OverhangLimit"/> 同一界线 L 的多边形集（悬垂额外外墙用；原版 <c>lower_slices_polygons()</c>）；OverhangLimit 为 null 时为 null。</summary>
    internal PolygonSet? OverhangLimitSet { get; init; }

    /// <summary>U⁻_{k−1}：下一层全部区域未补偿区域之并（不外扩），悬垂反向的陡悬垂判定用；不需要时为空集。</summary>
    public PolygonSet LowerUnion { get; init; } = PolygonSet.Empty;

    /// <summary>沉孔桥的下一层截面：层 k−1 全部区域 R^xy 之并（原版 lower_slices = 下一层 lslices）；只在有区域开 <c>counterbore_hole_bridging</c> 且非首层时求，否则空集。</summary>
    public PolygonSet LowerXy { get; init; } = PolygonSet.Empty;

    /// <summary>顶面单墙拆分的近桥排除所用的 U⁻：层 k−1 同实例全部区域的补偿后区域之并；null 表示没有下一层（区域组首层，B = ∅）或本单元不拆分；下一层存在但为空集时整岛不算顶面。</summary>
    public PolygonSet? LowerCompensated { get; init; }

    /// <summary>本层有上一层（原版 upper_slices 非空指针）：上一层存在而截面为空时 <see cref="UpperUnion"/> 为空集，但不是最高层，整岛按顶面拆分；未给出时按 UpperUnion 非空。</summary>
    public bool HasUpperLayer { get; init; }

    /// <summary>界面壳：区域 → 上一层同一打印区域（墙组取领头区域）的截面〔2.5.2 `LayerRegion.cpp` `upper_slices_same_region`〕。开界面壳的区域判顶面单墙时以它代替 <see
    /// cref="UpperUnion"/>；null 为不提供。</summary>
    internal System.Func<Slicing.LayerRegion, PolygonSet>? UpperSameRegion { get; init; }

    /// <summary>两侧都为空的窗口（单层物体、或调用方不关心悬垂判定时）。</summary>
    public static AdjacentLayers None => new(PolygonSet.Empty, PolygonSet.Empty);
}
