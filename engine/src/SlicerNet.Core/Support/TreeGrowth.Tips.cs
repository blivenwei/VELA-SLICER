using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

public static partial class TreeGrowth
{
    private enum PointStatus : byte
    {
        Invalid = 0,
        ToModel = 1,
        ToModelGracious = 2,
        ToModelGraciousSafe = 3,
        ToBp = 4,
        ToBpSafe = 5,
    }

    private sealed partial class Grower
    {
        private const long ForbiddenGuardNm = 5_000;

        private const long BaseCircleNm = 10_000;

        private static readonly Point2[] BaseCircle = TreeGeometry.LixCircle(BaseCircleNm, TreeGeometry.BaseCircleErrorNm);

        private sealed class TipJob
        {
            public int OverhangLayer;
            public readonly List<(int Layer, int Depth, PolygonSet Area)> Roofs = [];
            public readonly List<(Point2 P, PointStatus Status, int Layer, int DontMove, bool Roof, int RecoveryDepth)> Points = [];
            public readonly List<Point2> Dropped = [];
            public PolygonSet Overhang = PolygonSet.Empty;
            public PolygonSet Sampled = PolygonSet.Empty;
        }

        private int R0Layers => _p.TopGapLayers + 1;

        /// <summary>
        /// 尖端与顶盖（原版 generate_initial_areas 的行为）：悬垂层 O 的尖端放在 O − (z_t + 1) 层；禁区 = 碰撞（允许落模型）或零半径快避让（只到床）⊕ 5 µm；
        /// 尖端区 = 悬垂 − 禁区，再按尖端半径与线宽多步安全外扩补足；有顶部界面时悬垂 − 禁区作顶盖向下延伸，其余按尖端采样。
        /// 各悬垂层并行求、按层号升序依次插入（插入层上的近点去重与次序因此确定）。
        /// </summary>
        internal void PlaceTips()
        {
            // 筏接触层先作顶盖（原版在放尖端之前 generate_raft_contact，同层已有顶盖时追加不求并）〔Lix TreeSupport3D.cpp〕。
            if (_s.RaftContactLayer >= 0 && _s.RaftContactLayer < _n)
            {
                AddRoof(_s.RaftContactLayer, 0, _s.RaftContactArea);
            }

            int numSupport = Math.Max(0, _n - R0Layers);
            var jobs = new List<int>();
            for (int layer = 1; layer < numSupport; layer++)
            {
                if (_overhangs.Layers[layer + R0Layers].TreeOverhang.Count > 0)
                {
                    jobs.Add(layer);
                }
            }

            var results = new TipJob[jobs.Count];
            Parallel.For(0, jobs.Count, _parallel, j =>
            {
                using var scope = Geo.Region.Clipper.Clipper1Channel.At(jobs[j]);
                results[j] = TipsAt(jobs[j], _overhangs.Layers[jobs[j] + R0Layers].TreeOverhang);
            });

            // 施加：按悬垂层号升序；同一插入层上量化后重合的点只插一次（原版按 R_0/10 的网格去重）。
            var inserted = new Dictionary<(long, long), int>[_n];
            for (int i = 0; i < _n; i++)
            {
                inserted[i] = [];
            }

            long cell = Math.Max(1, (_p.TipRadiusNm + 1) / 10);
            foreach (TipJob job in results)
            {
                int o = job.OverhangLayer;
                _tipAreas[o] = new TipArea(job.Overhang, job.Sampled);
                foreach (Point2 d in job.Dropped)
                {
                    _tips.Add(new TipRecord(o, d, false));
                }

                foreach ((int layer, int depth, PolygonSet area) in job.Roofs)
                {
                    AddRoof(layer, depth, area);
                }

                foreach ((Point2 p, PointStatus status, int layer, int dontMove, bool roof, int recovery) in job.Points)
                {
                    bool toBp = status is PointStatus.ToBp or PointStatus.ToBpSafe;
                    if (!_rests && !toBp)
                    {
                        _tips.Add(new TipRecord(o, p, false));
                        continue;
                    }

                    if (inserted[layer].TryGetValue((p.X / cell, p.Y / cell), out int shared))
                    {
                        // 与已插入的尖端太近，插入也不起作用（原版同样跳过）；记下共用关系，该尖端的存活与否回传给本悬垂层。
                        _tips.Add(new TipRecord(o, p, false, shared));
                        continue;
                    }

                    inserted[layer][(p.X / cell, p.Y / cell)] = _tips.Count;

                    var s = new TreeElementState
                    {
                        TargetHeight = layer,
                        TargetPosition = p,
                        NextPosition = p,
                        Layer = layer,
                        EffectiveRadiusHeight = 0,
                        ToBuildPlate = toBp,
                        DistanceToTop = 0,
                        Result = p,
                        IncreasedToModelRadius = 0,
                        ToModelGracious = toBp || status is PointStatus.ToModelGracious or PointStatus.ToModelGraciousSafe,
                        FootIncreases = 0,
                        UseMinXy = _minXy,
                        SupportsRoof = roof,
                        DontMoveUntil = dontMove,
                        CanUseSafeRadius = status is PointStatus.ToBpSafe or PointStatus.ToModelGraciousSafe,
                        TipId = _tips.Count,
                    };
                    s.SetPendingRoof(_p.TipForcedToRoof ? dontMove : 0, recovery);
                    _tips.Add(new TipRecord(o, p, true));
                    PolygonSet circle = PolygonSet.Create([Polygon.Create(TreeGeometry.ScaleTranslate(BaseCircle, 1, p), [])]);
                    _layers[layer].Add(new TreeElement(s, [], circle));
                }
            }
        }

        /// <summary>
        /// 筏接触层收尾〔Lix TreeSupport3D.cpp finalize_raft_contact〕：接触层以下各层的深度 0 顶盖与元素清空（更深的界面顶盖原版不清，照留）；
        /// <c>raft_expansion</c> &gt; 0 时，接触层上落在接触区内、且到接触区边界不超过 2 × 外扩的尖端删去（更深在区内的尖端原版保留）。原版的闭运算段未启用。
        /// </summary>
        internal void FinalizeRaftContact()
        {
            int first = _s.RaftContactLayer;
            if (first < 0 || first >= _n)
            {
                return;
            }

            for (int i = 0; i < first; i++)
            {
                _roofs[i].Remove(0);
                foreach (TreeElement e in _layers[i])
                {
                    _raftCovered.Add(e.S.TipId);
                }

                _layers[i].Clear();
            }

            long threshold = 2 * _s.RaftExpansionNm;
            if (threshold <= 0 || _s.RaftContactArea.Count == 0)
            {
                return;
            }

            PolygonSet area = _s.RaftContactArea;
            _layers[first].RemoveAll(e =>
            {
                bool covered = e.S.Result is Point2 r && InsideNearEdge(area, r, threshold);
                if (covered)
                {
                    _raftCovered.Add(e.S.TipId);
                }

                return covered;
            });
        }

        private static bool InsideNearEdge(PolygonSet area, Point2 p, long threshold)
        {
            bool inside = false;
            double best = double.MaxValue;
            for (int i = 0; i < area.Count; i++)
            {
                foreach (Point2[] ring in area[i].Rings())
                {
                    for (int a = 0, b = ring.Length - 1; a < ring.Length; b = a++)
                    {
                        Point2 u = ring[b], w = ring[a];
                        if ((w.Y > p.Y) != (u.Y > p.Y) && p.X < ((double)(u.X - w.X) * (p.Y - w.Y) / (u.Y - w.Y)) + w.X)
                        {
                            inside = !inside;
                        }

                        best = Math.Min(best, SegmentDistance(p, u, w));
                    }
                }
            }

            return inside && best <= threshold;
        }

        private static double SegmentDistance(Point2 p, Point2 a, Point2 b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len2 = (dx * dx) + (dy * dy);
            double t = len2 > 0 ? Math.Clamp((((double)p.X - a.X) * dx + ((double)p.Y - a.Y) * dy) / len2, 0, 1) : 0;
            double ex = a.X + (t * dx) - p.X, ey = a.Y + (t * dy) - p.Y;
            return Math.Sqrt((ex * ex) + (ey * ey));
        }

        private void AddRoof(int layer, int depth, PolygonSet area)
        {
            if (area.Count == 0)
            {
                return;
            }

            if (!_roofs[layer].TryGetValue(depth, out List<Point2[]>? rings))
            {
                rings = [];
                _roofs[layer][depth] = rings;
            }

            for (int i = 0; i < area.Count; i++)
            {
                rings.AddRange(area[i].Rings());
            }
        }

        private PolygonSet Forbidden(int layer) => Ops(g => g.OffsetUnionEx(
            _rests ? _v.Collision(R(0), layer, _minXy) : _v.Avoidance(R(0), layer, AvoidanceKind.Fast, false, _minXy), ForbiddenGuardNm, JoinKind.Miter, 1.2));

        private TipJob TipsAt(int layer, PolygonSet overhang)
        {
            var job = new TipJob { OverhangLayer = layer + R0Layers, Overhang = overhang };
            long l = _p.LineWidthNm;
            long r0 = _p.TipRadiusNm;
            PolygonSet forbidden = Forbidden(layer);

            // 尖端区：悬垂 − 禁区，再多步安全外扩。
            // 原版以外扩量 0 的 safe_offset_inc 求（= 悬垂求并后减禁区，禁区按包围盒预裁）〔Lix TreeSupport3D.cpp〕；步长参数此时不起作用。
            PolygonSet regular = Ops(g => TreeGeometry.SafeOffsetInc(g, overhang, 0, forbidden, 1, 0, 1));
            PolygonSet remaining = Ops(g => g.Intersect(g.Difference(overhang, g.OffsetUnionEx(regular, l / 2, JoinKind.Miter, 1.2, exactDelta: (float)(l * 0.5))), forbidden));
            long ox = _p.TipExpansionLimitNm;
            long c = r0 < l ? r0 / 2 : (long)Math.Sqrt(((double)r0 * r0) - ((double)(r0 - (l / 2)) * (r0 - (l / 2))));
            long acc = 0;
            PolygonSet raw = _v.Collision(0, layer, true);
            long offsetStep = _p.XyMinNm + l;
            while (remaining.Count > 0 && acc + (l / 8) < ox)
            {
                long step = Math.Min(acc + (2 * l) > r0 ? l / 8 : c, ox - acc);
                if (step <= 0)
                {
                    break;
                }

                acc += step;
                long a = acc;
                PolygonSet reg = regular, rem = remaining;
                remaining = Ops(g => g.Difference(rem, TreeGeometry.SafeOffsetInc(g, reg, (long)(1.5 * a), raw, offsetStep, 0, 1)));
                PolygonSet rem2 = remaining;
                regular = Ops(g => g.Union([reg, g.Difference(TreeGeometry.SafeOffsetInc(g, rem2, a, raw, offsetStep, 0, 1), forbidden)]));
            }

            int nRoof = _s.Common.TopInterfaceLayers;
            var sampled = new List<PolygonSet> { regular };
            if (nRoof > 0)
            {
                // 顶盖：悬垂 − 禁区，逐块向下延伸；其余（外扩补出的边带）按尖端采样（原版同样）。
                // 原版：顶盖同样以外扩量 0 的 safe_offset_inc 求；尖端区减顶盖带安全外扩；按 union_ex 的各块采样〔Lix TreeSupport3D.cpp〕。
                PolygonSet roofs = Ops(g => TreeGeometry.SafeOffsetInc(g, overhang, 0, forbidden, 1, 0, 1));
                PolygonSet reg = regular;
                regular = Ops(g => g.Difference(reg, roofs, safety: true));
                sampled.Add(roofs);
                PolygonSet roofParts = Ops(g => g.UnionEx(roofs));
                for (int i = 0; i < roofParts.Count; i++)
                {
                    Sample(job, PolygonSet.Create([roofParts[i]]), true, layer, nRoof);
                }
            }

            PolygonSet regularParts = Ops(g => g.UnionEx(regular));
            for (int i = 0; i < regularParts.Count; i++)
            {
                Sample(job, PolygonSet.Create([regularParts[i]]), false, layer, nRoof);
            }

            job.Sampled = Ops(g => g.Union(sampled));
            return job;
        }

        /// <summary>
        /// 一块区域的尖端采样（原版 sample_overhang_area 的行为）：大平顶盖逐层向下延伸，下一层 = 当前 − 下一层禁区，面积小于最小顶盖面积即停；
        /// 停下时在最后一层顶盖上按界面线采样尖端（只取下一层仍可达的点）。否则在剩余区域按支撑填充线（顶盖之下用界面线距）采样；点太少时改沿区域外轮廓采样。
        /// 顶盖一直延伸到床面时直接作界面，不生成树。
        /// </summary>
        private void Sample(TipJob job, PolygonSet area, bool largeRoof, int layer, int nRoof)
        {
            long cl = _p.TipSpacingNm;
            List<List<(Point2 P, PointStatus S)>> lines = [];
            int dttRoof = 0;
            int generationDtt = 0;
            if (largeRoof)
            {
                var added = new List<PolygonSet>();
                PolygonSet last = area;
                for (dttRoof = 0; dttRoof < nRoof && layer - dttRoof >= 1; dttRoof++)
                {
                    PolygonSet forbiddenNext = Forbidden(layer - (dttRoof + 1));
                    PolygonSet cur = area;
                    PolygonSet next = Ops(g => g.Difference(cur, forbiddenNext));
                    if (TreeGeometry.Area(next) < _p.MinRoofAreaMm2 * 1e12)
                    {
                        if (dttRoof > 0)
                        {
                            int before = dttRoof - 1;
                            List<List<(Point2, PointStatus)>> roofLines = Classify(
                                job, Sampled(RoofLines(last, layer - before), cl, 1), layer - before);
                            lines = SplitLines(roofLines, p => ValidNextLayer(layer - before, p)).Keep;
                        }

                        break;
                    }

                    added.Add(area);
                    last = area;
                    area = next;
                }

                generationDtt = Math.Max(dttRoof, 1) - 1;
                if (lines.Count == 0 && dttRoof != 0 && RoofLines(area, layer - generationDtt).Count == 0)
                {
                    for (int idx = 0; idx < dttRoof; idx++)
                    {
                        if (RoofLines(added[idx], layer - idx).Count == 0)
                        {
                            dttRoof = idx;
                            generationDtt = Math.Max(dttRoof, 1) - 1;
                            break;
                        }
                    }
                }

                for (int idx = 0; idx < dttRoof && idx < added.Count; idx++)
                {
                    job.Roofs.Add((layer - idx, idx, added[idx]));
                }
            }

            if (lines.Count == 0)
            {
                bool supportsRoof = dttRoof > 0;
                bool continuous = !supportsRoof && largeRoof;
                List<(Point2[] Line, bool Closed)> raw = (supportsRoof ? RoofLines(area, layer - generationDtt) : BaseLines(area, layer - generationDtt)).ConvertAll(x => (x, false));
                List<(Point2[] Line, bool Closed)> pts = Sampled(raw, continuous ? _p.TipRadiusNm / 2 : cl, 1);
                int count = 0;
                foreach ((Point2[] line, _) in pts)
                {
                    count += line.Length;
                }

                int minPoints = (int)Math.Max(1, Math.Min(3, (long)(TreeGeometry.Perimeter(area) / Math.Max(1, cl))));
                if (count <= minPoints)
                {
                    // 沿外轮廓采样（原版：内缩 l/2.2 的区域只在差带外扩后几乎为零时才用，通常取原区域）。
                    long l = _p.LineWidthNm;
                    PolygonSet reduced = Ops(g => g.OffsetUnionEx(area, -(long)(l / 2.2), JoinKind.Miter, 1.2, exactDelta: (float)(-l / 2.2)));
                    PolygonSet a = area;
                    bool useReduced = reduced.Count > 0
                        && TreeGeometry.Area(Ops(g => g.OffsetUnionEx(g.Difference(a, reduced), Math.Max(l, cl), JoinKind.Miter, 1.2))) < TreeGeometry.TinyAreaNm2;
                    PolygonSet src = useReduced ? reduced : area;
                    var rings = new List<(Point2[], bool)>();
                    for (int i = 0; i < src.Count; i++)
                    {
                        foreach (Point2[] r in src[i].Rings())
                        {
                            rings.Add((r, true));
                        }
                    }

                    pts = Sampled(rings, cl, minPoints);
                }

                lines = Classify(job, pts, layer - dttRoof);
            }

            if (dttRoof >= layer && largeRoof)
            {
                job.Roofs.Add((0, Math.Min(dttRoof, nRoof), area)); // 顶盖到床：直接作界面层，不生成树
                return;
            }

            AddPointsAlongLines(job, lines, layer - dttRoof, _p.TipForcedToRoof ? nRoof - dttRoof : 0, dttRoof, nRoof > 0 ? nRoof - dttRoof : 0);
        }

        /// <summary>
        /// 沿线插入尖端（原版 add_points_along_lines 的行为）：尖端强制成顶时，在剩余顶盖层数内逐层下移：下一层不可达的点就地作为尖端插入、不动到该层数用完，
        /// 仍可达的点在本层放半径 R_0 的顶盖圆；其余点插在最后一层。
        /// </summary>
        private void AddPointsAlongLines(TipJob job, List<List<(Point2 P, PointStatus S)>> lines, int insertLayer, int roofTipLayers, int supportsRoofLayers, int dontMoveUntil)
        {
            int t;
            for (t = 0; t < roofTipLayers && insertLayer - t >= 1; t++)
            {
                int thisLayer = insertLayer - t;
                int depth = t + supportsRoofLayers;
                (List<List<(Point2 P, PointStatus S)>> keep, List<List<(Point2 P, PointStatus S)>> free) = SplitLines(lines, p => ValidNextLayer(thisLayer, p));
                lines = keep;
                foreach (List<(Point2 P, PointStatus S)> line in free)
                {
                    foreach ((Point2 p, PointStatus s) in line)
                    {
                        job.Points.Add((p, s, thisLayer, roofTipLayers - t, depth > 0, depth));
                    }
                }

                // 顶盖圆：基圆按 尖端半径 / 基准半径 的整除倍数放大后平移（原版两者都是整数坐标，倍数整除）〔Lix TreeSupport3D.cpp〕。
                long roofFactor = _p.TipRadiusNm / BaseCircleNm;
                var circles = new List<PolygonSet>();
                foreach (List<(Point2 P, PointStatus S)> line in lines)
                {
                    foreach ((Point2 p, _) in line)
                    {
                        circles.Add(PolygonSet.Create([Polygon.Create(TreeGeometry.ScaleTranslate(BaseCircle, roofFactor, p), [])]));
                    }
                }

                if (circles.Count > 0)
                {
                    job.Roofs.Add((thisLayer, depth, Ops(g => g.Union(circles))));
                }
            }

            int finalDepth = t + supportsRoofLayers;
            foreach (List<(Point2 P, PointStatus S)> line in lines)
            {
                foreach ((Point2 p, PointStatus s) in line)
                {
                    job.Points.Add((p, s, insertLayer - t, dontMoveUntil > t ? dontMoveUntil - t : 0, finalDepth > 0, finalDepth));
                }
            }
        }

        // ------------------------------------------------------------ 点的分类

        private PointStatus Status(Point2 p, int layer)
        {
            long r = R(0);
            if (!TreeGeometry.Contains(_v.Avoidance(r, layer, AvoidanceKind.FastSafe, false, _minXy), p))
            {
                return PointStatus.ToBpSafe;
            }

            if (!TreeGeometry.Contains(_v.Avoidance(r, layer, AvoidanceKind.Fast, false, _minXy), p))
            {
                return PointStatus.ToBp;
            }

            if (!_rests)
            {
                return PointStatus.Invalid;
            }

            if (!TreeGeometry.Contains(_v.Avoidance(r, layer, AvoidanceKind.FastSafe, true, _minXy), p))
            {
                return PointStatus.ToModelGraciousSafe;
            }

            if (!TreeGeometry.Contains(_v.Avoidance(r, layer, AvoidanceKind.Fast, true, _minXy), p))
            {
                return PointStatus.ToModelGracious;
            }

            return !TreeGeometry.Contains(_v.Collision(r, layer, _minXy), p) ? PointStatus.ToModel : PointStatus.Invalid;
        }

        private List<List<(Point2 P, PointStatus S)>> Classify(TipJob job, List<(Point2[] Line, bool Closed)> polylines, int layer)
        {
            var result = new List<List<(Point2, PointStatus)>>();
            foreach ((Point2[] line, _) in polylines)
            {
                var cur = new List<(Point2, PointStatus)>();
                foreach (Point2 p in line)
                {
                    PointStatus s = Status(p, layer);
                    if (s != PointStatus.Invalid)
                    {
                        cur.Add((p, s));
                    }
                    else
                    {
                        job.Dropped.Add(p);
                        if (cur.Count > 0)
                        {
                            result.Add(cur);
                            cur = [];
                        }
                    }
                }

                if (cur.Count > 0)
                {
                    result.Add(cur);
                }
            }

            return result;
        }

        private bool ValidNextLayer(int layer, (Point2 P, PointStatus S) p)
        {
            long r = R(0);
            int below = layer - 1;
            if (!TreeGeometry.Contains(_v.Avoidance(r, below, p.S == PointStatus.ToBpSafe ? AvoidanceKind.FastSafe : AvoidanceKind.Fast, false, _minXy), p.P))
            {
                return true;
            }

            if (_rests && p.S is not (PointStatus.ToBp or PointStatus.ToBpSafe))
            {
                PolygonSet block = p.S is PointStatus.ToModelGracious or PointStatus.ToModelGraciousSafe
                    ? _v.Avoidance(r, below, p.S == PointStatus.ToModelGraciousSafe ? AvoidanceKind.FastSafe : AvoidanceKind.Fast, true, _minXy)
                    : _v.Collision(r, below, _minXy);
                return !TreeGeometry.Contains(block, p.P);
            }

            return false;
        }

        private static (List<List<(Point2 P, PointStatus S)>> Keep, List<List<(Point2 P, PointStatus S)>> Free) SplitLines(
            List<List<(Point2 P, PointStatus S)>> lines, Func<(Point2 P, PointStatus S), bool> keepPoint)
        {
            var keep = new List<List<(Point2, PointStatus)>>();
            var free = new List<List<(Point2, PointStatus)>>();
            foreach (List<(Point2 P, PointStatus S)> line in lines)
            {
                bool current = true;
                var seg = new List<(Point2, PointStatus)>();
                foreach ((Point2 P, PointStatus S) me in line)
                {
                    if (keepPoint(me) != current)
                    {
                        if (seg.Count > 0)
                        {
                            (current ? keep : free).Add(seg);
                            seg = [];
                        }

                        current = !current;
                    }

                    seg.Add(me);
                }

                if (seg.Count > 0)
                {
                    (current ? keep : free).Add(seg);
                }
            }

            return (keep, free);
        }

        // ------------------------------------------------------------ 采样线

        /// <summary>
        /// 顶盖（界面）线：界面写法，角度 = 界面角 ± 45°（按层号奇偶）〔Lix TreeSupport3D.cpp〕。支撑基体写法时照原版 <c>FillSupportBase</c> 出线
        /// （⊖ s/2、各块以自身外轮廓包围盒中心为网格基准、连线），线距 = 界面流线距 / 顶部界面密度；否则（密度 &gt; 0.95，如开 <c>support_ironing</c>）照原版直线填充器：
        /// 逐块 fill_surface，满密度规则同支撑直线写法（两圈、不调线距、链接不限长），填充器设了层号，层号为奇数时再 + 90°
        /// 〔Lix FillBase.cpp _infill_direction〕，未设包围盒，参考点取该块外轮廓包围盒中心（物体坐标，整数除法）。
        /// </summary>
        private List<Point2[]> RoofLines(PolygonSet area, int layer)
        {
            double angle = _s.Common.InterfaceAngleDeg + ((layer & 1) != 0 ? -45.0 : 45.0);
            return _s.Common.InterfacePattern == SupportFillPattern.SupportBase
                ? Ops((g, _) => SupportBaseFill.Lines(g, area, angle, _s.Common.InterfaceFlowSpacingMm, _s.Common.TopInterfaceDensity, _s.LineOrigin, pieceGrid: true))
                : Ops((g, _) => RectilinearRoof(g, area, angle + ((layer & 1) != 0 ? 90.0 : 0.0)));
        }

        private List<Point2[]> RectilinearRoof(SupportGeo g, PolygonSet area, double angle)
        {
            var result = new List<Point2[]>();
            Point2 o = _s.LineOrigin;
            for (int i = 0; i < area.Count; i++)
            {
                BoundingBox2 b = BoundingBox2.Of(area[i].Outer);
                var anchor = new Point2(o.X + (((b.Min.X - o.X) + (b.Max.X - o.X)) / 2), o.Y + (((b.Min.Y - o.Y) + (b.Max.Y - o.Y)) / 2));
                result.AddRange(Infill.InfillGenerator.SupportRectilinear(g.Infill, PolygonSet.Create([area[i]]), angle, _s.Common.InterfaceFlowSpacingNm, _s.Common.TopInterfaceDensity, anchor));
            }

            return result;
        }

        /// <summary>
        /// 尖端采样的基体线：基体角；支撑基体写法时照原版 <c>FillSupportBase</c> 出线，密度 = float(s) / (float(s) + float(分枝间距))（s 为流线距）〔Lix TreeSupport3D.cpp〕；
        /// 蜂窝写法时照原版用蜂窝填充器（同一密度，设层号，按层号转角）；直线写法（带护套或基体密度 &gt; 0.95）照原版直线填充器：
        /// 同一密度、不调线距，填充器设了层号，层号为奇数时 + 90°，各块以外轮廓包围盒中心为参考点（同 <see cref="RectilinearRoof"/>）。
        /// 原版填充器在窄悬垂上不出线（退回悬垂外缘取点），尖端位置因此随 <c>tree_support_wall_count</c> 变。
        /// </summary>
        private List<Point2[]> BaseLines(PolygonSet area, int layer)
        {
            float s = _s.Common.FlowSpacingNm;
            float density = s / (s + (float)(_p.TipLineDistanceNm - _p.LineWidthNm));
            return _s.Common.BasePattern switch
            {
                SupportFillPattern.SupportBase => Ops((g, _) => SupportBaseFill.Lines(g, area, _s.Common.BaseAngleDeg, _s.Common.FlowSpacingMm, density, _s.LineOrigin, pieceGrid: true)),
                SupportFillPattern.Honeycomb => Ops((g, _) => Infill.InfillGenerator.SupportHoneycomb(g.Infill, area, _s.Common.BaseAngleDeg, _s.Common.FlowSpacingNm, density, _s.LineOrigin, layer)),
                _ => Ops((g, _) => RectilinearBase(g, area, _s.Common.BaseAngleDeg + ((layer & 1) != 0 ? 90.0 : 0.0), density)),
            };
        }

        private List<Point2[]> RectilinearBase(SupportGeo g, PolygonSet area, double angle, float density)
        {
            var result = new List<Point2[]>();
            Point2 o = _s.LineOrigin;
            for (int i = 0; i < area.Count; i++)
            {
                BoundingBox2 b = BoundingBox2.Of(area[i].Outer);
                var anchor = new Point2(o.X + (((b.Min.X - o.X) + (b.Max.X - o.X)) / 2), o.Y + (((b.Min.Y - o.Y) + (b.Max.Y - o.Y)) / 2));
                result.AddRange(Infill.InfillGenerator.SupportRectilinear(g.Infill, PolygonSet.Create([area[i]]), angle, _s.Common.FlowSpacingNm, density, anchor));
            }

            return result;
        }

        private static List<(Point2[] Line, bool Closed)> Sampled(List<Point2[]> lines, double distance, int minPoints) =>
            Sampled(lines.ConvertAll(x => (x, false)), distance, minPoints);

        private static List<(Point2[] Line, bool Closed)> Sampled(List<(Point2[] Line, bool Closed)> lines, double distance, int minPoints)
        {
            var result = new List<(Point2[], bool)>(lines.Count);
            foreach ((Point2[] line, bool closed) in lines)
            {
                List<Point2> pts = TreeGeometry.SampleAlong(line, closed, distance, minPoints);
                if (pts.Count > 0)
                {
                    result.Add((pts.ToArray(), false));
                }
            }

            return result;
        }
    }
}
