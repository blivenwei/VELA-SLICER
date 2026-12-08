using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>一个打印区域的墙数与外墙、内墙线宽（nm；常规层与打印首层各一）：多区域单头假定填充区的墙带宽用（<see cref="VerticalShells.SingleHeadFill(InfillGeometry, PolygonSet, IReadOnlyList{InfillParameters}, IReadOnlyList{WallBand}?, long, bool)"/>）。</summary>
public readonly record struct WallBand(int WallLoops, long OuterWidthNm, long InnerWidthNm, long FirstOuterWidthNm, long FirstInnerWidthNm);

/// <summary>
/// 竖直壳的一层邻层数据：本实例层 j 的填充区之交用面 I_j（多区域时并上单头假定的填充区），
/// 投影用的顶面 Top_j、底面 Bot_j（U 空间，已 ⊕ 0.05·s），层顶与层底 z。
/// </summary>
public sealed record VerticalShellLayer(PolygonSet Holes, PolygonSet Top, PolygonSet Bottom, long TopNm, long BottomNm)
{
    /// <summary>顶面扩展之后的顶面（各区域之并，未外扩 0.05·s）：本层的顶面角色另并入它。没有扩展时为空。</summary>
    public PolygonSet Expanded { get; init; } = PolygonSet.Empty;

    /// <summary>本层各单元的填充区之并（不并单头假定的填充区）：水平壳的邻层内部区用。本层单元全取 <c>ensure_all</c> 时为空、不求。</summary>
    public PolygonSet Fill { get; init; } = PolygonSet.Empty;

    /// <summary>顶面（含顶面扩展）、底面的未外扩形：水平壳的投影源。本层单元全取 <c>ensure_all</c> 时为空、不求。</summary>
    public PolygonSet TopRaw { get; init; } = PolygonSet.Empty;

    /// <inheritdoc cref="TopRaw"/>
    public PolygonSet BottomRaw { get; init; } = PolygonSet.Empty;

    /// <summary>本层的实心线宽（nm，首层为首层线宽）：水平壳补宽门槛按投影源层取〔照 Lix PrintObject.cpp：layerm 为源层〕。不求时为 0。</summary>
    public long SolidWidthNm { get; init; }

    /// <summary>本层的外墙线宽（nm，首层为首层线宽）：水平壳窄条门槛按途经的邻层取〔照 Lix PrintObject.cpp：neighbor_layerm〕。不求时为 0。</summary>
    public long OuterWallWidthNm { get; init; }

    /// <summary>界面壳：逐打印区域的顶 / 底面、填充区与两种线宽（按该区域自己的参数）。没有开界面壳的物体为 null。</summary>
    internal IReadOnlyDictionary<PrintingRegionId, RegionShellFaces>? ByRegion { get; init; }
}

/// <summary>
/// 一个打印区域在一层的竖直壳 / 水平壳用面：<paramref name="Top"/>、<paramref name="Bottom"/> 已 ⊕ 0.05·s，
/// <paramref name="TopRaw"/>、<paramref name="BottomRaw"/> 未外扩（含顶面扩张），<paramref name="Fill"/> 为该区域的填充区，两种线宽按该区域本层的参数。
/// </summary>
internal sealed record RegionShellFaces(PolygonSet Top, PolygonSet Bottom, PolygonSet TopRaw, PolygonSet BottomRaw, PolygonSet Fill, long SolidWidthNm, long OuterWallWidthNm);

/// <summary><c>ensure_vertical_shell_thickness</c> 的取值〔照 Lix PrintConfig.hpp；旧写法 1 → <c>ensure_all</c>、0 → <c>ensure_moderate</c>〕。</summary>
public enum VerticalShellMode : byte
{
    /// <summary><c>ensure_all</c>（缺省）：竖直壳。</summary>
    All,

    /// <summary><c>ensure_moderate</c>：水平壳，投影遇空层继续（稀疏密度 &gt; 0 时）。</summary>
    Moderate,

    /// <summary><c>ensure_critical_only</c>：水平壳，遇空层即停，窄条门槛 0.2·外墙线宽。</summary>
    CriticalOnly,

    /// <summary><c>none</c>：水平壳，遇空层即停，窄条门槛 0.5·外墙线宽，补宽门槛 1 倍实心线宽。</summary>
    None,
}

public sealed class VerticalShellWindow
{
    private readonly VerticalShellLayer[] _layers;

    public VerticalShellWindow(int firstLayer, IReadOnlyList<VerticalShellLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        FirstLayer = firstLayer;
        _layers = [.. layers];
    }

    public int FirstLayer { get; }

    /// <summary>
    /// 按区域合层物体：窗口按物体细层编号时本单元所在的序号；null = 按本区域组的层号（与单元层号相同）。
    /// 倍数 &gt; 1 的区域只编号段长 ≠ 0 的细层〔照 Lix PrintObject.cpp〕，其余区域编号全部细层。
    /// </summary>
    public int? Self { get; init; }

    /// <summary><see cref="Self"/> 非空时的层数（编号范围 [0, Count)）。</summary>
    public int Count { get; init; }

    public Func<int, PolygonSet>? U { get; init; }

    /// <summary>不论 <c>ensure_vertical_shell_thickness</c> 取值都走水平壳（倍数 &gt; 1 的区域〔照 Lix PrintObject.cpp〕）。</summary>
    public bool Horizontal { get; init; }

    /// <summary>层 <paramref name="j"/> 在窗口内。</summary>
    public bool Has(int j) => j >= FirstLayer && j - FirstLayer < _layers.Length;

    public VerticalShellLayer At(int j) => Has(j) ? _layers[j - FirstLayer] : throw new InvalidOperationException("vertical shell window does not cover the layer");

    /// <summary>
    /// 界面壳：打印区域 <paramref name="id"/> 的窗口——各层的顶 / 底面、未外扩面、填充区与两种线宽换成该区域的（该层没有它时为空、线宽 0，
    /// 由取用处回落到本区域参数），I_j（<see cref="VerticalShellLayer.Holes"/>）、层面 z 与顶面扩展不变。没有逐区域面的层原样保留。
    /// </summary>
    internal VerticalShellWindow ForRegion(PrintingRegionId id)
    {
        var layers = new VerticalShellLayer[_layers.Length];
        for (int i = 0; i < layers.Length; i++)
        {
            VerticalShellLayer l = _layers[i];
            if (l.ByRegion is not { } by)
            {
                layers[i] = l;
                continue;
            }

            layers[i] = by.TryGetValue(id, out RegionShellFaces? f)
                ? l with { Top = f.Top, Bottom = f.Bottom, TopRaw = f.TopRaw, BottomRaw = f.BottomRaw, Fill = f.Fill, SolidWidthNm = f.SolidWidthNm, OuterWallWidthNm = f.OuterWallWidthNm }
                : l with { Top = PolygonSet.Empty, Bottom = PolygonSet.Empty, TopRaw = PolygonSet.Empty, BottomRaw = PolygonSet.Empty, Fill = PolygonSet.Empty, SolidWidthNm = 0, OuterWallWidthNm = 0 };
        }

        return new VerticalShellWindow(FirstLayer, layers) { Self = Self, Count = Count, U = U, Horizontal = Horizontal };
    }
}

/// <summary>
/// 竖直壳（<c>ensure_vertical_shell_thickness</c> = <c>ensure_all</c>）〔照 Lix PrintObject.cpp discover_vertical_shells、detect_surfaces_type〕：
/// 按上下各层投影的顶底面与上下填充区之交求本层需补实心的区域，整形、删小块后与内部区求差得稀疏区。
/// </summary>
internal static class VerticalShells
{
    /// <summary>EPSILON（原版 1e-4 mm）：投影层数的厚度条件。</summary>
    private const long EpsilonNm = 100;

    /// <summary>
    /// 一个单元在本层的顶面与底面（各区域之并，U 空间）〔照 Lix PrintObject.cpp〕：
    /// 顶 = opening(R^xy − U_{j+1}, w_ext/10)（无上层时为整个 R^xy），底同理用 U_{j−1}；两者相交时顶面让给底面；顶面再按区域做顶面扩展（<see cref="TopSurfaceExpansion"/>）；再各 ⊕ 0.05·s。
    /// <c>Expanded</c> 为扩展过的区域的顶面之并（未外扩），没有区域扩展时为空。
    /// <paramref name="parts"/> 第 r 项为区域 r 的墙组成员：有成员时扩展按成员面切开、各按成员参数做，结果并回整个区域的顶面；没有成员时为空表或 null，按区域参数做。
    /// <paramref name="internalOut"/> 非空时逐区域追加内部块 R^xy − (顶 ∪ 底)（未外扩口径，含顶面扩展），供写出器回抽判定：
    /// 有墙组成员时按成员面切开、各带成员配置，只留稀疏密度 &gt; 0 的成员；没有成员时整块，区域稀疏密度为 0 时为空表。
    /// <paramref name="partConfigs"/> 第 r 项为区域 r 各成员的配置引用，与 <paramref name="parts"/>[r] 逐项对应。
    /// <paramref name="lower2"/> 为 U_{j−2}（第 j − 1 层不是首层时给出）：区域开外部额外桥接层时，顶面扩展之后、内部块之前把第 j − 1 层底面桥上方的内部块并入底面。
    /// </summary>
    public static (PolygonSet Top, PolygonSet Bottom, PolygonSet Expanded, PolygonSet TopRaw, PolygonSet BottomRaw) Surfaces(
        InfillGeometry geo, IReadOnlyList<(PolygonSet Xy, InfillParameters P)> regions, PolygonSet upper, bool hasUpper, PolygonSet lower, bool hasLower,
        IReadOnlyList<IReadOnlyList<(PolygonSet Area, InfillParameters P)>>? parts = null, List<IReadOnlyList<InternalBlock>>? internalOut = null,
        IReadOnlyList<IReadOnlyList<Slicing.RegionConfigRef>>? partConfigs = null, PolygonSet? lower2 = null, bool forceRaw = false)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(regions);
        var tops = new List<PolygonSet>(regions.Count);
        var bottoms = new List<PolygonSet>(regions.Count);
        var expanded = new List<PolygonSet>();
        var topsRaw = new List<PolygonSet>(regions.Count);
        var bottomsRaw = new List<PolygonSet>(regions.Count);
        // 减数先 miter 外扩 10 nm（原版 diff_ex(…, ApplySafetyOffset::Yes)）。
        PolygonSet upperSafe = hasUpper ? geo.OffsetMiter(upper, Walls.CounterboreBridging.SafetyNm) : PolygonSet.Empty;
        PolygonSet lowerSafe = hasLower ? geo.OffsetMiter(lower, Walls.CounterboreBridging.SafetyNm) : PolygonSet.Empty;
        for (int r = 0; r < regions.Count; r++)
        {
            (PolygonSet xy, InfillParameters p) = regions[r];
            long d = (long)Numerics.Rounding.HalfUp(p.OuterWallWidthNm, 10);
            PolygonSet top = hasUpper ? Opening(geo, geo.Diff(xy, upperSafe), d) : xy;
            PolygonSet bottom = hasLower ? Opening(geo, geo.Diff(xy, lowerSafe), d) : xy;
            if (top.Count > 0 && bottom.Count > 0)
            {
                // 薄膜：顶底重叠处算底面（原版另有"小裂缝留作顶面"的细分，这里未做，属已知差异）。
                top = geo.Diff(top, bottom);
            }

            if (parts is not null && r < parts.Count && parts[r].Count > 0)
            {
                var pieces = new List<PolygonSet>();
                foreach ((PolygonSet area, InfillParameters q) in parts[r])
                {
                    PolygonSet partTop = TopSurfaceExpansion.Enabled(q) && top.Count > 0 ? geo.Inter(top, area) : PolygonSet.Empty;
                    if (partTop.Count > 0)
                    {
                        pieces.Add(TopSurfaceExpansion.Apply(geo, geo.Inter(xy, area), partTop, geo.Inter(bottom, area), q));
                    }
                }

                if (pieces.Count > 0)
                {
                    pieces.Add(top);
                    top = geo.Union(pieces);
                    expanded.Add(top);
                }
            }
            else if (TopSurfaceExpansion.Enabled(p) && top.Count > 0)
            {
                top = TopSurfaceExpansion.Apply(geo, xy, top, bottom, p);
                expanded.Add(top);
            }

            // 底面完全支撑时没有底面桥可作额外桥接层的源（审计 A-06，同 InfillUnit.ExtraBottom）。
            if (hasLower && lower2 is not null && ExtraBridgeLayers.ExternalOn(p) && !p.BottomFullySupported)
            {
                PolygonSet extra = ExtraBridgeLayers.External(geo, xy, top, bottom, ExtraBridgeLayers.BridgeBelow(geo, lower, lower2, p), p);
                if (extra.Count > 0)
                {
                    bottom = geo.Union([bottom, extra]);
                }
            }

            if (internalOut is not null)
            {
                var blocks = new List<InternalBlock>();
                PolygonSet inner = xy.Count > 0 ? geo.Diff(xy, geo.Union([top, bottom])) : PolygonSet.Empty;
                if (parts is not null && r < parts.Count && parts[r].Count > 0 && partConfigs is not null && r < partConfigs.Count && partConfigs[r].Count == parts[r].Count)
                {
                    for (int m = 0; m < parts[r].Count; m++)
                    {
                        (PolygonSet area, InfillParameters q) = parts[r][m];
                        if (q.DensityPercent > 0)
                        {
                            blocks.Add(new InternalBlock(geo.Inter(inner, area), partConfigs[r][m]));
                        }
                    }
                }
                else if (p.DensityPercent > 0)
                {
                    blocks.Add(new InternalBlock(inner, null));
                }

                internalOut.Add(blocks);
            }

            long e = (long)Numerics.Rounding.HalfUp(5 * (Int128)InfillSpacing.LineSpacingNm(p.SolidWidthNm, p.LayerHeightNm), 100);
            tops.Add(geo.OffsetMiter(top, e));
            bottoms.Add(geo.OffsetMiter(bottom, e));
            topsRaw.Add(top);
            bottomsRaw.Add(bottom);
        }

        bool horizontal = forceRaw; // 按区域合层物体倍数 > 1 的区域一律水平壳
        for (int r = 0; r < regions.Count; r++)
        {
            horizontal |= regions[r].P.VerticalShell != VerticalShellMode.All;
            if (parts is not null && r < parts.Count)
            {
                foreach ((PolygonSet _, InfillParameters q) in parts[r])
                {
                    horizontal |= q.VerticalShell != VerticalShellMode.All; // 墙组成员另有取值
                }
            }
        }

        // 未外扩的顶底面只给水平壳用；全是 ensure_all 时不求。
        return (geo.Union(tops), geo.Union(bottoms), geo.Union(expanded),
            horizontal ? geo.Union(topsRaw) : PolygonSet.Empty, horizontal ? geo.Union(bottomsRaw) : PolygonSet.Empty);
    }

    /// <summary>
    /// 界面壳〔照 OrcaSlicer PrintObject.cpp〕：逐打印区域求本层顶 / 底面。
    /// <paramref name="upperSame"/> / <paramref name="lowerSame"/> 非空（表面分类按区域，即开界面壳且不开螺旋）时：顶 = opening(M − (S_{k+1} ⊕ 10 nm), w_ext/10)，
    /// 底 = opening(M − (U_{k−1} ⊕ 10 nm), w_ext/10) ∪ opening((M ∩ U_{k−1}) − (S_{k−1} ⊕ 10 nm), w_ext/10)；为空（螺旋）时照 <see cref="Surfaces"/> 按全部区域之并判。
    /// 没有上 / 下层时整片。顶底重叠归底，再按本区域参数做顶面扩张与外部额外桥接层（只取悬空底面作源），各 ⊕ 0.05·s。
    /// <paramref name="internalOut"/> 按 <paramref name="regionCount"/> 个区域逐区域追加内部块（同 <see cref="Surfaces"/>）。返回逐区域的面与各项之并。
    /// </summary>
    internal static (Dictionary<PrintingRegionId, RegionShellFaces> ByRegion, PolygonSet Top, PolygonSet Bottom, PolygonSet Expanded, PolygonSet TopRaw, PolygonSet BottomRaw) SurfacesByRegion(
        InfillGeometry geo, IReadOnlyList<(int Region, PrintingRegionId Id, PolygonSet Xy, PolygonSet Fill, InfillParameters P, Slicing.RegionConfigRef? Config)> entries, int regionCount,
        PolygonSet upper, bool hasUpper, PolygonSet lower, bool hasLower,
        IReadOnlyDictionary<PrintingRegionId, PolygonSet>? upperSame, IReadOnlyDictionary<PrintingRegionId, PolygonSet>? lowerSame, PolygonSet? lower2, List<IReadOnlyList<InternalBlock>>? internalOut)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(entries);
        PolygonSet upperSafe = hasUpper && upperSame is null ? geo.OffsetMiter(upper, Walls.CounterboreBridging.SafetyNm) : PolygonSet.Empty;
        PolygonSet lowerSafe = hasLower ? geo.OffsetMiter(lower, Walls.CounterboreBridging.SafetyNm) : PolygonSet.Empty;
        var parts = new Dictionary<PrintingRegionId, List<RegionShellFaces>>();
        var tops = new List<PolygonSet>();
        var bottoms = new List<PolygonSet>();
        var topsRaw = new List<PolygonSet>();
        var bottomsRaw = new List<PolygonSet>();
        var expanded = new List<PolygonSet>();
        var blocks = new List<InternalBlock>[regionCount];
        for (int r = 0; r < regionCount; r++)
        {
            blocks[r] = [];
        }

        foreach ((int region, PrintingRegionId id, PolygonSet xy, PolygonSet fill, InfillParameters p, Slicing.RegionConfigRef? config) in entries)
        {
            long d = (long)Numerics.Rounding.HalfUp(p.OuterWallWidthNm, 10);
            PolygonSet top = !hasUpper ? xy
                : upperSame is not null ? Opening(geo, geo.Diff(xy, geo.OffsetMiter(PrintingRegions.Get(upperSame, id), Walls.CounterboreBridging.SafetyNm)), d)
                : Opening(geo, geo.Diff(xy, upperSafe), d);
            PolygonSet voidBottom = hasLower ? Opening(geo, geo.Diff(xy, lowerSafe), d) : xy;
            PolygonSet bottom = voidBottom;
            if (hasLower && lowerSame is not null)
            {
                PolygonSet onOther = Opening(geo, geo.Diff(geo.Inter(xy, lower), geo.OffsetMiter(PrintingRegions.Get(lowerSame, id), Walls.CounterboreBridging.SafetyNm)), d);
                bottom = onOther.Count == 0 ? voidBottom : geo.Union([voidBottom, onOther]);
            }

            if (top.Count > 0 && bottom.Count > 0)
            {
                top = geo.Diff(top, bottom); // 同 Surfaces：薄膜处顶面让给底面
            }

            if (TopSurfaceExpansion.Enabled(p) && top.Count > 0)
            {
                top = TopSurfaceExpansion.Apply(geo, xy, top, bottom, p);
                expanded.Add(top);
            }

            if (hasLower && lower2 is not null && ExtraBridgeLayers.ExternalOn(p) && !p.BottomFullySupported)
            {
                PolygonSet extra = ExtraBridgeLayers.External(geo, xy, top, voidBottom, ExtraBridgeLayers.BridgeBelow(geo, lower, lower2, p), p);
                if (extra.Count > 0)
                {
                    bottom = geo.Union([bottom, extra]);
                }
            }

            if (p.DensityPercent > 0 && xy.Count > 0)
            {
                blocks[region].Add(new InternalBlock(geo.Diff(xy, geo.Union([top, bottom])), config));
            }

            long e = (long)Numerics.Rounding.HalfUp(5 * (Int128)InfillSpacing.LineSpacingNm(p.SolidWidthNm, p.LayerHeightNm), 100);
            var faces = new RegionShellFaces(geo.OffsetMiter(top, e), geo.OffsetMiter(bottom, e), top, bottom, fill, p.SolidWidthNm, p.OuterWallWidthNm);
            if (!parts.TryGetValue(id, out List<RegionShellFaces>? list))
            {
                list = [];
                parts[id] = list;
            }

            list.Add(faces);
            tops.Add(faces.Top);
            bottoms.Add(faces.Bottom);
            topsRaw.Add(top);
            bottomsRaw.Add(bottom);
        }

        if (internalOut is not null)
        {
            foreach (List<InternalBlock> b in blocks)
            {
                internalOut.Add(b);
            }
        }

        var byRegion = new Dictionary<PrintingRegionId, RegionShellFaces>(parts.Count);
        foreach ((PrintingRegionId id, List<RegionShellFaces> list) in parts)
        {
            byRegion[id] = Merge(geo, list);
        }

        return (byRegion, geo.Union(tops), geo.Union(bottoms), geo.Union(expanded), geo.Union(topsRaw), geo.Union(bottomsRaw));
    }

    /// <summary>同一打印区域的几份面（同层不同单元）取并；两种线宽应相同，不同为内部错误。</summary>
    internal static RegionShellFaces Merge(InfillGeometry geo, IReadOnlyList<RegionShellFaces> list)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(list);
        if (list.Count == 1)
        {
            return list[0];
        }

        RegionShellFaces first = list[0];
        foreach (RegionShellFaces f in list)
        {
            if (f.SolidWidthNm != first.SolidWidthNm || f.OuterWallWidthNm != first.OuterWallWidthNm)
            {
                throw new InvalidOperationException("internal error: one printing region with two line widths on a layer (D-FIL-003)");
            }
        }

        return new RegionShellFaces(
            geo.Union([.. list.Select(f => f.Top)]), geo.Union([.. list.Select(f => f.Bottom)]), geo.Union([.. list.Select(f => f.TopRaw)]),
            geo.Union([.. list.Select(f => f.BottomRaw)]), geo.Union([.. list.Select(f => f.Fill)]), first.SolidWidthNm, first.OuterWallWidthNm);
    }

    /// <summary>
    /// 多区域时"整岛只用一个头"的填充区 (U_j ⊕ 0.3p) ⊖ (P + 0.3p)〔照 Lix PrintObject.cpp〕：P 为各区域墙带宽 0.5·(w_ext + s_ext) + (N − 1)·s_in 的最大值，
    /// p 为各区域外墙、内墙线距的最小值；没有墙的区域不计。全部区域都没有墙时为空集。
    /// </summary>
    public static PolygonSet SingleHeadFill(InfillGeometry geo, PolygonSet u, IReadOnlyList<InfillParameters> regions)
        => SingleHeadFill(geo, u, regions, null, 0, false);

    /// <summary>
    /// 同上，另计物体的全部打印区域 <paramref name="all"/>（本层没有截面的区域也计）〔照 Lix PrintObject.cpp：逐 <c>num_printing_regions()</c>，
    /// 空的 LayerRegion 照样以 <c>wall_loops</c> 计墙数，线宽按该区域在本层的流量〕：<paramref name="layerHeightNm"/> 为本层层厚，<paramref name="firstLayer"/> 为打印首层。
    /// </summary>
    public static PolygonSet SingleHeadFill(InfillGeometry geo, PolygonSet u, IReadOnlyList<InfillParameters> regions, IReadOnlyList<WallBand>? all, long layerHeightNm, bool firstLayer)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(regions);
        long band = 0;
        long minSpacing = long.MaxValue;
        void Take(int loops, long outerW, long innerW, long h)
        {
            if (loops <= 0)
            {
                return;
            }

            long sExt = InfillSpacing.LineSpacingNm(outerW, h);
            long sIn = InfillSpacing.LineSpacingNm(innerW, h);
            band = Math.Max(band, (long)Numerics.Rounding.HalfUp((Int128)outerW + sExt, 2) + ((loops - 1) * sIn));
            minSpacing = Math.Min(minSpacing, Math.Min(sExt, sIn));
        }

        foreach (InfillParameters p in regions)
        {
            Take(p.WallLoops, p.OuterWallWidthNm, p.InnerWallWidthNm, p.LayerHeightNm);
        }

        if (all is not null && layerHeightNm > 0)
        {
            foreach (WallBand b in all)
            {
                Take(b.WallLoops, firstLayer ? b.FirstOuterWidthNm : b.OuterWidthNm, firstLayer ? b.FirstInnerWidthNm : b.InnerWidthNm, layerHeightNm);
            }
        }

        if (band <= 0)
        {
            return PolygonSet.Empty;
        }

        long grow = (long)Numerics.Rounding.HalfUp(3 * (Int128)minSpacing, 10);
        return geo.OffsetMiter(geo.OffsetMiter(u, grow), -(band + grow));
    }

    /// <summary>
    /// 本区域本层的稀疏区：<paramref name="internalArea"/> 为 N_k（本区域填充区 − 顶面 − 底面），<paramref name="u"/> 给出 U_j。
    /// 返回 N_k − R_k；无需补实心时为 N_k 本身。
    /// </summary>
    public static PolygonSet Sparse(InfillGeometry geo, VerticalShellWindow window, int k, int layerCount, PolygonSet internalArea, in InfillParameters p, Func<int, PolygonSet> u) =>
        Sparse(geo, window, k, layerCount, internalArea, p, u, out _);

    /// <summary>
    /// 同上，另给出本区域本层的内部实心 <paramref name="solid"/> = N_k ∩ R_k（不需补实心时为空）。原版两者都由整形后的壳直接求得，
    /// 内部实心不由 N_k 减稀疏取余量〔照 Lix PrintObject.cpp discover_vertical_shells：new_internal_solid = intersection_ex(polygonsInternal,
    /// regularized_shell)，new_internal = diff_ex(…, regularized_shell)〕：分界点由壳边与填充区边求交得到，两块共用；取余量时分界点若因取整偏离填充区边，
    /// 余量会沿该边留下纳米宽的折返尖刺。
    /// </summary>
    public static PolygonSet Sparse(InfillGeometry geo, VerticalShellWindow window, int k, int layerCount, PolygonSet internalArea, in InfillParameters p, Func<int, PolygonSet> u,
        out PolygonSet solid)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(u);
        solid = PolygonSet.Empty;
        if (internalArea.Count == 0)
        {
            return internalArea;
        }

        VerticalShellLayer self = window.At(k);
        PolygonSet holes = self.Holes;
        var shells = new List<PolygonSet>();
        void CombineHoles(PolygonSet other) => holes = holes.Count == 0 || other.Count == 0 ? PolygonSet.Empty : geo.Inter(holes, other);
        long sExt = InfillSpacing.LineSpacingNm(p.OuterWallWidthNm, p.LayerHeightNm);

        // 上方 i = k + 1 … k + J 投影顶面（J = max(n_top − 1, 厚度条件的层数)），下方同理；一层也投影不到而另一侧仍有层时取锚固区。
        if (p.TopShellLayers > 0)
        {
            int i = k + 1;
            bool any = false;
            for (; i < layerCount && window.Has(i) && (i < k + p.TopShellLayers || window.At(i).TopNm - self.TopNm < p.TopShellThicknessNm - EpsilonNm); i++)
            {
                any = true;
                CombineHoles(window.At(i).Holes);
                shells.Add(window.At(i).Top);
            }

            if (!any && i < layerCount)
            {
                shells.Add(geo.Inter(geo.OffsetMiter(self.Top, sExt), u(i)));
            }
        }

        if (p.BottomShellLayers > 0)
        {
            int i = k - 1;
            bool any = false;
            for (; i >= 0 && window.Has(i) && (i > k - p.BottomShellLayers || self.BottomNm - window.At(i).BottomNm < p.BottomShellThicknessNm - EpsilonNm); i--)
            {
                any = true;
                CombineHoles(window.At(i).Holes);
                shells.Add(window.At(i).Bottom);
            }

            if (!any && i >= 0)
            {
                shells.Add(geo.Inter(geo.OffsetMiter(self.Bottom, sExt), u(i)));
            }
        }

        // Sh = (投影 ∩ N_k) ∪ (N_k − H_k)。N_k 中没有先已存在的内部实心。
        PolygonSet shell = geo.Union([geo.Inter(geo.Union(shells), internalArea), geo.Diff(internalArea, holes)]);
        if (shell.Count == 0)
        {
            return internalArea;
        }

        // 方角整形，m = 1.05·s，r₁ = 0.325m，r₂ = 0.6m，末了内缩 r₂ − 0.2m。
        long s = InfillSpacing.LineSpacingNm(p.SolidWidthNm, p.LayerHeightNm);
        long m = (long)Numerics.Rounding.HalfUp(105 * (Int128)s, 100);
        long r1 = (long)Numerics.Rounding.HalfUp(325 * (Int128)m, 1000);
        long r2 = (long)Numerics.Rounding.HalfUp(6 * (Int128)m, 10);
        long tiny = (long)Numerics.Rounding.HalfUp(2 * (Int128)m, 10);
        PolygonSet regular = geo.OffsetSquare(geo.OffsetSquare(geo.OffsetSquare(shell, -r1), r1 + r2), -(r2 - tiny));

        // 删小块。面积 < 1.5 mm·m，或 < 8 mm·m 且整块在 U_{k−1} ∩ U_{k+1} 内；且 ⊕ m 后没有完整盖住 N_k（闭运算 100 nm）的某个环。
        PolygonSet objectVolume = k > 0 && k + 1 < layerCount ? geo.Inter(u(k - 1), u(k + 1)) : PolygonSet.Empty;
        PolygonSet internalVolume = geo.OffsetMiter(geo.OffsetMiter(internalArea, EpsilonNm), -EpsilonNm);
        int internalRings = Rings(internalVolume);
        var kept = new List<PolygonSet>(regular.Count);
        for (int q = 0; q < regular.Count; q++)
        {
            PolygonSet block = InfillGeometry.Island(regular, q);
            Int128 a2 = Exact.Area2(block);
            bool small = a2 < 3_000_000 * (Int128)m || (a2 < 16_000_000 * (Int128)m && geo.Diff(block, objectVolume).Count == 0);
            if (small && Rings(geo.Diff(internalVolume, geo.OffsetMiter(block, m))) >= internalRings)
            {
                continue;
            }

            kept.Add(block);
        }

        if (kept.Count == 0)
        {
            return internalArea;
        }

        // 稀疏 = N_k − R_k，内部实心 = N_k ∩ R_k。
        PolygonSet shellArea = geo.Union(kept);
        solid = geo.Inter(internalArea, shellArea);
        return geo.Diff(internalArea, shellArea);
    }

    /// <summary>
    /// 水平壳下本区域本层的稀疏区（<c>ensure_vertical_shell_thickness</c> ≠ <c>ensure_all</c>）〔照 Lix PrintObject.cpp discover_horizontal_shells〕：
    /// 上方每层的顶面（未外扩，含顶面扩展）向下投影、下方每层的底面向上投影，逐层与邻层内部区求交得 S；S 为空时 <c>none</c>、<c>ensure_critical_only</c> 或稀疏密度 0 即停，否则跳过该层继续；
    /// 窄条门槛 f·w_ext（密度 0 取 f = 1，<c>none</c> 0.5，<c>ensure_critical_only</c> 0.2，<c>ensure_moderate</c> 不裁）裁去 S 中开运算去掉的部分，余下作为向下一层投影的源；
    /// 到达本层时再按补宽门槛 c·s_w（<c>none</c> c = 1，其余 3；s_w 为实心线宽）把开运算去掉的部分外扩后裁回本层内部区并入。各源投影到本层的 S 之并为补实心区 R_k，返回 N_k − R_k。
    /// 投影层数照原版：第 t 个邻层（t 从 0 起）在 t + 1 &lt; 层数或 z 差 &lt; 壳厚 − 100 nm 时投影。
    /// 原版逐层改写邻层表面、按源层次序串行（底面源在前、顶面源在后，各按源层号升序）。本层照原版逐源改写：内部实心 S ← S ∪ 新增，内部 I ← I − (S ⊕ 10 nm)（带安全偏置）；
    /// 源到本层的求交与补宽都对当前的 I ∪ S。相邻源之间安全偏置留下的 10 nm 缝因此不合，坡面上各层的条带各成一块（窄条各自判窄区）。途经的中间层不改写（只近似等价）。
    /// 已知差异：底面不分 bottom / bottom_bridge 两类分别投影；多区域时邻层顶底面与填充区取同层各单元之并。返回 I（稀疏），<paramref name="solid"/> 为 S。
    /// </summary>
    public static PolygonSet Horizontal(InfillGeometry geo, VerticalShellWindow window, int k, int layerCount, PolygonSet internalArea, in InfillParameters p, out PolygonSet solid)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(window);
        solid = PolygonSet.Empty;
        if (internalArea.Count == 0)
        {
            return internalArea;
        }

        VerticalShellLayer self = window.At(k);
        InfillParameters q = p; // 局部函数不能捕获 in 参数
        PolygonSet inner = internalArea, shell = PolygonSet.Empty; // 本层逐源改写的 I 与 S

        // 邻层 n 的内部区（层数为 0 的面原版改作内部，不扣）。
        PolygonSet Internal(int n)
        {
            if (n == k)
            {
                return shell.Count == 0 ? inner : geo.Union([inner, shell]);
            }

            VerticalShellLayer l = window.At(n);
            PolygonSet surfaces = geo.Union([q.TopShellLayers > 0 ? l.TopRaw : PolygonSet.Empty, q.BottomShellLayers > 0 ? l.BottomRaw : PolygonSet.Empty]);
            return geo.Diff(l.Fill, surfaces);
        }

        PolygonSet? Project(PolygonSet solid, int from, int step)
        {
            long solidWidth = window.At(from).SolidWidthNm > 0 ? window.At(from).SolidWidthNm : q.SolidWidthNm;
            PolygonSet s = solid;
            for (int n = from + step; ; n += step)
            {
                PolygonSet within = Internal(n);
                // intersection(solid, internal, ApplySafetyOffset::Yes)：内部区先 miter 外扩 10 nm，本层前一源留下的缝在这里合上（补宽的求交不带，缝留着）。
                PolygonSet nis = geo.Inter(s, geo.OffsetMiter(within, Walls.CounterboreBridging.SafetyNm));
                if (nis.Count == 0)
                {
                    if (q.DensityPercent == 0 || q.VerticalShell is VerticalShellMode.None or VerticalShellMode.CriticalOnly)
                    {
                        return null;
                    }

                    if (n == k)
                    {
                        return null;
                    }

                    continue;
                }

                double factor = q.DensityPercent == 0 ? 1.0 : q.VerticalShell switch
                {
                    VerticalShellMode.None => 0.5,
                    VerticalShellMode.CriticalOnly => 0.2,
                    _ => 0.0,
                };
                if (factor > 0)
                {
                    long outer = window.At(n).OuterWallWidthNm > 0 ? window.At(n).OuterWallWidthNm : q.OuterWallWidthNm; // 原版取邻层的外墙线宽
                    long margin = (long)(outer * factor); // 原版 float 截断
                    PolygonSet narrow = geo.Diff(nis, Opening5(geo, nis, margin));
                    if (narrow.Count > 0)
                    {
                        nis = geo.Diff(nis, narrow);
                        s = nis;
                    }
                }

                if (n == k)
                {
                    long margin = (q.VerticalShell == VerticalShellMode.None ? 1 : 3) * solidWidth;
                    PolygonSet narrow = geo.Diff(nis, Opening5(geo, nis, margin));
                    if (narrow.Count > 0)
                    {
                        nis = geo.Union([nis, geo.Inter(geo.OffsetMiter(narrow, margin), within)]);
                    }

                    return nis;
                }
            }
        }

        // 源的次序照原版（外层按源层号升序，下方的底面源都在上方的顶面源之前）；投影条件随距离单调，先收齐再按序处理。
        var sources = new List<(PolygonSet Solid, int From, int Step)>();
        if (p.BottomShellLayers > 0)
        {
            for (int i = k - 1; i >= 0 && window.Has(i)
                && (k - i < p.BottomShellLayers || self.BottomNm - window.At(i).BottomNm < p.BottomShellThicknessNm - EpsilonNm); i--)
            {
                if (window.At(i).BottomRaw.Count > 0)
                {
                    sources.Add((window.At(i).BottomRaw, i, +1));
                }
            }

            sources.Reverse();
        }

        // 上方各层的顶面向下投影：源层 i 到本层的距离 t = i − 1 − k 满足投影条件即可达（条件随 t 单调）。
        if (p.TopShellLayers > 0)
        {
            for (int i = k + 1; i < layerCount && window.Has(i)
                && (i - k < p.TopShellLayers || window.At(i).TopNm - self.TopNm < p.TopShellThicknessNm - EpsilonNm); i++)
            {
                if (window.At(i).TopRaw.Count > 0)
                {
                    sources.Add((window.At(i).TopRaw, i, -1));
                }
            }
        }

        foreach ((PolygonSet src, int from, int step) in sources)
        {
            if (Project(src, from, step) is { Count: > 0 } r)
            {
                shell = shell.Count == 0 ? r : geo.Union([shell, r]);
                inner = geo.Diff(inner, geo.OffsetMiter(shell, Walls.CounterboreBridging.SafetyNm));
            }
        }

        solid = shell;
        return inner;
    }

    private static PolygonSet Opening5(InfillGeometry geo, PolygonSet a, long d) =>
        d <= 0 ? a : geo.OffsetMiter(geo.OffsetMiter(a, -d, 5.0), d + 10, 5.0);

    private static PolygonSet Opening(InfillGeometry geo, PolygonSet a, long d) => d <= 0 ? a : geo.OffsetMiter(geo.OffsetMiter(a, -d), d);

    private static int Rings(PolygonSet s)
    {
        int n = 0;
        for (int i = 0; i < s.Count; i++)
        {
            n += 1 + s[i].HoleCount;
        }

        return n;
    }
}
