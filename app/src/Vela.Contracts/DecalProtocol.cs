using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Vela.Contracts;

/// <summary>SliceCore decal commands. Only SliceCore serves them; the bundled Worker does not.</summary>
public static class DecalProtocol
{
    public const string Edit = "decal-edit", Inspect = "decal-inspect", List = "decal-list";
    public const string ProjectEdit = "project-decal-edit", ProjectInspect = "project-decal-inspect", ProjectList = "project-decal-list";
    /// <summary>Read-only, both modes, never Busy: the 2D outline a source compiles to. An engine whose identity does not list it as
    /// "self" has none (the window keeps the Skia mask).</summary>
    public const string Outline = "decal-outline";
    public static readonly string[] Commands = [Edit, Inspect, List, ProjectEdit, ProjectInspect, ProjectList];
    public const string Paint = "paint", Raise = "raise", Engrave = "engrave", Inlay = "inlay", Plate = "plate";
    public const double MinSize = 1, MaxSize = 500;
}

/// <summary>A 3-vector in binary64 (object or world millimetres).</summary>
public readonly record struct DecalVector(double X, double Y, double Z)
{
    public static DecalVector operator +(DecalVector a, DecalVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static DecalVector operator -(DecalVector a, DecalVector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static DecalVector operator -(DecalVector a) => new(-a.X, -a.Y, -a.Z);
    public static DecalVector operator *(DecalVector a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    public double Dot(DecalVector b) => X * b.X + Y * b.Y + Z * b.Z;
    public DecalVector Cross(DecalVector b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double Length => Math.Sqrt(Dot(this));
    public DecalVector Normalized() { var l = Length; return l > 0 && double.IsFinite(l) ? this * (1 / l) : this; }
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
    public double[] ToArray() => [X, Y, Z];
    public static DecalVector From(IReadOnlyList<double> v) => new(v[0], v[1], v[2]);
}

public sealed record DecalProjectionPlacement(DecalVector Centre, DecalVector Dir, DecalVector Up, bool Perspective = false, double EyeDistance = 0,
    double L00 = 1, double L01 = 0, double L10 = 0, double L11 = 1, double OffX = 0, double OffY = 0)
{
    public JsonObject ToJson() => new()
    {
        ["kind"] = "projection",
        ["centre"] = Numbers(Centre.X, Centre.Y, Centre.Z),
        ["dir"] = Numbers(Dir.X, Dir.Y, Dir.Z),
        ["up"] = Numbers(Up.X, Up.Y, Up.Z),
        ["perspective"] = Perspective,
        ["eyeDistance"] = EyeDistance,
        ["lin"] = Numbers(L00, L01, L10, L11),
        ["off"] = Numbers(OffX, OffY),
    };
    internal static JsonArray Numbers(params double[] values) { var a = new JsonArray(); foreach (var v in values) a.Add(v); return a; }
}

/// <summary>A text source in the request form. Default layout values are not sent.</summary>
public sealed record DecalTextSource(string Text, string FontPath, double Size = 10, int CharGap = 0, int LineGap = 0, double Boldness = 0, double Skew = 0,
    string AlignH = "center", string AlignV = "middle", int Collection = 0)
{
    public const int GapLimit = 20000;
    public const double BoldnessLimit = 5e5, SkewLimit = 100;
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["kind"] = "text", ["text"] = Text, ["fontPath"] = FontPath, ["size"] = Size };
        if (CharGap != 0) o["charGap"] = CharGap;
        if (LineGap != 0) o["lineGap"] = LineGap;
        if (Boldness != 0) o["boldness"] = Boldness;
        if (Skew != 0) o["skew"] = Skew;
        if (AlignH != "center") o["alignH"] = AlignH;
        if (AlignV != "middle") o["alignV"] = AlignV;
        if (Collection != 0) o["collection"] = Collection;
        return o;
    }
    public IReadOnlyList<string> InvalidFields()
    {
        var bad = new List<string>();
        if (string.IsNullOrWhiteSpace(Text) || System.Text.Encoding.UTF8.GetByteCount(Text) > 4096 || Text.Contains('\0')) bad.Add("text");
        if (!double.IsFinite(Size) || Size < DecalProtocol.MinSize || Size > DecalProtocol.MaxSize) bad.Add("size");
        if (Math.Abs(CharGap) > GapLimit) bad.Add("charGap");
        if (Math.Abs(LineGap) > GapLimit) bad.Add("lineGap");
        if (!double.IsFinite(Boldness) || Math.Abs(Boldness) > BoldnessLimit) bad.Add("boldness");
        if (!double.IsFinite(Skew) || Math.Abs(Skew) > SkewLimit) bad.Add("skew");
        if (AlignH is not ("left" or "center" or "right")) bad.Add("alignH");
        if (AlignV is not ("top" or "middle" or "bottom")) bad.Add("alignV");
        if (Collection < 0) bad.Add("collection");
        return bad;
    }
    /// <summary>Read-back source (stored form) to the request form: fontFile / fontSha256 dropped, layout keys spread to the top level
    /// as JSON numbers / strings, the local font path added.</summary>
    public static DecalTextSource FromStored(DecalStoredSource stored, string fontPath)
    {
        if (stored.Kind != "text" || stored.Text is null) throw new InvalidOperationException("Only text decals have a text source.");
        var l = stored.Layout;
        static double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        static int I(string s) => checked((int)double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture));
        return new(stored.Text, fontPath,
            l.TryGetValue("size", out var size) ? D(size) : 10,
            l.TryGetValue("charGap", out var cg) ? I(cg) : 0,
            l.TryGetValue("lineGap", out var lg) ? I(lg) : 0,
            l.TryGetValue("boldness", out var b) ? D(b) : 0,
            l.TryGetValue("skew", out var s) ? D(s) : 0,
            l.TryGetValue("alignH", out var h) ? h : "center",
            l.TryGetValue("alignV", out var v) ? v : "middle",
            l.TryGetValue("collection", out var c) ? I(c) : 0);
    }
}

/// <summary>One group of a request; GroupKey only for a group the decal already has.</summary>
public sealed record DecalGroupSpec(int Filament, string Effect, int? GroupKey = null)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["filament"] = Filament, ["effect"] = Effect };
        if (GroupKey is { } key) o["groupKey"] = key;
        return o;
    }
}

/// <summary>Shape parameters as typed values; null = not sent (engine default). <see cref="ToJson"/> writes only the keys the panel
/// shows for the effect that hold a value.</summary>
public sealed record DecalShapeParams
{
    public double? Height { get; init; }
    public double? Depth { get; init; }
    public string? Profile { get; init; }
    public double? Width { get; init; }
    public string? Top { get; init; }
    public double? Drop { get; init; }
    public double? MaxLift { get; init; }
    public double? MinWall { get; init; }
    public double? Offset { get; init; }
    public string? Plate { get; init; }
    public double? PlateMargin { get; init; }
    public double? PlateHeight { get; init; }
    public double? PlateRadius { get; init; }
    public double? Edge { get; init; }

    public static readonly string[] Words = ["profile", "top", "plate"];
    public bool Straight => Profile is null or "straight";
    public bool Flat => Top == "flat";

    /// <summary>Which keys the panel shows for <paramref name="effect"/>, with or without a plate, attached or standalone.</summary>
    public static bool Shows(string key, string effect, bool plate, bool projected, DecalShapeParams p) => effect == DecalProtocol.Paint ? key == "edge" : key switch
    {
        "height" => effect is DecalProtocol.Raise or DecalProtocol.Inlay,
        "depth" => effect is DecalProtocol.Engrave or DecalProtocol.Inlay,
        "profile" => true,
        "width" => !p.Straight,
        "top" => projected,
        "drop" => projected && p.Flat && !p.Straight,
        "maxLift" => projected && p.Flat,
        "minWall" or "offset" or "edge" => true,
        "plate" or "plateMargin" or "plateHeight" => plate,
        "plateRadius" => plate && p.Plate == "roundrect",
        _ => false,
    };

    public JsonObject ToJson(string effect, bool plate, bool projected)
    {
        var o = new JsonObject();
        void N(string key, double? value) { if (value is { } v && Shows(key, effect, plate, projected, this)) o[key] = v; }
        void W(string key, string? value) { if (value is { } v && Shows(key, effect, plate, projected, this)) o[key] = v; }
        N("height", Height); N("depth", Depth); W("profile", Profile); N("width", Width); W("top", Top); N("drop", Drop); N("maxLift", MaxLift);
        N("minWall", MinWall); N("offset", Offset); W("plate", Plate); N("plateMargin", PlateMargin); N("plateHeight", PlateHeight);
        N("plateRadius", PlateRadius); N("edge", Edge);
        return o;
    }

    public static DecalShapeParams FromStored(IReadOnlyDictionary<string, string> stored)
    {
        double? N(string key) => stored.TryGetValue(key, out var t) && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        string? W(string key) => stored.TryGetValue(key, out var t) ? t : null;
        return new()
        {
            Height = N("height"), Depth = N("depth"), Profile = W("profile"), Width = N("width"), Top = W("top"), Drop = N("drop"), MaxLift = N("maxLift"),
            MinWall = N("minWall"), Offset = N("offset"), Plate = W("plate"), PlateMargin = N("plateMargin"), PlateHeight = N("plateHeight"),
            PlateRadius = N("plateRadius"), Edge = N("edge"),
        };
    }
}

public static class DecalPayload
{
    public static JsonObject Create(int? objectIndex, DecalTextSource source, IReadOnlyList<DecalGroupSpec> groups, DecalProjectionPlacement? placement, JsonObject parameters)
    {
        var o = new JsonObject { ["op"] = "create" };
        if (placement is not null) o["object"] = objectIndex ?? throw new ArgumentException("A projected decal needs its object.", nameof(objectIndex));
        o["source"] = source.ToJson();
        o["groups"] = Groups(groups);
        o["placement"] = placement?.ToJson() ?? new JsonObject { ["kind"] = "standalone" };
        o["params"] = parameters;
        return o;
    }
    public static JsonObject Update(ulong decal, IReadOnlyList<DecalGroupSpec> groups, JsonObject parameters, DecalTextSource? source, DecalProjectionPlacement? placement)
    {
        var o = new JsonObject { ["op"] = "update", ["decal"] = decal, ["groups"] = Groups(groups), ["params"] = parameters };
        if (source is not null) o["source"] = source.ToJson();
        if (placement is not null) o["placement"] = placement.ToJson();
        return o;
    }
    public static JsonObject Delete(ulong decal) => new() { ["op"] = "delete", ["decal"] = decal };
    /// <summary>decal-outline: the source alone, or with the groups (no groupKey: decoded as a create), params and placement of the
    /// edit, so the outline is the derivation's (offset, plate).</summary>
    public static JsonObject Outline(DecalTextSource source, IReadOnlyList<DecalGroupSpec>? groups = null, JsonObject? parameters = null, DecalProjectionPlacement? placement = null)
    {
        var o = new JsonObject { ["source"] = source.ToJson() };
        if (groups is null || parameters is null) return o;
        var a = new JsonArray();
        foreach (var g in groups) a.Add((g with { GroupKey = null }).ToJson());
        o["groups"] = a;
        o["params"] = parameters.DeepClone();
        o["placement"] = placement?.ToJson() ?? new JsonObject { ["kind"] = "standalone" };
        return o;
    }
    public static JsonObject Convert(int objectIndex, ulong part, string fontPath) =>
        new() { ["op"] = "convert", ["object"] = objectIndex, ["part"] = part, ["fontPath"] = fontPath };
    private static JsonArray Groups(IReadOnlyList<DecalGroupSpec> groups) { var a = new JsonArray(); foreach (var g in groups) a.Add(g.ToJson()); return a; }

    public static JsonObject ForModel(JsonObject edit, string ownedPath) { var o = (JsonObject)edit.DeepClone(); o["ownedPath"] = ownedPath; return o; }

    /// <summary>Project mode: exactly the five binding fields, plateId and the edit with object → objectId.</summary>
    public static JsonObject ForProject(JsonObject edit, Guid sessionId, Guid authorityId, ulong nativeRevision, long expectedSceneRevision, long publishedSceneRevision,
        ulong plateId, ulong? objectId)
    {
        var e = (JsonObject)edit.DeepClone();
        e.Remove("ownedPath");
        if (e.Remove("object") && objectId is null) throw new ArgumentException("The project edit names an object without its identity.", nameof(objectId));
        if (objectId is { } id && edit.ContainsKey("object")) e["objectId"] = id;
        return new()
        {
            ["sessionId"] = sessionId.ToString(), ["authorityId"] = authorityId.ToString(), ["expectedNativeRevision"] = nativeRevision,
            ["expectedSceneRevision"] = expectedSceneRevision, ["publishedSceneRevision"] = publishedSceneRevision, ["plateId"] = plateId, ["edit"] = e,
        };
    }
}

// ---- read back ----

public sealed record DecalStoredSource(string Kind, string? Text, string? FontFile, string? FontSha256, IReadOnlyDictionary<string, string> Layout);
public sealed record DecalGroupInfo(int GroupKey, int Filament, string Effect);
public sealed record DecalWarningInfo(string Code, int Count, double? ClippedPercent = null);
public sealed record DecalPartInfo(ulong Part, int Seq);
public sealed record DecalInfo(ulong Decal, string Key, DecalStoredSource Source, IReadOnlyList<DecalGroupInfo> Groups,
    IReadOnlyDictionary<string, string> Params, DecalProjectionPlacement? Projection, double[]? Bounds,
    IReadOnlyList<DecalWarningInfo> Warnings, IReadOnlyList<DecalPartInfo> Parts)
{
    /// <summary>The stored outline (decal-list outlines: true); null when not asked for or not computable.</summary>
    public DecalOutline? Outline { get; init; }
    public bool IsSvg => Source.Kind == "svg";
    public DecalGroupInfo? MainGroup => Groups.FirstOrDefault(g => g.Effect != DecalProtocol.Plate);
}
/// <summary>One object of decal-list: Object (model index) or ObjectId (project entity).</summary>
public sealed record DecalObjectInfo(int? Object, ulong? ObjectId, string? Status, string? Message, string? FailedDecal,
    IReadOnlyList<DecalInfo> Decals, IReadOnlyList<ulong> OrphanParts)
{
    public bool Failed => Status == "Failed";
    public bool NeedsConfirmation => Status == "NeedsConfirmation";
    public IEnumerable<ulong> DerivedParts => Decals.SelectMany(d => d.Parts.Select(p => p.Part)).Concat(OrphanParts);
}

public static class DecalRead
{
    public static IReadOnlyList<DecalObjectInfo> List(JsonElement data)
    {
        var objects = new List<DecalObjectInfo>();
        foreach (var o in data.GetProperty("objects").EnumerateArray())
        {
            var decals = o.GetProperty("decals").EnumerateArray().Select(Decal).ToArray();
            objects.Add(new(o.TryGetProperty("object", out var oi) ? oi.GetInt32() : null, o.TryGetProperty("objectId", out var id) ? id.GetUInt64() : null,
                Str(o, "status"), Str(o, "message"), Str(o, "failedDecal"), decals,
                o.GetProperty("orphanParts").EnumerateArray().Select(x => x.GetUInt64()).ToArray()));
        }
        return objects;
    }

    private static DecalInfo Decal(JsonElement d)
    {
        var s = d.GetProperty("source");
        var source = new DecalStoredSource(s.GetProperty("kind").GetString()!, Str(s, "text"), Str(s, "fontFile"), Str(s, "fontSha256"),
            s.TryGetProperty("layout", out var layout) ? Map(layout) : new Dictionary<string, string>());
        var groups = d.GetProperty("groups").EnumerateArray().Select(g => new DecalGroupInfo(g.GetProperty("groupKey").GetInt32(),
            g.GetProperty("filament").GetInt32(), g.GetProperty("effect").GetString()!)).ToArray();
        var p = d.GetProperty("placement");
        DecalProjectionPlacement? projection = null;
        if (p.GetProperty("kind").GetString() == "projection")
        {
            var lin = Doubles(p.GetProperty("lin")); var off = Doubles(p.GetProperty("off"));
            projection = new(DecalVector.From(Doubles(p.GetProperty("centre"))), DecalVector.From(Doubles(p.GetProperty("dir"))), DecalVector.From(Doubles(p.GetProperty("up"))),
                p.GetProperty("perspective").GetBoolean(), p.GetProperty("eyeDistance").GetDouble(), lin[0], lin[1], lin[2], lin[3], off[0], off[1]);
        }
        var bounds = d.TryGetProperty("bounds", out var b) && b.ValueKind == JsonValueKind.Array ? Doubles(b) : null;
        return new(d.GetProperty("decal").GetUInt64(), d.GetProperty("key").GetString()!, source, groups, Map(d.GetProperty("params")), projection, bounds,
            d.GetProperty("warnings").EnumerateArray().Select(Warning).ToArray(),
            d.GetProperty("parts").EnumerateArray().Select(x => new DecalPartInfo(x.GetProperty("part").GetUInt64(), x.GetProperty("seq").GetInt32())).ToArray())
        {
            Outline = d.TryGetProperty("outline", out var outline) && outline.ValueKind == JsonValueKind.Array ? new(bounds, OutlineGroups(outline)) : null,
        };
    }

    /// <summary>decal-outline data <c>{bounds, groups}</c>.</summary>
    public static DecalOutline Outline(JsonElement data) =>
        new(data.TryGetProperty("bounds", out var b) && b.ValueKind == JsonValueKind.Array ? Doubles(b) : null, OutlineGroups(data.GetProperty("groups")));

    private static IReadOnlyList<IReadOnlyList<DecalOutlinePolygon>> OutlineGroups(JsonElement groups) => groups.EnumerateArray()
        .Select(g => (IReadOnlyList<DecalOutlinePolygon>)g.GetProperty("polygons").EnumerateArray()
            .Select(p => new DecalOutlinePolygon(Doubles(p.GetProperty("contour")), p.GetProperty("holes").EnumerateArray().Select(Doubles).ToArray())).ToArray())
        .ToArray();

    public static IReadOnlyList<DecalWarningInfo> Warnings(JsonElement? reply) =>
        reply is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array
            ? w.EnumerateArray().Select(Warning).ToArray() : [];

    private static DecalWarningInfo Warning(JsonElement x) => new(x.GetProperty("code").GetString()!, x.GetProperty("count").GetInt32(),
        x.TryGetProperty("clippedPercent", out var pct) && pct.ValueKind == JsonValueKind.Number ? pct.GetDouble() : null);

    public static IReadOnlyList<DecalTextPart> Inspect(JsonElement data) => data.GetProperty("parts").EnumerateArray().Select(p =>
    {
        DecalFontDescriptor? font = p.TryGetProperty("font", out var f) && f.ValueKind == JsonValueKind.Object
            ? new(Str(f, "descriptor"), Str(f, "type"), Str(f, "family"), Str(f, "face_name"), Str(f, "style"), Str(f, "weight")) : null;
        DecalCompare? compare = null;
        if (p.TryGetProperty("compare", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            var volume = c.GetProperty("volume"); var bounds = c.GetProperty("bounds");
            compare = new(c.GetProperty("result").GetString()!, Str(c, "fontCheck"),
                c.TryGetProperty("differencePercent", out var dp) && dp.ValueKind == JsonValueKind.Number ? dp.GetDouble() : null,
                Num(volume, "old"), Num(volume, "new"), Box(bounds, "old"), Box(bounds, "new"));
        }
        return new DecalTextPart(p.GetProperty("part").GetUInt64(), Str(p, "kind"), p.GetProperty("convertible").GetBoolean(), Str(p, "reason"), Str(p, "text"),
            font, Str(p, "placement"), Str(p, "effect"), p.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()!).ToArray(), compare);
    }).ToArray();

    private static string? Str(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static double? Num(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    private static double[]? Box(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? Doubles(v) : null;
    private static double[] Doubles(JsonElement a) => a.EnumerateArray().Select(x => x.GetDouble()).ToArray();
    private static Dictionary<string, string> Map(JsonElement o) => o.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal);
}

public sealed record DecalOutlinePolygon(double[] Contour, IReadOnlyList<double[]> Holes);
/// <summary>The compiled outline's graphic bounds and, per group in the decal's group order, the 2D region the derivation uses
/// (offset and later-over-earlier applied; a plate group holds the plate).</summary>
public sealed record DecalOutline(double[]? Bounds, IReadOnlyList<IReadOnlyList<DecalOutlinePolygon>> Groups);

public sealed record DecalFontDescriptor(string? Descriptor, string? Type, string? Family, string? FaceName, string? Style, string? Weight);
/// <summary>Volumes in mm³; bounds [minX, minY, minZ, maxX, maxY, maxZ] in world mm.</summary>
public sealed record DecalCompare(string Result, string? FontCheck, double? DifferencePercent, double? OldVolume, double? NewVolume, double[]? OldBounds, double[]? NewBounds);
public sealed record DecalTextPart(ulong Part, string? Kind, bool Convertible, string? Reason, string? Text, DecalFontDescriptor? Font, string? Placement,
    string? Effect, IReadOnlyList<string> Warnings, DecalCompare? Compare);
