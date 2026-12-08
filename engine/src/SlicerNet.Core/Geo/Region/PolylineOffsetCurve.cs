using System;

namespace SlicerNet.Core.Geo.Region;

/// <summary>
/// 开放折线偏置的原始片段：不调用库的 <c>ClipperOffset</c>（它在库内部做并集并丢弃成败），改为本模块构造片段、库只做 Positive 规则的单组并集
/// （与闭合区域的 <see cref="RawOffsetCurve"/> 同一路径），库的失败经 <see cref="Clipper.ClipperAdapter.Boolean"/> 的返回值检查报出。
/// <para>片段（每个都按逆时针输出）：每段一个矩形（半宽 r）；每个内部顶点在凸侧补连接片（round：扇形；miter：三角形，超限退回方切；square：方切）；
/// 折返（转角 180°）按连接方式补整圆或方头；端点按端点方式补（butt：无；square：伸出 r 的方头；round：整圆）；<see cref="EndKind.Joined"/> 首尾相连、每个顶点都补连接片。
/// 折线 ⊕ 半径 δ 的圆盘 = 各段矩形与各顶点圆盘之并，所以上述片段之并即偏置结果（圆弧按 <paramref name="side"/> 逼近）。</para>
/// <para><b>逼近方向</b>（调用方必须显式给出，<see cref="ArcSide"/>）：<see cref="ArcSide.Inscribed"/> 取 r = δ − 3 nm、圆弧顶点在半径 r 的圆上（弦在圆内），
/// 结果 ⊆ 真 折线 ⊕ δ；<see cref="ArcSide.Circumscribed"/> 取 r = δ + 3 nm、圆弧多边形各边与半径 r 的圆相切，结果 ⊇ 真 折线 ⊕ δ。3 nm 盖住片段顶点的
/// HalfUp 取整（每点 ≤ √2/2 nm）与随后并集的交点截断（每点 &lt; √2 nm，Clipper2 1.5.4）。</para>
/// </summary>
internal static class PolylineOffsetCurve
{
    /// <summary>逼近方向的余量（nm）。</summary>
    internal const long MarginNm = 3;

    /// <summary>构造片段到 <paramref name="output"/>。<paramref name="lines"/> 为开放折线（已去相邻重复点、每条 ≥ 2 点）；<paramref name="delta"/> &gt; 0。</summary>
    public static void Build(RingBuffer lines, long delta, EndKind end, JoinKind join, double miterLimit, double arcTolerance, ArcSide side, RingBuffer output)
    {
        if (side is not (ArcSide.Inscribed or ArcSide.Circumscribed))
        {
            throw new GeoException(GeoErrorCode.Parameter, GeoErrorCode.Parameter + ": polyline offset needs an explicit arc side (inscribed or circumscribed)");
        }

        output.Clear();
        bool inner = side == ArcSide.Inscribed;
        double r = inner ? delta - MarginNm : delta + MarginNm;
        if (r <= 0)
        {
            return; // δ ≤ 3 nm 的内接逼近：取空（⊆ 真值）
        }

        int fullCircle = RawOffsetCurve.SegmentsPerCircle(r, arcTolerance);
        var pc = new Pieces(output, r, inner, fullCircle, join, miterLimit);
        for (int li = 0; li < lines.RingCount; li++)
        {
            ReadOnlySpan<Point2> p = lines.Ring(li);
            bool closed = end == EndKind.Joined;
            int n = p.Length;
            if (closed && n > 2 && p[n - 1] == p[0])
            {
                n--;
            }

            if (n < 2)
            {
                continue;
            }

            int segs = closed ? n : n - 1;
            for (int i = 0; i < segs; i++)
            {
                pc.Segment(p[i], p[(i + 1) % n]);
            }

            if (closed)
            {
                for (int i = 0; i < n; i++)
                {
                    pc.Join(p[(i + n - 1) % n], p[i], p[(i + 1) % n]);
                }
            }
            else
            {
                for (int i = 1; i < n - 1; i++)
                {
                    pc.Join(p[i - 1], p[i], p[i + 1]);
                }

                pc.Cap(p[1], p[0], end);
                pc.Cap(p[n - 2], p[n - 1], end);
            }
        }
    }

    private sealed class Pieces(RingBuffer output, double r, bool inner, int fullCircle, JoinKind join, double miterLimit)
    {
        private readonly System.Collections.Generic.List<(double X, double Y)> _buf = new(64);

        public void Segment(Point2 a, Point2 b)
        {
            (double ux, double uy) = Unit(a, b);
            double nx = -uy * r, ny = ux * r;
            Begin();
            Pt(a.X - nx, a.Y - ny);
            Pt(b.X - nx, b.Y - ny);
            Pt(b.X + nx, b.Y + ny);
            Pt(a.X + nx, a.Y + ny);
            End();
        }

        public void Cap(Point2 from, Point2 e, EndKind end)
        {
            switch (end)
            {
                case EndKind.Round:
                    HalfDisc(from, e);
                    break;
                case EndKind.Square:
                    SquareCap(from, e);
                    break;
                default:
                    break; // butt
            }
        }

        public void Join(Point2 prev, Point2 v, Point2 next)
        {
            (double ax, double ay) = Unit(prev, v);
            (double bx, double by) = Unit(v, next);
            int turn = Predicates.Orient(prev, v, next); // 精确
            double dot = (ax * bx) + (ay * by);
            if (turn == 0)
            {
                if (dot > 0)
                {
                    return; // 共线直行：两矩形在 v 处相接，无缺口
                }

                // 折返：缺口为 v 处朝 a 方向的半圆
                if (join == JoinKind.Round)
                {
                    HalfDisc(prev, v);
                }
                else
                {
                    SquareCap(prev, v);
                }

                return;
            }

            // 凸侧（缺口所在侧）的外法向：左转时缺口在右侧（−n），右转时在左侧（+n）。左法向 n = (−u.y, u.x)。
            double s = turn > 0 ? -1 : 1;
            double w1x = -ay * s, w1y = ax * s, w2x = -by * s, w2y = bx * s;
            double cosTheta = Math.Clamp((w1x * w2x) + (w1y * w2y), -1.0, 1.0);
            double halfCos = Math.Sqrt((1 + cosTheta) / 2);
            switch (join)
            {
                case JoinKind.Round:
                    Fan(v, w1x, w1y, w2x, w2y, cosTheta);
                    break;
                case JoinKind.Miter when 1 / halfCos <= miterLimit:
                    {
                        double denom = 1 + cosTheta;
                        Begin();
                        Pt(v.X, v.Y);
                        Pt(v.X + (r * w1x), v.Y + (r * w1y));
                        Pt(v.X + (r * (w1x + w2x) / denom), v.Y + (r * (w1y + w2y) / denom));
                        Pt(v.X + (r * w2x), v.Y + (r * w2y));
                        End();
                        break;
                    }

                default:
                    {
                        // 方切：垂直于角平分线、到 v 距离 r 的直线与两条平移边的交点（同 RawOffsetCurve.SquareCut）。
                        double mx = w1x + w2x, my = w1y + w2y;
                        double ml = Math.Sqrt((mx * mx) + (my * my));
                        mx /= ml;
                        my /= ml;
                        double t1 = (r - (r * ((w1x * mx) + (w1y * my)))) / ((ax * mx) + (ay * my));
                        double t2 = (r - (r * ((w2x * mx) + (w2y * my)))) / ((-bx * mx) + (-by * my));
                        Begin();
                        Pt(v.X, v.Y);
                        Pt(v.X + (r * w1x), v.Y + (r * w1y));
                        Pt(v.X + (r * w1x) + (t1 * ax), v.Y + (r * w1y) + (t1 * ay));
                        Pt(v.X + (r * w2x) - (t2 * bx), v.Y + (r * w2y) - (t2 * by));
                        Pt(v.X + (r * w2x), v.Y + (r * w2y));
                        End();
                        break;
                    }
            }
        }

        private void SquareCap(Point2 from, Point2 e)
        {
            (double ux, double uy) = Unit(from, e);
            double nx = -uy * r, ny = ux * r;
            Begin();
            Pt(e.X - nx, e.Y - ny);
            Pt(e.X + (ux * r) - nx, e.Y + (uy * r) - ny);
            Pt(e.X + (ux * r) + nx, e.Y + (uy * r) + ny);
            Pt(e.X + nx, e.Y + ny);
            End();
        }

        /// <summary>端点 <paramref name="e"/>（来自 <paramref name="from"/>
        /// 方向）外侧的半圆：从矩形的一个角绕过前进方向转到另一个角，与矩形共用角点、圆弧顶点的方向只依赖段方向（不同半径的结果互为缩放、严格嵌套；与扇形同一写法）。</summary>
        private void HalfDisc(Point2 from, Point2 e)
        {
            (double ux, double uy) = Unit(from, e);
            Fan(e, -uy, ux, uy, -ux, -1.0, ux, uy);
        }

        private void Fan(Point2 v, double w1x, double w1y, double w2x, double w2y, double cosTheta, double viaX = 0, double viaY = 0)
        {
            double theta = Math.Acos(cosTheta);

            // 转向：短弧；θ = 180°（半圆）时短弧不唯一，按经过 (viaX, viaY)（前进方向）的一侧转。
            double cross = (w1x * w2y) - (w1y * w2x);
            double dir = cosTheta <= -1.0 ? (((w1x * viaY) - (w1y * viaX)) >= 0 ? 1 : -1) : cross >= 0 ? 1 : -1;
            int k = Math.Max(1, (int)Math.Ceiling(theta * fullCircle / (2 * Math.PI)));
            double step = dir * theta / k;
            double rr = inner ? r : r / Math.Cos(theta / k / 2);
            Begin();
            Pt(v.X, v.Y);
            for (int j = 0; j <= k; j++)
            {
                double c = Math.Cos(step * j), sn = Math.Sin(step * j);
                Pt(v.X + (rr * ((w1x * c) - (w1y * sn))), v.Y + (rr * ((w1x * sn) + (w1y * c))));
            }

            End();
        }

        private void Begin() => _buf.Clear();

        private void Pt(double x, double y) => _buf.Add((x, y));

        // 按逆时针输出（Positive 规则下各片段卷绕数 +1，并集即覆盖）。
        private void End()
        {
            double a2 = 0;
            for (int i = 0; i < _buf.Count; i++)
            {
                (double x0, double y0) = _buf[i];
                (double x1, double y1) = _buf[(i + 1) % _buf.Count];
                a2 += (x0 * y1) - (x1 * y0);
            }

            output.BeginRing();
            if (a2 >= 0)
            {
                for (int i = 0; i < _buf.Count; i++)
                {
                    output.Add(new Point2(RawOffsetCurve.RoundHalfUp(_buf[i].X), RawOffsetCurve.RoundHalfUp(_buf[i].Y)));
                }
            }
            else
            {
                for (int i = _buf.Count - 1; i >= 0; i--)
                {
                    output.Add(new Point2(RawOffsetCurve.RoundHalfUp(_buf[i].X), RawOffsetCurve.RoundHalfUp(_buf[i].Y)));
                }
            }

            output.EndRing(3);
        }

        private static (double X, double Y) Unit(Point2 a, Point2 b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            return (dx / len, dy / len);
        }
    }
}
