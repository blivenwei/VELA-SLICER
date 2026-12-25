using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;
using LayerAreas = SlicerNet.Core.Support.SupportCommon.LayerAreas;

namespace SlicerNet.Core.Support;

internal static partial class NormalSupport
{
    /// <summary>
    /// 自由层高的组装。支撑层不在物体层网格上，不能按网格层号归位：
    /// 逐中间层按 Z 收集顶部 / 底部接触投影界面与过渡〔Lix SupportCommon.cpp〕；顶部接触、底部接触、中间层按 print_z 合层
    /// （相距 ≤ ε 并为一层，层厚取最小者，各块记住来源层厚）〔Lix SupportCommon.cpp generate_support_layers〕；
    /// 外部障碍、不重叠断言逐块按与该块 Z 区间 [print_z − 来源层厚, print_z] 有正长度重叠的物体层之并取。按原版行为自写，不翻译代码。
    /// </summary>
    private sealed class FreeAssembler
    {
        private readonly NormalLayersResult _r;
        private readonly ModelVolumes _v;
        private readonly LayerSet _grid;
        private readonly ObjectSettings _s;
        private readonly ParallelOptions _parallel;
        private readonly GeoWorkspacePool _pool = new();

        // 各顶部接触层（按区域对象）的接触环与扣除区（support_interface_loop_pattern）；不出环的接触层不在其中。
        private readonly Dictionary<PolygonSet, (List<Point2[]> Lines, PolygonSet Keepout)> _loops = new(ReferenceEqualityComparer.Instance);

        /// <summary>中间层各块（界面、过渡、基体）的 print_z 与区域：底部接触块的重叠层〔Lix 3bd21e04 SupportCommon.cpp〕。</summary>
        private readonly List<(long PrintZ, PolygonSet Region)> _interParts = [];

        internal FreeAssembler(NormalLayersResult r, ModelVolumes v, LayerSet grid, ObjectSettings s, ParallelOptions parallel)
        {
            _r = r;
            _v = v;
            _grid = grid;
            _s = s;
            _parallel = parallel;
        }

        /// <summary>合层来源：顶部接触、底部接触、中间层（界面 / 过渡 / 基体）。</summary>
        private enum Source
        {
            Intermediate,

            IntermediateUp,
            TopContact,
            BottomContact,
        }

        private sealed class Layer
        {
            public long PrintZNm;
            public long HeightNm;
            public List<(SupportAreaUse Use, long Height, PolygonSet Region, bool Bridging)> Parts = [];

            public SupportRaftKind BaseRaft;
            public SupportRaftKind InterfaceRaft;

            public bool TransitionUp;

            public long ContactOnlyBottomNm = -1;

            /// <summary>本层的顶部接触区（支撑熨烫的待熨烫区，SupportLayer.IronArea）。</summary>
            public List<PolygonSet> Top = [];

            public List<(long Height, List<Point2[]> Lines, PolygonSet Keepout)> Loops = [];
        }

        private PolygonSet Ops(Func<SupportGeo, PolygonSet> body)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                return body(new SupportGeo(ws, _parallel.CancellationToken));
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        internal List<SupportLayer> Run()
        {
            List<NormalSupportLayer> inter = _r.Base;
            var iface = new PolygonSet[inter.Count];
            var ifaceUse = new SupportAreaUse[inter.Count];
            var trans = new PolygonSet[inter.Count];
            var transUp = new bool[inter.Count];
            Interfaces(inter, iface, ifaceUse, trans, transUp);
            List<Layer> rafts = RaftLayers(inter, iface, trans);

            // 合层的来源：顶部接触（界面）、底部接触、中间层的界面 / 过渡 / 基体。
            var entries = new List<(long PrintZ, long BottomZ, long Height, SupportAreaUse Use, PolygonSet Region, Source Src)>();
            foreach (NormalSupportLayer t in _r.TopContacts)
            {
                entries.Add((t.PrintZNm, t.BottomPrintZNm, t.HeightNm, SupportAreaUse.Interface, t.Polygons, Source.TopContact));
            }

            foreach (NormalSupportLayer b in _r.BottomContacts)
            {
                entries.Add((b.PrintZNm, b.BottomPrintZNm, b.HeightNm, SupportAreaUse.BottomContact, b.Polygons, Source.BottomContact));
            }

            for (int i = 0; i < inter.Count; i++)
            {
                NormalSupportLayer l = inter[i];
                entries.Add((l.PrintZNm, l.BottomPrintZNm, l.HeightNm, ifaceUse[i], iface[i], Source.Intermediate));
                entries.Add((l.PrintZNm, l.BottomPrintZNm, l.HeightNm, SupportAreaUse.Transition, trans[i], transUp[i] ? Source.IntermediateUp : Source.Intermediate));
                entries.Add((l.PrintZNm, l.BottomPrintZNm, l.HeightNm, SupportAreaUse.Base, l.Polygons, Source.Intermediate));
            }

            entries.RemoveAll(static e => e.Region.Count == 0);
            foreach ((long z, _, _, _, PolygonSet r, Source src) in entries)
            {
                if (src is Source.Intermediate or Source.IntermediateUp)
                {
                    _interParts.Add((z, r));
                }
            }

            if (_s.InterfaceLoops && _s.Common.TopInterfaceLayers > 0)
            {
                // 接触环〔Lix 3bd21e04 SupportCommon.cpp〕：逐个顶部接触层按其区域与悬垂区生成，界面流线宽。
                List<NormalSupportLayer> tops = _r.TopContacts;
                var found = new (List<Point2[]> Lines, PolygonSet Keepout)?[tops.Count];
                long w = _s.Paths.InterfaceLineWidthNm;
                Parallel.For(0, tops.Count, _parallel, i => found[i] = tops[i].Polygons.Count > 0 ? ContactLoops.Generate(tops[i].Polygons, tops[i].OverhangPolygons, w) : null);
                for (int i = 0; i < tops.Count; i++)
                {
                    if (found[i] is { } f)
                    {
                        _loops[tops[i].Polygons] = f;
                    }
                }
            }

            (long, long, long, SupportAreaUse, PolygonSet, Source)[] sorted = [.. entries];
            Collections.StableSort.Sort(sorted, Comparer<(long PrintZ, long BottomZ, long Height, SupportAreaUse Use, PolygonSet Region, Source Src)>.Create(static (a, b) => a.PrintZ.CompareTo(b.PrintZ)));
            List<Layer> layers = Merge(sorted);
            if (rafts.Count > 0)
            {
                if (layers.Count > 0 && layers[0].PrintZNm <= rafts[^1].PrintZNm + EpsilonNm)
                {
                    throw new InvalidOperationException("normal support layer at print_z " + layers[0].PrintZNm.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " nm lies inside the raft (free layer heights; D-RFT-001)");
                }

                layers.InsertRange(0, rafts);
            }

            if (layers.Count == 0)
            {
                return [];
            }

            Parallel.For(0, layers.Count, _parallel, j => Precedence(layers[j]));
            Clean(layers);
            Slicing.RaftPlan? raft = _s.Contacts.Raft;
            bool firstAtBed = IsFirstLayer(layers[0]);
            if (firstAtBed && raft is not { Layers: > 1 })
            {
                Flange(layers[0]); // 多层筏的第 0 层是筏基（RaftLayers），单层筏照原版同一分支外扩筏接触层所在层
            }

            // 有筏时首层在物体之下，不按物体首层轮廓判（同步层高组装同口径）。
            bool First(int j) => firstAtBed && j == 0 && raft is null;
            Trimmed = SupportCommon.EnforceNoOverlap(layers.Count, j => Violates(layers[j], First(j)), j => Trim(layers[j], First(j)), j => layers[j].PrintZNm, _parallel);
            return Output(layers, firstAtBed);
        }

        /// <summary>不重叠断言在生产中削过的层（<see cref="Run"/> 写入；严格模式恒为空）。层号为合层后的序号，与断言报错用的同一编号。</summary>
        internal List<SupportOverlapTrim> Trimmed { get; private set; } = [];

        /// <summary>
        /// 多层筏的筏基层与筏界面层（筏接触层不在内，它是顶部接触，照常合层）〔Lix SupportCommon.cpp generate_raft_base〕：
        /// 取筏接触层、层底在筏界面层顶的最低界面 / 过渡 / 基体（柱子）；界面类外扩 0.5 mm 之并为筏界面，与柱子之并为筏基；
        /// 第 0 层再外扩 max(0, 首层外扩 − 0.5 mm)。与同步层高 <see cref="Assembler.Raft"/> 同一算法，只是来源按 Z 取。单层筏或无筏返回空表。
        /// </summary>
        private List<Layer> RaftLayers(List<NormalSupportLayer> inter, PolygonSet[] iface, PolygonSet[] trans)
        {
            if (_s.Contacts.Raft is not { Layers: > 1 } raft)
            {
                return [];
            }

            long ifaceTop = raft.InterfaceTopNm;
            PolygonSet contact = _r.TopContacts.Count > 0 && _r.TopContacts[0].PrintZNm <= Math.Max(raft.Tops[0], raft.ContactTopNm) + EpsilonNm
                ? _r.TopContacts[0].Polygons : PolygonSet.Empty;
            PolygonSet Lowest(Func<int, PolygonSet> of)
            {
                for (int i = 0; i < inter.Count; i++)
                {
                    if (of(i).Count > 0)
                    {
                        return inter[i].BottomZNm <= ifaceTop + EpsilonNm ? of(i) : PolygonSet.Empty;
                    }
                }

                return PolygonSet.Empty;
            }

            PolygonSet columns = Lowest(i => inter[i].Polygons);
            var parts = new List<PolygonSet>();
            foreach (PolygonSet p in (PolygonSet[])[contact, Lowest(i => iface[i]), Lowest(i => trans[i])])
            {
                if (p.Count > 0)
                {
                    parts.Add(Ops(g => g.Offset(p, Assembler.RaftInflateNm, JoinKind.Square, 2.0)));
                }
            }

            PolygonSet interfaces = parts.Count == 0 ? PolygonSet.Empty : Ops(g => g.Union(parts));
            PolygonSet baseArea = Ops(g => g.Union([columns, interfaces]));
            PolygonSet columnsOnly = interfaces.Count == 0 ? columns : Ops(g => g.Difference(columns, interfaces));
            long firstGrow = Math.Max(0, _s.Common.FirstLayerExpansionNm - Assembler.RaftInflateNm);
            var result = new List<Layer>(raft.Layers - 1);
            for (int k = 0; k < raft.Layers - 1; k++)
            {
                long bottom = k > 0 ? raft.Tops[k - 1] : 0;
                var layer = new Layer { PrintZNm = raft.Tops[k], HeightNm = raft.Tops[k] - bottom, BaseRaft = SupportRaftKind.Base };
                PolygonSet b = baseArea, i = PolygonSet.Empty;
                if (k == 0)
                {
                    b = firstGrow > 0 && baseArea.Count > 0 ? Ops(g => g.Offset(baseArea, firstGrow, JoinKind.Miter, 3.0)) : baseArea;
                    layer.BaseRaft = SupportRaftKind.FirstLayer;
                }
                else if (k >= raft.BaseLayers)
                {
                    i = interfaces;
                    b = columnsOnly;
                    layer.InterfaceRaft = SupportRaftKind.Interface;
                }

                if (i.Count > 0)
                {
                    layer.Parts.Add((SupportAreaUse.Interface, layer.HeightNm, i, false));
                }

                if (b.Count > 0)
                {
                    layer.Parts.Add((SupportAreaUse.Base, layer.HeightNm, b, false));
                }

                result.Add(layer);
            }

            return result;
        }

        // 逐中间层按 Z 收集（原版普通支撑窗口）。结果写入 iface / trans，并从中间层基体中减去。
        private void Interfaces(List<NormalSupportLayer> inter, PolygonSet[] iface, SupportAreaUse[] ifaceUse, PolygonSet[] trans, bool[] transUp)
        {
            CommonSupportParameters c = _s.Common;
            int nTop = c.TopInterfaceLayers, nBot = c.BottomInterfaceLayers, n = inter.Count;
            for (int i = 0; i < n; i++)
            {
                iface[i] = PolygonSet.Empty;
                trans[i] = PolygonSet.Empty;
                ifaceUse[i] = SupportAreaUse.Interface;
            }

            if (n == 0 || nTop + nBot == 0)
            {
                return;
            }

            int onlyTop = nTop > 0 ? nTop - 1 : 0;
            int baseTop = nTop > 0 ? c.TopTransitionLayers : 0;
            int numTop = onlyTop + baseTop;
            int numBot = nBot > 0 ? nBot - 1 : 0;
            int baseBot = Math.Min(c.BottomTransitionLayers, numBot);
            int onlyBot = numBot - baseBot;
            List<NormalSupportLayer> top = _r.TopContacts, bottom = _r.BottomContacts;
            bool snug = _s.Contacts.Snug;
            long spacing = c.InterfaceFlowSpacingNm, mirTop = InterfaceMirror(spacing, c.TopInterfaceDensity), mirBot = InterfaceMirror(spacing, c.BottomInterfaceDensity);
            PolygonSet Regularize(SupportGeo g, List<PolygonSet> parts, long mirror) => RegularizeInterface(g, parts, snug, spacing, mirror);
            Parallel.For(0, n, _parallel, i =>
            {
                NormalSupportLayer l = inter[i];
                var topI = new List<PolygonSet>();
                var topT = new List<PolygonSet>();
                var botI = new List<PolygonSet>();
                var botT = new List<PolygonSet>();
                if (numTop > 0)
                {
                    long topZ = inter[Math.Min(n - 1, i + numTop - 1)].PrintZNm;
                    long topIfZ = baseTop == 0 ? long.MaxValue : onlyTop == 0 ? long.MinValue : inter[Math.Min(n - 1, i + onlyTop - 1)].PrintZNm;
                    for (int t = First(top, l.PrintZNm, static x => x.PrintZNm); t < top.Count; t++)
                    {
                        NormalSupportLayer tc = top[t];
                        if (tc.BottomZNm - EpsilonNm > topZ)
                        {
                            break;
                        }

                        // snug 投影整片悬垂（同同步层高，见 Build）。
                        PolygonSet src = snug ? tc.OverhangPolygons : tc.Polygons;
                        if (src.Count > 0)
                        {
                            (tc.BottomZNm - EpsilonNm > topIfZ ? topT : topI).Add(src);
                        }
                    }
                }

                if (numBot > 0)
                {
                    long botZ = inter[Math.Max(0, i - numBot + 1)].BottomZNm;
                    long botIfZ = baseBot == 0 ? long.MinValue : onlyBot == 0 ? long.MaxValue : inter[Math.Max(0, i - onlyBot)].BottomZNm;
                    for (int b = First(bottom, botZ - EpsilonNm, static x => x.PrintZNm); b < bottom.Count; b++)
                    {
                        NormalSupportLayer bc = bottom[b];
                        if (bc.PrintZNm - EpsilonNm > l.BottomZNm)
                        {
                            break;
                        }

                        if (bc.Polygons.Count > 0)
                        {
                            (bc.PrintZNm - EpsilonNm > botIfZ ? botI : botT).Add(bc.Polygons);
                        }
                    }
                }

                PolygonSet b0 = l.Polygons;
                if (topI.Count + botI.Count > 0)
                {
                    PolygonSet x = Ops(g => g.Intersect(g.Union([Regularize(g, botI, mirBot), Regularize(g, topI, mirTop)]), b0));
                    iface[i] = x;
                    ifaceUse[i] = topI.Count > 0 ? SupportAreaUse.Interface : SupportAreaUse.BottomContact;
                    b0 = Ops(g => g.Difference(b0, x));
                }

                if (topT.Count + botT.Count > 0)
                {
                    PolygonSet x = Ops(g => g.Intersect(g.Union([Regularize(g, botT, mirBot), Regularize(g, topT, mirTop)]), b0));
                    trans[i] = x;
                    b0 = Ops(g => g.Difference(b0, x));
                    transUp[i] = baseTop > 1 && x.Count > 0 && TouchesContact(top, inter[Math.Min(n - 1, i + onlyTop)].PrintZNm, x);
                }

                l.Polygons = b0;
            });
        }

        // 顶部过渡层有 2 层时的 up 判定：有层底 ≈ contactBottomZ（0.01 mm 内）且与过渡区相交的顶部接触，即紧贴界面的那层过渡〔Lix SupportCommon.cpp〕。
        private bool TouchesContact(List<NormalSupportLayer> top, long contactBottomZ, PolygonSet transition)
        {
            for (int t = First(top, contactBottomZ - UpZToleranceNm, static x => x.PrintZNm); t < top.Count; t++)
            {
                NormalSupportLayer tc = top[t];
                if (Math.Abs(tc.BottomZNm - contactBottomZ) <= UpZToleranceNm && tc.Polygons.Count > 0 && Ops(g => g.Intersect(tc.Polygons, transition)).Count > 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static int First(List<NormalSupportLayer> list, long z, Func<NormalSupportLayer, long> key)
        {
            int lo = 0, hi = list.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (key(list[mid]) < z)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }

        // 相距 ≤ ε 的并为一层（以该段最低者的 print_z 为层 Z）；层厚取最小；同用途同层厚的块合并。
        private List<Layer> Merge((long PrintZ, long BottomZ, long Height, SupportAreaUse Use, PolygonSet Region, Source Src)[] sorted)
        {
            var spans = new List<(int Start, int End)>();
            for (int i = 0; i < sorted.Length;)
            {
                int j = i + 1;
                long zmax = sorted[i].PrintZ + EpsilonNm;
                while (j < sorted.Length && sorted[j].PrintZ <= zmax)
                {
                    j++;
                }

                spans.Add((i, j));
                i = j;
            }

            var layers = new Layer[spans.Count];
            Parallel.For(0, spans.Count, _parallel, s =>
            {
                (int start, int end) = spans[s];
                var layer = new Layer { PrintZNm = sorted[start].PrintZ, HeightNm = long.MaxValue };
                // 原版同层合并〔Lix SupportCommon.cpp〕：顶部接触并入同层界面（不论界面来自顶部还是底部投影）；顶 / 底界面都开时底部接触再并入顶部接触。
                // 均要求 could_merge：层厚差 < ε、bridging 相同（顶部接触与中间层不按桥接，底部接触在非零底距且 thick_bridges 时按桥接）。并入的块按顶部接触（界面）出线。
                CommonSupportParameters c = _s.Common;
                bool bottomBridging = !_s.Layers.ZeroGapBottom && _s.Layers.ThickBridges;
                var topHeights = new List<long>();
                for (int u = start; u < end; u++)
                {
                    if (sorted[u].Src == Source.TopContact && c.TopInterfaceLayers > 0)
                    {
                        topHeights.Add(sorted[u].Height);
                    }
                }

                // 原版只有顶部接触的层：同 print_z 的接触 / 界面类层全是顶部接触（空块已在 Run 去掉）。
                int topContacts = 0, interfaces = 0;
                long topBottom = 0;
                for (int u = start; u < end; u++)
                {
                    (_, long bottomZ, _, SupportAreaUse use, _, Source src) = sorted[u];
                    if (src == Source.TopContact)
                    {
                        topContacts++;
                        topBottom = bottomZ;
                        if (_s.Paths.Ironing is not null && c.TopInterfaceLayers > 0)
                        {
                            layer.Top.Add(sorted[u].Region); // 原版顶部接触层的区域，与界面合并之前
                        }
                    }

                    if (src != Source.Intermediate || use != SupportAreaUse.Base)
                    {
                        interfaces++;
                    }
                }

                if (topContacts > 0 && topContacts == interfaces)
                {
                    layer.ContactOnlyBottomNm = topBottom;
                }

                var groups = new List<(SupportAreaUse Use, long Height, bool Bridging, List<PolygonSet> Parts, List<PolygonSet> Late)>();
                var groupLoops = new List<(List<Point2[]> Lines, List<PolygonSet> Keepout, List<PolygonSet> Others)>();
                for (int u = start; u < end; u++)
                {
                    (_, _, long height, SupportAreaUse use, PolygonSet region, Source src) = sorted[u];
                    layer.TransitionUp |= src == Source.IntermediateUp;
                    bool late = false;
                    int ti = use == SupportAreaUse.BottomContact ? topHeights.FindIndex(th => Math.Abs(th - height) < EpsilonNm) : -1;
                    if (ti >= 0 && (src == Source.Intermediate || (c.BottomInterfaceLayers > 0 && !bottomBridging)))
                    {
                        use = SupportAreaUse.Interface;
                        height = topHeights[ti];
                        late = src == Source.BottomContact; // 底部接触在界面之后并入（原版第二次 merge，各自 union_safety_offset）
                    }

                    // 没有底部界面层且基体与界面可合并时，同厚、不按桥接的底部接触并入基体（原版 base_layer.merge，union_safety_offset）。
                    if (src == Source.BottomContact && use == SupportAreaUse.BottomContact && c.BottomInterfaceLayers == 0 && c.CanMergeBaseAndInterface && !bottomBridging
                        && BaseHeight(sorted, start, end, height) is long baseHeight)
                    {
                        use = SupportAreaUse.Base;
                        height = baseHeight; // 按基体的层厚并组（与顶部接触并组同法）
                        late = true;
                    }

                    if (height <= 0)
                    {
                        throw new InvalidOperationException("normal support layer at print_z " + sorted[u].PrintZ.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm has no layer height (D-SUP-003 3.5a)");
                    }

                    layer.HeightNm = Math.Min(layer.HeightNm, height);

                    // 底部接触层本身（非零底距且 thick_bridges）按桥接截面出线，不与投影来的底部界面并组。
                    bool bridgingPart = src == Source.BottomContact && use == SupportAreaUse.BottomContact && bottomBridging;
                    int gi = groups.FindIndex(x => x.Use == use && x.Height == height && x.Bridging == bridgingPart);
                    if (gi < 0)
                    {
                        groups.Add((use, height, bridgingPart, late ? [] : [region], late ? [region] : []));
                        groupLoops.Add(([], [], []));
                        gi = groups.Count - 1;
                    }
                    else
                    {
                        (late ? groups[gi].Late : groups[gi].Parts).Add(region);
                    }

                    // 接触环只裁接触层自己的待出线区；同组并入的其余块照常填充。
                    if (src == Source.TopContact && _loops.TryGetValue(region, out (List<Point2[]> Lines, PolygonSet Keepout) lp))
                    {
                        groupLoops[gi].Lines.AddRange(lp.Lines);
                        groupLoops[gi].Keepout.Add(lp.Keepout);
                    }
                    else
                    {
                        groupLoops[gi].Others.Add(region);
                    }
                }

                for (int gi = 0; gi < groups.Count; gi++)
                {
                    (List<Point2[]> lines, List<PolygonSet> keep, List<PolygonSet> rest) = groupLoops[gi];
                    if (lines.Count > 0 && groups[gi].Use == SupportAreaUse.Interface)
                    {
                        PolygonSet keepout = Ops(g => rest.Count == 0 ? g.Union(keep) : g.Difference(g.Union(keep), g.Union(rest)));
                        layer.Loops.Add((groups[gi].Height, lines, keepout));
                    }
                }

                foreach ((SupportAreaUse use, long height, bool bridgingPart, List<PolygonSet> parts, List<PolygonSet> lateParts) in groups)
                {
                    if (lateParts.Count > 0)
                    {
                        PolygonSet first = parts.Count == 1 ? parts[0] : Ops(g => g.Offset(g.Union(parts), SupportCommon.MergeSafetyOffsetNm, JoinKind.Miter, 3.0));
                        lateParts.Insert(0, first);
                        layer.Parts.Add((use, height, Ops(g => g.Offset(g.Union(lateParts), SupportCommon.MergeSafetyOffsetNm, JoinKind.Miter, 3.0)), bridgingPart));
                        continue;
                    }

                    // 同层同高的接触与界面合并出线（原版 merge 的 union_safety_offset）；基体、过渡只来自中间层，照常求并。
                    layer.Parts.Add((use, height, parts.Count == 1 ? parts[0]
                        : use is SupportAreaUse.Interface or SupportAreaUse.BottomContact ? Ops(g => g.Offset(g.Union(parts), SupportCommon.MergeSafetyOffsetNm, JoinKind.Miter, 3.0))
                        : Ops(g => g.Union(parts)), bridgingPart));
                }

                layers[s] = layer;
            });

            return [.. layers];
        }

        // 合层中同厚（差 < ε）的中间层基体块的层厚；没有时为 null。
        private static long? BaseHeight((long PrintZ, long BottomZ, long Height, SupportAreaUse Use, PolygonSet Region, Source Src)[] sorted, int start, int end, long height)
        {
            for (int u = start; u < end; u++)
            {
                if (sorted[u].Src == Source.Intermediate && sorted[u].Use == SupportAreaUse.Base && Math.Abs(sorted[u].Height - height) < EpsilonNm)
                {
                    return sorted[u].Height;
                }
            }

            return null;
        }

        // 同层同厚的界面与底部接触互裁〔Lix 3bd21e04 SupportCommon.cpp，只在 could_merge（层厚差 < ε、bridging 相同）时〕：
        // 只有底部界面层、没有顶部界面层时界面让出底部接触，否则底部接触让出界面（顶底都有界面层时同厚的已在合层时并组）。
        // 基体、过渡不被裁（原版自由层高出线时不裁，上游中间层已扣过接触与界面）；层厚不同的块各自出线，重叠处由 Z 重叠调制降层厚。
        // 例外（安全，比原版多裁）：未并入基体的同厚底部接触仍从基体扣掉。原版此时两块都出线（不同耗材），我方可合并判定未含原版“不在意”耗材一款，扣掉以免同厚重叠多挤。
        private void Precedence(Layer layer)
        {
            CommonSupportParameters c = _s.Common;
            bool interfaceYields = c.TopInterfaceLayers == 0 && c.BottomInterfaceLayers > 0;
            SupportAreaUse cutUse = interfaceYields ? SupportAreaUse.Interface : SupportAreaUse.BottomContact;
            SupportAreaUse byUse = interfaceYields ? SupportAreaUse.BottomContact : SupportAreaUse.Interface;
            for (int p = 0; p < layer.Parts.Count; p++)
            {
                (SupportAreaUse u, long h, PolygonSet r, bool b) = layer.Parts[p];
                if (u != cutUse)
                {
                    continue;
                }

                var by = new List<PolygonSet>();
                foreach ((SupportAreaUse u2, long h2, PolygonSet r2, bool b2) in layer.Parts)
                {
                    if (u2 == byUse && Math.Abs(h2 - h) < EpsilonNm && b2 == b)
                    {
                        by.Add(r2);
                    }
                }

                if (by.Count > 0)
                {
                    layer.Parts[p] = (u, h, Ops(g => g.Difference(r, g.Union(by))), b);
                }
            }

            for (int p = 0; p < layer.Parts.Count; p++)
            {
                (SupportAreaUse u, long h, PolygonSet r, bool b) = layer.Parts[p];
                if (u != SupportAreaUse.Base)
                {
                    continue;
                }

                var by = new List<PolygonSet>();
                foreach ((SupportAreaUse u2, long h2, PolygonSet r2, bool _) in layer.Parts)
                {
                    if (u2 == SupportAreaUse.BottomContact && Math.Abs(h2 - h) < EpsilonNm)
                    {
                        by.Add(r2);
                    }
                }

                if (by.Count > 0)
                {
                    layer.Parts[p] = (u, h, Ops(g => g.Difference(r, g.Union(by))), b);
                }
            }

            layer.Parts.RemoveAll(static p => p.Region.Count == 0);
        }

        // 一块的物体层：与 [print_z − 来源层厚, print_z] 有正长度重叠（≥ 1 nm，不按 ε 收窄）的物体层。
        // 含 print_z 的物体层都在内，同层每块都与喷嘴所在高度的全部物体层比过；只在一个平面相接的不算（零间隙贴合）。
        private int[] ObjectLayersOf(long printZ, long height)
        {
            long lo = printZ - height, hi = printZ;
            var ks = new List<int>();
            for (int k = 0; k < _grid.Count; k++)
            {
                LayerSpec spec = _grid[k];
                if (spec.TopNm > lo && spec.BottomNm < hi)
                {
                    ks.Add(k);
                }
            }

            return [.. ks];
        }

        // 一块的外部障碍取哪些物体层：同 ObjectLayersOf；有筏时物体之下的层（筏层等）取物体第 0 层（同同步层高 Assembler.External）。
        private int[] ExternalLayersOf(long printZ, long height)
        {
            int[] ks = ObjectLayersOf(printZ, height);
            return ks.Length == 0 && _s.Contacts.Raft is not null && _grid.Count > 0 && printZ <= _grid[0].BottomNm + EpsilonNm ? [0] : ks;
        }

        // 同层各块按来源层厚分组（同层厚同区间）。
        private static List<long> Heights(Layer layer)
        {
            var hs = new List<long>();
            foreach ((SupportAreaUse _, long h, PolygonSet _, bool _) in layer.Parts)
            {
                if (!hs.Contains(h))
                {
                    hs.Add(h);
                }
            }

            return hs;
        }

        // 有筏时首层为筏第 0 层（层顶 = 首层高），否则为物体第 0 层。
        private bool IsFirstLayer(Layer layer) => _s.Contacts.Raft is { } raft ? Math.Abs(layer.PrintZNm - raft.Tops[0]) <= EpsilonNm
            : _grid.Count > 0 && Math.Abs(layer.PrintZNm - _grid[0].TopNm) <= EpsilonNm;

        private PolygonSet UnionOver(int[] ks, Func<int, PolygonSet> of)
        {
            var parts = new List<PolygonSet>(ks.Length);
            foreach (int k in ks)
            {
                PolygonSet p = of(k);
                if (p.Count > 0)
                {
                    parts.Add(p);
                }
            }

            return parts.Count == 0 ? PolygonSet.Empty : parts.Count == 1 ? parts[0] : Ops(g => g.Union(parts));
        }

        /// <summary>各块减去外部障碍，取该块 Z 区间相交物体层的外部障碍之并。</summary>
        private void Clean(List<Layer> layers)
        {
            Parallel.For(0, layers.Count, _parallel, j =>
            {
                Layer layer = layers[j];
                foreach (long height in Heights(layer))
                {
                    PolygonSet ext = UnionOver(ExternalLayersOf(layer.PrintZNm, height), _v.ExternalObstacle);
                    if (ext.Count == 0)
                    {
                        continue;
                    }

                    for (int p = 0; p < layer.Parts.Count; p++)
                    {
                        (SupportAreaUse u, long h, PolygonSet r, bool b) = layer.Parts[p];
                        if (h == height)
                        {
                            layer.Parts[p] = (u, h, Ops(g => g.Difference(r, ext)), b);
                        }
                    }

                    for (int p = 0; p < layer.Loops.Count; p++)
                    {
                        (long h, List<Point2[]> lines, PolygonSet keepout) = layer.Loops[p];
                        if (h == height)
                        {
                            GeoWorkspace ws = _pool.Rent();
                            try
                            {
                                layer.Loops[p] = (h, new SupportGeo(ws, _parallel.CancellationToken).Infill.ClipLinesOutside(lines, ext), keepout);
                            }
                            finally
                            {
                                _pool.Return(ws);
                            }
                        }
                    }
                }

                layer.Parts.RemoveAll(static p => p.Region.Count == 0);
            });
        }

        /// <summary>首层法兰（与同步层高同一函数 <see cref="SupportCommon.Flange"/>）：首层各块的来源都是首层层厚，合成一层后外扩、扣除，再拆回。</summary>
        private void Flange(Layer layer)
        {
            var a = new LayerAreas();
            foreach ((SupportAreaUse u, long h, PolygonSet r, bool _) in layer.Parts)
            {
                if (h != layer.HeightNm)
                {
                    throw new InvalidOperationException("normal support first layer mixes layer heights (D-SUP-003 3.5a)");
                }

                a.Set(u, a.Get(u).Count == 0 ? r : Ops(g => g.Union([a.Get(u), r])));
            }

            PolygonSet outline = _v.ModelOutline(0);
            long gap = Math.Max(0, _s.Common.FirstLayerGapNm);
            PolygonSet trim = Ops(g => g.Union([g.Offset(outline, gap, JoinKind.Square, 2.0), _v.ExternalObstacle(0), _v.Blocker(0)]));
            PolygonSet brim = _s.Contacts.Raft is null ? SupportCommon.BrimZone(outline, _s.Brim, _s.BrimObjectGapNm, Ops) : PolygonSet.Empty; // 有筏时物体无 brim
            SupportCommon.Flange(a, trim, brim, _s.Common.FirstLayerExpansionNm, _s.Common.FirstLayerLineWidthNm, TreeShaping.RemoveTiny, Ops);
            if (brim.Count > 0)
            {
                for (int p = 0; p < layer.Loops.Count; p++)
                {
                    (long h, List<Point2[]> lines, PolygonSet keepout) = layer.Loops[p];
                    layer.Loops[p] = (h, ClipLoops(_pool, lines, brim, inside: false, _parallel.CancellationToken), keepout); // 接触环同样不进 brim 保留区
                }
            }
            layer.Parts.Clear();
            foreach (SupportAreaUse u in SupportCommon.Uses)
            {
                if (a.Get(u).Count > 0)
                {
                    layer.Parts.Add((u, layer.HeightNm, a.Get(u), false));
                }
            }
        }

        // 断言的障碍（一层里来源层厚为 height 的各块）：该块 Z 区间相交各物体层轮廓之并 ⊕ xy（方角；首层取 min(首层间隙, xy)）∪ 外部障碍。
        private PolygonSet Body(Layer layer, long height, bool first)
        {
            long xy = SupportCommon.AssertClearanceNm(first, _s.Common.FirstLayerGapNm, _s.AssertXyNm);
            int[] ks = first ? [0] : ObjectLayersOf(layer.PrintZNm, height);
            PolygonSet outline = UnionOver(ks, _v.ModelOutline);
            PolygonSet ext = UnionOver(first ? ks : ExternalLayersOf(layer.PrintZNm, height), _v.ExternalObstacle);
            return Ops(g => g.Union([g.Offset(outline, xy, JoinKind.Square, 2.0), ext]));
        }

        // 不重叠断言：逐块（按来源层厚分组）与 Body 按 5 µm 容差不重叠。严格模式（测试 / CI）违例即抛（失败 70）；生产中交给 Trim（ADR-057 4.2）。
        private bool Violates(Layer layer, bool first)
        {
            foreach (long height in Heights(layer))
            {
                var a = new LayerAreas();
                foreach ((SupportAreaUse u, long h, PolygonSet r, bool _) in layer.Parts)
                {
                    if (h == height)
                    {
                        a.Set(u, a.Get(u).Count == 0 ? r : Ops(g => g.Union([a.Get(u), r])));
                    }
                }

                PolygonSet body = Body(layer, height, first);
                if (SupportCommon.LayerOverlaps(a, first, body, () => body, body, null, null, OrganicSupportSettings.OverlapToleranceNm))
                {
                    return true;
                }
            }

            return false;
        }

        // 生产中的违例层：各块与接触环（另算的线）按来源层厚分组，减去断言判它的同一份障碍。返回削掉的面积（nm²）。
        private double Trim(Layer layer, bool first)
        {
            double removed = 0;
            foreach (long height in Heights(layer))
            {
                PolygonSet body = Body(layer, height, first);
                if (body.Count == 0)
                {
                    continue;
                }

                for (int p = 0; p < layer.Parts.Count; p++)
                {
                    (SupportAreaUse u, long h, PolygonSet r, bool b) = layer.Parts[p];
                    if (h == height)
                    {
                        PolygonSet kept = SupportCommon.Cut(r, body, Ops);
                        removed += TreeGeometry.Area(r) - TreeGeometry.Area(kept);
                        layer.Parts[p] = (u, h, kept, b);
                    }
                }

                for (int p = 0; p < layer.Loops.Count; p++)
                {
                    (long h, List<Point2[]> lines, PolygonSet keepout) = layer.Loops[p];
                    if (h == height)
                    {
                        layer.Loops[p] = (h, ClipLoops(_pool, lines, body, inside: false, _parallel.CancellationToken), keepout);
                    }
                }
            }

            layer.Parts.RemoveAll(static p => p.Region.Count == 0);
            return removed;
        }

        // 支撑层（只含非空层）；ObjectLayer 为支撑层序号（最低层不在首层时从 1 起），各块带来源层厚。
        private List<SupportLayer> Output(List<Layer> layers, bool firstAtBed)
        {
            var result = new List<SupportLayer>(layers.Count);
            int offset = 0;
            Slicing.RaftPlan? raft = _s.Contacts.Raft;
            if (raft is not null)
            {
                // 筏接触层按筏界面出线（单层筏也是）。
                foreach (Layer layer in layers)
                {
                    if (Math.Abs(layer.PrintZNm - raft.ContactTopNm) <= EpsilonNm)
                    {
                        layer.InterfaceRaft = SupportRaftKind.Contact;
                    }
                }
            }

            for (int j = 0; j < layers.Count; j++)
            {
                Layer layer = layers[j];
                if (layer.Parts.Count == 0)
                {
                    continue;
                }

                var areas = new List<SupportArea>();
                foreach (SupportAreaUse use in SupportCommon.Uses)
                {
                    foreach ((SupportAreaUse u, long h, PolygonSet r, bool b) in layer.Parts)
                    {
                        if (u == use)
                        {
                            FilamentId? f = u is SupportAreaUse.Base or SupportAreaUse.Transition ? _s.BaseFilament : _s.InterfaceFilamentId;
                            SupportRaftKind kind = u == SupportAreaUse.Base ? layer.BaseRaft : u == SupportAreaUse.Interface ? layer.InterfaceRaft : SupportRaftKind.None;
                            var area = new SupportArea(u, r, f)
                            {
                                HeightNm = h, Bridging = b, Raft = kind, TransitionUp = u == SupportAreaUse.Transition && layer.TransitionUp,
                                Overlaps = kind == SupportRaftKind.None ? OverlapsOf(layer.PrintZNm, layer.PrintZNm - h, u == SupportAreaUse.BottomContact) : [],
                            };
                            int li = u == SupportAreaUse.Interface ? layer.Loops.FindIndex(x => x.Height == h) : -1;
                            if (li >= 0)
                            {
                                area = area with { ContactLoops = layer.Loops[li].Lines, FillKeepout = layer.Loops[li].Keepout };
                                layer.Loops.RemoveAt(li); // 同层同厚的界面块只有一块；调厚拆出的块不重复出环
                            }

                            // 筏接触层与上面各块的 Z 重叠照原版只在出线时调厚（筏接触层在顶部接触层表里，OverlapsOf 已收入），不先切区域〔Lix 3bd21e04 SupportCommon.cpp
                            // modulate_extrusion_by_overlapping_layers〕。
                            areas.Add(area);
                        }
                    }
                }

                // 序号只计保留下来的层（原版支撑层表只有非空层）；最低保留层不在首层时从 1 起，使 0 只表示首层。
                if (result.Count == 0)
                {
                    offset = firstAtBed && j == 0 ? 0 : 1;
                }

                result.Add(new SupportLayer(result.Count + offset, layer.PrintZNm, layer.HeightNm, areas)
                {
                    ContactOnlyBottomNm = layer.ContactOnlyBottomNm >= 0 ? layer.ContactOnlyBottomNm : null,
                    IronArea = layer.Top.Count == 0 ? PolygonSet.Empty : layer.Top.Count == 1 ? layer.Top[0] : Ops(g => g.Union(layer.Top)),
                });
            }

            return result;
        }

        /// <summary>
        /// 与一块（本层 <paramref name="printZ"/>、块层底 <paramref name="bottomZ"/>）Z 范围重叠的较低支撑层，按 print_z 降序〔Lix 3bd21e04 SupportCommon.cpp〕：
        /// print_z 在 (层底 + ε, 本层 print_z − ε) 内的顶部接触层；底部接触块另加中间层的各块。出线时按它们裁开路径、降层厚（<see cref="SupportArea.Overlaps"/>）。
        /// </summary>
        private List<SupportOverlap> OverlapsOf(long printZ, long bottomZ, bool bottomContact)
        {
            var list = new List<SupportOverlap>();
            void Add(long z, PolygonSet r)
            {
                if (z > bottomZ + EpsilonNm && z < printZ - EpsilonNm && r.Count > 0)
                {
                    list.Add(new SupportOverlap(r, z));
                }
            }

            foreach (NormalSupportLayer t in _r.TopContacts)
            {
                Add(t.PrintZNm, t.Polygons);
            }

            if (bottomContact)
            {
                foreach ((long z, PolygonSet r) in _interParts)
                {
                    Add(z, r);
                }
            }

            // 原版按 print_z 升序排好后从最高的一层起裁（stable_sort）。
            Collections.StableSort.Sort(list, Comparer<SupportOverlap>.Create(static (a, b) => b.PrintZNm.CompareTo(a.PrintZNm)));
            return list;
        }

    }
}
