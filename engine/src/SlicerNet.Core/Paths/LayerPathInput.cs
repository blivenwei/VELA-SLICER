using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Paths;

/// <summary>P7 的一个工作单元 (r, i) 的输入：P4 的区域描述、P5 的墙线、P6 的填充，三者按区域下标 j 一一对应。只应传入输出的单元。</summary>
public sealed class LayerPathUnit
{
    private readonly RegionDescriptor[] _regions;

    public LayerPathUnit(UnitRef unit, IReadOnlyList<RegionDescriptor> regions, WallUnitResult walls, InfillUnitResult infill)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(walls);
        ArgumentNullException.ThrowIfNull(infill);
        Unit = unit;
        _regions = new RegionDescriptor[regions.Count];
        for (int i = 0; i < _regions.Length; i++)
        {
            _regions[i] = regions[i] ?? throw new ArgumentException("region descriptor must not be null", nameof(regions));
        }

        Walls = walls;
        Infill = infill;
    }

    /// <summary>同实例下一层的轮廓（未补偿区域之并）；首层为 null。</summary>
    public PolygonSet? LowerOutline { get; init; }

    /// <summary>只合墙段顶的墙用的下一层轮廓（段下一层），按段底（<see cref="Slicing.RegionDescriptor.WallRunBottomNm"/>）存；null 为本单元没有段顶区域。</summary>
    public IReadOnlyDictionary<long, PolygonSet>? WallLowerOutlines { get; init; }

    /// <summary>分割墙粗段顶的粗类墙用的下一层轮廓（粗段下一层），按粗段底存；null 为没有粗段顶区域。</summary>
    public IReadOnlyDictionary<long, PolygonSet>? SplitLowerOutlines { get; init; }

    /// <summary>同实例下一层的卷边线，只在卷边降速生效时给出；其余为 null。</summary>
    internal Walls.CurledLineSet? CurledBelow { get; init; }

    /// <summary>
    /// 各区域补偿后的多边形（P4 <c>Compensated</c>，与 <see cref="Regions"/> 一一对应；岛号即其多边形下标）。
    /// 岛级路线的 lslice 与形心用；为 null 时（测试图）岛位置取代表点。
    /// </summary>
    public IReadOnlyList<PolygonSet>? RegionAreas { get; init; }

    /// <summary>本实例本层的原版 lslices（<see cref="Slicing.LayerSlices"/> 共用表；象脚层为补偿前的形状）。岛级路线的连通块与形心取它；为 null 时（测试图）按 <see
    /// cref="RegionAreas"/> 求。</summary>
    internal PolygonSet? OwnerLslices { get; init; }

    /// <summary>本层本实例启用 Local-Z 裁分：墙环不出斜接缝。原版裁分把墙环拆成普通路径，只有 <c>extrude_loop</c> 出斜接缝，子层与名义路径都走 <c>extrude_path</c>，不带斜坡。</summary>
    internal bool LocalZClipped { get; init; }

    /// <summary>本层本实例启用 Local-Z 裁分（不含槽位式子层）：墙环不裁接缝间隙。原版裁分把墙环拆成普通路径，而 <c>clip_end(seam_gap)</c> 只在 <c>extrude_loop</c>。</summary>
    internal bool LocalZNoSeamGap { get; init; }

    /// <summary>同一单元换区域描述（其余字段照抄）；P7 有改派的层去掉墙圈分组用。</summary>
    internal LayerPathUnit WithRegions(IReadOnlyList<RegionDescriptor> regions) =>
        new(Unit, regions, Walls, Infill)
        {
            LowerOutline = LowerOutline,
            WallLowerOutlines = WallLowerOutlines,
            SplitLowerOutlines = SplitLowerOutlines,
            CurledBelow = CurledBelow,
            RegionAreas = RegionAreas,
            OwnerLslices = OwnerLslices,
            LocalZClipped = LocalZClipped,
            LocalZNoSeamGap = LocalZNoSeamGap,
        };

    public UnitRef Unit { get; }

    public ReadOnlySpan<RegionDescriptor> Regions => _regions;

    public WallUnitResult Walls { get; }

    public InfillUnitResult Infill { get; }
}

/// <summary>
/// 墙环的接缝间隙。<see cref="Of"/> 是 <c>WallLoop</c> 间隙字段的唯一读取点。
/// </summary>
/// <param name="PrintEndIndex">停止点所在边的起点下标；不缩短（g = 0）为 −1。</param>
/// <param name="PrintEnd">停止点；不缩短时为接缝顶点。</param>
internal readonly record struct WallSeamGap(int PrintEndIndex, Point2 PrintEnd)
{
    public bool IsShortened => PrintEndIndex >= 0;

    public static WallSeamGap Of(WallLoop loop)
    {
        ArgumentNullException.ThrowIfNull(loop);

        return new WallSeamGap(loop.PrintEndIndex, loop.PrintEnd);   // −1 表示不缩短
    }
}

/// <summary>按用途耗材拆块时片段取哪些墙：外墙为墙序号 1 的环、外墙角色的变线宽开放线与悬垂额外外墙，其余为内墙。</summary>
internal enum WallSelection : byte
{
    All = 0,
    Outer = 1,
    Inner = 2,
    None = 3,

    /// <summary>外墙、内墙耗材不同而由同一耗材打印（冲刷改派或原耗材不在本层时代打）：先外墙一类、再内墙一类，各自保持原次序（照原版）。</summary>
    OuterThenInner = 4,

    /// <summary>
    /// 按墙圈分组的手动图案：按 <see cref="RegionOrderInput.WallKeep"/> 逐个墙实体选，悬垂额外外墙按 <see cref="RegionOrderInput.KeepExtras"/>；
    /// <see cref="RegionOrderInput.ClassSplit"/> 时先外墙一类、再内墙一类，否则保持原次序。
    /// </summary>
    Rings = 5,
}

internal sealed class RegionOrderInput
{
    public RegionOrderInput(
        RegionWalls walls,
        RegionInfill infill,
        long heightNm,
        bool firstLayer,
        PathSource source,
        Point2 start,
        WallSeamGap[]? gaps = null)
    {
        ArgumentNullException.ThrowIfNull(walls);
        ArgumentNullException.ThrowIfNull(infill);
        if (gaps is not null && gaps.Length != walls.Loops.Length)
        {
            throw new ArgumentException("gaps must match the wall loops one to one", nameof(gaps));
        }

        Walls = walls;
        Infill = infill;
        HeightNm = heightNm;
        FirstLayer = firstLayer;
        Source = source;
        Start = start;
        Gaps = gaps;
    }

    public RegionWalls Walls { get; }

    public RegionInfill Infill { get; }

    /// <summary>区域层厚 t − b。</summary>
    public long HeightNm { get; }

    /// <summary>只合墙段顶的段高（墙线按它挤出）；0 为 <see cref="HeightNm"/>。</summary>
    public long WallHeightNm { get; init; }

    /// <summary>墙线的挤出厚度。</summary>
    public long WallHeight => WallHeightNm > 0 ? WallHeightNm : HeightNm;

    /// <summary>分割墙粗段顶的粗段高（粗类墙按它挤出）；0 为不是粗段顶。</summary>
    public long SplitHeightNm { get; init; }

    /// <summary>粗类为外墙类（<see cref="SplitHeightNm"/> &gt; 0 时有意义）。</summary>
    public bool SplitCoarseOuter { get; init; }

    public bool FirstLayer { get; }

    public PathSource Source { get; }

    /// <summary>实例片段起点 P_inst。</summary>
    public Point2 Start { get; }

    /// <summary>逐环接缝间隙；null 时按 <see cref="WallSeamGap.Of"/> 取。测试以此注入间隙字段的替身。</summary>
    public WallSeamGap[]? Gaps { get; }

    public WallSeamGap GapOf(int loopIndex) => Gaps is null ? WallSeamGap.Of(Walls.Loops[loopIndex]) : Gaps[loopIndex];

    /// <summary>同实例下一层的轮廓，传给墙与桥接路径；首层为 null。</summary>
    public PolygonSet? LowerOutline { get; init; }

    /// <summary>墙路径用的下一层轮廓（只合墙段顶取段下一层）。</summary>
    public PolygonSet? WallLowerOutline { get; init; }

    /// <summary>粗类墙路径用的下一层轮廓（分割墙粗段顶取粗段下一层）。</summary>
    public PolygonSet? SplitLowerOutline { get; init; }

    /// <summary>同实例下一层的卷边线，只在卷边降速生效时给出；其余为 null。</summary>
    internal Walls.CurledLineSet? CurledBelow { get; init; }

    /// <summary>物体坐标原点在任务坐标中的位置（实例中心），墙环次序从这里串接；为 null 时取 <see cref="Start"/>。</summary>
    public Point2? Origin { get; init; }

    /// <summary>本片段取哪些墙（按用途耗材拆块）；缺省为全部。墙组与墙环次序仍按全部墙求。</summary>
    public WallSelection WallSelect { get; init; }

    /// <summary><see cref="WallSelection.Rings"/> 时留哪些墙实体（参数为墙环下标，变线宽 / 细墙开放线为 ~下标）。</summary>
    internal Func<int, bool>? WallKeep { get; init; }

    /// <summary><see cref="WallSelection.Rings"/> 时是否留悬垂额外外墙。</summary>
    internal bool KeepExtras { get; init; }

    /// <summary><see cref="WallSelection.Rings"/> 时先外墙一类、再内墙一类（区域配置的外墙、内墙耗材号不同，原版先按类拆）。</summary>
    internal bool ClassSplit { get; init; }

    /// <summary>不出斜接缝（本实例本层启用 Local-Z 裁分，见 <see cref="LayerPathUnit.LocalZClipped"/>）。</summary>
    internal bool NoScarf { get; init; }

    /// <summary>墙环不裁接缝间隙（见 <see cref="LayerPathUnit.LocalZNoSeamGap"/>）。</summary>
    internal bool NoSeamGap { get; init; }
}
