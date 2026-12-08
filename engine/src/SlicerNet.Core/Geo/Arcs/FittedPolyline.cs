using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo.Arcs;

/// <summary>带拟合结果的折线〔Lix 3bd21e04：Polyline.hpp / Polyline.cpp 中 points + fitting_result 的部分〕。只译与 fitting_result
/// 相关的操作：反向、首尾裁剪、切分、追加、圆弧拟合简化。点与拟合结果同步维护，语义逐行同原版。</summary>
internal sealed class FittedPolyline
{
    public List<Point2> Points { get; }

    /// <summary>拟合结果；为空表示未拟合（全按直线）。</summary>
    public List<PathFittingData> FittingResult { get; }

    public FittedPolyline()
    {
        Points = [];
        FittingResult = [];
    }

    public FittedPolyline(IEnumerable<Point2> points)
    {
        Points = [.. points];
        FittingResult = [];
    }

    public FittedPolyline Clone()
    {
        var c = new FittedPolyline(Points);
        c.FittingResult.AddRange(FittingResult);
        return c;
    }

    public bool IsValid => Points.Count >= 2;

    public bool IsEmpty => Points.Count == 0;

    public Point2 FirstPoint => Points[0];

    public Point2 LastPoint => Points[^1];

    public double Length() => ArcFitter.Length(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Points));

    public int FindPoint(Point2 point) => Points.IndexOf(point);

    public void Clear()
    {
        Points.Clear();
        FittingResult.Clear();
    }

    /// <summary>〔<c>reverse</c>〕反转点列；各段起止下标互换并镜像（n−1−i），圆弧段反向，段序反转。</summary>
    public void Reverse()
    {
        Points.Reverse();
        if (FittingResult.Count != 0)
        {
            int n = Points.Count;
            for (int i = 0; i < FittingResult.Count; i++)
            {
                PathFittingData d = FittingResult[i];
                (d.StartPointIndex, d.EndPointIndex) = (d.EndPointIndex, d.StartPointIndex);
                d.StartPointIndex = n - 1 - d.StartPointIndex;
                d.EndPointIndex = n - 1 - d.EndPointIndex;
                if (d.IsArcMove)
                {
                    d.ReverseArcPath();
                }

                FittingResult[i] = d;
            }

            FittingResult.Reverse();
        }
    }

    /// <summary>从末端去掉 <paramref name="distance"/> 长度〔<c>clip_end</c>〕：插入点坐标向零截断；去掉起点落在被删范围内的段；最后一段为圆弧则把弧裁到新末点（成功时末点改为弧上点，失败则退为直线）。</summary>
    public void ClipEnd(double distance)
    {
        int removeAfterIndex = Points.Count;
        while (distance > 0)
        {
            Point2 lp = Points[^1];
            double lastX = lp.X;
            double lastY = lp.Y;
            Points.RemoveAt(Points.Count - 1);
            removeAfterIndex--;
            if (Points.Count == 0)
            {
                FittingResult.Clear();
                return;
            }

            double vx = (double)Points[^1].X - lastX;
            double vy = (double)Points[^1].Y - lastY;
            double lsqr = (vx * vx) + (vy * vy);
            if (lsqr > distance * distance)
            {
                double k = distance / Math.Sqrt(lsqr);
                Points.Add(new Point2((long)(lastX + (vx * k)), (long)(lastY + (vy * k))));
                break;
            }

            distance -= Math.Sqrt(lsqr);
        }

        if (FittingResult.Count == 0)
        {
            return;
        }

        while (FittingResult.Count != 0 && FittingResult[^1].StartPointIndex >= removeAfterIndex)
        {
            FittingResult.RemoveAt(FittingResult.Count - 1);
        }

        if (FittingResult.Count != 0)
        {
            PathFittingData back = FittingResult[^1];
            if (back.PathType == EMovePathType.ArcMoveCcw || back.PathType == EMovePathType.ArcMoveCw)
            {
                if (back.ArcData.ClipEnd(Points[^1]))
                {
                    Points[^1] = back.ArcData.EndPoint;
                }
                else
                {
                    back.PathType = EMovePathType.LinearMove;
                }
            }

            back.EndPointIndex = Points.Count - 1;
            FittingResult[^1] = back;
        }
    }

    /// <summary>从起端去掉 <paramref name="distance"/> 长度〔<c>clip_start</c>〕：反转、裁尾、剩 ≥ 2 点才反转回来（同原版）。</summary>
    public void ClipStart(double distance)
    {
        Reverse();
        ClipEnd(distance);
        if (Points.Count >= 2)
        {
            Reverse();
        }
    }

    public void Simplify(double tolerance)
    {
        List<Point2> s = ArcFitter.DouglasPeuckerLix(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Points), tolerance);
        Points.Clear();
        Points.AddRange(s);
        FittingResult.Clear();
    }

    public void SimplifyByFittingArc(double tolerance) => ArcFitter.DoArcFittingAndSimplify(Points, FittingResult, tolerance);

    public void ResetToLinearMove()
    {
        FittingResult.Clear();
        FittingResult.Add(PathFittingData.Linear(0, Points.Count - 1));
        FittingResult.TrimExcess();
    }

    public void Append(Point2 point)
    {
        if (Points.Count != 0 && LastPoint == point)
        {
            return;
        }

        Points.Add(point);
        AppendFittingResultAfterAppendPoints();
    }

    /// <summary>追加点列，首点与末点相同时跳过首点。注：原版两层各判一次重复，第二层对已跳过首点的余下点再判一次，此处照搬。</summary>
    public void Append(ReadOnlySpan<Point2> src)
    {
        if (Points.Count != 0 && !src.IsEmpty && LastPoint == src[0])
        {
            AppendRange(src[1..]);
        }
        else
        {
            AppendRange(src);
        }
    }

    private void AppendRange(ReadOnlySpan<Point2> range)
    {
        if (Points.Count != 0 && !range.IsEmpty && LastPoint == range[0])
        {
            Points.AddRange(range[1..]);
        }
        else
        {
            Points.AddRange(range);
        }

        AppendFittingResultAfterAppendPoints();
    }

    /// <summary>在起端前插一点〔<c>append_before</c>〕：与首点相同忽略；只有 1 点时清空拟合结果后直接插；否则反转、追加、再反转。</summary>
    public void AppendBefore(Point2 point)
    {
        if (Points.Count != 0 && FirstPoint == point)
        {
            return;
        }

        if (Points.Count == 1)
        {
            FittingResult.Clear();
            Points.Add(point);
            Points.Reverse();
        }
        else
        {
            Reverse();
            Append(point);
            Reverse();
        }
    }

    /// <summary>追加另一条折线：src 不足 2 点忽略；本线为空时整体复制；否则先接 src 首点，本线无拟合而 src 有时先补一段覆盖已有点的直线，再接余下点并平移 src 的拟合下标。</summary>
    public void Append(FittedPolyline src)
    {
        ArgumentNullException.ThrowIfNull(src);
        if (!src.IsValid)
        {
            return;
        }

        if (Points.Count == 0)
        {
            Points.AddRange(src.Points);
            FittingResult.Clear();
            FittingResult.AddRange(src.FittingResult);
        }
        else
        {
            Append(src.Points[0]);
            if (FittingResult.Count == 0 && src.FittingResult.Count != 0)
            {
                FittingResult.Add(PathFittingData.Linear(0, Points.Count - 1));
            }

            for (int i = 1; i < src.Points.Count; i++)
            {
                Points.Add(src.Points[i]);
            }

            AppendFittingResultAfterAppendPolyline(src);
        }
    }

    private void AppendFittingResultAfterAppendPoints()
    {
        if (FittingResult.Count != 0)
        {
            if (FittingResult[^1].IsLinearMove)
            {
                PathFittingData back = FittingResult[^1];
                back.EndPointIndex = Points.Count - 1;
                FittingResult[^1] = back;
            }
            else
            {
                int newStart = FittingResult[^1].EndPointIndex;
                int newEnd = Points.Count - 1;
                if (newStart != newEnd)
                {
                    FittingResult.Add(PathFittingData.Linear(newStart, newEnd));
                }
            }
        }
    }

    private void AppendFittingResultAfterAppendPolyline(FittedPolyline src)
    {
        if (FittingResult.Count != 0)
        {
            if (src.FittingResult.Count != 0)
            {
                int oldSize = FittingResult.Count;
                int indexOffset = FittingResult[^1].EndPointIndex;
                FittingResult.AddRange(src.FittingResult);
                for (int i = oldSize; i < FittingResult.Count; i++)
                {
                    PathFittingData d = FittingResult[i];
                    d.StartPointIndex += indexOffset;
                    d.EndPointIndex += indexOffset;
                    FittingResult[i] = d;
                }
            }
            else
            {
                int newStart = FittingResult[^1].EndPointIndex;
                int newEnd = Points.Count - 1;
                if (newStart != newEnd)
                {
                    FittingResult.Add(PathFittingData.Linear(newStart, newEnd));
                }
            }
        }
    }

    /// <summary>在点 <paramref name="point"/> 处切成两段〔<c>split_at</c>〕：点在折线顶点上则按下标切并把 <paramref name="point"/>
    /// 改为切点；否则找投影最近的段（投影坐标向零截断），在该处切开并把原点分别接到两段端部。空折线时两段均为空。</summary>
    public void SplitAt(ref Point2 point, out FittedPolyline p1, out FittedPolyline p2)
    {
        p1 = new FittedPolyline();
        p2 = new FittedPolyline();
        if (Points.Count == 0)
        {
            return;
        }

        int index = FindPoint(point);
        if (index != -1)
        {
            SplitAtIndex(index, p1, p2);
            point = p1.IsValid ? p1.LastPoint : p2.FirstPoint;
            return;
        }

        // 找要切的段。
        int lineIdx = 0;
        Point2 p = FirstPoint;
        double min = Norm(p, point);
        for (int li = 0; li + 1 < Points.Count; li++)
        {
            Point2 pTmp = ProjectionOnto(point, Points[li], Points[li + 1]);
            if (Norm(pTmp, point) < min)
            {
                p = pTmp;
                min = Norm(p, point);
                lineIdx = li;
            }
        }

        // 最近点是否为顶点，分别切。
        index = FindPoint(p);
        if (index != -1)
        {
            SplitAtIndex(index, p1, p2);
            p1.Append(point);
            p2.AppendBefore(point);
        }
        else
        {
            var temp = new FittedPolyline();
            SplitAtIndex(lineIdx, p1, temp);
            p1.Append(point);
            SplitAtIndex(lineIdx + 1, temp, p2);
            p2.AppendBefore(point);
        }
    }

    /// <summary>按顶点下标切〔<c>split_at_index</c>〕：两端时一段只含端点、另一段为整条复制；中间时各取一半点，拟合结果按 <see cref="SplitFittingResultBeforeIndex"/> / <see
    /// cref="SplitFittingResultAfterIndex"/> 切分，必要时改端点为弧上点。</summary>
    public bool SplitAtIndex(int index, FittedPolyline p1, FittedPolyline p2)
    {
        ArgumentNullException.ThrowIfNull(p1);
        ArgumentNullException.ThrowIfNull(p2);
        if (index > Points.Count - 1)
        {
            return false;
        }

        if (index == 0)
        {
            p1.Clear();
            p1.Append(FirstPoint);
            p2.CopyFrom(this);
        }
        else if (index == Points.Count - 1)
        {
            p2.Clear();
            p2.Append(LastPoint);
            p1.CopyFrom(this);
        }
        else
        {
            p1.Clear();
            for (int i = 0; i <= index; i++)
            {
                p1.Points.Add(Points[i]);
            }

            if (SplitFittingResultBeforeIndex(index, out Point2 newEndpoint, p1.FittingResult))
            {
                p1.Points[^1] = newEndpoint;
            }

            p2.Clear();
            for (int i = index; i < Points.Count; i++)
            {
                p2.Points.Add(Points[i]);
            }

            if (SplitFittingResultAfterIndex(index, out Point2 newStartpoint, p2.FittingResult))
            {
                p2.Points[0] = newStartpoint;
            }
        }

        return true;
    }

    /// <summary>取起点在 index 之前的段；末段为跨过 index 的圆弧时裁弧（成功则新末点为弧上点，失败退为直线），末段终点下标改为 index。本线无拟合结果时返回 false。</summary>
    private bool SplitFittingResultBeforeIndex(int index, out Point2 newEndpoint, List<PathFittingData> data)
    {
        data.Clear();
        newEndpoint = Points[index];
        if (FittingResult.Count != 0)
        {
            for (int i = 0; i < FittingResult.Count; i++)
            {
                if (FittingResult[i].StartPointIndex < index)
                {
                    data.Add(FittingResult[i]);
                }
                else
                {
                    break;
                }
            }

            if (data.Count != 0)
            {
                PathFittingData back = data[^1];
                if (back.IsArcMove && back.EndPointIndex > index)
                {
                    if (!back.ArcData.ClipEnd(Points[index]))
                    {
                        back.PathType = EMovePathType.LinearMove;
                    }
                    else
                    {
                        newEndpoint = back.ArcData.EndPoint;
                    }
                }

                back.EndPointIndex = index;
                data[^1] = back;
            }

            data.TrimExcess();
            return true;
        }

        return false;
    }

    /// <summary>取终点在 index 之后的段，下标减 index；首段为跨过 index 的圆弧时裁弧起点（成功则新起点为弧上点，失败退为直线），首段起点下标置 0。本线无拟合结果时返回 false。</summary>
    private bool SplitFittingResultAfterIndex(int index, out Point2 newStartpoint, List<PathFittingData> data)
    {
        data.Clear();
        newStartpoint = Points[index];
        if (FittingResult.Count != 0)
        {
            for (int i = 0; i < FittingResult.Count; i++)
            {
                if (FittingResult[i].EndPointIndex > index)
                {
                    data.Add(FittingResult[i]);
                }
            }

            for (int i = 0; i < data.Count; i++)
            {
                PathFittingData d = data[i];
                if (i != 0)
                {
                    d.StartPointIndex -= index;
                    d.EndPointIndex -= index;
                }
                else
                {
                    d.EndPointIndex -= index;
                    if (d.IsArcMove && d.StartPointIndex < index)
                    {
                        if (!d.ArcData.ClipStart(Points[index]))
                        {
                            d.PathType = EMovePathType.LinearMove;
                        }
                        else
                        {
                            newStartpoint = d.ArcData.StartPoint;
                        }
                    }

                    d.StartPointIndex = 0;
                }

                data[i] = d;
            }

            data.TrimExcess();
            return true;
        }

        return false;
    }

    private void CopyFrom(FittedPolyline other)
    {
        if (ReferenceEquals(this, other))
        {
            return;
        }

        Points.Clear();
        Points.AddRange(other.Points);
        FittingResult.Clear();
        FittingResult.AddRange(other.FittingResult);
    }

    private static double Norm(Point2 a, Point2 b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>点到线段的投影〔Lix 3bd21e04：Point.cpp <c>Point::projection_onto</c>〕：段内时插值后向零截断，否则取近端点。</summary>
    private static Point2 ProjectionOnto(Point2 p, Point2 a, Point2 b)
    {
        if (a == b)
        {
            return a;
        }

        double lx = (double)(b.X - a.X);
        double ly = (double)(b.Y - a.Y);
        double theta = (((double)(b.X - p.X) * lx) + ((double)(b.Y - p.Y) * ly)) / ((lx * lx) + (ly * ly));
        if (0.0 <= theta && theta <= 1.0)
        {
            return new Point2((long)((theta * a.X) + ((1.0 - theta) * b.X)), (long)((theta * a.Y) + ((1.0 - theta) * b.Y)));
        }

        double da = Sq(a.X - p.X, a.Y - p.Y);
        double db = Sq(b.X - p.X, b.Y - p.Y);
        return da < db ? a : b;
    }

    private static double Sq(double x, double y) => (x * x) + (y * y);
}
