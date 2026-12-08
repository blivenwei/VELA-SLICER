using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

internal sealed record NormalOverhangWall(Point2[] Points, bool Closed, long WidthNm);

/// <summary>一个区域在一个物体层上的厚桥裁剪数据：桥接层高 = 喷嘴均径 × √<c>bridge_flow</c>、底桥填充面（<c>stBottomBridge</c>）、悬垂墙路径（<c>detect_overhang_wall</c> 关时为空）。</summary>
internal sealed record NormalBridgeRegion(long BridgingHeightNm, PolygonSet BottomBridge, IReadOnlyList<NormalOverhangWall> OverhangWalls);

internal sealed record NormalObjectLayer(PolygonSet TopSurfaces, IReadOnlyList<NormalBridgeRegion> Bridges);

/// <summary>投影、底部接触、中间层与基体的参数。<see cref="BottomGapNm"/> 为 gap_object_support（同步时已按层高取整），<see cref="SupportLineWidthNm"/>
/// 为支撑流线宽（底部接触外扩），<see cref="XyNm"/> 为 <c>support_object_xy_distance</c>。</summary>
internal sealed record NormalLayerSettings(
    bool Synced,
    bool ZeroGapTop,
    bool ZeroGapBottom,
    long TopGapNm,
    long BottomGapNm,
    long XyNm,
    long SupportLineWidthNm,
    bool ThickBridges,
    bool BuildPlateOnly,
    long FirstLayerHeightNm,
    long SupportLayerHeightMinNm,
    long GridSpacingNm,
    double GridAngleDeg,
    long FlowSpacingNm)
{
    public Point2 FrameOrigin { get; init; }

    /// <summary>自由层高的最大支撑层高 h_max：支撑所用头的 <c>max_layer_height</c>（0 时 0.75 × 喷嘴径），不低于该头的最小层高。</summary>
    public long MaxSupportLayerHeightNm { get; init; }

    /// <summary>自由层高、非零底距时底部接触的层厚：底部界面的流量高度——<c>thick_bridges</c> = 0 时为物体层高；= 1 时为桥接流量的线径 = 各区域 <c>bridge_flow</c> 的平均 × 界面头喷嘴径（<see
    /// cref="SupportConfig.BuildNormal"/> 设）。</summary>
    public long BottomInterfaceHeightNm { get; init; }

    public long ObjectLayerHeightNm { get; init; }

    public bool Snug { get; init; }

    /// <summary>
    /// 本物体的筏（null 为无筏）。中间层自筏界面层顶 <c>raft_interface_top_z</c> 起（跳过筏接触层这一极值），同步层高时物体第 0 层之下插一层
    /// （层顶 <c>object_print_z_min</c>、层底 <c>raft_interface_top_z</c>）；按物体裁剪只裁筏接触层之上的层。
    /// </summary>
    public Slicing.RaftPlan? Raft { get; init; }

    /// <summary>与 <see cref="NormalContactSettings.From"/> 同一推导；底 Z 距同步时按 round(g / h + ε)·h 取整〔Lix Slicing.cpp〕。</summary>
    internal static NormalLayerSettings From(SupportParameterInputs i, CommonSupportParameters c, NormalContactSettings contacts, bool thickBridges)
    {
        ArgumentNullException.ThrowIfNull(i);
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(contacts);
        long h = i.LayerHeightNm;
        long gap = c.BottomGapNm;
        if (contacts.Synced && !c.BottomZeroGap && h > 0)
        {
            gap = (long)Math.Floor(((double)gap / h) + 1e-4 + 0.5) * h;
        }

        return new NormalLayerSettings(
            contacts.Synced, c.TopZeroGap, c.BottomZeroGap, contacts.TopGapNm, gap, c.XyDistanceNm, c.LineWidthNm, thickBridges, contacts.BuildPlateOnly,
            contacts.FirstLayerHeightNm, contacts.SupportLayerHeightMinNm, contacts.GridSpacingNm, contacts.GridAngleDeg, contacts.FlowSpacingNm)
        {
            BottomInterfaceHeightNm = h,
            ObjectLayerHeightNm = h,
            Snug = contacts.Snug,
        };
    }
}

/// <summary>普通支撑的层：顶部接触、底部接触、基体（均按 print_z 升序）。</summary>
internal sealed record NormalLayersResult(List<NormalSupportLayer> TopContacts, List<NormalSupportLayer> BottomContacts, List<NormalSupportLayer> Base)
{
    /// <summary>接触层低于首层而丢弃的悬垂区（<see cref="NormalContactResult.DroppedBelowFirstLayer"/>，告警用）。</summary>
    public PolygonSet[] DroppedBelowFirstLayer { get; init; } = [];
}

/// <summary>
/// 普通支撑的投影、底部接触、中间层、基体与按物体裁剪。按原版行为自写，不逐行移植
/// 〔Lix SupportMaterial.cpp：generate、detect_bottom_contacts、project_support_to_grid、bottom_contact_layers_and_layer_support_areas、
/// trim_top_contacts_by_bottom_contacts、raft_and_intermediate_support_layers、generate_base_layers、trim_support_layers_by_object〕。
/// <para>
/// 同步层高与自由层高，有筏见 <see cref="NormalLayerSettings.Raft"/>。投影自上而下串行；基体与裁剪逐层并行，各写本层。原版投影后去细刺 / 退化环（<c>remove_sticks</c>、
/// <c>remove_degenerate</c>）对本仓库规范输出（无共线回折、无不足 3 点的环）不起作用，不另做。
/// </para>
/// </summary>
internal static class NormalLayers
{
    private const long EpsilonNm = TreeGeometry.EpsilonNm;
    private const long SafetyOffsetNm = 10;                // ClipperSafetyOffset
    private const long SharpTailXyGapNm = 200_000;
    private const long NoOverlapXyGapNm = 200_000;
    private const double DefaultMiter = 3;

    internal static NormalLayersResult Build(
        IReadOnlyList<NormalLayerInput> layers, IReadOnlyList<NormalObjectLayer> extra, NormalContactResult contacts, NormalLayerSettings s, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(extra);
        ArgumentNullException.ThrowIfNull(contacts);
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(parallel);
        if (!s.Synced && s.MaxSupportLayerHeightNm <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(s), "free support layer heights need a maximum support layer height (D-SUP-003 3.5a)");
        }

        return new Run(layers, extra, contacts, s, parallel).Generate();
    }

    private sealed class Run(
        IReadOnlyList<NormalLayerInput> layers, IReadOnlyList<NormalObjectLayer> extra, NormalContactResult contacts, NormalLayerSettings s, ParallelOptions parallel)
    {
        private readonly int _n = layers.Count;
        private readonly (double[] PrintZ, double[] Height) _z = LixLayerZ.Of(layers);
        private double? _minDCache;

        private double[] _zPrint => _z.PrintZ;

        private double[] _zHeight => _z.Height;

        private double _minD => _minDCache ??= LixLayerZ.MinHeight(s.SupportLayerHeightMinNm, _z.Height);
        private readonly CancellationToken _ct = parallel.CancellationToken;
        private readonly GeoWorkspacePool _pool = new();

        public NormalLayersResult Generate()
        {
            List<NormalSupportLayer> top = contacts.Contacts;
            if (top.Count == 0)
            {
                return new NormalLayersResult(top, [], []);
            }

            var areas = new PolygonSet[_n];
            Array.Fill(areas, PolygonSet.Empty);
            List<NormalSupportLayer> bottom = BottomContactsAndAreas(top, areas);
            List<NormalSupportLayer> inter = Intermediate(top, bottom);
            Trim(top);
            Base(top, bottom, inter, areas);
            Trim(inter);
            TrimTopByBottom(top, bottom);
            return new NormalLayersResult(top, bottom, inter);
        }

        // ---- 底部接触与逐层支撑区（SM 2595）----
        private List<NormalSupportLayer> BottomContactsAndAreas(List<NormalSupportLayer> top, PolygonSet[] areas)
        {
            var bottom = new List<NormalSupportLayer>();
            PolygonSet proj = PolygonSet.Empty, enfProj = PolygonSet.Empty;
            int contactIdx = top.Count - 1;
            for (int k = _n - 2; k >= 0; k--)
            {
                _ct.ThrowIfCancellationRequested();
                NormalLayerInput layer = layers[k];
                var projParts = new List<PolygonSet> { proj };
                var enfParts = new List<PolygonSet> { enfProj };
                for (; contactIdx >= 0 && top[contactIdx].PrintZNm > layer.TopNm - EpsilonNm; contactIdx--)
                {
                    NormalSupportLayer tc = top[contactIdx];
                    projParts.Add(Geo(g => g.Union([
                        g.Offset(tc.ContactPolygons, EpsilonNm, JoinKind.Miter, DefaultMiter), tc.ContactPolygons,
                        g.Offset(tc.OverhangPolygons, EpsilonNm, JoinKind.Miter, DefaultMiter)])));
                    if (tc.EnforcerPolygons.Count > 0)
                    {
                        enfParts.Add(Geo(g => g.Union([g.Offset(tc.EnforcerPolygons, EpsilonNm, JoinKind.Miter, DefaultMiter), tc.EnforcerPolygons])));
                    }

                    tc.ContactPolygons = PolygonSet.Empty;
                }

                PolygonSet projRaw = Geo(g => g.Union(projParts));
                PolygonSet enfRaw = Geo(g => g.Union(enfParts));
                if (projRaw.Count == 0 && enfRaw.Count == 0)
                {
                    proj = projRaw;
                    enfProj = enfRaw;
                    continue;
                }

                PolygonSet forBottom = s.BuildPlateOnly ? enfRaw : projRaw;
                if (forBottom.Count > 0 && DetectBottom(k, forBottom, top, contactIdx, areas) is NormalSupportLayer b)
                {
                    bottom.Add(b);
                }

                (PolygonSet area, PolygonSet next) = Project(k, projRaw, s.BuildPlateOnly ? contacts.BuildPlateCovered[k] : null);
                proj = next;
                enfProj = enfRaw;
                if (enfRaw.Count > 0)
                {
                    (PolygonSet enfArea, PolygonSet enfNext) = Project(k, enfRaw, null);
                    enfProj = enfNext;
                    if (enfArea.Count > 0)
                    {
                        area = area.Count == 0 ? enfArea : Geo(g => g.Union([area, enfArea]));
                    }
                }

                areas[k] = area;
            }

            bottom.Reverse();
            Trim(bottom);
            return bottom;
        }

        // 向下投影到 grid：裁剪 = 掩膜（只落床）或 lslices ⊕ ε；返回（本层支撑区 e_s，继续向下的投影 e_p）。
        private (PolygonSet Area, PolygonSet Next) Project(int k, PolygonSet overhangs, PolygonSet? covered)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                var g = new SupportGeo(ws, _ct);
                PolygonSet trimming = covered ?? g.Offset(layers[k].Lslices, EpsilonNm, JoinKind.Miter, DefaultMiter);
                PolygonSet p = g.Difference(overhangs, trimming);
                var grid = new SupportGrid(p, trimming, s.GridSpacingNm, s.GridAngleDeg, s.FlowSpacingNm, s.FrameOrigin, s.Snug);
                long eSlice = (s.FlowSpacingNm / 2) + SupportGrid.SliceExtraNm;
                return (grid.Extract(g, eSlice, true), grid.Extract(g, SupportGrid.PropagateNm, true));
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        // 底部接触：本层顶面 ∩ 投影非空时出一层；同步时 Z 取 sync_gap 底部分支；相交部分 ⊕ ε 从上方层的支撑区中减去。
        private NormalSupportLayer? DetectBottom(int k, PolygonSet projected, List<NormalSupportLayer> top, int contactIdx, PolygonSet[] areas)
        {
            PolygonSet topSurfaces = k < extra.Count ? extra[k].TopSurfaces : PolygonSet.Empty;
            if (topSurfaces.Count == 0)
            {
                return null;
            }

            PolygonSet touching = Geo(g => g.Intersect(topSurfaces, projected));
            if (touching.Count == 0)
            {
                return null;
            }

            long printZ, height;
            if (s.Synced)
            {
                int upper = SyncBottom(k);
                printZ = layers[upper].TopNm;
                height = layers[upper].HeightNm;
            }
            else
            {
                // 自由（SM 2425）：零底距时与上一物体层对齐；否则在本层顶面之上放一层底部界面流量高度的层，再隔底距。
                height = s.ZeroGapBottom ? layers[k + 1].HeightNm : s.BottomInterfaceHeightNm;
                printZ = s.ZeroGapBottom ? layers[k + 1].TopNm : layers[k].TopNm + height + s.BottomGapNm;
            }

            var b = new NormalSupportLayer
            {
                Kind = NormalLayerKind.BottomContact,
                ObjectLayerBelow = k,
                PrintZNm = printZ,
                HeightNm = height,
                BottomZNm = layers[k].TopNm,
                Polygons = Geo(g => g.Offset(touching, s.SupportLineWidthNm, JoinKind.Square, DefaultMiter)),
            };

            if (!s.Synced)
            {
                // 自由层高按原版双精度求：底部界面流量高度为单精度（Flow::height），print_z = 层顶 + 层厚 + 底距；就近对齐顶部接触同样按 double 比较。
                double hD = s.ZeroGapBottom ? _zHeight[k + 1] : (double)(float)(s.BottomInterfaceHeightNm / 1e6);
                double pzD = s.ZeroGapBottom ? _zPrint[k + 1] : _zPrint[k] + hD + (s.BottomGapNm / 1e6);
                if (!s.ZeroGapBottom)
                {
                    for (int ti = Math.Max(0, contactIdx); ti < top.Count && top[ti].PrintZD < pzD + _minD + 1e-4; ti++)
                    {
                        if (top[ti].PrintZD > pzD - _minD - 1e-4)
                        {
                            double diff = pzD - top[ti].PrintZD;
                            if (diff > 0 && !(hD - diff > _minD))
                            {
                                continue;
                            }

                            pzD = top[ti].PrintZD;
                            hD -= diff;
                            break;
                        }
                    }
                }

                b.SetZ(pzD, _zPrint[k], hD);
                b.BottomZNm = layers[k].TopNm;
            }
            else if (!s.ZeroGapBottom)
            {
                long minH = s.SupportLayerHeightMinNm;
                for (int ti = Math.Max(0, contactIdx); ti < top.Count && top[ti].PrintZNm < b.PrintZNm + minH + EpsilonNm; ti++)
                {
                    if (top[ti].PrintZNm > b.PrintZNm - minH - EpsilonNm)
                    {
                        long diff = b.PrintZNm - top[ti].PrintZNm;
                        if (diff > 0 && b.HeightNm - diff <= minH)
                        {
                            continue;
                        }

                        b.PrintZNm = top[ti].PrintZNm;
                        b.HeightNm -= diff;
                        break;
                    }
                }
            }

            PolygonSet grown = Geo(g => g.Offset(touching, EpsilonNm, JoinKind.Miter, DefaultMiter));
            for (int above = k + 1; above < _n; above++)
            {
                if (layers[above].TopNm > b.PrintZNm - EpsilonNm)
                {
                    break;
                }

                PolygonSet a = areas[above];
                if (a.Count > 0)
                {
                    areas[above] = Geo(g => g.Difference(a, grown));
                }
            }

            return b;
        }

        // 同步层高的底部接触层：自上一层起累加层厚直到 ≥ 底距，若少算最后一层更接近则退一层；底距 > 0 时取所得层的上一层。
        private int SyncBottom(int k)
        {
            long gap = s.BottomGapNm;
            long sum = 0;
            int upperIdx = k + 1, last = k + 1;
            while (upperIdx < _n && sum < gap)
            {
                last = upperIdx;
                sum += layers[upperIdx].HeightNm;
                upperIdx++;
            }

            if (Math.Abs(sum - layers[last].HeightNm - gap) < Math.Abs(sum - gap))
            {
                last--;
            }

            if (gap > 0)
            {
                upperIdx = last + 1 < _n ? last + 1 : last;
            }
            else
            {
                upperIdx = k + 1;
            }

            return upperIdx;
        }

        // ---- 中间层（SM 2763）----
        private List<NormalSupportLayer> Intermediate(List<NormalSupportLayer> top, List<NormalSupportLayer> bottom)
        {
            var extremes = new List<NormalSupportLayer>(top.Count + bottom.Count);
            extremes.AddRange(top);
            extremes.AddRange(bottom);
            NormalSupportLayer[] arr = [.. extremes];
            Collections.StableSort.Sort(arr, Comparer<NormalSupportLayer>.Create(static (a, b) =>
            {
                int c = ExtremeD(a).CompareTo(ExtremeD(b));
                return c != 0 ? c : ((int)a.Kind).CompareTo((int)b.Kind); // 同 Z 时顶部接触在前
            }));

            var inter = new List<NormalSupportLayer>();
            long first = s.FirstLayerHeightNm;
            long raftInterfaceTop = s.Raft?.InterfaceTopNm ?? 0;
            int idxObject = 0;
            int idxFirst = arr.Length > 0 && Math.Abs(Extreme(arr[0]) - raftInterfaceTop) < EpsilonNm ? 1 : 0; // 筏接触层（无筏时为落在 0 的极值）不参与
            for (int e = idxFirst; e < arr.Length; e++)
            {
                long z2 = Extreme(arr[e]);
                if (Math.Abs(z2 - first) < EpsilonNm)
                {
                    if (inter.Count == 0 || inter[^1].PrintZNm < first)
                    {
                        inter.Add(BaseLayer(first, 0, first));
                    }

                    continue;
                }

                long z1 = e == idxFirst ? raftInterfaceTop : Extreme(arr[e - 1]);
                if (Math.Abs(z1) < EpsilonNm)
                {
                    inter.Add(BaseLayer(first, 0, first));
                    z1 = first;
                }

                if (z2 - z1 == 0)
                {
                    continue;
                }

                if (!s.Synced)
                {
                    FreeSpan(inter, e == idxFirst ? null : arr[e - 1], arr[e], e == idxFirst ? raftInterfaceTop / 1e6 : ExtremeD(arr[e - 1]));
                    continue;
                }

                while (idxObject < _n && layers[idxObject].TopNm < z1 + EpsilonNm)
                {
                    idxObject++;
                }

                if (idxObject == 0 && s.Raft is { } raft && z1 == raftInterfaceTop)
                {
                    inter.Add(BaseLayer(raft.LiftNm, raftInterfaceTop, raft.LiftNm - raftInterfaceTop));
                }

                for (; idxObject < _n && layers[idxObject].TopNm < z2 + EpsilonNm; idxObject++)
                {
                    long h = layers[idxObject].HeightNm;
                    long pz = layers[idxObject].TopNm;
                    inter.Add(BaseLayer(pz, idxObject > 0 ? layers[idxObject - 1].TopNm : pz - h, h));
                }
            }

            return inter;
        }

        // 自由层高的一段 (z1, z2]，按原版双精度求：按 h_max 等分（n = ceil((dist − ε) / h_max)，ORCA 偏置）；下极值为比一步还薄的
        // 顶部接触时先在接触 Z 出一层再重求；上极值为层厚待定的顶部接触时取一步层厚。非末层 bottom = z1 + i·step、print = bottom + step，末层对齐 z2。
        // z1 起点为首层时（z1 = 0）调用方已补首层并改为首层高度。
        private void FreeSpan(List<NormalSupportLayer> inter, NormalSupportLayer? extr1, NormalSupportLayer extr2, double z1)
        {
            double hMax = s.MaxSupportLayerHeightNm / 1e6;
            double first = s.FirstLayerHeightNm / 1e6;
            if (Math.Abs(z1) < 1e-4)
            {
                z1 = first;
            }

            double z2 = ExtremeD(extr2);
            double dist = z2 - z1;
            if (dist == 0)
            {
                return;
            }

            long n = Count(dist);
            if (n <= 0)
            {
                return;
            }

            double step = dist / n;
            if (extr1 is { Kind: NormalLayerKind.TopContact } t && t.PrintZD + _minD > t.BottomZD + step)
            {
                inter.Add(BaseLayerD(t.PrintZD, t.BottomZD, t.HeightD));
                z1 = t.PrintZD;
                dist = z2 - z1;
                n = Count(dist);
                if (n <= 0)
                {
                    return;
                }

                step = dist / n;
            }

            if (!s.ZeroGapTop && extr2.Kind == NormalLayerKind.TopContact)
            {
                double pz = extr2.PrintZD;
                extr2.SetZ(pz, pz - step, step);
                extr2.HeightNm = extr2.PrintZNm - extr2.BottomZNm;
                z2 = extr2.BottomZD;
                if (--n == 0)
                {
                    return;
                }
            }

            for (long i = 0; i < n; i++)
            {
                if (i + 1 == n)
                {
                    double bottom = i == 0 ? z1 : inter[^1].PrintZD;
                    inter.Add(BaseLayerD(z2, bottom, z2 - bottom));
                }
                else
                {
                    double bottom = z1 + (i * step);
                    inter.Add(BaseLayerD(bottom + step, bottom, step));
                }
            }

            long Count(double d) => d - 1e-4 <= 0 ? 0 : (long)Math.Ceiling((d - 1e-4) / hMax);
        }

        private static double ExtremeD(NormalSupportLayer l) => l.Kind == NormalLayerKind.TopContact ? l.BottomZD : l.PrintZD;

        private static NormalSupportLayer BaseLayerD(double printZ, double bottomZ, double height)
        {
            var l = new NormalSupportLayer { Kind = NormalLayerKind.Base };
            l.SetZ(printZ, bottomZ, height);
            l.HeightNm = l.PrintZNm - l.BottomZNm;
            return l;
        }

        private static long Extreme(NormalSupportLayer l) => l.Kind == NormalLayerKind.TopContact ? l.BottomZNm : l.PrintZNm;

        private static NormalSupportLayer BaseLayer(long printZ, long bottomZ, long height) =>
            new() { Kind = NormalLayerKind.Base, PrintZNm = printZ, BottomZNm = bottomZ, HeightNm = height };

        // ---- 基体层（SM 2956）----
        private void Base(List<NormalSupportLayer> top, List<NormalSupportLayer> bottom, List<NormalSupportLayer> inter, PolygonSet[] areas)
        {
            long firstObjectTop = _n > 0 ? layers[0].TopNm : 0;
            ForEach(inter.Count, i =>
            {
                NormalSupportLayer layer = inter[i];
                int objAbove = Highest(_n, j => layers[j].TopNm <= layer.PrintZNm + EpsilonNm);
                int topAbove = Highest(top.Count, j => top[j].BottomZNm <= layer.PrintZNm - EpsilonNm);
                var trimming = new List<PolygonSet>();
                for (int j = topAbove; j >= 0; j--)
                {
                    NormalSupportLayer t = top[j];
                    if (t.PrintZNm < layer.BottomZNm + EpsilonNm)
                    {
                        break;
                    }

                    if (layer.PrintZNm <= t.PrintZNm + EpsilonNm && layer.BottomZNm >= t.BottomZNm - EpsilonNm)
                    {
                        trimming.Add(t.Polygons);
                    }
                }

                var parts = new List<PolygonSet>();
                if (objAbove < 0)
                {
                    parts.Add(areas[0]);
                    for (int j = topAbove + 1; j < top.Count; j++)
                    {
                        if (top[j].PrintZNm > firstObjectTop + EpsilonNm)
                        {
                            break;
                        }

                        parts.Add(top[j].Polygons);
                    }
                }
                else
                {
                    parts.Add(areas[objAbove]);
                }

                int botIdx = Highest(bottom.Count, j => bottom[j].BottomPrintZNm <= layer.PrintZNm - EpsilonNm);
                for (int j = botIdx; j >= 0; j--)
                {
                    NormalSupportLayer b = bottom[j];
                    if (b.PrintZNm < layer.BottomPrintZNm + EpsilonNm)
                    {
                        break;
                    }

                    if (layer.PrintZNm <= b.PrintZNm + EpsilonNm && layer.BottomZNm >= b.BottomPrintZNm - EpsilonNm)
                    {
                        trimming.Add(b.Polygons);
                    }
                }

                layer.Polygons = Geo(g =>
                {
                    PolygonSet union = g.Union(parts);
                    if (trimming.Count == 0)
                    {
                        return union;
                    }

                    // 带安全偏移的差：裁剪多边形先外扩 10 nm，使相接的裁剪块合并（SM 3049 ApplySafetyOffset::Yes）。
                    return g.Difference(union, g.Offset(g.Union(trimming), SafetyOffsetNm, JoinKind.Miter, DefaultMiter));
                });
            });
        }

        private static int Highest(int count, Func<int, bool> pred)
        {
            for (int j = count - 1; j >= 0; j--)
            {
                if (pred(j))
                {
                    return j;
                }
            }

            return -1;
        }

        // ---- 顶部接触减底部接触（SM 2738）----
        private void TrimTopByBottom(List<NormalSupportLayer> top, List<NormalSupportLayer> bottom)
        {
            ForEach(top.Count, i =>
            {
                NormalSupportLayer t = top[i];
                int idx = Highest(bottom.Count, j => bottom[j].BottomPrintZNm - EpsilonNm <= t.BottomZNm);
                for (int j = idx; j >= 0; j--)
                {
                    NormalSupportLayer b = bottom[j];
                    if (t.PrintZNm < b.PrintZNm + EpsilonNm)
                    {
                        PolygonSet bp = b.Polygons;
                        t.Polygons = Geo(g => g.Difference(t.Polygons, bp));
                    }
                    else
                    {
                        break;
                    }
                }
            });
        }

        // ---- 按物体裁剪（SM 3109）----
        private void Trim(List<NormalSupportLayer> supports)
        {
            var nonEmpty = new List<NormalSupportLayer>();
            foreach (NormalSupportLayer l in supports)
            {
                if (l.Polygons.Count > 0 && l.PrintZNm >= (s.Raft?.ContactTopNm ?? 0) + EpsilonNm)
                {
                    nonEmpty.Add(l);
                }
            }

            ForEach(nonEmpty.Count, idx =>
            {
                NormalSupportLayer sl = nonEmpty[idx];
                long zThreshold = sl.BottomPrintZNm - s.BottomGapNm + EpsilonNm;
                int i = 0;
                while (i < _n && layers[i].TopNm < zThreshold)
                {
                    i++;
                }

                var trimming = new List<PolygonSet>();
                GeoWorkspace ws = _pool.Rent();
                try
                {
                    var g = new SupportGeo(ws, _ct);
                    for (; i < _n; i++)
                    {
                        NormalLayerInput ol = layers[i];
                        if (ol.BottomNm > sl.PrintZNm + s.TopGapNm - EpsilonNm)
                        {
                            break;
                        }

                        if (sl.Kind == NormalLayerKind.TopContact && i == sl.ObjectLayerAbove)
                        {
                            continue;
                        }

                        bool overlap = Overlap(sl, ol, 0);
                        PolygonSet tails = contacts.SharpTails[i];
                        for (int q = 0; q < ol.Lslices.Count; q++)
                        {
                            PolygonSet island = PolygonSet.Create([ol.Lslices[q]]);
                            bool tail = tails.Count > 0 && g.Intersect(island, tails).Count > 0;
                            long off = tail ? SharpTailXyGapNm : overlap ? s.XyNm : NoOverlapXyGapNm;
                            trimming.Add(g.Offset(island, off, JoinKind.Square, DefaultMiter));
                        }
                    }

                    // 厚桥（非零顶距）：继续向上，够得着的区域减去底桥面与悬垂墙（SM 3176）。
                    if (!s.ZeroGapTop && s.ThickBridges)
                    {
                        for (; i < _n; i++)
                        {
                            NormalLayerInput ol = layers[i];
                            bool someRegion = false;
                            IReadOnlyList<NormalBridgeRegion> regions = i < extra.Count ? extra[i].Bridges : [];
                            foreach (NormalBridgeRegion r in regions)
                            {
                                if (ol.TopNm - r.BridgingHeightNm > sl.PrintZNm + s.TopGapNm - EpsilonNm)
                                {
                                    break;
                                }

                                someRegion = true;
                                long off = Overlap(sl, ol, r.BridgingHeightNm) ? s.XyNm : NoOverlapXyGapNm;
                                trimming.Add(g.Offset(r.BottomBridge, off, JoinKind.Square, DefaultMiter));
                                foreach (NormalOverhangWall w in r.OverhangWalls)
                                {
                                    trimming.Add(OverhangWallArea(g, w, s.XyNm));
                                }
                            }

                            if (!someRegion)
                            {
                                break;
                            }
                        }
                    }

                    sl.Polygons = trimming.Count == 0 ? sl.Polygons : g.Difference(sl.Polygons, g.Union(trimming));
                }
                finally
                {
                    _pool.Return(ws);
                }
            });
        }

        // 支撑层与物体层 Z 是否重叠（SM 3130 is_layers_overlap）。
        private static bool Overlap(NormalSupportLayer sl, NormalLayerInput ol, long bridgingHeightNm)
        {
            if (Math.Abs(sl.PrintZNm - ol.TopNm) < EpsilonNm)
            {
                return true;
            }

            long lh = bridgingHeightNm > EpsilonNm ? bridgingHeightNm : ol.HeightNm;
            if (sl.PrintZNm < ol.TopNm && sl.PrintZNm > ol.TopNm - lh)
            {
                return true;
            }

            return sl.PrintZNm > ol.TopNm && sl.BottomZNm < ol.TopNm - EpsilonNm;
        }

        // 悬垂墙占地（SM 1173）：闭环 ⊕ e 减 ⊖ e 作环带，开线 ⊕ e（方角），e = 线宽 / 2 + xy 距。
        private static PolygonSet OverhangWallArea(SupportGeo g, NormalOverhangWall w, long xy)
        {
            long e = (w.WidthNm / 2) + xy;
            if (w.Closed)
            {
                if (w.Points.Length < 3)
                {
                    return PolygonSet.Empty;
                }

                PolygonSet ring = g.UnionRings([Ccw(w.Points)]);
                return g.Difference(g.Offset(ring, e, JoinKind.Square, DefaultMiter), g.Offset(ring, -e, JoinKind.Square, DefaultMiter));
            }

            return w.Points.Length < 2 ? PolygonSet.Empty : g.OffsetLine(w.Points, e);
        }

        private static Point2[] Ccw(Point2[] pts)
        {
            Int128 a2 = 0;
            for (int i = 0, j = pts.Length - 1; i < pts.Length; j = i++)
            {
                a2 += ((Int128)pts[j].X * pts[i].Y) - ((Int128)pts[i].X * pts[j].Y);
            }

            if (a2 >= 0)
            {
                return pts;
            }

            var r = (Point2[])pts.Clone();
            Array.Reverse(r);
            return r;
        }

        private void ForEach(int count, Action<int> body)
        {
            if (count == 0)
            {
                return;
            }

            var errors = new Exception?[count];
            Parallel.For(0, count, parallel, i =>
            {
                try
                {
                    body(i);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors[i] = ex;
                }
            });

            foreach (Exception? e in errors)
            {
                if (e is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw();
                }
            }
        }

        private PolygonSet Geo(Func<SupportGeo, PolygonSet> body)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                return body(new SupportGeo(ws, _ct));
            }
            finally
            {
                _pool.Return(ws);
            }
        }
    }
}
