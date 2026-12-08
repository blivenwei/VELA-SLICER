using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

public static partial class TreeGrowth
{
    private sealed partial class Grower
    {
        /// <summary>
        /// 自下而上定点（原版 create_nodes_from_area 的行为）：第 0 层在影响区内取离"下一位置"最近的点；往上每层，父元素在其影响区内取离子元素圆心最近的点。
        /// 没有子元素的元素按根处理：到床的、或离尖端层数不足落模型最少高度且不支撑顶盖的删除；能优雅落模型的沿链向上找最高的可落位置（其下删去），否则就地落模型。
        /// 落模型的根照原版放、不另判。定点照原版不查位移、穿墙与碰撞：碰撞在生长时已从影响区减去，画枝时每片再减去碰撞区（<see cref="TreeShaping"/>）。
        /// </summary>
        internal void PlaceNodes()
        {
            if (_n == 0)
            {
                return;
            }

            List<TreeElement>? above = _n > 1 ? _layers[1] : null;
            if (above is not null)
            {
                foreach (TreeElement e in above)
                {
                    e.S.Marked = false;
                }
            }

            _ct.ThrowIfCancellationRequested();
            foreach (TreeElement e in _layers[0])
            {
                Point2 p0 = TreeGeometry.NearestInside(e.Area, e.S.NextPosition);
                e.S.Result = p0;
                SetParents(0, e, above);
            }

            for (int layer = 1; layer < _n; layer++)
            {
                _ct.ThrowIfCancellationRequested();
                List<TreeElement> current = _layers[layer];
                above = layer + 1 < _n ? _layers[layer + 1] : null;
                if (above is not null)
                {
                    foreach (TreeElement e in above)
                    {
                        e.S.Marked = false;
                    }
                }

                foreach (TreeElement e in current)
                {
                    if (!e.S.Deleted && e.S.Result is null)
                    {
                        if (e.S.ToBuildPlate || (e.S.DistanceToTop < _p.MinLayersToModel && !e.S.SupportsRoof))
                        {
                            if (!e.S.ToBuildPlate)
                            {
                                _shortToModel++;
                            }

                            e.S.Deleted = true;
                        }
                        else if (e.S.ToModelGracious)
                        {
                            PlaceGracious(layer, e);
                        }
                        else
                        {
                            PlaceSimple(e);
                        }
                    }

                    if (!e.S.Deleted && !e.S.Marked && e.S.TargetHeight == layer)
                    {
                        e.S.Deleted = true; // 只是一个尖端面、没有支撑它的元素（原版同样删除）
                    }

                    if (e.S.Deleted)
                    {
                        if (above is not null)
                        {
                            foreach (int pi in e.Parents)
                            {
                                above[pi].S.Result = null; // 父元素按根重判
                            }
                        }
                    }
                    else
                    {
                        SetParents(layer, e, above);
                    }
                }

                _v.ReleaseBelow(layer); // 自下而上扫过即释放
            }
        }

        /// <summary>
        /// 由子元素 <paramref name="e"/>（层 <paramref name="layer"/>）定上一层父元素的圆心：父元素在其影响区内取离子圆心最近的点〔Lix TreeSupport3D.cpp set_points_on_areas〕。
        /// 照原版不查位移（合并后可能超过移动上限）、不查圆心连线穿墙、不查碰撞。
        /// </summary>
        private void SetParents(int layer, TreeElement e, List<TreeElement>? above)
        {
            if (above is null || e.S.Result is not Point2 pc)
            {
                return;
            }

            foreach (int pi in e.Parents)
            {
                TreeElement parent = above[pi];
                if (parent.S.Deleted)
                {
                    continue;
                }

                Point2 cand = parent.S.Result ?? TreeGeometry.NearestInside(parent.Area, pc);
                _steps++;
                if (TreeGeometry.Dist(cand, pc) > _p.MoveSlowNm + Math.Max(0, DrawRadius(e.S) - DrawRadius(parent.S)))
                {
                    _stepsOverSlow++;
                }

                parent.S.Result = cand;
                parent.S.Marked = true;
            }
        }

        /// <summary>
        /// 优雅落模型（照原版 set_to_model_contact_to_model_gracious〔Lix TreeSupport3D.cpp〕）：从根沿单链向上（到合并处为止），找影响区与可落区相交的连续层，
        /// 取其中最高一层作根（其下删去），圆心取影响区内离"下一位置"最近的点；一层都没有时按就地落模型（<see cref="PlaceSimple"/>）。根处不查碰撞：画枝时每片都减去碰撞区
        /// （<see cref="TreeShaping"/>），落在模型上的部分不出线（对齐原版）。
        /// </summary>
        private void PlaceGracious(int layer, TreeElement first)
        {
            TreeElement? last = null;
            TreeElement e = first;
            int l = layer;
            while (true)
            {
                PolygonSet placeable = _v.Placeable(CollisionRadius(e.S), l);
                TreeElement cur = e;
                if (Ops(g => g.Intersect(cur.Area, placeable)).Count == 0)
                {
                    break;
                }

                last = e;
                if (e.Parents.Count != 1 || l + 1 >= _n)
                {
                    break;
                }

                e = _layers[l + 1][e.Parents[0]];
                l++;
            }

            if (last is null)
            {
                first.S.ToModelGracious = false;
                PlaceSimple(first);
                return;
            }

            e = first;
            for (l = layer; e != last; l++)
            {
                e.S.Deleted = true;
                e = _layers[l + 1][e.Parents[0]];
            }

            last.S.Result = TreeGeometry.NearestInside(last.Area, last.S.NextPosition);
            last.S.RestsOnModel = true;
        }

        /// <summary>就地落模型（照原版 set_to_model_contact_simple〔Lix TreeSupport3D.cpp〕）：影响区内离"下一位置"最近的点，不查碰撞（同 <see cref="PlaceGracious"/>）。</summary>
        private static void PlaceSimple(TreeElement e)
        {
            e.S.Result = TreeGeometry.NearestInside(e.Area, e.S.NextPosition);
            e.S.RestsOnModel = true;
        }

        // ------------------------------------------------------------ 收尾

        /// <summary>
        /// 去掉删除的元素、重排父子下标（原版 remove_deleted_elements 的行为），组装输出与报告：舍去的尖端 = 插入时舍去的点 + 插入后其元素被删除的尖端；
        /// 每个悬垂层未获支撑的面积见 <see cref="UnsupportedOverhang"/>。
        /// </summary>
        internal TreeGrowthResult Finish()
        {
            // 有用的元素：未删除、已定点，且是尖端或其上有有用的父元素（父元素被删后剩下的、不支撑任何尖端的枝去掉）。自上而下求。
            var useful = new bool[_n][];
            for (int layer = _n - 1; layer >= 0; layer--)
            {
                List<TreeElement> list = _layers[layer];
                useful[layer] = new bool[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    TreeElementState s = list[i].S;
                    bool u = !s.Deleted && s.Result is not null && s.TipId >= 0;
                    if (!s.Deleted && s.Result is not null && !u && layer + 1 < _n)
                    {
                        foreach (int pi in list[i].Parents)
                        {
                            if (useful[layer + 1][pi])
                            {
                                u = true;
                                break;
                            }
                        }
                    }

                    useful[layer][i] = u;
                }
            }

            var keptTip = new bool[_tips.Count];
            var map = new int[_n][];
            for (int layer = 0; layer < _n; layer++)
            {
                List<TreeElement> list = _layers[layer];
                map[layer] = new int[list.Count];
                int k = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    bool alive = useful[layer][i];
                    map[layer][i] = alive ? k++ : -1;
                    if (alive && list[i].S.TipId >= 0)
                    {
                        keptTip[list[i].S.TipId] = true;
                    }
                }
            }

            var layers = new TreeLayer[_n];
            var childOf = new int[_n][];
            for (int layer = 0; layer < _n; layer++)
            {
                childOf[layer] = new int[_layers[layer].Count];
                Array.Fill(childOf[layer], -1);
            }

            for (int layer = 0; layer + 1 < _n; layer++)
            {
                List<TreeElement> list = _layers[layer];
                for (int i = 0; i < list.Count; i++)
                {
                    if (map[layer][i] < 0)
                    {
                        continue;
                    }

                    foreach (int pi in list[i].Parents)
                    {
                        if (map[layer + 1][pi] >= 0)
                        {
                            childOf[layer + 1][pi] = map[layer][i];
                        }
                    }
                }
            }

            for (int layer = 0; layer < _n; layer++)
            {
                List<TreeElement> list = _layers[layer];
                var nodes = new List<TreeNode>();
                for (int i = 0; i < list.Count; i++)
                {
                    if (map[layer][i] < 0)
                    {
                        continue;
                    }

                    TreeElement e = list[i];
                    var parents = new List<int>();
                    if (layer + 1 < _n)
                    {
                        foreach (int pi in e.Parents)
                        {
                            if (map[layer + 1][pi] >= 0 && childOf[layer + 1][pi] == map[layer][i])
                            {
                                parents.Add(map[layer + 1][pi]);
                            }
                        }
                    }

                    TreeElementState s = e.S;
                    nodes.Add(new TreeNode(
                        layer, s.Result!.Value, DrawRadius(s), CollisionRadius(s), parents, childOf[layer][i], s.ToBuildPlate, s.RestsOnModel, s.SupportsRoof,
                        s.DistanceToTop, s.FootIncreases, s.DistanceToTop < s.DontMoveUntil, s.MissingRoofLayers, s.RoofRecoveryDepth,
                        s.RestsOnModel && s.ToModelGracious));
                }

                var roofs = new List<TreeRoof>();
                foreach ((int depth, List<Point2[]> rings) in _roofs[layer])
                {
                    PolygonSet area = Ops(g => g.UnionRings(rings));
                    if (area.Count > 0)
                    {
                        roofs.Add(new TreeRoof(layer, depth, area));
                    }
                }

                layers[layer] = new TreeLayer(layer, nodes, roofs);
            }

            int inserted = 0, dropped = 0;
            var droppedBy = new SortedDictionary<int, List<Point2>>();
            var keptBy = new SortedDictionary<int, List<Point2>>();
            for (int i = 0; i < _tips.Count; i++)
            {
                TipRecord t = _tips[i];
                if (t.Inserted)
                {
                    inserted++;
                }

                bool kept = (t.Inserted ? keptTip[i] : t.SharedTip >= 0 && keptTip[t.SharedTip]) || _raftCovered.Contains(t.Inserted ? i : t.SharedTip);
                SortedDictionary<int, List<Point2>> into = kept ? keptBy : droppedBy;
                if (!kept)
                {
                    dropped++;
                }

                if (!into.TryGetValue(t.OverhangLayer, out List<Point2>? pts))
                {
                    pts = [];
                    into[t.OverhangLayer] = pts;
                }

                pts.Add(t.Position);
            }

            var unsupported = new List<UnsupportedOverhang>();
            double cover = 0.5 * Math.Sqrt(((double)_p.TipLineDistanceNm * _p.TipLineDistanceNm) + ((double)_p.TipSpacingNm * _p.TipSpacingNm));
            foreach ((int o, TipArea area) in _tipAreas)
            {
                droppedBy.TryGetValue(o, out List<Point2>? lost);
                keptBy.TryGetValue(o, out List<Point2>? kept);
                PolygonSet Disks(List<Point2>? pts)
                {
                    if (pts is null || pts.Count == 0)
                    {
                        return PolygonSet.Empty;
                    }

                    var rings = new List<Point2[]>(pts.Count);
                    foreach (Point2 p in pts)
                    {
                        rings.Add(TreeGeometry.Circle(p, (long)cover));
                    }

                    return Ops(g => g.UnionRings(rings));
                }

                PolygonSet lostDisks = Disks(lost), keptDisks = Disks(kept);
                long half = _p.LineWidthNm / 2;
                PolygonSet missing = Ops(g => g.Union([
                    g.Difference(g.Intersect(area.Sampled, lostDisks), keptDisks),
                    g.Difference(area.Overhang, g.Offset(area.Sampled, half, JoinKind.Miter, 1.2)),
                ]));
                double mm2 = TreeGeometry.Area(missing) / 1e12;
                if (mm2 > 0 || (lost?.Count ?? 0) > 0)
                {
                    unsupported.Add(new UnsupportedOverhang(o, mm2, lost?.Count ?? 0));
                }
            }

            var stats = new TreeGrowthStats(
                inserted, dropped, _lost, _shortToModel, _steps, _stepsOverSlow);
            return new TreeGrowthResult(layers, unsupported, stats, _rests);
        }
    }
}
