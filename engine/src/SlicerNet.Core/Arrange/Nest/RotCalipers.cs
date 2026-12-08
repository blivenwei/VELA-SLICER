using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange.Nest;

/// <summary>
/// 旋转卡壳：最小面积外接矩形的方向与"装进盒子"的旋转角〔libnest2d rotcalipers〕，
/// Ratio 为 boost::rational&lt;int128&gt;（此处 <see cref="Rational"/>，任意精度，精确比较）。
/// </summary>
internal static class RotCalipers
{
    /// <summary><c>RotatedBox</c>：轴向量 w 与两个未归一化的伸展量。</summary>
    internal readonly record struct RotatedBox(Point2 Axis, long Bottom, long Right)
    {
        private double AxisLen => Math.Sqrt(((double)Axis.X * Axis.X) + ((double)Axis.Y * Axis.Y));

        /// <summary>原版为 long double，这里 double。默认构造（轴为零）时为 0/0 = NaN，照原版。</summary>
        internal double Width => Math.Abs((double)Bottom) / AxisLen;

        internal double Height => Math.Abs((double)Right) / AxisLen;

        internal double AngleToX()
        {
            double ret = Math.Atan2(Axis.Y, Axis.X);
            if (double.IsNegative(ret))
            {
                ret += NestGeo.TwoPi;
            }

            return -ret;
        }
    }

    private static long Dot(Point2 a, Point2 b) => unchecked((a.X * b.X) + (a.Y * b.Y));

    private static long Magnsq(Point2 p) => unchecked((p.X * p.X) + (p.Y * p.Y));

    private static Point2 Perp(Point2 p) => new(p.Y, -p.X);

    private static Point2 Neg(Point2 p) => new(-p.X, -p.Y);

    /// <summary>对逆时针凸多边形依次回调各候选外接矩形，回调返回假时停止。</summary>
    internal static void Run(NShape sh, Func<RotatedBox, bool> visit)
    {
        Point2[] src = sh.Contour;
        if (src.Length == 0)
        {
            return;
        }

        int first = 0;
        int last = src.Length - 1;
        if (last == first)
        {
            return;
        }

        if (src[first] == src[last])
        {
            --last;
        }

        if (last - first < 2)
        {
            return;
        }

        Point2[] pts = src;
        {
            Point2 p = src[first];
            Point2 q = src[first + 1];
            Point2 r = src[last];
            long d = unchecked(((q.Y - p.Y) * (r.X - p.X)) - ((q.X - p.X) * (r.Y - p.Y)));
            if (d > 0)
            {
                var cpy = new List<Point2>(last - first + 1);
                for (int it = last; it != first; it--)
                {
                    cpy.Add(src[it]);
                }

                cpy.Add(src[first]);
                pts = [.. cpy];
                first = 0;
                last = pts.Length - 1;
            }
        }

        int Next(int it) => it == last ? first : it + 1;
        int Prev(int it) => it == first ? last : it - 1;

        int minX = first;
        int maxX = first;
        int minY = first;
        int maxY = first;
        for (int it = first; it <= last; it++)
        {
            Point2 v = pts[it];
            Point2 d = NestGeo.Sub(v, pts[minX]);
            if (d.X < 0 || (d.X == 0 && d.Y < 0))
            {
                minX = it;
            }

            d = NestGeo.Sub(v, pts[maxX]);
            if (d.X > 0 || (d.X == 0 && d.Y > 0))
            {
                maxX = it;
            }

            d = NestGeo.Sub(v, pts[minY]);
            if (d.Y < 0 || (d.Y == 0 && d.X > 0))
            {
                minY = it;
            }

            d = NestGeo.Sub(v, pts[maxY]);
            if (d.Y > 0 || (d.Y == 0 && d.X < 0))
            {
                maxY = it;
            }
        }

        bool Update(Point2 w, int[] rect)
        {
            int bi = rect[0];
            int ri = rect[1];
            int ti = rect[2];
            int li = rect[3];
            Point2 b = NestGeo.Sub(pts[Next(bi)], pts[bi]);
            Point2 r = NestGeo.Sub(pts[Next(ri)], pts[ri]);
            Point2 t = NestGeo.Sub(pts[Next(ti)], pts[ti]);
            Point2 l = NestGeo.Sub(pts[Next(li)], pts[li]);
            Point2 pw = Perp(w);

            long dotwpb = Dot(w, b);
            long dotwpr = Dot(Neg(pw), r);
            long dotwpt = Dot(Neg(w), t);
            long dotwpl = Dot(pw, l);
            long dw = Magnsq(w);

            Span<Rational> angles =
            [
                new Rational(dotwpb, Magnsq(b)).Mul(dotwpb),
                new Rational(dotwpr, Magnsq(r)).Mul(dotwpr),
                new Rational(dotwpt, Magnsq(t)).Mul(dotwpt),
                new Rational(dotwpl, Magnsq(l)).Mul(dotwpl),
            ];

            var dwr = Rational.FromInt(dw);
            var a = new List<(Rational Angle, int Index)>(4);
            for (int i = 3, j = 0; j < 4; i = j++)
            {
                if (rect[i] != rect[j] && angles[i].CompareTo(dwr) < 0)
                {
                    // lower_bound，比较子 ai.first > aj.first（降序）：插到第一个 ≤ 新值的元素之前。
                    int pos = 0;
                    while (pos < a.Count && a[pos].Angle.CompareTo(angles[i]) > 0)
                    {
                        pos++;
                    }

                    a.Insert(pos, (angles[i], i));
                }
            }

            if (a.Count == 0)
            {
                return false;
            }

            Rational amin = a[0].Angle;
            int imin = a[0].Index;
            foreach ((Rational ang, int idx) in a)
            {
                if (ang.CompareTo(amin) == 0)
                {
                    rect[idx] = Next(rect[idx]);
                }
            }

            // std::rotate(rect.begin(), rect.begin() + imin, rect.end())
            int[] rot = new int[4];
            for (int k = 0; k < 4; k++)
            {
                rot[k] = rect[(k + imin) % 4];
            }

            Array.Copy(rot, rect, 4);
            return true;
        }

        var w = new Point2(1, 0);
        int[] rect = [minY, maxX, maxY, minX];
        {
            long a = Dot(w, NestGeo.Sub(pts[rect[1]], pts[rect[3]]));
            long b = Dot(Neg(Perp(w)), NestGeo.Sub(pts[rect[2]], pts[rect[0]]));
            if (!visit(new RotatedBox(w, a, b)))
            {
                return;
            }
        }

        int count = last - first + 1;
        var edgemask = new bool[count];
        int c = 0;
        while (c++ < count)
        {
            if (!Update(w, rect))
            {
                break;
            }

            int eidx = rect[0] - first;
            if (edgemask[eidx])
            {
                break;
            }

            edgemask[eidx] = true;
            w = NestGeo.Sub(pts[rect[0]], pts[Prev(rect[0])]);
            long a = Dot(w, NestGeo.Sub(pts[rect[1]], pts[rect[3]]));
            long b = Dot(Neg(Perp(w)), NestGeo.Sub(pts[rect[2]], pts[rect[0]]));
            if (!visit(new RotatedBox(w, a, b)))
            {
                break;
            }
        }
    }

    /// <summary>
    /// <c>minAreaBoundingBox(sh).angleToX()</c>；面积为有理数 a·b/|w|²，取"≤ 当前最小"的最后一个。
    /// 有理数分母为 0 时抛 <see cref="DivideByZeroException"/>（原版 bad_rational，由 Arrange.cpp 捕获后返回 0）。
    /// </summary>
    internal static double MinAreaBoundingBoxRotation(NShape sh)
    {
        RotatedBox minbox = default;
        Rational minarea = Rational.FromInt(long.MaxValue);
        Run(sh, rbox =>
        {
            Rational area = new Rational(rbox.Bottom, Magnsq(rbox.Axis)).Mul(rbox.Right);
            if (area.CompareTo(minarea) <= 0)
            {
                minarea = area;
                minbox = rbox;
            }

            return true;
        });
        return minbox.AngleToX();
    }

    /// <summary>
    /// <c>fitIntoBoxRotation</c>。原版回调里的 prev_rbox 从不更新（恒为缺省构造，宽高比为 NaN），照抄：
    /// 取第一个宽高比小于目标盒的候选，区间为 [0, 该候选角]，再二分到放得下或区间 ≤ 1e-4。
    /// </summary>
    internal static double FitIntoBoxRotation(NShape shape, in NBox box, double eps = 1e-4)
    {
        double aspectR = (double)box.Width / box.Height;
        RotatedBox prev = default;
        double aFrom = 0.0;
        double aTo = 0.0;
        Run(shape, rbox =>
        {
            bool lowerPrev = prev.Width / prev.Height < aspectR;
            bool lowerCurrent = rbox.Width / rbox.Height < aspectR;
            if (lowerPrev != lowerCurrent)
            {
                aFrom = prev.AngleToX();
                aTo = rbox.AngleToX();
                return false;
            }

            return true;
        });

        NBox RotShapeBb(double r) => NestGeo.Envelope(NestGeo.Rotate(shape, r).Contour);
        double RotAspectR(double r)
        {
            NBox bb = RotShapeBb(r);
            return (double)bb.Width / bb.Height;
        }

        long boxW = box.Width;
        long boxH = box.Height;
        bool WouldFit(in NBox b) => b.Width < boxW && b.Height < boxH;

        double arFrom = RotAspectR(aFrom);
        double middle = (aFrom + aTo) / 2.0;
        NBox boxMiddle = RotShapeBb(middle);
        while (!WouldFit(boxMiddle) && Math.Abs(aTo - aFrom) > eps)
        {
            double arMiddle = (double)boxMiddle.Width / boxMiddle.Height;
            if ((arFrom < aspectR) != (arMiddle < aspectR))
            {
                aTo = middle;
            }
            else
            {
                aFrom = middle;
            }

            arFrom = RotAspectR(aFrom);
            middle = (aFrom + aTo) / 2.0;
            boxMiddle = RotShapeBb(middle);
        }

        return middle;
    }
}
