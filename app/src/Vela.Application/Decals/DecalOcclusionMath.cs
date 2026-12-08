using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>One instance's occlusion depth map view, card coordinates (U, V, W; W toward the eye):
/// <see cref="CardToClip"/> (row-major 4x4 for column vectors) maps a card point into the depth map's clip space; the
/// fragment compares its own distance from the card's viewpoint with the first surface's distance read back from the map.
/// Parallel: an orthographic view down −W over the window; distance s = WNear − W, stored linearly (stored · span).
/// Perspective: a perspective view from the eye E = (0, 0, e) over the same window on the card plane; distance d = e − W,
/// stored as GL depth with near/far (n, f): d = B / (z − A), z = 2·stored − 1, A = (f + n)/(f − n), B = −2fn/(f − n).
/// <see cref="X"/>/<see cref="Y"/>: (WNear, span) or (A, B); <see cref="Tolerance"/> in mm.</summary>
public sealed record DecalOcclusionView(bool Perspective, double EyeDistance, double[] CardToClip, double X, double Y, double Tolerance, double TexelMm);

public static class DecalOcclusionMath
{
    /// <summary>Margin of the window around the mask (1 mm) and of the depth range (mm).</summary>
    public const double Margin = 1;
    /// <summary>The smallest depth tolerance (max(2 depth map texels in mm, 0.05 mm)).</summary>
    public const double MinTolerance = 0.05;

    /// <summary>The card plane window (centre, half sizes) the mask box <paramref name="box"/> (graphic x0, y0, x1, y1) covers
    /// under q = L·g + off, plus <see cref="Margin"/>.</summary>
    public static (double Uc, double Vc, double Hu, double Hv) Window(DecalProjectionPlacement p, (double X0, double Y0, double X1, double Y1) box)
    {
        double u0 = double.PositiveInfinity, v0 = double.PositiveInfinity, u1 = double.NegativeInfinity, v1 = double.NegativeInfinity;
        foreach (var (gx, gy) in new[] { (box.X0, box.Y0), (box.X1, box.Y0), (box.X0, box.Y1), (box.X1, box.Y1) })
        {
            var u = p.L00 * gx + p.L01 * gy + p.OffX; var v = p.L10 * gx + p.L11 * gy + p.OffY;
            u0 = Math.Min(u0, u); u1 = Math.Max(u1, u); v0 = Math.Min(v0, v); v1 = Math.Max(v1, v);
        }
        return ((u0 + u1) / 2, (v0 + v1) / 2, (u1 - u0) / 2 + Margin, (v1 - v0) / 2 + Margin);
    }

    /// <summary>The view for one instance: <paramref name="wMin"/>/<paramref name="wMax"/> the host's W extent in card
    /// coordinates (bounding box corners), <paramref name="side"/> the depth map's texels a side. Null when the host lies
    /// wholly behind the eye (perspective) or the window is degenerate.</summary>
    public static DecalOcclusionView? View(bool perspective, double eye, (double Uc, double Vc, double Hu, double Hv) w, double wMin, double wMax, int side)
    {
        if (!(w.Hu > 0) || !(w.Hv > 0) || !double.IsFinite(wMin) || !double.IsFinite(wMax) || side <= 0) return null;
        var texel = 2 * Math.Max(w.Hu, w.Hv) / side;
        var tolerance = Math.Max(2 * texel, MinTolerance);
        if (!perspective || !(eye > 0))
        {
            double near = wMax + Margin, span = near - (wMin - Margin);
            double[] m =
            [
                1 / w.Hu, 0, 0, -w.Uc / w.Hu,
                0, 1 / w.Hv, 0, -w.Vc / w.Hv,
                0, 0, -2 / span, 2 * near / span - 1,
                0, 0, 0, 1,
            ];
            return new(false, 0, m, near, span, tolerance, texel);
        }
        var far = eye - wMin + Margin;
        if (!(far > 0)) return null;
        var n = Math.Max(Math.Max(eye - wMax - Margin, far * 1e-4), 0.05);
        if (!(far > n)) far = n * 2;
        double a = (far + n) / (far - n), b = -2 * far * n / (far - n);
        double[] pm =
        [
            1 / w.Hu, 0, w.Uc / (eye * w.Hu), -w.Uc / w.Hu,
            0, 1 / w.Hv, w.Vc / (eye * w.Hv), -w.Vc / w.Hv,
            0, 0, -a / eye, (a * eye + b) / eye,
            0, 0, -1 / eye, 1,
        ];
        return new(true, eye, pm, a, b, tolerance, texel);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeshData, double[]> LocalMemo = new();
    private static int localPasses;
    internal static int LocalBoundsPasses => Volatile.Read(ref localPasses);

    /// <summary>The local bounding box (min x, y, z, max x, y, z) of a mesh's vertices: one pass per mesh data object
    /// (instances of a part share it), cached by reference.</summary>
    public static double[] LocalBounds(MeshData mesh) => LocalMemo.GetValue(mesh, m =>
    {
        Interlocked.Increment(ref localPasses);
        double[] b = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
        var v = m.Vertices.AsSpan();
        for (var k = 0; k + 2 < v.Length; k += 3)
        {
            b[0] = Math.Min(b[0], v[k]); b[1] = Math.Min(b[1], v[k + 1]); b[2] = Math.Min(b[2], v[k + 2]);
            b[3] = Math.Max(b[3], v[k]); b[4] = Math.Max(b[4], v[k + 1]); b[5] = Math.Max(b[5], v[k + 2]);
        }
        return b;
    });

    /// <summary>A world box of a scene mesh containing all its vertices: the eight corners of its local box through its
    /// transform (no vertex pass beyond <see cref="LocalBounds"/>). Looser than the vertices' own box when the transform
    /// rotates; only the depth range of the occlusion map uses it (the window comes from the mask).</summary>
    public static double[] WorldBounds(RenderMesh mesh)
    {
        var l = LocalBounds(mesh.Mesh); var t = mesh.Transform;
        double[] b = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
        if (!(l[3] >= l[0])) return b;
        for (var c = 0; c < 8; c++)
        {
            double px = (c & 1) == 0 ? l[0] : l[3], py = (c & 2) == 0 ? l[1] : l[4], pz = (c & 4) == 0 ? l[2] : l[5];
            double x = t[0] * px + t[1] * py + t[2] * pz + t[3], y = t[4] * px + t[5] * py + t[6] * pz + t[7], z = t[8] * px + t[9] * py + t[10] * pz + t[11];
            b[0] = Math.Min(b[0], x); b[1] = Math.Min(b[1], y); b[2] = Math.Min(b[2], z); b[3] = Math.Max(b[3], x); b[4] = Math.Max(b[4], y); b[5] = Math.Max(b[5], z);
        }
        return b;
    }

    /// <summary>The W extent (card coordinates) of world boxes through <paramref name="worldToCard"/> (row-major, column
    /// vectors), over their eight corners.</summary>
    public static (double Min, double Max) WExtent(IReadOnlyList<double> worldToCard, IEnumerable<double[]> boxes)
    {
        double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
        foreach (var b in boxes)
        {
            if (!(b[3] >= b[0])) continue;
            for (var c = 0; c < 8; c++)
            {
                double x = (c & 1) == 0 ? b[0] : b[3], y = (c & 2) == 0 ? b[1] : b[4], z = (c & 4) == 0 ? b[2] : b[5];
                var w = worldToCard[8] * x + worldToCard[9] * y + worldToCard[10] * z + worldToCard[11];
                lo = Math.Min(lo, w); hi = Math.Max(hi, w);
            }
        }
        return (lo, hi);
    }

    public static (double S, double T, double Depth) Project(DecalOcclusionView view, DecalVector p)
    {
        var m = view.CardToClip;
        double x = m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3], y = m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7];
        double z = m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11], w = m[12] * p.X + m[13] * p.Y + m[14] * p.Z + m[15];
        return (0.5 * x / w + 0.5, 0.5 * y / w + 0.5, 0.5 * z / w + 0.5);
    }

    public static double Distance(DecalOcclusionView view, double stored) =>
        view.Perspective ? view.Y / (2 * stored - 1 - view.X) : stored * view.Y;

    /// <summary>The fragment shader's test: card point p is on the first surface when its distance is at most the stored
    /// first surface's plus the tolerance; outside the map it is not occluded.</summary>
    public static bool FirstSurface(DecalOcclusionView view, DecalVector p, double stored)
    {
        var (s, t, _) = Project(view, p);
        if (s < 0 || t < 0 || s > 1 || t > 1) return true;
        var own = view.Perspective ? view.EyeDistance - p.Z : view.X - p.Z;
        return own <= Distance(view, stored) + view.Tolerance;
    }
}
