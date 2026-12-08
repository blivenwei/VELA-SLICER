using System.Numerics;

namespace Vela.Application.Measure;

/// <summary>The measure tool's dimensioning in screen space, as Bambu Studio GLGizmoMeasure::render_dimensioning, without depth
/// test. Positions are view (DIP) coordinates from <c>project</c>; lengths given in pixels by the original are pixels times
/// <c>pixel</c> (DIP per device pixel).</summary>
public static class MeasureDimensions
{
    public const float TriangleBase = 10f, TriangleHeight = TriangleBase * 1.618033f;
    public static readonly Vector3 White = new(1, 1, 1), Red = new(1, 0, 0), Green = new(0, 1, 0), Blue = new(0, 0, 1);
    public static readonly Vector3 LightGray = new(0.75f, 0.75f, 0.75f);

    public readonly record struct Line(Vector2 A, Vector2 B, Vector3 Color, float Width);
    public readonly record struct Triangle(Vector2 A, Vector2 B, Vector2 C, Vector3 Color);
    public enum LabelKind { Distance, Angle }
    /// <summary>A value label: its lower left corner at <see cref="Anchor"/>. <see cref="Value"/> is the number the edit box starts
    /// from.</summary>
    public readonly record struct Label(LabelKind Kind, Vector2 Anchor, string Text, double Value);

    public sealed class Drawing
    {
        public List<Line> Lines { get; } = [];
        public List<Triangle> Triangles { get; } = [];
        public List<Label> Labels { get; } = [];
    }

    /// <summary>The stem and the two arrow heads of a distance from <paramref name="v1"/> to <paramref name="v2"/> on screen: when the
    /// two ends are closer than two arrow heights the stem runs two heights past each end and the arrows sit outside, pointing in;
    /// otherwise the arrows point out from the ends.</summary>
    public readonly record struct ArrowLayout(Vector2 StemFrom, Vector2 StemTo, Vector2 Tip1, Vector2 Direction1, Vector2 Tip2, Vector2 Direction2, bool Overlap);

    public static ArrowLayout Arrows(Vector2 v1, Vector2 v2, float triangleHeight)
    {
        var d = v2 - v1; var len = d.Length(); var u = d / len;
        var overlap = len - 2 * triangleHeight < 0;
        return overlap
            ? new(v1 - 2 * triangleHeight * u, v2 + 2 * triangleHeight * u, v1, u, v2, -u, true)
            : new(v1, v2, v1, -u, v2, u, false);
    }

    /// <summary>The arrow triangle (tip at the origin, base <see cref="TriangleHeight"/> behind it) at <paramref name="tip"/>
    /// pointing along <paramref name="direction"/> (unit), sizes in DIP.</summary>
    public static Triangle Arrow(Vector2 tip, Vector2 direction, float height, float width, Vector3 color)
    {
        var side = new Vector2(-direction.Y, direction.X);
        var back = tip - height * direction;
        return new(tip, back + 0.5f * width * side, back - 0.5f * width * side, color);
    }

    public static (Vec3d From, Vec3d X, Vec3d Y, Vec3d To) XyzLegs(DistAndPoints dap)
    {
        var x = new Vec3d(dap.To.X, dap.From.Y, dap.From.Z);
        var y = new Vec3d(dap.To.X, dap.To.Y, dap.From.Z);
        return (dap.From, x, y, dap.To);
    }

    public static int ArcResolution(double angle) => Math.Max(2, (int)(uint)(64 * angle / Math.PI));

    /// <summary>The arc's points (world): <paramref name="center"/> + radius times e1 turned about e1 x e2 by 0 .. angle.</summary>
    public static IReadOnlyList<Vec3d> ArcPoints(AngleAndEdges angle, double radius)
    {
        var e1 = MeasureCompute.EdgeDirection(angle.E1); var e2 = MeasureCompute.EdgeDirection(angle.E2);
        var normal = e1.Cross(e2).Normalized();
        var resolution = ArcResolution(angle.Angle); var step = angle.Angle / resolution;
        var points = new Vec3d[resolution + 1];
        for (var i = 0; i <= resolution; i++) points[i] = angle.Center + radius * Rotate(e1, normal, step * i);
        return points;
    }

    public static Vec3d Rotate(Vec3d v, Vec3d axis, double a)
    {
        var (s, c) = Math.SinCos(a);
        return c * v + s * axis.Cross(v) + (1 - c) * axis.Dot(v) * axis;
    }

    /// <summary>The dimensioning of <paramref name="first"/> and <paramref name="second"/> (null: <paramref name="first"/> is a circle
    /// measured against its centre) with <paramref name="m"/> their measurement. <paramref name="project"/> gives the view position of
    /// a world point (null when it is not in front of the camera). <paramref name="pixel"/> is DIP per device pixel;
    /// <paramref name="invZoom"/> world millimetres per device pixel (the angle's arrows are drawn in the arc's plane).
    /// <paramref name="faceFace"/> is the assembly tool's face mode (no XYZ legs).</summary>
    public static Drawing Build(MeasureFeature first, MeasureFeature? second, MeasurementResult m, Func<Vec3d, Vector2?> project, float pixel, double invZoom,
        bool faceFace = false)
    {
        var drawing = new Drawing();
        float height = TriangleHeight * pixel, width = TriangleBase * pixel;

        void PointPoint(Vec3d v1, Vec3d v2, double distance, Vector3 color, bool showLabel = true, bool showFirstTriangle = true)
        {
            if ((v2 - v1).SquaredNorm() < 0.000001 || Math.Abs(distance) < 0.001) return;
            if (project(v1) is not { } a || project(v2) is not { } b) return;
            if (Vector2.DistanceSquared(a, b) <= 1e-12f * Math.Min(a.LengthSquared(), b.LengthSquared())) return;
            var layout = Arrows(a, b, height);
            drawing.Lines.Add(new(layout.StemFrom, layout.StemTo, color, 2 * pixel));
            // the arrow model keeps its white; only the line's colour is set per call
            if (showFirstTriangle) drawing.Triangles.Add(Arrow(layout.Tip1, layout.Direction1, height, width, White));
            drawing.Triangles.Add(Arrow(layout.Tip2, layout.Direction2, height, width, White));
            if (showLabel) drawing.Labels.Add(new(LabelKind.Distance, 0.5f * (a + b), MeasureSelection.Format(distance) + " mm", distance));
        }

        void Projected(Vec3d p, Vec3d q, Vector3 color, float lineWidth)
        {
            if (project(p) is { } a && project(q) is { } b && Vector2.DistanceSquared(a, b) > 1e-12f) drawing.Lines.Add(new(a, b, color, lineWidth * pixel));
        }

        void PointEdge(MeasureFeature edge)
        {
            if (m.DistanceInfinite is not { } inf) return;
            var (s, e) = edge.GetEdge();
            var vProj = inf.To; var e1e2 = e - s; var vProje1 = vProj - s;
            var onE1Side = vProje1.Dot(e1e2) < -MeasureCompute.Epsilon;
            var onE2Side = !onE1Side && vProje1.Norm() > e1e2.Norm();
            if (onE1Side || onE2Side) Projected(onE1Side ? s : e, vProj, LightGray, 1);
        }

        void ArcEdgeEdge(double radius = 0)
        {
            if (m.Angle is not { } angle) return;
            if (Math.Abs(angle.Angle) < MeasureCompute.Epsilon || Math.Abs(angle.Radius) < MeasureCompute.Epsilon) return;
            var drawRadius = radius > 0 ? radius : angle.Radius;
            var e1Unit = MeasureCompute.EdgeDirection(angle.E1); var e2Unit = MeasureCompute.EdgeDirection(angle.E2);
            var resolution = ArcResolution(angle.Angle); var step = angle.Angle / resolution;
            var normal = e1Unit.Cross(e2Unit).Normalized();
            var points = ArcPoints(angle, drawRadius);
            for (var i = 0; i + 1 < points.Count; i++) Projected(points[i], points[i + 1], White, 2);
            foreach (var endpoint in new[] { 1, 2 })
            {
                var position = angle.Center + drawRadius * Rotate(e1Unit, normal, endpoint == 1 ? 0 : step * resolution);
                var direction = (endpoint == 1 ? -1 : 1) * normal.Cross(position - angle.Center).Normalized();
                var side = normal.Cross(direction).Normalized();
                var back = position - TriangleHeight * invZoom * direction;
                if (project(position) is { } t && project(back + 0.5 * TriangleBase * invZoom * side) is { } l && project(back - 0.5 * TriangleBase * invZoom * side) is { } r)
                    drawing.Triangles.Add(new(t, l, r, White));
            }
            var e11e12 = angle.E1.Item2 - angle.E1.Item1; var e11center = angle.Center - angle.E1.Item1; var e11centerLen = e11center.Norm();
            if (e11centerLen > MeasureCompute.Epsilon && e11center.Dot(e11e12) < 0.0)
                Projected(angle.Center, angle.Center + e11centerLen * MeasureCompute.EdgeDirection(angle.E1), LightGray, 1);
            var e21centerLen = (angle.Center - angle.E2.Item1).Norm();
            if (e21centerLen > MeasureCompute.Epsilon)
                Projected(angle.Center, angle.Center + (angle.Coplanar && radius > 0 ? e21centerLen : drawRadius) * MeasureCompute.EdgeDirection(angle.E2), LightGray, 1);
            var labelWorld = angle.Center + drawRadius * Rotate(e1Unit, normal, step * 0.5 * resolution);
            if (project(labelWorld) is { } at)
                drawing.Labels.Add(new(LabelKind.Angle, at, MeasureSelection.Format(angle.Angle * 180 / Math.PI) + "°", angle.Angle * 180 / Math.PI));
        }

        void ArcWithRadius()
        {
            if (m.Angle is not { } angle || angle.Radius == 0.0) return;
            ArcEdgeEdge(angle.Radius);
        }

        var f1 = first; var f2 = second ?? MeasureFeature.Point(first.GetCircle().Center);
        if ((int)f1.Type > (int)f2.Type) (f1, f2) = (f2, f1);
        if (f1.Type == MeasureFeatureType.Edge && f2.Type == MeasureFeatureType.Edge) ArcEdgeEdge();
        else if (f1.Type == MeasureFeatureType.Edge && f2.Type == MeasureFeatureType.Plane) ArcWithRadius();
        else if (f1.Type == MeasureFeatureType.Plane && f2.Type == MeasureFeatureType.Plane) ArcWithRadius();

        if (m.HasDistanceData)
        {
            if (f1.Type == MeasureFeatureType.Point && f2.Type == MeasureFeatureType.Edge) PointEdge(f2);
            var dap = m.DistanceInfinite ?? m.DistanceStrict!.Value;
            if (second is not null && !faceFace)
            {
                var (from, x, y, to) = XyzLegs(dap);
                PointPoint(from, x, x.X - from.X, Red, false, false);
                PointPoint(x, y, y.Y - x.Y, Green, false, false);
                PointPoint(y, to, to.Z - y.Z, Blue, false, false);
            }
            PointPoint(dap.From, dap.To, dap.Dist, White);
        }
        return drawing;
    }
}
