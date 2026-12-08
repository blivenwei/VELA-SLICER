using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Infill;

/// <summary>一条填充路径（最小字段，其余字段只能追加）。</summary>
public sealed class InfillPath : ICanonicalWritable
{
    private readonly Point2[] _points;

    public InfillPath(
        Point2[] points,
        bool closed,
        long widthNm,
        ExtrusionRole role,
        int island,
        bool reversible,
        int chain,
        int chainIndex,
        bool chainReversible,
        InfillPattern pattern,
        CrossSection section)
    {
        // 不变式：方向与链字段无缺省值，在构造时检查（所有构建）。
        if ((chain < 0) != (chainIndex < 0) || (chain >= 0 && reversible) || (chain < 0 && chainReversible))
        {
            throw new ArgumentException("chain members are not individually reversible; non-chain paths have no chain index (ADR-040 v0.3b CR-F1)");
        }

        bool monotonic = pattern is InfillPattern.Monotonic or InfillPattern.MonotonicLine;
        if (monotonic != (chain >= 0))
        {
            throw new ArgumentException("monotonic patterns are exactly the chained paths (R-0037 F-2)", nameof(pattern));
        }

        if (section == CrossSection.Circle && role is not (ExtrusionRole.InternalBridge or ExtrusionRole.Bridge))
        {
            throw new ArgumentException("circular cross-section only occurs on bridge roles (R-0037 F-2; D-TBR-001)", nameof(section));
        }

        ArgumentNullException.ThrowIfNull(points);
        if (points.Length < 2)
        {
            throw new ArgumentException("infill path needs at least 2 points", nameof(points));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthNm);
        ArgumentOutOfRangeException.ThrowIfNegative(island);
        _points = (Point2[])points.Clone();
        Closed = closed;
        WidthNm = widthNm;
        Role = role;
        Island = island;
        Reversible = reversible;
        Chain = chain;
        ChainIndex = chainIndex;
        ChainReversible = chainReversible;
        Pattern = pattern;
        Section = section;
    }

    public ReadOnlySpan<Point2> Points => _points;

    public bool Closed { get; }

    public long WidthNm { get; }

    public ExtrusionRole Role { get; }

    /// <summary>所属岛（与墙线同一编号）。</summary>
    public int Island { get; }

    /// <summary>开放路径能否反向打印；链成员恒为 false。</summary>
    public bool Reversible { get; }

    /// <summary>预排序链编号，−1 表示不属于链。</summary>
    public int Chain { get; }

    /// <summary>链内序号（从 0 连续），非链为 −1。</summary>
    public int ChainIndex { get; }

    /// <summary>整链能否反序打印；非链为 false。</summary>
    public bool ChainReversible { get; }

    public InfillPattern Pattern { get; }

    public CrossSection Section { get; }

    /// <summary>挤出厚度（nm）；0 为取区域层厚。多层合并的稀疏填充为组内各层厚度之和〔照 Lix PrintObject.cpp templ.thickness〕。</summary>
    public long HeightNm
    {
        get => _heightNm;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _heightNm = value;
        }
    }

    private readonly long _heightNm;

    /// <summary>所属填充集合（原版每个填充面一次 fill_surface_extrusion 产出一个 ExtrusionEntityCollection，含该面的面内间隙）：
    /// 区域内编号，从 0 起按生成次序；−1 为不属于填充集合（墙间间隙等）。P7 按集合做原版的 chain_and_reorder。</summary>
    public int Collection { get; init; } = -1;

    /// <summary>在集合内的生成次序（原版集合内实体的初始次序）；不属于集合为 −1。</summary>
    public int CollectionIndex { get; init; } = -1;

    public bool CollectionNoSort { get; init; }

    /// <summary>桥（外部 / 内部）所在桥接面的桥向（度，出线所用的面方向）；其余为 null。P7 按它与区域签名把同角桥跨区域归组〔照 Lix Fill.cpp params.bridge_angle =
    /// surface.bridge_angle〕。不进规范字节。</summary>
    public double? BridgeAngleDeg { get; init; }

    /// <summary>墙组成员的用途耗材：成员的用途耗材与区域描述的不同时给出（成员全为区域耗材时为六个用途都取区域耗材）；
    /// null 为按区域描述的 <see cref="Slicing.RegionDescriptor.Roles"/>。P7 按它把路径分到用途耗材的块。</summary>
    public Slicing.RegionRoles? Roles { get; init; }

    /// <summary>墙组成员的区域配置表项：与区域描述的表项不同时给出；null 为按区域描述。P7 写进路径来源。</summary>
    public Slicing.RegionConfigRef? Config { get; init; }

    /// <summary>同一路径换上成员的区域配置表项（其余字段不变）。</summary>
    public InfillPath WithConfig(Slicing.RegionConfigRef? config) =>
        new(_points, Closed, WidthNm, Role, Island, Reversible, Chain, ChainIndex, ChainReversible, Pattern, Section)
        {
            HeightNm = HeightNm,
            Collection = Collection,
            CollectionIndex = CollectionIndex,
            CollectionNoSort = CollectionNoSort,
            BridgeAngleDeg = BridgeAngleDeg,
            Roles = Roles,
            Config = config,
            Arcs = Arcs,
        };

    /// <summary>同一路径换上成员的用途耗材（其余字段不变）。</summary>
    public InfillPath WithRoles(Slicing.RegionRoles? roles) =>
        new(_points, Closed, WidthNm, Role, Island, Reversible, Chain, ChainIndex, ChainReversible, Pattern, Section)
        {
            HeightNm = HeightNm,
            Collection = Collection,
            CollectionIndex = CollectionIndex,
            CollectionNoSort = CollectionNoSort,
            BridgeAngleDeg = BridgeAngleDeg,
            Roles = roles,
            Config = Config,
            Arcs = Arcs,
        };

    /// <summary>圆弧链（开圆弧拟合时的拟合结果）；其余为 null。只在有值时追加进规范字节。</summary>
    internal Paths.PathArcs? Arcs { get; init; }

    /// <summary>同一路径换点列与链号（其余字段不变，含 <see cref="HeightNm"/>、集合字段与圆弧链；调用方只换同一几何的点列）。</summary>
    public InfillPath With(Point2[] points, int chain) => With(points, chain, Collection);

    /// <summary>同 <see cref="With(Point2[], int)"/>，另换集合号（多个生成结果合并时重编）。</summary>
    public InfillPath With(Point2[] points, int chain, int collection) =>
        new(points, Closed, WidthNm, Role, Island, Reversible, chain, ChainIndex, ChainReversible, Pattern, Section)
        {
            HeightNm = HeightNm,
            Collection = collection,
            CollectionIndex = CollectionIndex,
            CollectionNoSort = CollectionNoSort,
            BridgeAngleDeg = BridgeAngleDeg,
            Roles = Roles,
            Config = Config,
            Arcs = Arcs,
        };

    /// <summary>拟合并简化后的路径：换点列与圆弧链，其余字段不变。</summary>
    internal InfillPath WithFitted(Point2[] points, Paths.PathArcs? arcs) =>
        new(points, Closed, WidthNm, Role, Island, Reversible, Chain, ChainIndex, ChainReversible, Pattern, Section)
        {
            HeightNm = HeightNm,
            Collection = Collection,
            CollectionIndex = CollectionIndex,
            CollectionNoSort = CollectionNoSort,
            BridgeAngleDeg = BridgeAngleDeg,
            Roles = Roles,
            Config = Config,
            Arcs = arcs,
        };

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePoints(_points);
        writer.WriteBool(Closed);
        writer.WriteInt64(WidthNm);
        writer.WriteByte((byte)Role);
        writer.WriteInt32(Island);
        writer.WriteBool(Reversible);
        writer.WriteInt32(Chain);
        writer.WriteInt32(ChainIndex);
        writer.WriteBool(ChainReversible);
        writer.WriteByte((byte)Pattern);
        writer.WriteByte((byte)Section);
        if (HeightNm > 0)
        {
            writer.WriteInt64(HeightNm); // 只在合并时写，缺省规范输出不变
        }

        if (Collection >= 0)
        {
            writer.WriteInt32(Collection);
            writer.WriteInt32(CollectionIndex);
            writer.WriteBool(CollectionNoSort);
        }

        Roles?.WriteCanonical(writer); // 只在成员用途耗材与区域不同时写，缺省规范输出不变
        if (Config is Slicing.RegionConfigRef c)
        {
            writer.WriteInt32(c.Index); // 只在成员表项与区域不同时写，缺省规范输出不变
        }

        Arcs?.WriteCanonical(writer); // 只在有圆弧链时写
    }
}

/// <summary>一个区域的填充结果。</summary>
public sealed class RegionInfill : ICanonicalWritable
{
    private readonly InfillPath[] _paths;
    private readonly FillArea[] _areas;

    public RegionInfill(IReadOnlyList<InfillPath> paths)
        : this(paths, [], InfillReport.Empty)
    {
    }

    /// <summary>路径、按（岛，角色序）的填充区域与报告。</summary>
    public RegionInfill(IReadOnlyList<InfillPath> paths, IReadOnlyList<FillArea> areas, InfillReport report)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(areas);
        ArgumentNullException.ThrowIfNull(report);
        _paths = new InfillPath[paths.Count];
        for (int i = 0; i < _paths.Length; i++)
        {
            _paths[i] = paths[i];
        }

        _areas = new FillArea[areas.Count];
        for (int i = 0; i < _areas.Length; i++)
        {
            _areas[i] = areas[i];
            ArgumentNullException.ThrowIfNull(_areas[i].Area);
        }

        Report = report;

        // 同一链的成员在列表中相邻成段、序号恰为 0..n−1 的一个排列（打印次序按 ChainIndex，P7），
        // 且岛、角色、图案、整链可反向标志相同。
        int start = 0;
        while (start < _paths.Length)
        {
            int chain = _paths[start].Chain;
            int end = start + 1;
            while (end < _paths.Length && chain >= 0 && _paths[end].Chain == chain)
            {
                end++;
            }

            if (chain >= 0)
            {
                var seen = new bool[end - start];
                for (int i = start; i < end; i++)
                {
                    InfillPath p = _paths[i];
                    InfillPath h = _paths[start];
                    if ((uint)p.ChainIndex >= (uint)seen.Length || seen[p.ChainIndex]
                        || p.Island != h.Island || p.Role != h.Role || p.Pattern != h.Pattern || p.ChainReversible != h.ChainReversible)
                    {
                        throw new ArgumentException("chain members must be adjacent, indexed 0..n-1 and share island, role, pattern and reversibility", nameof(paths));
                    }

                    seen[p.ChainIndex] = true;
                }

                for (int i = end; i < _paths.Length; i++)
                {
                    if (_paths[i].Chain == chain)
                    {
                        throw new ArgumentException("chain members must be adjacent in the list", nameof(paths));
                    }
                }
            }

            start = end;
        }
    }

    public ReadOnlySpan<InfillPath> Paths => _paths;

    /// <summary>非空的角色填充区域，按（岛的规范序号，角色序）排列。</summary>
    public ReadOnlySpan<FillArea> Areas => _areas;

    public InfillReport Report { get; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(_paths.Length);
        foreach (InfillPath p in _paths)
        {
            p.WriteCanonical(writer);
        }

        writer.WriteCount(_areas.Length);
        foreach (FillArea a in _areas)
        {
            writer.WriteInt32(a.Island);
            writer.WriteByte((byte)a.Role);
            writer.WritePolygonSet(a.Area);
        }

        Report.WriteCanonical(writer);
    }
}

/// <summary>一个岛、一个角色的填充区域，规范形式。</summary>
public readonly record struct FillArea(int Island, ExtrusionRole Role, PolygonSet Area);

/// <summary>每（实例，层，区域）一项的填充报告，字段次序即规格次序。面积为精确二倍面积（nm²·2）。<c>null</c> 表示"未计算"。</summary>
public sealed class InfillReport : ICanonicalWritable
{
    private readonly int[] _partialShellIslands;

    public InfillReport(
        int narrowStrips,
        Int128 narrowArea2,
        int bottomAboveFirst,
        Int128 bottomAboveFirstArea2,
        IReadOnlyList<int> partialShellIslands,
        int? smallSparseComponents,
        int filamentStackPairs,
        Int128 filamentStackArea2,
        int? narrowSolidBlocks)
    {
        ArgumentNullException.ThrowIfNull(partialShellIslands);
        NarrowStrips = narrowStrips;
        NarrowArea2 = narrowArea2;
        BottomAboveFirst = bottomAboveFirst;
        BottomAboveFirstArea2 = bottomAboveFirstArea2;
        _partialShellIslands = [.. partialShellIslands];
        SmallSparseComponents = smallSparseComponents;
        FilamentStackPairs = filamentStackPairs;
        FilamentStackArea2 = filamentStackArea2;
        NarrowSolidBlocks = narrowSolidBlocks;
    }

    /// <summary>全 0、两项"未计算"。</summary>
    public static InfillReport Empty { get; } = new(0, 0, 0, 0, [], null, 0, 0, null);

    /// <summary>未出线的窄条数。</summary>
    public int NarrowStrips { get; }

    public Int128 NarrowArea2 { get; }

    /// <summary>首层以上的底面（悬空）岛数。</summary>
    public int BottomAboveFirst { get; }

    public Int128 BottomAboveFirstArea2 { get; }

    /// <summary>部分实心的岛（规范序号升序）。</summary>
    public ReadOnlySpan<int> PartialShellIslands => _partialShellIslands;

    /// <summary>小稀疏连通块数；null = 未计算。</summary>
    public int? SmallSparseComponents { get; }

    public int FilamentStackPairs { get; }

    public Int128 FilamentStackArea2 { get; }

    /// <summary>窄内部实心未按同心写法的块数；null = 未计算。</summary>
    public int? NarrowSolidBlocks { get; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(NarrowStrips);
        WriteInt128(writer, NarrowArea2);
        writer.WriteInt32(BottomAboveFirst);
        WriteInt128(writer, BottomAboveFirstArea2);
        writer.WriteCount(_partialShellIslands.Length);
        foreach (int i in _partialShellIslands)
        {
            writer.WriteInt32(i);
        }

        writer.WriteOptionalInt32(SmallSparseComponents);
        writer.WriteInt32(FilamentStackPairs);
        WriteInt128(writer, FilamentStackArea2);
        writer.WriteOptionalInt32(NarrowSolidBlocks);
    }

    private static void WriteInt128(CanonicalWriter writer, Int128 v)
    {
        writer.WriteInt64((long)(ulong)(v & ulong.MaxValue));
        writer.WriteInt64((long)(v >> 64));
    }
}

/// <summary>P6 槽位内容，区域与 P4 一一对应。</summary>
/// <summary>回抽判定用的一块内部区域：面与所属墙组成员的配置引用（没有成员时为 null，即区域配置）。</summary>
public sealed record InternalBlock(PolygonSet Area, Slicing.RegionConfigRef? Config);

public sealed class InfillUnitResult : ICanonicalWritable
{
    private readonly RegionInfill[] _regions;

    public InfillUnitResult(IReadOnlyList<RegionInfill> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);
        _regions = new RegionInfill[regions.Count];
        for (int i = 0; i < _regions.Length; i++)
        {
            _regions[i] = regions[i];
        }
    }

    public ReadOnlySpan<RegionInfill> Regions => _regions;

    /// <summary>本单元判出的动态兜底项（<c>FILAMENT_STACK</c>、<c>OVERHANG</c>；先判后报）：只记录、不抛出，
    /// 阶段体逐条写旁路记录，P6r 报告。不进规范字节（同 <c>WallUnitResult.Fallbacks</c>）。</summary>
    public IReadOnlyList<Pipeline.PipelineFailureException> Fallbacks { get; init; } = [];

    /// <summary>逐区域内部块（与 <see cref="Regions"/> 逐项对应；区域 R^xy 减去未外扩的顶面、底面，有墙组成员时按成员切开并带成员配置，只含稀疏密度 &gt; 0 的部分），
    /// 供写出器回抽判定。没有时为空表。不进规范字节（由 P4 / P6 几何确定地导出）。</summary>
    public IReadOnlyList<IReadOnlyList<InternalBlock>> InternalAreas { get; internal set; } = [];

    /// <summary>逐区域的稀疏填充密度（%，与 <see cref="Regions"/> 逐项对应），供作业报告的影子统计。不进规范字节。</summary>
    public IReadOnlyList<double> SparseDensities { get; internal set; } = [];

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(_regions.Length);
        foreach (RegionInfill r in _regions)
        {
            r.WriteCanonical(writer);
        }
    }
}
