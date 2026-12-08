using System.Numerics;

namespace Vela.Application.Measure;

/// <summary>What the measure tool draws in 3D, as Bambu Studio: a point is a sphere, an edge a cylinder, a circle a torus, a plane
/// its facets filled; sizes are screen pixels times the camera's inverse zoom. Hover green, selection 1 cyan, selection 2 magenta,
/// the unmeasured part of a feature (a centre's circle, a circle's centre) grey.</summary>
public static class MeasureOverlay
{
    public static readonly Vector3 Hover = new(0f, 1f, 0f);
    public static readonly Vector3 First = new(0.25f, 0.75f, 0.75f);
    public static readonly Vector3 Second = new(0.75f, 0.25f, 0.75f);
    public static readonly Vector3 Neutral = new(0.5f, 0.5f, 0.5f);

    /// <summary>The sphere radius in pixels.</summary>
    public const float SpherePixels = 7.5f;
    /// <summary>The edge cylinder radius in pixels.</summary>
    public const float CylinderPixels = 5f;
    /// <summary>The ring's tube radius in pixels.</summary>
    public const float TorusPixels = 5f;
    /// <summary>A filled plane sits this far (mm) above its facets.</summary>
    public const float PlaneOffset = 0.05f;
    public const float HoverEmission = 0.5f, Emission = 0.25f;

    public enum SolidKind { Sphere, Cylinder, Torus, Plane }

    /// <summary>One drawn solid. Sphere: <see cref="A"/> centre. Cylinder: <see cref="A"/> to <see cref="B"/>. Torus:
    /// <see cref="A"/> centre, <see cref="B"/> normal, <see cref="Radius"/>. Plane: plane <see cref="Plane"/> of
    /// <see cref="Volume"/>'s features.</summary>
    public readonly record struct Solid(SolidKind Kind, Vec3d A, Vec3d B, double Radius, Vector3 Color, float Emission, MeasureVolume Volume = default, int Plane = -1);

    /// <param name="hover">The feature under the cursor (null: none or a selection's sphere).</param>
    /// <param name="pointMode">Shift is held: the hover is a point on a feature.</param>
    /// <param name="hoverSphere">The cursor is on selection 1 or 2's sphere, 0: no.</param>
    public static List<Solid> Build(MeasureItem? hover, bool pointMode, MeasureItem? first, MeasureItem? second, int hoverSphere = 0)
    {
        var solids = new List<Solid>();
        // the feature under the cursor (with Shift, the feature the point lies on), and the point
        var curr = hover is null ? null : pointMode ? hover.Source : hover.Feature;
        var currVolume = hover?.Volume ?? default;
        Vec3d? pointOnFeature = hover is not null && pointMode && hover.Feature.Type == MeasureFeatureType.Point ? hover.Feature.GetPoint() : null;
        bool Is(MeasureFeature? f, MeasureVolume fv, MeasureFeature? g, MeasureVolume gv) =>
            f is not null && g is not null && fv == gv && MeasureSelection.SameFeature(f, g);

        Vector3 HoverSelectionColor() =>
            pointMode && first is null || !pointMode && (first is null || Is(curr, currVolume, first.Feature, first.Volume)) ? First : Second;
        Vector3 HoveringColor() => pointMode ? Hover : HoverSelectionColor();

        void Render(MeasureFeature feature, MeasureVolume volume, Vector3[] colors, bool hovered)
        {
            var e = hovered ? HoverEmission : Emission;
            switch (feature.Type)
            {
                case MeasureFeatureType.Point:
                    solids.Add(new(SolidKind.Sphere, feature.GetPoint(), default, 0, colors[0], e));
                    break;
                case MeasureFeatureType.Circle:
                {
                    var (center, radius, normal) = feature.GetCircle();
                    solids.Add(new(SolidKind.Torus, center, normal, radius, colors[0], e));
                    if (colors.Length > 1) solids.Add(new(SolidKind.Sphere, center, default, 0, colors[^1], e));
                    break;
                }
                case MeasureFeatureType.Edge:
                {
                    var (from, to) = feature.GetEdge();
                    solids.Add(new(SolidKind.Cylinder, from, to, 0, colors[0], e));
                    if (colors.Length > 1 && feature.Pt3 is { } extra) solids.Add(new(SolidKind.Sphere, extra, default, 0, colors[^1], e));
                    break;
                }
                case MeasureFeatureType.Plane:
                    solids.Add(new(SolidKind.Plane, default, default, 0, colors[^1], e, volume, feature.GetPlane().Index));
                    break;
            }
        }

        if (curr is not null)
        {
            Vector3[] colors;
            if (first is not null && Is(curr, currVolume, first.Feature, first.Volume))
                colors = first.IsCenter ? [Neutral, HoveringColor()] : MeasureSelection.HasCenter(first.Feature) ? [HoveringColor(), Neutral] : [HoveringColor()];
            else if (second is not null && Is(curr, currVolume, second.Feature, second.Volume))
                colors = second.IsCenter ? [Neutral, HoveringColor()] : MeasureSelection.HasCenter(second.Feature) ? [HoveringColor(), Neutral] : [HoveringColor()];
            else
                colors = curr.Type switch
                {
                    MeasureFeatureType.Point => [HoverSelectionColor()],
                    MeasureFeatureType.Edge or MeasureFeatureType.Circle =>
                        first is { IsCenter: true } && Is(curr, currVolume, first.Source, first.Volume) ? [First, Neutral]
                        : second is { IsCenter: true } && Is(curr, currVolume, second.Source, second.Volume) ? [Second, Neutral]
                        : [HoveringColor(), HoveringColor()],
                    _ => [HoveringColor()],
                };
            Render(curr, currVolume, colors, true);
        }

        void Selected(MeasureItem item, int which, Vector3 color)
        {
            if (curr is not null && Is(curr, currVolume, item.Feature, item.Volume)) return;
            if (hoverSphere == which && (item.IsCenter || MeasureSelection.HasCenter(item.Feature))) Render(item.Source, item.Volume, [Neutral, color], true);
            else if (MeasureSelection.HasCenter(item.Feature)) Render(item.Feature, item.Volume, [color, Neutral], hoverSphere == which);
            else Render(item.Feature, item.Volume, [color], hoverSphere == which);
        }
        if (first is not null) Selected(first, 1, First);
        if (second is not null) Selected(second, 2, Second);

        if (pointOnFeature is { } point) solids.Add(new(SolidKind.Sphere, point, default, 0, HoverSelectionColor(), HoverEmission));
        return solids;
    }

    /// <summary>Floats per vertex of <see cref="Mesh"/>: position xyz, normal xyz, colour rgb (the viewport's scene layout).</summary>
    public const int Stride = 9;

    /// <summary>Triangles of the solids (world, <see cref="Stride"/> floats per vertex), one array per emission: the 0.25 ones
    /// first, then the 0.5 ones. <paramref name="invZoom"/> is world millimetres per pixel. <paramref name="planeTriangles"/> gives a
    /// plane's facets with their normals (null: not drawn).</summary>
    public static (float[] Normal, float[] Hovered) Mesh(IReadOnlyList<Solid> solids, double invZoom,
        Func<MeasureVolume, int, IReadOnlyList<(Vec3d A, Vec3d B, Vec3d C, Vec3d Normal)>?> planeTriangles)
    {
        var normal = new List<float>(); var hovered = new List<float>();
        foreach (var s in solids)
        {
            var target = s.Emission >= HoverEmission ? hovered : normal;
            void V(Vec3d p, Vec3d n)
            {
                target.Add((float)p.X); target.Add((float)p.Y); target.Add((float)p.Z);
                target.Add((float)n.X); target.Add((float)n.Y); target.Add((float)n.Z);
                target.Add(s.Color.X); target.Add(s.Color.Y); target.Add(s.Color.Z);
            }
            switch (s.Kind)
            {
                case SolidKind.Sphere: Sphere(s.A, SpherePixels * invZoom, V); break;
                case SolidKind.Cylinder: Cylinder(s.A, s.B, CylinderPixels * invZoom, V); break;
                case SolidKind.Torus: Torus(s.A, s.Radius, TorusPixels * invZoom, s.B, V); break;
                case SolidKind.Plane:
                    if (planeTriangles(s.Volume, s.Plane) is not { } triangles) break;
                    foreach (var (a, b, c, n) in triangles)
                    {   // each facet lifted along its normal
                        var off = PlaneOffset * n;
                        V(a + off, n); V(b + off, n); V(c + off, n);
                    }
                    break;
            }
        }
        return (normal.ToArray(), hovered.ToArray());
    }

    /// <summary>smooth_sphere(16, r): 16 sectors by 16 stacks, smooth normals.</summary>
    private static void Sphere(Vec3d c, double r, Action<Vec3d, Vec3d> v)
    {
        const int n = 16;
        Vec3d Dir(int stack, int sector)
        {
            var phi = Math.PI / 2 - Math.PI * stack / n; var theta = 2 * Math.PI * sector / n;
            return new(Math.Cos(phi) * Math.Cos(theta), Math.Cos(phi) * Math.Sin(theta), Math.Sin(phi));
        }
        for (var i = 0; i < n; i++)
            for (var j = 0; j < n; j++)
            {
                Vec3d a = Dir(i, j), b = Dir(i + 1, j), d = Dir(i + 1, j + 1), e = Dir(i, j + 1);
                if (i != 0) { v(c + r * a, a); v(c + r * b, b); v(c + r * e, e); }
                if (i != n - 1) { v(c + r * e, e); v(c + r * b, b); v(c + r * d, d); }
            }
    }

    /// <summary>smooth_cylinder(16, r, 1) scaled to the edge: 16 sides and both caps.</summary>
    private static void Cylinder(Vec3d from, Vec3d to, double r, Action<Vec3d, Vec3d> v)
    {
        var axis = to - from; var length = axis.Norm();
        if (length < 1e-12) return;
        var z = axis / length; var basis = MeasureCompute.OrthonormalBasis(z);
        const int n = 16;
        Vec3d Dir(int k) => Math.Cos(2 * Math.PI * k / n) * basis[0] + Math.Sin(2 * Math.PI * k / n) * basis[1];
        for (var k = 0; k < n; k++)
        {
            Vec3d a = Dir(k), b = Dir(k + 1);
            v(from + r * a, a); v(from + r * b, b); v(to + r * b, b);
            v(from + r * a, a); v(to + r * b, b); v(to + r * a, a);
            v(from, -z); v(from + r * b, -z); v(from + r * a, -z);
            v(to, z); v(to + r * a, z); v(to + r * b, z);
        }
    }

    /// <summary>init_torus_data(64, 16, centre, radius, thickness, axis).</summary>
    private static void Torus(Vec3d c, double radius, double thickness, Vec3d axis, Action<Vec3d, Vec3d> v)
    {
        var z = axis.Normalized(); var basis = MeasureCompute.OrthonormalBasis(z);
        const int primary = 64, secondary = 16;
        (Vec3d P, Vec3d N) At(int i, int j)
        {
            var a = 2 * Math.PI * i / primary; var b = 2 * Math.PI * j / secondary;
            var radial = Math.Cos(a) * basis[0] + Math.Sin(a) * basis[1];
            var n = Math.Cos(b) * radial + Math.Sin(b) * z;
            return (c + radius * radial + thickness * n, n);
        }
        for (var i = 0; i < primary; i++)
            for (var j = 0; j < secondary; j++)
            {
                var p0 = At(i, j); var p1 = At(i + 1, j); var p2 = At(i + 1, j + 1); var p3 = At(i, j + 1);
                v(p0.P, p0.N); v(p1.P, p1.N); v(p2.P, p2.N);
                v(p0.P, p0.N); v(p2.P, p2.N); v(p3.P, p3.N);
            }
    }
}
