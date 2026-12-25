using System.Numerics;

namespace Vela.Application;

/// <summary>The four planes a Dovetail cut parts a model by, placed as the cut itself places them (Bambu Cut::perform_with_groove,
/// CutUtils.cpp 861-926: the upper plane, then the lower plane and the two wing planes where their tolerance cuts leave them), in
/// the groove's frame: X and Y the plane's axes, Z its normal, the origin at the plane's centre. A plane is (normal, offset); a point
/// p is on the normal's side when normal . p &gt; offset. The preview colours the object by these planes, so it shows what the cut
/// does: the wings turn about the normal by the groove angle. Bambu's own preview (is_upper_dovetail_part, gouraud.fs 68-89) shears
/// the groove instead, which differs from its cut whenever the groove angle is not 0 (D-CUT-002 7.4 item 2, owner 2026-12-23).</summary>
public readonly record struct CutGrooveSides(Vector4 Upper, Vector4 Lower, Vector4 Wing1, Vector4 Wing2)
{
    public static CutGrooveSides Of(CutGroove groove)
    {
        // the cut's numbers (CutUtils.cpp 802, 879, 902-915): half the depth; the wings' shift, its sum in single precision; the
        // lower plane raised by the depth tolerance; each wing moved in by half the width tolerance
        var halfDepth = 0.5 * groove.Depth;
        var sideShift = 0.5 * (double)(groove.Width + groove.Depth / MathF.Tan(groove.FlapsAngle));
        var lower = halfDepth - groove.DepthTolerance;
        var side = sideShift - 0.5 * groove.WidthTolerance;
        // a wing's normal is the Z axis turned by rotation_transform(0, -+flap angle, -+groove angle) = Rz(-+angle) . Ry(-+flap angle);
        // the wing passes through (-+side, 0, 0)
        double sinFlap = Math.Sin(groove.FlapsAngle), cosFlap = Math.Cos(groove.FlapsAngle), sinAngle = Math.Sin(groove.Angle), cosAngle = Math.Cos(groove.Angle);
        var offset = (float)(sinFlap * cosAngle * side);
        return new(new(0, 0, 1, (float)halfDepth), new(0, 0, 1, (float)-lower),
            new((float)(-sinFlap * cosAngle), (float)(sinFlap * sinAngle), (float)cosFlap, offset),
            new((float)(sinFlap * cosAngle), (float)(sinFlap * sinAngle), (float)cosFlap, offset));
    }

    /// <summary>Whether <paramref name="point"/> (groove frame) goes with the upper half: above the upper plane, or in the tongue
    /// (not below the lower plane and not on the normal's side of either wing). Everything else is drawn as the lower half,
    /// the thin layer the tolerance cuts throw away included: the preview has two colours, as Bambu's.</summary>
    public bool IsUpper(Vector3 point) =>
        Side(Upper, point) > 0 || (Side(Lower, point) >= 0 && Side(Wing1, point) <= 0 && Side(Wing2, point) <= 0);

    private static float Side(Vector4 plane, Vector3 p) => plane.X * p.X + plane.Y * p.Y + plane.Z * p.Z - plane.W;
}
