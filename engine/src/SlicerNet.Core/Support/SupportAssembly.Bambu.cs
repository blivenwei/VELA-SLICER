using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill.Lightning;

namespace SlicerNet.Core.Support;

internal static partial class SupportAssembly
{
    /// <summary>闪电悬垂块的面积窗口：小于 0.02 mm² 为挤出噪声，大于 50 mm² 为不同树枝之间的空隙〔Bambu TreeSupport3D.cpp〕。</summary>
    private const double LightningMinFeedMm2 = 0.02;
    private const double LightningMaxFeedMm2 = 50.0;

    /// <summary>闪电线短于 1 mm 的去掉〔Bambu TreeSupport3D.cpp〕。</summary>
    internal const long LightningMinLineNm = 1_000_000;

    private sealed partial class Assembler
    {
        /// <summary>各层的闪电线（Bambu 版，物体坐标、开折线）；Orca 版为 null。</summary>
        private List<Point2[]>[]? _lightning;

        /// <summary>中空树干里的闪电线〔Bambu TreeSupport3D.cpp organic_lightning_infill〕：<paramref name="bases"/>、<paramref name="top"/>、
        /// <paramref name="bottom"/> 为成形后、界面投影之前的基体、顶部接触与底部接触。算法按原版，见代码。</summary>
        private void BambuLightning(PolygonSet[] bases, PolygonSet[] top, PolygonSet[] bottom, LightningParameters p)
        {
            int n = _n;
            long lw = _p.LineWidthNm;
            long hw = lw / 2;
            double minFeed = LightningMinFeedMm2 * 1e12, maxFeed = LightningMaxFeedMm2 * 1e12;
            var support = new PolygonSet[n];
            var sheaths = new PolygonSet[n];
            Parallel.For(0, n, _parallel, k =>
            {
                using var scope = Geo.Region.Clipper.Clipper1Channel.At(k);
                PolygonSet b = bases[k], t = top[k], c = bottom[k];
                support[k] = b.Count + t.Count + c.Count == 0 ? PolygonSet.Empty : Ops(g => g.Union([b, c, t]));
                PolygonSet s = support[k];
                sheaths[k] = s.Count == 0 ? PolygonSet.Empty
                    : Ops(g => g.Difference(g.Offset(s, hw, JoinKind.Miter, 3.0), g.Offset(s, -hw, JoinKind.Miter, 3.0)));
            });

            PolygonSet HolesOf(PolygonSet s)
            {
                var holes = new List<Point2[]>();
                for (int i = 0; i < s.Count; i++)
                {
                    Polygon poly = s[i];
                    for (int h = 0; h < poly.HoleCount; h++)
                    {
                        Point2[] ring = poly.Hole(h).ToArray();
                        double a = Math.Abs(SignedArea(ring));
                        if (a >= minFeed && a <= maxFeed)
                        {
                            holes.Add(ring);
                        }
                    }
                }

                return holes.Count == 0 ? PolygonSet.Empty : Ops(g => g.UnionRings(holes));
            }

            PolygonSet FilterArea(PolygonSet s, bool upper)
            {
                var keep = new List<Polygon>(s.Count);
                for (int i = 0; i < s.Count; i++)
                {
                    double a = TreeGeometry.Area(PolygonSet.Create([s[i]]));
                    if (a >= minFeed && (!upper || a <= maxFeed))
                    {
                        keep.Add(s[i]);
                    }
                }

                return keep.Count == s.Count ? s : keep.Count == 0 ? PolygonSet.Empty : PolygonSet.Create(keep);
            }

            var overhangs = new PolygonSet[n];
            overhangs[0] = PolygonSet.Empty;
            Parallel.For(1, Math.Max(1, n), _parallel, k =>
            {
                overhangs[k] = PolygonSet.Empty;
                PolygonSet here = sheaths[k];
                if (here.Count == 0)
                {
                    return;
                }

                using var scope = Geo.Region.Clipper.Clipper1Channel.At(k);
                PolygonSet below = sheaths[k - 1];
                long tol = _grid[k].ThicknessNm > 0 ? _grid[k].ThicknessNm : _p.LayerHeightNm;
                PolygonSet floating = below.Count == 0 ? here : Ops(g => g.Difference(here, g.Offset(below, tol, JoinKind.Miter, 3.0)));
                if (floating.Count == 0)
                {
                    return;
                }

                var interior = new List<PolygonSet>();
                PolygonSet s = support[k];
                for (int i = 0; i < s.Count; i++)
                {
                    PolygonSet outer = PolygonSet.Create([(s[i].Outer.ToArray(), Array.Empty<Point2[]>())]);
                    PolygonSet inset = Ops(g => g.Offset(outer, -lw, JoinKind.Miter, 3.0));
                    if (inset.Count > 0)
                    {
                        interior.Add(inset);
                    }
                }

                if (interior.Count == 0)
                {
                    return;
                }

                PolygonSet f0 = floating;
                floating = Ops(g => g.Intersect(f0, g.Union(interior)));
                floating = FilterArea(floating, upper: true);
                if (floating.Count == 0)
                {
                    return;
                }

                PolygonSet voids = Ops(g => g.Union([HolesOf(support[k]), HolesOf(support[k - 1])]));
                PolygonSet f1 = floating;
                PolygonSet feed = voids.Count == 0 ? floating : Ops(g => g.Union([f1, g.Intersect(g.Offset(f1, lw, JoinKind.Miter, 3.0), voids)]));
                feed = FilterArea(feed, upper: false);
                if (feed.Count == 0)
                {
                    return;
                }

                // 保险：悬垂裁在本层截面的包围盒内，否则距离场擦不掉它、生长不终止。
                BoundingBox2 box = TreeGeometry.Box(s);
                if (s.Count == 0 || box.IsEmpty)
                {
                    return;
                }

                PolygonSet rect = PolygonSet.Create([([box.Min, new Point2(box.Max.X, box.Min.Y), box.Max, new Point2(box.Min.X, box.Max.Y)], Array.Empty<Point2[]>())]);
                PolygonSet f2 = feed;
                overhangs[k] = Ops(g => g.Intersect(f2, rect));
            });

            bool fed = false;
            for (int k = 0; k < n && !fed; k++)
            {
                fed = overhangs[k].Count > 0;
            }

            if (!fed)
            {
                return;
            }

            var contours = new List<List<Point2[]>>(n);
            var feeds = new List<List<Point2[]>>(n);
            for (int k = 0; k < n; k++)
            {
                contours.Add(Infill.InfillGeometry.Rings(support[k]));
                feeds.Add(Infill.InfillGeometry.Rings(overhangs[k]));
            }

            LightningGenerator generator = Ops0(g => new LightningGenerator(g.Infill, contours, feeds, p, LightningCrossing.Quirk((0, 0)), _ct));

            var lines = new List<Point2[]>[n];
            Parallel.For(0, n, _parallel, k =>
            {
                lines[k] = [];
                LightningLayer layer = generator.Layer(k);
                if (layer.Roots.Count == 0)
                {
                    return;
                }

                using var scope = Geo.Region.Clipper.Clipper1Channel.At(k);
                PolygonSet s = support[k];
                var outers = new List<Point2[]>(s.Count);
                for (int i = 0; i < s.Count; i++)
                {
                    outers.Add(s[i].Outer.ToArray());
                }

                int layerIndex = k;
                PolygonSet foot = Ops(g => g.Offset(g.UnionRings(outers), -hw, JoinKind.Miter, 3.0));
                if (foot.Count > 0)
                {
                    foot = Ops(g => g.DifferenceClipped(foot, _v.Collision(0, layerIndex, true)));
                }

                if (foot.Count == 0)
                {
                    return;
                }

                var kept = new List<Point2[]>();
                foreach (Point2[] line in Ops0(g => layer.ToLines(g.Infill, foot, 0)))
                {
                    if (SupportToolpaths.Length(line, false) >= LightningMinLineNm)
                    {
                        kept.Add(line);
                    }
                }

                lines[k] = kept.Count > 1 ? Paths.ShortestPath.ChainPolylines(kept) : kept;
            });

            _lightning = lines;
        }

        /// <summary>贴盘的只有界面的层改作基体〔Bambu TreeSupport3D.cpp〕：整组没有一层树身、而第 0 层有界面区时，与它重叠的界面 / 过渡层不少于 3 层，就把第 0 层的界面改作基体；一两层的顶盖堆不动（改了就没有支撑了）。
        /// </summary>
        internal void BambuBedInterfaceToBase()
        {
            if (_n == 0 || _areas[0].Interface.Count == 0)
            {
                return;
            }

            for (int k = 0; k < _n; k++)
            {
                if (_areas[k].Base.Count > 0)
                {
                    return;
                }
            }

            PolygonSet bed = _areas[0].Interface;
            BoundingBox2 box = TreeGeometry.Box(bed);
            int stack = 0;
            for (int k = 0; k < _n && stack < 3; k++)
            {
                SupportCommon.LayerAreas a = _areas[k];
                foreach (PolygonSet r in (PolygonSet[])[a.Interface, a.Transition])
                {
                    if (r.Count > 0 && Overlap(TreeGeometry.Box(r), box) && Ops(g => g.Intersect(r, bed)).Count > 0)
                    {
                        stack++;
                        break;
                    }
                }
            }

            if (stack >= 3)
            {
                _areas[0].Base = bed;
                _areas[0].Interface = PolygonSet.Empty;
            }
        }

        private static bool Overlap(BoundingBox2 a, BoundingBox2 b) =>
            !a.IsEmpty && !b.IsEmpty && a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y;

        private T Ops0<T>(Func<SupportGeo, T> body)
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

        private static double SignedArea(Point2[] r)
        {
            double s = 0;
            for (int i = 0; i < r.Length; i++)
            {
                Point2 a = r[i], b = r[(i + 1) % r.Length];
                s += ((double)a.X * b.Y) - ((double)b.X * a.Y);
            }

            return s / 2;
        }
    }
}
