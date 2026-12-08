using System.Numerics;
using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>Matrices of the decal preview, binary64, row-major 4x4 for column vectors (<see cref="ModelTransforms"/>);
/// <see cref="ToRender"/> gives the System.Numerics form the viewport uploads. The grey stand-in follows Orca's emboss drag.</summary>
public static class DecalProxyMath
{
    public const uint ProxyGrey = 0xA0A4A8;

    /// <summary>Card frame F(P): card (U, V, W) → object C + r·U + Up·V + Dir·W, r = Up × Dir (the same
    /// axes as <see cref="DecalPlacementMath.CardPoint"/>).</summary>
    public static double[] CardFrame(DecalProjectionPlacement p)
    {
        var r = DecalPlacementMath.Right(p); var u = p.Up.Normalized(); var d = p.Dir.Normalized(); var c = p.Centre;
        return [r.X, u.X, d.X, c.X, r.Y, u.Y, d.Y, c.Y, r.Z, u.Z, d.Z, c.Z, 0, 0, 0, 1];
    }

    /// <summary>The text size change in card coordinates about the graphic origin (card point off):
    /// K = T(off)·diag(k, k, 1)·T(−off). Height along Dir is unchanged, as a regenerated decal.</summary>
    public static double[] SizeScale(DecalProjectionPlacement p, double k) =>
        [k, 0, 0, p.OffX * (1 - k), 0, k, 0, p.OffY * (1 - k), 0, 0, 1, 0, 0, 0, 0, 1];

    /// <summary>The stand-in in object coordinates: S_O = F(P₁)·K·F(P₀)⁻¹ (k = s₁ / s₀, K about P₀'s graphic origin).</summary>
    public static double[] ObjectProxy(DecalProjectionPlacement p0, DecalProjectionPlacement p1, double k) =>
        ModelTransforms.Multiply(ModelTransforms.Multiply(CardFrame(p1), SizeScale(p0, k)), ModelTransforms.Invert(CardFrame(p0)));

    /// <summary>The stand-in of one instance in world coordinates (the scene buffer is in world): S_i = M_i·S_O·M_i⁻¹.</summary>
    public static double[] InstanceProxy(IReadOnlyList<double> instance, IReadOnlyList<double> objectProxy) =>
        ModelTransforms.Multiply(ModelTransforms.Multiply(instance, objectProxy), ModelTransforms.Invert(instance));

    /// <summary>World → card coordinates of one instance: W_i = F(P₁)⁻¹·M_i⁻¹.</summary>
    public static double[] WorldToCard(DecalProjectionPlacement p, IReadOnlyList<double> instance) =>
        ModelTransforms.Multiply(ModelTransforms.Invert(CardFrame(p)), ModelTransforms.Invert(instance));

    public static double[] NormalMatrix(IReadOnlyList<double> m)
    {
        var inv = ModelTransforms.Invert([m[0], m[1], m[2], 0, m[4], m[5], m[6], 0, m[8], m[9], m[10], 0, 0, 0, 0, 1]);
        return [inv[0], inv[4], inv[8], 0, inv[1], inv[5], inv[9], 0, inv[2], inv[6], inv[10], 0, 0, 0, 0, 1];
    }

    public static DecalVector Point(IReadOnlyList<double> m, DecalVector p) =>
        new(m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3], m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7], m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11]);
    public static DecalVector Linear(IReadOnlyList<double> m, DecalVector v) =>
        new(m[0] * v.X + m[1] * v.Y + m[2] * v.Z, m[4] * v.X + m[5] * v.Y + m[6] * v.Z, m[8] * v.X + m[9] * v.Y + m[10] * v.Z);

    /// <summary>The card plane point (U, V) a card-space surface point p projects to, as the fragment shader does:
    /// parallel (U, V) = (p.x, p.y), facing when n.z &gt; 0; perspective with the eye E = (0, 0, e):
    /// (U, V) = E + (p − E)·E.z / (E.z − p.z), facing when n·(E − p) &gt; 0. Null when not facing or behind the eye.</summary>
    public static (double U, double V)? ProjectToCard(DecalVector p, DecalVector n, bool perspective, double eyeDistance)
    {
        if (!perspective || eyeDistance <= 0) return n.Z > 0 ? (p.X, p.Y) : null;
        var e = new DecalVector(0, 0, eyeDistance);
        var depth = e.Z - p.Z;
        if (!(depth > 0) || n.Dot(e - p) <= 0) return null;
        var t = e.Z / depth;
        return (e.X + (p.X - e.X) * t, e.Y + (p.Y - e.Y) * t);
    }

    /// <summary>Graphic coordinates of a card plane point: g = L⁻¹·((U, V) − off).</summary>
    public static (double X, double Y) GraphicFromCard(DecalProjectionPlacement p, double u, double v)
    {
        var det = p.L00 * p.L11 - p.L01 * p.L10;
        double du = u - p.OffX, dv = v - p.OffY;
        return ((p.L11 * du - p.L01 * dv) / det, (-p.L10 * du + p.L00 * dv) / det);
    }

    public static (double A, double B, double C, double D) InverseLinear(DecalProjectionPlacement p)
    {
        var det = p.L00 * p.L11 - p.L01 * p.L10;
        return (p.L11 / det, -p.L01 / det, -p.L10 / det, p.L00 / det);
    }

    /// <summary>Texture coordinates of a graphic point in a mask covering [x0, x1] × [y0, y1] (mm): s left to right, t top
    /// (y1, first uploaded row) to bottom.</summary>
    public static (double S, double T) MaskCoordinates(double x0, double y0, double x1, double y1, double gx, double gy) =>
        ((gx - x0) / (x1 - x0), (y1 - gy) / (y1 - y0));

    /// <summary>Texel size of the mask: t = max(ε, D / limit), D the graphic's longer side, ε the edge precision.</summary>
    public static double MaskTexel(double edge, double longSide, int limit = 2048) =>
        Math.Max(edge > 0 && double.IsFinite(edge) ? edge : 0.05, longSide / limit);

    /// <summary>Two placements equal within the precision the preview can show (1e-9 mm / 1e-12).</summary>
    public static bool SamePlacement(DecalProjectionPlacement a, DecalProjectionPlacement b)
    {
        static bool Near(double x, double y) => Math.Abs(x - y) <= 1e-9;
        static bool NearV(DecalVector x, DecalVector y) => Near(x.X, y.X) && Near(x.Y, y.Y) && Near(x.Z, y.Z);
        return NearV(a.Centre, b.Centre) && NearV(a.Dir.Normalized(), b.Dir.Normalized()) && NearV(a.Up.Normalized(), b.Up.Normalized()) && a.Perspective == b.Perspective
            && Near(a.EyeDistance, b.EyeDistance) && Near(a.L00, b.L00) && Near(a.L01, b.L01) && Near(a.L10, b.L10) && Near(a.L11, b.L11) && Near(a.OffX, b.OffX) && Near(a.OffY, b.OffY);
    }

    /// <summary>The System.Numerics (row vector) form of a column-vector matrix: what the scene shader takes as mat4.</summary>
    public static Matrix4x4 ToRender(IReadOnlyList<double> m) => new(
        (float)m[0], (float)m[4], (float)m[8], (float)m[12],
        (float)m[1], (float)m[5], (float)m[9], (float)m[13],
        (float)m[2], (float)m[6], (float)m[10], (float)m[14],
        (float)m[3], (float)m[7], (float)m[11], (float)m[15]);
}
