using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Arcs;
using SlicerNet.Core.Paths;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>塔内一段路径（原版 <c>struct Segment</c>）：起点、终点（塔局部 mm，float），圆弧段另带圆弧数据。</summary>
internal struct Type1Segment
{
    public Vector2 Start;

    public Vector2 End;

    public bool IsArc;

    public ArcSegment ArcSegment;

    public Type1Segment(Vector2 s, Vector2 e)
    {
        Start = s;
        End = e;
        IsArc = false;
        ArcSegment = default;
    }

    public readonly bool IsValid => Start.Y < End.Y;
}

internal struct Type1IntersectionInfo
{
    public Vector2 Pos;

    public int Idx;

    /// <summary>gap_pair 序号。</summary>
    public int PairIdx;

    public float DisFromIdx;

    public bool IsForward;
}

internal struct Type1PointWithFlag
{
    public Vector2 Pos;

    /// <summary>gap_pair 序号，−1 = 普通点。</summary>
    public int PairIdx;

    public bool IsForward;
}

/// <summary>
/// type1 擦拭塔的文件级辅助与几何（照译 Lix 3bd21e04 <c>GCode/WipeTower.cpp</c>）。
/// 多边形为单环 nm 点列（<see cref="C1.IntPoint"/>，同原版 <c>Polygon</c> 的 scaled 坐标，保留原版点序）；折线集为点列的列表。
/// 浮点口径照原版：<c>Vec2f</c> 用 <see cref="Vector2"/>（逐分量单精度运算），<c>Vec2d</c> 用 double 分量；<c>scaled(Vec2f)</c> 按单精度除以
/// <c>float(SCALING_FACTOR)</c> 后截断（Eigen 把 double 标量转成矩阵标量类型），<c>scaled(Vec2d)</c> 按双精度除后截断，
/// <c>Point(double, double)</c> 按 <c>std::round</c>（半数远离零）。不做乘加收缩（同 MSVC x64 构建）。
/// </summary>
internal static class Type1Geometry
{
    internal const double Epsilon = 1e-4;

    /// <summary>原版 <c>SCALING_FACTOR</c>（普通机型 1e-6，本库 nm 格）。</summary>
    internal const double ScalingFactor = ArcConstants.ScalingFactor;

    /// <summary>原版全局 <c>flat_iron_speed</c>，mm/min。</summary>
    internal static float FlatIronSpeed = 10f * 60f;

    internal const double WipeTowerWallInfillOverlap = 0.0;

    internal const double WipeTowerResolution = 0.1;

    internal const double WtSimplifyToleranceScaled = 0.001 / ScalingFactor;

    internal const int ArcFitSize = 20;

    internal const double ScaledWipeTowerResolution = WipeTowerResolution / ScalingFactor;

    /// <summary><c>nozzle_diameter_to_nozzle_change_width</c>（std::map，按键升序）。</summary>
    internal static readonly (float NozzleDiameter, float Width)[] NozzleDiameterToNozzleChangeWidth = [(0.2f, 0.5f), (0.4f, 1.0f), (0.6f, 1.2f), (0.8f, 1.4f)];

    // —— 文件级辅助 ——

    /// <summary><c>wipe_tower_sparse_layers_skipped(config)</c>：三个配置项由调用方读出传入。</summary>
    internal static bool WipeTowerSparseLayersSkipped(bool wipeTowerNoSparseLayers, bool timelapseSmooth, bool enableWrappingDetection) =>
        wipeTowerNoSparseLayers && !timelapseSmooth && !enableWrappingDetection;

    internal static bool WipeTowerLayerIsSparse(IReadOnlyList<Type1ToolChangeResult> layerToolChanges) =>
        layerToolChanges.Count == 1 && layerToolChanges[0].InitialTool == layerToolChanges[0].NewTool;

    internal static List<float> ComputeCompactedWipeTowerZ(IReadOnlyList<IReadOnlyList<Type1ToolChangeResult>> toolChanges, float baseZ)
    {
        var towerZ = new List<float>(toolChanges.Count);
        float last = baseZ;
        for (int i = 0; i < toolChanges.Count; ++i)
        {
            if (toolChanges[i].Count != 0 && !WipeTowerLayerIsSparse(toolChanges[i]))
            {
                last += toolChanges[i][0].LayerHeight;
            }

            towerZ.Add(last);
        }

        return towerZ;
    }

    internal static bool WipeTowerSparseLayersCombined(
        bool wipeTowerSparseLayersCombination, bool wipeTowerNoSparseLayers, bool timelapseSmooth, bool enableWrappingDetection) =>
        wipeTowerSparseLayersCombination && !WipeTowerSparseLayersSkipped(wipeTowerNoSparseLayers, timelapseSmooth, enableWrappingDetection)
        && !timelapseSmooth && !enableWrappingDetection;

    internal static bool WipeTowerLayerIsCombinedAway(IReadOnlyList<Type1ToolChangeResult> layerToolChanges) =>
        layerToolChanges.Count != 0 && layerToolChanges[0].CombinedAway;

    /// <summary>就地改 <paramref name="layerHeight"/>，返回逐层是否被并走。</summary>
    internal static bool[] CombineSparseWipeTowerLayers(
        List<float> layerHeight, IReadOnlyList<bool> layerIsSparse, IReadOnlyList<float> maxLayerHeight, int firstLayerIdx)
    {
        var combinedAway = new bool[layerHeight.Count];
        float pendingHeight = 0f;
        for (int i = 0; i < layerHeight.Count; ++i)
        {
            if (!layerIsSparse[i] || i <= firstLayerIdx)
            {
                pendingHeight = 0f;
                continue;
            }

            float merged = pendingHeight + layerHeight[i];
            bool nextTakesIt = i + 1 < layerHeight.Count && layerIsSparse[i + 1]
                && merged + layerHeight[i + 1] <= maxLayerHeight[i + 1] + (float)Epsilon;
            if (nextTakesIt)
            {
                combinedAway[i] = true;
                pendingHeight = merged;
            }
            else
            {
                layerHeight[i] = merged;
                pendingHeight = 0f;
            }
        }

        return combinedAway;
    }

    /// <summary>std::round(float)：半数远离零。</summary>
    internal static float AlignRound(float value, float baseValue) => (float)Mixed.CText.RoundHalfAway(value / baseValue) * baseValue;

    internal static float AlignCeil(float value, float baseValue) => MathF.Ceiling(value / baseValue) * baseValue;

    internal static float AlignFloor(float value, float baseValue) => MathF.Floor(value / baseValue) * baseValue;

    /// <summary>有一行去掉首尾空格后非空且不以 ';' 开头，即为有效 G-code（末尾无换行的残行不算）。</summary>
    internal static bool IsValidGcode(string gcode)
    {
        int strSize = gcode.Length;
        int startIndex = 0;
        int endIndex = 0;
        while (endIndex < strSize)
        {
            if (gcode[endIndex] != '\n')
            {
                endIndex++;
                continue;
            }

            if (endIndex > startIndex)
            {
                string line = gcode[startIndex..endIndex].Trim(' ');
                if (line.Length != 0 && line[0] != ';')
                {
                    return true;
                }
            }

            startIndex = endIndex + 1;
            endIndex = startIndex;
        }

        return false;
    }

    // —— 坐标换算 ——

    /// <summary><c>scaled(Vec2d)</c>：双精度除以 SCALING_FACTOR 后截断。</summary>
    internal static C1.IntPoint ScaledD(double x, double y) => new((long)(x / ScalingFactor), (long)(y / ScalingFactor));

    /// <summary><c>scaled(Vec2f)</c>：单精度除以 float(SCALING_FACTOR) 后截断。</summary>
    internal static C1.IntPoint ScaledF(Vector2 v) => new((long)(v.X / (float)ScalingFactor), (long)(v.Y / (float)ScalingFactor));

    /// <summary><c>unscaled&lt;float&gt;(Point)</c>：分量先转 float 再乘 float(SCALING_FACTOR)。</summary>
    internal static Vector2 UnscaledF(C1.IntPoint p) => new((float)p.X * (float)ScalingFactor, (float)p.Y * (float)ScalingFactor);

    /// <summary><c>unscaled&lt;float&gt;(Point)</c>（<see cref="Point2"/> 版）。</summary>
    internal static Vector2 UnscaledF(Point2 p) => new((float)p.X * (float)ScalingFactor, (float)p.Y * (float)ScalingFactor);

    /// <summary><c>Point(double, double)</c>：std::round 半数远离零。</summary>
    internal static C1.IntPoint RoundPoint(double x, double y) =>
        new((long)Mixed.CText.RoundHalfAway(x), (long)Mixed.CText.RoundHalfAway(y));

    internal static Point2 ToPoint2(C1.IntPoint p) => new(p.X, p.Y);

    internal static C1.IntPoint ToIntPoint(Point2 p) => new(p.X, p.Y);

    /// <summary>单精度 <c>norm()</c>：sqrt(x·x + y·y)。</summary>
    internal static float Norm(Vector2 v) => MathF.Sqrt((v.X * v.X) + (v.Y * v.Y));

    /// <summary>单精度 <c>squaredNorm()</c>。</summary>
    internal static float SquaredNorm(Vector2 v) => (v.X * v.X) + (v.Y * v.Y);

    /// <summary>单精度 <c>normalized()</c>：Eigen 写法 v / sqrt(|v|²)，|v|² = 0 时原样返回。</summary>
    internal static Vector2 Normalized(Vector2 v)
    {
        float z = SquaredNorm(v);
        if (z > 0f)
        {
            float n = MathF.Sqrt(z);
            return new Vector2(v.X / n, v.Y / n);
        }

        return v;
    }

    internal static float Cross2(Vector2 a, Vector2 b) => (a.X * b.Y) - (a.Y * b.X);

    /// <summary><c>to_polyline</c>：首点重复到尾（空多边形返回空）。</summary>
    internal static List<C1.IntPoint> ToPolyline(List<C1.IntPoint> polygon)
    {
        var res = new List<C1.IntPoint>(polygon.Count + 1);
        res.AddRange(polygon);
        if (polygon.Count != 0)
        {
            res.Add(polygon[0]);
        }

        return res;
    }

    /// <summary><c>closest_point_index</c>：距离按 double 范数，取首个最小。</summary>
    internal static int ClosestPointIndex(List<C1.IntPoint> points, C1.IntPoint point)
    {
        int idx = -1;
        if (points.Count != 0)
        {
            idx = 0;
            double distMin = DNorm(point.X - points[0].X, point.Y - points[0].Y);
            for (int i = 1; i < points.Count; ++i)
            {
                double d = DNorm(points[i].X - point.X, points[i].Y - point.Y);
                if (d < distMin)
                {
                    distMin = d;
                    idx = i;
                }
            }
        }

        return idx;
    }

    /// <summary><c>split_at_index</c>：从 index 到末尾，再从头到 index（含）。</summary>
    internal static List<C1.IntPoint> SplitAtIndex(IReadOnlyList<C1.IntPoint> polygon, int index)
    {
        var res = new List<C1.IntPoint>(polygon.Count + 1);
        if (polygon.Count == 0)
        {
            return res;
        }

        for (int i = index; i < polygon.Count; i++)
        {
            res.Add(polygon[i]);
        }

        for (int i = 0; i < index + 1; i++)
        {
            res.Add(polygon[i]);
        }

        return res;
    }

    /// <summary><c>remove_duplicate_points</c>：去掉相邻重复点。</summary>
    internal static void RemoveDuplicatePoints(List<C1.IntPoint> points)
    {
        int j = 0;
        for (int i = 1; i < points.Count; ++i)
        {
            if (points[j] != points[i])
            {
                ++j;
                if (j < i)
                {
                    points[j] = points[i];
                }
            }
        }

        if (++j < points.Count)
        {
            points.RemoveRange(j, points.Count - j);
        }
    }

    private static double DNorm(double x, double y) => Math.Sqrt((x * x) + (y * y));

    private static (long MinX, long MinY, long MaxX, long MaxY) Extents(List<C1.IntPoint> polygon)
    {
        long minX = polygon[0].X, minY = polygon[0].Y, maxX = minX, maxY = minY;
        for (int i = 1; i < polygon.Count; i++)
        {
            minX = Math.Min(minX, polygon[i].X);
            minY = Math.Min(minY, polygon[i].Y);
            maxX = Math.Max(maxX, polygon[i].X);
            maxY = Math.Max(maxY, polygon[i].Y);
        }

        return (minX, minY, maxX, maxY);
    }

    // —— 倒角与倒圆 ——

    /// <summary><c>chamfer_polygon</c>：夹角余弦绝对值小于 cos(angle_tol) 的角切成两点。</summary>
    internal static List<C1.IntPoint> ChamferPolygon(List<C1.IntPoint> polygon, double chamferDis = 2.0, double angleTol = 30.0 / 180.0 * Math.PI)
    {
        if (polygon.Count < 3)
        {
            return [.. polygon];
        }

        var res = new List<C1.IntPoint>(polygon.Count * 2);
        int mod = polygon.Count;
        double cosAngleTol = Math.Abs(Math.Cos(angleTol));
        for (int i = 0; i < polygon.Count; i++)
        {
            Corner(polygon, i, mod, out double bx, out double by, out double abLen, out double bcLen, out double abx, out double aby, out double bcx, out double bcy);
            float cosangle = (float)((abx * bcx) + (aby * bcy));
            if (Math.Abs(cosangle) < cosAngleTol)
            {
                float realChamferDis = (float)Math.Min(chamferDis, Math.Min(abLen / 2.1, bcLen / 2.1));
                res.Add(ScaledD(bx - (abx * realChamferDis), by - (aby * realChamferDis)));
                res.Add(ScaledD(bx + (bcx * realChamferDis), by + (bcy * realChamferDis)));
            }
            else
            {
                res.Add(polygon[i]);
            }
        }

        return res;
    }

    /// <summary><c>WipeTower::rounding_polygon</c>：尖角换成 20 点圆弧（切点为圆弧端点），最后去相邻重复点。</summary>
    internal static List<C1.IntPoint> RoundingPolygon(List<C1.IntPoint> polygon, double rounding = 2.0, double angleTol = 30.0 / 180.0 * Math.PI)
    {
        if (polygon.Count < 3)
        {
            return [.. polygon];
        }

        var res = new List<C1.IntPoint>(polygon.Count * 2);
        int mod = polygon.Count;
        double cosAngleTol = Math.Abs(Math.Cos(angleTol));
        for (int i = 0; i < polygon.Count; i++)
        {
            Corner(polygon, i, mod, out double bx, out double by, out double abLen, out double bcLen, out double abx, out double aby, out double bcx, out double bcy);
            float cosangle = (float)((abx * bcx) + (aby * bcy));
            cosangle = Math.Clamp(cosangle, -1f, 1f);
            bool isCcw = ((abx * bcy) - (aby * bcx)) > 0;
            if (Math.Abs(cosangle) < cosAngleTol)
            {
                float realRoundingDis = (float)Math.Min(rounding, Math.Min(abLen / 2.1, bcLen / 2.1));
                double leftX = bx - (abx * realRoundingDis), leftY = by - (aby * realRoundingDis);
                double rightX = bx + (bcx * realRoundingDis), rightY = by + (bcy * realRoundingDis);
                {
                    float halfAngle = MathF.Acos(cosangle) / 2f;
                    double dx = rightX - leftX, dy = rightY - leftY;
                    double z = (dx * dx) + (dy * dy);
                    if (z > 0)
                    {
                        double n = Math.Sqrt(z);
                        dx /= n;
                        dy /= n;
                    }

                    double dirX = -dy, dirY = dx;
                    if (!isCcw)
                    {
                        dirX = -dirX;
                        dirY = -dirY;
                    }

                    double dis = realRoundingDis / MathF.Sin(halfAngle);
                    double centerX = bx + (dirX * dis), centerY = by + (dirY * dis);
                    double radius = DNorm(leftX - centerX, leftY - centerY);
                    var arc = new ArcSegment(
                        ToPoint2(ScaledD(centerX, centerY)), (long)(radius / ScalingFactor), ToPoint2(ScaledD(leftX, leftY)), ToPoint2(ScaledD(rightX, rightY)),
                        isCcw ? ArcDirection.Ccw : ArcDirection.Cw);
                    AppendArcPoints(res, arc);
                }

                res.Add(ScaledD(rightX, rightY));
            }
            else
            {
                res.Add(polygon[i]);
            }
        }

        RemoveDuplicatePoints(res);
        return res;
    }

    /// <summary><c>rounding_rectangle</c>：同上，圆心取角点、半径取倒圆距离；不去重复点。</summary>
    internal static List<C1.IntPoint> RoundingRectangle(List<C1.IntPoint> polygon, double rounding = 2.0, double angleTol = 30.0 / 180.0 * Math.PI)
    {
        if (polygon.Count < 3)
        {
            return [.. polygon];
        }

        var res = new List<C1.IntPoint>(polygon.Count * 2);
        int mod = polygon.Count;
        double cosAngleTol = Math.Abs(Math.Cos(angleTol));
        for (int i = 0; i < polygon.Count; i++)
        {
            Corner(polygon, i, mod, out double bx, out double by, out double abLen, out double bcLen, out double abx, out double aby, out double bcx, out double bcy);
            float cosangle = (float)((abx * bcx) + (aby * bcy));
            cosangle = Math.Clamp(cosangle, -1f, 1f);
            bool isCcw = ((abx * bcy) - (aby * bcx)) > 0;
            if (Math.Abs(cosangle) < cosAngleTol)
            {
                float realRoundingDis = (float)Math.Min(rounding, Math.Min(abLen / 2.1, bcLen / 2.1));
                double leftX = bx - (abx * realRoundingDis), leftY = by - (aby * realRoundingDis);
                double rightX = bx + (bcx * realRoundingDis), rightY = by + (bcy * realRoundingDis);
                {
                    double radius = realRoundingDis;
                    var arc = new ArcSegment(
                        ToPoint2(ScaledD(bx, by)), (long)(radius / ScalingFactor), ToPoint2(ScaledD(leftX, leftY)), ToPoint2(ScaledD(rightX, rightY)),
                        isCcw ? ArcDirection.Ccw : ArcDirection.Cw);
                    AppendArcPoints(res, arc);
                }

                res.Add(ScaledD(rightX, rightY));
            }
            else
            {
                res.Add(polygon[i]);
            }
        }

        return res;
    }

    /// <summary>
    /// 圆弧离散为 <see cref="ArcFitSize"/> 点（不含终点）：
    /// <c>float cur_angle = polar_start_theta + (float)j/n * angle_radians</c>，越出 [0, 2π] 回绕；点 = center + Point{r·cosf, r·sinf}。
    /// </summary>
    internal static C1.IntPoint ArcPoint(in ArcSegment arc, int j)
    {
        float curAngle = (float)(arc.PolarStartTheta + ((double)((float)j / ArcFitSize) * arc.AngleRadians));
        if (curAngle > 2 * Math.PI)
        {
            curAngle = (float)(curAngle - (2 * Math.PI));
        }
        else if (curAngle < 0)
        {
            curAngle = (float)(curAngle + (2 * Math.PI));
        }

        C1.IntPoint d = RoundPoint(arc.Radius * MathF.Cos(curAngle), arc.Radius * MathF.Sin(curAngle));
        return new C1.IntPoint(arc.Center.X + d.X, arc.Center.Y + d.Y);
    }

    private static void AppendArcPoints(List<C1.IntPoint> res, in ArcSegment arc)
    {
        for (int j = 0; j < ArcFitSize; j++)
        {
            res.Add(ArcPoint(arc, j));
        }
    }

    private static void Corner(
        List<C1.IntPoint> polygon, int i, int mod, out double bx, out double by, out double abLen, out double bcLen,
        out double abx, out double aby, out double bcx, out double bcy)
    {
        C1.IntPoint pa = polygon[(i - 1 + mod) % mod], pb = polygon[i], pc = polygon[(i + 1) % mod];
        double ax = pa.X * ScalingFactor, ay = pa.Y * ScalingFactor;
        bx = pb.X * ScalingFactor;
        by = pb.Y * ScalingFactor;
        double cx = pc.X * ScalingFactor, cy = pc.Y * ScalingFactor;
        abLen = DNorm(ax - bx, ay - by);
        bcLen = DNorm(bx - cx, by - cy);
        abx = (bx - ax) / abLen;
        aby = (by - ay) / abLen;
        bcx = (cx - bx) / bcLen;
        bcy = (cy - by) / bcLen;
    }

    // —— 求交、换算与矩形 ——

    /// <summary><c>ray_intersetion_line</c>：射线 a + t·v1 与线段 bc 求交。</summary>
    internal static (bool Hit, Vector2 Pos) RayIntersectionLine(Vector2 a, Vector2 v1, Vector2 b, Vector2 c)
    {
        Vector2 v2 = c - b;
        double denom = Cross2(v1, v2);
        if (Math.Abs(denom) < Epsilon)
        {
            return (false, Vector2.Zero);
        }

        Vector2 v12 = a - b;
        double numeA = Cross2(v2, v12);
        double numeB = Cross2(v1, v12);
        double t1 = numeA / denom;
        double t2 = numeB / denom;
        if (t1 >= 0 && t2 >= 0 && t2 <= 1.0)
        {
            float t1f = (float)t1;
            return (true, a + new Vector2(t1f * v1.X, t1f * v1.Y));
        }

        return (false, Vector2.Zero);
    }

    internal static List<C1.IntPoint> ScalePolygon(IReadOnlyList<Vector2> points)
    {
        var res = new List<C1.IntPoint>(points.Count);
        foreach (Vector2 p in points)
        {
            res.Add(ScaledF(p));
        }

        return res;
    }

    internal static List<Vector2> UnscalePolygon(IReadOnlyList<C1.IntPoint> polygon)
    {
        var res = new List<Vector2>(polygon.Count);
        foreach (C1.IntPoint p in polygon)
        {
            res.Add(UnscaledF(p));
        }

        return res;
    }

    internal static List<C1.IntPoint> GenerateRectange((C1.IntPoint A, C1.IntPoint B) line, long offset)
    {
        C1.IntPoint p1 = line.A, p2 = line.B;
        double dx = p2.X - p1.X;
        double dy = p2.Y - p1.Y;
        double length = Math.Sqrt((dx * dx) + (dy * dy));
        double ux = dx / length;
        double uy = dy / length;
        double vx = -uy;
        double vy = ux;
        double ox = vx * offset;
        double oy = vy * offset;
        return
        [
            RoundPoint(p1.X + ox, p1.Y + oy),
            RoundPoint(p1.X - ox, p1.Y - oy),
            RoundPoint(p2.X - ox, p2.Y - oy),
            RoundPoint(p2.X + ox, p2.Y + oy),
        ];
    }

    // —— 跳点 ——

    /// <summary>竖直段去掉各跳点 ±range 的部分。</summary>
    internal static List<Type1Segment> RemovePointsFromSegment(Type1Segment segment, IReadOnlyList<Vector2> skipPoints, double range)
    {
        var result = new List<Type1Segment> { segment };
        float x = segment.Start.X;
        foreach (Vector2 point in skipPoints)
        {
            var newResult = new List<Type1Segment>();
            foreach (Type1Segment seg in result)
            {
                if (point.Y + range <= seg.Start.Y || point.Y - range >= seg.End.Y)
                {
                    newResult.Add(seg);
                }
                else
                {
                    if (point.Y - range > seg.Start.Y)
                    {
                        newResult.Add(new Type1Segment(new Vector2(x, seg.Start.Y), new Vector2(x, (float)(point.Y - range))));
                    }

                    if (point.Y + range < seg.End.Y)
                    {
                        newResult.Add(new Type1Segment(new Vector2(x, (float)(point.Y + range)), new Vector2(x, seg.End.Y)));
                    }
                }
            }

            result = newResult;
        }

        result.RemoveAll(static seg => !seg.IsValid);
        return result;
    }

    /// <summary><c>move_point_along_polygon</c>：自交点沿多边形前进 / 后退 offset。</summary>
    internal static Type1IntersectionInfo MovePointAlongPolygon(IReadOnlyList<Vector2> points, Vector2 startPoint, int startIdx, float offset, bool forward, int pairIdx)
    {
        float remainingDistance = offset;
        var res = default(Type1IntersectionInfo);
        int mod = points.Count;
        if (forward)
        {
            int next = (startIdx + 1) % mod;
            remainingDistance -= Norm(points[next] - startPoint);
            if (remainingDistance <= 0)
            {
                res.Idx = startIdx;
                res.Pos = startPoint + (Normalized(points[next] - startPoint) * offset);
                res.PairIdx = pairIdx;
                res.DisFromIdx = Norm(points[startIdx] - res.Pos);
                return res;
            }

            for (int i = (startIdx + 1) % mod; i != startIdx; i = (i + 1) % mod)
            {
                float segmentLength = Norm(points[(i + 1) % mod] - points[i]);
                if (remainingDistance <= segmentLength)
                {
                    float ratio = remainingDistance / segmentLength;
                    res.Idx = i;
                    res.Pos = points[i] + (ratio * (points[(i + 1) % mod] - points[i]));
                    res.DisFromIdx = remainingDistance;
                    res.PairIdx = pairIdx;
                    return res;
                }

                remainingDistance -= segmentLength;
            }

            res.Idx = (startIdx - 1 + mod) % mod;
            res.Pos = points[startIdx];
            res.PairIdx = pairIdx;
            res.DisFromIdx = Norm(res.Pos - points[res.Idx]);
        }
        else
        {
            int next = (startIdx + 1) % mod;
            remainingDistance -= Norm(points[startIdx] - startPoint);
            if (remainingDistance <= 0)
            {
                res.Idx = startIdx;
                res.Pos = startPoint - (Normalized(points[next] - points[startIdx]) * offset);
                res.DisFromIdx = Norm(res.Pos - points[startIdx]);
                res.PairIdx = pairIdx;
                return res;
            }

            for (int i = (startIdx - 1 + mod) % mod; i != startIdx; i = (i - 1 + mod) % mod)
            {
                float segmentLength = Norm(points[(i + 1) % mod] - points[i]);
                if (remainingDistance <= segmentLength)
                {
                    float ratio = remainingDistance / segmentLength;
                    res.Idx = i;
                    res.Pos = points[(i + 1) % mod] - (ratio * (points[(i + 1) % mod] - points[i]));
                    res.DisFromIdx = segmentLength - remainingDistance;
                    res.PairIdx = pairIdx;
                    return res;
                }

                remainingDistance -= segmentLength;
            }

            res.Idx = startIdx;
            res.Pos = points[res.Idx];
            res.PairIdx = pairIdx;
            res.DisFromIdx = 0;
        }

        return res;
    }

    /// <summary><c>insert_points</c>：与相邻点重合（距离² &lt; EPSILON）时只打标记，否则插在 idx 之后。</summary>
    internal static void InsertPoints(List<Type1PointWithFlag> pl, int idx, Vector2 pos, int pairIdx, bool isForward)
    {
        int next = (idx + 1) % pl.Count;
        Vector2 pos1 = pl[idx].Pos;
        Vector2 pos2 = pl[next].Pos;
        if (SquaredNorm(pos - pos1) < Epsilon)
        {
            Type1PointWithFlag p = pl[idx];
            p.PairIdx = pairIdx;
            p.IsForward = isForward;
            pl[idx] = p;
        }
        else if (SquaredNorm(pos - pos2) < Epsilon)
        {
            Type1PointWithFlag p = pl[next];
            p.PairIdx = pairIdx;
            p.IsForward = isForward;
            pl[next] = p;
        }
        else
        {
            pl.Insert(idx + 1, new Type1PointWithFlag { Pos = pos, PairIdx = pairIdx, IsForward = isForward });
        }
    }

    /// <summary><c>add_extra_point</c>：在离 (外框中心 x, 外框底 y) 最近的边中点两侧各插一点（中点本身也插入）。</summary>
    internal static List<C1.IntPoint> AddExtraPoint(List<C1.IntPoint> polygon, int scaleRange)
    {
        if (polygon.Count < 2)
        {
            return polygon;
        }

        var box = Extents(polygon);
        var anchorPoint = new Vector2((float)((box.MinX + box.MaxX) / 2), (float)box.MinY);
        int closestEdgeIdx = 0;
        float minDistSq = float.MaxValue;
        for (int i = 0; i < polygon.Count; ++i)
        {
            C1.IntPoint ai = polygon[i];
            C1.IntPoint bi = polygon[(i + 1) % polygon.Count];
            var a0 = new Vector2(ai.X, ai.Y);
            var b0 = new Vector2(bi.X, bi.Y);
            Vector2 mid0 = (a0 + b0) * 0.5f;
            float distSq = SquaredNorm(anchorPoint - mid0);
            if (distSq < minDistSq)
            {
                minDistSq = distSq;
                closestEdgeIdx = i;
            }
        }

        C1.IntPoint aI = polygon[closestEdgeIdx];
        C1.IntPoint bI = polygon[(closestEdgeIdx + 1) % polygon.Count];
        var a = new Vector2(aI.X, aI.Y);
        var b = new Vector2(bI.X, bI.Y);
        Vector2 mid = (a + b) * 0.5f;
        Vector2 dirToA = a - mid;
        Vector2 dirToB = b - mid;
        float lenA = Norm(dirToA);
        float lenB = Norm(dirToB);
        if (lenA < Epsilon || lenB < Epsilon)
        {
            return polygon;
        }

        dirToA = new Vector2(dirToA.X / lenA, dirToA.Y / lenA);
        dirToB = new Vector2(dirToB.X / lenB, dirToB.Y / lenB);
        float maxRange = Math.Min(lenA, lenB) * 0.9f;
        float range = Math.Min((float)scaleRange, maxRange);
        Vector2 offsetToAF = mid + (dirToA * range);
        Vector2 offsetToBF = mid + (dirToB * range);
        C1.IntPoint midI = ToIntPoint(mid);
        C1.IntPoint offsetToAI = ToIntPoint(offsetToAF);
        C1.IntPoint offsetToBI = ToIntPoint(offsetToBF);
        var res = new List<C1.IntPoint>(polygon.Count + 3);
        for (int i = 0; i < polygon.Count; ++i)
        {
            res.Add(polygon[i]);
            if (i == closestEdgeIdx)
            {
                res.Add(offsetToAI);
                res.Add(midI);
                res.Add(offsetToBI);
            }
        }

        return res;

        static C1.IntPoint ToIntPoint(Vector2 p) => new(Clamp(p.X), Clamp(p.Y));

        static long Clamp(float v)
        {
            const float KMin = long.MinValue;
            const float KMax = long.MaxValue;
            v = Math.Clamp(v, KMin, KMax);
            // std::lround(float)：半数远离零；夹到 2^63 时 lround 越界（原版未定义），这里饱和。
            double r = Mixed.CText.RoundHalfAway(v);
            return r >= 9.2233720368547758E18 ? long.MaxValue : (long)r;
        }
    }

    /// <summary>
    /// <c>remove_points_from_polygon</c>：每个跳点向塔外侧水平打射线，与多边形的交点前后各让出 range，
    /// 把多边形拆成若干折线；<paramref name="insertSkipPg"/> 追加插点后的完整环（供擦嘴路径）。
    /// 交点排序照 libc++ <c>std::sort</c>（<see cref="LibcxxSort"/>），平局次序同 macOS 参照构建。
    /// </summary>
    internal static List<List<C1.IntPoint>> RemovePointsFromPolygon(
        List<C1.IntPoint> polygonOri, IReadOnlyList<Vector2> skipPoints, double range, float wtWidth, List<C1.IntPoint> insertSkipPg)
    {
        List<C1.IntPoint> polygon = AddExtraPoint(polygonOri, (int)(range / ScalingFactor));
        if (polygon.Count < 2)
        {
            return [ToPolyline(polygon)];
        }

        var result = new List<List<C1.IntPoint>>();
        var newPl = new List<Type1PointWithFlag>();
        var interInfo = new List<Type1IntersectionInfo>();
        var box = Extents(polygon);
        var anchorPoint = new C1.IntPoint((box.MinX + box.MaxX) / 2, box.MinY);
        var points = new List<Vector2>(polygon.Count);
        {
            int idx = ClosestPointIndex(polygon, anchorPoint);
            List<C1.IntPoint> tmpPoly = SplitAtIndex(polygon, idx);
            foreach (C1.IntPoint p in tmpPoly)
            {
                points.Add(new Vector2((float)(p.X * ScalingFactor), (float)(p.Y * ScalingFactor)));
            }

            points.RemoveAt(points.Count - 1);
        }

        for (int i = 0; i < skipPoints.Count; i++)
        {
            bool isLeft = Math.Abs(skipPoints[i].X) < wtWidth / 2f;
            Vector2 ray = isLeft ? new Vector2(-1, 0) : new Vector2(1, 0);
            for (int j = 0; j < points.Count; j++)
            {
                Vector2 p1 = points[j];
                Vector2 p2 = points[(j + 1) % points.Count];
                (bool isInter, Vector2 interPos) = RayIntersectionLine(skipPoints[i], ray, p1, p2);
                if (isInter)
                {
                    Type1IntersectionInfo fwd = MovePointAlongPolygon(points, interPos, j, (float)range, true, i);
                    Type1IntersectionInfo bwd = MovePointAlongPolygon(points, interPos, j, (float)range, false, i);
                    bwd.IsForward = false;
                    fwd.IsForward = true;
                    interInfo.Add(bwd);
                    interInfo.Add(fwd);
                    break;
                }
            }
        }

        foreach (Vector2 p in points)
        {
            newPl.Add(new Type1PointWithFlag { Pos = p, PairIdx = -1 });
        }

        Type1IntersectionInfo[] sorted = [.. interInfo];
        LibcxxSort.Sort(sorted, static (lhs, rhs) => rhs.Idx == lhs.Idx ? lhs.DisFromIdx < rhs.DisFromIdx : lhs.Idx < rhs.Idx);
        for (int i = sorted.Length - 1; i >= 0; i--)
        {
            InsertPoints(newPl, sorted[i].Idx, sorted[i].Pos, sorted[i].PairIdx, sorted[i].IsForward);
        }

        foreach (Type1PointWithFlag p in newPl)
        {
            insertSkipPg.Add(ScaledF(p.Pos));
        }

        int beg = 0;
        bool skip = true;
        int k = beg;
        var pl = new List<C1.IntPoint>();
        do
        {
            if (skip || newPl[k].PairIdx == -1)
            {
                pl.Add(ScaledF(newPl[k].Pos));
                k = (k + 1) % newPl.Count;
                skip = false;
            }
            else
            {
                if (pl.Count != 0)
                {
                    pl.Add(ScaledF(newPl[k].Pos));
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
                pl.Add(ScaledF(newPl[k].Pos));
            }

            result.Add(pl);
        }

        return result;
    }

    /// <summary>
    /// <c>construct_gap_for_skip_points</c>。原版 <c>insert_skip_polygon</c> 为引用出参（无跳点时整体赋值，有跳点时追加；
    /// 调用方传入的是空多边形），这里用 out 出参、从空表开始。
    /// </summary>
    internal static List<List<C1.IntPoint>> ConstructGapForSkipPoints(
        List<C1.IntPoint> polygon, IReadOnlyList<Vector2> skipPoints, float wtWidth, float gapLength, out List<C1.IntPoint> insertSkipPolygon)
    {
        if (skipPoints.Count == 0)
        {
            insertSkipPolygon = [.. polygon];
            return [ToPolyline(polygon)];
        }

        insertSkipPolygon = [];
        return RemovePointsFromPolygon(polygon, skipPoints, gapLength, wtWidth, insertSkipPolygon);
    }

    internal static List<C1.IntPoint> GenerateRectanglePolygon(Vector2 min, Vector2 max) =>
        [ScaledF(min), ScaledF(new Vector2(max.X, min.Y)), ScaledF(max), ScaledF(new Vector2(min.X, max.Y))];

    internal static string FlushPlannerQueueCommand(Type1GcodeFlavor flavor) => flavor == Type1GcodeFlavor.Klipper ? "M400\n" : "G4 S0\n";

    internal static string WaitCommand(Type1GcodeFlavor flavor, float seconds)
    {
        if (flavor == Type1GcodeFlavor.Klipper)
        {
            float ms = seconds * 1000f;
            return "G4 P" + ((long)Mixed.CText.RoundHalfAway(ms)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n";
        }

        return "G4 S" + Mixed.CText.FormatFixed(seconds, 3) + "\n";
    }
}
