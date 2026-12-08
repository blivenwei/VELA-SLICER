using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

/// <summary>
/// 有机树成形的 Bambu 版（开关 <c>u1tco_bambu_tree_support</c>）：照 Bambu Studio <c>organic_draw_branches</c> 翻译。与 Orca 版（<see cref="Work.Draw"/>）的差别：
/// 分叉处截面圆相交的边单独成段、平盖封口并按解析式补半球；层范围按层中面；到床的树根加二维贴盘脚；非优雅落模型的根一直向下补到面积不足或到床；
/// 同一棵树各枝按层并起来后只保留与枝节点连通的块；不补顶盖。
/// <para>
/// 确定性：按树并行，树内逐枝依次处理，结果按树序归并，与线程数无关（同 Orca 版）。安全：各片照旧减零半径碰撞区（含床外等外部障碍），之后组装照旧扣碰撞与断言。
/// </para>
/// </summary>
internal static partial class TreeShaping
{
    private const double BambuEpsNm = 100;

    private const double PlateFootBrimNm = 1_200_000;
    private static readonly double PlateFootTan = Math.Tan(12.0 * Math.PI / 180.0);

    private const double AxisTouchNm = 25_000;

    /// <summary>平盖处待补的半球（原版 ExtrudeSplitCap）：中心、轴向、半径（nm）、是否为下端。</summary>
    internal readonly record struct SplitCap(V3 Center, V3 Normal, double Radius, bool Bottom);

    private sealed partial class Work
    {
        /// <summary>一棵树按层累积的切片（原版 Tree::slices）。</summary>
        private sealed class BambuTree
        {
            public readonly SortedDictionary<int, (List<Point2[]> Base, List<Point2[]> Bottom)> Layers = [];
            public int Extension;
        }

        private double MidZ(int layer) => (Z(layer) + (layer > 0 ? Z(layer - 1) : 0)) / 2;

        private int MidCeil(double z)
        {
            int lo = 0, hi = _n;
            while (lo < hi)
            {
                int m = (lo + hi) / 2;
                if (MidZ(m) >= z - BambuEpsNm)
                {
                    hi = m;
                }
                else
                {
                    lo = m + 1;
                }
            }

            return lo;
        }

        private int MidFloor(double z)
        {
            int lo = -1, hi = _n - 1;
            while (lo < hi)
            {
                int m = (lo + hi + 1) / 2;
                if (MidZ(m) <= z + BambuEpsNm)
                {
                    lo = m;
                }
                else
                {
                    hi = m - 1;
                }
            }

            return lo;
        }

        /// <summary>成形（Bambu 版）：按树并行，树内逐枝扫管切片、根部处理、按层累积，再做整树连通保留，最后按树序归并成各层切片之并。</summary>
        internal Shaped DrawBambu()
        {
            List<List<Branch>> trees = Trees();
            var results = new BambuTree[trees.Count];
            Parallel.For(0, trees.Count, _parallel, t =>
            {
                var tree = new BambuTree();
                foreach (Branch b in trees[t])
                {
                    DrawBranchBambu(b, tree);
                }

                results[t] = tree;
            });

            // 整树连通保留（keep_main）〔Bambu TreeSupport3D.cpp〕：各树独立，按树并行。
            var kept = new SortedDictionary<int, (PolygonSet Base, PolygonSet Bottom)>[trees.Count];
            Parallel.For(0, trees.Count, _parallel, t => kept[t] = KeepMain(trees[t], results[t]));

            var baseRings = new List<Point2[]>[_n];
            var contactRings = new List<Point2[]>[_n];
            for (int l = 0; l < _n; l++)
            {
                baseRings[l] = [];
                contactRings[l] = [];
            }

            for (int t = 0; t < trees.Count; t++)
            {
                _extension += results[t].Extension;
                foreach ((int l, (PolygonSet b, PolygonSet c)) in kept[t])
                {
                    for (int i = 0; i < b.Count; i++)
                    {
                        baseRings[l].AddRange(b[i].Rings());
                    }

                    for (int i = 0; i < c.Count; i++)
                    {
                        contactRings[l].AddRange(c[i].Rings());
                    }
                }
            }

            var layers = new ShapedLayer[_n];
            Parallel.For(0, _n, _parallel, l =>
            {
                using var scope = Geo.Region.Clipper.Clipper1Channel.At(l);
                List<Point2[]> br = baseRings[l], cr = contactRings[l];
                layers[l] = new ShapedLayer(Ops(g => g.UnionRings(br)), Ops(g => g.UnionRings(cr)));
            });

            // Bambu 不补顶盖（成形时补顶盖的一段在 Bambu 里是 #if 0）。
            return new Shaped(layers, [], _iterations, _extension);
        }

        private void DrawBranchBambu(Branch b, BambuTree tree)
        {
            var mesh = new TubeMesh();
            var caps = new List<SplitCap>();
            (double zmin, double zmax) = ExtrudeBambu(b, mesh, caps);
            TreeNode front = _node[b.Path[0]], back = _node[b.Path[^1]];

            // 网格与半球的 Z 范围换成层号时按层中面。
            int meshBegin = b.HasRoot ? front.Layer : Math.Min(front.Layer, MidCeil(zmin));
            int meshEnd = (b.HasTip ? back.Layer : Math.Max(back.Layer, MidFloor(zmax))) + 1;
            int layerBegin = meshBegin, layerEnd = meshEnd;
            var prepared = new List<(SplitCap Cap, int Begin, int End, int Steps, double X2x, double X2y, double Y2x, double Y2y)>();
            foreach (SplitCap sc in caps)
            {
                var pc = PrepareCap(sc);
                if (pc.Begin >= pc.End)
                {
                    continue;
                }

                layerBegin = Math.Min(layerBegin, pc.Begin);
                layerEnd = Math.Max(layerEnd, pc.End);
                prepared.Add(pc);
            }

            if (b.HasRoot)
            {
                layerBegin = Math.Max(layerBegin, front.Layer);
            }

            if (b.HasTip)
            {
                layerEnd = Math.Min(layerEnd, back.Layer + 1);
            }

            layerBegin = Math.Max(layerBegin, 0);
            layerEnd = Math.Min(layerEnd, _n);
            if (layerBegin >= layerEnd)
            {
                return;
            }

            int count = layerEnd - layerBegin;
            var rings = new List<Point2[]>[count];
            int clipBegin = Math.Max(meshBegin, layerBegin), clipEnd = Math.Min(meshEnd, layerEnd);
            for (int l = layerBegin; l < layerEnd; l++)
            {
                _ct.ThrowIfCancellationRequested();
                rings[l - layerBegin] = l >= clipBegin && l < clipEnd ? mesh.Slice(MidZ(l)) : [];
            }

            // 平盖处的半球按解析式切出补进对应层。
            foreach (var pc in prepared)
            {
                int ib = Math.Max(pc.Begin, layerBegin), ie = Math.Min(pc.End, layerEnd);
                for (int l = ib; l < ie; l++)
                {
                    if (HemisphereSlice(pc.Cap, MidZ(l), pc.Steps, pc.X2x, pc.X2y, pc.Y2x, pc.Y2y) is Point2[] poly)
                    {
                        rings[l - layerBegin].Add(poly);
                    }
                }
            }

            // 贴盘脚只加在到床的单根树干上，不改扫管半径。
            if (b.HasRoot)
            {
                PlateFoot(b, layerBegin, rings);
            }

            // 各片减零半径、最小 XY 的碰撞（含床外等外部障碍，即原版再与床面求交）。
            var slices = new List<PolygonSet>(count);
            for (int j = 0; j < count; j++)
            {
                int layer = layerBegin + j;
                List<Point2[]> r = rings[j];
                using var scope = Geo.Region.Clipper.Clipper1Channel.At(layer);
                slices.Add(r.Count == 0 ? PolygonSet.Empty : Ops(g => RemoveTiny(g.DifferenceClipped(g.UnionRings(r), _v.Collision(0, layer, true), safety: true))));
            }

            var bottom = new List<PolygonSet>();
            int numEmpty = 0;
            int nBot = _s.Common.BottomInterfaceLayers;
            if (slices[0].Count == 0)
            {
                while (numEmpty < slices.Count && slices[numEmpty].Count == 0)
                {
                    numEmpty++;
                }
            }
            else if (b.HasRoot)
            {
                if (front.RootGracious)
                {
                    if (nBot > 0)
                    {
                        int lb = layerBegin;
                        PolygonSet first = slices[0];
                        using var scope = Geo.Region.Clipper.Clipper1Channel.At(lb);
                        bottom.Add(Ops(g => RemoveTiny(g.IntersectClipped(first, _v.Placeable(0, lb), safety: true))));
                    }
                }
                else if (layerBegin > 0)
                {
                    // 非优雅落模型的根一直向下补，直到剩余面积 < max(0.2·π·r²_底, 0.5·π·R_b²) 或到床（Bambu 的 nofloat）。
                    double rb = front.RadiusNm;
                    double minArea = Math.PI * (double)_p.BranchRadiusNm * _p.BranchRadiusNm;
                    double stop = Math.Max(0.2 * Math.PI * rb * rb, 0.5 * minArea);
                    var extra = new List<PolygonSet>();
                    PolygonSet rest = PolygonSet.Empty;
                    for (int l = layerBegin - 1; l >= 0; l--)
                    {
                        _ct.ThrowIfCancellationRequested();
                        int cl = l;
                        PolygonSet prev = rest.Count == 0 ? slices[0] : rest;
                        using var scope = Geo.Region.Clipper.Clipper1Channel.At(l);
                        rest = Ops(g => RemoveTiny(g.DifferenceClipped(prev, _v.Collision(0, cl, false), safety: true)));
                        if (TreeGeometry.Area(rest) < stop)
                        {
                            break;
                        }

                        extra.Add(rest);
                    }

                    if (nBot > 0)
                    {
                        // 照原版下标：第 i 片（自上而下）与层 layer_begin − i − 1 的可落区之交，从倒数第二片起向上排。
                        for (int i = extra.Count - 2; i >= 0; i--)
                        {
                            int pl = layerBegin - i - 1;
                            PolygonSet piece = extra[i];
                            using var scope = Geo.Region.Clipper.Clipper1Channel.At(pl);
                            bottom.Add(Ops(g => RemoveTiny(g.IntersectClipped(piece, _v.Placeable(0, pl), safety: true))));
                        }
                    }

                    layerBegin -= extra.Count;
                    tree.Extension += extra.Count;
                    extra.Reverse();
                    slices.InsertRange(0, extra);
                }
            }

            layerBegin += numEmpty;
            layerEnd = layerBegin - numEmpty + slices.Count;
            while (slices.Count > 0 && slices[^1].Count == 0)
            {
                slices.RemoveAt(slices.Count - 1);
                layerEnd--;
            }

            if (layerBegin >= layerEnd)
            {
                return;
            }

            layerBegin -= numEmpty;
            for (int j = 0; j < slices.Count; j++)
            {
                PolygonSet src = slices[j];
                if (src.Count == 0)
                {
                    continue;
                }

                int l = layerBegin + j;
                if (!tree.Layers.TryGetValue(l, out (List<Point2[]> Base, List<Point2[]> Bottom) dst))
                {
                    dst = ([], []);
                    tree.Layers[l] = dst;
                }

                for (int i = 0; i < src.Count; i++)
                {
                    dst.Base.AddRange(src[i].Rings());
                }

                if (j < bottom.Count)
                {
                    PolygonSet c = bottom[j];
                    for (int i = 0; i < c.Count; i++)
                    {
                        dst.Bottom.AddRange(c[i].Rings());
                    }
                }
            }
        }

        /// <summary>
        /// 整树连通保留（keep_main）〔Bambu TreeSupport3D.cpp〕：各层并起来后拆块，以本树各枝节点圆心（在块内或离块边 25 µm 内）为种子，
        /// 沿上下相邻层的重叠反复传播直到不动；只留标记的块，底部接触与之求交。
        /// </summary>
        private SortedDictionary<int, (PolygonSet Base, PolygonSet Bottom)> KeepMain(List<Branch> branches, BambuTree tree)
        {
            var result = new SortedDictionary<int, (PolygonSet Base, PolygonSet Bottom)>();
            if (tree.Layers.Count == 0)
            {
                return result;
            }

            int first = int.MaxValue, last = int.MinValue;
            foreach (int l in tree.Layers.Keys)
            {
                first = Math.Min(first, l);
                last = Math.Max(last, l);
            }

            int n = last - first + 1;
            var parts = new PolygonSet[n][];
            var boxes = new BoundingBox2[n][];
            var bottoms = new PolygonSet[n];
            var keep = new bool[n][];
            for (int i = 0; i < n; i++)
            {
                int l = first + i;
                if (!tree.Layers.TryGetValue(l, out (List<Point2[]> Base, List<Point2[]> Bottom) s))
                {
                    parts[i] = [];
                    boxes[i] = [];
                    bottoms[i] = PolygonSet.Empty;
                    keep[i] = [];
                    continue;
                }

                using var scope = Geo.Region.Clipper.Clipper1Channel.At(l);
                PolygonSet u = Ops(g => g.UnionRings(s.Base));
                bottoms[i] = s.Bottom.Count == 0 ? PolygonSet.Empty : Ops(g => g.UnionRings(s.Bottom));
                parts[i] = new PolygonSet[u.Count];
                boxes[i] = new BoundingBox2[u.Count];
                for (int j = 0; j < u.Count; j++)
                {
                    parts[i][j] = PolygonSet.Create([u[j]]);
                    boxes[i][j] = TreeGeometry.Box(parts[i][j]);
                }

                keep[i] = new bool[u.Count];
            }

            foreach (Branch b in branches)
            {
                foreach (int gi in b.Path)
                {
                    int i = _node[gi].Layer - first;
                    if (i < 0 || i >= n || parts[i].Length == 0)
                    {
                        continue;
                    }

                    var axis = new Point2((long)_x[gi], (long)_y[gi]);
                    for (int j = 0; j < parts[i].Length; j++)
                    {
                        if (!keep[i][j] && (TreeGeometry.Contains(parts[i][j], axis) || BoundaryDistance(parts[i][j], axis) < AxisTouchNm))
                        {
                            keep[i][j] = true;
                        }
                    }
                }
            }

            // 一个方向扫一遍：与相邻层已保留块重叠的块标为保留；反复上下扫直到不动（原版注释：单趟不是连通分量，之字形连通会丢）。
            bool Overlaps(int i, int j, int p)
            {
                BoundingBox2 box = boxes[i][j];
                for (int k = 0; k < parts[p].Length; k++)
                {
                    if (!keep[p][k] || !Intersects(box, boxes[p][k]))
                    {
                        continue;
                    }

                    PolygonSet a = parts[i][j], c = parts[p][k];
                    if (Ops(g => g.Intersect(a, c)).Count > 0)
                    {
                        return true;
                    }
                }

                return false;
            }

            bool Sweep(bool up)
            {
                bool changed = false;
                for (int s = 1; s < n; s++)
                {
                    int i = up ? s : n - 1 - s;
                    int p = up ? i - 1 : i + 1;
                    for (int j = 0; j < parts[i].Length; j++)
                    {
                        if (!keep[i][j] && Overlaps(i, j, p))
                        {
                            keep[i][j] = true;
                            changed = true;
                        }
                    }
                }

                return changed;
            }

            bool any = true;
            while (any)
            {
                _ct.ThrowIfCancellationRequested();
                bool upChanged = Sweep(true);
                bool downChanged = Sweep(false);
                any = upChanged || downChanged;
            }

            for (int i = 0; i < n; i++)
            {
                if (parts[i].Length == 0)
                {
                    continue;
                }

                var keptParts = new List<Polygon>();
                for (int j = 0; j < parts[i].Length; j++)
                {
                    if (keep[i][j])
                    {
                        keptParts.Add(parts[i][j][0]);
                    }
                }

                if (keptParts.Count == 0)
                {
                    continue;
                }

                PolygonSet k = PolygonSet.Create(keptParts);
                PolygonSet bot = bottoms[i];
                if (bot.Count > 0)
                {
                    int l = first + i;
                    using var scope = Geo.Region.Clipper.Clipper1Channel.At(l);
                    bot = Ops(g => g.Intersect(bot, k));
                }

                result[first + i] = (k, bot);
            }

            return result;
        }

        private static bool Intersects(BoundingBox2 a, BoundingBox2 b) =>
            !a.IsEmpty && !b.IsEmpty && a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y;

        /// <summary>点到块各环的最近距离（nm；原版 move_inside 把点挪到最近边界点后量位移）。</summary>
        private static double BoundaryDistance(PolygonSet part, Point2 p)
        {
            double best = double.MaxValue;
            for (int i = 0; i < part.Count; i++)
            {
                foreach (Point2[] r in part[i].Rings())
                {
                    for (int k = 0; k < r.Length; k++)
                    {
                        Point2 a = r[k], c = r[k + 1 == r.Length ? 0 : k + 1];
                        (_, _, double d2) = NearestMm(a, c, p.X * 1e-6, p.Y * 1e-6);
                        best = Math.Min(best, d2);
                    }
                }
            }

            return best == double.MaxValue ? best : Math.Sqrt(best) * 1e6;
        }

        /// <summary>
        /// 贴盘脚〔Bambu TreeSupport3D.cpp append_organic_plate_foot_slices〕：到床的根所在段，自根起至多 ⌈min(1.2 mm, R_bp − r_根) / (h·tan 12°)⌉ 个节点，
        /// 各节点所在层加一圆：半径从 r_脚 = min(R_bp, r_干 + 1.2 mm, r_干 + (z1 − z0)·h·tan 12°) 按 s = 1 − (1 − t)² 过渡到树干半径（圆按 r/100 的弦高离散）。
        /// </summary>
        private void PlateFoot(Branch b, int layerBegin, List<Point2[]>[] rings)
        {
            List<int> path = b.Path;
            if (path.Count < 2 || rings.Length == 0)
            {
                return;
            }

            TreeNode root = _node[path[0]];
            if (!root.ToBuildPlate)
            {
                return;
            }

            long rRoot = root.RadiusNm, rCap = _p.BuildPlateRadiusNm;
            if (rRoot <= 0 || rCap <= 0 || rRoot >= rCap)
            {
                return;
            }

            double perLayer = PlateFootTan * _p.LayerHeightNm;
            long brim = (long)PlateFootBrimNm;
            if (perLayer <= 0)
            {
                return;
            }

            long maxFlare = Math.Min(brim, rCap - rRoot);
            if (maxFlare <= 0)
            {
                return;
            }

            long needed = (long)Math.Ceiling(maxFlare / perLayer);
            if (needed == 0)
            {
                return;
            }

            int top = (int)Math.Min(needed, path.Count - 1);
            if (top == 0)
            {
                return;
            }

            TreeNode elTop = _node[path[top]];
            long rTrunk = elTop.RadiusNm;
            int z0 = root.Layer, z1 = elTop.Layer;
            if (z1 <= z0)
            {
                return;
            }

            long rPlate = Math.Min(rCap, rTrunk + brim);
            rPlate = Math.Min(rPlate, Infill.Lightning.LightningSupport.RoundAway(rTrunk + ((z1 - z0) * perLayer)));
            if (rPlate <= rRoot || rPlate <= rTrunk)
            {
                return;
            }

            for (int k = 0; k <= top; k++)
            {
                int gi = path[k];
                TreeNode el = _node[gi];
                int si = el.Layer - layerBegin;
                if (si < 0 || si >= rings.Length)
                {
                    continue;
                }

                double t = (double)(el.Layer - z0) / (z1 - z0);
                double s = 1.0 - ((1.0 - t) * (1.0 - t));
                long target = Infill.Lightning.LightningSupport.RoundAway(rPlate + (s * (rTrunk - rPlate)));
                if (target <= 0)
                {
                    continue;
                }

                Point2[] circle = TreeGeometry.LixCircle(target, Math.Max(target / 100.0, 1.0));
                var c = new Point2((long)_x[gi], (long)_y[gi]);
                for (int i = 0; i < circle.Length; i++)
                {
                    circle[i] = new Point2(circle[i].X + c.X, circle[i].Y + c.Y);
                }

                rings[si].Add(circle);
            }
        }

        // ---- 扫管 ----

        /// <summary>
        /// 扫管〔Bambu extrude_branch〕：少于 3 个节点直接成一段管；否则求各节点截面圆（端点取端段方向、中间取平分方向），
        /// 相邻两圆在三维里相交的边单独成一段胶囊，其余连续段各成一段；相邻段在共享节点处平盖封口，平盖处记待补半球（<paramref name="caps"/>）。返回网格 Z 范围。
        /// </summary>
        private (double ZMin, double ZMax) ExtrudeBambu(Branch b, TubeMesh m, List<SplitCap> caps)
        {
            List<int> path = b.Path;
            int n = path.Count;
            if (n < 3)
            {
                return Tube(path, 0, n - 1, m, false, false);
            }

            var pos = new V3[n];
            var rad = new double[n];
            var nor = new V3[n];
            for (int i = 0; i < n; i++)
            {
                int g = path[i];
                pos[i] = new V3(_x[g], _y[g], Z(_node[g].Layer));
                rad[i] = _node[g].RadiusNm;
            }

            nor[0] = (pos[1] - pos[0]).Normalized();
            nor[n - 1] = (pos[n - 1] - pos[n - 2]).Normalized();
            for (int i = 1; i + 1 < n; i++)
            {
                V3 v1 = (pos[i] - pos[i - 1]).Normalized();
                V3 v2 = (pos[i + 1] - pos[i]).Normalized();
                nor[i] = (v1 + v2).Normalized();
            }

            var unsafeEdge = new bool[n - 1];
            bool any = false;
            for (int k = 0; k + 1 < n; k++)
            {
                if (SectionCirclesIntersect(pos[k], nor[k], rad[k], pos[k + 1], nor[k + 1], rad[k + 1]))
                {
                    unsafeEdge[k] = true;
                    any = true;
                }
            }

            if (!any)
            {
                return Tube(path, 0, n - 1, m, false, false);
            }

            double zmin = double.MaxValue, zmax = double.MinValue;
            void Emit(int begin, int end)
            {
                (double lo, double hi) = Tube(path, begin, end, m, begin > 0, end < n - 1);
                zmin = Math.Min(zmin, lo);
                zmax = Math.Max(zmax, hi);
                if (end > begin)
                {
                    if (begin > 0)
                    {
                        caps.Add(new SplitCap(pos[begin], (pos[begin + 1] - pos[begin]).Normalized(), rad[begin], true));
                    }

                    if (end < n - 1)
                    {
                        caps.Add(new SplitCap(pos[end], (pos[end] - pos[end - 1]).Normalized(), rad[end], false));
                    }
                }
            }

            int runStart = 0;
            for (int k = 0; k + 1 < n; k++)
            {
                if (unsafeEdge[k])
                {
                    if (runStart < k)
                    {
                        Emit(runStart, k);
                    }

                    Emit(k, k + 1);
                    runStart = k + 1;
                }
            }

            if (runStart < n - 1)
            {
                Emit(runStart, n - 1);
            }

            return (zmin, zmax);
        }

        /// <summary>
        /// 一段闭合管〔Bambu extrude_branch_tube〕：节点 <paramref name="begin"/>..<paramref name="end"/>（含）；两端各为半球帽或（分段处）平盖。
        /// 底端半球停在赤道之前一步（原版循环 1..nsteps−1）。返回本段全部顶点的 Z 范围。
        /// </summary>
        private (double ZMin, double ZMax) Tube(List<int> path, int begin, int end, TubeMesh m, bool flatBottom, bool flatTop)
        {
            int from = m.VertexCount;
            (int, int) prev = default;
            V3 nprev;
            for (int ip = begin + 1; ip <= end; ip++)
            {
                int ga = path[ip - 1], gb = path[ip];
                var p1 = new V3(_x[ga], _y[ga], Z(_node[ga].Layer));
                var p2 = new V3(_x[gb], _y[gb], Z(_node[gb].Layer));
                V3 v1 = (p2 - p1).Normalized();
                if (ip == begin + 1)
                {
                    nprev = v1;
                    double r = _node[ga].RadiusNm;
                    if (flatBottom)
                    {
                        int fan = m.Add(p1);
                        prev = m.Circle(p1, nprev, r);
                        m.Fan(fan, prev, false);
                    }
                    else
                    {
                        double step = TubeMesh.AngleStep(r);
                        int ns = (int)Math.Ceiling(Math.PI / (2 * step));
                        if (ns < 2)
                        {
                            // 原版此时循环不执行（只在半径不到约 0.05 mm 时出现）；改平盖收口，网格仍闭合。
                            int fan = m.Add(p1);
                            prev = m.Circle(p1, nprev, r);
                            m.Fan(fan, prev, false);
                        }
                        else
                        {
                            step = Math.PI / (2 * ns);
                            int apex = m.Add(p1 - (nprev * r));
                            double a = step;
                            for (int i = 1; i < ns; i++, a += step)
                            {
                                (int, int) ring = m.Circle(p1 - (nprev * (r * Math.Cos(a))), nprev, r * Math.Sin(a));
                                if (i == 1)
                                {
                                    m.Fan(apex, ring, false);
                                }
                                else
                                {
                                    m.Strip(prev, ring);
                                }

                                prev = ring;
                            }
                        }
                    }
                }

                if (ip == end)
                {
                    V3 ncur = v1;
                    double r = _node[gb].RadiusNm;
                    if (flatTop)
                    {
                        (int, int) ring = m.Circle(p2, ncur, r);
                        m.Strip(prev, ring);
                        int fan = m.Add(p2);
                        m.Fan(fan, ring, true);
                    }
                    else
                    {
                        double step = TubeMesh.AngleStep(r);
                        int ns = Math.Max(1, (int)Math.Ceiling(Math.PI / (2 * step)));
                        step = Math.PI / (2 * ns);
                        double a = Math.PI / 2;
                        for (int i = 0; i < ns; i++, a -= step)
                        {
                            (int, int) ring = m.Circle(p2 + (ncur * (r * Math.Cos(a))), ncur, r * Math.Sin(a));
                            m.Strip(prev, ring);
                            prev = ring;
                        }

                        int apex = m.Add(p2 + (ncur * r));
                        m.Fan(apex, prev, true);
                    }
                }
                else
                {
                    int gc = path[ip + 1];
                    var p3 = new V3(_x[gc], _y[gc], Z(_node[gc].Layer));
                    V3 v2 = (p3 - p2).Normalized();
                    V3 ncur = (v1 + v2).Normalized();
                    (int, int) ring = m.Circle(p2, ncur, _node[gb].RadiusNm);
                    m.Strip(prev, ring);
                    prev = ring;
                }
            }

            return m.ZRange(from);
        }

        // ---- 平盖处补半球 ----

        /// <summary>
        /// 半球的层范围与离散参数〔Bambu prepare_split_cap〕：把半球写成 m·(q − c) ≤ 0，m 为下端取轴向、上端取反向；
        /// 轴倾斜时半球越过中心水平面 r·√(1 − m_z²)，扫描范围按此取，再按层中面换成层号。
        /// </summary>
        private (SplitCap Cap, int Begin, int End, int Steps, double X2x, double X2y, double Y2x, double Y2y) PrepareCap(SplitCap sc)
        {
            int steps = HemisphereSteps(sc.Radius);
            (double x2x, double x2y, double y2x, double y2y) = DiskBasis(sc.Normal);
            V3 m = sc.Bottom ? sc.Normal : sc.Normal * -1;
            double mz = Math.Clamp(m.Z, -1.0, 1.0);
            double reach = sc.Radius * Math.Sqrt(Math.Max(0.0, 1.0 - (mz * mz)));
            double zlo = sc.Center.Z - (mz < 0 ? reach : sc.Radius);
            double zhi = sc.Center.Z + (mz > 0 ? reach : sc.Radius);
            int begin = Math.Max(MidCeil(zlo), 0);
            int end = Math.Min(MidFloor(zhi) + 1, _n);
            return (sc, begin, end, steps, x2x, x2y, y2x, y2y);
        }

    }

    /// <summary>两个截面圆在三维里是否相交〔Bambu section_circles_intersect〕：近乎平行不算；各圆须越过对方平面，且两圆在两平面交线上的弦重叠。</summary>
    internal static bool SectionCirclesIntersect(V3 p1, V3 n1, double r1, V3 p2, V3 n2, double r2)
    {
        double cos = Math.Clamp((n1.X * n2.X) + (n1.Y * n2.Y) + (n1.Z * n2.Z), -1.0, 1.0);
        double sin = Math.Sqrt(Math.Max(0.0, 1.0 - (cos * cos)));
        if (sin < 1e-4)
        {
            return false;
        }

        V3 delta = p1 - p2;
        double d1 = Dot(n2, delta);
        double d2 = Dot(n1, delta);
        if (Math.Abs(d1) > r1 * sin || Math.Abs(d2) > r2 * sin)
        {
            return false;
        }

        V3 e = V3.Cross(n1, n2);
        double axial = Math.Abs(Dot(e, delta)) / sin;
        double h1 = Math.Sqrt(Math.Max(0.0, (r1 * r1) - ((d1 / sin) * (d1 / sin))));
        double h2 = Math.Sqrt(Math.Max(0.0, (r2 * r2) - ((d2 / sin) * (d2 / sin))));
        return axial <= h1 + h2;
    }

    private static double Dot(V3 a, V3 b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    internal static int HemisphereSteps(double radiusNm)
    {
        const double eps = 0.015;
        double r = Math.Max(radiusNm * 1e-6, eps);
        double step = 2.0 * Math.Acos(Math.Clamp(1.0 - (eps / r), -1.0, 1.0));
        return Math.Max(3, (int)Math.Ceiling(2.0 * Math.PI / Math.Max(step, 1e-6)));
    }

    private static (double X2x, double X2y, double Y2x, double Y2y) DiskBasis(V3 n)
    {
        V3 x3 = V3.Cross(n, new V3(0, -1, 0));
        if (Dot(x3, x3) < 1e-12)
        {
            x3 = V3.Cross(n, new V3(1, 0, 0));
        }

        double x = x3.X, y = x3.Y;
        double l2 = (x * x) + (y * y);
        if (l2 < 1e-12)
        {
            x = 1;
            y = 0;
        }
        else
        {
            double l = Math.Sqrt(l2);
            x /= l;
            y /= l;
        }

        return (x, y, -y, x);
    }

    /// <summary>
    /// 半球在高度 <paramref name="z"/> 的水平截面〔Bambu hemisphere_slice_polygon〕：半径 √(r² − dz²) 的正多边形，再截去平面另一侧
    /// （n_xy·p ≤ n·c − n_z·dz 为下端，反号为上端）；轴竖直时只按赤道取一侧。没有截面时 null。坐标 nm，逆时针。
    /// </summary>
    internal static Point2[]? HemisphereSlice(SplitCap cap, double z, int steps, double x2x, double x2y, double y2x, double y2y)
    {
        double dz = z - cap.Center.Z;
        if (Math.Abs(dz) >= cap.Radius - BambuEpsNm)
        {
            return null;
        }

        double rho = Math.Sqrt(Math.Max(0.0, (cap.Radius * cap.Radius) - (dz * dz)));
        if (rho < BambuEpsNm)
        {
            return null;
        }

        var disk = new List<Point2>(steps + 2);
        double da = 2.0 * Math.PI / steps;
        for (int i = 0; i < steps; i++)
        {
            double a = da * i;
            double px = cap.Center.X + (rho * ((x2x * Math.Cos(a)) + (y2x * Math.Sin(a))));
            double py = cap.Center.Y + (rho * ((x2y * Math.Cos(a)) + (y2y * Math.Sin(a))));
            disk.Add(new Point2((long)px, (long)py));
        }

        V3 n = cap.Normal;
        double nxy = Math.Sqrt((n.X * n.X) + (n.Y * n.Y));
        if (nxy > 1e-6)
        {
            double rhs = (n.X * cap.Center.X) + (n.Y * cap.Center.Y) - (n.Z * dz);
            disk = cap.Bottom ? ClipHalfPlane(disk, n.X, n.Y, rhs) : ClipHalfPlane(disk, -n.X, -n.Y, -rhs);
            if (disk.Count < 3)
            {
                return null;
            }
        }
        else if ((cap.Bottom && dz > BambuEpsNm) || (!cap.Bottom && dz < -BambuEpsNm))
        {
            return null;
        }

        Point2[] ring = [.. disk];
        double area2 = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
            area2 += ((double)a.X * b.Y) - ((double)b.X * a.Y);
        }

        if (area2 < 0)
        {
            Array.Reverse(ring);
        }

        return ring;
    }

    /// <summary>凸多边形保留 ax·x + ay·y ≤ c 的一侧，在边上插交点〔Bambu clip_convex_polygon_halfplane〕。原版按 mm 判"在内"（≤ EPSILON），这里坐标为 nm，容差同为 1e-4 mm。</summary>
    private static List<Point2> ClipHalfPlane(List<Point2> poly, double ax, double ay, double c)
    {
        var output = new List<Point2>(poly.Count + 2);
        if (poly.Count < 3)
        {
            return output;
        }

        double Side(Point2 p) => (ax * p.X) + (ay * p.Y) - c;
        static Point2 Hit(Point2 p, Point2 q, double sp, double sq)
        {
            double t = Math.Clamp(sp / (sp - sq), 0.0, 1.0);
            return new Point2((long)(p.X + (t * (q.X - p.X))), (long)(p.Y + (t * (q.Y - p.Y))));
        }

        int count = poly.Count;
        for (int i = 0; i < count; i++)
        {
            Point2 p = poly[i], q = poly[(i + 1) % count];
            double sp = Side(p), sq = Side(q);
            bool pin = sp <= BambuEpsNm, qin = sq <= BambuEpsNm;
            if (pin && qin)
            {
                output.Add(q);
            }
            else if (pin)
            {
                output.Add(Hit(p, q, sp, sq));
            }
            else if (qin)
            {
                output.Add(Hit(p, q, sp, sq));
                output.Add(q);
            }
        }

        return output;
    }
}
