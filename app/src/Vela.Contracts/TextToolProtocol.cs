using System.Text.Json;
namespace Vela.Contracts;

/// <summary>The text tool as Bambu Studio's (GLGizmoText). The engine (SliceCore) generates the text parts and reads / writes Bambu's
/// <c>text_info</c>; see D-TXT-002 §5. Model mode "text-edit" {op, object, instance, volume?, text, hit?, ownedPath} answers
/// {sceneValidation, volumes, changed, object, volume}; complete projects "project-text-edit" with the volume-edit binding and
/// edit {op, objectId, instanceId, volumeId?, text, hit?}; op is "create", "update" or "attach" (a text-model object's single part becomes a text). "text-list" / "project-text-list" read every text part back;
/// "text-model" writes a one-object 3MF holding a standalone text (added like a primitive); "text-font-info" gives the font's metrics.</summary>
public static class TextToolProtocol
{
    public const string Edit = "text-edit";
    public const string ProjectEdit = "project-text-edit";
    public const string List = "text-list";
    public const string ProjectList = "project-text-list";
    public const string Model = "text-model";
    public const string FontInfo = "text-font-info";
    public const int MaximumTextBytes = 4096;
    public const int MaximumFallbackFonts = 8;

    public static readonly string[] Commands = [Edit, ProjectEdit, List, ProjectList, Model, FontInfo];

    /// <summary>Bambu TextInfo::TextType: Not surround, Surround surface, Surround + Horizontal, Surround projection by character.</summary>
    public const int SurfaceNone = 0, SurfaceFollow = 1, SurfaceHorizontal = 2, SurfaceChar = 3;
}

/// <summary>One font file and its collection index.</summary>
public sealed record TextFontRef(string Path, int Index);

/// <summary>The text and its style, as the engine takes it (TextParams of D-TXT-002 §5). Lengths in mm, angle in degrees, boldness in
/// font units (null: the engine's default, ascent / 4 when bold), skew a ratio (null: 0.2 when italic).</summary>
public sealed record TextParams(
    string Text, string FontPath, int FontIndex, string FontName, IReadOnlyList<TextFontRef> FallbackFonts,
    double Size, bool Bold, bool Italic, double? Boldness, double? Skew, double TextGap, double LineGapMm, string Align,
    double Thickness, double EmbeddedDepth, double Angle, int SurfaceType, int VolumeType)
{
    public const double SizeMin = 1, SizeMax = 10000, ThicknessMin = .1, DepthMax = 10000, TextGapMin = -20, TextGapMax = 200;

    /// <summary>The values the engine accepts (D-TXT-002 §5); the panel clamps before sending.</summary>
    public bool Valid =>
        !string.IsNullOrWhiteSpace(Text) && System.Text.Encoding.UTF8.GetByteCount(Text) <= TextToolProtocol.MaximumTextBytes && !Text.Contains('\0')
        && Path.IsPathFullyQualified(FontPath) && FontIndex >= 0 && FallbackFonts.Count <= TextToolProtocol.MaximumFallbackFonts
        && Finite(Size, SizeMin, SizeMax) && Finite(Thickness, ThicknessMin, DepthMax) && Finite(EmbeddedDepth, 0, DepthMax)
        && Finite(TextGap, TextGapMin, TextGapMax) && double.IsFinite(LineGapMm) && Finite(Angle, -180, 180)
        && (Boldness is null || double.IsFinite(Boldness.Value)) && (Skew is null || double.IsFinite(Skew.Value))
        && Align is "left" or "center" or "right" && SurfaceType is >= 0 and <= 3 && VolumeType is >= 0 and <= 2;

    private static bool Finite(double v, double min, double max) => double.IsFinite(v) && v >= min && v <= max;

    /// <summary>The JSON object the engine reads (camelCase).</summary>
    public JsonElement ToJson() => JsonSerializer.SerializeToElement(new
    {
        text = Text, fontPath = FontPath, fontIndex = FontIndex, fontName = FontName,
        fallbackFonts = FallbackFonts.Select(f => new { path = f.Path, index = f.Index }).ToArray(),
        size = Size, bold = Bold, italic = Italic, boldness = Boldness, skew = Skew, textGap = TextGap, lineGapMm = LineGapMm, align = Align,
        thickness = Thickness, embeddedDepth = EmbeddedDepth, angle = Angle, surfaceType = SurfaceType, volumeType = VolumeType,
    });
}

/// <summary>Where the text goes: the hit volume (index in its object) and the hit point and unit normal in world coordinates.</summary>
public sealed record TextHit(int Volume, double[] Position, double[] Normal)
{
    public object ToJson() => new { volume = Volume, position = Position, normal = Normal };
}

/// <summary>A text part's stored text_info (Bambu bbs_3mf), as text-list gives it.</summary>
public sealed record TextInfoView(
    string Text, string FontName, string FontVersion, string StyleName, double FontSize, bool Bold, bool Italic, double Boldness, double Skew,
    double Thickness, double EmbeddedDepth, double Angle, double TextGap, int? LineGap, string Align, string VAlign, int SurfaceType, int HitMesh,
    double[] HitPosition, double[] HitNormal);

/// <summary>One text part of the scene: model indices, entity ids, whether it is its object's only part, its transform in object
/// coordinates (row-major 3 x 4) and its text_info.</summary>
public sealed record TextPartView(int Object, int Volume, ulong ObjectId, ulong VolumeId, bool Standalone, double[] Transform, TextInfoView Info, int Type = 0);

/// <summary>The font's metrics from "text-font-info" (font units, and the line height in mm at the asked size).</summary>
public sealed record TextFontMetrics(int Ascent, int Descent, int Linegap, int UnitsPerEm, double LineHeightMm);

public static class TextToolRead
{
    /// <summary>The texts of a text-list reply; a malformed entry throws (the caller treats it as one failed read).</summary>
    public static IReadOnlyList<TextPartView> List(JsonElement data)
    {
        if (!data.TryGetProperty("texts", out var texts) || texts.ValueKind != JsonValueKind.Array) return [];
        var result = new List<TextPartView>();
        foreach (var t in texts.EnumerateArray())
        {
            var i = t.GetProperty("info");
            result.Add(new(t.GetProperty("object").GetInt32(), t.GetProperty("volume").GetInt32(),
                t.TryGetProperty("objectId", out var oid) && oid.TryGetUInt64(out var o) ? o : 0, t.TryGetProperty("volumeId", out var vid) && vid.TryGetUInt64(out var v) ? v : 0,
                t.TryGetProperty("standalone", out var s) && s.ValueKind == JsonValueKind.True, Numbers(t.GetProperty("transform")),
                new(Str(i, "text"), Str(i, "fontName"), Str(i, "fontVersion"), Str(i, "styleName"), Num(i, "fontSize", 10), Bool(i, "bold"), Bool(i, "italic"),
                    Num(i, "boldness", 0), Num(i, "skew", 0), Num(i, "thickness", 2), Num(i, "embeddedDepth", 0), Num(i, "angle", 0), Num(i, "textGap", 0),
                    i.TryGetProperty("lineGap", out var lg) && lg.ValueKind == JsonValueKind.Number && lg.TryGetInt32(out var line) ? line : null, Str(i, "align", "center"), Str(i, "valign", "middle"),
                    (int)Num(i, "surfaceType", 1), (int)Num(i, "hitMesh", -1),
                    i.TryGetProperty("hitPosition", out var hp) ? Numbers(hp) : [0, 0, 0], i.TryGetProperty("hitNormal", out var hn) ? Numbers(hn) : [0, 0, 0]),
                (int)Num(t, "type", 0)));
        }
        return result;
    }

    public static TextFontMetrics? Metrics(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ascent", out var a) && a.TryGetInt32(out var ascent)
            ? new(ascent, (int)Num(data, "descent", 0), (int)Num(data, "linegap", 0), (int)Num(data, "unitsPerEm", 1000), Num(data, "lineHeightMm", 0)) : null;

    private static double[] Numbers(JsonElement e) => e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
    private static string Str(JsonElement e, string name, string fallback = "") => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : fallback;
    private static double Num(JsonElement e, string name, double fallback) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.Number && v.GetDouble() != 0);
}
