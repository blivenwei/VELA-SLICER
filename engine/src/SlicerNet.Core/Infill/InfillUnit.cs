using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Infill;

/// <summary>P6 的跨层窗口：本实例全部组在层 j 的 P4 区域（同 <c>TopNm</c> 的槽位）。
/// j &lt; 0 或 j ≥ L 时为空（U_j = ∅）；窗口内未提供的层拒绝读取。</summary>
public sealed class InfillWindow
{
    private readonly LayerRegion[][] _layers;

    /// <param name="layerCount">本单元所属组的层数 L_r。</param>
    /// <param name="firstLayer"><paramref name="layers"/>[0] 对应的层序号。</param>
    /// <param name="layers">逐层的本实例全部区域（全部组、全部耗材）。</param>
    public InfillWindow(int layerCount, int firstLayer, IReadOnlyList<IReadOnlyList<LayerRegion>> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentOutOfRangeException.ThrowIfNegative(layerCount);
        LayerCount = layerCount;
        FirstLayer = firstLayer;
        _layers = new LayerRegion[layers.Count][];
        for (int i = 0; i < _layers.Length; i++)
        {
            LayerRegion[] arr = [.. layers[i]];
            StableSort.Sort(arr, Comparer<LayerRegion>.Create(static (a, b) =>
            {
                int c = a.Descriptor.Group.CompareTo(b.Descriptor.Group);
                if (c != 0)
                {
                    return c;
                }

                c = a.Descriptor.Parts[0].CompareTo(b.Descriptor.Parts[0]);
                return c != 0 ? c : a.Descriptor.Filament.CompareTo(b.Descriptor.Filament);
            }));
            _layers[i] = arr;
        }
    }

    public int LayerCount { get; }

    public int FirstLayer { get; }

    /// <summary>按区域合层物体的单元：上 / 下邻层按物体细层取 <c>lslices</c>，不按本区域组的层号。没有时为 null（按层号）。</summary>
    public FineNeighbours? Fine { get; init; }

    /// <summary>窗口各层的原版 <c>lslices</c>（<see cref="SlicerNet.Core.Slicing.LayerSlices"/> 共用表，与 <c>_layers</c> 对齐）；为 null 或某层为 null 时该层按
    /// <see cref="RegionsAt"/> 的 R^xy 之并（测试图）。
    /// 顶 / 底判定的邻层、竖直壳、熨烫取它〔照 Lix PrintObject.cpp、Fill.cpp〕。</summary>
    public IReadOnlyList<PolygonSet?>? Lslices { get; init; }

    internal PolygonSet? SharedLslices(int j) =>
        Lslices is { } ls && j - FirstLayer >= 0 && j - FirstLayer < ls.Count && j >= 0 && j < LayerCount ? ls[j - FirstLayer] : null;

    /// <summary>本单元（层 <paramref name="k"/>）有上一层。</summary>
    internal bool HasUpper(int k) => Fine is { } f ? f.Upper is not null : k + 1 < LayerCount;

    /// <summary>本单元有下一层。</summary>
    internal bool HasLower(int k) => Fine is { } f ? f.Lower is not null : k > 0;

    /// <summary>本单元的下一层之下还有一层。</summary>
    internal bool HasLower2(int k) => Fine is { } f ? f.Lower2 is not null : k > 1;

    public int LastLayer => FirstLayer + _layers.Length - 1;

    public IReadOnlyList<LayerRegion> RegionsAt(int j)
    {
        if (j < 0 || j >= LayerCount)
        {
            return [];
        }

        int idx = j - FirstLayer;
        if (idx < 0 || idx >= _layers.Length)
        {
            throw new InvalidOperationException("P6 read outside its declared layer window: layer " + j.ToString(CultureInfo.InvariantCulture));
        }

        return _layers[idx];
    }

    /// <summary>W(i) = [i − 1 − n_bot, i + n_top]；n_bot ≥ 1 时至少含 i + 1（小裂缝例外按几何顶面求）。</summary>
    public static (int First, int Last) Range(int layer, int topShells, int bottomShells, int layerCount) =>
        (Math.Max(0, layer - 1 - bottomShells), Math.Min(layerCount - 1, layer + Math.Max(topShells, bottomShells > 0 ? 1 : 0)));
}

/// <summary>按区域合层物体一个单元的细层邻层〔照 Lix PrintObject.cpp detect_surfaces_type：
/// 上层 = 物体细层 idx + 1 的 <c>lslices</c>（合层不改它）；下层 = 细层 idx − 1 的 <c>lslices</c>，段长 c &gt; 1 时另减整段之下的细层 idx − c，
/// 即下层取两者之交；process_external_surfaces 的下层同为整段之下〕。null = 没有该层（物体首 / 末细层）。
/// <paramref name="Lower2"/> 为下层之下的细层（外部额外桥接层用）。</summary>
public sealed record FineNeighbours(int OwnLayer, PolygonSet? Upper, PolygonSet? Lower, PolygonSet? Lower2)
{
    /// <summary>本单元填补邻区域段下空腔的面积（原版 <c>m_void_fill</c>）：按内部实心出，不出稀疏〔照 Lix PrintObject.cpp〕。</summary>
    public PolygonSet VoidFill { get; init; } = PolygonSet.Empty;
}

/// <summary>P5 → P6 的岛适配（按岛 <see cref="IslandWalls"/>）。</summary>
public static class InfillIslands
{
    /// <summary>按岛取 F_{N_eff} 与 w_{N_eff}；岛数与编号须与区域一一对应，否则为内部错误。</summary>
    public static IReadOnlyList<(int Island, PolygonSet InnerBoundary, long InnerWidthNm)> FromRegionWalls(LayerRegion region, RegionWalls walls)
    {
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(walls);
        var result = new List<(int, PolygonSet, long)>(walls.Islands.Length);
        foreach (IslandWalls w in walls.Islands)
        {
            result.Add((w.Island, w.InnerBoundary, w.InnerWidthNm));
        }

        CheckCorrespondence(region, result);
        return result;
    }

    /// <summary>岛数 = 区域的多边形数，且第 q 项的岛编号为 q。</summary>
    internal static void CheckCorrespondence(LayerRegion region, IReadOnlyList<(int Island, PolygonSet InnerBoundary, long InnerWidthNm)> islands)
    {
        bool ok = islands.Count == region.Compensated.Count;
        for (int q = 0; ok && q < islands.Count; q++)
        {
            ok = islands[q].Island == q && islands[q].InnerBoundary is not null;
        }

        if (!ok)
        {
            throw new PipelineFailureException("P5 islands do not correspond 1:1 to the region's islands (R-0037 F-3)");
        }
    }
}

/// <summary>一个 P6 工作单元的全部输入（纯函数入口）。</summary>
public sealed class InfillUnitInput
{
    public InfillUnitInput(
        SliceUnitResult own,
        IReadOnlyList<IReadOnlyList<(int Island, PolygonSet InnerBoundary, long InnerWidthNm)>> islands,
        InfillWindow window,
        ObjectTable objects,
        IReadOnlyList<InfillParameters> parameters)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(islands);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(parameters);
        if (islands.Count != own.Regions.Length || parameters.Count != own.Regions.Length)
        {
            throw new ArgumentException("islands and parameters must align with the unit's regions");
        }

        Own = own;
        Islands = islands;
        Window = window;
        Objects = objects;
        Parameters = parameters;
    }

    public SliceUnitResult Own { get; }

    public IReadOnlyList<IReadOnlyList<(int Island, PolygonSet InnerBoundary, long InnerWidthNm)>> Islands { get; }

    public InfillWindow Window { get; }

    public ObjectTable Objects { get; }

    public IReadOnlyList<InfillParameters> Parameters { get; }

    /// <summary>按区域的外墙线宽 w（nm；P5 第 1 圈墙环的线宽），用于碎片判定 R ⊖ 0.1w。
    /// 区域没有外墙环、或直接构造的输入未给出时按 0：不当作碎片（偏严，照记 OVERHANG）。</summary>
    public IReadOnlyList<long> OuterWallWidths { get; init; } = [];

    /// <summary>墙组成员的填充参数：第 r 项与 <c>Own.Regions[r].FillParts</c> 逐项对应；区域没有成员时为空表。
    /// 整体为空（直接构造的输入、无修饰体）时各区域按自己的参数出填充。</summary>
    public IReadOnlyList<IReadOnlyList<InfillParameters>> FillPartParameters { get; init; } = [];

    /// <summary>按区域、按岛的墙圈数 N（P5 <see cref="IslandWalls.EffectiveLoops"/>；与 <see cref="Islands"/>[r] 逐项对应），用于填充区的墙内缘与墙带保护。
    /// 整体为空或缺项（直接构造的输入）时按 w_N 推断：等于外墙线宽为 1，否则为 2。</summary>
    public IReadOnlyList<IReadOnlyList<int>> IslandLoops { get; init; } = [];

    internal int LoopsOf(int r, int index, long innerWidthNm) =>
        r < IslandLoops.Count && index < IslandLoops[r].Count ? IslandLoops[r][index]
        : innerWidthNm == Parameters[r].OuterWallWidthNm ? 1 : 2;

    /// <summary>竖直壳窗口：与 <see cref="Window"/> 同一层段的邻层填充区与投影顶底面，由阶段体按各层 P5 结果求出。
    /// 为 null（直接构造的输入，没有邻层 P5）时稀疏区按 ⋂U 口径，只供测试装配。</summary>
    public VerticalShellWindow? Shells { get; init; }

    /// <summary>各区域的墙间间隙填充线（P5）；P6 按 Gap infill 角色接在该区域填充路径之后（原版 thin_fills 并入 fills 末尾）。</summary>
    public IReadOnlyList<IReadOnlyList<Walls.WallGapFill>> WallGapFill { get; init; } = [];

    /// <summary>沉孔桥直接交填充的区域（P5 <see cref="IslandWalls.CounterboreFill"/>）：第 r 项按岛给出（与 <see cref="Islands"/>[r] 逐项对应）；
    /// 整体为空或某区域为空表时没有。</summary>
    public IReadOnlyList<IReadOnlyList<PolygonSet>> CounterboreFill { get; init; } = [];

    internal PolygonSet? CounterboreFillOf(int r, int q) =>
        r < CounterboreFill.Count && q >= 0 && q < CounterboreFill[r].Count && CounterboreFill[r][q].Count > 0 ? CounterboreFill[r][q] : null;

    /// <summary>顶面单墙拆分的顶面填充区（P5 <see cref="IslandWalls.TopFill"/>）：第 r 项按岛给出（与 <see cref="Islands"/>[r] 逐项对应）；整体为空时没有。</summary>
    public IReadOnlyList<IReadOnlyList<PolygonSet>> TopFill { get; init; } = [];

    public IReadOnlyList<IReadOnlyList<PolygonSet>> TopFillCut { get; init; } = [];

    /// <summary>顶面填充替代内墙的回收带（P5 <see cref="IslandWalls.Reclaimed"/>）：与 <see cref="TopFill"/> 同样按区域、按岛；整体为空时没有。</summary>
    public IReadOnlyList<IReadOnlyList<PolygonSet>> Reclaimed { get; init; } = [];

    /// <summary>变线宽墙的填充区与无重叠填充区（P5 <see cref="IslandWalls.ArachneFill"/>）：按区域、按岛；classic 墙的区域为空表。</summary>
    public IReadOnlyList<IReadOnlyList<(PolygonSet Fill, PolygonSet NoOverlap)>> ArachneFill { get; init; } = [];

    internal (PolygonSet Fill, PolygonSet NoOverlap)? ArachneFillOf(int r, int q) =>
        r < ArachneFill.Count && q >= 0 && q < ArachneFill[r].Count ? ArachneFill[r][q] : null;

    internal PolygonSet? ReclaimedOf(int r, int q) =>
        r < Reclaimed.Count && q >= 0 && q < Reclaimed[r].Count && Reclaimed[r][q].Count > 0 ? Reclaimed[r][q] : null;

    internal PolygonSet? TopFillOf(int r, int q) =>
        r < TopFill.Count && q >= 0 && q < TopFill[r].Count && TopFill[r][q].Count > 0 ? TopFill[r][q] : null;

    internal PolygonSet? TopFillCutOf(int r, int q) =>
        r < TopFillCut.Count && q >= 0 && q < TopFillCut[r].Count && TopFillCut[r][q].Count > 0 ? TopFillCut[r][q] : null;

    /// <summary>区域 <paramref name="r"/> 的沉孔桥填充之并（没有时为空集）。</summary>
    internal PolygonSet CounterboreFillUnion(InfillGeometry geo, int r) => r < CounterboreFill.Count ? geo.Union(CounterboreFill[r]) : PolygonSet.Empty;

    /// <summary>区域 <paramref name="r"/> 的按岛墙内边界（含沉孔桥填充）。</summary>
    internal List<IslandBoundary> Boundaries(int r)
    {
        var list = new List<IslandBoundary>(Islands[r].Count);
        for (int i = 0; i < Islands[r].Count; i++)
        {
            (int island, PolygonSet inner, long width) = Islands[r][i];
            (PolygonSet Fill, PolygonSet NoOverlap)? arachne = ArachneFillOf(r, island);
            list.Add(new IslandBoundary(island, inner, width, CounterboreFillOf(r, island))
            {
                Loops = LoopsOf(r, i, width),
                Top = TopFillOf(r, island),
                TopCut = TopFillCutOf(r, island),
                Reclaimed = ReclaimedOf(r, island),
                Fill = arachne?.Fill,
                NoOverlap = arachne?.NoOverlap,
            });
        }

        return list;
    }

    /// <summary>同一输入，换上竖直壳窗口。</summary>
    internal InfillUnitInput WithShells(VerticalShellWindow? shells, IReadOnlyList<IReadOnlyList<InfillParameters>>? partParameters = null) =>
        new(Own, Islands, Window, Objects, Parameters)
        {
            OuterWallWidths = OuterWallWidths,
            FillPartParameters = partParameters ?? FillPartParameters,
            IslandLoops = IslandLoops,
            WallGapFill = WallGapFill,
            CounterboreFill = CounterboreFill,
            TopFill = TopFill,
            TopFillCut = TopFillCut,
            Reclaimed = Reclaimed,
            ArachneFill = ArachneFill,
            Shells = shells,
            FillAreaMemo = FillAreaMemo,
        };

    /// <summary>各区域填充区的备忘（P6 第 0 段 <see cref="InfillUnit.UnitFillArea"/> 记下，第一段 Prepare 沿用）：<see cref="WithShells"/> 带过去；
    /// 只在求它所用的各字段为同一实例时取用（填充区是这些字段的纯函数）。</summary>
    internal FillAreaMemo FillAreaMemo { get; init; } = new();

    internal bool SameFillSource(InfillUnitInput other) =>
        ReferenceEquals(Own, other.Own) && ReferenceEquals(Islands, other.Islands) && ReferenceEquals(Parameters, other.Parameters)
        && ReferenceEquals(IslandLoops, other.IslandLoops) && ReferenceEquals(CounterboreFill, other.CounterboreFill) && ReferenceEquals(TopFill, other.TopFill)
        && ReferenceEquals(TopFillCut, other.TopFillCut) && ReferenceEquals(Reclaimed, other.Reclaimed) && ReferenceEquals(ArachneFill, other.ArachneFill);

    /// <summary>由本单元 P5 结果经岛适配构造。</summary>
    public static InfillUnitInput FromWalls(SliceUnitResult own, WallUnitResult walls, InfillWindow window, ObjectTable objects, IReadOnlyList<InfillParameters> parameters)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(walls);
        if (walls.Regions.Length != own.Regions.Length)
        {
            throw new PipelineFailureException("P5 regions do not correspond to P4 regions");
        }

        var islands = new List<IReadOnlyList<(int, PolygonSet, long)>>();
        var outer = new long[own.Regions.Length];
        var counterbore = new List<IReadOnlyList<PolygonSet>>(own.Regions.Length);
        bool anyCounterbore = false;
        var topFill = new List<IReadOnlyList<PolygonSet>>(own.Regions.Length);
        var topCut = new List<IReadOnlyList<PolygonSet>>(own.Regions.Length);
        bool anyTop = false;
        var reclaimed = new List<IReadOnlyList<PolygonSet>>(own.Regions.Length);
        bool anyReclaimed = false;
        var arachneFill = new List<IReadOnlyList<(PolygonSet, PolygonSet)>>(own.Regions.Length);
        bool anyArachne = false;
        var gaps = new IReadOnlyList<Walls.WallGapFill>[own.Regions.Length];
        var loops = new IReadOnlyList<int>[own.Regions.Length];
        for (int i = 0; i < own.Regions.Length; i++)
        {
            islands.Add(InfillIslands.FromRegionWalls(own.Regions[i], walls.Regions[i]));
            gaps[i] = walls.Regions[i].GapFill;
            var cb = new List<PolygonSet>(walls.Regions[i].Islands.Length);
            var tf = new List<PolygonSet>(walls.Regions[i].Islands.Length);
            var tc = new List<PolygonSet>(walls.Regions[i].Islands.Length);
            var rc = new List<PolygonSet>(walls.Regions[i].Islands.Length);
            var n = new List<int>(walls.Regions[i].Islands.Length);
            foreach (IslandWalls w in walls.Regions[i].Islands)
            {
                n.Add(w.EffectiveLoops);
                cb.Add(w.CounterboreFill);
                anyCounterbore |= w.CounterboreFill.Count > 0;
                tf.Add(w.TopFill);
                tc.Add(w.TopFillCut);
                anyTop |= w.TopFill.Count > 0;
                rc.Add(w.Reclaimed);
                anyReclaimed |= w.Reclaimed.Count > 0;
            }

            reclaimed.Add(rc);
            var af = new List<(PolygonSet, PolygonSet)>();
            if (walls.Regions[i].ArachneOrder is not null)
            {
                anyArachne = true;
                foreach (IslandWalls w in walls.Regions[i].Islands)
                {
                    af.Add((w.ArachneFill ?? PolygonSet.Empty, w.ArachneNoOverlap ?? PolygonSet.Empty));
                }
            }

            arachneFill.Add(af);

            counterbore.Add(cb);
            topFill.Add(tf);
            topCut.Add(tc);
            loops[i] = n;
            foreach (WallLoop l in walls.Regions[i].Loops)
            {
                if (l.WallIndex == 1)
                {
                    outer[i] = l.WidthNm;
                    break;
                }
            }
        }

        return new InfillUnitInput(own, islands, window, objects, parameters) { OuterWallWidths = outer, CounterboreFill = anyCounterbore ? counterbore : [], TopFill = anyTop ? topFill : [], TopFillCut = anyTop ? topCut : [], Reclaimed = anyReclaimed ? reclaimed : [], ArachneFill = anyArachne ? arachneFill : [], WallGapFill = gaps, IslandLoops = loops };
    }
}

/// <summary>一个区域（墙组按成员，<paramref name="Part"/> 为成员号，非墙组为 −1）写回内部桥之后的稀疏面；未开合并时为空。</summary>
internal readonly record struct SparseEntry(int Region, int Part, RegionConfigRef Config, ToolId Tool, InfillParameters Parameters, PolygonSet Sparse)
{
    /// <summary>按用途合并的倍数（区域描述带来）；null 为不按用途合并，此时 <see cref="Top"/>、<see cref="Solid"/> 为空。</summary>
    public SurfaceCombine? Combine { get; init; }

    /// <summary>写回内部桥之后的顶面（裁法同 <see cref="Sparse"/>）。</summary>
    public PolygonSet Top { get; init; } = PolygonSet.Empty;

    /// <summary>写回内部桥之后的内部实心（裁法同 <see cref="Sparse"/>）。</summary>
    public PolygonSet Solid { get; init; } = PolygonSet.Empty;

    /// <summary>按打印区域合并时与 <see cref="Config"/> 一起作键的区域身份：没有混色配置的区域为头号，
    /// 用途耗材含虚拟号的区域为 −1 − 解析前的耗材号——原版 combine_infill / combine_internal_solid_infill / combine_top_surfaces 逐打印区域做，
    /// 打印区域按配置的耗材号分，混色号按层解析成哪个头都不并入同头的普通区域〔照 Lix PrintObject.cpp〕。</summary>
    public int CombineKey { get; init; }

    /// <summary>见 <see cref="CombineKey"/>。</summary>
    internal static int KeyOf(RegionDescriptor d, bool configured, ToolId tool) => configured ? -1 - d.IdentityFilament.Value : tool.Value;
}

/// <summary>多层合并写回〔照 Lix PrintObject.cpp〕：<paramref name="Cut"/> 为合并区外扩间隙带，各层稀疏减去它；组顶层另有合并面 <paramref name="Combined"/>，按 <paramref
/// name="HeightNm"/> 出线。
/// 组内其余层的"稀疏 ∩ 间隙带"即原版的 stInternalVoid（<see cref="IsTop"/> 为假）。</summary>
internal sealed record CombineWriteback(PolygonSet Cut, PolygonSet Combined, long HeightNm, int Layers)
{
    /// <summary>本层是合并组的顶层。</summary>
    public bool IsTop { get; init; }

    /// <summary>有固定分组的稀疏合并（<see cref="Cut"/>、<see cref="Combined"/> 有效）；只有按用途合并时为假。</summary>
    public bool Grid { get; init; } = true;

    /// <summary>按用途合并后剩下的顶面 / 内部实心 / 稀疏；null 为不变。</summary>
    public PolygonSet? Top { get; init; }

    /// <inheritdoc cref="Top"/>
    public PolygonSet? Solid { get; init; }

    /// <inheritdoc cref="Top"/>
    public PolygonSet? SparseLeft { get; init; }

    /// <summary>按用途合并的厚面（只在组顶层）。</summary>
    public IReadOnlyList<CombinedPiece> Pieces { get; init; } = [];

    public bool Void { get; init; }
}

/// <summary>各区域填充区与按边界的岛填充区（<see cref="InfillUnitInput.FillAreaMemo"/>）；写一次（第 0 段），之后只读。</summary>
internal sealed class FillAreaMemo
{
    private volatile Entry? _entry;

    internal Entry? Value => _entry;

    internal void Set(Entry entry) => _entry = entry;

    internal sealed record Entry(InfillUnitInput Source, PolygonSet[] FillAreas, PolygonSet?[][] IslandFills);
}

/// <summary>P6 第一段的结果：输入、层号、主划分、判定分析、各区域填充区与外部桥接后的划分。</summary>
internal sealed record InfillPrepared(
    InfillUnitInput Input,
    int Layer,
    int NTop,
    int NBot,
    InfillUnit.RegionAnalysis[] Analyses,
    PolygonSet[] FillAreas,
    RolePartition[] RegionRoles)
{
    /// <summary>主划分（外部桥接之前）；墙组成员层数与主划分相同时复用。</summary>
    public RolePartition BaseRoles { get; init; } = new(PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty);

    /// <summary>按区域、按 <see cref="InfillUnitInput.Boundaries"/> 下标：区域参数下各岛的填充区（<see cref="InfillGenerator.ComputeFillArea"/>；不出填充的岛为 null），第三段出线沿用。</summary>
    public PolygonSet?[][] IslandFills { get; init; } = [];

    /// <summary>牺牲层越出本层截面的部分；墙组成员按自己的层数重新划分时同样并入。</summary>
    public PolygonSet Beyond { get; init; } = PolygonSet.Empty;

    /// <summary>按区域：沉孔桥填充越出区域截面的部分，归墙组第一个成员。</summary>
    public PolygonSet[] CounterboreOutside { get; init; } = [];

    /// <summary>区域 <paramref name="r"/> 越出截面的沉孔桥填充（没有时为空集）。</summary>
    public PolygonSet OutsideOf(int r) => r < CounterboreOutside.Length ? CounterboreOutside[r] : PolygonSet.Empty;
}

/// <summary>P6 单元计算。纯函数：结果只取决于输入。</summary>
public static class InfillUnit
{
    public const int StageId = 60;

    /// <summary>τ（与墙的悬垂容差相同）。</summary>
    public const long OverhangToleranceNm = 100;

    public static InfillUnitResult Run(InfillUnitInput input, GeoWorkspace? workspace, CancellationToken ct) => Run(input, workspace, judgeDynamic: true, ct);

    /// <summary>同上；<paramref name="judgeDynamic"/> 为 false 时不判动态兜底项（只供测试装配，见
    /// <c>M4StageBodies.WithoutInterimDynamicFallbacks</c>）。不含跨层的内部桥（由阶段体三段执行）。</summary>
    internal static InfillUnitResult Run(InfillUnitInput input, GeoWorkspace? workspace, bool judgeDynamic, CancellationToken ct) =>
        Prepare(input, workspace, ct) is { } prep ? Finish(prep, null, workspace, judgeDynamic, ct) : new InfillUnitResult([]);

    /// <summary>第一段：运行期检查、角色划分、判定分析与各区域的外部桥接。区域为空时返回 null。</summary>
    internal static InfillPrepared? Prepare(InfillUnitInput input, GeoWorkspace? workspace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ReadOnlySpan<LayerRegion> regions = input.Own.Regions;
        if (regions.Length == 0)
        {
            return null;
        }

        var geo = new InfillGeometry(workspace, ct);
        InfillParameters p0 = input.Parameters[0];
        for (int r = 0; r < regions.Length; r++)
        {
            InfillIslands.CheckCorrespondence(regions[r], input.Islands[r]);
            RuntimeChecks(input.Parameters[r], input.Boundaries(r), regions[r]);
        }

        int k = regions[0].Descriptor.Layer.Index;
        int nTop = p0.TopShells;
        int nBot = p0.BottomShells;
        var shell = new Shell(geo, input.Window, nTop, nBot);
        (PolygonSet[] fillAreas, PolygonSet?[][] islandFills) = RegionFillAreas(geo, input);
        var shellRegions = new (PolygonSet Fill, InfillParameters P)[regions.Length];
        for (int r = 0; r < regions.Length; r++)
        {
            shellRegions[r] = (fillAreas[r], input.Parameters[r]);
        }

        PolygonSet uk = shell.U(k);
        var opened = new (PolygonSet Xy, long WextNm)[regions.Length];
        for (int r = 0; r < regions.Length; r++)
        {
            opened[r] = (regions[r].XyCompensated, input.Parameters[r].OuterWallWidthNm);
        }

        SurfaceMasks masks = p0.ClassifyByRegion
            ? InterfaceCandidates(geo, shell, input, k, input.Window.LayerCount, nTop, nBot)
            : OpenedCandidates(geo, shell, opened, k, input.Window.LayerCount, nTop, nBot);
        var extras = new List<PolygonSet>(regions.Length);
        for (int r = 0; r < regions.Length; r++)
        {
            extras.Add(ExtraBottom(geo, shell, input, k, nBot, regions[r].XyCompensated, input.Parameters[r], masks)); // 逐区域按本区域参数
        }

        PolygonSet extra = geo.Union(extras);
        PolygonSet qk = VoidFillSolid(geo, input, SparseOf(geo, shell, input, k, nTop, nBot, shellRegions, extra, masks, out ShellSolid? shellSolid), ref shellSolid);
        PolygonSet sk = geo.Diff(uk, qk);
        PolygonSet beyond = CounterboreBeyond(geo, input, uk);
        RolePartition roles = Partition(geo, shell, k, sk, qk, nTop, nBot, beyond, ExpandedTop(input, k), extra, masks, shellSolid);

        // 判定：三项在全部区域上依次判定，按原因码字节序取第一条；判定结论在本单元结果产出之后才抛出，见下。
        var analyses = new RegionAnalysis[regions.Length];
        var regionRoles = new RolePartition[regions.Length];
        for (int r = 0; r < regions.Length; r++)
        {
            analyses[r] = Analyse(geo, shell, input, r, k, sk, qk, roles, nTop, nBot);

            // 外部桥接：按区域的填充区求桥接面与桥向，其余角色扣除；再做顶面扩张与小稀疏转实心。
            // 顶 / 底层数与区域 0 不同的区域（如四键为 0 的减料体修饰体）按自己的层数划分〔照 Lix LayerRegion.cpp prepare_fill_surfaces 逐打印区域：
            // 层数为 0 时顶 / 底面改作稀疏〕；相同时沿用主划分。
            InfillParameters pr = input.Parameters[r];
            RolePartition baseRoles = r == 0 || (pr.TopShells == nTop && pr.BottomShells == nBot) ? roles
                : MemberPartition(geo, input, k, fillAreas, beyond, r, pr);
            regionRoles[r] = ExternalSurfaces(geo, PartialFull(geo, input, r, baseRoles), fillAreas[r], pr, fullDensity: AllFull(input, r));
        }

        var outside = new PolygonSet[regions.Length];
        for (int r = 0; r < regions.Length; r++)
        {
            outside[r] = geo.Diff(input.CounterboreFillUnion(geo, r), regions[r].Compensated);
        }

        if (p0.Spiral)
        {
            // 螺旋花瓶：前 num − 1 层照常，第 num − 1 层整层顶面，以上全部内部（密度已归一为 0，不出填充）。
            roles = SpiralRoles(roles, uk, k, p0, input.Window.LayerCount);
            for (int r = 0; r < regions.Length; r++)
            {
                regionRoles[r] = SpiralRoles(regionRoles[r], fillAreas[r], k, input.Parameters[r], input.Window.LayerCount);
            }
        }

        return new InfillPrepared(input, k, nTop, nBot, analyses, fillAreas, regionRoles) { BaseRoles = roles, Beyond = beyond, CounterboreOutside = outside, IslandFills = islandFills };
    }

    /// <summary>第三段：按写回后的面与内部桥列表出线、产出单元结果。<paramref name="writeback"/> 按区域序给出该区域的写回（没有为 null）。</summary>
    /// <remarks><paramref name="solidUnderTop"/>：按区域序给出"上一层同区域有顶面"（原版 Fill::solid_under_top），只在该区域开了顶面填充线重排时取用；null 为恒假。</remarks>
    internal static InfillUnitResult Finish(InfillPrepared prep, Func<int, BridgeWriteback?>? writeback, GeoWorkspace? workspace, bool judgeDynamic, CancellationToken ct, Func<int, int, CombineWriteback?>? combine = null,
        Func<int, bool>? solidUnderTop = null)
    {
        ArgumentNullException.ThrowIfNull(prep);
        InfillUnitInput input = prep.Input;
        ReadOnlySpan<LayerRegion> regions = input.Own.Regions;
        var geo = new InfillGeometry(workspace, ct);
        int k = prep.Layer;

        // 墙组成员各按自己的顶底层数与竖直壳参数划分角色；同一区域、同一组参数共用一次划分。
        var rolesByShells = new Dictionary<(int Region, ShellKey Key), RolePartition>();
        RolePartition RolesFor(int r, InfillParameters member)
        {
            if (!rolesByShells.TryGetValue((r, KeyOf(member)), out RolePartition? rp))
            {
                rp = MemberPartition(geo, prep, r, member);
                rolesByShells.Add((r, KeyOf(member)), rp);
            }

            return rp;
        }

        // 同层填充组互裁〔照 Lix Fill.cpp〕：按区域整面出线的区域先求写回后的各面，再一起互裁。
        var usesParts = new bool[regions.Length];
        var finalRoles = new RolePartition?[regions.Length];
        var descriptors = new RegionDescriptor[regions.Length];
        for (int r = 0; r < regions.Length; r++)
        {
            descriptors[r] = regions[r].Descriptor;
            usesParts[r] = regions[r].FillParts.Count > 0 && r < input.FillPartParameters.Count && input.FillPartParameters[r].Count == regions[r].FillParts.Count;
            if (!usesParts[r])
            {
                finalRoles[r] = ApplyCombine(geo, ApplyWriteback(geo, prep.RegionRoles[r], writeback?.Invoke(r)), combine?.Invoke(r, -1));
            }
        }

        // 互裁与按区域整面出线共用一个带交备忘的实例：互裁求出的"面 ⊓ 区域填充区"在单岛区域出线时（岛填充区即区域填充区的同一实例）直接取回。
        InfillGeometry mgeo = geo.WithInterMemo();
        FillMutualClip.Apply(mgeo, finalRoles, input.Parameters, descriptors, prep.FillAreas);

        var results = new RegionInfill[regions.Length];
        var regionPaths = new List<InfillPath>[regions.Length];
        var regionAreas = new List<FillArea>[regions.Length];
        var regionNarrow = new (int Count, Int128 Area)[regions.Length];
        for (int r = 0; r < regions.Length; r++)
        {
            LayerRegion region = regions[r];
            InfillParameters p = input.Parameters[r];
            IReadOnlyList<InfillParameters> partParameters = usesParts[r] ? input.FillPartParameters[r] : [];
            if (solidUnderTop is not null && (p.TopInfillReorder || AnyReorder(partParameters)) && solidUnderTop(r))
            {
                // 顶面填充线重排：上一层同区域有顶面时内部实心也重排；墙组成员沿用承载区域的判定。
                p = p.TopInfillReorder ? p with { SolidUnderTop = true } : p;
                partParameters = WithSolidUnderTop(partParameters);
            }

            Point2 anchor = Anchor(input.Objects, region.Descriptor);
            long extendedHalf = ExtendedHalf(input.Objects, region.Descriptor);
            Point2 objectHalf = ObjectHalf(input.Objects, region.Descriptor);
            PolygonSet fillArea = prep.FillAreas[r];
            BridgeWriteback? wb = writeback?.Invoke(r);
            List<InfillPath> paths;
            List<FillArea> areas;
            int narrow;
            Int128 narrowArea;
            try
            {
                (paths, areas, narrow, narrowArea) = usesParts[r]
                    ? GenerateParts(geo, region, input.Boundaries(r), partParameters, (pp, part) => ApplyWriteback(geo, ExternalSurfaces(geo, Reuses(prep, r, pp) ? prep.BaseRoles : RolesFor(r, pp), fillArea, pp, part), wb), anchor, prep.OutsideOf(r), extendedHalf, objectHalf, j => combine?.Invoke(r, j))
                    : InfillGenerator.Generate(mgeo, region.Compensated, input.Boundaries(r), finalRoles[r]!, p, anchor, extendedHalf, objectHalf, r < prep.IslandFills.Length ? prep.IslandFills[r] : null);
            }
            catch (SolidFlowWidthException e)
            {
                // 实心块流量线宽 < 层厚：原版 with_spacing 报错不出件，按运行时线宽判不支持。
                RegionDescriptor d = region.Descriptor;
                SupportReason reason = SupportReason.Of("runtime", "INFILL_WIDTH", e.WidthNm.ToString(CultureInfo.InvariantCulture) + " nm", "INFILL_WIDTH.runtime");
                throw PipelineFailureException.Unsupported("E-SUP-RUNTIME", reason, new WarningLocation(d.ObjectIndex, null, d.Instance));
            }

            AppendWallGapFill(paths, r < input.WallGapFill.Count ? input.WallGapFill[r] : [], region.Descriptor.WallRun?.HeightNm ?? 0);
            regionPaths[r] = paths;
            regionAreas[r] = areas;
            regionNarrow[r] = (narrow, narrowArea);
        }

        // 熨烫〔照 Lix PrintObject.cpp：posIroning 在 posInfill 之后，熨烫线记入区域 fills 末尾〕：按层分组出线，接在所归区域的路径之后。
        List<InfillPath>?[]? ironing = Ironing.Generate(
            geo, input, k, (r, j) => IroningRoles(geo, prep, r, j, writeback?.Invoke(r)), (r, j) => HasCombineVoid(geo, prep, r, j, writeback?.Invoke(r), combine));
        for (int r = 0; r < regions.Length; r++)
        {
            if (ironing?[r] is { } extra)
            {
                AppendIroning(regionPaths[r], extra);
            }

            RegionAnalysis a = prep.Analyses[r];
            var report = new InfillReport(regionNarrow[r].Count, regionNarrow[r].Area, a.BottomAboveFirst, a.BottomAboveFirstArea2, a.PartialIslands, prep.RegionRoles[r].SmallSparseComponents, a.StackPairs, a.StackArea2, null);
            results[r] = new RegionInfill(SimplifiedPaths(regionPaths[r], input.Parameters[r].ResolutionNm, input.Parameters[r].ArcFitting), regionAreas[r], report);
        }

        // 悬臂兜底：外部桥接已按原版实现，不改用我方 θ* 判定（超越原版）。悬臂由 P5 判定（命中即回退）。

        // 动态兜底项：不分运行模式。先判后报：只记录到 Fallbacks，本单元照常产出完整结果；P6r 报告（CLI 退出码 3、Worker 回退）。
        // 现在 P6 没有动态兜底项（悬空底面按原版出外部桥接；部分实心的岛照原版出实心与稀疏、只进报告；异材上下相叠时顶底壳按全部区域之并判，同原版 interface_shells = 0
        // 〔照 Lix PrintObject.cpp〕，跨耗材叠放只进报告），judgeDynamic 留给测试装配的接口。
        _ = judgeDynamic;
        var fallbacks = new List<PipelineFailureException>();

        return new InfillUnitResult(results) { Fallbacks = fallbacks };
    }

    private static bool AnyReorder(IReadOnlyList<InfillParameters> parameters)
    {
        foreach (InfillParameters q in parameters)
        {
            if (q.TopInfillReorder)
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<InfillParameters> WithSolidUnderTop(IReadOnlyList<InfillParameters> parameters)
    {
        if (!AnyReorder(parameters))
        {
            return parameters;
        }

        var list = new List<InfillParameters>(parameters.Count);
        foreach (InfillParameters q in parameters)
        {
            list.Add(q.TopInfillReorder ? q with { SolidUnderTop = true } : q);
        }

        return list;
    }

    /// <summary>熨烫路径接在区域路径之后：链号、集合号各续在已有最大值之后（每块一条链、一个集合）。同心熨烫的块不成链（不排序的集合，集合内次序从 0 起），
    /// 集合内次序为 0 处开新集合。</summary>
    private static void AppendIroning(List<InfillPath> paths, List<InfillPath> extra)
    {
        int chain = 0;
        int collection = 0;
        foreach (InfillPath p in paths)
        {
            chain = Math.Max(chain, p.Chain + 1);
            collection = Math.Max(collection, p.Collection + 1);
        }

        int c = -1;
        int g = -1;
        foreach (InfillPath e in extra)
        {
            if (e.Chain < 0)
            {
                if (e.CollectionIndex == 0)
                {
                    g = collection++; // 同心熨烫：每块一个不排序的集合，不占链号
                }

                paths.Add(e.With(e.Points.ToArray(), -1, g));
                continue;
            }

            if (e.ChainIndex == 0)
            {
                c = chain++; // 每块的单调链从序号 0 起（GenerateIroning 每块链号、集合号均为 0）
                g = collection++;
            }

            paths.Add(e.With(e.Points.ToArray(), c, g));
        }
    }

    /// <summary>墙间间隙填充线 → Gap infill 填充路径（可反向、不成链、圆角矩形截面），接在本区域路径之后。
    /// 每条各成一个填充集合，编号接在面填充之后（原版把 thin_fills 逐条拆成集合追加到 fills 末尾〔照 Lix Fill.cpp〕）。
    /// <paramref name="heightNm"/>：只合墙段顶的段高（间隙填充随墙按段高挤出〔照 Lix LayerRegion.cpp〕）；0 为本层层厚。</summary>
    private static void AppendWallGapFill(List<InfillPath> paths, IReadOnlyList<Walls.WallGapFill> gaps, long heightNm)
    {
        int collection = 0;
        foreach (InfillPath p in paths)
        {
            collection = Math.Max(collection, p.Collection + 1);
        }

        foreach (Walls.WallGapFill g in gaps)
        {
            GapFillLine l = g.Line;
            paths.Add(new InfillPath(l.Points, l.Closed, l.WidthNm, ExtrusionRole.GapInfill, g.Island, !l.Closed, -1, -1, false, InfillPattern.Rectilinear, CrossSection.RoundedRectangle)
            {
                Collection = collection++,
                CollectionIndex = 0,
                HeightNm = heightNm,
            });
        }
    }

    /// <summary>墙组成员按自己的顶底层数求出、经外部桥接后的划分（写回之前）：(B) 段为成员出锚线用。</summary>
    internal static RolePartition MemberRoles(InfillGeometry geo, InfillPrepared prep, int r, InfillParameters member, PolygonSet part)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(prep);
        RolePartition baseRoles = Reuses(prep, r, member) ? prep.BaseRoles : MemberPartition(geo, prep, r, member);
        return ExternalSurfaces(geo, baseRoles, prep.FillAreas[r], member, part);
    }

    /// <summary>额外实心层（原版在水平壳处理开头）之后做外部面处理〔照 Lix LayerRegion.cpp process_external_surfaces〕：外部桥接，再顶面扩张与小稀疏转实心。
    /// 墙组成员给出 <paramref name="member"/>（成员面）：额外实心、顶面扩张与小稀疏按成员面 ∩ 填充区求（原版逐打印区域）；外部桥接仍按整块填充区。</summary>
    private static RolePartition ExternalSurfaces(InfillGeometry geo, RolePartition roles, PolygonSet fillArea, in InfillParameters p, PolygonSet? member = null, bool fullDensity = true)
    {
        roles = fullDensity ? FullDensity(geo, roles, p) : roles;
        PolygonSet own = member is null ? fillArea : geo.Inter(fillArea, member);
        PolygonSet supported = roles.SupportedBottom; // 界面壳托底：外部桥只取悬空底面，托底做底面扩张
        return SurfaceExpansion.Apply(geo, ExternalBridge.Apply(geo, SurfaceExpansion.ExtraSolid(geo, roles, own, p), fillArea, p, supported), own, p);
    }

    /// <summary>稀疏密度 100%〔照 Lix LayerRegion.cpp prepare_fill_surfaces 末尾：非螺旋模式且密度 = 100% 时，
    /// 全部 stInternal 改作 stInternalSolid〕：本区域的稀疏区并入内部实心，之后外部面处理、内部桥、竖直壳写回、出线都按内部实心（实心图案、实心线宽、
    /// 内部实心耗材）。螺旋模式由 P2 判不支持，不需另判。</summary>
    /// <summary>区域级划分可否整块按 100% 转实心：墙组成员都为 100%（或没有成员参数）。墙组按最高密度的成员取主参数（SlicingStages.Combos），成员密度不一时
    /// 区域级划分（供跨层内部桥判定）不转，各成员出线时再按自己的密度转。</summary>
    private static bool AllFull(InfillUnitInput input, int r)
    {
        if (r >= input.FillPartParameters.Count)
        {
            return true;
        }

        foreach (InfillParameters m in input.FillPartParameters[r])
        {
            if (m.DensityPercent < 100)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>成员密度不一的墙组：区域级划分中只把 100% 成员面内的稀疏转实心（其余成员面保持稀疏），供跨层判定看到与原版逐打印区域相同的面型。</summary>
    private static RolePartition PartialFull(InfillGeometry geo, InfillUnitInput input, int r, RolePartition roles)
    {
        if (AllFull(input, r) || roles.Sparse.Count == 0)
        {
            return roles;
        }

        IReadOnlyList<InfillParameters> members = input.FillPartParameters[r];
        var full = new List<PolygonSet>();
        for (int j = 0; j < members.Count && j < input.Own.Regions[r].FillParts.Count; j++)
        {
            if (members[j].DensityPercent >= 100)
            {
                full.Add(PrintingRegions.MemberFace(geo, input.Own.Regions[r], j, members[j].ClassifyByRegion));
            }
        }

        if (full.Count == 0)
        {
            return roles;
        }

        PolygonSet moved = geo.Inter(roles.Sparse, geo.Union(full));
        return moved.Count == 0 ? roles : roles with { Solid = geo.Union([roles.Solid, moved]), Sparse = geo.Diff(roles.Sparse, moved) };
    }

    private static RolePartition FullDensity(InfillGeometry geo, RolePartition roles, in InfillParameters p) =>
        p.DensityPercent >= 100 && roles.Sparse.Count > 0 ? roles with { Solid = geo.Union([roles.Solid, roles.Sparse]), Sparse = PolygonSet.Empty } : roles;

    /// <summary>角色划分与竖直壳所用的参数（层数、原始层数与厚度、实心与外墙线宽、层厚）：相同则划分相同。</summary>
    internal readonly record struct ShellKey(int Top, int Bot, int TopLayers, int BottomLayers, long TopThicknessNm, long BottomThicknessNm, long SolidWidthNm, long OuterWallWidthNm, long LayerHeightNm,
        VerticalShellMode VerticalShell, bool ZeroDensity, long ExtraBridgeFilterNm, VerticalShellWindow? MemberShells = null);

    internal static ShellKey KeyOf(in InfillParameters p) =>
        new(p.TopShells, p.BottomShells, p.TopShellLayers, p.BottomShellLayers, p.TopShellThicknessNm, p.BottomShellThicknessNm, p.SolidWidthNm, p.OuterWallWidthNm, p.LayerHeightNm,
            p.VerticalShell, p.VerticalShell != VerticalShellMode.All && p.DensityPercent == 0, // 密度 0 只影响水平壳，ensure_all 的复用不变
            (p.ExtraBridgeLayer & ExtraBridgeLayer.External) != 0 ? ExtraBridgeLayers.FilterNm(p) : -1, // 外部额外桥接层改底面，过滤距离随墙参数
            p.MemberShells); // 成员自己的壳窗口（按引用比较）

    /// <summary>成员可复用主划分：竖直壳参数与本区域相同，且顶底层数与主划分所用的（区域 0 的）相同（主划分的顶底面开关取自区域 0）。</summary>
    private static bool Reuses(InfillPrepared prep, int r, in InfillParameters member) =>
        KeyOf(member) == KeyOf(prep.Input.Parameters[r]) && member.TopShells == prep.NTop && member.BottomShells == prep.NBot;

    private static RolePartition MemberPartition(InfillGeometry geo, InfillPrepared prep, int r, InfillParameters member) =>
        MemberPartition(geo, prep.Input, prep.Layer, prep.FillAreas, prep.Beyond, r, member);

    private static RolePartition MemberPartition(InfillGeometry geo, InfillUnitInput unit, int layer, PolygonSet[] fillAreas, PolygonSet beyond, int r, InfillParameters member)
    {
        var sh = new Shell(geo, unit.Window, member.TopShells, member.BottomShells);
        InfillUnitInput input = member.MemberShells is { } own ? unit.WithShells(own) : unit; // 成员自己的壳窗口
        (PolygonSet, long)[] opened = [(unit.Own.Regions[r].XyCompensated, member.OuterWallWidthNm)];
        SurfaceMasks masks = member.ClassifyByRegion
            ? InterfaceCandidates(geo, sh, unit, layer, unit.Window.LayerCount, member.TopShells, member.BottomShells) // 逐打印区域（各成员按自己的截面与参数），与主划分同一口径
            : OpenedCandidates(geo, sh, opened, layer, unit.Window.LayerCount, member.TopShells, member.BottomShells);
        PolygonSet extra = ExtraBottom(geo, sh, unit, layer, member.BottomShells, unit.Own.Regions[r].XyCompensated, member, masks);
        PolygonSet q = VoidFillSolid(geo, input, SparseOf(geo, sh, input, layer, member.TopShells, member.BottomShells, [(fillAreas[r], member)], extra, masks, out ShellSolid? shellSolid, [r]), ref shellSolid);
        RolePartition rp = Partition(geo, sh, layer, geo.Diff(sh.U(layer), q), q, member.TopShells, member.BottomShells, beyond, ExpandedTop(unit, layer), extra, masks, shellSolid);
        return member.Spiral ? SpiralRoles(rp, fillAreas[r], layer, member, unit.Window.LayerCount) : rp;
    }

    /// <summary>螺旋花瓶的表面分类〔照 Lix PrintObject.cpp：num = min(bottom_shell_layers, 层数)；num &gt; 1 时第 num − 1 层整层记为顶面，
    /// 层号 ≥ num 的层全部记为内部；竖直壳只在前 num 层求〕。前 num − 1 层（num = 1 时第 0 层）照常，原样返回。</summary>
    private static RolePartition SpiralRoles(RolePartition rp, PolygonSet area, int k, in InfillParameters p, int layerCount)
    {
        int num = Math.Min(Math.Max(p.BottomShellLayers, 0), layerCount);
        if (k >= num)
        {
            return new RolePartition(PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, area);
        }

        if (num > 1 && k == num - 1)
        {
            return new RolePartition(PolygonSet.Empty, area, PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty);
        }

        return rp;
    }

    /// <summary>本层稀疏区 Q_k：各区域按自己的参数求 N_k − R_k 之并，N_k = 区域填充区 − 顶面 − 底面
    /// （顶、底面与 <see cref="Partition"/> 同一口径）。没有竖直壳窗口（直接构造的输入）时按 ⋂U，只供测试装配。</summary>
    /// <summary>外部额外桥接层在第 k 层新增的底面桥〔照 Lix PrintObject.cpp〕：在区域截面 <paramref name="area"/> 内按本区域参数求；
    /// 顶 / 底面与 <see cref="SparseOf"/>、<see cref="Partition"/> 同一口径（底 = R − U_{k−1}，顶 = (R − 底) − U_{k+1} ∪ 扩展；顶面掩模按几何顶面，不看顶层数，
    /// 原版在层数换算之前分类），第 k − 1 层底面桥 = opening(U_{k−1} − U_{k−2}, w_ext/10)。未开、底层数为 0 或 k &lt; 2 时为空。</summary>
    private static PolygonSet ExtraBottom(InfillGeometry geo, Shell shell, InfillUnitInput input, int k, int nBot, PolygonSet area, in InfillParameters p, SurfaceMasks masks)
    {
        // 底面完全支撑时首层以上没有底面桥（stBottomBridge），外部额外桥接层无源〔照 Lix PrintObject.cpp 只收 stBottomBridge〕。
        if (!input.Window.HasLower2(k) || nBot < 1 || (p.ExtraBridgeLayer & ExtraBridgeLayer.External) == 0 || input.Shells is null || p.BottomFullySupported)
        {
            return PolygonSet.Empty;
        }

        PolygonSet lower = shell.U(k - 1);
        PolygonSet bottom = geo.Diff(area, lower);
        PolygonSet notBottom = geo.Diff(area, bottom);
        PolygonSet top = geo.Union([
            masks.ByRegion ? (masks.Top is { } tm ? geo.Inter(notBottom, tm) : notBottom) : geo.Diff(notBottom, shell.U(k + 1)), // 界面壳：顶面按同区域上层
            ExpandedTop(input, k)]);
        return ExtraBridgeLayers.External(geo, area, top, bottom, ExtraBridgeLayers.BridgeBelow(geo, lower, shell.U(k - 2), p), p);
    }

    /// <summary>本层顶面扩展之后的顶面（竖直壳窗口给出；没有窗口或没有扩展时为空）。</summary>
    private static PolygonSet ExpandedTop(InfillUnitInput input, int k) =>
        input.Shells is { } window && window.Has(window.Self ?? k) ? window.At(window.Self ?? k).Expanded : PolygonSet.Empty;

    /// <summary>按区域合层物体：填补段下空腔的面积不出稀疏（并入内部实心）。没有时原样返回。</summary>
    private static PolygonSet VoidFillSolid(InfillGeometry geo, InfillUnitInput input, PolygonSet sparse, ref ShellSolid? shellSolid)
    {
        if (input.Window.Fine is { VoidFill.Count: > 0 } fine && sparse.Count > 0)
        {
            shellSolid = null; // 空腔并入的实心不在壳内，角色划分退回按余量取内部实心
            return geo.Diff(sparse, fine.VoidFill);
        }

        return sparse;
    }

    private static PolygonSet SparseOf(InfillGeometry geo, Shell shell, InfillUnitInput input, int k, int nTop, int nBot, (PolygonSet Fill, InfillParameters P)[] regions, PolygonSet extra,
        SurfaceMasks masks, out ShellSolid? shellSolid, int[]? regionIndex = null)
    {
        shellSolid = null;
        if (input.Shells is not { } window)
        {
            return shell.Q(k);
        }

        PolygonSet uk = shell.U(k);
        (PolygonSet bottom, PolygonSet top) = masks.Classify(geo, shell, uk, k, nTop, nBot); // 与角色划分同一开运算口径
        PolygonSet surfaces = geo.Union([bottom, top, nTop >= 1 ? ExpandedTop(input, k) : PolygonSet.Empty, extra]);
        var sets = new List<PolygonSet>(regions.Length);
        var solids = new List<PolygonSet>(regions.Length);
        var internals = new List<PolygonSet>(regions.Length);
        int kw = window.Self ?? k;
        int count = window.Self is null ? input.Window.LayerCount : window.Count;
        void Shell1(VerticalShellWindow w, PolygonSet n, in InfillParameters p)
        {
            // ensure_vertical_shell_thickness ≠ ensure_all：水平壳（原版该区域跳过竖直壳）。
            // 按区域合层物体：窗口按物体细层编号（Self、Count、U），倍数 > 1 的区域一律水平壳〔照 Lix PrintObject.cpp〕。
            if (p.VerticalShell == VerticalShellMode.All && !w.Horizontal)
            {
                sets.Add(VerticalShells.Sparse(geo, w, kw, count, n, p, w.U ?? shell.U, out PolygonSet solid));
                solids.Add(solid);
                internals.Add(n);
            }
            else
            {
                sets.Add(VerticalShells.Horizontal(geo, w, kw, count, n, p, out PolygonSet solid));
                solids.Add(solid);
                internals.Add(n);
            }
        }

        for (int i = 0; i < regions.Length; i++)
        {
            (PolygonSet fill, InfillParameters p) = regions[i];
            PolygonSet n = geo.Diff(fill, surfaces);
            if (!p.InterfaceShells)
            {
                Shell1(window, n, p);
                continue;
            }

            // 界面壳〔照 OrcaSlicer 2.5.2 PrintObject.cpp〕：逐打印区域，各按自己的参数与该区域的上下层面投影；
            // 带成员的区域按成员截面切开内部区。本区域参数（墙组成员按自己的参数重新划分时为成员参数）只决定是否走本分支。
            int r = regionIndex is null ? i : regionIndex[i];
            LayerRegion region = input.Own.Regions[r];
            bool parts = r < input.FillPartParameters.Count && input.FillPartParameters[r].Count == region.FillParts.Count;
            foreach (PrintingRegionSlice pr in PrintingRegions.Split(geo, region))
            {
                InfillParameters q = pr.Part >= 0 && parts ? input.FillPartParameters[r][pr.Part] : input.Parameters[r];
                Shell1(window.ForRegion(pr.Id), pr.Part < 0 ? n : geo.Inter(n, pr.Xy), q);
            }
        }

        // 竖直壳与水平壳都照原版直接给出 N ∩ R（水平壳各源之并不合安全偏置留下的缝，照 Lix PrintObject.cpp）。
        shellSolid = new ShellSolid(geo.Union(solids), geo.Union(internals));

        return geo.Union(sets);
    }

    /// <summary>竖直壳（水平壳）求得的内部实心 N ∩ R 与内部区 N（各区域之并），供角色划分照原版直接取内部实心（<see cref="VerticalShells.Sparse(InfillGeometry, VerticalShellWindow, int, int, PolygonSet, in InfillParameters, Func{int, PolygonSet}, out PolygonSet)"/>）。</summary>
    private sealed record ShellSolid(PolygonSet Solid, PolygonSet Internal);

    /// <summary>多层合并写回：稀疏减去合并区连同间隙带，组顶层另记合并面与组高。没有写回时原样返回。</summary>
    /// <summary>熨烫用的角色划分：区域（<paramref name="j"/> = −1）为写回后的区域划分；墙组成员按 <see cref="GenerateParts"/> 同一口径取成员划分并切到成员面。
    /// 实心与稀疏再裁到区域填充区（原版 fill_surfaces 在墙内；生成器同样按填充区出线）。</summary>
    private static RolePartition IroningRoles(InfillGeometry geo, InfillPrepared prep, int r, int j, BridgeWriteback? wb)
    {
        RolePartition rp = MemberIroningRoles(geo, prep, r, j, wb);
        PolygonSet fill = prep.FillAreas[r];
        return rp with { Solid = geo.Inter(rp.Solid, fill), Sparse = geo.Inter(rp.Sparse, fill) };
    }

    private static RolePartition MemberIroningRoles(InfillGeometry geo, InfillPrepared prep, int r, int j, BridgeWriteback? wb)
    {
        if (j < 0)
        {
            return ApplyWriteback(geo, prep.RegionRoles[r], wb);
        }

        PolygonSet part = MemberArea(geo, prep, r, j);
        RolePartition all = ApplyWriteback(geo, MemberRoles(geo, prep, r, prep.Input.FillPartParameters[r][j], part), wb);
        var internals = new List<ExternalBridge.Surface>();
        foreach (ExternalBridge.Surface sfc in all.InternalBridges)
        {
            PolygonSet a = geo.Inter(sfc.Area, part);
            if (a.Count > 0)
            {
                internals.Add(sfc with { Area = a });
            }
        }

        return new RolePartition(geo.Inter(all.Bottom, part), geo.Inter(all.Top, part), geo.Inter(all.Bridge, part), geo.Inter(all.Solid, part), geo.Inter(all.Sparse, part))
        {
            InternalBridges = internals,
            TopClosed = all.TopClosed,
            BottomClosed = all.BottomClosed,
            ForeignInternalBridges = j == 0 ? all.ForeignInternalBridges : [],
        };
    }

    private static PolygonSet MemberArea(InfillGeometry geo, InfillPrepared prep, int r, int j)
    {
        PolygonSet outside = prep.OutsideOf(r);
        PolygonSet area = PrintingRegions.MemberFace(geo, prep.Input.Own.Regions[r], j, prep.Input.FillPartParameters[r][j].ClassifyByRegion);
        return j == 0 && outside.Count > 0 ? geo.Union([area, outside]) : area;
    }

    /// <summary>区域（墙组成员）本层有多层合并留下的空面（原版 stInternalVoid〔照 Lix PrintObject.cpp〕）：落在合并组的非顶层，
    /// 且写回后的稀疏（与 <see cref="FinalSparse"/> 同一口径）与间隙带相交。</summary>
    private static bool HasCombineVoid(InfillGeometry geo, InfillPrepared prep, int r, int j, BridgeWriteback? wb, Func<int, int, CombineWriteback?>? combine)
    {
        if (combine?.Invoke(r, j) is not { } cw)
        {
            return false;
        }

        return cw.Void || (cw.Grid && !cw.IsTop && geo.Inter(IroningRoles(geo, prep, r, j, wb).Sparse, cw.Cut).Count > 0);
    }

    private static RolePartition ApplyCombine(InfillGeometry geo, RolePartition rp, CombineWriteback? cw)
    {
        if (cw is null)
        {
            return rp;
        }

        RolePartition grid = cw.Grid ? rp with { Sparse = geo.Diff(rp.Sparse, cw.Cut), Combined = cw.Combined, CombinedHeightNm = cw.HeightNm, CombinedLayers = cw.Layers } : rp;
        return cw.Top is null && cw.Solid is null && cw.SparseLeft is null && cw.Pieces.Count == 0
            ? grid
            : grid with { Top = cw.Top ?? grid.Top, Solid = cw.Solid ?? grid.Solid, Sparse = cw.SparseLeft ?? grid.Sparse, Pieces = cw.Pieces };
    }

    /// <summary>各区域（墙组按成员）写回内部桥之后的稀疏面，即 <see cref="Finish"/> 交生成器的稀疏面（多层合并求交用）。
    /// 成员按 <see cref="GenerateParts"/> 同一口径切到成员面（第一个成员并入越出部分）；都再裁到区域填充区（生成器按岛的填充区出线）。</summary>
    internal static List<SparseEntry> FinalSparse(InfillPrepared prep, Func<int, BridgeWriteback?>? writeback, InfillGeometry geo)
    {
        ArgumentNullException.ThrowIfNull(prep);
        ArgumentNullException.ThrowIfNull(geo);
        InfillUnitInput input = prep.Input;
        ReadOnlySpan<LayerRegion> regions = input.Own.Regions;
        var list = new List<SparseEntry>();
        for (int r = 0; r < regions.Length; r++)
        {
            LayerRegion region = regions[r];
            BridgeWriteback? wb = writeback?.Invoke(r);
            PolygonSet fillArea = prep.FillAreas[r];
            if (region.FillParts.Count > 0 && r < input.FillPartParameters.Count && input.FillPartParameters[r].Count == region.FillParts.Count)
            {
                PolygonSet outside = prep.OutsideOf(r);
                for (int j = 0; j < region.FillParts.Count; j++)
                {
                    InfillParameters pj = input.FillPartParameters[r][j];
                    PolygonSet face = PrintingRegions.MemberFace(geo, region, j, pj.ClassifyByRegion); // 界面壳：补偿后的成员截面
                    PolygonSet part = j == 0 && outside.Count > 0 ? geo.Union([face, outside]) : face;
                    FillPart fp = region.FillParts[j];
                    SurfaceCombine? sc = fp.SurfaceCombine ?? (fp.Config == region.Descriptor.Config ? region.Descriptor.SurfaceCombine : null); // 成员按自身用途耗材
                    RolePartition? rp = pj.CombineInfill || sc is not null ? ApplyWriteback(geo, MemberRoles(geo, prep, r, pj, part), wb) : null;
                    PolygonSet Clip(PolygonSet x) => geo.Inter(geo.Inter(x, part), fillArea);
                    PolygonSet sparse = rp is not null ? Clip(rp.Sparse) : PolygonSet.Empty;
                    list.Add(new SparseEntry(r, j, region.FillParts[j].Config, region.Descriptor.Tool, pj, sparse)
                    {
                        Combine = sc,
                        CombineKey = SparseEntry.KeyOf(region.Descriptor, fp.ConfiguredRoles is not null, region.Descriptor.Tool),
                        Top = sc is not null ? (rp!.TopClosed ? geo.Inter(rp.Top, part) : Clip(rp.Top)) : PolygonSet.Empty,
                        Solid = sc is not null ? Clip(rp!.Solid) : PolygonSet.Empty,
                    });
                }
            }
            else
            {
                InfillParameters p = input.Parameters[r];
                SurfaceCombine? sc = region.Descriptor.SurfaceCombine;
                RolePartition? rp = p.CombineInfill || sc is not null ? ApplyWriteback(geo, prep.RegionRoles[r], wb) : null;
                list.Add(new SparseEntry(r, -1, region.Descriptor.Config, region.Descriptor.Tool, p, rp is not null ? geo.Inter(rp.Sparse, fillArea) : PolygonSet.Empty)
                {
                    Combine = sc,
                    CombineKey = SparseEntry.KeyOf(region.Descriptor, region.Descriptor.Configured is not null, region.Descriptor.Tool),
                    Top = sc is not null ? rp!.InFill(geo, rp.Top, fillArea, ExtrusionRole.TopSurface) : PolygonSet.Empty,
                    Solid = sc is not null ? geo.Inter(rp!.Solid, fillArea) : PolygonSet.Empty,
                });
            }
        }

        return list;
    }

    /// <summary>内部桥写回〔照 Lix PrintObject.cpp〕：稀疏 − 本层内部桥 − 补带；内部实心 = (内部实心 ∪ 补带) − 本层内部桥，+10 nm 偏置；
    /// 本区域的内部桥面与方向。没有写回时原样返回。</summary>
    private static RolePartition ApplyWriteback(InfillGeometry geo, RolePartition rp, BridgeWriteback? wb)
    {
        if (wb is null)
        {
            return rp;
        }

        PolygonSet solid = geo.OffsetMiter(geo.Diff(geo.Union([rp.Solid, wb.Ensuring]), wb.Cut), 10);
        PolygonSet sparse = geo.Diff(geo.Diff(rp.Sparse, wb.Cut), wb.Ensuring);
        return new RolePartition(rp.Bottom, rp.Top, PolygonSet.Empty, solid, sparse)
        {
            ExternalBridges = rp.ExternalBridges,
            TopClosed = rp.TopClosed,
            BottomClosed = rp.BottomClosed,
            InternalBridges = wb.Bridges,
            ForeignInternalBridges = wb.Foreign,
        };
    }

    /// <summary>墙组的填充切回〔照 Lix Layer.cpp：按区域切回填充面〕：墙内边界为墙组整体的，
    /// 各成员把各用途面与自己的精确面求交，按自己的参数生成；链号顺延，保持"同链相邻"的不变式。</summary>
    /// <summary>区域的填充区（各岛墙内边界按实心重叠量内缩、与岛求交之并）：外部桥接的分类与扩张范围（原版的 fill_surfaces）。</summary>
    private static PolygonSet RegionFillArea(InfillGeometry geo, InfillUnitInput input, int r, in InfillParameters p, PolygonSet?[]? perBoundary = null)
    {
        LayerRegion region = input.Own.Regions[r];
        var sets = new List<PolygonSet>(input.Islands[r].Count);
        List<IslandBoundary> boundaries = input.Boundaries(r);
        for (int j = 0; j < boundaries.Count; j++)
        {
            IslandBoundary b = boundaries[j];
            if (!b.HasFill || b.Island < 0 || b.Island >= region.Compensated.Count)
            {
                continue;
            }

            // 沉孔桥填充并入（原版 fill_surfaces 含 process_no_bridge 追加的面）。
            PolygonSet a = InfillGenerator.ComputeFillArea(geo, InfillGeometry.Island(region.Compensated, b.Island), b, p);
            sets.Add(a);
            if (perBoundary is not null)
            {
                perBoundary[j] = a; // 第三段出线（InfillGenerator.Generate）按同一岛、同一边界与参数沿用
            }
        }

        return geo.Union(sets);
    }

    /// <summary>本单元各区域填充区之并（竖直壳的 I_j）。</summary>
    internal static PolygonSet UnitFillArea(InfillGeometry geo, InfillUnitInput input)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(input);
        return geo.Union(RegionFillAreas(geo, input).FillAreas);
    }

    /// <summary>各区域的填充区与按边界的岛填充区；输入的备忘里有同源的结果时直接沿用，否则求出并记下。</summary>
    /// <summary>各区域的填充区（同 <see cref="RegionFillAreas"/>），界面壳逐打印区域的竖直壳 / 水平壳用面取它。</summary>
    internal static PolygonSet[] RegionFills(InfillGeometry geo, InfillUnitInput input) => RegionFillAreas(geo, input).FillAreas;

    private static (PolygonSet[] FillAreas, PolygonSet?[][] IslandFills) RegionFillAreas(InfillGeometry geo, InfillUnitInput input)
    {
        if (input.FillAreaMemo.Value is { } memo && memo.Source.SameFillSource(input))
        {
            return (memo.FillAreas, memo.IslandFills);
        }

        int n = input.Own.Regions.Length;
        var fillAreas = new PolygonSet[n];
        var islandFills = new PolygonSet?[n][];
        for (int r = 0; r < n; r++)
        {
            islandFills[r] = new PolygonSet?[input.Islands[r].Count];
            fillAreas[r] = RegionFillArea(geo, input, r, input.Parameters[r], islandFills[r]);
        }

        input.FillAreaMemo.Set(new FillAreaMemo.Entry(input, fillAreas, islandFills));
        return (fillAreas, islandFills);
    }

    /// <summary>牺牲层越出本层截面的部分 E = (各区域沉孔桥填充之并) − U_k。原版判顶底时本区域截面并上其填充面〔照 Lix PrintObject.cpp〕，
    /// 内部面仍按原截面求，所以 E 只可能是底面或顶面（两者都是时为底面）。没有时为空集。</summary>
    private static PolygonSet CounterboreBeyond(InfillGeometry geo, InfillUnitInput input, PolygonSet uk)
    {
        var sets = new List<PolygonSet>();
        for (int r = 0; r < input.CounterboreFill.Count; r++)
        {
            sets.Add(input.CounterboreFillUnion(geo, r));
        }

        return geo.Diff(geo.Union(sets), uk);
    }

    private static (List<InfillPath> Paths, List<FillArea> Areas, int Narrow, Int128 NarrowArea) GenerateParts(
        InfillGeometry geo, LayerRegion region, List<IslandBoundary> islands, IReadOnlyList<InfillParameters> parameters, Func<InfillParameters, PolygonSet, RolePartition> rolesFor, Point2 anchor,
        PolygonSet outside, long extendedHalf, Point2 objectHalf, Func<int, CombineWriteback?>? combineOf = null)
    {
        var paths = new List<InfillPath>();
        var areas = new List<FillArea>();
        int narrow = 0;
        Int128 narrowArea = 0;
        int chainBase = 0, collectionBase = 0;
        for (int j = 0; j < region.FillParts.Count; j++)
        {
            InfillParameters pj = parameters[j];
            // 牺牲层越出区域截面的填充归第一个成员（〔照 Lix Layer.cpp〕：按区域切分后丢失的部分补给 layerms.front()）。
            PolygonSet face = PrintingRegions.MemberFace(geo, region, j, pj.ClassifyByRegion); // 界面壳：补偿后的成员截面
            PolygonSet part = j == 0 && outside.Count > 0 ? geo.Union([face, outside]) : face;
            RolePartition all = rolesFor(pj, part);
            var bridges = new List<ExternalBridge.Surface>();
            foreach (ExternalBridge.Surface sfc in all.ExternalBridges)
            {
                PolygonSet a = geo.Inter(sfc.Area, part);
                if (a.Count > 0)
                {
                    bridges.Add(sfc with { Area = a });
                }
            }

            var internals = new List<ExternalBridge.Surface>();
            foreach (ExternalBridge.Surface sfc in all.InternalBridges)
            {
                PolygonSet a = geo.Inter(sfc.Area, part);
                if (a.Count > 0)
                {
                    internals.Add(sfc with { Area = a }); // 内部桥同样按成员切回
                }
            }

            var mine = new RolePartition(geo.Inter(all.Bottom, part), geo.Inter(all.Top, part), geo.Inter(all.Bridge, part), geo.Inter(all.Solid, part), geo.Inter(all.Sparse, part))
            {
                ExternalBridges = bridges,
                TopClosed = all.TopClosed,
            BottomClosed = all.BottomClosed,
                InternalBridges = internals,
                ForeignInternalBridges = j == 0 ? all.ForeignInternalBridges : [], // 越出部分归第一个成员（同沉孔桥越出）
            };
            mine = ApplyCombine(geo, mine, combineOf?.Invoke(j)); // 多层合并按成员（原版逐打印区域）
            (List<InfillPath> ps, List<FillArea> fa, int n, Int128 na) = InfillGenerator.Generate(geo, region.Compensated, islands, mine, pj, anchor, extendedHalf, objectHalf);
            int maxChain = -1, maxCollection = -1;
            RegionRoles? tag = MemberRoleTag(region, j);
            RegionConfigRef? cfg = region.FillParts[j].Config == region.Descriptor.Config ? null : region.FillParts[j].Config;
            foreach (InfillPath x in ps)
            {
                InfillPath y = x.Chain < 0 && x.Collection < 0 ? x : x.With(x.Points.ToArray(), x.Chain < 0 ? -1 : x.Chain + chainBase, x.Collection < 0 ? -1 : x.Collection + collectionBase);
                y = tag is null ? y : y.WithRoles(tag);
                paths.Add(cfg is null ? y : y.WithConfig(cfg));
                maxChain = Math.Max(maxChain, x.Chain);
                maxCollection = Math.Max(maxCollection, x.Collection);
            }

            chainBase += maxChain + 1;
            collectionBase += maxCollection + 1; // 各成员的填充集合依次编号（原版逐打印区域、逐面追加到 fills）
            areas.AddRange(fa);
            narrow += n;
            narrowArea += na;
        }

        return (paths, areas, narrow, narrowArea);
    }

    /// <summary>墙组成员 <paramref name="j"/> 的用途耗材标记：与区域描述的用途耗材相同时为 null（P7 按区域描述取）；
    /// 不同时给出成员的（成员没有按用途耗材时六个用途都取区域耗材与区域的头）。</summary>
    internal static RegionRoles? MemberRoleTag(LayerRegion region, int j)
    {
        RegionDescriptor d = region.Descriptor;
        RegionRoles? member = region.FillParts[j].Roles;
        if (member is null && d.Roles is null)
        {
            return null;
        }

        member ??= new RegionRoles(RoleFilaments.Uniform(d.Filament), RoleTools.Uniform(d.Tool));
        return member == d.Roles ? null : member;
    }

    /// <summary>实例锚点 P_I = 包围盒中心逐分量 HalfUp。</summary>
    public static Point2 Anchor(ObjectTable objects, RegionDescriptor d)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(d);
        BoundingBox2 b = objects[d.ObjectIndex].Instances[d.Instance.Value].Bounds;
        return new Point2(
            (long)Numerics.Rounding.HalfUp((Int128)b.Min.X + b.Max.X, 2),
            (long)Numerics.Rounding.HalfUp((Int128)b.Min.Y + b.Max.Y, 2));
    }

    /// <summary>物体包围盒的扩展半边长 R（grid 多线的行原点；〔照 Lix FillRectilinear.cpp〕）：按实例包围盒的宽高求（原版取物体的 m_size，已知差异）。</summary>
    public static long ExtendedHalf(ObjectTable objects, RegionDescriptor d)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(d);
        BoundingBox2 b = objects[d.ObjectIndex].Instances[d.Instance.Value].Bounds;
        return TrapezoidGrid.ExtendedHalf(b.Max.X - b.Min.X, b.Max.Y - b.Min.Y);
    }

    /// <summary>物体包围盒半宽 / 半高（稀疏平面路径族的对齐包围盒；〔照 Lix Print.hpp PrintObject::bounding_box() = ±m_size/2，整数截断〕）：
    /// 按实例包围盒的宽高求（原版取物体的 m_size，同 <see cref="ExtendedHalf"/> 的口径）。</summary>
    public static Point2 ObjectHalf(ObjectTable objects, RegionDescriptor d)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(d);
        BoundingBox2 b = objects[d.ObjectIndex].Instances[d.Instance.Value].Bounds;
        return new Point2((b.Max.X - b.Min.X) / 2, (b.Max.Y - b.Min.Y) / 2);
    }

    /// <summary>顶 / 底面候选的开运算掩模〔照 Lix PrintObject.cpp detect_surfaces_type：
    /// 逐区域 opening(切片 − 上 / 下层轮廓, w_ext/10)，没有上 / 下层时整片不开〕：各区域掩模之并；没有上 / 下层或顶 / 底层数为 0 时为 null（不裁）。</summary>
    private static SurfaceMasks OpenedCandidates(InfillGeometry geo, Shell shell, IReadOnlyList<(PolygonSet Xy, long WextNm)> regions, int k, int layerCount,
        int nTop, int nBot)
    {
        bool hasUpper = nTop >= 1 && shell.HasUpper(k, layerCount), hasLower = nBot >= 1 && shell.HasLower(k); // 顶 / 底层数为 0 时不读上 / 下层（窗口不含；候选本身也为空）
        var tops = new List<PolygonSet>(regions.Count);
        var bottoms = new List<PolygonSet>(regions.Count);
        // 减数先 miter 外扩 10 nm（原版 diff_ex(…, ApplySafetyOffset::Yes)）：与上 / 下层相接、只隔纳米缝的块不再漏成顶 / 底面。
        // 底面候选扣除薄膜小裂缝〔照 Lix PrintObject.cpp：顶 = opening(切片 − 上层)（没有上层时整片），
        // 顶底之交中 ⊖ 1.5·w_ext 为空、又不被大底面包住的小块，从底面中减去（该块 ⊕ 1.5·w_ext）；原版在层数换算之前分类，顶层数为 0 时同样做〕。
        bool geoUpper = shell.HasUpper(k, layerCount);
        PolygonSet? upper = hasUpper || (hasLower && geoUpper) ? geo.OffsetMiter(shell.U(k + 1), CounterboreBridging.SafetyNm) : null;
        PolygonSet? lower = hasLower ? geo.OffsetMiter(shell.U(k - 1), CounterboreBridging.SafetyNm) : null;
        foreach ((PolygonSet xy, long wext) in regions)
        {
            long d = (long)Numerics.Rounding.HalfUp(wext, 10);
            PolygonSet? top = upper is not null ? OpeningMiter(geo, geo.Diff(xy, upper), d) : null;
            if (hasUpper)
            {
                tops.Add(top!);
            }

            if (lower is not null)
            {
                PolygonSet bottom = OpeningMiter(geo, geo.Diff(xy, lower), d);
                PolygonSet geoTop = top ?? xy;
                if (geoTop.Count > 0 && bottom.Count > 0 && geo.Inter(geoTop, bottom) is { Count: > 0 } cracks)
                {
                    bottom = Ironing.CracksToBottom(geo, cracks, bottom, wext);
                }

                bottoms.Add(bottom);
            }
        }

        return new SurfaceMasks(hasUpper ? geo.Union(tops) : null, hasLower ? geo.Union(bottoms) : null);
    }

    /// <summary>界面壳的顶 / 底面候选〔照 OrcaSlicer 2.5.2 PrintObject.cpp〕：逐打印区域（墙组成员各按自己的截面
    /// M_m 与参数）求 顶 = opening(M − (S_{k+1} ⊕ 10 nm), w_ext/10)，悬空底 = opening(M − (U_{k−1} ⊕ 10 nm), w_ext/10)，托底 = opening((M ∩ U_{k−1}) − (S_{k−1} ⊕ 10 nm), w_ext/10)，
    /// S 为同一打印区域的上 / 下层截面（象脚之后的口径，<see cref="PrintingRegions.SlicesAt"/>）；底面为两者之并，小裂缝对它与顶面做。返回各打印区域之并（打印区域两两不交），
    /// 底面与顶面就是候选本身（<see cref="SurfaceMasks.ByRegion"/>），<see cref="SurfaceMasks.Supported"/> 为其中的托底。</summary>
    private static SurfaceMasks InterfaceCandidates(InfillGeometry geo, Shell shell, InfillUnitInput input, int k, int layerCount, int nTop, int nBot)
    {
        bool hasUpper = nTop >= 1 && shell.HasUpper(k, layerCount), hasLower = nBot >= 1 && shell.HasLower(k);
        bool geoUpper = shell.HasUpper(k, layerCount);
        Dictionary<PrintingRegionId, PolygonSet>? upper = hasUpper || (hasLower && geoUpper) ? shell.SameRegion(k + 1) : null;
        PolygonSet? lowerSafe = hasLower ? geo.OffsetMiter(shell.U(k - 1), CounterboreBridging.SafetyNm) : null;
        PolygonSet lowerU = hasLower ? shell.U(k - 1) : PolygonSet.Empty;
        Dictionary<PrintingRegionId, PolygonSet>? lowerSame = hasLower ? shell.SameRegion(k - 1) : null;
        var tops = new List<PolygonSet>();
        var bottoms = new List<PolygonSet>();
        var supported = new List<PolygonSet>();
        ReadOnlySpan<LayerRegion> regions = input.Own.Regions;
        for (int r = 0; r < regions.Length; r++)
        {
            bool parts = r < input.FillPartParameters.Count && input.FillPartParameters[r].Count == regions[r].FillParts.Count;
            foreach (PrintingRegionSlice pr in PrintingRegions.Split(geo, regions[r]))
            {
                long wext = (pr.Part >= 0 && parts ? input.FillPartParameters[r][pr.Part] : input.Parameters[r]).OuterWallWidthNm;
                long d = (long)Numerics.Rounding.HalfUp(wext, 10);
                PolygonSet xy = pr.Xy;
                PolygonSet? top = upper is not null ? OpeningMiter(geo, geo.Diff(xy, geo.OffsetMiter(PrintingRegions.Get(upper, pr.Id), CounterboreBridging.SafetyNm)), d) : null;
                if (hasUpper)
                {
                    tops.Add(top!);
                }

                if (lowerSafe is not null)
                {
                    PolygonSet voidBottom = OpeningMiter(geo, geo.Diff(xy, lowerSafe), d);
                    PolygonSet onOther = OpeningMiter(geo, geo.Diff(geo.Inter(xy, lowerU), geo.OffsetMiter(PrintingRegions.Get(lowerSame!, pr.Id), CounterboreBridging.SafetyNm)), d);
                    PolygonSet bottom = onOther.Count == 0 ? voidBottom : geo.Union([voidBottom, onOther]);
                    PolygonSet geoTop = top ?? xy;
                    if (geoTop.Count > 0 && bottom.Count > 0 && geo.Inter(geoTop, bottom) is { Count: > 0 } cracks)
                    {
                        bottom = Ironing.CracksToBottom(geo, cracks, bottom, wext);
                        onOther = onOther.Count == 0 ? onOther : geo.Inter(onOther, bottom);
                    }

                    bottoms.Add(bottom);
                    supported.Add(onOther);
                }
            }
        }

        return new SurfaceMasks(hasUpper ? geo.Union(tops) : null, hasLower ? geo.Union(bottoms) : null) { ByRegion = true, Supported = geo.Union(supported) };
    }

    private static PolygonSet OpeningMiter(InfillGeometry geo, PolygonSet a, long d) => d <= 0 || a.Count == 0 ? a : geo.OffsetMiter(geo.OffsetMiter(a, -d), d);

    /// <summary>角色划分；顶 / 底面候选与 <paramref name="opened"/> 的开运算掩模求交（没有掩模时不裁）。</summary>
    private static RolePartition Partition(InfillGeometry geo, Shell shell, int k, PolygonSet r0, PolygonSet qk, int nTop, int nBot, PolygonSet beyond, PolygonSet expanded, PolygonSet extra,
        SurfaceMasks opened, ShellSolid? shellSolid = null)
    {
        PolygonSet bottom = opened.ByRegion ? opened.BottomOf(geo, shell, r0, k, nBot)
            : nBot >= 1 ? geo.Diff(r0, shell.U(k - 1)) : PolygonSet.Empty;
        bottom = !opened.ByRegion && opened.Bottom is { } bm && bottom.Count > 0 ? geo.Inter(bottom, bm) : bottom;
        PolygonSet supportedBottom = opened.ByRegion && bottom.Count > 0 && opened.Supported.Count > 0 ? geo.Inter(bottom, opened.Supported) : PolygonSet.Empty;
        if (nBot >= 1 && extra.Count > 0)
        {
            // 外部额外桥接层：第 k − 1 层底面桥上方的内部块并入底面，按外部桥扩张、定向。
            bottom = geo.Union([bottom, geo.Inter(extra, r0)]);
        }

        PolygonSet r1 = geo.Diff(r0, bottom);
        PolygonSet top = opened.ByRegion ? opened.TopOf(geo, r1, nTop)
            : nTop >= 1 ? geo.Diff(r1, shell.U(k + 1)) : PolygonSet.Empty;
        top = !opened.ByRegion && opened.Top is { } tm && top.Count > 0 ? geo.Inter(top, tm) : top;
        if (nTop >= 1 && expanded.Count > 0)
        {
            // 顶面扩展：扩展所得并入顶面（稀疏已在 SparseOf 中扣除，这里从内部实心中取走）。
            top = geo.Union([top, geo.Inter(expanded, r1)]);
        }

        PolygonSet r2 = geo.Diff(r1, top);
        if (shellSolid is { } ss)
        {
            // 内部区 N 内的内部实心照原版取竖直壳的 N ∩ R（见 ShellSolid），N 外（墙带等，出线前按填充区裁掉）仍取余量。
            r2 = geo.Union([geo.Diff(r2, ss.Internal), ss.Solid]);
        }

        if (beyond.Count > 0)
        {
            // 牺牲层越出截面的部分：先判底面（下一层没有），再判顶面（上一层没有），其余不出〔照 Lix PrintObject.cpp：内部面按原截面求〕。
            // 底 / 顶层数为 0 时原版把底 / 顶面改作稀疏〔照 Lix LayerRegion.cpp〕。
            PolygonSet eb = geo.Diff(beyond, shell.U(k - 1));
            PolygonSet et = geo.Diff(geo.Diff(beyond, eb), shell.U(k + 1));
            var toSparse = new List<PolygonSet> { qk };
            if (nBot >= 1)
            {
                bottom = geo.Union([bottom, eb]);
            }
            else
            {
                toSparse.Add(eb);
            }

            if (nTop >= 1)
            {
                top = geo.Union([top, et]);
            }
            else
            {
                toSparse.Add(et);
            }

            qk = geo.Union(toSparse);
        }

        // 内部桥不在此划分：并入内部实心，由跨层判定（InternalBridgePass）写回带方向的内部桥。
        return new RolePartition(bottom, top, PolygonSet.Empty, r2, qk) { SupportedBottom = supportedBottom };
    }

    internal sealed record RegionAnalysis(int StackPairs, Int128 StackArea2, int BottomAboveFirst, Int128 BottomAboveFirstArea2, List<int> PartialIslands);

    private static RegionAnalysis Analyse(InfillGeometry geo, Shell shell, InfillUnitInput input, int r, int k, PolygonSet sk, PolygonSet qk, RolePartition roles, int nTop, int nBot)
    {
        LayerRegion region = input.Own.Regions[r];
        InfillParameters p = input.Parameters[r];

        // 跨耗材叠放
        int pairs = 0;
        Int128 stackArea = 0;
        for (int j = k - nBot; j <= k + nTop; j++)
        {
            foreach (LayerRegion other in input.Window.RegionsAt(j))
            {
                if (other.Descriptor.Filament == region.Descriptor.Filament)
                {
                    continue;
                }

                Int128 a = Exact.Area2(geo.Inter(region.XyCompensated, other.XyCompensated)); // 判定用 R^xy
                if (a > 0)
                {
                    pairs++;
                    stackArea += a;
                }
            }
        }

        // 部分实心、首层以上底面（按岛）
        var partial = new List<int>();
        PolygonSet? notBelow = null; // R_unc − L_k，逐岛共用
        int bottomCount = 0;
        Int128 bottomArea = 0;
        foreach (IslandBoundary b in input.Boundaries(r))
        {
            int island = b.Island;
            if (island < 0 || island >= region.Compensated.Count)
            {
                continue;
            }

            PolygonSet iq = InfillGeometry.Island(region.Compensated, island);
            if (geo.InterArea2(iq, sk) > 0 && geo.InterArea2(iq, qk) > 0)
            {
                partial.Add(island);
            }

            if (k >= 1 && roles.Bottom.Count > 0)
            {
                PolygonSet aBot = InfillGenerator.ComputeFillArea(geo, iq, b, p);
                if (geo.InterArea2(aBot, roles.Bottom) > 0)
                {
                    notBelow ??= geo.Diff(region.Uncompensated, shell.LowerGrown(k));
                    Int128 area = geo.InterArea2(aBot, notBelow);
                    if (area > 0)
                    {
                        bottomCount++;
                        bottomArea += area;
                    }
                }
            }
        }

        // 按岛与 U*_{k−1} ⊕ τ 不相交的岛计入报告（与有无填充区无关；只进报告，不影响出件）。R ⊖ 0.1w 为空的碎片不计。
        if (k >= 1)
        {
            PolygonSet g = shell.LowerPrintedGrown(k);
            PolygonSet xy = region.XyCompensated;
            long d = r < input.OuterWallWidths.Count ? Walls.WallFootprint.Noise(input.OuterWallWidths[r]) : 0;
            for (int i = 0; i < xy.Count; i++)
            {
                PolygonSet island = InfillGeometry.Island(xy, i);
                if ((g.Count > 0 && geo.InterArea2(island, g) != 0) || (d > 0 && geo.Offset(island, -d).Count == 0))
                {
                    continue;
                }

                bottomCount++;
                bottomArea += Exact.Area2(island);
            }
        }

        StableSort.Sort(partial);
        return new RegionAnalysis(pairs, stackArea, bottomCount, bottomArea, partial);
    }

    /// <summary>兜底检查：P2 已放行而运行期仍出现时以"不支持"结束。</summary>
    /// <summary>顶 / 底面平面路径族（archimedeanchords / hilbertcurve / octagramspiral）的实现范围：密度 0 不出线，不再要求其他条件；
    /// 否则阿基米德弦须 <see cref="ArchimedeanResolutionOk"/>。<c>center_of_surface_pattern</c> 三种取值都照原版出线，不在此判。</summary>
    private static bool SurfacePlanePathOk(InfillPattern pattern, double densityPercent, in InfillParameters p, ExtrusionRole role)
    {
        if (!PlanePathPattern.Is(pattern) || densityPercent <= 0)
        {
            return true;
        }

        return pattern != InfillPattern.ArchimedeanChords || ArchimedeanResolutionOk(InfillSpacing.LineSpacingNm(InfillGenerator.RoleWidth(p, role), p.LayerHeightNm), 1, densityPercent, p.ResolutionNm);
    }

    /// <summary>内部实心平面路径族：原版只对顶 / 底面传 center_of_surface_pattern，内部实心恒按块紧包围盒（each_surface）〔照 Lix Fill.cpp、FillPlanePath.cpp〕；
    /// 阿基米德弦另须 <see cref="ArchimedeanResolutionOk"/>（满密度）。</summary>
    private static bool SolidPlanePathOk(in InfillParameters p) =>
        p.Solid != InfillPattern.ArchimedeanChords
        || ArchimedeanResolutionOk(InfillSpacing.LineSpacingNm(InfillGenerator.RoleWidth(p, ExtrusionRole.InternalSolidInfill), p.LayerHeightNm), 1, 100, p.ResolutionNm);

    /// <summary>稀疏平面路径族：密度 0 不出线；阿基米德弦须 <see cref="ArchimedeanResolutionOk"/>（线距为稀疏流量线距 × 多线数）。</summary>
    private static bool SparsePlanePathOk(in InfillParameters p)
    {
        if (p.Sparse != InfillPattern.ArchimedeanChords || !(p.DensityPercent > 0))
        {
            return true;
        }

        long sf = p.SparseFlowSpacingNm > 0 ? p.SparseFlowSpacingNm : InfillSpacing.LineSpacingNm(p.SparseWidthNm, p.LayerHeightNm);
        return ArchimedeanResolutionOk(sf, Math.Max(1, p.Multiline), p.DensityPercent, p.ResolutionNm);
    }

    /// <summary>阿基米德弦离散步长有定义：0 &lt; resolution ≤ 2·d（d = 线距 × 多线数 ÷ 密度；原版步长 2·acos(1 − ρ ÷ r) 在 ρ = 0 时为 0 不终止，首步 r = 1 时 ρ &gt; 2 则
    /// acos 无定义）。</summary>
    private static bool ArchimedeanResolutionOk(long spacingNm, int multiline, double densityPercent, long resolutionNm)
    {
        float density = (float)(0.01 * densityPercent);
        return spacingNm > 0 && resolutionNm > 0 && density > 0 && resolutionNm / ((double)spacingNm * multiline / density) <= 2.0;
    }

    private static void RuntimeChecks(InfillParameters p, IReadOnlyList<IslandBoundary> islands, LayerRegion region)
    {
        string? code = null;
        if (p.Sparse is not (InfillPattern.Grid or InfillPattern.Rectilinear or InfillPattern.AlignedRectilinear or InfillPattern.ZigZag or InfillPattern.Line or InfillPattern.Gyroid or InfillPattern.Triangles or InfillPattern.Stars or InfillPattern.Cubic or InfillPattern.CrossHatch or InfillPattern.AdaptiveCubic or InfillPattern.SupportCubic or InfillPattern.Lightning or InfillPattern.Concentric or InfillPattern.Honeycomb or InfillPattern.Honeycomb3D or InfillPattern.ArchimedeanChords or InfillPattern.HilbertCurve or InfillPattern.OctagramSpiral or InfillPattern.CrossZag or InfillPattern.LockedZag or InfillPattern.QuarterCubic or InfillPattern.TpmsD or InfillPattern.TpmsFK or InfillPattern.LateralHoneycomb or InfillPattern.LateralLattice)
            || p.Solid is not (InfillPattern.Monotonic or InfillPattern.MonotonicLine or InfillPattern.Rectilinear or InfillPattern.AlignedRectilinear or InfillPattern.Concentric or InfillPattern.SpiralInset or InfillPattern.HilbertCurve or InfillPattern.ArchimedeanChords or InfillPattern.OctagramSpiral)
            || !SolidPlanePathOk(p)
            || p.Top is InfillPattern.ZigZag or InfillPattern.CrossZag or InfillPattern.LockedZag or InfillPattern.Line or InfillPattern.Grid
            || p.Bottom is InfillPattern.ZigZag or InfillPattern.CrossZag or InfillPattern.LockedZag or InfillPattern.Line or InfillPattern.Grid
            || !SurfacePlanePathOk(p.Top, p.TopDensityPercent, p, ExtrusionRole.TopSurface) || !SurfacePlanePathOk(p.Bottom, p.BottomDensityPercent, p, ExtrusionRole.BottomSurface)
            || !SparsePlanePathOk(p))
        {
            code = "INFILL_PATTERN";
        }
        else if (!(p.DensityPercent >= 0 && p.DensityPercent <= 100) || (p.DensityPercent >= 100 && p.CombineInfill))
        {
            code = "INFILL_DENSITY_FULL";   // 100% 且多层合并：原版合并内部实心，本期未接（P2 同判）
        }
        // 厚内部桥为圆截面，截面高即线径（d·√r 可小于层厚，原版合法），只判 > 0；非厚内部桥照旧判 ≥ 层厚。
        // 稀疏、内部实心、顶面 w < h 照原版不在此判，只判线距 > 0（原版负线距 / 负流量不出件）；实心出线时 w′ < h 由 GenerateSolid 判。
        // lockedzag 的皮层与骨架各用自己的线宽，出线的那部分（密度 > 0）同样只判线距 > 0（同稀疏）。
        else if (NoSpacing(p.SparseWidthNm) || NoSpacing(p.SolidWidthNm) || NoSpacing(p.TopWidthNm) || (p.LayerIndex >= 1 && (p.ThickInternalBridges ? p.BridgeWidthNm <= 0 : Bad(p.BridgeWidthNm)))
            || (p.Sparse == InfillPattern.LockedZag && ((p.Zag.SkinDensityPercent > 0 && NoSpacing(p.Zag.SkinWidthNm)) || (p.Zag.SkeletonDensityPercent > 0 && NoSpacing(p.Zag.SkeletonWidthNm)))))
        {
            code = "INFILL_WIDTH";
        }
        else if (!InDomain(region.Compensated) || !InDomain(region.XyCompensated) || !InDomain(region.Uncompensated))
        {
            // 越域不可能出现在真实作业上（P2 落床已把零件放在床上）：作为内部断言，不按"不支持"回退。
            throw new InvalidOperationException("infill region coordinates outside |x|, |y| < 2^31 nm (S-FIL-000 3.1)");
        }

        // INFILL_DIRECTION 与 INFILL_OVERLAP 的判定已撤销：方向离轴太近由 FillDirection.Of 收回到 90° 整倍数；o < 0 或 o > w_N 照原版 PerimeterGenerator
        // 的溢出与回推（InfillSpacing.FillInset）。

        if (code is not null)
        {
            RegionDescriptor d = region.Descriptor;
            SupportReason reason = SupportReason.Of("runtime", code, string.Empty, code + ".runtime");
            throw PipelineFailureException.Unsupported("E-SUP-RUNTIME", reason, new WarningLocation(d.ObjectIndex, null, d.Instance));
        }

        bool Bad(long w) => w <= 0 || w < p.LayerHeightNm;
        bool NoSpacing(long w) => w <= 0 || InfillSpacing.LineSpacingNm(w, p.LayerHeightNm) <= 0;
    }

    /// <summary>坐标在 P6 精确运算的位宽前提内（Exact：|x|, |y| &lt; 2^31）。</summary>
    private static bool InDomain(PolygonSet s)
    {
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2 v in s[i].Outer)
            {
                if (!Exact.InDomain(v))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>顶 / 底面候选掩模：<see cref="Top"/> / <see cref="Bottom"/> 为 null 时不裁（没有上 / 下层或层数为 0）。
    /// <see cref="ByRegion"/>（界面壳）时掩模就是逐打印区域求得的顶 / 底面候选本身，不再减 U_{k±1}；<see cref="Supported"/> 为其中托在别的区域上的底面。</summary>
    private sealed record SurfaceMasks(PolygonSet? Top, PolygonSet? Bottom)
    {
        public bool ByRegion { get; init; }

        public PolygonSet Supported { get; init; } = PolygonSet.Empty;

        /// <summary>界面壳：<paramref name="x"/> 中的底面（没有下层时整片，层数为 0 时为空）。</summary>
        public PolygonSet BottomOf(InfillGeometry geo, Shell shell, PolygonSet x, int k, int nBot) =>
            nBot < 1 ? PolygonSet.Empty : Bottom is { } bm ? geo.Inter(x, bm) : geo.Diff(x, shell.U(k - 1));

        /// <summary>界面壳：<paramref name="x"/>（已去掉底面）中的顶面（没有上层时整片，层数为 0 时为空）。</summary>
        public PolygonSet TopOf(InfillGeometry geo, PolygonSet x, int nTop) =>
            nTop < 1 ? PolygonSet.Empty : Top is { } tm ? geo.Inter(x, tm) : x;

        /// <summary>竖直壳用的本层顶 / 底面（与 <see cref="Partition"/> 同一口径）。</summary>
        public (PolygonSet Bottom, PolygonSet Top) Classify(InfillGeometry geo, Shell shell, PolygonSet uk, int k, int nTop, int nBot)
        {
            if (ByRegion)
            {
                PolygonSet b = BottomOf(geo, shell, uk, k, nBot);
                return (b, TopOf(geo, geo.Diff(uk, b), nTop));
            }

            PolygonSet bottom = nBot >= 1 ? geo.Diff(uk, shell.U(k - 1)) : PolygonSet.Empty;
            bottom = Bottom is { } bm && bottom.Count > 0 ? geo.Inter(bottom, bm) : bottom;
            PolygonSet top = nTop >= 1 ? geo.Diff(geo.Diff(uk, bottom), shell.U(k + 1)) : PolygonSet.Empty;
            top = Top is { } tm && top.Count > 0 ? geo.Inter(top, tm) : top;
            return (bottom, top);
        }
    }

    /// <summary>U_j、Q_j 与 U⁻ 的单元内缓存。</summary>
    private sealed class Shell(InfillGeometry geo, InfillWindow window, int nTop, int nBot)
    {
        private readonly Dictionary<int, PolygonSet> _u = [];
        private readonly Dictionary<int, PolygonSet> _q = [];
        private PolygonSet? _lowerGrown;
        private PolygonSet? _lowerPrinted;
        private readonly Dictionary<int, Dictionary<PrintingRegionId, PolygonSet>> _same = [];

        /// <summary>层 <paramref name="j"/> 的同区域截面 S_j（象脚之后的口径）。按区域合层物体（细层邻层）开界面壳已由 P2 拒切，到达即内部错误。</summary>
        public Dictionary<PrintingRegionId, PolygonSet> SameRegion(int j)
        {
            if (window.Fine is not null)
            {
                throw new InvalidOperationException("internal error: interface_shells on an object with per-extruder combined regions (MTV-4)");
            }

            if (!_same.TryGetValue(j, out Dictionary<PrintingRegionId, PolygonSet>? s))
            {
                s = PrintingRegions.SlicesAt(geo, window.RegionsAt(j));
                _same.Add(j, s);
            }

            return s;
        }

        public PolygonSet U(int j)
        {
            if (window.Fine is { } fine && Math.Abs(j - fine.OwnLayer) is 1 or 2 && j != fine.OwnLayer + 2)
            {
                // 按区域合层物体：邻层按物体细层，见 FineNeighbours。
                return (j == fine.OwnLayer + 1 ? fine.Upper : j == fine.OwnLayer - 1 ? fine.Lower : fine.Lower2) ?? PolygonSet.Empty;
            }

            if (!_u.TryGetValue(j, out PolygonSet? u) && window.SharedLslices(j) is { } shared)
            {
                u = shared; // 原版 lslices（共用表）
                _u.Add(j, u);
            }
            else if (u is null)
            {
                var sets = new List<PolygonSet>();
                foreach (LayerRegion r in window.RegionsAt(j))
                {
                    sets.Add(r.XyCompensated); // U_j 为 R^xy 之并（象脚补偿前）
                }

                u = geo.Union(sets);
                _u.Add(j, u);
            }

            return u;
        }

        /// <summary>Q_k：对 j = k − n_bot … k + n_top 按 j 升序左折叠求交；任一 U_j = ∅ 则为 ∅。</summary>
        public PolygonSet Q(int k)
        {
            if (k < 0)
            {
                return PolygonSet.Empty;
            }

            if (!_q.TryGetValue(k, out PolygonSet? q))
            {
                q = U(k - nBot);
                for (int j = k - nBot + 1; j <= k + nTop && q.Count > 0; j++)
                {
                    PolygonSet uj = U(j);
                    q = uj.Count == 0 ? PolygonSet.Empty : geo.Inter(q, uj);
                }

                _q.Add(k, q);
            }

            return q;
        }

        /// <summary>U_{k−1} ⊕ τ（R^xy 之并，round，圆弧容差 1000 nm；按岛判定用）。</summary>
        public bool HasUpper(int k, int layerCount) => window.Fine is null ? k + 1 < layerCount : window.HasUpper(k);

        public bool HasLower(int k) => window.HasLower(k);

        public PolygonSet LowerPrintedGrown(int k) => _lowerPrinted ??= geo.Offset(U(k - 1), OverhangToleranceNm);

        /// <summary>U⁻_{k−1} ⊕ τ（round，圆弧容差 1000 nm）。</summary>
        public PolygonSet LowerGrown(int k)
        {
            if (_lowerGrown is null)
            {
                var sets = new List<PolygonSet>();
                foreach (LayerRegion r in window.RegionsAt(k - 1))
                {
                    sets.Add(r.Uncompensated);
                }

                _lowerGrown = geo.Offset(geo.Union(sets), OverhangToleranceNm);
            }

            return _lowerGrown;
        }
    }

    /// <summary>填充路径简化〔照 Lix LayerRegion.cpp posSimplifyInfill；间隙填充经 thin_fills 并入 fills〕：
    /// 本区域全部填充路径（含墙间间隙填充）按 resolution 做 Douglas–Peucker；开放路径两端保留，闭合路径以首点为锚。
    /// <paramref name="arcFitting"/> 时改为拟合并简化（稀疏填充取 SPARSE_INFILL_RESOLUTION 0.04 mm，其余取 resolution）。</summary>
    /// <summary>原版 SCALED_SPARSE_INFILL_RESOLUTION（0.04 mm）：开圆弧拟合时稀疏填充的拟合容差。</summary>
    private const long SparseInfillResolutionNm = 40_000;

    private static List<InfillPath> SimplifiedPaths(List<InfillPath> paths, long toleranceNm, bool arcFitting)
    {
        if (toleranceNm <= 0)
        {
            return paths;
        }

        var result = new List<InfillPath>(paths.Count);
        foreach (InfillPath q in paths)
        {
            Point2[] pts = q.Points.ToArray();
            if (arcFitting)
            {
                long tol = q.Role == ExtrusionRole.SparseInfill ? SparseInfillResolutionNm : toleranceNm;
                Paths.PathArcs? arcs;
                Point2[] f;
                if (q.Closed)
                {
                    Paths.PathSimplification.Result? c = Paths.PathSimplification.ClosedFit(pts, null, 0, tol);
                    f = c?.Ring ?? pts;
                    arcs = c?.Arcs;
                }
                else
                {
                    f = Paths.PathSimplification.OpenFit(pts, tol, out arcs);
                }

                result.Add(ReferenceEquals(f, pts) && arcs is null ? q : q.WithFitted(f, arcs));
                continue;
            }

            Point2[] s = q.Closed ? Paths.PathSimplification.Closed(pts, null, 0, toleranceNm)?.Ring ?? pts : Paths.PathSimplification.Open(pts, toleranceNm);
            result.Add(ReferenceEquals(s, pts) ? q : q.With(s, q.Chain));
        }

        return result;
    }
}
