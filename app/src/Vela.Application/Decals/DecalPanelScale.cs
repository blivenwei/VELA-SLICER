using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>The panel shows lengths in world millimetres on the working instance, as official Orca's emboss panel does: shown
/// values are the stored ones times the world scale of the matching axis, a typed value is divided by it. The decal keeps
/// storing object units, so old projects and their G-code do not change. Axes: text height, card plane, projection direction.</summary>
public readonly record struct DecalPanelScale(double Size, double Plane, double Depth)
{
    public static readonly DecalPanelScale Identity = new(1, 1, 1);

    /// <summary>The axis a panel key's length runs along; null: not a length (or one the engine already converts, edge).</summary>
    public static char? Axis(string key) => key switch
    {
        "size" or "charGap" => 's',
        "width" or "offset" or "plateMargin" or "plateRadius" => 'p',
        "height" or "depth" or "drop" or "maxLift" or "plateHeight" or "minWall" => 'd',
        _ => null,
    };

    public double Factor(string key) => Axis(key) switch { 's' => Size, 'p' => Plane, 'd' => Depth, _ => 1 };

    public double Shown(string key, double stored) => stored * Factor(key);

    public double Stored(string key, double shown) => shown / Factor(key);

    /// <summary>The scale on the working instance. <paramref name="linear"/>: the instance's linear part, row-major 3x3.
    /// A projected decal without a placement yet shows its values as they are (its first placement converts them, see
    /// <see cref="FirstPlacement"/>); a standalone decal's graphic is the object's x-y plane, its height along object z.
    /// A factor within 1e-6 of 1 is 1, so an unscaled or only rotated object shows the stored values.</summary>
    public static DecalPanelScale Of(bool projected, DecalProjectionPlacement? placement, IReadOnlyList<double>? linear)
    {
        if (linear is not { Count: 9 } a || projected && placement is null) return Identity;
        DecalVector A(DecalVector v) => new(a[0] * v.X + a[1] * v.Y + a[2] * v.Z, a[3] * v.X + a[4] * v.Y + a[5] * v.Z, a[6] * v.X + a[7] * v.Y + a[8] * v.Z);
        DecalVector x, y, gy, d;
        if (placement is { } p)
        {
            d = p.Dir.Normalized(); y = p.Up.Normalized(); x = DecalPlacementMath.Right(p);
            gy = x * p.L01 + y * p.L11;   // one graphic mm up the text, in object coordinates (card map L)
        }
        else { x = new(1, 0, 0); y = new(0, 1, 0); gy = y; d = new(0, 0, 1); }
        var size = A(gy).Length;
        var plane = Math.Sqrt(A(x).Cross(A(y)).Length);
        var depth = A(d).Length;
        return new(Clean(size), Clean(plane), Clean(depth));
    }

    private static double Clean(double f) => !(f > 1e-9) || !double.IsFinite(f) || Math.Abs(f - 1) < 1e-6 ? 1 : f;

    /// <summary>A new decal's first placement: the values shown before it are world millimetres, so card-plane and projection-direction
    /// lengths are stored divided by the new scale (as official Orca). The text size needs nothing: the first card map already makes
    /// graphic mm world mm.</summary>
    public DecalShapeParams FirstPlacement(DecalShapeParams p) => this == Identity ? p : p with
    {
        Height = D(p.Height), Depth = D(p.Depth), Drop = D(p.Drop), MaxLift = D(p.MaxLift), PlateHeight = D(p.PlateHeight), MinWall = D(p.MinWall),
        Width = P(p.Width), Offset = P(p.Offset), PlateMargin = P(p.PlateMargin), PlateRadius = P(p.PlateRadius),
    };

    private double? D(double? v) => v is { } x ? x / Depth : null;
    private double? P(double? v) => v is { } x ? x / Plane : null;
}
