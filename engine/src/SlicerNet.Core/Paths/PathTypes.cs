using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Paths;

/// <summary>路径的来源区域。塔、裙边、全局 Brim 的路径没有来源（<c>PathSource?</c> 为 null）。</summary>
/// <param name="Group">区域组 r。</param>
/// <param name="GroupLayer">该组层索引 i；为 0 时即该组首层（多头时"首层"按组判定，不按输出层 0）。</param>
/// <param name="Region">单元内区域序号，用于查 P4 槽位的区域描述。</param>
public readonly record struct PathSource(RegionGroupId Group, int GroupLayer, int Region)
{
    /// <summary>路径所属区域配置表项：墙取区域描述的表项（墙组组长），墙组成员的填充取成员表项。写出器与层时间模型按它取区域类速度键。null 为未登记（按物体设置）。</summary>
    public Slicing.RegionConfigRef? Config { get; init; }

    /// <summary>
    /// 填充归属的区域（原版 group_fills 把参数相同的面归第一个区域，出线记在该区域名下）：别的区域按同一组参数归来的填充为归属区域项的（组，组层，区域号），本区域自己的为 null。
    /// 只供逐零件渐变按原版的区域取零件；不进规范字节。
    /// </summary>
    public (RegionGroupId Group, int GroupLayer, int Region)? FillOwner { get; init; }
}

/// <summary>
/// 可选的逐路径修饰。字段只能追加。
/// </summary>
/// <param name="OverhangGrade">0 = 无；悬垂分级。</param>
/// <param name="LoopWithGap">
/// 带接缝间隙的墙：路径为开放路径，<c>Points</c> 是同一闭合环按走向从接缝到停止点的一段，
/// 环的其余部分（间隙）视为 <c>Points[^1] → Points[0]</c> 的直线（写出器据此决定擦嘴方向）。
/// </param>
/// <param name="Section">挤出截面（内部桥为圆形）。</param>
/// <param name="NarrowVariable">细墙变宽线：线宽可小于层厚（原版细墙不夹取，最小宽为喷嘴直径的 1/3）。</param>
/// <param name="TreeSupportWipe">树形支撑（<c>support_type</c> 为 tree 类）的支撑路径，原版按单条路径写出：擦嘴照原版树形支撑的写法，不反向。由配置推出，不进规范字节。</param>
/// <summary>
/// 填充路径的串接单元（<see cref="ExtrusionPath.FillTag"/>）：所属填充集合号（区域内，−1 为不属于集合）、集合不排序、本路径可反向，所属岛（物体层 lslice 号，−1 为未知）。
/// </summary>
internal readonly record struct FillChainTag(int Collection, bool NoSort, bool Reversible, int Island = -1);

public readonly record struct PathAttributes(byte OverhangGrade, bool LoopWithGap = false, CrossSection Section = CrossSection.RoundedRectangle, bool NarrowVariable = false, bool TreeSupportWipe = false);

/// <summary>
/// 斜接缝的一段（原版 ExtrusionPathSloped::Slope）：写出器沿本段累计长度 s / 总长 S 线性插值 Z 比 = lerp(<see cref="ZBegin"/>, <see cref="ZEnd"/>, s/S)、E 比 =
/// lerp(<see cref="EBegin"/>, <see cref="EEnd"/>, s/S)，
/// 逐段取段终点处的值：Z = 层顶 − <see cref="LayerThicknessNm"/> × (1 − Z 比)，E 乘 E 比与 <see cref="FlowRatio"/>。
/// 外墙、内墙角色的速度取 min(角色速度, <c>scarf_joint_speed</c>)。斜坡段的裁剪不重算起止比（原版如此）。
/// </summary>
/// <param name="LayerThicknessNm">Z 下降的基准：墙环所在区域的层厚（原版取路径截面高；厚桥 Overhang wall 段截面高大于层厚，按层厚封住，硬件安全）。</param>
/// <param name="JointSpeed"><c>scarf_joint_speed</c> 的数值。</param>
/// <param name="JointSpeedPercent">为墙速度的百分数。</param>
public sealed record ScarfSlope(double ZBegin, double EBegin, double ZEnd, double EEnd, long LayerThicknessNm, double FlowRatio, double JointSpeed, bool JointSpeedPercent)
{
    /// <summary>Z 不变的段（结束段）〔原版 is_flat，is_approx〕。</summary>
    public bool IsFlat => Math.Abs(ZBegin - ZEnd) < 1e-10;

    /// <summary>在比例 <paramref name="t"/> ∈ [0, 1] 处的 Z 比与 E 比。</summary>
    public (double Z, double E) At(double t) => (ZBegin + ((ZEnd - ZBegin) * t), EBegin + ((EEnd - EBegin) * t));

    /// <summary>Z 比 <paramref name="z"/> 对应的高度：层顶 − 层厚 × (1 − z)，半上取整到 nm。</summary>
    public long ZNm(long layerTopNm, double z) => layerTopNm - (long)Math.Floor((LayerThicknessNm * (1.0 - z)) + 0.5);

    /// <summary>斜坡段的速度：min(<paramref name="roleSpeed"/>, <c>scarf_joint_speed</c>)（百分比按 <paramref name="roleSpeed"/>）。</summary>
    public double Speed(double roleSpeed) => Math.Min(roleSpeed, JointSpeedPercent ? roleSpeed * JointSpeed / 100.0 : JointSpeed);

    internal void WriteCanonical(CanonicalWriter writer)
    {
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(ZBegin));
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(EBegin));
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(ZEnd));
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(EEnd));
        writer.WriteInt64(LayerThicknessNm);
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(FlowRatio));
        writer.WriteInt64(BitConverter.DoubleToInt64Bits(JointSpeed));
        writer.WriteBool(JointSpeedPercent);
    }
}

/// <summary>一条挤出路径。<see cref="Points"/> 为打印顺序、热床坐标 nm；闭合路径终点不重复首点，回到首点由写出器写出；闭合墙环的 Points[0] 即接缝。挤出量由写出器按截面模型 A(w, h) 计算。</summary>
public sealed class ExtrusionPath : ICanonicalWritable
{
    private readonly Point2[] _points;

    public ExtrusionPath(
        Point2[] points,
        bool closed,
        long widthNm,
        long heightNm,
        ExtrusionRole role,
        bool firstLayer,
        PathAttributes attributes,
        PathSource? source)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Length < (closed ? 3 : 2))
        {
            throw new ArgumentException("path has too few points", nameof(points));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthNm);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightNm);
        if (IsSolidInfill(role) && widthNm < heightNm && !attributes.NarrowVariable)
        {
            // 墙与稀疏 w < h 照原版照打；实心 w′ < h 原版 with_spacing 报错，P5 已判 INFILL_WIDTH，此处为不变式。
            throw new ArgumentException("solid infill paths need width >= height (S-WAL-000 3.1.4; D-WLH-001)", nameof(widthNm));
        }

        if (attributes.Section == CrossSection.Circle && heightNm != widthNm)
        {
            throw new ArgumentException("circular cross-section paths need height == width (ADR-040 v0.3c rule 5; S-GC-001 3.1.2)", nameof(heightNm));
        }

        _points = (Point2[])points.Clone();
        Closed = closed;
        WidthNm = widthNm;
        HeightNm = heightNm;
        Role = role;
        FirstLayer = firstLayer;
        Attributes = attributes;
        Source = source;
    }

    public ReadOnlySpan<Point2> Points => _points;

    public bool Closed { get; }

    public long WidthNm { get; }

    /// <summary>挤出高度；墙与填充为所在区域的层厚。</summary>
    public long HeightNm { get; }

    public ExtrusionRole Role { get; }

    /// <summary>是否按"首层"取速度、温度等：来自区域的路径 = <c>Source.GroupLayer == 0</c>；其他路径由产出阶段按各自规格给出。</summary>
    public bool FirstLayer { get; }

    public PathAttributes Attributes { get; }

    /// <summary>来源区域；不来自区域的路径（塔、裙边、Brim、支撑）为 null。</summary>
    public PathSource? Source { get; }

    /// <summary>逐段 Overhang wall 标记（墙路径）：第 i 段为 Points[i] 到 Points[i + 1]（闭合路径末段回到首点）。null 表示整条按 <see cref="Role"/>。</summary>
    public IReadOnlyList<bool>? OverhangSegments { get; init; }

    /// <summary>
    /// 同实例下一层的 lslices（共用表），供 P8 按原版求悬垂距离与降速。只挂在层 ≥ 1 的墙、桥接、内部桥接路径上，同一（实例，层）共用一个对象；确定地导出，不进规范字节。
    /// </summary>
    public Geo.PolygonSet? LowerOutline { get; init; }

    /// <summary>同实例下一层的卷边线（原版 prev_curled_extrusions），只在卷边降速生效时随 <see cref="LowerOutline"/> 挂上；其余为 null。不进规范字节。</summary>
    internal Walls.CurledLineSet? CurledBelow { get; init; }

    /// <summary>
    /// 小支撑周边速度（mm/s；原版 extrude_support 的 speed_for_path）：支撑类路径长度 ≤ 2π·<c>small_support_perimeter_threshold</c> 时由 P6s 按
    /// <c>small_support_perimeter_speed</c>（0 = 基准速度的 50%）求出，
    /// 取代角色键速度。null 为不适用。只在有值时追加进规范字节。
    /// </summary>
    public double? SmallSupportSpeedMmS { get; init; }

    /// <summary>
    /// 变线宽墙的定宽段：Overhang wall 段在非厚桥时保留本段线宽（原版 extrusion_paths_append 对非桥流量 with_width(结点线宽)），
    /// 不换成桥线宽。classic 墙为 false。只在为真时追加进规范字节。
    /// </summary>
    public bool VariableWidth { get; init; }

    /// <summary>斜接缝的斜坡段与结束段；其余路径（含斜接缝环的平段）为 null。只在有值时追加进规范字节。</summary>
    public ScarfSlope? Slope { get; init; }

    /// <summary>
    /// 斜接缝环最后一段上的擦嘴路径（原版平段 + 结束段，按打印次序）：写出器按带间隙环的口径擦嘴，起点为本路径终点。
    /// 按线宽切开的变线宽墙环最后一段同样带上整环的打印点列。其余路径为 null。不进规范字节。
    /// </summary>
    public Point2[]? ScarfWipe { get; init; }

    /// <summary>
    /// 按线宽切开的变线宽开放墙线（Arachne 奇数线）最后一段上的擦嘴路径（原版 extrude_multi_path 的 m_wipe.update_path）：整条墙线按打印次序的点列，末点为本路径终点；
    /// 写出器按开放路径的口径沿它反向回走。其余路径为 null。不进规范字节。
    /// </summary>
    public Point2[]? WipeTrail { get; init; }

    /// <summary>
    /// 小周长墙环的路径（原版 extrude_loop：整环（裁接缝间隙前）长度 ≤ 2π·<c>small_perimeter_threshold</c> 时，环内外墙、内墙段取小周长速度，Overhang wall 段不取）：
    /// P7 按区域阈值（<see cref="Walls.RegionWalls.SmallPerimeterLengthNm"/>）标上，写出器改取 <see cref="GCode.WriterSettings.SmallPerimeterSpeed"/>。只在为真时追加进规范字节。
    /// </summary>
    public bool SmallPerimeter { get; init; }

    /// <summary>圆弧段（<c>enable_arc_fitting</c> 开、非螺旋时 P5 / P6 / P6s 的拟合结果）：按两端顶点登记，写出器对相邻两点查到圆弧即写 G2 / G3。其余路径为 null。只在有值时追加进规范字节。</summary>
    internal PathArcs? Arcs { get; init; }

    /// <summary>Local-Z 子层片段裁剪前的线宽与截面高：本路径的截面高已改为子层流量高；写出器求 Overhang wall 段的桥接流量时按这组原值求，再按 流量高 / 段高 缩放。其余路径为 null。不进规范字节。</summary>
    internal (long WidthNm, long HeightNm)? LocalZOriginal { get; init; }

    /// <summary>填充路径的串接单元：P7 记下所属填充集合、集合是否不排序、本路径能否反向，供 Local-Z 裁分后照原版重新串接。墙、支撑等为 null。不进规范字节。</summary>
    internal FillChainTag? FillTag { get; init; }

    /// <summary>
    /// 槽位式混色子层片段的流量比例 子层高 / 槽层高（原版 <c>m_sub_layer_flow_ratio</c>）：本路径的线宽与截面高已按它改写；
    /// 写出器求 Overhang wall 段的桥接流量时按 <see cref="LocalZOriginal"/> 求出原流量后乘它。其余路径为 null。不进规范字节。
    /// </summary>
    internal double? SubLayerFlowRatio { get; init; }

    /// <summary>
    /// 螺旋区域墙环的接缝间隙 g（nm）：P7 对螺旋区域的环不裁间隙，写出器判定本层不按螺旋写（首层有 brim、裙边层等）时照原版在实际位置切开后再裁 g。
    /// 其余路径为 0。只在 &gt; 0 时追加进规范字节。
    /// </summary>
    internal long SpiralGapNm { get; init; }

    /// <summary>螺旋区域墙环的原环（P4 / 接缝放置之后的走向）与逐边 Overhang wall 标记：写出器按实际位置重新切开时从原环切（原版只对原环 split_at 一次），不带 P7 切开时插入的点。其余路径为 null。不进规范字节。</summary>
    internal Point2[]? SpiralRing { get; init; }

    /// <summary><see cref="SpiralRing"/> 的逐边 Overhang wall 标记；无区外段时为 null。</summary>
    internal IReadOnlyList<bool>? SpiralRingFlags { get; init; }

    /// <summary>
    /// <see cref="SpiralRing"/> 的逐点 Z 抗锯齿偏移（nm）：原版先对原环做 Z 轮廓、写出时再从实际位置切开，切开后路径带 <see cref="ContourZNm"/>。原环未做轮廓时为 null。
    /// </summary>
    internal long[]? SpiralRingZNm { get; init; }

    /// <summary>
    /// 墙环的最后一条路径上记环的类型（外轮廓 / 孔，P5 的 <see cref="LoopKind"/>）：写出器据此在外墙环打完后照原版内移（<c>wipe_on_loops</c>，<see cref="GCode.LoopInwardMove"/>）。
    /// 环的其余路径与非墙环路径为 null。由墙环决定，不进规范字节。
    /// </summary>
    internal LoopKind? LoopEnd { get; init; }

    /// <summary>外墙环的第一条路径上记接缝内侧点 From 与接缝点 To（<c>wipe_before_external_loop</c>）：写出器先写一条从 From 到 To 的不挤出路径，再照常写本路径。其余路径为 null。不进规范字节。</summary>
    internal (Point2 From, Point2 To)? BeforeExternal { get; init; }

    /// <summary>写出前空驶的终点：带 <see cref="BeforeExternal"/> 时为接缝内侧点，否则为首点。</summary>
    internal Point2 EntryPoint => BeforeExternal is { } be ? be.From : _points[0];

    /// <summary>写出器为 <see cref="BeforeExternal"/> 造的不挤出路径（两点，原版 <c>set_force_no_extrusion</c>）；其余路径为 false。</summary>
    internal bool NoExtrusion { get; init; }

    /// <summary>外墙环的最后一条路径上记内收擦嘴的支撑（<c>wipe_inward</c>，<see cref="GCode.WipeInward"/>）：本区域本岛此前已写出的墙线与其中的内墙线、环首路径线宽。只在开关开时记；其余路径为
    /// null。不进规范字节。</summary>
    internal WipeInwardSupport? WipeSupport { get; init; }

    internal ExtrusionPath WithWipeSupport(WipeInwardSupport support) => CopyWith(LoopEnd, BeforeExternal, support);

    internal ExtrusionPath WithLoopEnd(LoopKind kind) => CopyWith(kind, BeforeExternal, WipeSupport);

    internal ExtrusionPath WithBeforeExternal(Point2 from, Point2 to) => CopyWith(LoopEnd, (from, to), WipeSupport);

    /// <summary>接缝内侧点到接缝点的不挤出路径（<see cref="NoExtrusion"/>）：线宽、层厚、角色、属性与来源取本路径（原版复制 <c>paths.front()</c>），不带斜坡与小周长标记。</summary>
    internal ExtrusionPath BeforeExternalPath()
    {
        (Point2 from, Point2 to) = BeforeExternal ?? throw new InvalidOperationException("path has no before-external point");
        return new([from, to], false, WidthNm, HeightNm, Role, FirstLayer, Attributes, Source) { NoExtrusion = true };
    }

    internal ExtrusionPath WithAttributes(PathAttributes attributes) => CopyWith(LoopEnd, BeforeExternal, WipeSupport, attributes);

    private ExtrusionPath CopyWith(LoopKind? loopEnd, (Point2 From, Point2 To)? beforeExternal, WipeInwardSupport? wipeSupport, PathAttributes? attributes = null) =>
        new(_points, Closed, WidthNm, HeightNm, Role, FirstLayer, attributes ?? Attributes, Source)
        {
            OverhangSegments = OverhangSegments,
            LowerOutline = LowerOutline,
            CurledBelow = CurledBelow,
            SmallSupportSpeedMmS = SmallSupportSpeedMmS,
            VariableWidth = VariableWidth,
            Slope = Slope,
            ScarfWipe = ScarfWipe,
            WipeTrail = WipeTrail,
            SmallPerimeter = SmallPerimeter,
            Arcs = Arcs,
            SpiralGapNm = SpiralGapNm,
            SpiralRing = SpiralRing,
            SpiralRingFlags = SpiralRingFlags,
            SpiralRingZNm = SpiralRingZNm,
            LocalZOriginal = LocalZOriginal,
            SubLayerFlowRatio = SubLayerFlowRatio,
            ContourZNm = ContourZNm,
            FillTag = FillTag,
            LoopEnd = loopEnd,
            BeforeExternal = beforeExternal,
            WipeSupport = wipeSupport,
        };

    /// <summary>Z 抗锯齿的逐点 Z 偏移（nm，相对本层名义 Z，与 <see cref="Points"/> 一一对应）：P7 按网格重采样后给出，路径点已换成重采样点；闭合路径回到首点用首点的值。其余路径为 null。只在有值时追加进规范字节。</summary>
    internal long[]? ContourZNm { get; init; }

    /// <summary>
    /// 同一路径换成 Z 抗锯齿重采样的点列 <paramref name="points"/> 与逐点 Z 偏移 <paramref name="contourZ"/>；逐段 Overhang wall 标记换成 <paramref name="overhangSegments"/>；
    /// 圆弧拟合结果丢弃（原版 z_contoured 路径不用拟合结果）；其余字段原样带上。
    /// </summary>
    /// <summary>同一路径换成 Z 抗锯齿重采样后的螺旋原环 <paramref name="ring"/>、逐边标记与逐点偏移（<see cref="SpiralRingZNm"/>）；其余字段原样。</summary>
    internal ExtrusionPath WithSpiralRing(Point2[] ring, IReadOnlyList<bool>? ringFlags, long[] ringZ) =>
        new(_points, Closed, WidthNm, HeightNm, Role, FirstLayer, Attributes, Source)
        {
            OverhangSegments = OverhangSegments,
            LowerOutline = LowerOutline,
            CurledBelow = CurledBelow,
            SmallSupportSpeedMmS = SmallSupportSpeedMmS,
            VariableWidth = VariableWidth,
            Slope = Slope,
            ScarfWipe = ScarfWipe,
            WipeTrail = WipeTrail,
            SmallPerimeter = SmallPerimeter,
            Arcs = Arcs,
            SpiralGapNm = SpiralGapNm,
            SpiralRing = ring,
            SpiralRingFlags = ringFlags,
            SpiralRingZNm = ringZ,
            LoopEnd = LoopEnd,
            BeforeExternal = BeforeExternal,
            WipeSupport = WipeSupport,
            LocalZOriginal = LocalZOriginal,
            SubLayerFlowRatio = SubLayerFlowRatio,
            ContourZNm = ContourZNm,
            FillTag = FillTag,
        };

    internal ExtrusionPath WithContour(Point2[] points, long[] contourZ, IReadOnlyList<bool>? overhangSegments) =>
        new(points, Closed, WidthNm, HeightNm, Role, FirstLayer, Attributes, Source)
        {
            OverhangSegments = overhangSegments,
            LowerOutline = LowerOutline,
            CurledBelow = CurledBelow,
            SmallSupportSpeedMmS = SmallSupportSpeedMmS,
            VariableWidth = VariableWidth,
            Slope = Slope,
            ScarfWipe = ScarfWipe,
            WipeTrail = WipeTrail,
            SmallPerimeter = SmallPerimeter,
            Arcs = null,
            SpiralGapNm = SpiralGapNm,
            SpiralRing = SpiralRing,
            SpiralRingFlags = SpiralRingFlags,
            SpiralRingZNm = SpiralRingZNm,
            LoopEnd = LoopEnd,
            BeforeExternal = BeforeExternal,
            WipeSupport = WipeSupport,
            LocalZOriginal = LocalZOriginal,
            SubLayerFlowRatio = SubLayerFlowRatio,
            ContourZNm = contourZ,
            FillTag = FillTag,
        };

    internal ExtrusionPath WithSmallPerimeter() =>
        new(_points, Closed, WidthNm, HeightNm, Role, FirstLayer, Attributes, Source)
        {
            OverhangSegments = OverhangSegments,
            LowerOutline = LowerOutline,
            CurledBelow = CurledBelow,
            SmallSupportSpeedMmS = SmallSupportSpeedMmS,
            VariableWidth = VariableWidth,
            Slope = Slope,
            ScarfWipe = ScarfWipe,
            WipeTrail = WipeTrail,
            SmallPerimeter = true,
            Arcs = Arcs,
            SpiralGapNm = SpiralGapNm,
            SpiralRing = SpiralRing,
            SpiralRingFlags = SpiralRingFlags,
            SpiralRingZNm = SpiralRingZNm,
            LoopEnd = LoopEnd,
            BeforeExternal = BeforeExternal,
            WipeSupport = WipeSupport,
            ContourZNm = ContourZNm,
            FillTag = FillTag,
        };

    /// <summary>同一路径改为槽位式混色子层片段：线宽、截面高换成 <paramref name="widthNm"/>、<paramref name="heightNm"/>（截面按圆角矩形），记下原线宽与原截面高和流量比例 <paramref
    /// name="ratio"/>。</summary>
    internal ExtrusionPath WithSubLayer(long widthNm, long heightNm, double ratio) =>
        new(_points, Closed, widthNm, heightNm, Role, FirstLayer, Attributes with { Section = CrossSection.RoundedRectangle }, Source)
        {
            OverhangSegments = OverhangSegments,
            LowerOutline = LowerOutline,
            CurledBelow = CurledBelow,
            SmallSupportSpeedMmS = SmallSupportSpeedMmS,
            VariableWidth = VariableWidth,
            Slope = Slope,
            ScarfWipe = ScarfWipe,
            WipeTrail = WipeTrail,
            SmallPerimeter = SmallPerimeter,
            Arcs = Arcs,
            SpiralGapNm = SpiralGapNm,
            SpiralRing = SpiralRing,
            SpiralRingFlags = SpiralRingFlags,
            SpiralRingZNm = SpiralRingZNm,
            LoopEnd = LoopEnd,
            BeforeExternal = BeforeExternal,
            WipeSupport = WipeSupport,
            LocalZOriginal = (WidthNm, HeightNm),
            SubLayerFlowRatio = ratio,
            ContourZNm = ContourZNm,
            FillTag = FillTag,
        };

    internal ExtrusionPath WithSmallSupportSpeed(double? speed) =>
        new(_points, Closed, WidthNm, HeightNm, Role, FirstLayer, Attributes, Source)
        {
            OverhangSegments = OverhangSegments,
            LowerOutline = LowerOutline,
            CurledBelow = CurledBelow,
            SmallSupportSpeedMmS = speed,
            VariableWidth = VariableWidth,
            Slope = Slope,
            ScarfWipe = ScarfWipe,
            WipeTrail = WipeTrail,
            SmallPerimeter = SmallPerimeter,
            Arcs = Arcs,
            SpiralGapNm = SpiralGapNm,
            SpiralRing = SpiralRing,
            SpiralRingFlags = SpiralRingFlags,
            SpiralRingZNm = SpiralRingZNm,
            LoopEnd = LoopEnd,
            BeforeExternal = BeforeExternal,
            WipeSupport = WipeSupport,
            ContourZNm = ContourZNm,
            FillTag = FillTag,
        };

    private static bool IsSolidInfill(ExtrusionRole role) => role is ExtrusionRole.InternalSolidInfill or ExtrusionRole.TopSurface or ExtrusionRole.BottomSurface;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePoints(_points);
        writer.WriteBool(Closed);
        writer.WriteInt64(WidthNm);
        writer.WriteInt64(HeightNm);
        writer.WriteByte((byte)Role);
        writer.WriteBool(FirstLayer);
        writer.WriteByte(Attributes.OverhangGrade);
        writer.WriteBool(Attributes.LoopWithGap);
        writer.WriteByte((byte)Attributes.Section);
        writer.WriteBool(Attributes.NarrowVariable);
        writer.WriteBool(Source.HasValue);
        if (Source is PathSource s)
        {
            writer.WriteInt32(s.Group.Value);
            writer.WriteInt32(s.GroupLayer);
            writer.WriteInt32(s.Region);
            writer.WriteInt32(s.Config is Slicing.RegionConfigRef c ? c.Index : -1);
        }

        if (OverhangSegments is { } flags)
        {
            writer.WriteCount(flags.Count); // 只在有区外段时追加
            foreach (bool f in flags)
            {
                writer.WriteBool(f);
            }
        }

        if (SmallSupportSpeedMmS is double v)
        {
            writer.WriteInt64(BitConverter.DoubleToInt64Bits(v)); // 只在有值时追加（S6）
        }

        if (Slope is { } slope)
        {
            writer.WriteByte(0x5C); // 只在斜接缝段追加
            slope.WriteCanonical(writer);
        }

        if (VariableWidth)
        {
            writer.WriteByte(0xA7); // 只在变线宽墙段追加
        }

        if (SmallPerimeter)
        {
            writer.WriteByte(0x5E); // 只在小周长墙环追加
        }

        Arcs?.WriteCanonical(writer); // 只在有圆弧段时追加
        if (SpiralGapNm > 0)
        {
            writer.WriteByte(0x5F); // 只在螺旋区域墙环追加
            writer.WriteInt64(SpiralGapNm);
        }

        if (ContourZNm is { } dz)
        {
            writer.WriteByte(0x2A); // 只在 Z 抗锯齿路径追加
            writer.WriteCount(dz.Length);
            foreach (long z in dz)
            {
                writer.WriteInt64(z);
            }
        }
    }
}

/// <summary>块内的一段路径：<see cref="Owner"/> 非空时为一个 EXCLUDE_OBJECT 片段，为空时写在对象标签之外——全局片段（裙边、塔等，<see cref="Attribution"/> 为空），或物体 brim
/// 片段（<see cref="Attribution"/> 为产出它的实例）。</summary>
public sealed class PathSegment : ICanonicalWritable
{
    private readonly ExtrusionPath[] _paths;

    /// <summary>对象片段（<paramref name="obj"/> 非空，归属即该实例）或全局片段（为空，无归属）。</summary>
    public PathSegment(ObjectRef? obj, IReadOnlyList<ExtrusionPath> paths)
        : this(obj, obj, paths)
    {
    }

    private PathSegment(ObjectRef? obj, ObjectRef? attribution, IReadOnlyList<ExtrusionPath> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Owner = obj;
        Attribution = attribution;
        _paths = new ExtrusionPath[paths.Count];
        bool anyBrim = false, allBrim = true;
        for (int i = 0; i < _paths.Length; i++)
        {
            _paths[i] = paths[i];
            if (obj is null && _paths[i].Source.HasValue)
            {
                throw new ArgumentException("paths outside object labels must not come from a region (ADR-040 D7 rule 7)", nameof(paths));
            }

            anyBrim |= _paths[i].Role == ExtrusionRole.Brim;
            allBrim &= _paths[i].Role == ExtrusionRole.Brim;
        }

        // 物体 brim 只在"标签外、带归属"的片段里，这种片段只装 brim。
        if (anyBrim && (obj is not null || attribution is null || !allBrim))
        {
            throw new ArgumentException("object brim paths must be in a brim segment: outside object labels, with an attribution, brim only (ADR-040 v0.5o rule 7a)", nameof(paths));
        }

        if (obj is null && attribution is not null && !allBrim)
        {
            throw new ArgumentException("a segment outside object labels with an attribution may hold brim paths only (ADR-040 v0.5o rule 7a)", nameof(paths));
        }
    }

    /// <summary>物体 brim 片段：写在对象标签之外，归属为产出该 brim 区的实例。</summary>
    public static PathSegment Brim(ObjectRef attribution, IReadOnlyList<ExtrusionPath> paths) => new(null, attribution, paths);

    /// <summary>对象实例（写 EXCLUDE_OBJECT 标签）；null 表示写在对象标签之外。</summary>
    public ObjectRef? Owner { get; }

    /// <summary>归属实例：对象片段即 <see cref="Owner"/>；物体 brim 片段为产出它的实例；全局片段为 null。</summary>
    public ObjectRef? Attribution { get; }

    /// <summary>按打印先后。</summary>
    public ReadOnlySpan<ExtrusionPath> Paths => _paths;

    internal void ReplacePath(int index, ExtrusionPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Role != _paths[index].Role || path.Source != _paths[index].Source)
        {
            throw new ArgumentException("replacement must keep the role and source", nameof(path));
        }

        _paths[index] = path;
    }

    /// <summary>Local-Z 子层路径的打印 Z（nm；原版 pass_z = 子层 print_z）：写出器在本片段前移到此 Z，片段内空驶与抬升以此为层高；null 为本层名义 Z。不进规范字节。</summary>
    internal long? LocalZNm { get; init; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(Owner.HasValue);
        if (Owner is ObjectRef o)
        {
            writer.WriteInt32(o.ObjectIndex.Value);
            writer.WriteInt32(o.Instance.Value);
        }
        else
        {
            writer.WriteBool(Attribution.HasValue); // 标签外片段：有无归属
            if (Attribution is ObjectRef a)
            {
                writer.WriteInt32(a.ObjectIndex.Value);
                writer.WriteInt32(a.Instance.Value);
            }
        }

        writer.WriteCount(_paths.Length);
        foreach (ExtrusionPath p in _paths)
        {
            p.WriteCanonical(writer);
        }
    }
}

public sealed class ToolBlock : ICanonicalWritable
{
    private readonly PathSegment[] _segments;

    public ToolBlock(FilamentId filament, ToolId tool, IReadOnlyList<PathSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        Filament = filament;
        Tool = tool;
        _segments = new PathSegment[segments.Count];
        for (int i = 0; i < _segments.Length; i++)
        {
            _segments[i] = segments[i];
        }
    }

    public FilamentId Filament { get; }

    public ToolId Tool { get; }

    /// <summary>按打印先后。</summary>
    public ReadOnlySpan<PathSegment> Segments => _segments;

    /// <summary>只换刀、不打印的块：原版把区域的内墙耗材计入层耗材集合，本层没有内墙路径时也换到该耗材。只有此类块可以没有路径；不进规范字节（块空与否已在片段数中）。</summary>
    public bool Reserved { get; init; }

    /// <summary>擦拭塔指定耗材插入的空块：原版把塔耗材追加在层耗材表末尾，首层不再重排，故首层排在最后。只用于层内排序，不进规范字节。</summary>
    public bool TowerInsert { get; init; }

    /// <summary>Local-Z 子层路径的一段：P7t 在本层名义块之前排出的子层块，片段带 <see cref="PathSegment.LocalZNm"/>。与相邻块可同耗材（不换刀）。不进规范字节。</summary>
    internal bool LocalZ { get; init; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(Filament.Value);
        writer.WriteInt32(Tool.Value);
        writer.WriteCount(_segments.Length);
        foreach (PathSegment s in _segments)
        {
            s.WriteCanonical(writer);
        }
    }
}

/// <summary>一个输出层的路径。P7 产出时块按 <see cref="FilamentId"/> 升序（未定序）；P7t 只重排块的先后。空层（<see cref="Blocks"/> 为空）仍是输出层。</summary>
public sealed class LayerToolpaths : ICanonicalWritable
{
    private readonly ToolBlock[] _blocks;

    public LayerToolpaths(int outputLayer, long zNm, IReadOnlyList<ToolBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentOutOfRangeException.ThrowIfNegative(outputLayer);
        OutputLayer = outputLayer;
        ZNm = zNm;
        _blocks = new ToolBlock[blocks.Count];
        for (int i = 0; i < _blocks.Length; i++)
        {
            _blocks[i] = blocks[i];
            if (i > 0 && _blocks[i - 1].Filament == _blocks[i].Filament && !_blocks[i - 1].LocalZ && !_blocks[i].LocalZ)
            {
                throw new ArgumentException("adjacent tool blocks must use different filaments", nameof(blocks));
            }
        }
    }

    public int OutputLayer { get; }

    /// <summary>层顶 Z，打印坐标 nm。</summary>
    public long ZNm { get; }

    public ReadOnlySpan<ToolBlock> Blocks => _blocks;

    /// <summary>P7 排序时照原版丢弃的无上级墙环数（<see cref="InstanceOrderer.OrphanLoops"/>）：内部诊断，不出用户警告。只在 P7 刚排出时有值；块变换不带过，不进规范字节。</summary>
    internal int OrphanWallLoops { get; init; }

    /// <summary>P7 改派表求出的层内顺序（有冲刷进填充 / 进物体改派时才有，否则 null）。P7t 按块重算须与之相同，否则内部错误。不进规范字节（规范字节已含改派后的块）。</summary>
    public IReadOnlyList<FilamentId>? FlushOrder { get; init; }

    /// <summary>
    /// P7 改派表的层耗材集合（擦拭塔指定耗材插入前；有改派时才有，否则 null）。改派可以把部分交给塔指定耗材 w〔原版 w 在
    /// ensure_perimeters_infills_order 之前已插入层表〕，w 因此可有实块；P7t 求初始工具与塔层范围用的"插入前"各层只取本集合中的块。不进规范字节。
    /// </summary>
    internal IReadOnlySet<int>? FlushSet { get; init; }

    /// <summary>本层的 Local-Z 子层路径（P7 裁出，按物体、子层序）；P7t 排成 <see cref="ToolBlock.LocalZ"/> 块放在名义块之前。没有时为 null。块变换原样带过；不进规范字节。</summary>
    internal IReadOnlyList<LocalZPass>? LocalZPasses { get; init; }

    /// <summary>本层槽位式混色的子层组（P7 由 <see cref="Mixed.MixedSlotPlanner.Resolve"/> 求出）：P7t 在冲刷排序之后按组的分量次序调整名义块序。没有时为 null。块变换原样带过；不进规范字节。</summary>
    internal IReadOnlyList<Mixed.SlotSubLayerGroup>? SlotGroups { get; init; }

    /// <summary>逐件打印时各物体在本层的子层组（物体下标 → 组；各物体按自己的层表解析）：P7t 扁平序列按实例换成本物体的 <see cref="SlotGroups"/>。逐层或没有子层组时为 null。块变换原样带过；不进规范字节。</summary>
    internal IReadOnlyDictionary<int, IReadOnlyList<Mixed.SlotSubLayerGroup>>? SlotGroupsByObject { get; init; }

    /// <summary>
    /// 按墙圈分组的手动图案的层（原版 preserve_extruder_order、get_custom_seq）：本层按原版收集次序（逐物体、逐区域：外墙展开、内墙展开、填充各用途，去重保序）求出的耗材序；
    /// P7t 照它排块，不做冲刷排序与前瞻，只按在用工具旋转。没有分组展开出两个以上耗材时为 null。块变换原样带过；不进规范字节。
    /// </summary>
    internal IReadOnlyList<FilamentId>? PreserveOrder { get; init; }

    /// <summary>
    /// 逐件打印时各物体自己的收集次序（物体下标 → 次序；原版逐物体 <c>ToolOrdering(object, …)</c>，<c>collect_extruders</c> 只收本物体）：没有分组展开出两个以上耗材的物体不在表中（原版该物体本层不保序）。
    /// 只在逐件且 <see cref="PreserveOrder"/> 非 null 时给出；P7t 的逐件扁平序列按实例取本物体的（<see cref="ToolChange.SequentialFlatten"/>）。块变换原样带过；不进规范字节。
    /// </summary>
    internal IReadOnlyDictionary<int, IReadOnlyList<FilamentId>>? PreserveOrderByObject { get; init; }

    /// <summary>换掉 <see cref="PreserveOrder"/>，其余原样（槽位式混色时保序层的耗材表照原版升序）。</summary>
    internal LayerToolpaths WithPreserveOrder(IReadOnlyList<FilamentId>? order) => WithPreserveOrder(order, PreserveOrderByObject);

    /// <summary>换掉 <see cref="PreserveOrder"/> 与 <see cref="PreserveOrderByObject"/>，其余原样。</summary>
    internal LayerToolpaths WithPreserveOrder(IReadOnlyList<FilamentId>? order, IReadOnlyDictionary<int, IReadOnlyList<FilamentId>>? byObject)
    {
        Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? withBrimAt = WithBrimAt;
        return new LayerToolpaths(OutputLayer, ZNm, _blocks)
        {
            FlushOrder = FlushOrder,
            FlushSet = FlushSet,
            RetractZones = RetractZones,
            Crossing = Crossing,
            LocalZPasses = LocalZPasses,
            SlotGroups = SlotGroups,
            SlotGroupsByObject = SlotGroupsByObject,
            PreserveOrder = order,
            PreserveOrderByObject = byObject,
            Replan = Replan,
            WithBrimAt = withBrimAt is null ? null : b => withBrimAt(b).WithPreserveOrder(order, byObject),
            BrimGroups = BrimGroups,
        };
    }

    /// <summary>P7t 用：在块前插入排好的 Local-Z 子层块（<see cref="ToolBlock.LocalZ"/>）；块首重排对它们原样返回。</summary>
    internal LayerToolpaths WithLocalZPhases(ToolBlock[] phases)
    {
        if (phases.Length == 0)
        {
            return this;
        }

        var blocks = new ToolBlock[phases.Length + _blocks.Length];
        Array.Copy(phases, blocks, phases.Length);
        Array.Copy(_blocks, 0, blocks, phases.Length, _blocks.Length);
        int k = phases.Length;
        Func<int, Geo.Point2, bool, ToolBlock>? replan = Replan;
        Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? withBrimAt = WithBrimAt;
        return new LayerToolpaths(OutputLayer, ZNm, blocks)
        {
            RetractZones = RetractZones,
            Crossing = Crossing,
            FlushOrder = FlushOrder,
            FlushSet = FlushSet,
            SlotGroups = SlotGroups,
            PreserveOrder = PreserveOrder,
            PreserveOrderByObject = PreserveOrderByObject,
            SlotGroupsByObject = SlotGroupsByObject,
            Replan = replan is null ? null : (i, p, d) => i < k ? LocalZSplit.RechainFrom(blocks[i], p) : replan(i - k, p, d),
            WithBrimAt = withBrimAt is null ? null : b => withBrimAt(b).WithLocalZPhases(phases),
            BrimGroups = BrimGroups,
        };
    }

    /// <summary>P7t 用：插入前的本层（有 <see cref="FlushSet"/> 时只留集合中耗材的块，供排序函数用；块内容不变）。</summary>
    internal LayerToolpaths PreInsertion()
    {
        if (FlushSet is not IReadOnlySet<int> set)
        {
            return this;
        }

        var keep = new List<ToolBlock>(_blocks.Length);
        foreach (ToolBlock b in _blocks)
        {
            if (set.Contains(b.Filament.Value))
            {
                keep.Add(b);
            }
        }

        return keep.Count == _blocks.Length ? this : new LayerToolpaths(OutputLayer, ZNm, keep) { LocalZPasses = LocalZPasses, SlotGroups = SlotGroups, PreserveOrder = PreserveOrder, PreserveOrderByObject = PreserveOrderByObject, SlotGroupsByObject = SlotGroupsByObject };
    }

    /// <summary>
    /// 按给定块首当前点重出第 k 块：片段数、各片段归属与路径集合与原块相同，只有次序与进入点随起点变。P7 给出；块重排后随之换下标；没有时（测试图、反序列化）为 null。不进规范字节。
    /// 第三个参数为喷嘴位置是否已定义（原版 <c>last_pos_defined()</c>；打印开始、无塔换刀之后为假，实例级访问的岛串接不取起点）。
    /// </summary>
    internal Func<int, Geo.Point2, bool, ToolBlock>? Replan { get; init; }

    /// <summary>按"实例 → 打其 brim 的耗材"重出本层（<see cref="WithBrimAtFirstVisit"/> 用）：块序、块耗材不变，串接从 brim 出口起。P7 给出；块重排、去空块后随之变换；没有时为 null。不进规范字节。</summary>
    internal Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? WithBrimAt { get; init; }

    /// <summary>合并 brim 的实例分组（实例 → 同组全部实例，<c>combine_brims</c>）：<see cref="WithBrimAtFirstVisit"/> 把合并 brim 放到组内第一个来访的实例；随块变换同 <see
    /// cref="WithBrimAt"/> 带过；没有合并 brim 时为 null。不进规范字节。</summary>
    internal IReadOnlyDictionary<ObjectRef, IReadOnlyList<ObjectRef>>? BrimGroups { get; init; }

    /// <summary>回抽免判几何：P7 给出，块重排、插空块、去空块、brim 移块时原样带过；没有时（测试图、反序列化）为 <see cref="Paths.RetractZones.Empty"/>。不进规范字节。</summary>
    public RetractZones RetractZones { get; internal set; } = RetractZones.Empty;

    /// <summary>避免跨墙空驶的本层几何（每个实例一份）：<c>reduce_crossing_wall</c> 打开时 P7 给出，随块变换同 <see cref="RetractZones"/> 原样带过；关闭时、测试图、反序列化为 null。不进规范字节。</summary>
    internal CrossingLayer? Crossing { get; set; }

    /// <summary>换掉全部块（块首重排后用），其余不变；<see cref="Replan"/> 照带（裙边定出之后再重排一次）。</summary>
    internal LayerToolpaths WithBlocks(ToolBlock[] blocks) => new(OutputLayer, ZNm, blocks) { FlushOrder = FlushOrder, FlushSet = FlushSet, RetractZones = RetractZones, Crossing = Crossing, LocalZPasses = LocalZPasses, SlotGroups = SlotGroups, SlotGroupsByObject = SlotGroupsByObject, PreserveOrder = PreserveOrder, PreserveOrderByObject = PreserveOrderByObject, Replan = Replan };

    /// <summary>擦拭塔指定耗材：本层没有 <paramref name="filament"/> 的块时按耗材号插入一个只换刀的空块（<see cref="ToolBlock.Reserved"/>），其余块与内容不变；已有时返回本对象。块首重排与
    /// brim 移块的回调按新下标映射，空块不重排。</summary>
    internal LayerToolpaths WithReservedBlock(FilamentId filament, ToolId tool, bool towerInsert = false)
    {
        int at = 0;
        for (; at < _blocks.Length; at++)
        {
            if (_blocks[at].Filament == filament)
            {
                return this;
            }
        }

        at = 0;
        while (at < _blocks.Length && _blocks[at].Filament.Value < filament.Value)
        {
            at++;
        }

        var extra = new ToolBlock(filament, tool, []) { Reserved = true, TowerInsert = towerInsert };
        var blocks = new ToolBlock[_blocks.Length + 1];
        for (int i = 0, k = 0; i < blocks.Length; i++)
        {
            blocks[i] = i == at ? extra : _blocks[k++];
        }

        Func<int, Geo.Point2, bool, ToolBlock>? replan = Replan;
        Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? withBrimAt = WithBrimAt;
        int insertAt = at;
        return new LayerToolpaths(OutputLayer, ZNm, blocks)
        {
            RetractZones = RetractZones,
            Crossing = Crossing,
            FlushOrder = FlushOrder,
            FlushSet = FlushSet,
            LocalZPasses = LocalZPasses,
            SlotGroups = SlotGroups,
            PreserveOrder = PreserveOrder,
            PreserveOrderByObject = PreserveOrderByObject,
            SlotGroupsByObject = SlotGroupsByObject,
            Replan = replan is null ? null : (i, p, d) => i == insertAt ? extra : replan(i < insertAt ? i : i - 1, p, d),
            WithBrimAt = withBrimAt is null ? null : b => withBrimAt(b).WithReservedBlock(filament, tool, towerInsert),
            BrimGroups = BrimGroups,
        };
    }

    /// <summary>P7t 无塔时用：去掉只换刀的空块（<see cref="ToolBlock.Reserved"/>），其余块次序与内容不变；没有这类块时返回本对象。改派顺序随之去掉这些耗材。</summary>
    internal LayerToolpaths WithoutReservedBlocks()
    {
        var keep = new List<int>(_blocks.Length);
        var dropped = new HashSet<FilamentId>();
        for (int i = 0; i < _blocks.Length; i++)
        {
            if (_blocks[i].Reserved)
            {
                dropped.Add(_blocks[i].Filament);
            }
            else
            {
                keep.Add(i);
            }
        }

        if (dropped.Count == 0)
        {
            return this;
        }

        var blocks = new ToolBlock[keep.Count];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = _blocks[keep[i]];
        }

        int[] map = [.. keep];
        Func<int, Geo.Point2, bool, ToolBlock>? replan = Replan;
        Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? withBrimAt = WithBrimAt;
        var flush = new List<FilamentId>();
        foreach (FilamentId f in FlushOrder ?? [])
        {
            if (!dropped.Contains(f))
            {
                flush.Add(f);
            }
        }

        return new LayerToolpaths(OutputLayer, ZNm, blocks)
        {
            RetractZones = RetractZones,
            Crossing = Crossing,
            FlushOrder = FlushOrder is null ? null : flush,
            FlushSet = FlushSet,
            LocalZPasses = LocalZPasses,
            SlotGroups = SlotGroups,
            PreserveOrder = PreserveOrder,
            PreserveOrderByObject = PreserveOrderByObject,
            SlotGroupsByObject = SlotGroupsByObject,
            Replan = replan is null ? null : (i, p, d) => replan(map[i], p, d),
            WithBrimAt = withBrimAt is null ? null : b => withBrimAt(b).WithoutReservedBlocks(),
            BrimGroups = BrimGroups,
        };
    }

    /// <summary>
    /// P7t 定块序之后用：物体 brim 片段改放到按终值块序第一次来访该实例的块里、该实例首次访问时（支撑与各岛之前）（原版 brim 在 first_visit 时由当时的挤出头打，与 brim 耗材无关）。
    /// "来访"指含该实例非纯支撑路径的对象片段（与 <c>ToolchangePlanner.CheckBrimFirstVisit</c> 同口径）。只向前移；移走后原块为空时不移（仍由检查报内部错误）。
    /// 块序与块耗材不变；经 <see cref="WithBrimAt"/> 重出，之后块首重排的 <see cref="Replan"/> 沿用同一指派。没有要移的 brim 或没有 <see cref="WithBrimAt"/> 时返回本对象。
    /// </summary>
    internal LayerToolpaths WithBrimAtFirstVisit()
    {
        var firstVisit = new Dictionary<ObjectRef, (int Block, int Seg)>();
        for (int k = 0; k < _blocks.Length; k++)
        {
            if (_blocks[k].LocalZ)
            {
                continue; // 子层路径不算来访（原版只按名义耗材表求来访）
            }

            ReadOnlySpan<PathSegment> segs0 = _blocks[k].Segments;
            for (int si = 0; si < segs0.Length; si++)
            {
                if (segs0[si].Owner is ObjectRef o && !SupportOnly(segs0[si]))
                {
                    firstVisit.TryAdd(o, (k, si));
                }
            }
        }

        var brimAt = new Dictionary<ObjectRef, FilamentId>();
        for (int k = 0; k < _blocks.Length; k++)
        {
            ReadOnlySpan<PathSegment> segs = _blocks[k].Segments;
            var here = new List<(ObjectRef, FilamentId)>();
            var combined = new List<(ObjectRef Host, int Block, ObjectRef Source)>();
            foreach (PathSegment seg in segs)
            {
                if (seg.Owner is not null || seg.Attribution is not ObjectRef a)
                {
                    continue;
                }

                if (BrimGroups is { } groups && groups.TryGetValue(a, out IReadOnlyList<ObjectRef>? members))
                {
                    ObjectRef? host = null;
                    (int Block, int Seg) best = (int.MaxValue, int.MaxValue);
                    foreach (ObjectRef m in members)
                    {
                        if (firstVisit.TryGetValue(m, out (int Block, int Seg) pos) && (pos.Block < best.Block || (pos.Block == best.Block && pos.Seg < best.Seg)))
                        {
                            best = pos;
                            host = m;
                        }
                    }

                    if (host is ObjectRef h && best.Block <= k)
                    {
                        combined.Add((h, best.Block, a));
                    }
                }
                else if (firstVisit.TryGetValue(a, out (int Block, int Seg) t) && t.Block < k)
                {
                    here.Add((a, _blocks[t.Block].Filament));
                }
            }

            int leaving = here.Count;
            foreach ((ObjectRef _, int block, ObjectRef _) in combined)
            {
                leaving += block < k ? 1 : 0;
            }

            bool canLeave = leaving < segs.Length; // 移走后原块为空时不移（同单件 brim）
            if (here.Count > 0 && canLeave)
            {
                foreach ((ObjectRef a, FilamentId f) in here)
                {
                    brimAt.Add(a, f);
                }
            }

            foreach ((ObjectRef host, int block, ObjectRef source) in combined)
            {
                // 合并 brim 一律写进指派（指派里没有的合并 brim 不出，Emit），原块不能空时留在原处。
                if (block < k && !canLeave)
                {
                    brimAt[source] = _blocks[k].Filament;
                }
                else
                {
                    brimAt[host] = _blocks[block].Filament;
                }
            }
        }

        if (brimAt.Count == 0 || WithBrimAt is null)
        {
            return this;
        }

        LayerToolpaths moved = WithBrimAt(brimAt);
        moved.RetractZones = RetractZones; // 重出的新对象，带上本层免判几何
        moved.Crossing = Crossing;
        return moved;
    }

    private static bool SupportOnly(PathSegment seg)
    {
        foreach (ExtrusionPath p in seg.Paths)
        {
            // 支撑熨烫（不来自区域的熨烫）随支撑出线（原版在 support_fills 里）。
            if (p.Role is not (ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition) && !(p.Role == ExtrusionRole.Ironing && p.Source is null))
            {
                return false;
            }
        }

        return seg.Paths.Length > 0;
    }

    /// <summary>P7t 用：按给定排列返回块重排后的新对象，块内容不变。</summary>
    public LayerToolpaths WithBlockOrder(ReadOnlySpan<int> order)
    {
        if (order.Length != _blocks.Length)
        {
            throw new ArgumentException("order must be a permutation of the blocks", nameof(order));
        }

        var seen = new bool[_blocks.Length];
        var reordered = new ToolBlock[_blocks.Length];
        for (int i = 0; i < order.Length; i++)
        {
            int k = order[i];
            if ((uint)k >= (uint)_blocks.Length || seen[k])
            {
                throw new ArgumentException("order must be a permutation of the blocks", nameof(order));
            }

            seen[k] = true;
            reordered[i] = _blocks[k];
        }

        int[] map = order.ToArray();
        Func<int, Geo.Point2, bool, ToolBlock>? replan = Replan;
        Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? withBrimAt = WithBrimAt;
        return new LayerToolpaths(OutputLayer, ZNm, reordered)
        {
            RetractZones = RetractZones,
            Crossing = Crossing,
            LocalZPasses = LocalZPasses,
            SlotGroups = SlotGroups,
            PreserveOrder = PreserveOrder,
            PreserveOrderByObject = PreserveOrderByObject,
            SlotGroupsByObject = SlotGroupsByObject,
            Replan = replan is null ? null : (i, p, d) => replan(map[i], p, d),
            WithBrimAt = withBrimAt is null ? null : b => withBrimAt(b).WithBlockOrder(map),
            BrimGroups = BrimGroups,
        };
    }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(OutputLayer);
        writer.WriteInt64(ZNm);
        writer.WriteCount(_blocks.Length);
        foreach (ToolBlock b in _blocks)
        {
            b.WriteCanonical(writer);
        }
    }
}

/// <summary>一个工作单元的标识（区域组，该组层索引）。</summary>
public readonly record struct UnitRef(RegionGroupId Group, int GroupLayer);

public sealed class OutputLayer
{
    private readonly UnitRef[] _units;

    public OutputLayer(int index, long zNm, long thicknessNm, IReadOnlyList<UnitRef> units)
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(thicknessNm);
        Index = index;
        ZNm = zNm;
        ThicknessNm = thicknessNm;
        _units = new UnitRef[units.Count];
        for (int i = 0; i < _units.Length; i++)
        {
            _units[i] = units[i];
        }
    }

    /// <summary>输出层号，从 0 起（<c>;LAYER_CHANGE</c> 与总层数按它计）。</summary>
    public int Index { get; }

    public long ZNm { get; }

    /// <summary>与上一输出层的 Z 差（第 0 层为 Z 本身）。</summary>
    public long ThicknessNm { get; }

    /// <summary>所含工作单元，按合并全序。</summary>
    public ReadOnlySpan<UnitRef> Units => _units;

    /// <summary>本层第一个物体：所含工作单元所属物体的最小序号（−1 为未求）；写出器层开头按它切换逐物体的写出设置。由 <see cref="Units"/> 与层规划导出，不进规范序列化。</summary>
    public int FirstObject { get; init; } = -1;

    /// <summary>筏下建塔时补出的只有塔的层（<see cref="Pipeline.OutputLayerPlanner.WithTowerGapLayers"/>）：P7t 在本层换入上一个原有层的首耗材（原版 extruders =
    /// lt_next.extruders.front()）。不进规范序列化。</summary>
    public bool TowerGap { get; init; }
}

public sealed class OutputLayerPlan : ICanonicalWritable
{
    private readonly OutputLayer[] _layers;

    public OutputLayerPlan(IReadOnlyList<OutputLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        _layers = new OutputLayer[layers.Count];
        for (int i = 0; i < _layers.Length; i++)
        {
            _layers[i] = layers[i];
            if (_layers[i].Index != i || (i > 0 && _layers[i - 1].ZNm >= _layers[i].ZNm))
            {
                throw new ArgumentException("output layers must be numbered in order with increasing Z", nameof(layers));
            }
        }

        // 层不低于床面：递增已由上面保证，第 0 层 Z > 0 即全部层 Z > 0；内部错误 70。
        if (_layers.Length > 0 && _layers[0].ZNm <= 0)
        {
            throw new InvalidOperationException("output layer 0 is at or below the bed (Z " + _layers[0].ZNm.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " nm; S-SLC-001 C-5)");
        }
    }

    private OutputLayerPlan(OutputLayer[] layers) => _layers = layers;

    /// <summary>逐件多耗材的扁平层序列（<see cref="ToolChange.SequentialFlatten"/>）：各实例的输出层依次相接，层号与 Z 在实例之间回到首层，不查层号与 Z 递增。只交 P7t 规划用，不发布。</summary>
    internal static OutputLayerPlan Flattened(IReadOnlyList<OutputLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        return new OutputLayerPlan([.. layers]) { IsFlattened = true };
    }

    internal bool IsFlattened { get; private init; }

    public int Count => _layers.Length;

    public ReadOnlySpan<OutputLayer> Layers => _layers;

    public OutputLayer this[int index] => _layers[index];

    /// <summary>离网格纯支撑层免塔片（经典树细分档）：非 null 时原版 off_grid_gates 成立，值为塔片可跨的高度（nm，原版 calc_max_layer_height）；只由 P6s 在替换输出层表时设置。null 时 P7t
    /// 照旧每个输出层一片。</summary>
    public long? OffGridTowerBridgeNm { get; init; }

    /// <summary>与 <see cref="OffGridTowerBridgeNm"/> 同设：各输出层是否不在物体网格上（原版 <c>!on_object_grid</c>）。</summary>
    internal bool[]? OffGridLayers { get; init; }

    /// <summary>只写层头的层：多头合层跳过的细层层顶中，严格位于首末输出层之间、且不与输出层同 Z 的，升序。只由 P5a 设置，P8 读 P5a 发布的这一份；不进规范序列化。</summary>
    public IReadOnlyList<long> HeaderOnlyZs { get; init; } = [];

    /// <summary>各物体的筏抬升（物体序号 → <see cref="Slicing.RaftPlan.LiftNm"/>；没有筏的物体不在表中）：P8 传统延时摄影取位器的筏高（原版 get_raft_height）。只由 P5a 设置；不进规范序列化。</summary>
    public IReadOnlyDictionary<int, long>? RaftLiftsNm { get; init; }

    /// <summary>
    /// 各实例（物体下标，实例下标）的细网格层顶（P3 <c>SlicePlan.FineTopsByInstance</c>：多头独立层高启用时含粗头合层跳过、不写出的物体网格层；其余为空表）：
    /// 逐件写出的总层数照原版按物体层数计（原版 <c>object-&gt;layers()</c>）。只由 P5a 设置；不进规范序列化。
    /// </summary>
    public IReadOnlyDictionary<(int Obj, int Inst), long[]>? FineTopsByInstance { get; init; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(_layers.Length);
        foreach (OutputLayer l in _layers)
        {
            writer.WriteInt64(l.ZNm);
            writer.WriteInt64(l.ThicknessNm);
            writer.WriteCount(l.Units.Length);
            foreach (UnitRef u in l.Units)
            {
                writer.WriteInt32(u.Group.Value);
                writer.WriteInt32(u.GroupLayer);
            }
        }

        if (OffGridTowerBridgeNm is long bridge)
        {
            writer.WriteInt64(bridge); // 只在设置时写，其余作业规范字节不变
            foreach (bool off in OffGridLayers ?? [])
            {
                writer.WriteBool(off);
            }
        }
    }
}
