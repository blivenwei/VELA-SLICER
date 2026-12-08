using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using Z = SlicerNet.Core.Geo.Region.Clipper.Clipper1Z;

namespace SlicerNet.Core.Walls.Fuzzy;

/// <summary>
/// 原版 <c>Algorithm::split_line</c> / <c>do_split_line</c> 逐式移植〔Lix 3bd21e04 `Algorithm/LineSplit.cpp`〕：
/// 把路径（闭合时首点复制到末尾当开放路径）与裁剪多边形求交，交出的各段接回原路径，标出每段是否在裁剪区内。
/// <para>
/// 求交照原版用带 Z 的 Clipper1（原版 <c>ClipperLib_Z</c>：<c>PreserveCollinear(true)</c>、ZFill 回调、开放主体对闭合裁剪体求交、非零规则）。
/// 本引擎的 Clipper1 未开 <c>use_xyz</c>，故另生成 Z 版本 <see cref="Z.Clipper"/>（<c>scripts/gen-clipper1.py</c>：
/// 开 <c>use_xyz</c>，且 <c>IntPoint</c> 的相等比较含 Z，与原版 3 分量 Eigen 向量的 <c>==</c> 相同）。
/// Z 记源路径点号；裁剪体的点 Z = <see cref="ClipIdx"/>；新交点 Z = −(最小 Z + 1)。
/// </para>
/// <para>
/// 与原版的差别：线段近邻查询原版用 AABB 树（距离平方严格小于 SCALED_EPSILON²），此处按线段号顺序线性扫描、同一判据，
/// 只在裁剪点同时落在几条线段上时影响取哪一条（坐标相同，结果相同）；一条也找不到时原版越界（未定义），此处取距离最近的线段。
/// 段内排序原版 <c>std::sort</c>（不稳定），此处稳定排序，只在比较相等的点之间次序可能不同。
/// </para>
/// </summary>
internal static class FuzzyLineSplit
{
    private const long ClipIdx = long.MaxValue;

    private const double ScaledEpsilon = 100;

    public static List<SplitLineJunction> SplitLine(IReadOnlyList<Point2> path, IReadOnlyList<Polygon> clip, bool closed)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(clip);
        if (path.Count == 0)
        {
            return [];
        }

        var p = new List<Z.IntPoint>(path.Count + (closed ? 1 : 0));
        long z = 0;
        foreach (Point2 point in path)
        {
            p.Add(new Z.IntPoint(point.X, point.Y, z));
            z++;
        }

        if (closed)
        {
            p.Add(new Z.IntPoint(p[0].X, p[0].Y, z));
        }

        return DoSplitLine(p, clip, closed);
    }

    /// <summary>ZFill 回调：取四个端点 Z 的最小值 m，交点 Z = −(m + 1)（溢出照 C++ 补码回绕）。</summary>
    private static void ZFill(Z.IntPoint e1bot, Z.IntPoint e1top, Z.IntPoint e2bot, Z.IntPoint e2top, ref Z.IntPoint pt)
    {
        long m = Math.Min(Math.Min(e1bot.Z, e1top.Z), Math.Min(e2bot.Z, e2top.Z));
        pt.Z = unchecked(-(m + 1));
    }

    private static bool IsSrc(Z.IntPoint p) => p.Z >= 0 && p.Z != ClipIdx;

    private static bool IsClip(Z.IntPoint p) => p.Z == ClipIdx;

    private static bool IsNew(Z.IntPoint p) => p.Z < 0;

    private static long ToSrcIdx(Z.IntPoint p) => IsSrc(p) ? p.Z : -p.Z - 1;

    private static Point2 ToPoint(Z.IntPoint p) => new(p.X, p.Y);

    private static long Dist2(Z.IntPoint a, Z.IntPoint b)
    {
        long dx = a.X - b.X, dy = a.Y - b.Y;
        return unchecked((dx * dx) + (dy * dy));
    }

    private static bool PointOnLine(Point2 p, Point2 a, Point2 b)
    {
        long d1x = b.X - a.X, d1y = b.Y - a.Y;
        long d2x = p.X - a.X, d2y = p.Y - a.Y;
        if (unchecked(d1x * d2y) != unchecked(d1y * d2x))
        {
            return false;
        }

        return a.X != b.X ? (p.X > a.X) == (p.X < b.X) : (p.Y > a.Y) == (p.Y < b.Y);
    }

    private static double SegmentDist2(Point2 p, Point2 a, Point2 b)
    {
        double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
        double wx = p.X - (double)a.X, wy = p.Y - (double)a.Y;
        double l2 = (vx * vx) + (vy * vy);
        double t = l2 > 0 ? Math.Clamp(((wx * vx) + (wy * vy)) / l2, 0.0, 1.0) : 0.0;
        double dx = wx - (t * vx), dy = wy - (t * vy);
        return (dx * dx) + (dy * dy);
    }

    private static List<SplitLineJunction> DoSplitLine(List<Z.IntPoint> path, IReadOnlyList<Polygon> clip, bool closed)
    {
        List<List<Z.IntPoint>> intersections;
        {
            var clipPath = new List<List<Z.IntPoint>>();
            foreach (Polygon exp in clip)
            {
                clipPath.Add(ToZPath(exp.Outer));
                for (int h = 0; h < exp.HoleCount; h++)
                {
                    clipPath.Add(ToZPath(exp.Hole(h)));
                }
            }

            var zclipper = new Z.Clipper { PreserveCollinear = true, ZFillFunction = ZFill };
            zclipper.AddPaths(clipPath, Z.PolyType.ptClip, true);
            zclipper.AddPath(path, Z.PolyType.ptSubject, false);
            var polytree = new Z.PolyTree();
            zclipper.Execute(Z.ClipType.ctIntersection, polytree, Z.PolyFillType.pftNonZero, Z.PolyFillType.pftNonZero);
            intersections = Z.Clipper.PolyTreeToPaths(polytree);
        }

        if (intersections.Count == 0)
        {
            return [];
        }

        var splitChain = new List<List<Z.IntPoint>>[path.Count];
        for (int i = 0; i < splitChain.Length; i++)
        {
            splitChain[i] = [];
        }

        foreach (List<Z.IntPoint> segment in intersections)
        {
            for (int k = 0; k < segment.Count; k++)
            {
                segment[k] = ResolveClipPoint(segment[k], path);
            }

            StableSort.Sort(segment, Comparer<Z.IntPoint>.Create((a, b) => Less(a, b, path) ? -1 : Less(b, a, path) ? 1 : 0));

            Z.IntPoint front = segment[0];
            long previousSrcZ;
            if (IsSrc(front))
            {
                splitChain[front.Z].Insert(0, segment);
                previousSrcZ = front.Z;
            }
            else if (IsNew(front))
            {
                long id = -front.Z - 1;
                Z.IntPoint srcP = path[(int)id];
                long dist2 = Dist2(front, srcP);
                List<List<Z.IntPoint>> node = splitChain[id];
                int it = node.FindIndex(s => !IsSrc(s[0]) && Dist2(s[0], srcP) > dist2);
                node.Insert(it < 0 ? node.Count : it, segment);
                previousSrcZ = srcP.Z;
            }
            else
            {
                continue; // 原版断言不到达（裁剪点已全部改记）
            }

            for (int k = 0; k < segment.Count; k++)
            {
                Z.IntPoint q = segment[k];
                if (IsSrc(q))
                {
                    previousSrcZ = q.Z;
                }
                else if (IsClip(q))
                {
                    q.Z = -(previousSrcZ + 1);
                    segment[k] = q;
                }
            }
        }

        var result = new List<SplitLineJunction>();
        int idx = 0;
        while (idx < splitChain.Length)
        {
            Z.IntPoint p = path[idx];
            List<List<Z.IntPoint>> node = splitChain[idx];
            if (node.Count == 0)
            {
                result.Add(new SplitLineJunction(ToPoint(p), false, idx));
                idx++;
            }
            else
            {
                if (!IsSrc(node[0][0]) && (result.Count == 0 || result[^1].GetSrcIndex() != ToSrcIdx(p)))
                {
                    result.Add(new SplitLineJunction(ToPoint(p), false, idx));
                }

                foreach (List<Z.IntPoint> segment in node)
                {
                    foreach (Z.IntPoint sp in segment)
                    {
                        result.Add(new SplitLineJunction(ToPoint(sp), true, sp.Z));
                    }

                    result[^1] = result[^1] with { Clipped = false }; // 区内段的末点
                }

                long back = result[^1].SrcIdx;
                if (back < 0)
                {
                    long nextIdx = -back - 1;
                    if (nextIdx == idx)
                    {
                        nextIdx++;
                    }
                    else if (splitChain[nextIdx].Count == 0)
                    {
                        nextIdx++;
                    }

                    idx = (int)nextIdx;
                }
                else
                {
                    result.RemoveAt(result.Count - 1);
                    idx = (int)back;
                }
            }
        }

        if (closed && result.Count > 0)
        {
            result.RemoveAt(result.Count - 1); // 去掉复制的首点
        }

        return result;
    }

    private static List<Z.IntPoint> ToZPath(ReadOnlySpan<Point2> ring)
    {
        var o = new List<Z.IntPoint>(ring.Length);
        foreach (Point2 q in ring)
        {
            o.Add(new Z.IntPoint(q.X, q.Y, ClipIdx));
        }

        return o;
    }

    /// <summary>
    /// 来自裁剪体的点按所在源线段改记：与线段起点 / 终点重合取其点号，在线段内取 −(起点号 + 1)；都不是时取第一条近邻线段的 −(起点号 + 1)。
    /// </summary>
    private static Z.IntPoint ResolveClipPoint(Z.IntPoint zp, List<Z.IntPoint> path)
    {
        if (!IsClip(zp))
        {
            return zp;
        }

        Point2 p = ToPoint(zp);
        const double r2 = ScaledEpsilon * ScaledEpsilon;
        int firstEdge = -1;
        int nearest = 0;
        double nearestD = double.MaxValue;
        for (int l = 0; l + 1 < path.Count; l++)
        {
            Point2 a = ToPoint(path[l]), b = ToPoint(path[l + 1]);
            double d = SegmentDist2(p, a, b);
            if (d < nearestD)
            {
                nearestD = d;
                nearest = l;
            }

            if (!(d < r2))
            {
                continue;
            }

            firstEdge = firstEdge < 0 ? l : firstEdge;
            if (p == a)
            {
                zp.Z = path[l].Z;
                return zp;
            }

            if (p == b)
            {
                zp.Z = path[l + 1].Z;
                return zp;
            }

            if (PointOnLine(p, a, b))
            {
                zp.Z = -(path[l].Z + 1);
                return zp;
            }
        }

        zp.Z = -(path[firstEdge >= 0 ? firstEdge : nearest].Z + 1);
        return zp;
    }

    private static bool Less(Z.IntPoint a, Z.IntPoint b, List<Z.IntPoint> path)
    {
        if (IsNew(a) && IsNew(b) && a.Z == b.Z)
        {
            Z.IntPoint src = path[(int)(-a.Z - 1)];
            return Dist2(a, src) < Dist2(b, src);
        }

        long ai = ToSrcIdx(a);
        long bi = ToSrcIdx(b);
        return ai == bi ? IsSrc(a) : ai < bi;
    }
}
