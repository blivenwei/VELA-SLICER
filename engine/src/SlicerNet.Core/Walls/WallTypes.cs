using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Walls;

/// <summary>一条闭合墙线。环为规范形式（轮廓逆时针 / 孔顺时针），接缝以顶点下标另给，不改变环的起点。</summary>
public sealed class WallLoop : ICanonicalWritable
{
    private readonly Point2[] _ring;

    /// <summary>
    /// 构造。不变式：<paramref name="printEndIndex"/> ≥ 0 ⇔ 缩短，此时 <paramref name="seamGapNm"/> &gt; 0；
    /// <paramref name="printEndIndex"/> = −1 ⇔ 打印整环，此时 <paramref name="seamGapNm"/> = 0 且 <paramref name="printEnd"/> = ring[seamIndex]。
    /// </summary>
    public WallLoop(Point2[] ring, int seamIndex, long widthNm, int wallIndex, LoopKind kind, int island, long seamGapNm, int printEndIndex, Point2 printEnd)
    {
        ArgumentNullException.ThrowIfNull(ring);
        if (ring.Length < 3)
        {
            throw new ArgumentException("wall loop needs at least 3 vertices", nameof(ring));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(seamIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(seamIndex, ring.Length);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthNm);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(wallIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(island);
        _ring = (Point2[])ring.Clone();
        SeamIndex = seamIndex;
        WidthNm = widthNm;
        WallIndex = wallIndex;
        Kind = kind;
        Island = island;
        ArgumentOutOfRangeException.ThrowIfNegative(seamGapNm);
        ArgumentOutOfRangeException.ThrowIfLessThan(printEndIndex, -1);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(printEndIndex, ring.Length);
        if (printEndIndex >= 0 ? seamGapNm <= 0 : (seamGapNm != 0 || printEnd != ring[seamIndex]))
        {
            throw new ArgumentException("PrintEndIndex >= 0 requires SeamGapNm > 0; PrintEndIndex = -1 requires SeamGapNm = 0 and PrintEnd = Ring[SeamIndex] (R-0033 I-2)", nameof(printEndIndex));
        }

        SeamGapNm = seamGapNm;
        PrintEndIndex = printEndIndex;
        PrintEnd = printEnd;
    }

    public ReadOnlySpan<Point2> Ring => _ring;

    public int SeamIndex { get; }

    public long WidthNm { get; }

    /// <summary>墙序号 k，外墙为 1。</summary>
    public int WallIndex { get; }

    public ExtrusionRole Role => WallIndex == 1 ? ExtrusionRole.OuterWall : ExtrusionRole.InnerWall;

    public LoopKind Kind { get; }

    /// <summary>所属岛在区域内的规范序号。</summary>
    public int Island { get; }

    /// <summary>接缝间隙 g（nm）。不缩短（<see cref="PrintEndIndex"/> = −1）时为 0。</summary>
    public long SeamGapNm { get; }

    /// <summary>
    /// 打印路径终点之前、沿走向最后经过的顶点下标；−1 表示打印整环（g = 0 或 L ≤ 2g）。
    /// 打印路径 = Ring[SeamIndex], Ring[SeamIndex + 1], …, Ring[PrintEndIndex]（循环下标），若 <see cref="PrintEnd"/> 与
    /// Ring[PrintEndIndex] 不同再接上 <see cref="PrintEnd"/>。
    /// </summary>
    public int PrintEndIndex { get; }

    /// <summary>打印路径的停止点（逐分量取整的构造点；整环时为接缝顶点）。</summary>
    public Point2 PrintEnd { get; }

    /// <summary>
    /// 逐段 Overhang wall 标记〔Lix `PerimeterGenerator.cpp`〕：第 i 段为 Ring[i] 到 Ring[i + 1]
    /// （末段回到首点），落在下一层轮廓 ⊕ n/2 之外为真。没有区外段时为 null（不进规范字节，墙环与原写法逐字节相同）。
    /// </summary>
    public IReadOnlyList<bool>? OverhangSegments { get; init; }

    /// <summary>接缝所取候选点的未支撑距离（mm）= 到下一层轮廓的有向距离 + 0.4 × 外墙线宽〔Lix `GCode/SeamPlacer.cpp` place_seam 输出
    /// `unsupported_dist`，内墙取所对应外墙环的接缝候选点〕。P7 前段放接缝时给出；第 0 层或未经接缝放置为 NaN。只供斜接缝的条件判定，不进规范字节。</summary>
    public double SeamUnsupportedMm { get; init; } = double.NaN;

    /// <summary>
    /// 逐段线宽（nm；变线宽墙）：第 i 段为 Ring[i] 到 Ring[i + 1]（末段回到首点）。null 表示整环为 <see cref="WidthNm"/>（classic 墙）。
    /// P7 出线时按相邻段线宽相同者合成一条定宽路径。
    /// </summary>
    public IReadOnlyList<long>? SegmentWidths { get; init; }

    /// <summary>
    /// classic 墙的闭合细墙〔Lix `PerimeterGenerator.cpp` variable_width_classic：首尾相接的细墙成 ExtrusionLoop〕：放接缝、按接缝间隙缩短，
    /// 逐段线宽见 <see cref="SegmentWidths"/>。P7 不进墙组，与顶层轮廓环、细墙线一起串接（inset_idx = −1）。
    /// </summary>
    public bool ThinWall { get; init; }

    /// <summary>
    /// 原版挤出环的首点在 <see cref="Ring"/> 上的下标：classic 为反向前环上的 Clipper 首点，Arachne 为挤出线的首点。原版 ExtrusionLoop::reverse 首尾同点、不改首点，
    /// 而本环反向是整列倒序，接缝候选须按此下标取首点。null 为未记录（按 <see cref="WallGenerator.ClipperFirst"/> 推算）。不进规范字节。
    /// </summary>
    internal int? ClipperAnchor { get; init; }

    /// <summary>圆弧链（开圆弧拟合时的拟合结果；接缝间隙裁剪与接缝插点按圆弧投影）。其余为 null。只在有值时追加进规范字节。</summary>
    internal Paths.PathArcs? Arcs { get; init; }

    /// <summary>
    /// 放接缝时插入环中的接缝点下标（原版 <c>split_at</c> 只改 extrude_loop 里的副本，<c>region.perimeters</c> 里的环不含此点）；没有插点时为 −1。
    /// 只供内收擦嘴按原版环几何记支撑墙线；不进规范字节。
    /// </summary>
    internal int InsertedSeamVertex { get; init; } = -1;

    /// <summary>
    /// 悬空墙最后打印的标记：<see cref="DeferKind.Anchored"/> 整环悬空但挨着有支撑的墙，留在本组墙末尾、填充之前；
    /// <see cref="DeferKind.AfterInfill"/> 整环悬空且未锚定，填充之后打。只在 ≠ None 时追加进规范字节。
    /// </summary>
    public DeferKind Defer { get; init; }

    /// <summary>悬空墙最后打印的分组（生墙批次、面号）；区域开关为 0 时为 null。有值时追加进规范字节。</summary>
    public DeferGroup? DeferGroup { get; init; }

    /// <summary>同一环，另给 <see cref="SeamUnsupportedMm"/>。</summary>
    internal WallLoop WithSeamUnsupported(double mm) =>
        new(_ring, SeamIndex, WidthNm, WallIndex, Kind, Island, SeamGapNm, PrintEndIndex, PrintEnd) { OverhangSegments = OverhangSegments, SeamUnsupportedMm = mm, SegmentWidths = SegmentWidths, ThinWall = ThinWall, Arcs = Arcs, InsertedSeamVertex = InsertedSeamVertex, Defer = Defer, DeferGroup = DeferGroup };

    internal WallLoop WithDefer(DeferKind defer, DeferGroup group) =>
        new(_ring, SeamIndex, WidthNm, WallIndex, Kind, Island, SeamGapNm, PrintEndIndex, PrintEnd) { OverhangSegments = OverhangSegments, SeamUnsupportedMm = SeamUnsupportedMm, SegmentWidths = SegmentWidths, ThinWall = ThinWall, Arcs = Arcs, InsertedSeamVertex = InsertedSeamVertex, ClipperAnchor = ClipperAnchor, Defer = defer, DeferGroup = group };

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePoints(_ring);
        writer.WriteInt32(SeamIndex);
        writer.WriteInt64(WidthNm);
        writer.WriteInt32(WallIndex);
        writer.WriteByte((byte)Kind);
        writer.WriteInt32(Island);

        writer.WriteInt64(SeamGapNm);
        writer.WriteInt32(PrintEndIndex);
        writer.WriteInt64(PrintEnd.X);
        writer.WriteInt64(PrintEnd.Y);
        if (OverhangSegments is { } flags)
        {
            // 只在有区外段时追加（无悬垂的墙环规范字节不变）。
            writer.WriteCount(flags.Count);
            foreach (bool f in flags)
            {
                writer.WriteBool(f);
            }
        }

        if (SegmentWidths is { } widths)
        {
            // 只在变线宽墙追加（classic 墙环规范字节不变）。
            writer.WriteByte(0xA7);
            writer.WriteCount(widths.Count);
            foreach (long w in widths)
            {
                writer.WriteInt64(w);
            }
        }

        if (ThinWall)
        {
            // 只在闭合细墙追加（其余墙环规范字节不变）。
            writer.WriteByte(0xA8);
        }

        Arcs?.WriteCanonical(writer); // 只在有圆弧链时追加
        if (DeferGroup is { } g)
        {
            // 只在开悬空墙最后打印时追加。
            writer.WriteByte(0xA9);
            writer.WriteInt32(g.Batch);
            writer.WriteInt32(g.Surface);
            writer.WriteByte((byte)Defer);
        }
        else if (Defer != DeferKind.None)
        {
            writer.WriteByte(0xAA);
            writer.WriteByte((byte)Defer);
        }
    }
}

/// <summary>悬空墙最后打印的环标记〔v2.5.2 `PerimeterGenerator.cpp`〕。</summary>
public enum DeferKind : byte
{
    /// <summary>不是悬空环（或开关为 0）。</summary>
    None = 0,

    /// <summary>整环悬空，已锚定：排在本组墙末尾、由内向外，填充之前打。</summary>
    Anchored = 1,

    /// <summary>整环悬空且未锚定：原版 <c>print_after_infill</c>，非先填充区域在填充之后另打一遍。</summary>
    AfterInfill = 2,
}

/// <summary>
/// 悬空墙最后打印的分组（原版的一个 <c>entities</c> 集合）：<paramref name="Batch"/> 为生墙批次（主算 0、分割墙粗段算 1），
/// <paramref name="Surface"/> 为该批的面号（按 P5 输出中首次出现的次序编为 0, 1, 2…）。
/// </summary>
public readonly record struct DeferGroup(int Batch, int Surface);

/// <summary>
/// 一条开放的变线宽墙线（Arachne 奇数线 / 细墙）〔Lix `PerimeterGenerator.cpp` traverse_extrusions：ExtrusionMultiPath〕：按打印方向，
/// 逐段线宽与 Overhang wall 标记；不放接缝、不缩短。
/// </summary>
public sealed class WallLine : ICanonicalWritable
{
    private readonly Point2[] _points;
    private readonly long[] _widths;

    public WallLine(Point2[] points, long[] segmentWidths, int wallIndex, int island)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(segmentWidths);
        if (points.Length < 2 || segmentWidths.Length != points.Length - 1)
        {
            throw new ArgumentException("wall line needs at least 2 points and one width per segment", nameof(points));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(wallIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(island);
        _points = (Point2[])points.Clone();
        _widths = (long[])segmentWidths.Clone();
        WallIndex = wallIndex;
        Island = island;
    }

    public ReadOnlySpan<Point2> Points => _points;

    public ReadOnlySpan<long> SegmentWidths => _widths;

    /// <summary>墙序号，外墙为 1。</summary>
    public int WallIndex { get; }

    public ExtrusionRole Role => WallIndex == 1 ? ExtrusionRole.OuterWall : ExtrusionRole.InnerWall;

    public int Island { get; }

    /// <summary>逐段 Overhang wall 标记；没有区外段时为 null。</summary>
    public IReadOnlyList<bool>? OverhangSegments { get; init; }

    /// <summary>classic 墙的细墙线：P7 与顶层墙环一起按 traverse_loops 串接，可反向；变线宽墙（arachne）的墙线为 false。</summary>
    public bool ThinWall { get; init; }

    /// <summary>圆弧链；未拟合为 null。只在有值时追加进规范字节。</summary>
    internal Paths.PathArcs? Arcs { get; init; }

    /// <summary>悬空墙最后打印的分组；区域开关为 0 时为 null。有值时追加进规范字节。</summary>
    public DeferGroup? DeferGroup { get; init; }

    /// <summary>同一墙线，另给分组。</summary>
    internal WallLine WithDeferGroup(DeferGroup group) =>
        new(_points, _widths, WallIndex, Island) { OverhangSegments = OverhangSegments, ThinWall = ThinWall, Arcs = Arcs, DeferGroup = group };

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePoints(_points);
        writer.WriteCount(_widths.Length);
        foreach (long w in _widths)
        {
            writer.WriteInt64(w);
        }

        writer.WriteInt32(WallIndex);
        writer.WriteInt32(Island);
        writer.WriteBool(ThinWall);
        writer.WriteBool(OverhangSegments is not null);
        if (OverhangSegments is { } flags)
        {
            foreach (bool f in flags)
            {
                writer.WriteBool(f);
            }
        }

        Arcs?.WriteCanonical(writer); // 只在有圆弧链时追加
        if (DeferGroup is { } g)
        {
            writer.WriteByte(0xA9); // 只在开悬空墙最后打印时追加
            writer.WriteInt32(g.Batch);
            writer.WriteInt32(g.Surface);
        }
    }
}

/// <summary>细小特征报告，每（实例，层，区域）一项。</summary>
public readonly record struct ThinFeatureReport(
    int OuterWallMissingIslands,
    Int128 OuterWallMissingArea2,
    Int128 UncoveredArea2)
{
    /// <summary>有岛没有第 1 圈环。只作信息（暂行兜底 <c>THIN_FEATURE</c> 已随窄岛细外墙撤销）。</summary>
    public bool HasThinFeature => OuterWallMissingIslands > 0;

    /// <summary>以较细外墙 w_s 出线的窄岛数。只作信息。</summary>
    public int NarrowIslands { get; init; }
}

/// <summary>一个岛的墙内边界。</summary>
/// <param name="EffectiveLoops">N_eff：本区域组末层施加顶面单墙时为 1，否则为 N（部分顶面拆分后内墙只在非顶面区 A 出，N_eff 仍为 N）。</param>
/// <param name="TopOneWall">"顶面单墙已施加"标记（末层单墙，或本岛有拆分出的顶面填充区 <see cref="IslandWalls.TopFill"/>）。</param>
/// <param name="InnerBoundary">F_{N_eff} 中归属本岛的多边形（规范形式，未简化）；不存在时为空集。</param>
/// <summary>一条墙间间隙填充线及其所属岛（P6 并入该区域的填充路径，Gap infill 角色）。</summary>
public readonly record struct WallGapFill(int Island, Infill.GapFillLine Line);

/// <summary>
/// 一条悬垂额外外墙：开放折线，按生成次序排在本岛墙之前打印；整条为 Overhang wall（P7 以外墙角色、逐段全标悬垂交写出器，
/// 线宽与截面按 Overhang wall 段的现行口径）。<paramref name="WidthNm"/> 为外墙线宽 w₁（与墙环悬垂段同一名义线宽）。
/// </summary>
public readonly record struct WallOverhangPerimeter(int Island, Point2[] Points, long WidthNm)
{
    /// <summary>圆弧链；未拟合为 null。</summary>
    internal Paths.PathArcs? Arcs { get; init; }
}

public sealed record IslandWalls(int Island, int EffectiveLoops, bool TopOneWall, PolygonSet InnerBoundary, long InnerWidthNm)
{
    /// <summary>
    /// 沉孔桥挖出、直接交填充的区域（原版 process_no_bridge 追加的 stInternal 填充面）：不按墙内边界内缩，
    /// 牺牲层时可越出本岛（盖住被填掉的孔）。未开沉孔桥或本岛未改写时为空集。
    /// </summary>
    public PolygonSet CounterboreFill { get; init; } = PolygonSet.Empty;

    /// <summary>顶面单墙拆分的顶面填充区：(P ⊕ s₁/2) ∩ K，K = E₁ ⊕ (s₁/2 − w_sp/2)，尚未外扩 o_top（P6 按本层参数外扩、与岛求交后并入本岛填充区）。P ⊆ E₁ ⊖ s₁，所以本集合 ⊆
    /// F₁。未拆分或本岛没有露出顶面时为空集。</summary>
    public PolygonSet TopFill { get; init; } = PolygonSet.Empty;

    /// <summary>悬垂额外外墙占去的区域（只在本岛有 <see cref="TopFill"/> 时给出）：P6 把顶面填充区外扩 o_top、与岛求交之后再扣去它〔Lix
    /// `PerimeterGenerator.cpp`：apply_extra_perimeters 之后 fill_surfaces − filled_area〕。没有时为空集。</summary>
    public PolygonSet TopFillCut { get; init; } = PolygonSet.Empty;

    /// <summary>变线宽墙算出的本岛填充区（原版 process_arachne 的 infill_exp）：P6 直接与岛求交使用，不按墙内边界再内缩。classic 墙为 null。</summary>
    public PolygonSet? ArachneFill { get; init; }

    /// <summary>变线宽墙算出的本岛无重叠填充区（原版 fill_no_overlap）；classic 墙为 null。</summary>
    public PolygonSet? ArachneNoOverlap { get; init; }

    /// <summary>
    /// 顶面填充替代内墙时删去的内墙所占的带（墙中心线 ± s_in/2）减去顶面单墙区与间隙填充覆盖的部分〔Lix `PerimeterGenerator.cpp`〕：
    /// P6 直接并入本岛填充区（不内缩、不外扩），免得留空。没有时为空集。
    /// </summary>
    public PolygonSet Reclaimed { get; init; } = PolygonSet.Empty;
}

/// <summary>部分顶面报告项：岛序号与露出面积的二倍（精确）。</summary>
public readonly record struct TopPartialReport(int Island, Int128 ExposedArea2);

/// <summary>
/// 区域的接缝设置：模式、内墙接缝错开、转角臂长（出外墙头的喷嘴直径，nm）；
/// <paramref name="BeforeExternalLoop"/> 为 <c>wipe_before_external_loop</c>（路径排序据此在外墙环前求接缝内侧点）；
/// <paramref name="WipeInward"/> 为 <c>wipe_inward</c>（路径排序据此给外墙环记此前已写出的墙线）。
/// </summary>
public readonly record struct SeamSettings(SeamMode Mode, bool Staggered, long ArmNm, bool BeforeExternalLoop = false, bool WipeInward = false);

/// <summary>区域的斜接缝设置〔Lix `GCode.cpp`、`PrintConfig.cpp`〕。P5 读键，P7 判定逐环是否启用并切出斜坡段，P8 逐点写 Z 与 E。</summary>
/// <param name="AllLoops"><c>seam_slope_type</c> = all（false 为 external：只外轮廓环，不含孔）。</param>
/// <param name="StartHeight"><c>seam_slope_start_height</c> 的数值（<paramref name="StartHeightPercent"/> 时为层高的百分数，否则 mm）。</param>
/// <param name="SeamGapNm">g（<c>seam_gap</c>）：启用斜坡的环不按接缝间隙缩短，改作斜坡裁剪量。</param>
/// <param name="NozzleNm">出墙头的喷嘴直径（转角臂长）。</param>
/// <param name="OuterWidthNm">外墙线宽（未支撑距离阈值的基准）。</param>
/// <param name="JointSpeed"><c>scarf_joint_speed</c> 的数值（<paramref name="JointSpeedPercent"/> 时为墙速度的百分数，否则 mm/s）。</param>
public sealed record ScarfSettings(
    bool AllLoops,
    bool InnerWalls,
    bool Conditional,
    double AngleThresholdDeg,
    double OverhangThresholdPercent,
    double StartHeight,
    bool StartHeightPercent,
    bool EntireLoop,
    double MinLengthMm,
    int Steps,
    long SeamGapNm,
    long NozzleNm,
    long OuterWidthNm,
    long InnerWidthNm,
    double JointSpeed,
    bool JointSpeedPercent,
    double JointFlowRatio)
{
    internal void WriteCanonical(CanonicalWriter writer)
    {
        writer.WriteBool(AllLoops);
        writer.WriteBool(InnerWalls);
        writer.WriteBool(Conditional);
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(AngleThresholdDeg));
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(OverhangThresholdPercent));
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(StartHeight));
        writer.WriteBool(StartHeightPercent);
        writer.WriteBool(EntireLoop);
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(MinLengthMm));
        writer.WriteInt32(Steps);
        writer.WriteInt64(SeamGapNm);
        writer.WriteInt64(NozzleNm);
        writer.WriteInt64(OuterWidthNm);
        writer.WriteInt64(InnerWidthNm);
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(JointSpeed));
        writer.WriteBool(JointSpeedPercent);
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(JointFlowRatio));
    }
}

/// <summary>一个区域的墙线结果（墙内边界按岛给出）。</summary>
public sealed class RegionWalls : ICanonicalWritable
{
    private readonly WallLoop[] _loops;
    private readonly IslandWalls[] _islands;
    private readonly TopPartialReport[] _topPartial;

    public RegionWalls(
        IReadOnlyList<WallLoop> loops,
        IReadOnlyList<IslandWalls> islands,
        ThinFeatureReport thin,
        IReadOnlyList<TopPartialReport> topPartial,
        Int128 overhangArea2,
        bool overhangChecked)
    {
        ArgumentNullException.ThrowIfNull(loops);
        ArgumentNullException.ThrowIfNull(islands);
        ArgumentNullException.ThrowIfNull(topPartial);
        _loops = new WallLoop[loops.Count];
        for (int i = 0; i < _loops.Length; i++)
        {
            _loops[i] = loops[i] ?? throw new ArgumentException("null wall loop", nameof(loops));
        }

        _islands = new IslandWalls[islands.Count];
        for (int i = 0; i < _islands.Length; i++)
        {
            _islands[i] = islands[i] ?? throw new ArgumentException("null island", nameof(islands));
            if (i > 0 && _islands[i - 1].Island >= _islands[i].Island)
            {
                throw new ArgumentException("island ids must be strictly increasing", nameof(islands));
            }
        }

        _topPartial = new TopPartialReport[topPartial.Count];
        for (int i = 0; i < _topPartial.Length; i++)
        {
            _topPartial[i] = topPartial[i];
            if (i > 0 && _topPartial[i - 1].Island >= _topPartial[i].Island)
            {
                throw new ArgumentException("top-partial island ids must be strictly increasing", nameof(topPartial));
            }
        }

        // Loops 中出现的岛序号都必须在 Islands 中（Islands 严格递增，二分查找）。
        foreach (WallLoop l in _loops)
        {
            if (FindIsland(_islands, l.Island) < 0)
            {
                throw new ArgumentException("wall loop island " + l.Island.ToString(System.Globalization.CultureInfo.InvariantCulture) + " is not in Islands", nameof(loops));
            }
        }

        if (!overhangChecked && overhangArea2 != Int128.Zero)
        {
            throw new ArgumentException("OverhangArea2 must be 0 when OverhangChecked is false", nameof(overhangArea2));
        }

        Thin = thin;
        OverhangArea2 = overhangArea2;
        OverhangChecked = overhangChecked;
    }

    /// <summary>按（岛规范序，墙序号，环规范字典序）排列；闭合细墙环（<see cref="WallLoop.ThinWall"/>）按生成次序排在最后。</summary>
    public ReadOnlySpan<WallLoop> Loops => _loops;

    private static int FindIsland(IslandWalls[] islands, int id)
    {
        int lo = 0;
        int hi = islands.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            int c = islands[mid].Island.CompareTo(id);
            if (c == 0)
            {
                return mid;
            }

            if (c < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return -1;
    }

    /// <summary>按岛（R 中多边形下标升序）的有效圈数与墙内边界 F_{N_eff}、w_{N_eff}（P6 的输入）。</summary>
    public ReadOnlySpan<IslandWalls> Islands => _islands;

    public ThinFeatureReport Thin { get; }

    /// <summary>部分顶面的岛，按岛序号升序。</summary>
    public ReadOnlySpan<TopPartialReport> TopPartial => _topPartial;

    /// <summary>悬空面积的二倍（精确）。<see cref="OverhangChecked"/> 为 false 时为 0。</summary>
    public Int128 OverhangArea2 { get; }

    /// <summary>本区域是否做了悬垂检测（`detect_overhang_wall` = 1 且非首层）。</summary>
    public bool OverhangChecked { get; }

    public bool HasOverhang => OverhangChecked && OverhangArea2 > Int128.Zero;

    /// <summary>墙间间隙填充线，按生成次序；未开间隙填充时为空。</summary>
    public IReadOnlyList<WallGapFill> GapFill { get; init; } = [];

    /// <summary>悬垂额外外墙，按生成次序（岛升序、岛内按原版排序结果）；未开或没有时为空。</summary>
    public IReadOnlyList<WallOverhangPerimeter> OverhangPerimeters { get; init; } = [];

    /// <summary>本区域的接缝设置（P7 前段的接缝放置读取）。</summary>
    public SeamSettings Seam { get; init; }

    public ScarfSettings? Scarf { get; init; }

    public WallOrder Order { get; init; }

    /// <summary>本区域有墙线（墙环或变线宽开放线）。</summary>
    public bool HasWalls => _loops.Length > 0 || Lines.Count > 0;

    public IReadOnlyList<WallLine> Lines { get; init; } = [];

    /// <summary>
    /// 变线宽墙的打印次序（原版 process_arachne 排好的次序，P7 不再按 traverse_loops 重排）：非负数为 <see cref="Loops"/> 下标，
    /// 负数 ~j 为 <see cref="Lines"/>[j]。classic 墙为 null。
    /// </summary>
    public IReadOnlyList<int>? ArachneOrder { get; init; }

    /// <summary>
    /// classic 墙各岛的出墙次序（岛序号）〔Lix `PerimeterGenerator.cpp` process_classic：各面按包围盒中心
    /// chain_expolygons（`ShortestPath.cpp` chain_points，无起点）重排后逐面出墙，区域墙集合即此次序〕；P7 岛内同一区域的各岛墙按它出。
    /// null 为按岛序号（变线宽墙、测试图）。
    /// </summary>
    public IReadOnlyList<int>? IslandOrder { get; init; }

    /// <summary>换掉墙环、其余字段不变（P7 前段放置接缝后用）。</summary>
    internal RegionWalls WithLoops(IReadOnlyList<WallLoop> loops, Seams.SeamPlacer.NearestSeamer? nearest = null) =>
        new(loops, [.. _islands], Thin, [.. _topPartial], OverhangArea2, OverhangChecked) { GapFill = GapFill, OverhangPerimeters = OverhangPerimeters, Seam = Seam, Order = Order, Scarf = Scarf, Nearest = nearest, Lines = Lines, ArachneOrder = ArachneOrder, IslandOrder = IslandOrder, ReservesInnerFilament = ReservesInnerFilament, ReservesOuterFilament = ReservesOuterFilament, Spiral = Spiral, SmallPerimeterLengthNm = SmallPerimeterLengthNm, SmallPerimeterInnerLengthNm = SmallPerimeterInnerLengthNm };

    /// <summary>去掉墙环、墙线、间隙填充与悬垂额外外墙，保留岛的墙内边界（P6 的输入）与其余字段（只合墙段内非顶层用）。</summary>
    internal RegionWalls WithoutExtrusions() =>
        new([], [.. _islands], Thin, [.. _topPartial], OverhangArea2, OverhangChecked) { Seam = Seam, Order = Order, Scarf = Scarf, ArachneOrder = ArachneOrder is null ? null : [], IslandOrder = IslandOrder, Spiral = Spiral, SmallPerimeterLengthNm = SmallPerimeterLengthNm, SmallPerimeterInnerLengthNm = SmallPerimeterInnerLengthNm };

    /// <summary>去掉一类墙（分割墙层高）〔Lix `LayerRegion.cpp` remove_wall_class〕：<paramref name="outerClass"/> 为 true 时去外墙类（外墙环 /
    /// 线，含细墙与悬垂额外外墙），否则去内墙类。间隙填充属原版 thin_fills，不去。其余字段不变；变线宽墙的次序随下标重排。</summary>
    internal RegionWalls WithoutWallClass(bool outerClass)
    {
        int[] loopMap = new int[_loops.Length];
        var loops = new List<WallLoop>(_loops.Length);
        for (int i = 0; i < _loops.Length; i++)
        {
            WallLoop l = _loops[i];
            bool remove = (l.WallIndex == 1) == outerClass;
            loopMap[i] = remove ? -1 : loops.Count;
            if (!remove)
            {
                loops.Add(l);
            }
        }

        int[] lineMap = new int[Lines.Count];
        var lines = new List<WallLine>(Lines.Count);
        for (int j = 0; j < Lines.Count; j++)
        {
            bool remove = (Lines[j].Role == ExtrusionRole.OuterWall) == outerClass;
            lineMap[j] = remove ? -1 : lines.Count;
            if (!remove)
            {
                lines.Add(Lines[j]);
            }
        }

        List<int>? order = null;
        if (ArachneOrder is not null)
        {
            order = [];
            foreach (int e in ArachneOrder)
            {
                int m = e >= 0 ? loopMap[e] : lineMap[~e];
                if (m >= 0)
                {
                    order.Add(e >= 0 ? m : ~m);
                }
            }
        }

        return new(loops, [.. _islands], Thin, [.. _topPartial], OverhangArea2, OverhangChecked)
        {
            GapFill = GapFill, OverhangPerimeters = outerClass ? [] : OverhangPerimeters, Seam = Seam, Order = Order, Scarf = Scarf, Nearest = Nearest, Lines = lines,
            ArachneOrder = order, IslandOrder = IslandOrder, ReservesInnerFilament = ReservesInnerFilament, ReservesOuterFilament = ReservesOuterFilament, Spiral = Spiral,
            SmallPerimeterLengthNm = SmallPerimeterLengthNm, SmallPerimeterInnerLengthNm = SmallPerimeterInnerLengthNm,
        };
    }

    /// <summary>并入粗段顶按粗段高重新生成的粗类墙〔`LayerRegion.cpp`：粗类墙追加在本区域墙集合之后〕：<paramref name="coarse"/> 须已去掉细类（<see
    /// cref="WithoutWallClass"/>）。墙环与墙线接在后面；粗类为外墙时悬垂额外外墙取粗段的。间隙填充与填充边界不取。</summary>
    internal RegionWalls WithCoarseClass(RegionWalls coarse, bool coarseIsOuter)
    {
        ArgumentNullException.ThrowIfNull(coarse);
        // 粗段算与主算同截面，岛相同；万一粗段算多出主算没有的岛，那些墙不并入（构造要求墙的岛都在 Islands 中），次序按下标重映射。
        var loops = new List<WallLoop>(_loops);
        int[] loopMap = new int[coarse._loops.Length];
        for (int i = 0; i < coarse._loops.Length; i++)
        {
            WallLoop l = coarse._loops[i];
            loopMap[i] = FindIsland(_islands, l.Island) >= 0 ? loops.Count : -1;
            if (loopMap[i] >= 0)
            {
                loops.Add(l);
            }
        }

        var lines = new List<WallLine>(Lines);
        int[] lineMap = new int[coarse.Lines.Count];
        for (int j = 0; j < coarse.Lines.Count; j++)
        {
            lineMap[j] = FindIsland(_islands, coarse.Lines[j].Island) >= 0 ? lines.Count : -1;
            if (lineMap[j] >= 0)
            {
                lines.Add(coarse.Lines[j]);
            }
        }

        List<int>? order = null;
        if (ArachneOrder is not null && coarse.ArachneOrder is not null)
        {
            order = [.. ArachneOrder];
            foreach (int e in coarse.ArachneOrder)
            {
                int m = e >= 0 ? loopMap[e] : lineMap[~e];
                if (m >= 0)
                {
                    order.Add(e >= 0 ? m : ~m);
                }
            }
        }

        return new(loops, [.. _islands], Thin, [.. _topPartial], OverhangArea2, OverhangChecked)
        {
            GapFill = GapFill, OverhangPerimeters = coarseIsOuter ? coarse.OverhangPerimeters : OverhangPerimeters, Seam = Seam, Order = Order, Scarf = Scarf, Nearest = Nearest,
            Lines = lines, ArachneOrder = order ?? ArachneOrder, IslandOrder = IslandOrder, ReservesInnerFilament = ReservesInnerFilament, ReservesOuterFilament = ReservesOuterFilament,
            Spiral = Spiral, SmallPerimeterLengthNm = SmallPerimeterLengthNm, SmallPerimeterInnerLengthNm = SmallPerimeterInnerLengthNm,
        };
    }

    /// <summary>标上 <see cref="ReservesOuterFilament"/>、其余字段不变。</summary>
    internal RegionWalls WithOuterFilamentReserved() =>
        new(_loops, [.. _islands], Thin, [.. _topPartial], OverhangArea2, OverhangChecked) { GapFill = GapFill, OverhangPerimeters = OverhangPerimeters, Seam = Seam, Order = Order, Scarf = Scarf, Nearest = Nearest, Lines = Lines, ArachneOrder = ArachneOrder, IslandOrder = IslandOrder, ReservesInnerFilament = ReservesInnerFilament, ReservesOuterFilament = true, Spiral = Spiral, SmallPerimeterLengthNm = SmallPerimeterLengthNm, SmallPerimeterInnerLengthNm = SmallPerimeterInnerLengthNm };

    /// <summary>
    /// 分割墙层高去掉了外墙类而本区域仍有墙时，外墙耗材照样计入本层〔Lix `GCode/ToolOrdering.cpp`：区域墙集合非空即计入
    /// <c>outer_wall_filament_id</c>〕。
    /// </summary>
    public bool ReservesOuterFilament { get; init; }

    internal RegionWalls WithInnerFilamentReserved() =>
        new(_loops, [.. _islands], Thin, [.. _topPartial], OverhangArea2, OverhangChecked) { GapFill = GapFill, OverhangPerimeters = OverhangPerimeters, Seam = Seam, Order = Order, Scarf = Scarf, Nearest = Nearest, Lines = Lines, ArachneOrder = ArachneOrder, IslandOrder = IslandOrder, ReservesInnerFilament = true, ReservesOuterFilament = ReservesOuterFilament, Spiral = Spiral, SmallPerimeterLengthNm = SmallPerimeterLengthNm, SmallPerimeterInnerLengthNm = SmallPerimeterInnerLengthNm };

    /// <summary>本区域有墙时，内墙耗材即使本层没有内墙路径也计入层耗材集合〔Lix `GCode/ToolOrdering.cpp`：区域有墙、无逐层覆盖且 <c>wall_loops</c> &gt;
    /// 1〕。只在区域带用途耗材且内墙耗材不同于外墙耗材时为 true。</summary>
    public bool ReservesInnerFilament { get; init; }

    /// <summary>螺旋花瓶层：P7 不按接缝放置的结果切环，从当前点在环上的最近点进入，不留接缝间隙、不做斜接缝〔Lix `GCode.cpp` extrude_loop〕。接缝放置照常把它算进候选（原版同），但不改写本区域的环。</summary>
    public bool Spiral { get; init; }

    /// <summary>小周长墙环的长度上限 2π·<c>small_perimeter_threshold</c>（nm，binary64）：0 为不起作用。P7 按它给外墙角色的墙环路径标 <see
    /// cref="Paths.ExtrusionPath.SmallPerimeter"/>；阈值取外墙头的元素。两项任一 &gt; 0 时追加进规范字节。</summary>
    public double SmallPerimeterLengthNm { get; init; }

    /// <summary>同 <see cref="SmallPerimeterLengthNm"/>，给内墙角色的墙环；阈值取内墙头的元素（原版按当前打印耗材的喷嘴配置序号取）。</summary>
    public double SmallPerimeterInnerLengthNm { get; init; }

    /// <summary>nearest 接缝：P7 输出墙环时按当前位置放接缝（不进规范字节，由接缝设置与墙环决定）。</summary>
    internal Seams.SeamPlacer.NearestSeamer? Nearest { get; init; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(_loops.Length);
        foreach (WallLoop l in _loops)
        {
            l.WriteCanonical(writer);
        }

        writer.WriteCount(_islands.Length);
        foreach (IslandWalls isl in _islands)
        {
            writer.WriteInt32(isl.Island);
            writer.WriteInt32(isl.EffectiveLoops);
            writer.WriteBool(isl.TopOneWall);
            writer.WritePolygonSet(isl.InnerBoundary);
            writer.WriteInt64(isl.InnerWidthNm);
        }

        writer.WriteInt32(Thin.OuterWallMissingIslands);
        WriteInt128(writer, Thin.OuterWallMissingArea2);
        WriteInt128(writer, Thin.UncoveredArea2);

        writer.WriteCount(_topPartial.Length);
        foreach (TopPartialReport t in _topPartial)
        {
            writer.WriteInt32(t.Island);
            WriteInt128(writer, t.ExposedArea2);
        }

        WriteInt128(writer, OverhangArea2);
        writer.WriteBool(OverhangChecked);

        // 沉孔桥填充：只在有岛改写时追加（未开沉孔桥的区域规范字节不变）。
        bool anyFill = false;
        foreach (IslandWalls isl in _islands)
        {
            anyFill |= isl.CounterboreFill.Count > 0;
        }

        if (anyFill)
        {
            writer.WriteCount(_islands.Length);
            foreach (IslandWalls isl in _islands)
            {
                writer.WritePolygonSet(isl.CounterboreFill);
            }
        }

        // 墙间间隙填充：只在有线时追加。
        if (GapFill.Count > 0)
        {
            writer.WriteCount(GapFill.Count);
            foreach (WallGapFill g in GapFill)
            {
                writer.WriteInt32(g.Island);
                writer.WritePoints(g.Line.Points);
                writer.WriteBool(g.Line.Closed);
                writer.WriteInt64(g.Line.WidthNm);
            }
        }

        // 悬垂额外外墙：只在有线时追加。
        if (OverhangPerimeters.Count > 0)
        {
            writer.WriteCount(OverhangPerimeters.Count);
            foreach (WallOverhangPerimeter e in OverhangPerimeters)
            {
                writer.WriteInt32(e.Island);
                writer.WritePoints(e.Points);
                writer.WriteInt64(e.WidthNm);
            }
        }

        // 顶面单墙拆分的顶面填充区：只在有岛拆分时追加。
        bool anyTop = false;
        foreach (IslandWalls isl in _islands)
        {
            anyTop |= isl.TopFill.Count > 0;
        }

        if (anyTop)
        {
            writer.WriteCount(_islands.Length);
            foreach (IslandWalls isl in _islands)
            {
                writer.WritePolygonSet(isl.TopFill);
                writer.WritePolygonSet(isl.TopFillCut);
            }
        }

        // 顶面填充替代内墙的回收带：只在有时追加。
        bool anyReclaimed = false;
        foreach (IslandWalls isl in _islands)
        {
            anyReclaimed |= isl.Reclaimed.Count > 0;
        }

        if (anyReclaimed)
        {
            writer.WriteCount(_islands.Length);
            foreach (IslandWalls isl in _islands)
            {
                writer.WritePolygonSet(isl.Reclaimed);
            }
        }

        // 变线宽墙：只在有次序时追加（classic 墙规范字节不变）。
        if (ArachneOrder is { } order)
        {
            writer.WriteByte(0xA7);
            writer.WriteCount(Lines.Count);
            foreach (WallLine l in Lines)
            {
                l.WriteCanonical(writer);
            }

            writer.WriteCount(order.Count);
            foreach (int o in order)
            {
                writer.WriteInt32(o);
            }

            foreach (IslandWalls isl in _islands)
            {
                writer.WritePolygonSet(isl.ArachneFill ?? PolygonSet.Empty);
                writer.WritePolygonSet(isl.ArachneNoOverlap ?? PolygonSet.Empty);
            }
        }

        // 接缝设置：只在非缺省（aligned、不错开）时追加。
        if (Seam.Mode != SeamMode.Aligned || Seam.Staggered)
        {
            writer.WriteByte((byte)Seam.Mode);
            writer.WriteBool(Seam.Staggered);
        }

        // 外墙环接缝内侧恢复回抽：只在开启时追加。
        if (Seam.BeforeExternalLoop)
        {
            writer.WriteByte(0x5B);
        }

        // 外墙环内收擦嘴：只在开启时追加。
        if (Seam.WipeInward)
        {
            writer.WriteByte(0x60);
        }

        // 斜接缝设置：只在开启时追加。
        if (Scarf is { } scarf)
        {
            writer.WriteByte(0x5C);
            scarf.WriteCanonical(writer);
        }

        // 墙序与填充先后：只在非缺省（内墙先、墙先打）时追加。
        if (Order != default)
        {
            writer.WriteByte((byte)Order.Sequence);
            writer.WriteBool(Order.InfillFirst);
        }

        // 窄岛数：只在有窄岛时追加（窄岛环的线宽 w_s 已在环里）。
        if (Thin.NarrowIslands > 0)
        {
            writer.WriteInt32(Thin.NarrowIslands);
        }

        // 内墙耗材保留：只在为 true 时追加。
        if (ReservesInnerFilament)
        {
            writer.WriteByte(0x5D);
        }

        // 外墙耗材保留：只在为 true 时追加。
        if (ReservesOuterFilament)
        {
            writer.WriteByte(0x5F);
        }

        // 小周长墙环长度上限：只在阈值 > 0 时追加。
        if (SmallPerimeterLengthNm > 0 || SmallPerimeterInnerLengthNm > 0)
        {
            writer.WriteByte(0x5E);
            writer.WriteInt64(BitConverter.DoubleToInt64Bits(SmallPerimeterLengthNm));
            writer.WriteInt64(BitConverter.DoubleToInt64Bits(SmallPerimeterInnerLengthNm));
        }
    }

    internal static void WriteInt128(CanonicalWriter writer, Int128 v)
    {
        writer.WriteInt64((long)(ulong)(v & ulong.MaxValue));
        writer.WriteInt64((long)(v >> 64));
    }
}

/// <summary>P5 槽位内容，每个工作单元 (r, i) 一个；区域与 P4 的 <c>SliceUnitResult.Regions</c> 一一对应。</summary>
public sealed class WallUnitResult : ICanonicalWritable
{
    private readonly RegionWalls[] _regions;

    public WallUnitResult(IReadOnlyList<RegionWalls> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);
        _regions = new RegionWalls[regions.Count];
        for (int i = 0; i < _regions.Length; i++)
        {
            _regions[i] = regions[i];
        }
    }

    public ReadOnlySpan<RegionWalls> Regions => _regions;

    /// <summary>本单元判出的动态兜底项（先判后报）：每个原因码至多一条（取层内第一个区域），按原因码字节序排列。判出处不抛出：阶段体把各条写入单元的旁路记录（<see
    /// cref="Pipeline.UnitContext.RecordR1"/>），P5a 屏障之后取合并序最小单元的首条报告。不进规范字节。</summary>
    public IReadOnlyList<Pipeline.PipelineFailureException> Fallbacks { get; init; } = [];

    /// <summary>换掉各区域、其余字段不变（P7 前段的接缝放置用）。</summary>
    internal WallUnitResult WithRegions(IReadOnlyList<RegionWalls> regions) => new(regions) { Fallbacks = Fallbacks };

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(_regions.Length);
        foreach (RegionWalls r in _regions)
        {
            r.WriteCanonical(writer);
        }
    }
}
