using Vela.Contracts;
namespace Vela.Application.Decals;

public readonly record struct DecalSurfaceHit(DecalVector Point, DecalVector Normal);
public delegate DecalSurfaceHit? DecalRayCast(DecalVector origin, DecalVector direction);

/// <summary>The working instance's matrix M (scene summary, row-major 4x4, column vectors) and its inverse.
/// All object ↔ world conversions of the tool go through it.</summary>
public sealed class DecalInstanceFrame
{
    private readonly double[] m, inv;
    public DecalInstanceFrame(IReadOnlyList<double> matrix) { m = matrix.ToArray(); inv = ModelTransforms.Invert(m); }
    public IReadOnlyList<double> Matrix => m;
    private static DecalVector Point(double[] a, DecalVector p) => new(a[0] * p.X + a[1] * p.Y + a[2] * p.Z + a[3], a[4] * p.X + a[5] * p.Y + a[6] * p.Z + a[7], a[8] * p.X + a[9] * p.Y + a[10] * p.Z + a[11]);
    private static DecalVector Linear(double[] a, DecalVector v) => new(a[0] * v.X + a[1] * v.Y + a[2] * v.Z, a[4] * v.X + a[5] * v.Y + a[6] * v.Z, a[8] * v.X + a[9] * v.Y + a[10] * v.Z);
    public DecalVector PointToObject(DecalVector world) => Point(inv, world);
    public DecalVector PointToWorld(DecalVector obj) => Point(m, obj);
    /// <summary>v_O = A⁻¹·v_W (a line direction, not a normal), normalised.</summary>
    public DecalVector DirectionToObject(DecalVector world) => Linear(inv, world).Normalized();
    public DecalVector DirectionToWorld(DecalVector obj) => Linear(m, obj);
    /// <summary>A world normal in object coordinates: Aᵀ·n_W, normalised (normals map by the inverse transpose).</summary>
    public DecalVector NormalToObject(DecalVector world) =>
        new DecalVector(m[0] * world.X + m[4] * world.Y + m[8] * world.Z, m[1] * world.X + m[5] * world.Y + m[9] * world.Z, m[2] * world.X + m[6] * world.Y + m[10] * world.Z).Normalized();
    public double[] Linear3x3() => [m[0], m[1], m[2], m[4], m[5], m[6], m[8], m[9], m[10]];
    /// <summary>The object-space form A⁻¹·R·A of a world linear map R (3x3 row-major).</summary>
    public DecalVector RotateInObject(double[] r, DecalVector v)
    {
        var w = Linear(m, v);
        var rw = new DecalVector(r[0] * w.X + r[1] * w.Y + r[2] * w.Z, r[3] * w.X + r[4] * w.Y + r[5] * w.Z, r[6] * w.X + r[7] * w.Y + r[8] * w.Z);
        return Linear(inv, rw);
    }
}

/// <summary>Placement maths of the text and shapes tool. Pure: the caller supplies the working
/// instance, the camera vectors (world) and a filtered ray cast.</summary>
public static class DecalPlacementMath
{
    /// <summary>Minimum length of Up's component orthogonal to Dir, well above the engine's 1e-9 refusal.</summary>
    public const double MinUp = 0.1;
    /// <summary>Normals averaged by the smoothing must agree with the picked one this much.</summary>
    public const double SmoothAgreement = 0.5;
    public const int OutlineSamplesPerEdge = 16;

    /// <summary>Working instance when nothing was clicked yet: the selected instance, else the first instance on the
    /// active plate, else the first instance.</summary>
    public static int WorkingInstance(int? selected, IEnumerable<int> onActivePlate, int count)
    {
        if (selected is { } s && s >= 0 && s < count) return s;
        foreach (var i in onActivePlate) if (i >= 0 && i < count) return i;
        return 0;
    }

    /// <summary>The unit component of <paramref name="candidate"/> orthogonal to <paramref name="dir"/> when it is at least
    /// <see cref="MinUp"/> long (candidate normalised first), else null.</summary>
    public static DecalVector? Orthogonal(DecalVector candidate, DecalVector dir)
    {
        var c = candidate.Normalized(); var d = dir.Normalized();
        if (!c.IsFinite || c.Length < 0.5) return null;
        var o = c - d * c.Dot(d);
        return o.Length >= MinUp ? o.Normalized() : null;
    }

    /// <summary>First placement: camera up, world +Y (both through A⁻¹), then object +X, +Y, +Z.</summary>
    public static DecalVector FirstUp(DecalVector dir, DecalInstanceFrame frame, DecalVector cameraUpWorld)
    {
        DecalVector[] candidates = [frame.DirectionToObject(cameraUpWorld), frame.DirectionToObject(new(0, 1, 0)), new(1, 0, 0), new(0, 1, 0), new(0, 0, 1)];
        foreach (var c in candidates) if (Orthogonal(c, dir) is { } up) return up;
        throw new InvalidOperationException("No up direction for a degenerate projection direction.");
    }

    /// <summary>Dir changed: the previous Up re-orthogonalised to the new Dir, or the first-placement order when too short.</summary>
    public static DecalVector FollowUp(DecalVector previousUp, DecalVector dir, DecalInstanceFrame frame, DecalVector cameraUpWorld) =>
        Orthogonal(previousUp, dir) ?? FirstUp(dir, frame, cameraUpWorld);

    public static DecalProjectionPlacement Regularise(DecalProjectionPlacement p, DecalInstanceFrame frame, DecalVector cameraUpWorld)
    {
        var dir = p.Dir.Normalized();
        return p with { Dir = dir, Up = FollowUp(p.Up, dir, frame, cameraUpWorld) };
    }

    /// <summary>Card axis r = Up × Dir (engine DecalProjection.ObjectToSvg).</summary>
    public static DecalVector Right(DecalProjectionPlacement p) => p.Up.Normalized().Cross(p.Dir.Normalized()).Normalized();

    /// <summary>Card plane point of a graphic point g (mm, graphic bbox centre origin): Q = C + r·U + Up·V, (U, V) = L·g + off.</summary>
    public static DecalVector CardPoint(DecalProjectionPlacement p, double gx, double gy)
    {
        var u = p.L00 * gx + p.L01 * gy + p.OffX; var v = p.L10 * gx + p.L11 * gy + p.OffY;
        return p.Centre + Right(p) * u + p.Up.Normalized() * v;
    }

    public static IEnumerable<(double X, double Y)> NinePoints(double[] bounds)
    {
        double x0 = bounds[0], y0 = bounds[1], x1 = bounds[2], y1 = bounds[3], xm = (x0 + x1) / 2, ym = (y0 + y1) / 2;
        return [(x0, y0), (x1, y0), (x1, y1), (x0, y1), (xm, y0), (x1, ym), (xm, y1), (x0, ym), (xm, ym)];
    }

    /// <summary>Smoothed surface normal (world) at a pick: rays along −n₀ through the card's nine points laid out in
    /// the plane perpendicular to n₀ (card orientation from <paramref name="upWorld"/>); the mean of the hit normals with
    /// n·n₀ ≥ 0.5, else n₀. Without bounds (before the first placement) only n₀.</summary>
    public static DecalVector SmoothNormal(DecalSurfaceHit pick, double[]? bounds, DecalVector upWorld, DecalRayCast cast)
    {
        var n0 = pick.Normal.Normalized();
        if (bounds is not { Length: 4 }) return n0;
        var up = Orthogonal(upWorld, n0) ?? Orthogonal(new(0, 0, 1), n0) ?? Orthogonal(new(1, 0, 0), n0)!.Value;
        var right = up.Cross(n0).Normalized();
        var lift = Math.Sqrt(Math.Pow(bounds[2] - bounds[0], 2) + Math.Pow(bounds[3] - bounds[1], 2)) + 1;
        var sum = new DecalVector(0, 0, 0); var count = 0;
        foreach (var (x, y) in NinePoints(bounds))
        {
            var point = pick.Point + right * x + up * y;
            if (cast(point + n0 * lift, -n0) is { } hit && hit.Normal.Normalized().Dot(n0) >= SmoothAgreement) { sum += hit.Normal.Normalized(); count++; }
        }
        return count == 0 || sum.Length < 1e-9 ? n0 : sum.Normalized();
    }

    /// <summary>A click (or a move) on the surface: centre and Dir in object coordinates. Dir follows the smoothed normal;
    /// in perspective the eye (object coordinates) stays fixed and Dir points from the new centre to it.</summary>
    public static DecalProjectionPlacement Place(DecalProjectionPlacement? previous, DecalSurfaceHit pick, DecalVector smoothedNormalWorld,
        DecalInstanceFrame frame, DecalVector cameraUpWorld)
    {
        var centre = frame.PointToObject(pick.Point);
        if (previous is { Perspective: true } persp)
        {
            var eye = persp.Centre + persp.Dir.Normalized() * persp.EyeDistance;
            var toEye = eye - centre;
            if (toEye.Length > 1e-6)
            {
                var d = toEye.Normalized();
                return persp with { Centre = centre, Dir = d, EyeDistance = toEye.Length, Up = FollowUp(persp.Up, d, frame, cameraUpWorld) };
            }
        }
        var dir = frame.DirectionToObject(smoothedNormalWorld);
        var up = previous is null ? FirstUp(dir, frame, cameraUpWorld) : FollowUp(previous.Up, dir, frame, cameraUpWorld);
        if (previous is not null) return previous with { Centre = centre, Dir = dir, Up = up, Perspective = false, EyeDistance = 0 };
        var (l00, l01, l10, l11) = WorldUnitScale(new(centre, dir, up), frame);
        return new(centre, dir, up, L00: l00, L01: l01, L10: l10, L11: l11);
    }

    /// <summary>The card map L that makes graphic millimetres world millimetres on the working instance (as Orca's first placement),
    /// so the text size is the printed size however the object is scaled. With a uniform scale, or a non-uniform one along the
    /// card's axes, it is diag(1/|A·r|, 1/|A·Up|); otherwise an off-diagonal term keeps the letters unsheared. First placement only.</summary>
    public static (double L00, double L01, double L10, double L11) WorldUnitScale(DecalProjectionPlacement p, DecalInstanceFrame frame)
    {
        var ar = frame.DirectionToWorld(Right(p)); var au = frame.DirectionToWorld(p.Up.Normalized());
        var lu = au.Length;
        if (!(lu > 1e-12) || !double.IsFinite(lu)) return (1, 0, 0, 1);
        var e2 = au * (1 / lu);
        var c = ar.Dot(e2);
        var n = (ar - e2 * c).Length;
        if (!(n > 1e-12) || !double.IsFinite(n)) return (1, 0, 0, 1);
        return (1 / n, 0, -c / (n * lu), 1 / lu);
    }

    /// <summary>"Perspective projection" switched on: the eye at the camera eye (E_O = M⁻¹·E_W), Dir = (E_O − C_O) normalised,
    /// eyeDistance = |E_O − C_O|. Switched off: parallel along the current Dir.</summary>
    public static DecalProjectionPlacement SetPerspective(DecalProjectionPlacement p, bool on, DecalVector cameraEyeWorld, DecalInstanceFrame frame, DecalVector cameraUpWorld)
    {
        if (!on) return p with { Perspective = false, EyeDistance = 0 };
        var toEye = frame.PointToObject(cameraEyeWorld) - p.Centre;
        if (!(toEye.Length > 1e-6)) return p;
        var dir = toEye.Normalized();
        return p with { Perspective = true, EyeDistance = toEye.Length, Dir = dir, Up = FollowUp(p.Up, dir, frame, cameraUpWorld) };
    }

    /// <summary>"Project from the current view" (one-off): parallel → Dir = A⁻¹·Backward; perspective → towards the camera eye.</summary>
    public static DecalProjectionPlacement FromView(DecalProjectionPlacement p, bool cameraPerspective, DecalVector cameraBackwardWorld, DecalVector cameraEyeWorld,
        DecalInstanceFrame frame, DecalVector cameraUpWorld)
    {
        if (p.Perspective && cameraPerspective) return SetPerspective(p, true, cameraEyeWorld, frame, cameraUpWorld);
        var dir = frame.DirectionToObject(cameraBackwardWorld);
        return p with { Dir = dir, Up = FollowUp(p.Up, dir, frame, cameraUpWorld) };
    }

    /// <summary>Rotation handle placement: pivot M·C and the basis (A·r, A·Up, A·Dir) orthonormalised in the order
    /// Dir, Up, r. Rows: X = r, Y = Up, Z = Dir.</summary>
    public static (DecalVector Pivot, DecalVector X, DecalVector Y, DecalVector Z) Handle(DecalProjectionPlacement p, DecalInstanceFrame frame)
    {
        var d = frame.DirectionToWorld(p.Dir).Normalized();
        var u = frame.DirectionToWorld(p.Up);
        u = (u - d * u.Dot(d)).Normalized();
        var r = u.Cross(d).Normalized();
        return (frame.PointToWorld(p.Centre), r, u, d);
    }

    /// <summary>A released world rotation R (3x3 row-major linear part of the delta) applied as A⁻¹·R·A to Dir and Up, then
    /// regularised (Dir unit, Up orthogonal, candidates when too short).</summary>
    public static DecalProjectionPlacement Rotate(DecalProjectionPlacement p, double[] r, DecalInstanceFrame frame, DecalVector cameraUpWorld)
    {
        var dir = frame.RotateInObject(r, p.Dir).Normalized();
        var up = frame.RotateInObject(r, p.Up);
        return p with { Dir = dir, Up = FollowUp(up, dir, frame, cameraUpWorld) };
    }

    public static double UniformScale(double[] world4x4)
    {
        var m = world4x4;
        var det = m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8]) + m[2] * (m[4] * m[9] - m[5] * m[8]);
        return Math.Cbrt(Math.Abs(det));
    }

    /// <summary>Text size after a scale handle release: size·k clamped to 1–500.</summary>
    public static double ScaledSize(double size, double k) => Math.Clamp(Math.Round(size * k, 3), DecalProtocol.MinSize, DecalProtocol.MaxSize);

    /// <summary>The outline rays of the preview: the graphic bounding box's four edges, 16 points each; each ray in
    /// object coordinates (parallel: from Q + Dir·D along −Dir; perspective: from the eye through Q), then to world with the
    /// working instance (origin by M, direction by A).</summary>
    public static IReadOnlyList<(DecalVector Origin, DecalVector Direction)> OutlineRays(DecalProjectionPlacement p, double[] bounds, double objectDiagonal, DecalInstanceFrame frame)
    {
        var rays = new List<(DecalVector, DecalVector)>(4 * OutlineSamplesPerEdge);
        double x0 = bounds[0], y0 = bounds[1], x1 = bounds[2], y1 = bounds[3];
        (double, double)[] corners = [(x0, y0), (x1, y0), (x1, y1), (x0, y1)];
        var dir = p.Dir.Normalized();
        var eye = p.Centre + dir * p.EyeDistance;
        for (var e = 0; e < 4; e++)
        {
            var (ax, ay) = corners[e]; var (bx, by) = corners[(e + 1) % 4];
            for (var k = 0; k < OutlineSamplesPerEdge; k++)
            {
                var t = (double)k / OutlineSamplesPerEdge;
                var q = CardPoint(p, ax + (bx - ax) * t, ay + (by - ay) * t);
                DecalVector origin, direction;
                if (p.Perspective && p.EyeDistance > 0) { origin = eye; direction = (q - eye).Normalized(); }
                else { origin = q + dir * Math.Max(objectDiagonal, 1); direction = -dir; }
                rays.Add((frame.PointToWorld(origin), frame.DirectionToWorld(direction).Normalized()));
            }
        }
        return rays;
    }

    public static IReadOnlyList<DecalVector> OutlineSegments(IReadOnlyList<(DecalVector Origin, DecalVector Direction)> rays, DecalRayCast cast)
    {
        var hits = rays.Select(r => cast(r.Origin, r.Direction)?.Point).ToArray();
        var segments = new List<DecalVector>();
        for (var i = 0; i < hits.Length; i++)
            if (hits[i] is { } a && hits[(i + 1) % hits.Length] is { } b) { segments.Add(a); segments.Add(b); }
        return segments;
    }

    public static IReadOnlyList<DecalVector> Cross(DecalVector centre, DecalVector dir, DecalVector upWorld, double size)
    {
        var n = dir.Normalized();
        var up = Orthogonal(upWorld, n) ?? Orthogonal(new(1, 0, 0), n) ?? Orthogonal(new(0, 1, 0), n)!.Value;
        var right = up.Cross(n).Normalized();
        return [centre - right * size, centre + right * size, centre - up * size, centre + up * size, centre, centre + n * (size * 2)];
    }
}
