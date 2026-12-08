using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Arcs;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.ToolChange.Type1;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.ToolChange;

/// <summary>官方 2.4.1 普通塔的墙、缺口与 brim，照译〔2.4.1 WipeTower2.cpp、Polygon.cpp rounding_polygon〕。坐标为塔局部的缩放整数（1 单位 = 1 nm），未加
/// y_shift（写出时由调用方加，同原版写出器）。</summary>
internal static class Tower241Wall
{
    private static long ScaledF(float v) => (long)(v / (float)Type1Geometry.ScalingFactor);

    private static C1.IntPoint NewScale(float x, float y) => Type1Geometry.ScaledD(x, y);

    private static (C1.IntPoint A, C1.IntPoint B) Extend((C1.IntPoint A, C1.IntPoint B) line, double offset)
    {
        double vx = line.B.X - line.A.X;
        double vy = line.B.Y - line.A.Y;
        double len = Math.Sqrt((vx * vx) + (vy * vy));
        long ox = 0, oy = 0;
        if (len > 0)
        {
            ox = (long)(offset * (vx / len));
            oy = (long)(offset * (vy / len));
        }

        return (new C1.IntPoint(line.A.X - ox, line.A.Y - oy), new C1.IntPoint(line.B.X + ox, line.B.Y + oy));
    }

    /// <summary>墙框（float，塔局部）：ld = (0, down)，ru = (W, up)。</summary>
    internal readonly record struct Box(float Down, float Up, float Width);

    internal static List<C1.IntPoint> Rectangle(Box b) =>
        Type1Geometry.GenerateRectanglePolygon(new Vector2(0f, b.Down), new Vector2(b.Width, b.Up));

    internal static List<C1.IntPoint> Rib(Box b, float towerDepth, float ribWidth, float ribLength, float z, float height, float yShift)
    {
        long diagonalWidth = ScaledF(ribWidth) / 2;
        float a = b.Width, d = towerDepth;
        (C1.IntPoint A, C1.IntPoint B) line1 = (NewScale(0, 0), NewScale(a, d));
        (C1.IntPoint A, C1.IntPoint B) line2 = (NewScale(a, 0), NewScale(0, d));
        double l1x = line1.B.X - line1.A.X, l1y = line1.B.Y - line1.A.Y;
        double line1Length = Math.Sqrt((l1x * l1x) + (l1y * l1y));
        float extra = MathF.Max(0f, ribLength - (float)(line1Length * Type1Geometry.ScalingFactor)) / 2f;
        float cur = MathF.Abs(height - z) / height * extra;
        float ext = ScaledF(cur);   // 缩放整数赋回 float，再以 double 传给 Line::extend（照原版）
        long ys = ScaledF(yShift);
        line1 = Extend(line1, ext);
        line2 = Extend(line2, ext);
        line1 = (new C1.IntPoint(line1.A.X, line1.A.Y - ys), new C1.IntPoint(line1.B.X, line1.B.Y - ys));
        line2 = (new C1.IntPoint(line2.A.X, line2.A.Y - ys), new C1.IntPoint(line2.B.X, line2.B.Y - ys));
        List<C1.IntPoint> poly1 = Type1Geometry.GenerateRectange(line1, diagonalWidth);
        List<C1.IntPoint> poly2 = Type1Geometry.GenerateRectange(line2, diagonalWidth);
        List<C1.IntPoint> poly = [NewScale(0f, b.Down), NewScale(b.Width, b.Down), NewScale(b.Width, b.Up), NewScale(0f, b.Up)];
        return Clipper1Ops.Union([poly1, poly2, poly])[0];
    }

    internal static List<C1.IntPoint> WallPolygon(Box b, bool rib, bool fillet, float towerDepth, float ribWidth, float ribLength, float z, float height, float yShift)
    {
        List<C1.IntPoint> wall = rib ? Rib(b, towerDepth, ribWidth, ribLength, z, height, yShift) : Rectangle(b);
        if (fillet && !(!rib && yShift > Tower241Float.Epsilon))
        {
            wall = rib ? Type1Geometry.RoundingPolygon(wall) : wall;
            wall = Clipper1Ops.Union([wall, Rectangle(b)])[0];
        }

        return wall;
    }

    /// <summary>缺口交点排序：MSVC <c>std::sort</c> 在 ≤ 32 个元素时为插入排序（稳定），这里用稳定排序。</summary>
    internal static List<List<C1.IntPoint>> Gap(List<C1.IntPoint> polygon, IReadOnlyList<Vector2> skipPoints, float towerWidth, float range, out List<C1.IntPoint> insertSkip)
    {
        if (skipPoints.Count == 0)
        {
            insertSkip = [.. polygon];
            return [Type1Geometry.ToPolyline(polygon)];
        }

        bool isLeft = MathF.Abs(skipPoints[0].X) < towerWidth / 2f;
        insertSkip = [];
        var result = new List<List<C1.IntPoint>>();
        var newPl = new List<Type1PointWithFlag>();
        var inter = new List<Type1IntersectionInfo>();
        var ray = isLeft ? new Vector2(-1, 0) : new Vector2(1, 0);
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue;
        foreach (C1.IntPoint p in polygon)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
        }

        var anchor = isLeft ? new C1.IntPoint(maxX, minY) : new C1.IntPoint(minX, minY);
        var points = new List<Vector2>(polygon.Count);
        {
            int idx = Type1Geometry.ClosestPointIndex(polygon, anchor);
            List<C1.IntPoint> tmp = Type1Geometry.SplitAtIndex(polygon, idx);
            foreach (C1.IntPoint p in tmp)
            {
                points.Add(new Vector2((float)(p.X * Type1Geometry.ScalingFactor), (float)(p.Y * Type1Geometry.ScalingFactor)));   // unscale(p).cast<float>()：双精度相乘后转 float
            }

            points.RemoveAt(points.Count - 1);
        }

        for (int i = 0; i < skipPoints.Count; i++)
        {
            for (int j = 0; j < points.Count; j++)
            {
                (bool hit, Vector2 pos) = Type1Geometry.RayIntersectionLine(skipPoints[i], ray, points[j], points[(j + 1) % points.Count]);
                if (hit)
                {
                    Type1IntersectionInfo fwd = Type1Geometry.MovePointAlongPolygon(points, pos, j, range, true, i);
                    Type1IntersectionInfo bwd = Type1Geometry.MovePointAlongPolygon(points, pos, j, range, false, i);
                    bwd.IsForward = false;
                    fwd.IsForward = true;
                    inter.Add(bwd);
                    inter.Add(fwd);
                    break;
                }
            }
        }

        foreach (Vector2 p in points)
        {
            newPl.Add(new Type1PointWithFlag { Pos = p, PairIdx = -1 });
        }

        Type1IntersectionInfo[] sorted = [.. inter];
        Collections.StableSort.Sort(sorted, Comparer<Type1IntersectionInfo>.Create(static (l, r) =>
            l.Idx != r.Idx ? l.Idx.CompareTo(r.Idx) : l.DisFromIdx < r.DisFromIdx ? -1 : r.DisFromIdx < l.DisFromIdx ? 1 : 0));
        for (int i = sorted.Length - 1; i >= 0; i--)
        {
            Type1Geometry.InsertPoints(newPl, sorted[i].Idx, sorted[i].Pos, sorted[i].PairIdx, sorted[i].IsForward);
        }

        foreach (Type1PointWithFlag p in newPl)
        {
            insertSkip.Add(Type1Geometry.ScaledF(p.Pos));
        }

        int beg = 0, k = beg;
        bool skip = true;
        var pl = new List<C1.IntPoint>();
        do
        {
            if (skip || newPl[k].PairIdx == -1)
            {
                pl.Add(Type1Geometry.ScaledF(newPl[k].Pos));
                k = (k + 1) % newPl.Count;
                skip = false;
            }
            else
            {
                if (pl.Count != 0)
                {
                    pl.Add(Type1Geometry.ScaledF(newPl[k].Pos));
                    result.Add(pl);
                    pl = [];
                }

                int left = newPl[k].PairIdx;
                int j = (k + 1) % newPl.Count;
                while (j != beg && newPl[j].PairIdx != left)
                {
                    if (newPl[j].PairIdx != -1 && !newPl[j].IsForward)
                    {
                        left = newPl[j].PairIdx;
                    }

                    j = (j + 1) % newPl.Count;
                }

                k = j;
                skip = true;
            }
        }
        while (k != beg);

        if (pl.Count != 0)
        {
            if (newPl[k].PairIdx == -1)
            {
                pl.Add(Type1Geometry.ScaledF(newPl[k].Pos));
            }

            result.Add(pl);
        }

        return result;
    }

    /// <summary><c>get_wall_skip_points</c>：逐层缺口点，每次换刀一点（层号 mod 4 轮换左右与冲刷深）；开接口功能时 Contact 换入与 Contact 满块另加点，并回填到之前 4 层。</summary>
    internal static List<Vector2>[] SkipPoints(Tower241Plan plan, bool interfaceFeatures)
    {
        int n = plan.Changes.Length;
        var all = new List<Vector2>[n];
        for (int t = 0; t < n; t++)
        {
            all[t] = [];
        }

        const int PreAccessLayer = 4;
        float w = plan.PositionWidth, width = plan.Width;
        for (int t = 0; t < n; t++)
        {
            var cur = new Dictionary<int, float>();
            for (int i = 0; i < plan.Changes[t].Length; i++)
            {
                TowerEvent e = plan.Events[t][i];
                Tower241Float.Change ch = plan.Changes[t][i];
                Tower241Float.ChangeInputs ci = plan.Inputs[t][i];
                int newCat = plan.FilamentCategory[e.To.Value], oldCat = plan.FilamentCategory[e.From.Value];
                int kb = plan.BlockOf(newCat);
                if (kb < 0)
                {
                    continue;
                }

                float ramming = ch.RammingDepth;
                float wipe = ch.RequiredDepth - ramming;
                if (!cur.TryGetValue(newCat, out float process))
                {
                    process = plan.BlockStart[kb];
                    cur[newCat] = process;
                }

                if (newCat == oldCat)
                {
                    process += ramming;
                }
                else
                {
                    if (!cur.ContainsKey(oldCat))
                    {
                        int ko = plan.BlockOf(oldCat);
                        if (ko < 0)
                        {
                            continue;
                        }

                        cur[oldCat] = plan.BlockStart[ko];
                    }

                    cur[oldCat] += ramming;
                }

                float gap = ci.ExtraSpacingWipe * ci.ToWidth;   // get_block_gap_width(new, false)
                Vector2 res = (t % 4) switch
                {
                    0 => new Vector2(0, process),
                    1 => new Vector2(width, process + wipe - gap),
                    2 => new Vector2(width, process),
                    _ => new Vector2(0, process + wipe - gap),
                };
                all[t].Add(res);
                cur[newCat] = process + wipe;
                if (plan.Types[kb][t] == TowerBlockLayerType.Contact && interfaceFeatures)
                {
                    for (int j = 0; j < PreAccessLayer && t - j >= 0; j++)
                    {
                        all[t - j].Add(res);
                    }
                }
            }

            if (!interfaceFeatures)
            {
                continue;
            }

            for (int b = 0; b < plan.Categories.Length; b++)
            {
                float blockDepth = cur.TryGetValue(plan.Categories[b], out float v) ? v : plan.BlockStart[b];
                if ((double)blockDepth + Tower241Float.Epsilon >= plan.BlockStart[b] + plan.BlockLayerDepth[b][t] - w)
                {
                    continue;
                }

                bool solid = plan.Types[b][t] == TowerBlockLayerType.Contact;
                if (solid && Math.Abs(blockDepth - plan.BlockStart[b]) < Tower241Float.Epsilon)
                {
                    float dySkip = plan.BlockLayerDepth[b][t] - w;
                    int nSkip = (int)(((dySkip + (0.25f * w)) / w) + 1);
                    float grid = w * (nSkip - 1);
                    Vector2 res = (t % 4) switch
                    {
                        0 => new Vector2(0, blockDepth),
                        1 => new Vector2(width, blockDepth + grid),
                        2 => new Vector2(width, blockDepth),
                        _ => new Vector2(0, blockDepth + grid),
                    };
                    all[t].Add(res);
                    for (int j = 0; j < PreAccessLayer && t - j >= 0; j++)
                    {
                        all[t - j].Add(res);
                    }
                }
            }
        }

        return all;
    }

    /// <summary><c>WipeTowerWriter2::polygon</c>（无圆弧拟合）：闭合折线简化后，段起点离当前位置最近者起挤一圈；返回按写出次序的点列。</summary>
    internal static List<C1.IntPoint> PolygonPath(List<C1.IntPoint> ring, Vector2 current)
    {
        var pl = new FittedPolyline(ToPoint2(Type1Geometry.ToPolyline(ring)));
        pl.Simplify(Type1Geometry.WtSimplifyToleranceScaled);
        pl.Simplify(Type1Geometry.ScaledWipeTowerResolution);
        var pts = new List<Point2>(pl.Points);
        int segs = pts.Count - 1;
        var path = new List<C1.IntPoint>(pts.Count);
        if (segs < 1)
        {
            return path;
        }

        int best = -1;
        float min = float.MaxValue;
        for (int i = 0; i < segs; i++)
        {
            Vector2 s = Type1Geometry.UnscaledF(pts[i]);
            float d = Type1Geometry.SquaredNorm(s - current);
            if (d < min)
            {
                min = d;
                best = i;
            }
        }

        for (int c = 0; c <= segs; c++)
        {
            Point2 p = pts[(best + c) % segs];
            path.Add(new C1.IntPoint(p.X, p.Y));
        }

        return path;
    }

    private static Point2[] ToPoint2(List<C1.IntPoint> a)
    {
        var o = new Point2[a.Count];
        for (int i = 0; i < a.Count; i++)
        {
            o[i] = new Point2(a[i].X, a[i].Y);
        }

        return o;
    }
}
