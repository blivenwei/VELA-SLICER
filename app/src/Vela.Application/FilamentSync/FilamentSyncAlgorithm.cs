namespace Vela.Application.FilamentSync;

/// <summary>Port of Lix FilamentSyncAlgorithm: the automatic type-then-colour match of 匹配映射 and the sequential override of
/// 直接覆盖. Float arithmetic as Lix (float variables, double intermediates where C++ promotes), so a tie or near tie ranks the same
/// way.</summary>
public static class FilamentSyncAlgorithm
{
    // ---- sRGB transfer function, CIE Lab (D65) ----
    private const float SrgbThreshold = 0.04045f, SrgbLinearSlope = 1.0f / 12.92f, SrgbGammaA = 0.055f, SrgbGammaB = 1.055f, SrgbGammaExp = 2.4f;
    private const float CieDelta = 6.0f / 29.0f, CieDelta2 = CieDelta * CieDelta, CieDelta3 = CieDelta * CieDelta * CieDelta, CieFour29th = 4.0f / 29.0f;
    private const float D65Xn = 0.95047f, D65Yn = 1.00000f, D65Zn = 1.08883f;

    /// <summary>What getMainColor returns for a colour that does not parse (as Lix).</summary>
    public const string DefaultColour = "#26A69A";

    private static float SrgbToLinear(float c)
    {
        c /= 255.0f;
        return c <= SrgbThreshold ? c * SrgbLinearSlope : MathF.Pow((c + SrgbGammaA) / SrgbGammaB, SrgbGammaExp);
    }

    private static float LabF(float t) => t > CieDelta3 ? MathF.Cbrt(t) : t / (3.0f * CieDelta2) + CieFour29th;

    public static (float L, float A, float B) RgbToLab(byte r, byte g, byte b)
    {
        float lr = SrgbToLinear(r), lg = SrgbToLinear(g), lb = SrgbToLinear(b);
        float x = 0.4124564f * lr + 0.3575761f * lg + 0.1804375f * lb;
        float y = 0.2126729f * lr + 0.7151522f * lg + 0.0721750f * lb;
        float z = 0.0193339f * lr + 0.1191920f * lg + 0.9503041f * lb;
        float fx = LabF(x / D65Xn), fy = LabF(y / D65Yn), fz = LabF(z / D65Zn);
        return (116.0f * fy - 16.0f, 500.0f * (fx - fy), 200.0f * (fy - fz));
    }

    /// <summary>Lix DeltaE00 kept as written there (float variables, the mean hue always "+ 360" when the hues are more than 180 degrees
    /// apart, no zero-chroma special case).</summary>
    public static float DeltaE00(float l1, float a1, float b1, float l2, float a2, float b2)
    {
        static double Rad2Deg(double rad) => 360.0 * rad / (2.0 * Math.PI);
        static double Deg2Rad(double deg) => 2.0 * Math.PI * deg / 360.0;
        float avgL = (float)((l1 + l2) / 2.0);
        float c1 = (float)Math.Sqrt(Math.Pow(a1, 2) + Math.Pow(b1, 2));
        float c2 = (float)Math.Sqrt(Math.Pow(a2, 2) + Math.Pow(b2, 2));
        float avgC = (float)((c1 + c2) / 2.0);
        float g = (float)((1.0 - Math.Sqrt(Math.Pow(avgC, 7) / (Math.Pow(avgC, 7) + Math.Pow(25.0, 7)))) / 2.0);
        float a1p = (float)(a1 * (1.0 + g));
        float a2p = (float)(a2 * (1.0 + g));
        float c1p = (float)Math.Sqrt(Math.Pow(a1p, 2) + Math.Pow(b1, 2));
        float c2p = (float)Math.Sqrt(Math.Pow(a2p, 2) + Math.Pow(b2, 2));
        float avgCp = (float)((c1p + c2p) / 2.0);
        float h1p = (float)Rad2Deg(MathF.Atan2(b1, a1p));
        if (h1p < 0.0) h1p = (float)(h1p + 360.0);
        float h2p = (float)Rad2Deg(MathF.Atan2(b2, a2p));
        if (h2p < 0.0) h2p = h2p + 360;
        float avghp = (float)(MathF.Abs(h1p - h2p) > 180.0 ? (h1p + h2p + 360.0) / 2.0 : (h1p + h2p) / 2.0);
        float t = (float)(1.0 - 0.17 * Math.Cos(Deg2Rad(avghp - 30.0)) + 0.24 * Math.Cos(Deg2Rad(2.0 * avghp)) + 0.32 * Math.Cos(Deg2Rad(3.0 * avghp + 6.0))
            - 0.2 * Math.Cos(Deg2Rad(4.0 * avghp - 63.0)));
        float deltahp = h2p - h1p;
        if (MathF.Abs(deltahp) > 180.0)
        {
            if (h2p <= h1p) deltahp = (float)(deltahp + 360.0);
            else deltahp = (float)(deltahp - 360.0);
        }
        float deltalp = l2 - l1;
        float deltacp = c2p - c1p;
        deltahp = (float)(2.0 * Math.Sqrt(c1p * c2p) * Math.Sin(Deg2Rad(deltahp) / 2.0));
        float sl = (float)(1.0 + 0.015 * Math.Pow(avgL - 50.0, 2) / Math.Sqrt(20.0 + Math.Pow(avgL - 50.0, 2)));
        float sc = (float)(1.0 + 0.045 * avgCp);
        float sh = (float)(1.0 + 0.015 * avgCp * t);
        float deltaro = (float)(30.0 * Math.Exp(-Math.Pow((avghp - 275.0) / 25.0, 2)));
        float rc = (float)(2.0 * Math.Sqrt(Math.Pow(avgCp, 7) / (Math.Pow(avgCp, 7) + Math.Pow(25.0, 7))));
        float rt = (float)(-rc * Math.Sin(2.0 * Deg2Rad(deltaro)));
        return (float)Math.Sqrt(Math.Pow(deltalp / sl, 2) + Math.Pow(deltacp / sc, 2) + Math.Pow(deltahp / sh, 2) + rt * (deltacp / sc) * (deltahp / sh));
    }

    public static float DeltaE(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2)
    {
        var (l1, a1, bb1) = RgbToLab(r1, g1, b1);
        var (l2, a2, bb2) = RgbToLab(r2, g2, b2);
        return DeltaE00(l1, a1, bb1, l2, a2, bb2);
    }

    /// <summary>"#RRGGBB" (or "#RRGGBBAA", alpha ignored); the default colour when it does not parse.</summary>
    public static (byte R, byte G, byte B) MainColour(string? colour)
    {
        if (Parse(colour) is { } c) return c;
        return Parse(DefaultColour)!.Value;
        static (byte, byte, byte)? Parse(string? text)
        {
            if (text is null) return null;
            var hex = text.Trim().TrimStart('#');
            if (hex.Length is not (6 or 8) || !hex.All(char.IsAsciiHexDigit)) return null;
            return (Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
        }
    }

    /// <summary>Per design filament the machine filament of the same type with the closest colour (CIEDE2000); without one of that type
    /// the closest colour among all non-NONE machine filaments. design index -> machine index, -1 = unmatched.</summary>
    public static int[] ComputeColorMatch(IReadOnlyList<FilamentSyncEntry> design, IReadOnlyList<FilamentSyncEntry> machine)
    {
        var result = Enumerable.Repeat(-1, design.Count).ToArray();
        if (design.Count == 0 || machine.Count == 0) return result;
        var machineLab = machine.Select(m => { var (r, g, b) = MainColour(m.Colour); return RgbToLab(r, g, b); }).ToArray();
        for (var i = 0; i < design.Count; i++)
        {
            var (dr, dg, db) = MainColour(design[i].Colour);
            var (dl, da, dbb) = RgbToLab(dr, dg, db);
            var best = float.MaxValue;
            var bestIndex = -1;
            for (var j = 0; j < machine.Count; j++)
            {
                if (machine[j].IsNone || machine[j].Type != design[i].Type) continue;
                var d = DeltaE00(dl, da, dbb, machineLab[j].L, machineLab[j].A, machineLab[j].B);
                if (d < best) { best = d; bestIndex = j; }
            }
            if (bestIndex < 0)
                for (var j = 0; j < machine.Count; j++)
                {
                    if (machine[j].IsNone) continue;
                    var d = DeltaE00(dl, da, dbb, machineLab[j].L, machineLab[j].A, machineLab[j].B);
                    if (d < best) { best = d; bestIndex = j; }
                }
            result[i] = bestIndex;
        }
        return result;
    }

    /// <summary>design[i] -> the (i mod valid)-th non-NONE machine filament; all -1 when the machine has none.</summary>
    public static int[] ComputeDirectOverride(int designCount, IReadOnlyList<FilamentSyncEntry> machine)
    {
        var result = Enumerable.Repeat(-1, designCount).ToArray();
        var valid = Enumerable.Range(0, machine.Count).Where(j => !machine[j].IsNone).ToArray();
        if (valid.Length == 0) return result;
        for (var i = 0; i < designCount; i++) result[i] = valid[i % valid.Length];
        return result;
    }
}
