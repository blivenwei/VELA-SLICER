using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;
using LayerAreas = SlicerNet.Core.Support.SupportCommon.LayerAreas;

namespace SlicerNet.Core.Support;

/// <summary>
/// 有机树第 5 步的逐层组装〔Lix：TreeSupport3D.cpp、SupportCommon.cpp〕：基体、顶部接触与界面、过渡层、底部接触与底部界面（最低一片照原版不出线）、首层法兰、brim 区与碰撞扣除；随后做不重叠断言（测试 / CI 失败 70；生产中削掉重叠后继续，ADR-057 4.2）。
/// 照原版不做悬空删除；按原版阶段级行为自写，不逐函数对照、不翻译代码。坐标为参照实例的任务坐标，平移复用由调用方做。
/// </summary>
internal static partial class SupportAssembly
{
    internal static readonly SupportAreaUse[] Uses = SupportCommon.Uses;

    /// <summary>组装一个复用组（参照实例坐标）：成形结果 + S4 顶盖 → 每层四种用途；首层法兰；扣碰撞；不重叠断言。<paramref name="layer0Body"/>：第 0 层基体在首层法兰外扩之前的区域（有筏或无第 0 层时为空），
    /// 供出线前只扣法兰外扩出的部分。<paramref name="trimmed"/>：不重叠断言在生产中削过的层（严格模式恒为空）。</summary>
    internal static List<SupportLayer> Assemble(
        TreeGrowthResult trees, TreeShaping.Shaped shaped, ModelVolumes v, LayerSet grid, OrganicSupportSettings s, ParallelOptions parallel, out PolygonSet layer0Body,
        out List<SupportOverlapTrim> trimmed, SafetyObstacles? obstacles = null)
    {
        var a = new Assembler(trees, shaped, v, grid, s, parallel, obstacles);
        a.Build();
        if (s.Bambu)
        {
            a.BambuBedInterfaceToBase();
        }

        a.Clean();
        a.Flange();
        trimmed = a.AssertSafe();
        layer0Body = a.Layer0Body;
        return a.Output();
    }

    /// <summary>
    /// 一块支撑区域的出线足迹估计（S5 尚未出线，作跨实例检查的代用）：树身（default 写法，非首层）为一圈周边：open(I, l/2) − (I ⊖ l)，双圈时另加内圈；放不下一圈周边的窄条足迹为空；
    /// 其余按整片 open(I, l/2) 估计。S6 出线后须以实际路径足迹重做检查（终判）。
    /// </summary>
    internal static PolygonSet Footprint(SupportGeo g, PolygonSet piece, SupportAreaUse use, int layer, long topNm, OrganicSupportSettings s)
    {
        long l = layer == 0 ? Math.Max(1, s.Common.FirstLayerLineWidthNm)
            : use is SupportAreaUse.Interface or SupportAreaUse.BottomContact ? s.Common.InterfaceLineWidthNm : s.Common.LineWidthNm;
        PolygonSet open = Open(g, piece, l);
        if (open.Count == 0 || use != SupportAreaUse.Base || layer == 0 || s.BaseHasFill)
        {
            return open;
        }

        PolygonSet ring = g.Difference(open, g.Offset(piece, -l, JoinKind.Round, 3.0, 1000));
        bool doubleWall = topNm > OrganicSupportSettings.DoubleWallHeightNm || TreeGeometry.Area(piece) / 1e12 > s.Common.DoubleWallAreaMm2;
        if (doubleWall)
        {
            PolygonSet inner = g.Offset(g.Offset(piece, -(3 * l / 2), JoinKind.Round, 3.0, 1000), l / 2, JoinKind.Round, 3.0, 1000);
            PolygonSet innerOpen = Open(g, inner, l);
            if (innerOpen.Count > 0)
            {
                ring = g.Union([ring, g.Difference(innerOpen, g.Offset(inner, -l, JoinKind.Round, 3.0, 1000))]);
            }
        }

        return ring;
    }

    private static PolygonSet Open(SupportGeo g, PolygonSet x, long l)
    {
        PolygonSet inset = g.Offset(x, -(l / 2), JoinKind.Round, 3.0, 1000);
        return inset.Count == 0 ? PolygonSet.Empty : g.Offset(inset, l / 2, JoinKind.Round, 3.0, 1000);
    }

    /// <summary>不重叠断言中只取决于模型的障碍：本体轮廓 ⊕ xy_min 并外部障碍（body）、再并轮廓间隙（all），及两者的 Inset。生长结束后由后台任务按层号递增预算；断言时未算完或预算出错的层照现行当场求（同一函数、同一输入）。
    /// 并行度 1 时不预算。</summary>
    internal sealed class SafetyObstacles
    {
        private readonly Entry?[] _layers;
        private readonly Task? _task;
        private volatile bool _stopped;

        internal SafetyObstacles(ModelVolumes v, OrganicSupportSettings s, ParallelOptions parallel)
        {
            _layers = new Entry?[v.LayerCount];
            if (parallel.MaxDegreeOfParallelism == 1)
            {
                return;
            }

            CancellationToken ct = parallel.CancellationToken;
            _task = Task.Run(() =>
            {
                var pool = new GeoWorkspacePool();
                long tol = OrganicSupportSettings.OverlapToleranceNm;
                for (int layer = 0; layer < _layers.Length && !_stopped && !ct.IsCancellationRequested; layer++)
                {
                    GeoWorkspace ws = pool.Rent();
                    // 预算算到哪层随调度而定、单线程不算：其中的 Clipper1 退回挂起，断言取用时才计。
                    using Geo.Region.Clipper.Clipper1Channel.SpeculativeScope speculative = Geo.Region.Clipper.Clipper1Channel.Speculative();
                    try
                    {
                        var g = new SupportGeo(ws, ct);
                        PolygonSet body = Body(g, v, s.Common, s.Tree, layer);
                        PolygonSet all = All(g, v, body, layer);
                        PolygonSet? insetBody = layer == 0 ? RegionChecks.InsetForOverlap(body, tol) : null; // 首层基体（bare）才用
                        Volatile.Write(ref _layers[layer], new Entry(body, insetBody, all, RegionChecks.InsetForOverlap(all, tol)));
                    }
#pragma warning disable CA1031 // 预算只是调度：该层不预算，断言时照现行当场求，异常照原样在原处抛出。
                    catch (Exception)
#pragma warning restore CA1031
                    {
                    }
                    finally
                    {
                        pool.Return(ws);
                    }
                }
            });
        }

        /// <summary>body = 本物体未简化轮廓 ⊕ xy_min（圆角，<see cref="SupportCommon.ObjectClearance"/>；第 0 层取 min(首层间隙, xy_min)）∪ 外部障碍。</summary>
        internal static PolygonSet Body(SupportGeo g, ModelVolumes v, CommonSupportParameters c, OrganicTreeParameters p, int layer)
        {
            long xy = SupportCommon.AssertClearanceNm(layer == 0, c.FirstLayerGapNm, p.XyMinNm);
            return g.Union([SupportCommon.ObjectClearance(g, v.ModelOutline(layer), xy), v.ExternalObstacle(layer)]);
        }

        /// <summary>all = body ∪ 轮廓间隙。</summary>
        internal static PolygonSet All(SupportGeo g, ModelVolumes v, PolygonSet body, int layer) => g.Union([body, v.OutlineClearance(layer)]);

        /// <summary>已算完的层；未算完、出错或未预算时为 null。</summary>
        internal Entry? TryGet(int layer) => layer >= 0 && layer < _layers.Length ? Volatile.Read(ref _layers[layer]) : null;

        /// <summary>停止并等后台结束（组装结束或生长、成形失败时调用），不留后台线程。</summary>
        internal void Stop()
        {
            _stopped = true;
            try
            {
                _task?.Wait();
            }
            catch (AggregateException)
            {
                // 后台任务逐层捕获，自身不抛出。
            }
        }

        internal sealed record Entry(PolygonSet Body, PolygonSet? InsetBody, PolygonSet All, PolygonSet InsetAll);
    }

    private sealed partial class Assembler
    {
        private readonly TreeGrowthResult _t;
        private readonly TreeShaping.Shaped _shaped;
        private readonly ModelVolumes _v;
        private readonly LayerSet _grid;
        private readonly OrganicSupportSettings _s;
        private readonly CommonSupportParameters _c;
        private readonly OrganicTreeParameters _p;
        private readonly ParallelOptions _parallel;
        private readonly CancellationToken _ct;
        private readonly GeoWorkspacePool _pool = new();
        private readonly int _n;
        private readonly LayerAreas[] _areas;

        // 有底部接触种子的层（SupportLayer.InterfaceSeed）与只有顶部接触的层（SupportLayer.ContactOnlyBottomNm；投影时判，底部种子与过渡在输出时另扣）。
        private bool[] _bottomSeed = [];
        private bool[] _contactOnly = [];

        private PolygonSet[]? _iron;
        private readonly SafetyObstacles? _obstacles;

        /// <summary>第 0 层基体在首层法兰外扩之前的区域（<see cref="Flange"/> 记下；有筏或无第 0 层时为空）。</summary>
        internal PolygonSet Layer0Body { get; private set; } = PolygonSet.Empty;


        internal Assembler(TreeGrowthResult t, TreeShaping.Shaped shaped, ModelVolumes v, LayerSet grid, OrganicSupportSettings s, ParallelOptions parallel, SafetyObstacles? obstacles = null)
        {
            _obstacles = obstacles;
            _t = t;
            _shaped = shaped;
            _v = v;
            _grid = grid;
            _s = s;
            _c = s.Common;
            _p = s.Tree;
            _parallel = parallel;
            _ct = parallel.CancellationToken;
            _n = v.LayerCount;
            _areas = new LayerAreas[_n];
            for (int l = 0; l < _n; l++)
            {
                _areas[l] = new LayerAreas();
            }
        }

        private PolygonSet Ops(Func<SupportGeo, PolygonSet> body)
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

        /// <summary>原版 smooth_outward(union_(x), d)〔Lix 3bd21e04：TreeSupport3D.cpp、MutablePolygon.cpp〕：逐环削去尖凹角，
        /// 只向外长（<see cref="Geo.Simplification.OutwardSmoothing"/>）。</summary>
        private static PolygonSet SmoothOutward(SupportGeo g, PolygonSet x, long d)
        {
            var rings = new List<Point2[]>();
            for (int i = 0; i < x.Count; i++)
            {
                rings.AddRange(x[i].Rings());
            }

            return g.UnionRings(Geo.Simplification.OutwardSmoothing.Smooth(rings, d));
        }

        // ---- 组装 ----

        /// <summary>
        /// 每层：基体 = 树身切片之并 → 向外平滑一线宽 → 简化 → 减顶部 / 底部接触；再按原版 generate_interface_layers 把顶部接触向下、底部接触向上（窗口含接触层，接触层本身不另出线）投影到本层，
        /// 闭运算 + 外平滑后与基体求交；S4 预先放置的顶盖并入、不被基体裁剪；过渡层同理并再减界面。
        /// </summary>
        internal void Build()
        {
            int nTop = _c.TopInterfaceLayers, nBot = _c.BottomInterfaceLayers;

            // 预先放置的顶盖按深度归类（原版 InterfacePlacer）：0 → 顶部接触；≤ 阈值 → 界面；其余 → 过渡（基体耗材的界面）。
            int onlyPlacer = Math.Max(0, nTop - _c.TopTransitionLayers);
            if (onlyPlacer > 0 && _c.TopTransitionLayers > 0)
            {
                onlyPlacer--;
            }

            var contactRings = new List<Point2[]>[_n];
            var interfaceRings = new List<Point2[]>[_n];
            var transitionRings = new List<Point2[]>[_n];
            for (int k = 0; k < _n; k++)
            {
                contactRings[k] = [];
                interfaceRings[k] = [];
                transitionRings[k] = [];
            }

            void AddRoof(TreeRoof r)
            {
                // 筏接触层的顶盖与顶部界面层数无关（原版 generate_raft_contact 直接加入顶部接触）。
                if (r.Layer < 0 || r.Layer >= _n || (nTop == 0 && !(r.Depth == 0 && r.Layer == _s.Growth.RaftContactLayer)))
                {
                    return;
                }

                List<Point2[]> into = r.Depth == 0 ? contactRings[r.Layer] : r.Depth <= onlyPlacer ? interfaceRings[r.Layer] : transitionRings[r.Layer];
                for (int i = 0; i < r.Area.Count; i++)
                {
                    into.AddRange(r.Area[i].Rings());
                }
            }

            foreach (TreeLayer tl in _t.Layers)
            {
                foreach (TreeRoof r in tl.Roofs)
                {
                    AddRoof(r);
                }
            }

            foreach (TreeRoof r in _shaped.RecoveredRoofs)
            {
                AddRoof(r);
            }

            var top = new PolygonSet[_n];
            var topPre = new PolygonSet[_n];
            var basePre = new PolygonSet[_n];
            var bottom = new PolygonSet[_n];
            _bottomSeed = new bool[_n];
            var bases = new PolygonSet[_n];
            long l = _c.LineWidthNm;
            long simplify = Math.Min(OrganicSupportSettings.BaseSimplifyNm, Math.Max(0, _p.ResolutionNm));
            Parallel.For(0, _n, _parallel, k =>
            {
                List<Point2[]> cr = contactRings[k], ir = interfaceRings[k], tr = transitionRings[k];
                PolygonSet tc = Ops(g => g.UnionRings(cr));
                PolygonSet bc = Ops(g => g.Difference(_shaped.Layers[k].BottomContact, tc));
                PolygonSet raw = _shaped.Layers[k].Base;
                PolygonSet b = raw.Count == 0 ? raw : Ops(g => g.Simplify(SmoothOutward(g, raw, l), simplify));
                b = Ops(g => g.Difference(g.Difference(b, tc), bc));
                top[k] = tc;
                bottom[k] = bc;
                _bottomSeed[k] = bc.Count > 0;
                bases[k] = b;
                topPre[k] = Ops(g => g.UnionRings(ir));
                basePre[k] = Ops(g => g.UnionRings(tr));
            });

            if (_s.Bambu && _s.BambuLightning is Infill.Lightning.LightningParameters lp)
            {
                BambuLightning(bases, top, bottom, lp);
            }

            // 原版只在有顶部界面层时保存顶部接触层的区域待熨烫（与同层界面合并之前）〔Lix 3bd21e04：SupportCommon.cpp〕。
            _iron = _s.Ironing && nTop > 0 ? top : null;
            if (nTop + nBot == 0)
            {
                for (int k = 0; k < _n; k++)
                {
                    _areas[k].Base = bases[k];
                }

                return;
            }

            // 投影窗口：照 Bambu 树支撑顶部投影 n_top 层、不扣接触层，其中过渡 min(n_tr, n_top) 层；底部 n_bot 层、过渡 min(n_trb, n_bot) 层（Orca 2.5.2 / Lix 顶部扣 1）。
            int cfgTop = nTop;
            int baseTop = Math.Min(_c.TopTransitionLayers, cfgTop);
            int onlyTop = cfgTop - baseTop;
            int baseBot = Math.Min(_c.BottomTransitionLayers, nBot);
            int onlyBot = nBot - baseBot;
            long spacing = _c.InterfaceFlowSpacingNm;
            long closing = (long)(1.5 * spacing);
            long mirTop = _c.TopInterfaceDensity > 0 ? (long)(spacing / _c.TopInterfaceDensity) : spacing;
            long mirBot = _c.BottomInterfaceDensity > 0 ? (long)(spacing / _c.BottomInterfaceDensity) : spacing;
            PolygonSet Regularize(SupportGeo g, List<PolygonSet> parts, long mir)
            {
                PolygonSet u = g.Union(parts);
                if (u.Count == 0)
                {
                    return u;
                }

                PolygonSet c = g.Offset(g.Offset(u, closing + mir, JoinKind.Square, 2.0), -closing, JoinKind.Square, 2.0);
                return SmoothOutward(g, c, closing);
            }

            var window = new SupportCommon.InterfaceWindow(cfgTop, baseTop, onlyTop, nBot, baseBot, onlyBot);
            _contactOnly = new bool[_n];
            SupportCommon.ProjectInterfaces(_areas, top, bottom, bases, topPre, basePre, window, Regularize, mirTop, mirBot, Ops, _parallel, contactOnly: _contactOnly);
        }

        // ---- 首层法兰与 brim 区 ----

        /// <summary>
        /// 第 0 层（法兰外扩之后）：各用途减去物体 brim 区（原版对本物体〔Lix：SupportCommon.cpp〕）；基体按 <c>raft_first_layer_expansion</c> 分 max(5, ⌈外扩 / 首层线宽⌉)
        /// 步外扩（斜接），每步减去 物体首层 ⊕ 首层间隙（方接）；
        /// 本引擎另减外部障碍（他实例 ⊕ xy、其 brim 估计、床外、停靠区、塔）与阻断区；法兰离本物体取首层间隙（可小于 xy_min），不再按碰撞区扣。
        /// </summary>
        internal void Flange()
        {
            if (_n == 0 || _s.Growth.RaftContactLayer > 0)
            {
                return; // 有筏时第 0 层是筏首层，树在该层的截面并入筏首层（OrganicRaft.Apply）
            }

            Layer0Body = _areas[0].Base;

            // 一层筏（筏接触层号 0）：轮廓已随筏平移，取物体第 0 层（首个非空轮廓层）；原版有筏时没有 brim 区（has_brim 含 !has_raft）。
            bool raft = _s.Growth.RaftContactLayer == 0;
            PolygonSet outline = _v.ModelOutline(0);
            for (int k = 1; raft && outline.Count == 0 && k < _n; k++)
            {
                outline = _v.ModelOutline(k);
            }

            long gap = Math.Max(0, _c.FirstLayerGapNm);
            PolygonSet trim = Ops(g => g.Union([
                g.Offset(outline, gap, JoinKind.Square, 2.0),
                _v.ExternalObstacle(0),
                _v.Blocker(0),
            ]));
            PolygonSet brim = raft ? PolygonSet.Empty : SupportCommon.BrimZone(outline, _s.Brim, _s.BrimObjectGapNm, Ops);
            SupportCommon.Flange(_areas[0], trim, brim, _c.FirstLayerExpansionNm, _c.FirstLayerLineWidthNm, TreeShaping.RemoveTiny, Ops);
        }

        // ---- 扣碰撞 ----

        /// <summary>
        /// 各层各用途减去碰撞区（半径 0、最小 XY，含外部障碍；另并上未简化轮廓 ⊕ xy_min，简化不得让障碍缩小）与床外（已在外部障碍中），去掉面积 &lt; (0.001 mm)² 的碎片。
        /// 在首层法兰之前做；法兰外扩出的部分只按法兰扣除区扣（首层间隙按 S-SUP-002 3.4.3）。
        /// </summary>
        internal void Clean()
        {
            Parallel.For(0, _n, _parallel, k =>
            {
                LayerAreas a = _areas[k];
                if (a.IsEmpty)
                {
                    return;
                }

                PolygonSet clear = Ops(g => g.Union([_v.Collision(0, k, true), _v.OutlineClearance(k)]));
                foreach (SupportAreaUse u in Uses)
                {
                    PolygonSet r = a.Get(u);
                    if (r.Count == 0)
                    {
                        continue;
                    }

                    a.Set(u, Ops(g => TreeShaping.RemoveTiny(g.Difference(r, clear))));
                }
            });
        }

        /// <summary>
        /// 不重叠断言（S-SUP-001 第 6 节第 2 条；S-SUP-002 6.3）。严格模式（测试 / CI）违例即抛（失败 70）。生产中（ADR-057 4.2）违例的层各用途减去断言判它的同一份障碍后继续，
        /// 返回削过的层（<see cref="SupportCommon.EnforceNoOverlap"/>）。
        /// </summary>
        internal List<SupportOverlapTrim> AssertSafe() => SupportCommon.EnforceNoOverlap(_n, Violates, Trim, k => _grid[k].TopNm, _parallel);

        /// <summary>生产中的违例层：首层基体减 body，其余用途减 body ∪ 轮廓间隙（当场求，与断言同一函数、同一输入）；Bambu 版的闪电线是另算的线、不在四种用途里，
        /// 同样裁到 body ∪ 轮廓间隙之外。返回削掉的面积（nm²）。</summary>
        private double Trim(int k)
        {
            PolygonSet body = Ops(g => SafetyObstacles.Body(g, _v, _c, _p, k));
            PolygonSet? all = null;
            PolygonSet All() => all ??= Ops(g => SafetyObstacles.All(g, _v, body, k));
            double removed = SupportCommon.CutOverlap(_areas[k], k == 0, body, All, Ops);
            if (_lightning?[k] is { Count: > 0 } lines)
            {
                PolygonSet obstacle = All();
                _lightning[k] = Ops0(g => g.Infill.ClipLinesOutside(lines, obstacle));
            }

            return removed;
        }

        private bool Violates(int k)
        {
            LayerAreas a = _areas[k];
            if (a.IsEmpty)
            {
                return false;
            }

            int layer = k;
            // 只取决于模型的障碍：成形期间已预算完的层直接取用，否则照现行当场求；同一函数、同一输入，判定逐字节相同。
            SafetyObstacles.Entry? pre = _obstacles?.TryGet(layer);
            if (pre is not null)
            {
                _v.TouchSafetyObstacles(layer, all: false);
            }

            PolygonSet body = pre?.Body ?? Ops(g => SafetyObstacles.Body(g, _v, _c, _p, layer));
            // 各用途的障碍只有两种（首层基体用 body，其余用 body ∪ 轮廓间隙）：每种只求一次并集与 Inset，判定结论与逐用途重求相同。
            // 预算的 all 经求取函数交出：只在判定真要用 all 时才声明取用了轮廓间隙条目，与当场求时一致。
            return SupportCommon.LayerOverlaps(
                a, layer == 0, body,
                () =>
                {
                    if (pre is not null)
                    {
                        _v.TouchSafetyObstacles(layer, all: true);
                        return pre.All;
                    }

                    return Ops(g => SafetyObstacles.All(g, _v, body, layer));
                },
                null, pre?.InsetBody, pre?.InsetAll, OrganicSupportSettings.OverlapToleranceNm);
        }


        // ------------------------------------------------------------ 输出

        /// <summary>支撑层集合（参照实例坐标）：只含非空层；每块区域带用途与逻辑耗材（基体、过渡用基体耗材；接触、界面、底部接触用界面耗材；null 为跟随当前）。</summary>
        internal List<SupportLayer> Output()
        {
            var layers = new List<SupportLayer>();
            int seedOnly = 0;
            for (int k = 0; k < _n; k++)
            {
                LayerAreas a = _areas[k];
                if (a.IsEmpty)
                {
                    if (k < _bottomSeed.Length && _bottomSeed[k])
                    {
                        seedOnly++;
                    }

                    continue;
                }

                var areas = new List<SupportArea>();
                foreach (SupportAreaUse u in Uses)
                {
                    PolygonSet r = a.Get(u);
                    if (r.Count > 0)
                    {
                        Model.FilamentId? f = u is SupportAreaUse.Base or SupportAreaUse.Transition ? _s.BaseFilament : _s.InterfaceFilamentId;
                        areas.Add(new SupportArea(u, r, f));
                    }
                }

                LayerSpec spec = _grid[k];
                bool seed = k < _bottomSeed.Length && _bottomSeed[k];
                bool contactOnly = k < _contactOnly.Length && _contactOnly[k] && !seed && a.BottomContact.Count == 0 && a.Transition.Count == 0;
                layers.Add(new SupportLayer(k, spec.TopNm, spec.ThicknessNm, areas)
                {
                    ContactOnlyBottomNm = contactOnly ? spec.TopNm - spec.ThicknessNm : null,
                    InterfaceSeed = seed,
                    SeedOnlyLayersBefore = seedOnly,
                    IronArea = _iron?[k] ?? PolygonSet.Empty,
                    BambuLightning = _lightning is { } ln && ln[k] is { Count: > 0 } lk ? lk : [],
                });
                seedOnly = 0;
            }

            return layers;
        }
    }
}
