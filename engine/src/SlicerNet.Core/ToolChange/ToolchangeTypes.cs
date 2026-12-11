using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.ToolChange;

// 换刀规划的数据结构。全部为不可变类型，构造时复制并检查不变式；
// 均实现规范字节，供逐阶段指纹与确定性测试。坐标一律为任务坐标 nm。

/// <summary>轴对齐矩形（闭区间，nm）。</summary>
public readonly record struct RectNm(long MinX, long MinY, long MaxX, long MaxY)
{
    public long Width => MaxX - MinX;

    public long Depth => MaxY - MinY;

    public Point2 Min => new(MinX, MinY);

    public RectNm Expand(long d) => new(MinX - d, MinY - d, MaxX + d, MaxY + d);

    /// <summary>两矩形的包围矩形。</summary>
    public RectNm Union(RectNm o) => new(Math.Min(MinX, o.MinX), Math.Min(MinY, o.MinY), Math.Max(MaxX, o.MaxX), Math.Max(MaxY, o.MaxY));

    public bool Contains(Point2 p) => p.X >= MinX && p.X <= MaxX && p.Y >= MinY && p.Y <= MaxY;

    public bool Contains(RectNm r) => r.MinX >= MinX && r.MaxX <= MaxX && r.MinY >= MinY && r.MaxY <= MaxY;

    /// <summary>交集有正面积（只接触边界不算）。</summary>
    public bool OverlapsWithPositiveArea(RectNm r) =>
        Math.Min(MaxX, r.MaxX) > Math.Max(MinX, r.MinX) && Math.Min(MaxY, r.MaxY) > Math.Max(MinY, r.MinY);

    internal void WriteCanonical(CanonicalWriter w)
    {
        w.WriteInt64(MinX);
        w.WriteInt64(MinY);
        w.WriteInt64(MaxX);
        w.WriteInt64(MaxY);
    }
}

public enum LayerStepKind : byte
{
    /// <summary><see cref="LayerStep.Index"/> = <see cref="PlannedLayer.Layer"/> 中的块下标。</summary>
    Block = 0,

    /// <summary><see cref="LayerStep.Index"/> = <see cref="ToolchangePlan.Events"/> 中的事件下标（= K − 1）。</summary>
    Toolchange = 1,

    /// <summary><see cref="LayerStep.Index"/> = 塔号。</summary>
    TowerClosure = 2,
}

public readonly record struct LayerStep(LayerStepKind Kind, int Index);

/// <summary>冲刷去向（<c>purge.dest</c>）；M4 只产生 <see cref="Tower"/> 与 <see cref="None"/>。</summary>
public enum PurgeDest : byte
{
    None = 0,
    Tower = 1,
    Dock = 2,
    Infill = 3,

    /// <summary>
    /// 起打前床前沿逐头预挤（<c>single_extruder_multi_material_priming</c> = 1）：事件在 <see cref="ToolchangePlan.Priming"/> 的块中写出，
    /// 不在层步骤里〔Lix 3bd21e04 GCode.cpp prime；WipeTower2.cpp〕。
    /// </summary>
    Prime = 4,
}

/// <summary>初始工具与初始换刀。</summary>
/// <param name="MultiFilament">用到的最大耗材号 &gt; 0（两种形式；原版 <c>multiple_extruders</c>）。</param>
/// <param name="PrintTempC">T_p(初始工具, 输出层 0)。</param>
/// <param name="WriteRestore">写恢复温度行：<c>ooze_prevention</c> 开且 <c>standby_temperature_delta</c> ≠ 0（原版 post_toolchange）。</param>
public readonly record struct InitialToolchange(FilamentId Filament, ToolId Tool, bool MultiFilament, int PrintTempC, bool WriteRestore);

public sealed class PlannedLayer : ICanonicalWritable
{
    private readonly LayerStep[] _steps;

    internal PlannedLayer(LayerToolpaths layer, LayerStep[] steps)
    {
        Layer = layer;
        _steps = steps;
    }

    public LayerToolpaths Layer { get; }

    public ReadOnlySpan<LayerStep> Steps => _steps;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Layer.WriteCanonical(writer);
        writer.WriteCount(_steps.Length);
        foreach (LayerStep s in _steps)
        {
            writer.WriteByte((byte)s.Kind);
            writer.WriteInt32(s.Index);
        }
    }
}

public sealed class ToolchangeEvent : ICanonicalWritable
{
    internal ToolchangeEvent(
        int k, int outputLayer, long zNm, FilamentId from, FilamentId to, ToolId? fromTool, ToolId? toTool, int beforeBlock,
        int? tower, int? band, Point2? bandStart, PurgeDest dest, Int128 wipeNm3, Int128 unloadNm3, bool firstUse,
        long retractOutNm, long restoreInNm)
    {
        if (from == to)
        {
            throw new ArgumentException("toolchange must change filament");
        }

        K = k;
        OutputLayer = outputLayer;
        ZNm = zNm;
        From = from;
        To = to;
        FromTool = fromTool;
        ToTool = toTool;
        BeforeBlock = beforeBlock;
        Tower = tower;
        Band = band;
        BandStart = bandStart;
        Dest = dest;
        WipeNm3 = wipeNm3;
        UnloadNm3 = unloadNm3;
        FirstUse = firstUse;
        RetractOutNm = retractOutNm;
        RestoreInNm = restoreInNm;
    }

    /// <summary>从 1 连续（有塔 = <c>; toolchange #k</c>）。</summary>
    public int K { get; }

    public int OutputLayer { get; }

    public int ExportedLayer => OutputLayer + 1;

    /// <summary>层顶 Z。</summary>
    public long ZNm { get; }

    public FilamentId From { get; }

    public FilamentId To { get; }

    public ToolId? FromTool { get; }

    public ToolId? ToTool { get; }

    /// <summary>发生在 <c>Layer.Blocks[BeforeBlock]</c> 之前。</summary>
    public int BeforeBlock { get; }

    public int? Tower { get; }

    public int? Band { get; }

    /// <summary>带起点（冲刷首行 X 最小端）：第 16 步首条定位运动的目标。</summary>
    public Point2? BandStart { get; }

    public PurgeDest Dest { get; }

    /// <summary>计划冲刷量 V_w（nm³）。</summary>
    public Int128 WipeNm3 { get; }

    /// <summary>计划卸料量 V_u（nm³）。</summary>
    public Int128 UnloadNm3 { get; }

    /// <summary>换入耗材在本打印中首次使用（初始工具视为已用过）。</summary>
    public bool FirstUse { get; }

    /// <summary>第 3 步换刀回抽量（0 不写）。</summary>
    public long RetractOutNm { get; }

    /// <summary>第 17 步恢复量 = 换入头当前回抽累计（0 不写）；本事件写 S6 料架起挤时 = 0.5 mm + <see cref="DockRetractNm"/> + restart_extra。</summary>
    public long RestoreInNm { get; }

    /// <summary>
    /// S6 料架起挤总长 L（nm，10 µm 的整数倍；V_w ÷ (π(d/2)²) + r_in，含补量）。只在无塔、S6 打开、
    /// 换入耗材已用过时给出，此时 <see cref="Dest"/> = <see cref="PurgeDest.Dock"/>；否则为 null。分 <see cref="DockPrimeLines"/> 行写出。
    /// </summary>
    public long? DockPrimeNm { get; init; }

    /// <summary>S6 的行数 k（照原版为 1）；没有 S6 时为 0。各行长度见 <see cref="ToolChange.DockPrime.Split"/>。</summary>
    public int DockPrimeLines { get; init; }

    /// <summary>
    /// 起挤后空驶回抽 r_t（nm）：S6 行之后、回零件之前按换入耗材的 <c>retraction_length</c> 原地回抽，空驶期间喷嘴卸压（真机宏后只剩 0.5 mm 回抽，带压空驶在恢复点渗成卷丝）。
    /// 没有 S6 或该值为 0 时为 0。第 17 步恢复 <see cref="RestoreInNm"/> = 0.5 mm + r_t + restart_extra；补量的回补量按 <see cref="RestoreInNm"/> − r_t 计。
    /// </summary>
    public long DockRetractNm { get; init; }

    /// <summary>
    /// 有塔作业里落在无塔片层（离网格纯支撑层）上的换刀：照原版走普通换刀、不冲刷〔Lix Print.cpp、GCode.cpp set_extruder〕，
    /// <see cref="Tower"/> 与 <see cref="Band"/> 为 null，<see cref="Dest"/> 为 dock（首次换入）或 none。写出器对它放行无塔换刀序列（不写 S6）。
    /// </summary>
    public bool OffGridSupportSwitch { get; init; }

    /// <summary>
    /// 净前进不足、照原版不补量的换入：S3 降低了本次冲刷量，或有塔作业。写出器的兜底对以本次换入开始的来访不判。
    /// </summary>
    public bool NoTopUp { get; init; }

    /// <summary>
    /// 恢复回抽中 restart_extra 的部分（nm）：<see cref="RestoreInNm"/> − 换入头当时的累计回抽；有 S6 时累计回抽 = 0.5 mm + <see cref="DockRetractNm"/>。
    /// 写出器据此核对换入头的回抽状态（<c>_retracted + RestartExtraNm == RestoreInNm</c>）。
    /// </summary>
    public long RestartExtraNm { get; init; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(K);
        writer.WriteInt32(OutputLayer);
        writer.WriteInt64(ZNm);
        writer.WriteInt32(From.Value);
        writer.WriteInt32(To.Value);
        writer.WriteOptionalInt32(FromTool?.Value);
        writer.WriteOptionalInt32(ToTool?.Value);
        writer.WriteInt32(BeforeBlock);
        writer.WriteOptionalInt32(Tower);
        writer.WriteOptionalInt32(Band);
        writer.WriteBool(BandStart.HasValue);
        if (BandStart is Point2 p)
        {
            writer.WriteInt64(p.X);
            writer.WriteInt64(p.Y);
        }

        writer.WriteByte((byte)Dest);
        WriteInt128(writer, WipeNm3);
        WriteInt128(writer, UnloadNm3);
        writer.WriteBool(FirstUse);
        writer.WriteInt64(RetractOutNm);
        writer.WriteInt64(RestoreInNm);
        if (DockPrimeNm is long dock)
        {
            // 只在有 S6 时追加（带标记字节），无 S6 的规范字节与此前相同。
            writer.WriteByte(0xD6);
            writer.WriteInt64(dock);
            writer.WriteInt32(DockPrimeLines);
        }

        if (RestartExtraNm != 0)
        {
            // 只在不为 0 时追加（带标记字节），缺省 0 的规范字节与此前相同。
            writer.WriteByte(0xE7);
            writer.WriteInt64(RestartExtraNm);
        }

        if (OffGridSupportSwitch)
        {
            // 只在离网格换刀时追加（带标记字节），其余事件的规范字节与此前相同。
            writer.WriteByte(0xA1);
        }

        if (NoTopUp)
        {
            // 只在 S3 不补量时追加（带标记字节），其余事件的规范字节与此前相同。
            writer.WriteByte(0x53);
        }
    }

    internal static void WriteInt128(CanonicalWriter writer, Int128 v)
    {
        writer.WriteInt64((long)(ulong)(UInt128)v);
        writer.WriteInt64((long)(v >> 64));
    }
}

/// <summary>温度需求种类。序数即同一事件内的排序键。</summary>
public enum TempKind : byte
{
    /// <summary>第 5 步：换出头降到待机温度（或被改写为 <c>; removed M104</c>，由 P8 决定）。</summary>
    SwapOutCool = 0,

    /// <summary>换入头提前 <c>preheat_time</c> 预热（落点由 P8 决定）。</summary>
    Preheat = 1,

    /// <summary>第 12 步：换入等温（模板未含 <c>M109 T{n}</c> 时写）。</summary>
    Wait = 2,

    /// <summary>第 15 步：恢复温度。</summary>
    Restore = 3,
}

/// <summary>
/// 一项温度需求。<see cref="Event"/> 为事件下标（K − 1）。预热搜索<b>不以换刀为界</b>，可越过其他头的换刀与目标头自己的换出；越过自己的换出时，
/// 该次换出的降温行（<see cref="PairedEvent"/> 指向的事件的 <see cref="TempKind.SwapOutCool"/>）改写为 <c>; removed M104</c>。
/// 初始换刀与开打模板的 <c>T{initial}</c> 不是搜索对象；到点落在开打模板之内时插在模板第一条挤出运动之前。
/// </summary>
public sealed class TemperatureRequirement : ICanonicalWritable
{
    internal TemperatureRequirement(TempKind kind, int evt, FilamentId filament, ToolId? tool, int targetC, long leadUs, int? pairedEvent)
    {
        Kind = kind;
        Event = evt;
        Filament = filament;
        Tool = tool;
        TargetC = targetC;
        LeadUs = leadUs;
        PairedEvent = pairedEvent;
    }

    public TempKind Kind { get; }

    public int Event { get; }

    /// <summary>温度行的对象耗材（<c>T{n}</c> 的 n）：降温为 from，其余为 to。</summary>
    public FilamentId Filament { get; }

    public ToolId? Tool { get; }

    public int TargetC { get; }

    /// <summary>Preheat：提前量 µs；其余 0。</summary>
    public long LeadUs { get; }

    /// <summary>
    /// SwapOutCool：下一次换入同一耗材的事件下标（没有为 null，降温行恒写）；
    /// Preheat：该耗材上一次换出的事件下标（首次使用为 null）。两者互相指向。
    /// </summary>
    public int? PairedEvent { get; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteByte((byte)Kind);
        writer.WriteInt32(Event);
        writer.WriteInt32(Filament.Value);
        writer.WriteOptionalInt32(Tool?.Value);
        writer.WriteInt32(TargetC);
        writer.WriteInt64(LeadUs);
        writer.WriteOptionalInt32(PairedEvent);
    }
}

/// <summary>塔内运动项的种类。</summary>
public enum TowerItemKind : byte
{
    /// <summary>挤出：<see cref="TowerItem.Path"/>（<see cref="ExtrusionPath"/>，Role = PrimeTower，Source = null）。</summary>
    Extrude = 0,

    /// <summary>无挤出移动：<see cref="TowerItem.Travel"/>（不含起点）。</summary>
    Travel = 1,

    /// <summary>只含 E 的回抽（量 <see cref="TowerItem.ENm"/> &gt; 0）。</summary>
    Retract = 2,

    /// <summary>只含 E 的回填。</summary>
    Deretract = 3,
}

/// <summary>塔运动族，决定写法；不决定是否挤出。</summary>
public enum TowerMotionFamily : byte
{
    Unload = 0,
    FirstPositioning = 1,
    WipeStart = 2,
    Purge = 3,
    Wall = 4,
    Sparse = 5,
    Brim = 6,
    ReturnTravel = 7,

    /// <summary>起擦的退回、螺旋与回铁平终点空移：不变式按塔占地外缘查，不按本层墙中心线矩形。</summary>
    WipeStartIroning = 8,
}

/// <summary>一条塔内运动。</summary>
public sealed class TowerItem : ICanonicalWritable
{
    private readonly Point2[] _travel;

    private TowerItem(TowerItemKind kind, TowerMotionFamily family, ExtrusionPath? path, Point2[] travel, long eNm, int feed)
    {
        if (feed <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(feed), "tower feed must be positive");
        }

        Kind = kind;
        Family = family;
        Path = path;
        _travel = travel;
        ENm = eNm;
        FeedMmPerMin = feed;
    }

    public TowerItemKind Kind { get; }

    public TowerMotionFamily Family { get; }

    public ExtrusionPath? Path { get; }

    public ReadOnlySpan<Point2> Travel => _travel;

    /// <summary>Retract / Deretract 的量（正值）。</summary>
    public long ENm { get; }

    /// <summary>整数 F（mm/min）。</summary>
    public int FeedMmPerMin { get; }

    /// <summary>挤出系数（冲刷行为 <c>wipe_tower_extra_flow</c> ÷ 100，其余 1）：写出时每 mm 挤出 × 它，线宽注释按 w × 它。</summary>
    public double FlowScale { get; init; } = 1.0;

    /// <summary>
    /// 空移不写 F、沿用当前 F（原版 travel 不给 f 时不写 F〔Lix WipeTower2.cpp WipeTowerWriter2::extrude_explicit〕）。
    /// 当前 F 未知（如换刀模板之后）时仍按 <see cref="FeedMmPerMin"/> 写出。
    /// </summary>
    public bool InheritFeed { get; init; }

    /// <summary>F 变化时单独写一行 <c>G1 F{f}</c>，本行不带 F（原版卸料 ram 的写法〔Lix WipeTowerWriter2::ram〕）。</summary>
    public bool SeparateFeed { get; init; }

    /// <summary>
    /// 只含 E 的正向显式挤出（<see cref="TowerItemKind.Deretract"/> 形态）：接口层预挤出终点被钳回起点、长度为 0 时原版仍写 <c>G1 E{e} F{f}</c>
    /// （〔Lix 3bd21e04 WipeTower2.cpp extrude_explicit，len == 0 用 |e|〕），不是回抽恢复。
    /// </summary>
    public bool ExplicitE { get; init; }

    /// <summary>
    /// 吸附到原版输出格之前的精确路径：写出器按它求每段 E（原版 E 用吸附前的塔局部坐标求长度），点数与 <see cref="Path"/> 相同；未吸附时为 null。
    /// </summary>
    internal ExtrusionPath? ExactPath { get; init; }

    internal static TowerItem Extrude(TowerMotionFamily family, ExtrusionPath path, int feed) =>
        new(TowerItemKind.Extrude, family, path, [], 0, feed);

    /// <summary>
    /// 显式 E 的挤出（<see cref="ENm"/> = 整段写出的线材长度，不按线宽换算、不写线宽注释）：塔接口层预挤出〔Lix WipeTower2.cpp extrude_explicit〕。
    /// </summary>
    internal static TowerItem ExtrudeExplicit(TowerMotionFamily family, ExtrusionPath path, long eNm, int feed) =>
        eNm > 0 && path.Points.Length == 2 ? new(TowerItemKind.Extrude, family, path, [], eNm, feed) : throw new ArgumentException("explicit extrusion needs one segment and a positive amount");

    internal static TowerItem Move(TowerMotionFamily family, Point2[] points, int feed) =>
        points.Length == 0 ? throw new ArgumentException("travel needs points", nameof(points))
            : new(TowerItemKind.Travel, family, null, points, 0, feed);

    /// <summary>不写 F、沿用当前 F 的空移（<see cref="InheritFeed"/>）；<paramref name="fallbackFeed"/> 为当前 F 未知时写出的 F。</summary>
    internal static TowerItem MoveInherit(TowerMotionFamily family, Point2[] points, int fallbackFeed) =>
        points.Length == 0 ? throw new ArgumentException("travel needs points", nameof(points))
            : new(TowerItemKind.Travel, family, null, points, 0, fallbackFeed) { InheritFeed = true };

    /// <summary>同一项换成新的几何（镜像等），其余属性不变。</summary>
    internal TowerItem WithGeometry(ExtrusionPath? path, Point2[] travel) =>
        new(Kind, Family, path, travel, ENm, FeedMmPerMin) { FlowScale = FlowScale, InheritFeed = InheritFeed, SeparateFeed = SeparateFeed, ExplicitE = ExplicitE };

    /// <summary>同一挤出项，F 变化时单独一行写（<see cref="SeparateFeed"/>）。</summary>
    internal TowerItem WithSeparateFeed() =>
        new(Kind, Family, Path, _travel, ENm, FeedMmPerMin) { FlowScale = FlowScale, InheritFeed = InheritFeed, SeparateFeed = true, ExplicitE = ExplicitE };

    /// <summary>只含 E 的显式正向挤出（<see cref="ExplicitE"/>）：零长度的接口层预挤出。</summary>
    internal static TowerItem ExplicitEOnly(TowerMotionFamily family, long eNm, int feed) =>
        eNm > 0 ? new(TowerItemKind.Deretract, family, null, [], eNm, feed) { ExplicitE = true } : throw new ArgumentException("explicit E needs a positive amount");

    internal static TowerItem EOnly(TowerItemKind kind, TowerMotionFamily family, long eNm, int feed) =>
        kind is TowerItemKind.Retract or TowerItemKind.Deretract && eNm > 0
            ? new(kind, family, null, [], eNm, feed)
            : throw new ArgumentException("E-only item needs a positive amount");

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteByte((byte)Kind);
        writer.WriteByte((byte)Family);
        writer.WriteBool(Path is not null);
        Path?.WriteCanonical(writer);
        writer.WritePoints(_travel);
        writer.WriteInt64(ENm);
        writer.WriteInt32(FeedMmPerMin);
        if (FlowScale != 1.0)
        {
            writer.WriteInt64(BitConverter.DoubleToInt64Bits(FlowScale)); // 只在 ≠ 1 时写，缺省字节不变
        }

        if (InheritFeed || SeparateFeed || ExplicitE)
        {
            writer.WriteByte((byte)((InheritFeed ? 1 : 0) | (SeparateFeed ? 2 : 0) | (ExplicitE ? 4 : 0)));
        }
    }

    internal TowerItem Rotated(TowerRotation r)
    {
        if (r.IsIdentity)
        {
            return this;
        }

        ExtrusionPath? path = Path is { } p
            ? new ExtrusionPath(r.Apply(p.Points), p.Closed, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes, p.Source)
            {
                OverhangSegments = p.OverhangSegments,
                LowerOutline = p.LowerOutline,
                Arcs = p.Arcs?.Map(r.Apply),   // 塔墙圆弧随塔旋转
            }
            : null;
        return new TowerItem(Kind, Family, path, r.Apply(_travel), ENm, FeedMmPerMin) { FlowScale = FlowScale, InheritFeed = InheritFeed, SeparateFeed = SeparateFeed, ExplicitE = ExplicitE };
    }

    internal TowerItem Mapped(Func<Point2, Point2> f)
    {
        ExtrusionPath? path = Path is { } p
            ? new ExtrusionPath(Array.ConvertAll(p.Points.ToArray(), q => f(q)), p.Closed, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes, p.Source)
            {
                OverhangSegments = p.OverhangSegments,
                LowerOutline = p.LowerOutline,
            }
            : null;
        return new TowerItem(Kind, Family, path, Array.ConvertAll(_travel, q => f(q)), ENm, FeedMmPerMin)
        {
            FlowScale = FlowScale, InheritFeed = InheritFeed, SeparateFeed = SeparateFeed, ExplicitE = ExplicitE, ExactPath = ExactPath ?? Path,
        };
    }

    internal static TowerItem[] Mapped(ReadOnlySpan<TowerItem> items, Func<Point2, Point2> f)
    {
        var a = new TowerItem[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            a[i] = items[i].Mapped(f);
        }

        return a;
    }

    internal TowerItem WithFlowScale(double scale) => new(Kind, Family, Path, _travel, ENm, FeedMmPerMin) { FlowScale = scale, InheritFeed = InheritFeed, SeparateFeed = SeparateFeed, ExplicitE = ExplicitE };

    internal static TowerItem[] Rotated(ReadOnlySpan<TowerItem> items, TowerRotation r)
    {
        var a = new TowerItem[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            a[i] = items[i].Rotated(r);
        }

        return a;
    }

    internal static void WriteList(CanonicalWriter writer, TowerItem[] items)
    {
        writer.WriteCount(items.Length);
        foreach (TowerItem i in items)
        {
            i.WriteCanonical(writer);
        }
    }
}

public sealed class TowerBand : ICanonicalWritable
{
    private readonly TowerItem[] _unload;
    private readonly TowerItem[] _wipe;

    internal TowerBand(
        int evt, Point2 entry, Point2 start, Point2 changeAt, long depthNm, long actualDepthNm,
        long unloadWidthNm, long unloadPitchNm, int unloadRows,
        long wipeWidthNm, long wipeSpacingNm, int wipeRows,
        long unloadReqENm, long wipeReqENm, long unloadRowENm, long wipeRowENm, long unloadPlannedENm, long wipePlannedENm,
        TowerItem[] unload, TowerItem[] wipe)
    {
        Event = evt;
        Entry = entry;
        Start = start;
        ChangeAt = changeAt;
        DepthNm = depthNm;
        ActualDepthNm = actualDepthNm;
        UnloadWidthNm = unloadWidthNm;
        UnloadPitchNm = unloadPitchNm;
        UnloadRows = unloadRows;
        WipeWidthNm = wipeWidthNm;
        WipeSpacingNm = wipeSpacingNm;
        WipeRows = wipeRows;
        UnloadReqENm = unloadReqENm;
        WipeReqENm = wipeReqENm;
        UnloadRowENm = unloadRowENm;
        WipeRowENm = wipeRowENm;
        UnloadPlannedENm = unloadPlannedENm;
        WipePlannedENm = wipePlannedENm;
        _unload = unload;
        _wipe = wipe;
    }

    public int Event { get; }

    internal TowerBand Rotated(TowerRotation r) => r.IsIdentity ? this : new TowerBand(
        Event, r.Apply(Entry), r.Apply(Start), r.Apply(ChangeAt), DepthNm, ActualDepthNm, UnloadWidthNm, UnloadPitchNm, UnloadRows, WipeWidthNm, WipeSpacingNm, WipeRows,
        UnloadReqENm, WipeReqENm, UnloadRowENm, WipeRowENm, UnloadPlannedENm, WipePlannedENm, TowerItem.Rotated(_unload, r), TowerItem.Rotated(_wipe, r))
    {
        ExitWipe = r.Apply(ExitWipe),
        UnloadWipe = r.Apply(UnloadWipe),
        ToolContact = ToolContact,
        FromWidthNm = FromWidthNm,
        IroningFrom = IroningFrom,
        IroningCount = IroningCount,
        IroningFallback = TowerItem.Rotated(IroningFallback, r),
        PreExtrudeCount = PreExtrudeCount,
        TopStopped = TopStopped,
        UnloadTopStopped = UnloadTopStopped,
        PostUnloadFill = TowerItem.Rotated(PostUnloadFill, r),
        PostUnloadMarkers = PostUnloadMarkers,
        PostWipeFill = TowerItem.Rotated(PostWipeFill, r),
        PostWipeMarkers = PostWipeMarkers,
        PostUnloadPieces241 = PostUnloadPieces241,
        PostWipePieces241 = PostWipePieces241,
    };

    /// <summary>逐点映射后的同一带；离塔擦嘴路径不走塔的输出串，不映射。</summary>
    internal TowerBand Mapped(Func<Point2, Point2> f) => new(
        Event, f(Entry), f(Start), f(ChangeAt), DepthNm, ActualDepthNm, UnloadWidthNm, UnloadPitchNm, UnloadRows, WipeWidthNm, WipeSpacingNm, WipeRows,
        UnloadReqENm, WipeReqENm, UnloadRowENm, WipeRowENm, UnloadPlannedENm, WipePlannedENm, TowerItem.Mapped(_unload, f), TowerItem.Mapped(_wipe, f))
    {
        ExitWipe = ExitWipe,
        UnloadWipe = UnloadWipe,
        ToolContact = ToolContact,
        FromWidthNm = FromWidthNm,
        IroningFrom = IroningFrom,
        IroningCount = IroningCount,
        IroningFallback = TowerItem.Mapped(IroningFallback, f),
        PreExtrudeCount = PreExtrudeCount,
        TopStopped = TopStopped,
        UnloadTopStopped = UnloadTopStopped,
        PostUnloadFill = TowerItem.Mapped(PostUnloadFill, f),
        PostUnloadMarkers = PostUnloadMarkers,
        PostWipeFill = TowerItem.Mapped(PostWipeFill, f),
        PostWipeMarkers = PostWipeMarkers,
        PostUnloadPieces241 = PostUnloadPieces241,
        PostWipePieces241 = PostWipePieces241,
    };

    /// <summary>
    /// 卸料之后、换头之前由换出耗材打的块填充〔2.4.1 WipeTower2.cpp merge_tcr(填充, 换刀)；GCode.cpp〕。空为没有。
    /// </summary>
    public TowerItem[] PostUnloadFill { get; init; } = [];

    /// <summary><see cref="PostUnloadFill"/> 中写在空格区标记之内的区段（成对的 [起, 止) 下标）。</summary>
    public int[] PostUnloadMarkers { get; init; } = [];

    /// <summary>冲刷之后（本次 <c>; CP TOOLCHANGE END</c> 之后）由换入耗材打的块填充〔2.4.1 merge_tcr(换刀, 填充)〕。空为没有。</summary>
    public TowerItem[] PostWipeFill { get; init; } = [];

    /// <summary><see cref="PostWipeFill"/> 中写在空格区标记之内的区段（成对的 [起, 止) 下标）。</summary>
    public int[] PostWipeMarkers { get; init; } = [];

    /// <summary>
    /// 官方 2.4.1 生成器：<see cref="PostUnloadFill"/> 由几段 <c>finish_block</c> 结果经 <c>merge_tcr</c> 接成，每段在原版是独立的塔段文本
    /// （段头 + <c>; WIPE_TOWER_START</c> … <c>; WIPE_TOWER_END</c>，两段之间按需一条 F7200 空移）。null 为 Lix 一支。不进规范字节。
    /// </summary>
    public TowerPiece241[]? PostUnloadPieces241 { get; init; }

    /// <summary>同 <see cref="PostUnloadPieces241"/>，对 <see cref="PostWipeFill"/>。</summary>
    public TowerPiece241[]? PostWipePieces241 { get; init; }

    /// <summary>带上加块填充；<paramref name="exitWipe"/> 非空时替换离塔擦嘴路径（冲刷后有填充时取填充的末段）。</summary>
    internal TowerBand WithBlockFills(TowerItem[] unloadFill, int[] unloadMarkers, TowerItem[] wipeFill, int[] wipeMarkers, Point2[]? exitWipe,
        TowerPiece241[]? unloadPieces = null, TowerPiece241[]? wipePieces = null) => new(
        Event, Entry, Start, ChangeAt, DepthNm, ActualDepthNm, UnloadWidthNm, UnloadPitchNm, UnloadRows, WipeWidthNm, WipeSpacingNm, WipeRows,
        UnloadReqENm, WipeReqENm, UnloadRowENm, WipeRowENm, UnloadPlannedENm, WipePlannedENm, _unload, _wipe)
    {
        ExitWipe = exitWipe ?? ExitWipe,
        UnloadWipe = UnloadWipe,
        ToolContact = ToolContact,
        FromWidthNm = FromWidthNm,
        IroningFrom = IroningFrom,
        IroningCount = IroningCount,
        IroningFallback = IroningFallback,
        PreExtrudeCount = PreExtrudeCount,
        TopStopped = TopStopped,
        UnloadTopStopped = UnloadTopStopped,
        PostUnloadFill = unloadFill,
        PostUnloadMarkers = unloadMarkers,
        PostWipeFill = wipeFill,
        PostWipeMarkers = wipeMarkers,
        PostUnloadPieces241 = unloadPieces,
        PostWipePieces241 = wipePieces,
    };

    /// <summary>
    /// <see cref="Wipe"/> 开头的接口层预挤出项数：写在 <c>; CP TOOLCHANGE WIPE</c> 之前、接口温度行之后，不计入冲刷写出量断言。0 为没有。
    /// </summary>
    public int PreExtrudeCount { get; init; }

    /// <summary>
    /// 经典带的冲刷写到带顶即停、擦料长度尚未写完〔Lix 3bd21e04 WipeTower2.cpp 写到带顶停写〕。
    /// 写出器对这样的带只核对写出 ≈ 计划，少于要求量出黄色 <c>E-SELFCHECK.purge_short</c>（与基准 Lix 相同）。
    /// </summary>
    public bool TopStopped { get; init; }

    /// <summary>
    /// 卸料写到卸料框顶即停、少于卸料要求量（官方 2.4.1 生成器〔2.4.1 WipeTower2.cpp〕）：写出器只核对写出 ≈ 计划，
    /// 少于要求量时出黄色 <c>E-SELFCHECK.purge_short</c>（同 <see cref="TopStopped"/>）。Lix 一支恒为假。不进规范字节。
    /// </summary>
    public bool UnloadTopStopped { get; init; }

    /// <summary>起擦空移在 <see cref="Wipe"/> 中的起始下标；-1 为本带不起擦或已退化为方框。</summary>
    public int IroningFrom { get; init; } = -1;

    /// <summary>起擦空移的项数（退回、回起点、螺旋、回铁平终点）。</summary>
    public int IroningCount { get; init; }

    /// <summary>越出塔占地外缘时替换起擦空移的方框写法。</summary>
    public TowerItem[] IroningFallback { get; init; } = [];

    /// <summary>起擦空移换成方框写法的同一带。</summary>
    internal TowerBand WithIroningFallback()
    {
        var wipe = new List<TowerItem>(_wipe.Length);
        wipe.AddRange(_wipe.AsSpan(0, IroningFrom));
        wipe.AddRange(IroningFallback);
        wipe.AddRange(_wipe.AsSpan(IroningFrom + IroningCount));
        return new TowerBand(
            Event, Entry, Start, ChangeAt, DepthNm, ActualDepthNm, UnloadWidthNm, UnloadPitchNm, UnloadRows, WipeWidthNm, WipeSpacingNm, WipeRows,
            UnloadReqENm, WipeReqENm, UnloadRowENm, WipeRowENm, UnloadPlannedENm, WipePlannedENm, _unload, wipe.ToArray())
        {
            ExitWipe = ExitWipe,
            UnloadWipe = UnloadWipe,
            ToolContact = ToolContact,
            FromWidthNm = FromWidthNm,
            PreExtrudeCount = PreExtrudeCount,
            TopStopped = TopStopped,
            UnloadTopStopped = UnloadTopStopped,
            PostUnloadFill = PostUnloadFill,
            PostUnloadMarkers = PostUnloadMarkers,
            PostWipeFill = PostWipeFill,
            PostWipeMarkers = PostWipeMarkers,
            PostUnloadPieces241 = PostUnloadPieces241,
            PostWipePieces241 = PostWipePieces241,
        };
    }

    /// <summary>
    /// 进带点：第 1 步空移的目的地 = 第一条卸料线的起点；无卸料时 = <see cref="Start"/>。
    /// 规格写第 1 步为"带起点"，而带起点是冲刷首行起点、位于卸料线之后；登记为偏离。
    /// TODO：待方案侧确认第 1 步空移目标。
    /// </summary>
    public Point2 Entry { get; }

    /// <summary>带起点 = 冲刷首行的 X 最小端（第 16 步目标）。</summary>
    public Point2 Start { get; }

    /// <summary>
    /// 换料点：卸料后空移的落点 = 带起点沿推进方向再进 w_max；换料后先回到这里、降到层顶，再落回 <see cref="Start"/>
    /// 〔Lix WipeTower2.cpp 卸料末空移 / 无卸料时 set_position，换料后 travel(x, y − w)〕。
    /// </summary>
    public Point2 ChangeAt { get; }

    /// <summary>
    /// 离塔擦嘴路径：冲刷末点 E → (E_x, E_y − σ·s_j) → (X_far, E_y − σ·s_j)，X_far 为末行起端一侧的墙中心线
    /// 〔Lix WipeTower2.cpp，塔局部 x = 0 / 塔宽〕。本带之后接本层收尾段时不用（收尾段另给）。
    /// </summary>
    public Point2[] ExitWipe { get; init; } = [];

    /// <summary>
    /// 卸料之后换刀回抽的擦嘴路径（官方 2.4.1 生成器）：卸料末点 → 沿末行反向到塔边（塔局部 x = 0 / 塔宽）
    /// 〔2.4.1 WipeTower2.cpp toolchange_unload_new 的 wipe_path；GCode.cpp append_tcr2 设为擦嘴路径〕。没有卸料行或 Lix 一支为空。不进规范字节。
    /// </summary>
    public Point2[] UnloadWipe { get; init; } = [];

    /// <summary>换入块本层为 Contact（官方 2.4.1 的 <c>tcr.is_contact</c>）：开墙缺口时换头前停在换刀起点而不是塔外 3 mm〔2.4.1 GCode.cpp〕。Lix 一支恒为假。不进规范字节。</summary>
    public bool ToolContact { get; init; }

    /// <summary>几何带深 d_e；下一带的起始边 = 本带起始边 + d_e。</summary>
    public long DepthNm { get; }

    /// <summary>实际带深：起始边到末行冲刷线远侧边沿（构造不变式 ≤ <see cref="DepthNm"/>）。</summary>
    public long ActualDepthNm { get; }

    public long UnloadWidthNm { get; }

    public long UnloadPitchNm { get; }

    /// <summary>卸料行数 n_u（整行写满，= 写出行数）。</summary>
    public int UnloadRows { get; }

    public long WipeWidthNm { get; }

    /// <summary>
    /// 换出头的塔线宽 w_from（卸料线宽 = ρ·w_from）：写出器在卸料结束后写回 <c>;WIDTH:</c> 用〔Lix WipeTower2.cpp：ramming 之后
    /// change_analyzer_line_width(tool_perimeter_width(换出头))〕。0 表示未给出，按 <see cref="WipeWidthNm"/>。不进规范字节（只影响注释行）。
    /// </summary>
    public long FromWidthNm { get; init; }

    public long WipeSpacingNm { get; }

    /// <summary>冲刷行数 n_w（整行写满，= 写出行数）。</summary>
    public int WipeRows { get; }

    /// <summary>E_req,u = V_u ÷ a_f（只作报告；不判停）。</summary>
    public long UnloadReqENm { get; }

    /// <summary>E_req,w = V_w ÷ a_f（只作报告）。</summary>
    public long WipeReqENm { get; }

    /// <summary>一整行卸料线（长 a − 2w_from）的内核 E（nm，P8 同一挤出函数与流量系数）。</summary>
    public long UnloadRowENm { get; }

    /// <summary>一整行冲刷线（长 a − w_to）的内核 E。</summary>
    public long WipeRowENm { get; }

    /// <summary>卸料段全部 Extrude 项的内核 E 之和（含连接段）：P8 断言 |写出量 − 本值| &lt; u_t。</summary>
    public long UnloadPlannedENm { get; }

    /// <summary>冲刷段全部 Extrude 项的内核 E 之和（含起擦与连接段，不含回抽 / 回填）。</summary>
    public long WipePlannedENm { get; }

    /// <summary><c>; CP TOOLCHANGE UNLOAD</c> 之后、第 3 步之前（含移到冲刷首行）。</summary>
    public ReadOnlySpan<TowerItem> Unload => _unload;

    /// <summary><c>; CP TOOLCHANGE WIPE</c> 之后（起擦 + 冲刷行）。</summary>
    public ReadOnlySpan<TowerItem> Wipe => _wipe;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(Event);
        writer.WriteInt64(Entry.X);
        writer.WriteInt64(Entry.Y);
        writer.WriteInt64(Start.X);
        writer.WriteInt64(Start.Y);
        writer.WriteInt64(ChangeAt.X);
        writer.WriteInt64(ChangeAt.Y);
        writer.WriteInt32(IroningFrom);
        writer.WriteInt32(IroningCount);
        TowerItem.WriteList(writer, IroningFallback);
        if (PreExtrudeCount > 0)
        {
            writer.WriteInt32(PreExtrudeCount); // 只在有预挤出时写，缺省字节不变
        }
        writer.WriteInt32(ExitWipe.Length);
        foreach (Point2 p in ExitWipe)
        {
            writer.WriteInt64(p.X);
            writer.WriteInt64(p.Y);
        }

        writer.WriteInt64(DepthNm);
        writer.WriteInt64(ActualDepthNm);
        writer.WriteInt64(UnloadWidthNm);
        writer.WriteInt64(UnloadPitchNm);
        writer.WriteInt32(UnloadRows);
        writer.WriteInt64(WipeWidthNm);
        writer.WriteInt64(WipeSpacingNm);
        writer.WriteInt32(WipeRows);
        writer.WriteInt64(UnloadReqENm);
        writer.WriteInt64(WipeReqENm);
        writer.WriteInt64(UnloadRowENm);
        writer.WriteInt64(WipeRowENm);
        writer.WriteInt64(UnloadPlannedENm);
        writer.WriteInt64(WipePlannedENm);
        TowerItem.WriteList(writer, _unload);
        TowerItem.WriteList(writer, _wipe);
        if (PostUnloadFill.Length > 0 || PostWipeFill.Length > 0)
        {
            // 块填充：只在分块模式下有，缺省字节不变。
            TowerItem.WriteList(writer, PostUnloadFill);
            WriteMarkers(writer, PostUnloadMarkers);
            TowerItem.WriteList(writer, PostWipeFill);
            WriteMarkers(writer, PostWipeMarkers);
        }
    }

    internal static void WriteMarkers(CanonicalWriter writer, int[] markers)
    {
        writer.WriteCount(markers.Length);
        foreach (int m in markers)
        {
            writer.WriteInt32(m);
        }
    }
}

public enum TowerLayerKind : byte
{
    Toolchange = 0,
    Sparse = 1,
    Skipped = 2,
}

public sealed class TowerLayer : ICanonicalWritable
{
    private readonly TowerBand[] _bands;
    private readonly TowerItem[] _sparse;
    private readonly TowerItem[] _walls;
    private readonly TowerItem[] _brim;

    internal TowerLayer(
        int q, int outputLayer, long zNm, long thicknessNm, TowerLayerKind kind, sbyte direction,
        FilamentId closureFilament, long closureWidthNm, int brimLoops,
        TowerBand[] bands, TowerItem[] sparse, TowerItem[] walls, TowerItem[] brim)
    {
        Q = q;
        OutputLayer = outputLayer;
        ZNm = zNm;
        ThicknessNm = thicknessNm;
        Kind = kind;
        Direction = direction;
        ClosureFilament = closureFilament;
        ClosureWidthNm = closureWidthNm;
        BrimLoops = brimLoops;
        _bands = bands;
        _sparse = sparse;
        _walls = walls;
        _brim = brim;
    }

    internal TowerLayer Mapped(Func<Point2, Point2> f)
    {
        var bands = new TowerBand[_bands.Length];
        for (int i = 0; i < bands.Length; i++)
        {
            bands[i] = _bands[i].Mapped(f);
        }

        return new TowerLayer(Q, OutputLayer, ZNm, ThicknessNm, Kind, Direction, ClosureFilament, ClosureWidthNm, BrimLoops,
            bands, TowerItem.Mapped(_sparse, f), TowerItem.Mapped(_walls, f), TowerItem.Mapped(_brim, f)) { Body = Body, SparseMarkerIndex = SparseMarkerIndex, SparseRegions = SparseRegions, SparsePieces241 = SparsePieces241, FillsAfterWall241 = FillsAfterWall241, MergeStart241 = MergeStart241 is Point2 ms ? f(ms) : null };
    }

    internal TowerLayer WithBands(TowerBand[] bands) =>
        new(Q, OutputLayer, ZNm, ThicknessNm, Kind, Direction, ClosureFilament, ClosureWidthNm, BrimLoops, bands, _sparse, _walls, _brim)
        {
            Body = Body,
            SparseMarkerIndex = SparseMarkerIndex,
            SparseRegions = SparseRegions,
            SparsePieces241 = SparsePieces241,
            FillsAfterWall241 = FillsAfterWall241,
            MergeStart241 = MergeStart241,
        };

    /// <summary>
    /// 本层塔主体矩形 R_j（墙中心线矩形：逐层深度、Y 向居中）。塔内运动（带、稀疏区）的中心线不越出它，
    /// 起擦方框按它裁剪。null 为测试手工构造的层，断言退回全塔 <see cref="TowerPlan.Outer"/>。
    /// </summary>
    public RectNm? Body { get; init; }

    /// <summary>
    /// <c>; CP EMPTY GRID START</c> 在 <see cref="SparseGrid"/> 中的插入位置（其前为外框与空移，其后为框内线 / 实心行）；−1 表示没有框内线、不写两行标记
    /// （〔Lix WipeTower2.cpp：标记只在 dy &gt; w_max 时、空移到 ld + (2·w_max, 0) 之后写〕）。
    /// </summary>
    public int SparseMarkerIndex { get; init; } = -1;

    /// <summary>
    /// 分块模式的空格区：<see cref="SparseGrid"/> 中写在空格区标记之内的区段（成对的 [起, 止) 下标），每块一段；非 null 时代替
    /// <see cref="SparseMarkerIndex"/>。不分块时为 null。
    /// </summary>
    public int[]? SparseRegions { get; init; }

    /// <summary>
    /// 官方 2.4.1 生成器：<see cref="SparseGrid"/> 中各段 <c>finish_block</c> 结果的起点（原版各为独立的塔段文本，经 <c>merge_tcr</c> 接成）。
    /// null 为 Lix 一支或填充是收尾段自身的一部分（无换刀层的整层填充）。不进规范字节。
    /// </summary>
    public TowerPiece241[]? SparsePieces241 { get; init; }

    /// <summary>
    /// 官方 2.4.1 生成器：<see cref="SparseGrid"/> 的块填充并在收尾段（墙与 brim）之后〔2.4.1 <c>merge_tcr(finish_layer_tcr, 块填充)</c>〕，写出器先写墙与 brim。Lix 一支恒为假。不进规范字节。
    /// </summary>
    public bool FillsAfterWall241 { get; init; }

    /// <summary>
    /// 官方 2.4.1 生成器：收尾段的起点（<c>finish_layer_new</c> 的 <c>set_initial_position</c>，结果的 <c>start_pos</c>）。收尾段并在换刀段之后时，
    /// 原版在两段之间写一条 <c>G1 X Y F7200</c> 到这里，段头之后才空移到墙的起点。null 为 Lix 一支。不进规范字节。
    /// </summary>
    public Point2? MergeStart241 { get; init; }

    /// <summary>塔层序号，从 1 起（= <c>; layer #</c>）。</summary>
    public int Q { get; }

    /// <summary>塔旋转后的同一层；<see cref="Body"/> 保留局部矩形（只供计划不变式，旋转前已判）。</summary>
    internal TowerLayer Rotated(TowerRotation r)
    {
        if (r.IsIdentity)
        {
            return this;
        }

        var bands = new TowerBand[_bands.Length];
        for (int i = 0; i < bands.Length; i++)
        {
            bands[i] = _bands[i].Rotated(r);
        }

        return new TowerLayer(Q, OutputLayer, ZNm, ThicknessNm, Kind, Direction, ClosureFilament, ClosureWidthNm, BrimLoops,
            bands, TowerItem.Rotated(_sparse, r), TowerItem.Rotated(_walls, r), TowerItem.Rotated(_brim, r))
        {
            Body = Body, SparseMarkerIndex = SparseMarkerIndex, SparseRegions = SparseRegions, SparsePieces241 = SparsePieces241, FillsAfterWall241 = FillsAfterWall241,
            MergeStart241 = MergeStart241 is Point2 ms ? r.Apply(ms) : null,
        };
    }

    public int OutputLayer { get; }

    public long ZNm { get; }

    public long ThicknessNm { get; }

    public TowerLayerKind Kind { get; }

    public bool IsFirst => Q == 1;

    /// <summary>−1：自内区 Y 最大边向 −Y 推进（输出层号 j = OutputLayer + 1 为奇数）；+1 反之。</summary>
    public sbyte Direction { get; }

    /// <summary>打收尾段的耗材 f_c（本层第一个事件的 to；无换刀层为当前耗材）。</summary>
    public FilamentId ClosureFilament { get; }

    public long ClosureWidthNm { get; }

    public int BrimLoops { get; }

    public ReadOnlySpan<TowerBand> Bands => _bands;

    /// <summary>空格区：外框、空移与框内线（标记位置见 <see cref="SparseMarkerIndex"/>）。</summary>
    public ReadOnlySpan<TowerItem> SparseGrid => _sparse;

    public ReadOnlySpan<TowerItem> Walls => _walls;

    public ReadOnlySpan<TowerItem> Brim => _brim;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(Q);
        writer.WriteInt32(OutputLayer);
        writer.WriteInt64(ZNm);
        writer.WriteInt64(ThicknessNm);
        writer.WriteByte((byte)Kind);
        writer.WriteByte((byte)Direction);
        writer.WriteInt32(ClosureFilament.Value);
        writer.WriteInt64(ClosureWidthNm);
        writer.WriteInt32(BrimLoops);
        writer.WriteBool(Body.HasValue);
        Body?.WriteCanonical(writer);
        writer.WriteInt32(SparseMarkerIndex);
        writer.WriteCount(_bands.Length);
        foreach (TowerBand b in _bands)
        {
            b.WriteCanonical(writer);
        }

        TowerItem.WriteList(writer, _sparse);
        TowerItem.WriteList(writer, _walls);
        TowerItem.WriteList(writer, _brim);
        if (SparseRegions is { } regions)
        {
            TowerBand.WriteMarkers(writer, regions);   // 只在分块模式下写，缺省字节不变
        }
    }
}

/// <summary>
/// 官方 2.4.1 生成器的一段塔文本：<paramref name="Start"/> 为本段在项列表中的起点；<paramref name="Travel"/> 为真时起点那一项是
/// <c>merge_tcr</c> 插的 F7200 空移（写在本段段头之前）。
/// </summary>
public readonly record struct TowerPiece241(int Start, bool Travel);

/// <summary>S4 的结局〔Core TowerS4.hpp S4State 的 active、off_reason、skipped_layers、first_skipped_z〕。</summary>
internal sealed record TowerS4Report(bool Active, S4OffReason OffReason, int SkippedLayers, double FirstSkippedZ);

/// <summary>
/// 作业报告用的塔规划数据：<paramref name="S4"/> 为 S4 请求且规划过时的结局（否则 null）；
/// <paramref name="PlanDepths"/> 为全部塔片层（含跳过的）的物体层顶与内区深 D_j；<paramref name="InnerDepthNm"/> 为全塔内区深。
/// </summary>
internal sealed record TowerReport(TowerS4Report? S4, IReadOnlyList<(long ZNm, long DepthNm)> PlanDepths, long InnerDepthNm);

public sealed class TowerPlan : ICanonicalWritable
{
    private readonly FilamentId[] _serves;
    private readonly TowerLayer[] _layers;

    internal TowerPlan(
        int id, FilamentId[] serves, RectNm inner, RectNm outer, long wallPitchNm, int wallLoops, long heightNm, TowerLayer[] layers)
    {
        Id = id;
        _serves = serves;
        Inner = inner;
        Outer = outer;
        WallPitchNm = wallPitchNm;
        WallLoops = wallLoops;
        HeightNm = heightNm;
        _layers = layers;
    }

    public int Id { get; }

    /// <summary>
    /// 塔旋转：层内全部点已按它变换；<see cref="Inner"/>、<see cref="Outer"/> 与 <see cref="OuterEdge"/> 仍是旋转前的局部矩形，
    /// 用到占地的地方（裙边包络、裙边–塔断言）须经 <see cref="TowerRotation.Corners"/> / <see cref="TowerRotation.Bounds"/>。
    /// </summary>
    internal TowerRotation Rotation { get; init; }

    /// <summary>普通塔按粘附类别分块：各层不做 180° 镜像（方向恒为 +1）。不进规范写出（层的方向与带已写）。</summary>
    internal bool CategoryBlocks { get; init; }

    /// <summary>官方 2.4.1 生成器的塔：占地取全部塔层的实际挤出外缘。不进规范字节。</summary>
    internal bool Official241 { get; init; }

    /// <summary>官方 2.4.1 生成器且开墙缺口（<c>wipe_tower_wall_gap</c>）：换刀段写出换头前停在塔外 3 mm、换头后绕回。Lix 一支恒为假。不进规范字节。</summary>
    internal bool WallGap241 { get; init; }

    /// <summary>官方 2.4.1 生成器的 φ = <c>wipe_tower_extra_flow</c> ÷ 100（float）：冲刷段 <c>;WIDTH</c> 注释按 w·φ〔WipeTower2.cpp〕，首层也是。Lix 一支为
    /// 1。不进规范字节。</summary>
    internal float ExtraFlow241 { get; init; } = 1f;

    /// <summary>作业报告用的规划数据：S4 状态与各塔层规划深。不进规范写出。</summary>
    internal TowerReport? Report { get; init; }

    /// <summary>旋转后的同一塔。</summary>
    internal TowerPlan Rotated(TowerRotation r)
    {
        if (r.IsIdentity)
        {
            return this;
        }

        var layers = new TowerLayer[_layers.Length];
        for (int i = 0; i < layers.Length; i++)
        {
            layers[i] = _layers[i].Rotated(r);
        }

        return new TowerPlan(Id, _serves, Inner, Outer, WallPitchNm, WallLoops, HeightNm, layers) { Rotation = r, Report = Report, CategoryBlocks = CategoryBlocks, Official241 = Official241, WallGap241 = WallGap241, ExtraFlow241 = ExtraFlow241 };
    }

    public ReadOnlySpan<FilamentId> Serves => _serves;

    /// <summary>输出层 <paramref name="outputLayer"/> 的塔层；该层无塔片或越过塔顶时为 null。塔层按输出层号递增。</summary>
    public TowerLayer? LayerFor(int outputLayer)
    {
        if (outputLayer < 0)
        {
            return null;
        }

        if (outputLayer < _layers.Length && _layers[outputLayer].OutputLayer == outputLayer)
        {
            return _layers[outputLayer];
        }

        int lo = 0, hi = _layers.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            int o = _layers[mid].OutputLayer;
            if (o == outputLayer)
            {
                return _layers[mid];
            }

            if (o < outputLayer)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return null;
    }

    /// <summary>内区（W × D）。</summary>
    public RectNm Inner { get; }

    /// <summary>墙中心线矩形 R（= 原版墙框）；边长 W + w_max；首层外形包围盒最小点 = ToInternal(wipe_tower_x, wipe_tower_y)。</summary>
    public RectNm Outer { get; }

    /// <summary>挤出外缘（不含 brim）= <see cref="Outer"/> 外扩 w_max/2，向上取整。</summary>
    public RectNm OuterEdge => Outer.Expand((WallPitchNm + 1) / 2);

    /// <summary>w_max：墙圈距与外轮廓按它。</summary>
    public long WallPitchNm { get; }

    public int WallLoops { get; }

    /// <summary>塔高 H = 第 L₀ 输出层层顶。</summary>
    public long HeightNm { get; }

    public ReadOnlySpan<TowerLayer> Layers => _layers;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(Id);
        writer.WriteCount(_serves.Length);
        foreach (FilamentId f in _serves)
        {
            writer.WriteInt32(f.Value);
        }

        Inner.WriteCanonical(writer);
        Outer.WriteCanonical(writer);
        writer.WriteInt64(WallPitchNm);
        writer.WriteInt32(WallLoops);
        writer.WriteInt64(HeightNm);
        writer.WriteCount(_layers.Length);
        foreach (TowerLayer l in _layers)
        {
            l.WriteCanonical(writer);
        }
    }
}


/// <summary>
/// 预挤的一块〔Lix 3bd21e04 WipeTower2.cpp〕：换到 <see cref="Filament"/>、在预挤框内冲刷，不是末块时再卸料并空移到下一框起点。
/// 坐标为内部坐标（与塔项相同，写出时经 <see cref="Slicing.TaskTranslation.ToBed"/>）。
/// </summary>
/// <param name="Filament">本块的耗材。</param>
/// <param name="Event">换入本块耗材的事件下标（K − 1）；首块为 −1（由初始换刀换入）。</param>
/// <param name="Start">预挤框起点（框左下角 ld）。</param>
/// <param name="Wipe">冲刷项（从框起点起）。</param>
/// <param name="Unload">卸料项（含移到卸料起点、卸料线与卸料后的 F2400 空移）；末块为空。</param>
/// <param name="Next">卸料后空移到的下一框起点；末块为 null。</param>
public sealed record PrimeBlock(
    FilamentId Filament, int Event, Point2 Start, TowerItem[] Wipe, TowerItem[] Unload, Point2? Next,
    long WipeWidthNm, long UnloadWidthNm, long WipeReqENm, long UnloadReqENm, long WipePlannedENm, long UnloadPlannedENm) : ICanonicalWritable
{
    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(Filament.Value);
        writer.WriteInt32(Event);
        writer.WriteInt64(Start.X);
        writer.WriteInt64(Start.Y);
        writer.WriteCount(Wipe.Length);
        foreach (TowerItem it in Wipe)
        {
            it.WriteCanonical(writer);
        }

        writer.WriteCount(Unload.Length);
        foreach (TowerItem it in Unload)
        {
            it.WriteCanonical(writer);
        }

        writer.WriteBool(Next.HasValue);
        if (Next is Point2 n)
        {
            writer.WriteInt64(n.X);
            writer.WriteInt64(n.Y);
        }

        writer.WriteInt64(WipeWidthNm);
        writer.WriteInt64(UnloadWidthNm);
    }
}

/// <summary>
/// 起打前预挤：<c>single_extruder_multi_material_priming</c> 开且出塔时，按 <see cref="Tools"/> 的次序逐头在床前沿预挤，
/// 末块的耗材即首层第一个打印的耗材〔Lix 3bd21e04 WipeTower2.cpp；GCode.cpp〕。
/// </summary>
/// <param name="Tools">预挤次序（原版 all_extruders：用到的耗材按号升序、首个打印耗材移到末尾）。</param>
/// <param name="ZNm">首层层顶。</param>
/// <param name="HeightNm">首层层厚。</param>
/// <param name="Extents">预挤挤出的包围盒（热床坐标 nm，未外扩），用于与打印范围的重叠告警。</param>
public sealed record PrimingPlan(FilamentId[] Tools, PrimeBlock[] Blocks, long ZNm, long HeightNm, RectNm Extents) : ICanonicalWritable
{
    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(Tools.Length);
        foreach (FilamentId f in Tools)
        {
            writer.WriteInt32(f.Value);
        }

        writer.WriteCount(Blocks.Length);
        foreach (PrimeBlock b in Blocks)
        {
            b.WriteCanonical(writer);
        }

        writer.WriteInt64(ZNm);
        writer.WriteInt64(HeightNm);
    }
}

/// <summary>末层无换刀 CP 块。</summary>
/// <param name="Start">本层（最后输出层 j = L）第一带的带起点 P（无卸料形式）。</param>
/// <param name="ZNm">H + <c>layer_height</c>。</param>
/// <param name="RotationDeg">塔旋转角：<paramref name="Start"/> 已旋转；写出器按轴向偏移合成的块内点，偏移向量按此角旋转。</param>
public readonly record struct FinalCpBlock(Point2 Start, long ZNm, long LineWidthNm, long SpacingNm, sbyte Direction, double RotationDeg = 0);

/// <summary>P7t 的消息级别。</summary>
public enum TcIssueLevel : byte
{
    Warning = 0,
    Error = 1,

    /// <summary>动态不支持（退出码 3）：带 <see cref="TcIssue.Reason"/>。</summary>
    Unsupported = 2,
}

/// <summary>
/// P7t 产出的消息。阶段包装把 Warning 经 <c>IWarningSink</c> 发出，把 Error 映射为 <c>SceneIssue</c> 后一次抛出 <c>SceneValidationException</c>。
/// Unsupported 带 <paramref name="Reason"/>、<paramref name="Message"/> 为 null，阶段包装以"不支持"结束（<c>E-SUP-RUNTIME</c>，退出码 3）。
/// </summary>
public sealed record TcIssue(
    string Code, TcIssueLevel Level, Messages.MessageText? Message, int ObjectOrder = -1, string? ObjectName = null, int RuleOrder = 0, string? OptKey = null,
    SupportReason? Reason = null);

/// <summary>P7t 输出（阶段 75 全局槽位，全任务一份）。</summary>
public sealed class ToolchangePlan : ICanonicalWritable
{
    private readonly FilamentId[] _firstUseOrder;
    private readonly PlannedLayer[] _layers;
    private readonly ToolchangeEvent[] _events;
    private readonly TowerPlan[] _towers;
    private readonly TemperatureRequirement[] _temperatures;

    internal ToolchangePlan(
        InitialToolchange? initial, FilamentId[] firstUseOrder, PlannedLayer[] layers, ToolchangeEvent[] events,
        TowerPlan[] towers, TemperatureRequirement[] temperatures, FinalCpBlock? finalCp)
    {
        for (int i = 0; i < events.Length; i++)
        {
            if (events[i].K != i + 1)
            {
                throw new InvalidOperationException("toolchange events must be numbered 1..n");
            }
        }

        Initial = initial;
        _firstUseOrder = firstUseOrder;
        _layers = layers;
        _events = events;
        _towers = towers;
        _temperatures = temperatures;
        FinalCp = finalCp;
    }

    /// <summary>初始换刀；全任务无挤出时为 null。</summary>
    public InitialToolchange? Initial { get; }

    /// <summary>
    /// 逐件多耗材：实例写出次序与各实例层数。非 null 时 <see cref="Layers"/> 为扁平序列（<see cref="SequentialFlatten"/>：每个实例的各层依次排开，每层只含该实例的片段），
    /// 层号取各层的 <see cref="LayerToolpaths.OutputLayer"/>；事件的 <see cref="ToolchangeEvent.OutputLayer"/> 为扁平序列中的下标。P7t 阶段体在规划之后、发布之前填入。不进规范写出。
    /// </summary>
    public IReadOnlyList<(ObjectRef Instance, int[] Layers)>? Sequential { get; internal set; }

    /// <summary>
    /// 按输出层的路径（按输出层读路径的消费方用）：扁平序列时把同一输出层的各实例块依次拼回一层（相邻同耗材的块合并；没有实例的层为空层），否则即各规划层的路径。
    /// </summary>
    public LayerToolpaths[] OutputLayerPaths(ReadOnlySpan<OutputLayer> output)
    {
        int count = output.Length;
        var paths = new LayerToolpaths[count];
        if (Sequential is null)
        {
            if (_layers.Length != count)
            {
                throw new InvalidOperationException("toolchange plan must have one planned layer per output layer");
            }

            for (int i = 0; i < count; i++)
            {
                paths[i] = _layers[i].Layer;
            }

            return paths;
        }

        var blocks = new List<ToolBlock>?[count];
        foreach (PlannedLayer pl in _layers)
        {
            int i = pl.Layer.OutputLayer;
            if (i >= count)
            {
                throw new InvalidOperationException("flattened toolchange plan refers to a layer outside the output layer plan");
            }

            List<ToolBlock> list = blocks[i] ??= [];
            foreach (ToolBlock b in pl.Layer.Blocks)
            {
                if (list.Count > 0 && list[^1].Filament == b.Filament)
                {
                    var segs = new List<PathSegment>(list[^1].Segments.Length + b.Segments.Length);
                    segs.AddRange(list[^1].Segments);
                    segs.AddRange(b.Segments);
                    list[^1] = new ToolBlock(b.Filament, b.Tool, segs);
                }
                else
                {
                    list.Add(b);
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            paths[i] = new LayerToolpaths(i, output[i].ZNm, (IReadOnlyList<ToolBlock>?)blocks[i] ?? []);
        }

        return paths;
    }

    /// <summary>裙边；不生成时为 null。P7t 阶段体在规划之后、发布之前填入。</summary>
    public SkirtPlan? Skirt { get; internal set; }

    /// <summary>
    /// 以裙边信息重做块首重排（<see cref="Paths.BlockStartReplan.Apply"/>；第一个参数：层号 → 本层打合并裙边；第二个：（层号，块）→ 块内第一次访问之前打逐物体裙边，
    /// 按写出次序逐块调用）。P7t 规划给出，阶段体定出裙边之后调用；不进规范输出。
    /// </summary>
    internal Action<Func<int, bool>?, Func<int, Paths.ToolBlock, bool>?>? RedoBlockStarts { get; init; }

    /// <summary>S9 打开时的首层凸包点（nm，G-code 坐标）；S9 关闭时为 null。P7t 阶段体在裙边之后填入，不进规范输出。</summary>
    internal IReadOnlyList<Point2>? FirstLayerHullPoints { get; set; }

    /// <summary>
    /// 模板变量用的首层凸包（<see cref="ToolchangePlanStage"/> 照原版 2.5.2 取点）：只在模板引用到时求一次（写出阶段经 <c>MacroJobFacts</c> 惰性调用）。
    /// P7t 阶段体在裙边之后填入，不进规范输出。
    /// </summary>
    internal Func<FirstLayerHull>? FirstLayerHull { get; set; }

    /// <summary>回扫预热的分段数（<c>preheat_steps</c>，≥ 1）。P7t 阶段体填入，不进规范输出。</summary>
    internal int PreheatSteps { get; set; } = 1;

    /// <summary>
    /// 塔旁停靠等温的停靠点，按事件下标，内部坐标；非塔换刀为 null。<c>wait_for_temp_on_wipe_tower</c> = 0 时整体为 null。
    /// P7t 阶段体在规划之后、发布之前填入。
    /// </summary>
    public Point2?[]? TowerWaitParks { get; internal set; }

    /// <summary>
    /// S4 请求：塔低于层顶时，换刀回抽先只回抽到普通回抽量、纯 Z 升回层顶，再回抽余量〔Core GCode.cpp〕。P7t 阶段体填入。
    /// </summary>
    public bool S4Requested { get; internal set; }

    /// <summary>
    /// 塔跳过稀疏层（<see cref="ToolChangeSettings.SparseLayersSkipped"/>）：原版此时按塔自己的 Z 写塔段〔Lix 3bd21e04 GCode.cpp〕，
    /// 混色子层换刀不沿用子层 Z。P7t 阶段体填入。不进规范写出。
    /// </summary>
    internal bool SparseLayersSkipped { get; set; }

    /// <summary>跳过稀疏层的压缩塔净空终判不过，本次改打整塔（W-TC-026，D-TCO-005 0.4）。</summary>
    internal bool CompactedFallback { get; set; }

    /// <summary>S4 的切片前决定（没有请求时 null）。作业报告在没有塔规划结局时取它。不进规范写出。</summary>
    internal S4Settings? S4Prepared { get; set; }

    /// <summary>
    /// S4 实际跳过的塔层（按输出层）：P8 兜底扫描对换入层与换出层之间含这些层的来访照原版不判补量。
    /// 整塔、未请求 S4 或分道塔时为 null 或全假。不进规范写出。
    /// </summary>
    internal bool[]? S4SkippedLayers { get; init; }

    /// <summary>
    /// 稀疏层合并并掉的塔层（按输出层）：这些层不打塔，但照原版仍算有塔的层（<c>layer_tools.has_wipe_tower</c>），
    /// 块内首条挤出照写 ;TYPE:、;WIDTH:、;HEIGHT:〔Lix 3bd21e04 GCode.cpp〕。未开合并或分道塔时为 null。不进规范写出。
    /// </summary>
    internal bool[]? CombinedAwayLayers { get; init; }

    /// <summary>输出层 <paramref name="outputLayer"/> 是否为稀疏层合并并掉的塔层。</summary>
    internal bool IsCombinedAway(int outputLayer) => CombinedAwayLayers is { } c && outputLayer >= 0 && outputLayer < c.Length && c[outputLayer];

    /// <summary>
    /// P7t 判 E-TC-001 所用的塔占地外缘（旋转后外缘的轴对齐包围盒，不含 2 mm 间隙；= <see cref="TowerActual.Edge"/>）。P8 写出前按同一外缘复判支撑占地。
    /// 无塔为 null。不进规范写出（不改变计划的规范字节）。
    /// </summary>
    internal RectNm? TowerFootprintEdge { get; set; }

    /// <summary>
    /// type1 塔的占地外缘（塔外框 <c>get_bbx()</c> 含 brim，经塔位、旋转与肋偏移变换后的轴对齐包围盒，任务坐标）。P7t 按它判 E-TC-001 / 002，
    /// P8 写出前按它复判支撑占地（同 <see cref="TowerFootprintEdge"/>，另放一处，不影响写出器的离塔擦嘴）。非 type1 时为 null。
    /// </summary>
    internal RectNm? Type1FootprintEdge { get; set; }

    /// <summary>
    /// P7t 终检报 W-TC-023 的物体序（实际塔压物体凸包、照原版照常出件）：P8 写出前的支撑复判跳过这些物体（与 P7t 同一口径）。没有时为空。不进规范写出。
    /// </summary>
    internal int[] TowerOverlapObjects { get; set; } = [];

    /// <summary>进塔绕行的避让框与塔身多边形（<see cref="TowerActual.ApproachBox"/>、<see cref="TowerActual.ApproachBody"/>）。无塔为 null。不进规范写出。</summary>
    internal (RectNm Box, Point2[] Body)? TowerApproach { get; set; }

    /// <summary>首次正向挤出顺序（头块 <c>; filament:</c>）。</summary>
    public ReadOnlySpan<FilamentId> FirstUseOrder => _firstUseOrder;

    /// <summary>与 OutputLayerPlan 一一对应。</summary>
    public ReadOnlySpan<PlannedLayer> Layers => _layers;

    /// <summary>全文件，按发生先后；K 从 1 连续。</summary>
    public ReadOnlySpan<ToolchangeEvent> Events => _events;

    /// <summary>M4 长度 0 或 1。</summary>
    public ReadOnlySpan<TowerPlan> Towers => _towers;

    /// <summary>
    /// S14 分道塔：代替经典塔时非 null，此时 <see cref="Towers"/> 为空、塔换刀事件 <see cref="ToolchangeEvent.Band"/> 为 null，
    /// 只有输出层 0 有一个塔步骤（首层底座）。不进规范写出。
    /// </summary>
    internal Lane.LaneTowerPlan? Lane { get; init; }

    /// <summary>
    /// type1 擦拭塔：非 null 时塔段照原版 <c>append_tcr</c> 写出塔体给出的文本块（原版 <c>if type2 … else …</c> 的 else 一支），
    /// <see cref="Towers"/> 不用。现由 R1 <c>WIPE_TOWER_TYPE</c> 在写出之前拒切，生产路径恒为 null。不进规范写出。
    /// </summary>
    internal Type1.Type1WriteInput? Type1Tower { get; set; }

    /// <summary>
    /// 分道塔状态（<c>tco.lane_plan/1</c> 的 <c>emitted</c>）〔Core LaneTowerState.off_reason〕：有塔时为停用原因，分道塔生效时为空串；无塔时为 null。不进规范写出。
    /// </summary>
    internal string? LaneOffReason { get; init; }

    /// <summary>按（事件下标，种类）排序。</summary>
    public ReadOnlySpan<TemperatureRequirement> Temperatures => _temperatures;

    /// <summary>
    /// 塔接口层设置（<c>enable_tower_interface_features</c> = 1 且是经典塔时非 null）：写出器按它在塔换刀中写接口温度行、
    /// 给换料模板与 filament_start 换入耗材的温度变量。不进规范写出（其作用已体现在带与温度需求中）。
    /// </summary>
    internal TowerInterfaceSettings? TowerInterface { get; init; }

    public FinalCpBlock? FinalCp { get; }

    /// <summary>起打前预挤；不预挤时为 null。只在预挤时追加进规范写出。</summary>
    public PrimingPlan? Priming { get; init; }

    /// <summary>该输出层的塔层（没有无塔片层时 q = OutputLayer + 1）；该输出层无塔段时为 null。</summary>
    public TowerLayer? TowerLayerFor(int outputLayer) => _towers.Length > 0 ? _towers[0].LayerFor(outputLayer) : null;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(Initial.HasValue);
        if (Initial is InitialToolchange init)
        {
            writer.WriteInt32(init.Filament.Value);
            writer.WriteInt32(init.Tool.Value);
            writer.WriteBool(init.MultiFilament);
            writer.WriteInt32(init.PrintTempC);
            writer.WriteBool(init.WriteRestore);
        }

        writer.WriteCount(_firstUseOrder.Length);
        foreach (FilamentId f in _firstUseOrder)
        {
            writer.WriteInt32(f.Value);
        }

        WriteAll(writer, _layers);
        WriteAll(writer, _events);
        WriteAll(writer, _towers);
        WriteAll(writer, _temperatures);
        writer.WriteBool(FinalCp.HasValue);
        if (FinalCp is FinalCpBlock cp)
        {
            writer.WriteInt64(cp.Start.X);
            writer.WriteInt64(cp.Start.Y);
            writer.WriteInt64(cp.ZNm);
            writer.WriteInt64(cp.LineWidthNm);
            writer.WriteInt64(cp.SpacingNm);
            writer.WriteByte((byte)cp.Direction);
        }

        if (Skirt is { } skirt)
        {
            skirt.WriteCanonical(writer); // 只在生成裙边时追加
        }

        if (Priming is { } priming)
        {
            writer.WriteByte(0x50); // 只在预挤时追加
            priming.WriteCanonical(writer);
        }

        if (TowerWaitParks is { } parks)
        {
            writer.WriteCount(parks.Length); // 只在塔旁等温时追加
            foreach (Point2? p in parks)
            {
                writer.WriteBool(p.HasValue);
                if (p is Point2 q)
                {
                    writer.WriteInt64(q.X);
                    writer.WriteInt64(q.Y);
                }
            }
        }
    }

    private static void WriteAll<T>(CanonicalWriter writer, IReadOnlyList<T> items)
        where T : ICanonicalWritable
    {
        writer.WriteCount(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            items[i].WriteCanonical(writer);
        }
    }
}

/// <summary>P7t 的结果：计划与消息。<see cref="Plan"/> 只在塔尺寸无法求出（E-TC-003 的 N 越界）时为 null。</summary>
/// <summary>
/// 实际塔的尺寸与首层外缘。<paramref name="PurgeRaised"/>：冲刷量高于配置量（原为补量加量，现有塔作业
/// 不再加量，恒为假）；为真时不做"实际 ⊆ P2 上界"断言（P7t 终检照常按实际塔判）。
/// </summary>
internal readonly record struct TowerActual(TowerSizing Sizing, RectNm Edge, bool PurgeRaised)
{
    /// <summary>进塔绕行的避让框：首层最外圈中心线包围盒按塔旋转变换后的包围盒（内部坐标）。</summary>
    public RectNm ApproachBox { get; init; }

    /// <summary>塔身矩形 R 按塔旋转变换后的四个角（内部坐标；进塔起点在其内时不绕行）。</summary>
    public Point2[] ApproachBody { get; init; } = [];
}

public sealed class ToolchangePlanResult
{
    private readonly TcIssue[] _issues;

    internal ToolchangePlanResult(ToolchangePlan? plan, TcIssue[] issues)
    {
        Plan = plan;
        _issues = issues;
    }

    public ToolchangePlan? Plan { get; }

    /// <summary>
    /// 实际塔的尺寸与首层外缘（含 brim），供 P7t 阶段断言"实际 ⊆ P2 上界"。无塔时为 null。
    /// </summary>
    internal TowerActual? TowerActual { get; init; }

    /// <summary>按产生顺序（确定）；E-* 与 W-* 混排，由 <see cref="TcIssue.Level"/> 区分。</summary>
    public ReadOnlySpan<TcIssue> Issues => _issues;

    public bool HasErrors
    {
        get
        {
            foreach (TcIssue i in _issues)
            {
                if (i.Level == TcIssueLevel.Error)
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// 换刀消息编号与场景校验 RuleOrder（= 1100 + E-TC 序号，临时值，以场景校验编号表为准）。E-TC-004、E-TC-005 由 P8 发出，此处只登记编号。
/// </summary>
public static class TcCodes
{
    public const string ETc001 = "E-TC-001";
    public const string ETc002 = "E-TC-002";
    public const string ETc003 = "E-TC-003";
    public const string ETc004 = "E-TC-004";

    /// <summary>换刀 Z 求值后复核不满足或 Z_T 无法确定（P8，前置条件失败，退出码 5）。</summary>
    public const string ETc005 = "E-TC-005";

    /// <summary>
    /// 塔位向量写坏（<c>enable_prime_tower</c> = 1）：前置条件，退出码 5，不回退；P1 / P2 静态判定，先于 P2 全部 R1。
    /// </summary>
    public const string ETc006 = "E-TC-006";

    /// <summary>跳过稀疏层的压缩塔与物体净空不足〔Lix Print.cpp〕。</summary>
    public const string ETc007 = "E-TC-007";

    /// <summary>用到擦拭塔而所选盘的下标越出 <c>wipe_tower_x/y</c> 的元素个数，照原版取第 0 个元素（P2 发出）。</summary>
    public const string WTc014 = "W-TC-014";

    /// <summary>P2 支撑占地估计与塔上界外缘 ⊕ 2 mm 相交：只提示、不拒切；E-TC-001 由 P7t 按实际支撑终判、P8 复判。</summary>
    public const string WTc015 = "W-TC-015";

    /// <summary>塔位已照原版夹回可打印区。</summary>
    public const string WTc016 = "W-TC-016";

    /// <summary>擦拭塔已自动挪开。</summary>
    public const string WTc021 = "W-TC-021";

    /// <summary>实际塔出可打印区，已移进可打印区。</summary>
    public const string WTc022 = "W-TC-022";

    /// <summary>实际塔与物体凸包相交：照原版只警告、照常出件（官方 2.4.1 Print.cpp）。</summary>
    public const string WTc023 = "W-TC-023";

    /// <summary>跳过稀疏层时机头会碰物体，擦拭塔已挪开（D-TCO-005 0.4）。</summary>
    public const string WTc025 = "W-TC-025";

    /// <summary>跳过稀疏层时机头会碰物体且挪不开，本次改打整塔（D-TCO-005 0.4）。</summary>
    public const string WTc026 = "W-TC-026";

    /// <summary>切片前：跳过稀疏层时机头可能碰物体、擦拭塔又挪不开，切片时如仍会碰到将改打整塔（D-TCO-005 0.4）。</summary>
    public const string WTc027 = "W-TC-027";

    /// <summary>`wipe_tower_filament` 越界，按 0 处理。</summary>
    public const string WTc017 = "W-TC-017";

    /// <summary>塔的首层估算外形碰缠绕检测禁区，只告警。</summary>
    public const string WTc018 = "W-TC-018";

    /// <summary>开缠绕检测而未开擦拭塔，只告警。</summary>
    public const string WTc019 = "W-TC-019";

    /// <summary>预挤挤出（外扩 0.5 mm）与前两层的打印范围或塔重叠，只告警。</summary>
    public const string WTc020 = "W-TC-020";

    /// <summary>不用擦拭塔而所选盘的下标越界，配置块写第 0 个元素（信息码，不进 warnings.json；P1 发出）。</summary>
    public const string IWtPosFallback = "I-TC-WTPOS-FALLBACK";

    public const string WTc003 = "W-TC-003";
    public const string WTc004 = "W-TC-004";
    public const string WTc005 = "W-TC-005";
    public const string WTc008 = "W-TC-008";
    public const string WTc012 = "W-TC-012";

    public const string TowerTallNoCone = "TOWER_TALL_NO_CONE";
    public const string MixedFamilyTallTower = "MIXED_FAMILY_TALL_TOWER";

    /// <summary>自定层顺序未列出某层用到的耗材：R1，P7t。</summary>
    public const string CustomSequenceIncomplete = "TOOLCHANGE_CUSTOM_SEQUENCE_INCOMPLETE";
    public const string ToolchangeRetractOverlap = "TOOLCHANGE_RETRACT_OVERLAP";

    /// <summary>换层出口交给不经塔的换刀时换层模板会动：R1，P8。</summary>
    public const string ToolchangeLayerTemplateMotion = "TOOLCHANGE_LAYER_TEMPLATE_MOTION";

    /// <summary>无塔多耗材的不支持原因码：各变体为 P2 判定行；补量不足的 <c>.retract_overlap</c> 已撤销。</summary>
    public const string TowerlessMultiFilament = "TOWERLESS_MULTI_FILAMENT";

    /// <summary>S6 料架起挤长度 L &gt; 200 mm（U1 单次纯挤出上限，固件报错中止打印）：R1，P7t。</summary>
    public const string DockPrimeTooLong = "TC_DOCK_PRIME_TOO_LONG";

    /// <summary><c>delta_temperature</c> ≠ 0：预热按 T_p，未加该键（P2 发出）。</summary>
    public const string WTc009 = "W-TC-009";

    public const int RuleOrderETc001 = 1101;
    public const int RuleOrderETc002 = 1102;
    public const int RuleOrderETc003 = 1103;
    public const int RuleOrderETc004 = 1104;
    public const int RuleOrderETc005 = 1105;
    public const int RuleOrderETc006 = 1106;
    public const int RuleOrderETc007 = 1107;
}
