using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 塔旁停靠等温的停靠点，照原版〔Lix WipeTower2.cpp〕：塔局部坐标下，取本层塔挤出的 X 范围，在回塔点同一 Y 上，先取靠近回塔点一侧外 2 mm；出床则在
/// "离外缘 0.5 mm"与该点之间二分 8 次收回到床内；再不行取另一侧外 2 mm；都不行无停靠点。停靠点按塔旋转变换到盘面。
/// 我方另加（硬件安全）：无停靠点，或停靠点离物体占地不足 2 mm，判不支持回退。
/// </summary>
internal static class TowerWaitPark
{
    private const long GapNm = 2_000_000;
    private const long MinGapNm = 500_000;
    private const long ObjectClearanceNm = 2_000_000;

    /// <summary>
    /// 逐个有塔换刀事件求停靠点（事件下标 → 内部坐标，旋转后）。某事件不满足时返回 null，并在 <paramref name="failure"/> 给出原因。
    /// <paramref name="actualBrim"/> 为实际挤出占位（首层物体 brim 与支撑全部层，各已外扩半个线宽），并入物体占地。
    /// </summary>
    internal static Point2?[]? Plan(ToolchangePlan plan, ObjectTable objects, ToolChangeSettings s, IReadOnlyList<RectNm> actualBrim, out string? failure)
    {
        failure = null;
        if (plan.Towers.Length == 0)
        {
            return [];
        }

        TowerPlan tower = plan.Towers[0];
        TowerRotation rot = tower.Rotation;
        var inv = new TowerRotation(rot.Pivot, -rot.Degrees);
        List<RectNm> keepOut = ObjectKeepOut(objects, s, actualBrim);
        var parks = new Point2?[plan.Events.Length];
        for (int i = 0; i < plan.Events.Length; i++)
        {
            ToolchangeEvent e = plan.Events[i];
            if (e.Dest != PurgeDest.Tower)
            {
                continue;
            }

            TowerLayer tl = plan.TowerLayerFor(e.OutputLayer) ?? throw new InvalidOperationException("tower toolchange without its tower layer");
            if (e.Band is not int bi || bi < 0 || bi >= tl.Bands.Length)
            {
                throw new InvalidOperationException("tower toolchange without its band");
            }

            Point2 resume = inv.Apply(tl.Bands[bi].Start);
            (long minX, long maxX) = Envelope(tl, tower, inv);
            bool onLeft = resume.X < (tower.Outer.MinX + tower.Outer.MaxX) / 2;
            long near = onLeft ? minX - GapNm : maxX + GapNm;
            long far = onLeft ? maxX + GapNm : minX - GapNm;
            Point2 At(long x) => rot.Apply(new Point2(x, resume.Y));
            bool OnBed(long x) => InBed(objects.Translation.ToBed(At(x)), s.PrintableAreaBed);

            long? park = null;
            if (OnBed(near))
            {
                park = near;
            }
            else
            {
                // 收回到床边：离外缘至少 0.5 mm，二分 8 次。
                long limit = onLeft ? minX - MinGapNm : maxX + MinGapNm;
                if (OnBed(limit))
                {
                    long on = limit, off = near;
                    for (int k = 0; k < 8; k++)
                    {
                        long mid = on + ((off - on) / 2);
                        if (OnBed(mid))
                        {
                            on = mid;
                        }
                        else
                        {
                            off = mid;
                        }
                    }

                    park = on;
                }
            }

            if (park is null && OnBed(far))
            {
                park = far;
            }

            if (park is not long px)
            {
                // 原版此时原地等温；我方判不支持。
                failure = FormattableString.Invariant($"toolchange #{e.K}: no park point beside the wipe tower on the bed");
                return null;
            }

            Point2 p = At(px);
            foreach (RectNm r in keepOut)
            {
                if (r.Expand(ObjectClearanceNm).Contains(p))
                {
                    Point2 b = objects.Translation.ToBed(p);
                    failure = FormattableString.Invariant($"toolchange #{e.K}: the park point beside the wipe tower ({b.X / 1e6:F3}, {b.Y / 1e6:F3}) is within 2 mm of an object or its brim");
                    return null;
                }
            }

            parks[i] = p;
        }

        return parks;
    }

    /// <summary>本层塔挤出在塔局部坐标下的 X 范围（中心线 ± 半线宽），并上墙外缘矩形；含肋、锥与首层 brim。</summary>
    private static (long MinX, long MaxX) Envelope(TowerLayer tl, TowerPlan tower, TowerRotation inv)
    {
        long minX = tower.OuterEdge.MinX, maxX = tower.OuterEdge.MaxX;
        void Add(ReadOnlySpan<TowerItem> items)
        {
            foreach (TowerItem it in items)
            {
                if (it.Path is not { } path)
                {
                    continue;
                }

                long half = (path.WidthNm + 1) / 2;
                foreach (Point2 q in path.Points)
                {
                    Point2 l = inv.Apply(q);
                    minX = Math.Min(minX, l.X - half);
                    maxX = Math.Max(maxX, l.X + half);
                }
            }
        }

        Add(tl.Walls);
        Add(tl.Brim);
        Add(tl.SparseGrid);
        foreach (TowerBand b in tl.Bands)
        {
            Add(b.Unload);
            Add(b.Wipe);
            Add(b.PostUnloadFill);
            Add(b.PostWipeFill);
        }

        return (minX, maxX);
    }

    /// <summary>物体占地（内部坐标）：每实例凸包外接矩形外扩 brim 保守估计 b̂_o（<see cref="TowerChecks.ObjectBrimNm"/>，只多避让；E-TC-001 不再用它），并上实际首层 brim 挤出占位。</summary>
    private static List<RectNm> ObjectKeepOut(ObjectTable objects, ToolChangeSettings s, IReadOnlyList<RectNm> actualBrim)
    {
        var list = new List<RectNm>();
        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                BoundingBox2 bb = inst.ConvexHull.Length > 0 ? BoundingBox2.Of(inst.ConvexHull) : inst.Bounds;
                if (bb.IsEmpty || !inst.Printable)
                {
                    continue;   // 不可打印实例原版不建 PrintInstance（同 TowerChecks.Run）
                }

                long bo = TowerChecks.ObjectBrimNm(s, obj.Index, Math.Max(bb.Max.X - bb.Min.X, bb.Max.Y - bb.Min.Y), inst.HeightNm);
                list.Add(new RectNm(bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y).Expand(bo));
            }
        }

        list.AddRange(actualBrim);
        return list;
    }

    private static bool InBed(Point2 p, BoundingBox2 bed) => p.X >= bed.Min.X && p.X <= bed.Max.X && p.Y >= bed.Min.Y && p.Y <= bed.Max.Y;
}
