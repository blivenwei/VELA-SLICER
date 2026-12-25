namespace Vela.Application;

/// <summary>The cut tool's plane: a centre and a rotation R (row-major 3 x 3, the normal is R·Z), reset to the object's solid box
/// centre. Moving it keeps it across the object or lets it only come back toward the box centre (the solid points must reach past
/// ±0.5 mm in plane coordinates); rotations are free. The height is the centre's world Z, editable only while the plane is horizontal.</summary>
public sealed class CutPlaneState
{
    private const double Limit = 0.5;
    private const double Epsilon = 1e-4;
    private readonly double[] points;       // world xyz of the object's solid parts (Bambu: their convex hulls)
    private double[] rotation = Identity3();

    public CutPlaneState(IReadOnlyList<double> points)
    {
        if (points.Count < 3 || points.Count % 3 != 0 || points.Any(x => !double.IsFinite(x))) throw new ArgumentException("Cut needs finite object points.", nameof(points));
        this.points = [.. points];
        double[] min = [double.MaxValue, double.MaxValue, double.MaxValue], max = [double.MinValue, double.MinValue, double.MinValue];
        for (var i = 0; i < this.points.Length; i += 3)
            for (var k = 0; k < 3; k++) { min[k] = Math.Min(min[k], this.points[i + k]); max[k] = Math.Max(max[k], this.points[i + k]); }
        BoxMin = (min[0], min[1], min[2]); BoxMax = (max[0], max[1], max[2]);
        BoxCenter = ((min[0] + max[0]) / 2, (min[1] + max[1]) / 2, (min[2] + max[2]) / 2);
        Radius = 0.5 * Math.Sqrt(Sq(max[0] - min[0]) + Sq(max[1] - min[1]) + Sq(max[2] - min[2]));
        Center = BoxCenter;
    }

    public (double X, double Y, double Z) BoxMin { get; }
    public (double X, double Y, double Z) BoxMax { get; }
    public (double X, double Y, double Z) BoxCenter { get; }
    public double Radius { get; }
    public (double X, double Y, double Z) Center { get; private set; }

    public double[] Rotation { get => [.. rotation]; set => rotation = Orthonormal(value); }

    public (double X, double Y, double Z) Normal => (rotation[2], rotation[5], rotation[8]);
    public (double X, double Y, double Z) AxisX => (rotation[0], rotation[3], rotation[6]);
    public (double X, double Y, double Z) AxisY => (rotation[1], rotation[4], rotation[7]);

    public bool IsHorizontal => Math.Abs(rotation[2]) <= Epsilon && Math.Abs(rotation[5]) <= Epsilon;

    /// <summary>The solid points' extent along the normal from the centre (the transformed box's min / max z).</summary>
    public (double Min, double Max) Span
    {
        get
        {
            var (nx, ny, nz) = Normal; var (cx, cy, cz) = Center;
            double min = double.MaxValue, max = double.MinValue;
            for (var i = 0; i < points.Length; i += 3)
            {
                var z = (points[i] - cx) * nx + (points[i + 1] - cy) * ny + (points[i + 2] - cz) * nz;
                min = Math.Min(min, z); max = Math.Max(max, z);
            }
            return (min, max);
        }
    }

    /// <summary>The plane goes through the object (the engine's test: points on both sides past 1e-6 mm).</summary>
    public bool CrossesObject { get { var (min, max) = Span; return min < -1e-6 && max > 1e-6; } }

    public (double Upper, double Lower) Heights
    {
        get
        {
            var (min, max) = Span;
            return (max >= 0 ? (min <= 0 ? max : max - min) : 0, min <= 0 ? (max <= 0 ? max - min : -min) : 0);
        }
    }

    public void Reset() { Center = BoxCenter; rotation = Identity3(); }

    /// <summary>Accepted when the plane still crosses the object within ±0.5 mm, or comes closer to the box centre.</summary>
    public bool TryMoveTo((double X, double Y, double Z) center)
    {
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y) || !double.IsFinite(center.Z)) return false;
        var (nx, ny, nz) = Normal;
        var shift = (center.X - Center.X) * nx + (center.Y - Center.Y) * ny + (center.Z - Center.Z) * nz;
        var (min, max) = Span;
        var ok = max - shift > -Limit && min - shift < Limit;
        if (!ok)
        {
            var (bx, by, bz) = BoxCenter;
            ok = Sq(bx - center.X) + Sq(by - center.Y) + Sq(bz - center.Z) < Sq(bx - Center.X) + Sq(by - Center.Y) + Sq(bz - Center.Z);
        }
        if (ok) Center = center;
        return ok;
    }

    public bool MoveAlongNormal(double distance, (double X, double Y, double Z)? from = null)
    {
        var (x, y, z) = from ?? Center; var (nx, ny, nz) = Normal;
        return TryMoveTo((x + nx * distance, y + ny * distance, z + nz * distance));
    }

    /// <summary>Along the plane's own X axis (the Dovetail mode's second grabber). The limit of <see cref="TryMoveTo"/> looks along the
    /// normal only: a plane within 0.5 mm of the object along its normal goes as far along X as asked, any other plane only toward the
    /// box centre (Bambu set_center_pos).</summary>
    public bool MoveAlongX(double distance, (double X, double Y, double Z)? from = null)
    {
        var (x, y, z) = from ?? Center; var (ax, ay, az) = AxisX;
        return TryMoveTo((x + ax * distance, y + ay * distance, z + az * distance));
    }

    public bool SetHeight(double z) => IsHorizontal && TryMoveTo((Center.X, Center.Y, z));

    public void SetEulerDegrees(double x, double y, double z) => rotation = Euler(x * Math.PI / 180, y * Math.PI / 180, z * Math.PI / 180);

    public (double X, double Y, double Z) EulerDegrees => EulerDegreesOf(rotation);

    public static (double X, double Y, double Z) EulerDegreesOf(IReadOnlyList<double> rotation)
    {
        double r00 = rotation[0], r10 = rotation[3], r20 = rotation[6], r21 = rotation[7], r22 = rotation[8], r11 = rotation[4], r12 = rotation[5];
        var sy = Math.Sqrt(r00 * r00 + r10 * r10);
        double x, y, z;
        if (sy >= 1e-6) { x = Math.Atan2(r21, r22); y = Math.Atan2(-r20, sy); z = Math.Atan2(r10, r00); }
        else { x = Math.Atan2(-r12, r11); y = Math.Atan2(-r20, sy); z = 0; }
        static double D(double r) { var d = r * 180 / Math.PI; return Math.Abs(d) < 1e-3 ? 0 : d; }
        return (D(x), D(y), D(z));
    }

    public void Turn(IReadOnlyList<double> world) => rotation = Turned(world, rotation);

    /// <summary>A frame (row-major 3 x 3) turned by a world rotation, re-orthonormalised; shared with the local stretch section.</summary>
    public static double[] Turned(IReadOnlyList<double> world, IReadOnlyList<double> rotation) => Orthonormal(Multiply(world, rotation));

    /// <summary>The frame of Euler angles in degrees (the panel's Rotation boxes; shared with the local stretch section).</summary>
    public static double[] EulerFrame(double x, double y, double z) => Euler(x * Math.PI / 180, y * Math.PI / 180, z * Math.PI / 180);

    public void Flip() => rotation = Orthonormal(Multiply(rotation, [1, 0, 0, 0, -1, 0, 0, 0, -1]));

    public double[] WorldMatrix =>
        [rotation[0], rotation[1], rotation[2], Center.X, rotation[3], rotation[4], rotation[5], Center.Y, rotation[6], rotation[7], rotation[8], Center.Z, 0, 0, 0, 1];

    /// <summary>The colour plane: n and n·centre (points with n·p &gt; d are the upper half, object A).</summary>
    public (double X, double Y, double Z, double W) ColourPlane
    {
        get { var (nx, ny, nz) = Normal; return (nx, ny, nz, nx * Center.X + ny * Center.Y + nz * Center.Z); }
    }

    // ---- 3 x 3 helpers ----

    private static double Sq(double v) => v * v;
    private static double[] Identity3() => [1, 0, 0, 0, 1, 0, 0, 0, 1];

    internal static double[] Euler(double x, double y, double z)
    {
        double cx = Math.Cos(x), sx = Math.Sin(x), cy = Math.Cos(y), sy = Math.Sin(y), cz = Math.Cos(z), sz = Math.Sin(z);
        return [cz * cy, cz * sy * sx - sz * cx, cz * sy * cx + sz * sx,
                sz * cy, sz * sy * sx + cz * cx, sz * sy * cx - cz * sx,
                -sy, cy * sx, cy * cx];
    }

    private static double[] Multiply(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        var r = new double[9];
        for (var i = 0; i < 3; i++) for (var j = 0; j < 3; j++) r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        return r;
    }

    /// <summary>Gram-Schmidt on the columns (the engine takes RᵀR = I within 1e-6 and det = +1).</summary>
    private static double[] Orthonormal(IReadOnlyList<double> m)
    {
        if (m.Count != 9 || m.Any(v => !double.IsFinite(v))) throw new ArgumentException("A rotation needs nine finite numbers.");
        double[] x = [m[0], m[3], m[6]], y = [m[1], m[4], m[7]];
        Normalize(x);
        var d = x[0] * y[0] + x[1] * y[1] + x[2] * y[2];
        for (var k = 0; k < 3; k++) y[k] -= d * x[k];
        Normalize(y);
        double[] z = [x[1] * y[2] - x[2] * y[1], x[2] * y[0] - x[0] * y[2], x[0] * y[1] - x[1] * y[0]];
        return [x[0], y[0], z[0], x[1], y[1], z[1], x[2], y[2], z[2]];
        static void Normalize(double[] v)
        {
            var l = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
            if (!(l > 1e-12)) throw new ArgumentException("A rotation needs independent axes.");
            for (var k = 0; k < 3; k++) v[k] /= l;
        }
    }
}
