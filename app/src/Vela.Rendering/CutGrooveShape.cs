using System.Numerics;

namespace Vela.Rendering;

/// <summary>The groove of the cut tool's Dovetail mode as drawn: depth and width in mm, the flap angle and the groove angle in
/// radians, and the radius of the object's box (Bambu m_radius), which sizes the plane.</summary>
public readonly record struct CutGrooveView(float Depth, float Width, float FlapsAngle, float Angle, float Radius);

/// <summary>
/// The Dovetail mode's cut plane as Bambu builds it (its_make_groove_plane, TriangleMesh.cpp 1418-1735): a plane 1.5 radius wide and
/// 2.25 radius long with the groove sunk into it, in the plane's own frame (X across the groove, Y along it, Z the normal; the
/// plane's top at +depth / 2, the groove's floor at -depth / 2). Bambu's model is a 0.02 mm thick shell; only its faces seen from
/// above are kept here, with the same vertices and triangles. <see cref="EdgeFrom"/> and <see cref="EdgeTo"/> are the first pair of Bambu's
/// groove vertices (the left lower edge): the validity rule tests the line through them (has_valid_groove,
/// GLGizmoAdvancedCut.cpp 2319-2362).
/// </summary>
public sealed record CutGrooveShape(CutGrooveView Groove, Vector3[] Vertices, int[] Triangles, Vector3 EdgeFrom, Vector3 EdgeTo)
{
    /// <summary>For a groove whose shape is valid (depth and width above zero, the flap angle not flat). Where the flanks cross
    /// below the floor's level (a wide flap angle on a narrow groove at groove angle 0) Bambu's formulas give a vertex at infinity;
    /// it is kept as computed, and <see cref="Drawable"/> tells which triangles can be drawn.</summary>
    public static CutGrooveShape Build(CutGrooveView groove)
    {
        var sideWidth = MathF.Abs(groove.FlapsAngle) < 1e-4f ? groove.Depth : groove.Depth / MathF.Sin(groove.FlapsAngle);
        var flapsWidth = 2f * sideWidth * MathF.Cos(groove.FlapsAngle);
        var halfUpper = 0.5f * groove.Width;
        var halfLower = 0.5f * (groove.Width + flapsWidth);
        var planeRadius = 1.5f * groove.Radius;
        var planeLength = 1.5f * planeRadius;
        var halfDepth = 0.5f * groove.Depth;
        float x = 0.5f * planeRadius, y = 0.5f * planeLength, zu = halfDepth, zl = -halfDepth;
        var proj = y * MathF.Tan(groove.Angle);
        float extUpper = halfUpper + proj, extLower = halfLower + proj;   // widening towards -Y
        float narUpper = halfUpper - proj, narLower = halfLower - proj;   // narrowing towards +Y
        var from = new Vector3(-extLower, -y, zl); var to = new Vector3(-narLower, y, zl);

        // the groove is open at both ends
        if (halfUpper > proj && halfLower > proj)
            return new(groove,
            [
                new(-x, -y, zu), new(-x, y, zu), new(-narUpper, y, zu), new(-extUpper, -y, zu),
                new(-extLower, -y, zl), new(-narLower, y, zl), new(narLower, y, zl), new(extLower, -y, zl),
                new(extUpper, -y, zu), new(narUpper, y, zu), new(x, y, zu), new(x, -y, zu),
            ],
            [5, 4, 7, 5, 7, 6, /* floor */ 3, 4, 5, 3, 5, 2, /* left flank */ 9, 6, 8, 8, 6, 7, /* right flank */ 1, 0, 2, 2, 0, 3, 9, 8, 10, 10, 8, 11],
            from, to);

        var crossUpperY = halfUpper / MathF.Tan(groove.Angle);
        // the groove closes before the far end, floor included
        if (halfUpper < proj && halfLower < proj)
        {
            var crossLowerY = halfLower / MathF.Tan(groove.Angle);
            return new(groove,
            [
                new(-x, -y, zu), new(-x, y, zu), new(x, y, zu), new(x, -y, zu), new(extUpper, -y, zu), new(0, crossUpperY, zu), new(-extUpper, -y, zu),
                new(-extLower, -y, zl), new(0, crossLowerY, zl), new(extLower, -y, zl),
            ],
            [8, 7, 9, /* floor */ 5, 8, 6, 6, 8, 7, /* left flank */ 4, 9, 8, 4, 8, 5, /* right flank */ 1, 0, 6, 1, 6, 5, 1, 5, 2, 2, 5, 4, 2, 4, 3],
            from, to);
        }

        // the groove closes at the top only: the floor still reaches the far end
        return new(groove,
        [
            new(-x, -y, zu), new(-x, y, zu), new(x, y, zu), new(x, -y, zu), new(extUpper, -y, zu), new(0, crossUpperY, zu), new(-extUpper, -y, zu),
            new(-extLower, -y, zl), new(-narLower, y, zl), new(narLower, y, zl), new(extLower, -y, zl),
        ],
        [8, 7, 10, 8, 10, 9, /* floor */ 5, 8, 7, 5, 7, 6, /* left flank */ 4, 10, 9, 4, 9, 5, /* right flank */ 1, 0, 6, 1, 6, 5, 1, 5, 2, 2, 5, 4, 2, 4, 3],
        from, to);
    }

    /// <summary>The nearest hit of a ray given in the plane's frame on the shape (distance along the direction), null on a miss.</summary>
    public float? Hit(Vector3 origin, Vector3 direction)
    {
        var best = float.PositiveInfinity;
        Span<float> t = stackalloc float[9];
        for (var i = 0; i + 2 < Triangles.Length; i += 3)
        {
            Vector3 a = Vertices[Triangles[i]], e1 = Vertices[Triangles[i + 1]] - a, e2 = Vertices[Triangles[i + 2]] - a;
            t[0] = a.X; t[1] = a.Y; t[2] = a.Z; t[3] = e1.X; t[4] = e1.Y; t[5] = e1.Z; t[6] = e2.X; t[7] = e2.Y; t[8] = e2.Z;
            var hit = MeshPicker.Intersect(origin, direction, t);
            if (hit < best) best = hit;
        }
        return float.IsFinite(best) ? best : null;
    }

    /// <summary>Whether the three vertices of triangle <paramref name="triangle"/> of <see cref="Triangles"/> are all finite.</summary>
    public bool Drawable(int triangle)
    {
        for (var i = 3 * triangle; i < 3 * triangle + 3; i++)
        {
            var v = Vertices[Triangles[i]];
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) return false;
        }
        return true;
    }
}
