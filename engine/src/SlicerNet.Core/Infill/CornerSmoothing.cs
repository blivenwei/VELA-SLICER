using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

internal readonly record struct Vec2d(double X, double Y)
{
    public static Vec2d operator +(Vec2d a, Vec2d b) => new(a.X + b.X, a.Y + b.Y);

    public static Vec2d operator -(Vec2d a, Vec2d b) => new(a.X - b.X, a.Y - b.Y);

    public static Vec2d operator *(double s, Vec2d a) => new(s * a.X, s * a.Y);

    public static Vec2d operator /(Vec2d a, double s) => new(a.X / s, a.Y / s);

    public double Dot(Vec2d b) => (X * b.X) + (Y * b.Y);

    public double SquaredNorm() => (X * X) + (Y * Y);

    public double Norm() => Math.Sqrt(SquaredNorm());
}

/// <summary>
/// 稀疏填充圆角（<c>sparse_infill_smooth_factor</c>），逐句照译原版〔Lix 3bd21e04 `Fill/FillCornerSmoothing.hpp` / `.cpp`〕：
/// 把尖角换成五次贝塞尔曲线（端点曲率 0，与相邻直段 G2 相接），曲线两端各占较短邻段的 factor/2，按 <c>resolution</c>（缩放坐标）二分展平；
/// 转角余弦 &lt; −0.9 的回头弯、共线点、重复点不动。点逐个推入、经 emit 交出。缓存上一个角的展平结果，其作用域照原版：
/// 折线每条一个平滑器，多边形一批共用一个，平面路径整条一个。
/// </summary>
internal sealed class CornerSmoother
{
    internal const double Epsilon = 1e-4;

    // 比这更尖的转角不动：替代曲线两端几乎重合，会圆成退化的小环而不是回头弯。
    private const double MinSmoothedTurnCosine = -0.9;

    private readonly double _cornerDistanceRatio;
    private readonly double _tolerance;
    private readonly double _maxCornerDistance;
    private readonly Func<Vec2d, Vec2d, bool>? _cornerFilter;
    private readonly List<Vec2d> _cornerPoints = [];
    private readonly List<Vec2d> _cachedCoefficients = [];
    private double _cachedDistance;
    private double _cachedCosine;
    private bool _hasCachedCoefficients;
    private readonly Vec2d[] _window = new Vec2d[3];
    private int _held;

    /// <summary>
    /// <paramref name="tolerance"/> 为展平的最大弦高（与推入点同单位）；<paramref name="maxCornerDistance"/> 为曲线沿一条邻段的最大伸长（0 不限）；
    /// <paramref name="cornerFilter"/> 判某角可否以 from → to 的曲线替代（不可则留尖角）。
    /// </summary>
    internal CornerSmoother(double smoothFactor, double tolerance, double maxCornerDistance = 0, Func<Vec2d, Vec2d, bool>? cornerFilter = null)
    {
        _cornerDistanceRatio = 0.5 * Sanitize(smoothFactor);
        _tolerance = tolerance;
        _maxCornerDistance = maxCornerDistance;
        _cornerFilter = cornerFilter;
    }

    /// <summary>原版 sanitize_smooth_factor：非有限值关闭平滑，其余钳到 [0, 1]。</summary>
    internal static double Sanitize(double smoothFactor) => double.IsFinite(smoothFactor) ? Math.Clamp(smoothFactor, 0.0, 1.0) : 0.0;

    internal bool Enabled => _cornerDistanceRatio > 0;

    internal void Push(Vec2d point, Action<Vec2d> emit)
    {
        if (_held == 0)
        {
            // 路径首点是端点而不是角，原样留下。
            emit(point);
            _window[_held++] = point;
            return;
        }

        if (_held > 1 && IsOnStraightRun(_window[_held - 2], _window[_held - 1], point))
        {
            _window[_held - 1] = point;
            return;
        }

        if (_held < 3)
        {
            _window[_held++] = point;
            return;
        }

        EmitCorner(_window[0], _window[1], _window[2], emit);
        _window[0] = _window[1];
        _window[1] = _window[2];
        _window[2] = point;
    }

    /// <summary>交出路径末点，并为下一条路径复位。</summary>
    internal void Flush(Action<Vec2d> emit)
    {
        if (_held > 2)
        {
            EmitCorner(_window[0], _window[1], _window[2], emit);
        }

        if (_held > 1)
        {
            emit(_window[_held - 1]);
        }

        _held = 0;
    }

    private void EmitCorner(Vec2d previous, Vec2d corner, Vec2d next, Action<Vec2d> emit)
    {
        RoundCorner(previous, corner, next);
        foreach (Vec2d p in _cornerPoints)
        {
            emit(p);
        }
    }

    private static bool IsOnStraightRun(Vec2d previous, Vec2d vertex, Vec2d next)
    {
        Vec2d incomingLeg = vertex - previous;
        Vec2d outgoingLeg = next - vertex;
        double incomingLength = incomingLeg.Norm();
        double outgoingLength = outgoingLeg.Norm();

        // 与相邻点重合的顶点没有自己的方向。
        if (incomingLength < Epsilon || outgoingLength < Epsilon)
        {
            return true;
        }

        Vec2d incoming = incomingLeg / incomingLength;
        Vec2d outgoing = outgoingLeg / outgoingLength;
        return incoming.Dot(outgoing) > 0 && Math.Abs((incoming.X * outgoing.Y) - (incoming.Y * outgoing.X)) < Epsilon;
    }

    private void RoundCorner(Vec2d previous, Vec2d corner, Vec2d next)
    {
        _cornerPoints.Clear();
        Vec2d incomingLeg = corner - previous;
        Vec2d outgoingLeg = next - corner;
        double incomingLength = incomingLeg.Norm();
        double outgoingLength = outgoingLeg.Norm();
        if (incomingLength < Epsilon || outgoingLength < Epsilon)
        {
            _cornerPoints.Add(corner);
            return;
        }

        Vec2d incoming = incomingLeg / incomingLength;
        Vec2d outgoing = outgoingLeg / outgoingLength;
        double cross = (incoming.X * outgoing.Y) - (incoming.Y * outgoing.X);

        // 共线顶点不是角，回头弯圆不了，见上。
        if (Math.Abs(cross) < Epsilon || incoming.Dot(outgoing) < MinSmoothedTurnCosine)
        {
            _cornerPoints.Add(corner);
            return;
        }

        // 至多占较短邻段的一半，相邻两角的曲线因此不相交。
        double cornerDistance = _cornerDistanceRatio * Math.Min(incomingLength, outgoingLength);
        if (_maxCornerDistance > 0)
        {
            cornerDistance = Math.Min(cornerDistance, _maxCornerDistance);
        }

        Vec2d curveStart = corner - (cornerDistance * incoming);
        Vec2d curveEnd = corner + (cornerDistance * outgoing);
        if (_cornerFilter is not null && !_cornerFilter(curveStart, curveEnd))
        {
            _cornerPoints.Add(corner);
            return;
        }

        List<Vec2d> coefficients = CurveCoefficients(cornerDistance, incoming, outgoing);
        _cornerPoints.Add(curveStart);
        foreach (Vec2d c in coefficients)
        {
            _cornerPoints.Add(corner + (c.X * incoming) + (c.Y * outgoing));
        }
    }

    private List<Vec2d> CurveCoefficients(double cornerDistance, Vec2d incoming, Vec2d outgoing)
    {
        double cosine = incoming.Dot(outgoing);

        // 同大小同转角的角全等、展平结果相同；填充路径反复经过同一种角。
        if (_hasCachedCoefficients && cornerDistance == _cachedDistance && cosine == _cachedCosine)
        {
            return _cachedCoefficients;
        }

        // 标准角：从入段 −d 到出段 +d；两端各前三控制点共线等距，端点二阶导为 0、曲率为 0。
        double d = cornerDistance;
        Vec2d[] cornerCurve = [new(-d, 0), new(-0.7 * d, 0), new(-0.4 * d, 0), new(0, 0.4 * d), new(0, 0.7 * d), new(0, d)];

        // 平滑器的容差无效时保留一个有限正值。
        double deviation = _tolerance > 0 && double.IsFinite(_tolerance) ? _tolerance : Epsilon;
        FlattenBezier(cornerCurve, incoming, outgoing, deviation, _cachedCoefficients);
        _cachedDistance = cornerDistance;
        _cachedCosine = cosine;
        _hasCachedCoefficients = true;
        return _cachedCoefficients;
    }

    // 控制点以角的（入向, 出向）基表示，非直角时不正交。
    private static bool IsBezierFlat(Vec2d[] curve, Vec2d incoming, Vec2d outgoing, double deviation)
    {
        // 贝塞尔曲线在控制点凸包内：每个控制点都在端点弦两侧 deviation 宽的带内，即保守地限住展平误差。叉积为弦长乘垂距，比平方免开方。
        Vec2d InPlane(Vec2d c) => (c.X * incoming) + (c.Y * outgoing);
        Vec2d chord = InPlane(curve[^1] - curve[0]);
        double chordLengthSq = chord.SquaredNorm();
        double maxCrossSq = deviation * deviation * chordLengthSq;
        for (int i = 1; i + 1 < curve.Length; ++i)
        {
            Vec2d offset = InPlane(curve[i] - curve[0]);
            double cross = (chord.X * offset.Y) - (chord.Y * offset.X);
            if (cross * cross > maxCrossSq)
            {
                return false;
            }
        }

        return true;
    }

    // de Casteljau 在 t = 0.5 处二分；右半从后往前填，两半保持原参数方向。
    private static void SubdivideBezier(Vec2d[] curve, Vec2d[] left, Vec2d[] right)
    {
        var subdivision = (Vec2d[])curve.Clone();
        int n = curve.Length;
        left[0] = subdivision[0];
        right[n - 1] = subdivision[n - 1];
        for (int level = 1; level < n; ++level)
        {
            for (int i = 0; i + level < n; ++i)
            {
                subdivision[i] = 0.5 * (subdivision[i] + subdivision[i + 1]);
            }

            left[level] = subdivision[0];
            right[n - level - 1] = subdivision[n - level - 1];
        }
    }

    private static void FlattenBezier(Vec2d[] curve, Vec2d incoming, Vec2d outgoing, double deviation, List<Vec2d> output)
    {
        // 至少二分一次，圆角不会塌成一条斜弦；统一深度使采样在 t = k / 2^depth 等距。
        const int MaxDepth = 16;
        var subcurves = new List<Vec2d[]> { new Vec2d[6], new Vec2d[6] };
        SubdivideBezier(curve, subcurves[0], subcurves[1]);
        for (int depth = 1; depth < MaxDepth; ++depth)
        {
            bool allFlat = true;
            foreach (Vec2d[] c in subcurves)
            {
                if (!IsBezierFlat(c, incoming, outgoing, deviation))
                {
                    allFlat = false;
                    break;
                }
            }

            if (allFlat)
            {
                break;
            }

            var finer = new List<Vec2d[]>(subcurves.Count * 2);
            for (int i = 0; i < subcurves.Count; ++i)
            {
                var l = new Vec2d[6];
                var r = new Vec2d[6];
                SubdivideBezier(subcurves[i], l, r);
                finer.Add(l);
                finer.Add(r);
            }

            subcurves = finer;
        }

        // 曲线起点不放入，与通向它的直段共用。
        output.Clear();
        foreach (Vec2d[] c in subcurves)
        {
            output.Add(c[^1]);
        }
    }

    /// <summary>
    /// 原版 smooth_corners：已缩放点列的圆角。多边形隐式闭合，每个顶点都是角（先推末点、最后绕回首点，其输出再去掉）；折线两端原样保留，即使重合。
    /// 输出点 ⌊x + 0.5⌋ 取整。
    /// </summary>
    private static List<Point2> SmoothCorners(Point2[] points, bool polygon, CornerSmoother smoother)
    {
        int skip = polygon ? 1 : 0;
        var smoothed = new List<Point2>(2 * points.Length);
        void Emit(Vec2d p)
        {
            if (skip > 0)
            {
                --skip;
                return;
            }

            smoothed.Add(new Point2((long)Math.Floor(p.X + 0.5), (long)Math.Floor(p.Y + 0.5)));
        }

        Action<Vec2d> emit = Emit;
        if (polygon)
        {
            smoother.Push(ToVec(points[^1]), emit);
        }

        foreach (Point2 p in points)
        {
            smoother.Push(ToVec(p), emit);
        }

        if (polygon)
        {
            // 首点绕回，末点也成为角。
            smoother.Push(ToVec(points[0]), emit);
        }

        smoother.Flush(emit);
        if (polygon)
        {
            // 冲出的点是绕回的首点，多边形不存它。
            smoothed.RemoveAt(smoothed.Count - 1);
        }

        return smoothed;
    }

    private static Vec2d ToVec(Point2 p) => new(p.X, p.Y);

    private static void RemoveDuplicatePoints(List<Point2> points)
    {
        if (points.Count == 0)
        {
            return;
        }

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

    /// <summary>原版 smooth_polyline_corners：一条已缩放折线就地圆角（新建平滑器）；少于三点不动。</summary>
    internal static Point2[] SmoothPolyline(Point2[] polyline, double smoothFactor, double tolerance, double maxCornerDistance = 0, Func<Vec2d, Vec2d, bool>? cornerFilter = null)
    {
        var smoother = new CornerSmoother(smoothFactor, tolerance, maxCornerDistance, cornerFilter);
        if (!smoother.Enabled || polyline.Length < 3)
        {
            return polyline;
        }

        List<Point2> points = SmoothCorners(polyline, polygon: false, smoother);

        // 取整回整数格时，曲线上相邻采样可能重合。
        RemoveDuplicatePoints(points);
        return [.. points];
    }

    internal static void SmoothPolylines(List<Point2[]> polylines, double smoothFactor, double tolerance, double maxCornerDistance = 0, Func<Vec2d, Vec2d, bool>? cornerFilter = null)
    {
        if (Sanitize(smoothFactor) == 0)
        {
            return;
        }

        for (int i = 0; i < polylines.Count; i++)
        {
            polylines[i] = SmoothPolyline(polylines[i], smoothFactor, tolerance, maxCornerDistance, cornerFilter);
        }
    }

    /// <summary>
    /// 原版 smooth_polygons_corners：一批多边形共用一个平滑器，每个顶点都是角；少于三点不动。首末两角的曲线若在共边上相遇，去掉重复的末点。
    /// </summary>
    internal static void SmoothPolygons(List<Point2[]> polygons, double smoothFactor, double tolerance, double maxCornerDistance = 0, Func<Vec2d, Vec2d, bool>? cornerFilter = null)
    {
        var smoother = new CornerSmoother(smoothFactor, tolerance, maxCornerDistance, cornerFilter);
        if (!smoother.Enabled)
        {
            return;
        }

        for (int i = 0; i < polygons.Count; i++)
        {
            if (polygons[i].Length < 3)
            {
                continue;
            }

            List<Point2> points = SmoothCorners(polygons[i], polygon: true, smoother);
            RemoveDuplicatePoints(points);
            if (points.Count > 1 && points[0] == points[^1])
            {
                points.RemoveAt(points.Count - 1);
            }

            polygons[i] = [.. points];
        }
    }

    internal static double ScaledResolution(long resolutionNm) => (resolutionNm / 1e6) / 0.000001;
}
