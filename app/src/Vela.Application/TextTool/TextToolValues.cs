using Vela.Application.Decals;
using Vela.Contracts;
namespace Vela.Application.TextTool;

/// <summary>What the text panel holds (Bambu GLGizmoText's members, D-TXT-002 §3). Defaults after GLGizmoText reset_text_info and
/// on_shortcut_key (text "Text", size 10, thickness 2, embedded depth 0, gaps 0, angle 0, surround surface, centred, part).</summary>
public sealed record TextToolValues
{
    public string Text { get; init; } = "Text";
    public string? FontPath { get; init; }
    public int FontIndex { get; init; }
    /// <summary>The face name written to the 3MF (font_name); for a loaded text the name it was made with.</summary>
    public string FontName { get; init; } = "";
    public double Size { get; init; } = 10;
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    /// <summary>Font units; null: the engine's default for <see cref="Bold"/> (ascent / 4, or 0).</summary>
    public double? Boldness { get; init; }
    /// <summary>Ratio; null: the default for <see cref="Italic"/> (0.2, or 0).</summary>
    public double? Skew { get; init; }
    public double TextGap { get; init; }
    public double LineGapMm { get; init; }
    public string Align { get; init; } = "center";
    public double Thickness { get; init; } = 2;
    public double EmbeddedDepth { get; init; }
    public double Angle { get; init; }
    public int SurfaceType { get; init; } = TextToolProtocol.SurfaceFollow;
    public int VolumeType { get; init; }

    public static TextToolValues Defaults { get; } = new();

    /// <summary>Bambu set_default_boldness / update_default_italic: Bold sets ascent / 4, Italic 0.2; off clears them.</summary>
    public TextToolValues WithBold(bool on, TextFontMetrics? metrics) => this with { Bold = on, Boldness = on ? metrics is { } m ? m.Ascent / 4.0 : null : 0 };
    public TextToolValues WithItalic(bool on) => this with { Italic = on, Skew = on ? .2 : 0 };

    /// <summary>The request's text parameters; null when the text is empty (Bambu generates nothing then) or no font is chosen.</summary>
    public TextParams? ToParams(IReadOnlyList<TextFontRef> fallbacks)
    {
        if (FontPath is null || string.IsNullOrWhiteSpace(Text)) return null;
        var p = new TextParams(Text, FontPath, FontIndex, FontName, fallbacks, Math.Clamp(Size, TextParams.SizeMin, TextParams.SizeMax), Bold, Italic,
            Boldness, Skew, Math.Clamp(TextGap, TextParams.TextGapMin, TextParams.TextGapMax), LineGapMm, Align,
            Math.Clamp(Thickness, TextParams.ThicknessMin, TextParams.DepthMax), Math.Clamp(EmbeddedDepth, 0, TextParams.DepthMax),
            WrapAngle(Angle), Math.Clamp(SurfaceType, 0, 3), Math.Clamp(VolumeType, 0, 2));
        return p.Valid ? p : null;
    }

    /// <summary>A loaded text part: its stored values and its font (null when that font is not installed: the caller keeps the
    /// chosen one and warns, as Bambu's font upgrade warning).</summary>
    public static TextToolValues From(TextPartView part, int volumeType, DecalFontChoice? font, TextFontMetrics? metrics)
    {
        var i = part.Info;
        return new()
        {
            Text = i.Text, FontPath = font?.Path, FontIndex = font?.Collection ?? 0, FontName = i.FontName.Length > 0 ? i.FontName : font is null ? "" : TextToolFonts.FaceName(font),
            Size = i.FontSize, Bold = i.Bold, Italic = i.Italic, Boldness = i.Boldness, Skew = i.Skew, TextGap = i.TextGap,
            LineGapMm = i.LineGap is { } points && metrics is { UnitsPerEm: > 0 } m ? points * i.FontSize / m.UnitsPerEm : 0,
            Align = i.Align is "left" or "right" ? i.Align : "center", Thickness = i.Thickness, EmbeddedDepth = i.EmbeddedDepth, Angle = WrapAngle(i.Angle),
            SurfaceType = Math.Clamp(i.SurfaceType, 0, 3), VolumeType = Math.Clamp(volumeType, 0, 2),
        };
    }

    /// <summary>The angle in (-180, 180] (Bambu to_range_pi_pi on load).</summary>
    public static double WrapAngle(double degrees)
    {
        if (!double.IsFinite(degrees)) return 0;
        var a = Math.IEEERemainder(degrees, 360);
        return a <= -180 ? a + 360 : a;
    }

    /// <summary>Bambu's line-gap range in mm for a font line height (get_style_line_gap_range): -0.9 h .. max(10, 2 h).</summary>
    public static (double Min, double Max) LineGapRange(double lineHeightMm) => (-.9 * lineHeightMm, Math.Max(10, 2 * lineHeightMm));

    /// <summary>Bambu's boldness slider range in font units: ascent × -0.1 .. ascent × 0.5 (limits.boldness.gui).</summary>
    public static (double Min, double Max) BoldnessRange(int ascent) => ((int)(ascent * -.1f), (int)(ascent * .5f));

    /// <summary>The modes the Mode list offers (draw_surround_type): only "Not surround" when the text is not on a part's surface,
    /// otherwise all four.</summary>
    public static int[] Modes(int hitMesh) => hitMesh < 0 ? [TextToolProtocol.SurfaceNone] : [0, 1, 2, 3];

    /// <summary>The turn about the text normal <paramref name="z"/> that a ring rotation <paramref name="rotation"/> (row-major 3 × 3
    /// part of the world matrix) gives the text X axis <paramref name="x"/>, in degrees counterclockwise.</summary>
    public static double RingTurn(double[] rotation, double[] x, double[] z)
    {
        double[] r = [rotation[0] * x[0] + rotation[1] * x[1] + rotation[2] * x[2], rotation[3] * x[0] + rotation[4] * x[1] + rotation[5] * x[2],
            rotation[6] * x[0] + rotation[7] * x[1] + rotation[8] * x[2]];
        double[] y = [z[1] * x[2] - z[2] * x[1], z[2] * x[0] - z[0] * x[2], z[0] * x[1] - z[1] * x[0]];
        return Math.Atan2(r[0] * y[0] + r[1] * y[1] + r[2] * y[2], r[0] * x[0] + r[1] * x[1] + r[2] * x[2]) * 180 / Math.PI;
    }
}

/// <summary>The fonts of the text tool: the system fonts the decal tool already lists, Bambu's default and backup faces.</summary>
/// <summary>The text's live transform while its handle is dragged (D-TXT-002 3.2).</summary>
public static class TextToolDrag
{
    /// <summary>
    /// Bambu get_volume_transformation (SurfaceDrag.cpp 587-645, called from GLGizmoText::on_update 2367-2378): the text's world matrix
    /// (row-major 4 x 4, column vectors) turned by the shortest rotation that takes its Z axis to the surface normal under the cursor and
    /// moved to the hit point; scale and the turn about the normal are kept. Bambu also multiplies its current angle in again
    /// (apply_transformation with current_angle) until the drop regenerates the text; that is not done here (K20).
    /// </summary>
    public static double[] Follow(IReadOnlyList<double> world, IReadOnlyList<double> normal, IReadOnlyList<double> position)
    {
        // the Z axis made perpendicular to the X / Y plane (skew of Z reset), as Bambu
        double[] x = [world[0], world[4], world[8]], y = [world[1], world[5], world[9]], z = [world[2], world[6], world[10]];
        var nz = Cross(x, y);
        var k = Dot(z, nz) / Dot(nz, nz);
        z = [nz[0] * k, nz[1] * k, nz[2] * k];
        var r = FromTwoVectors(z, normal);
        double[] Rot(double[] v) => [r[0] * v[0] + r[1] * v[1] + r[2] * v[2], r[3] * v[0] + r[4] * v[1] + r[5] * v[2], r[6] * v[0] + r[7] * v[1] + r[8] * v[2]];
        double[] rx = Rot(x), ry = Rot(y), rz = Rot(z);
        return [rx[0], ry[0], rz[0], position[0], rx[1], ry[1], rz[1], position[1], rx[2], ry[2], rz[2], position[2], 0, 0, 0, 1];
    }

    /// <summary>Row-major 3 x 3 rotation taking direction a to b (Eigen Quaternion::FromTwoVectors; opposite directions: a half turn about
    /// an axis perpendicular to a).</summary>
    internal static double[] FromTwoVectors(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        var v0 = Unit(a); var v1 = Unit(b);
        var c = Dot(v0, v1);
        double qx, qy, qz, qw;
        if (c < -1 + 1e-12)
        {
            var axis = Unit(Math.Abs(v0[0]) < 0.9 ? Cross([1, 0, 0], v0) : Cross([0, 1, 0], v0));
            (qx, qy, qz, qw) = (axis[0], axis[1], axis[2], 0);
        }
        else
        {
            var axis = Cross(v0, v1);
            var s = Math.Sqrt((1 + c) * 2);
            (qx, qy, qz, qw) = (axis[0] / s, axis[1] / s, axis[2] / s, s * 0.5);
        }
        return
        [
            1 - 2 * (qy * qy + qz * qz), 2 * (qx * qy - qz * qw), 2 * (qx * qz + qy * qw),
            2 * (qx * qy + qz * qw), 1 - 2 * (qx * qx + qz * qz), 2 * (qy * qz - qx * qw),
            2 * (qx * qz - qy * qw), 2 * (qy * qz + qx * qw), 1 - 2 * (qx * qx + qy * qy),
        ];
    }

    /// <summary>Bambu drag_only_text_in_bed_plane / mouse_to_drag_plane (GLGizmoText.cpp 2266-2313): the point of the horizontal plane at
    /// height z under the ray; null when the ray runs along the plane or away from it.</summary>
    public static double[]? OnPlane(IReadOnlyList<double> origin, IReadOnlyList<double> direction, double z)
    {
        if (Math.Abs(direction[2]) < 1e-6) return null;
        var t = (z - origin[2]) / direction[2];
        return t < 0 ? null : [origin[0] + direction[0] * t, origin[1] + direction[1] * t, z];
    }

    private static double Dot(IReadOnlyList<double> a, IReadOnlyList<double> b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    private static double[] Cross(IReadOnlyList<double> a, IReadOnlyList<double> b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
    private static double[] Unit(IReadOnlyList<double> a) { var l = Math.Sqrt(Dot(a, a)); return l > 0 ? [a[0] / l, a[1] / l, a[2] / l] : [0, 0, 1]; }
}

public static class TextToolFonts
{
    /// <summary>Bambu's backup faces on Windows (CreateFontNameImageJob generate_backup_fonts): 宋体, MS Gothic, NanumGothic, Arial.</summary>
    public static readonly string[] BackupFaces = ["SimSun", "MS Gothic", "NanumGothic", "Arial"];

    private static readonly string[] StyleWords = [" Bold Italic", " Bold Oblique", " Bold", " Italic", " Oblique", " Regular"];

    /// <summary>The face name of a list entry without its style word ("Courier New Bold" → "Courier New"; a collection member keeps
    /// its own name).</summary>
    public static string FaceName(DecalFontChoice font)
    {
        var name = font.Name;
        foreach (var w in StyleWords)
            if (name.EndsWith(w, StringComparison.OrdinalIgnoreCase)) return name[..^w.Length];
        return name;
    }

    /// <summary>Bambu's default style font, wxFont(MODERN, BOLD): Courier New Bold here (K1); else the regular Courier New, else
    /// <paramref name="fallback"/>.</summary>
    public static DecalFontChoice? Default(IReadOnlyList<DecalFontChoice> fonts, DecalFontChoice? fallback) =>
        fonts.FirstOrDefault(f => !f.Symbol && f.Name.Equals("Courier New Bold", StringComparison.OrdinalIgnoreCase))
        ?? fonts.FirstOrDefault(f => !f.Symbol && FaceName(f).Equals("Courier New", StringComparison.OrdinalIgnoreCase)) ?? fallback;

    /// <summary>The installed font of a stored face name: the entry named exactly so, else its regular / bold member; null when
    /// none is installed.</summary>
    public static DecalFontChoice? ByFaceName(IReadOnlyList<DecalFontChoice> fonts, string faceName)
    {
        if (string.IsNullOrWhiteSpace(faceName)) return null;
        return fonts.FirstOrDefault(f => !f.Symbol && f.Name.Equals(faceName, StringComparison.OrdinalIgnoreCase))
            ?? fonts.FirstOrDefault(f => !f.Symbol && f.Name.Equals(faceName + " Regular", StringComparison.OrdinalIgnoreCase))
            ?? fonts.FirstOrDefault(f => !f.Symbol && FaceName(f).Equals(faceName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The installed backup faces, in Bambu's order.</summary>
    public static IReadOnlyList<TextFontRef> Fallbacks(IReadOnlyList<DecalFontChoice> fonts) =>
        BackupFaces.Select(face => ByFaceName(fonts, face)).Where(f => f is not null).Select(f => new TextFontRef(f!.Path, f.Collection))
            .Take(TextToolProtocol.MaximumFallbackFonts).ToArray();
}
