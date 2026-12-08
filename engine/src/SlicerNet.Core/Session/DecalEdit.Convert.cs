using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Text;

using XmlText = SlicerNet.Core.Mdl.ThreeMf.Write.XmlText;

namespace SlicerNet.Core.Session;

/// <summary>
/// 旧文字零件的文字设置（读法照原版 <c>TextConfigurationSerialization::read</c> / <c>read_old</c> / <c>read_emboss_shape</c>〔Lix bbs_3mf.cpp〕）：
/// 文字、字体描述（只供应用找字体）、排版表、逐字贴面、shape 的字形缩放、深度（shape 为 0 时取 10；旧格式取 text 上的值）、贴表面、<c>fix_3mf_tr</c>（F）。
/// </summary>
internal sealed record EmbossTextInfo(
    string Content,
    string? StyleName,
    string? Descriptor,
    string? DescriptorType,
    string? Family,
    string? FaceName,
    string? Style,
    string? Weight,
    ImmutableSortedDictionary<string, string> Layout,
    bool PerGlyph,
    double? Scale,
    double Depth,
    bool UseSurface,
    Affine34 Fix);

/// <summary>一个透传零件的分析：零件下标、种类（text / svg / other）、不能转换的原因码（可转换为 null）、文字设置、放置（独立 / 投影）、效果（凸起 / 刻槽）、文字坐标系 → 物体 T = V · F⁻¹。</summary>
internal sealed record TextPartAnalysis(int Volume, string Kind, string? Reason, EmbossTextInfo? Text, bool Standalone, bool Engrave, Affine34 Frame);

/// <summary>转换前后的对比：体积（mm³）、第一个实例的世界包围盒、字体核对结果与对称差占比（%）。</summary>
internal sealed record ConvertCompare(double OldVolume, double NewVolume, double[] OldBounds, double[]? NewBounds, string FontCheck, double? DifferencePercent);

/// <summary>转换的结果：成功时 <see cref="SessionOutcome.State"/> 为候选状态；失败时 <see cref="Code"/> 为 inspect 用的原因码。</summary>
internal sealed record ConvertResult(SessionOutcome Outcome, string? Code, ConvertCompare? Compare);

public static partial class DecalEdit
{
    public const string NotConvertibleMessage = "This text part cannot be converted: ";
    public const string FontMismatchMessage = "The selected font does not reproduce this text; restore the original font.";
    public const string CoverageMessage = "The host does not cover this surface text enough to verify the font.";
    public const string SurfaceMessage = "Conversion would place the text on a different surface.";

    /// <summary>贴表面文字的字体核对：宿主投影区至少覆盖旧网格投影的这一比例。</summary>
    private const double MinCoverage = 0.95;

    /// <summary>字体核对的对称差上限（占参考投影面积）。</summary>
    private const double MaxDifference = 0.005;

    /// <summary>投影轮廓的整数单位（mm，10 nm，同 <see cref="DecalSolid"/>）。</summary>
    private const double ProjectionUnit = 1e-5;

    private static readonly string[] TextAttributes =
    [
        "text", "style_name", "font_descriptor", "font_descriptor_type", "char_gap", "line_gap", "line_height", "boldness", "skew", "per_glyph", "horizontal",
        "vertical", "collection", "family", "face_name", "style", "weight", "transform", "use_surface", "depth",
    ];

    private static readonly string[] ShapeAttributes = ["scale", "unhealed", "depth", "use_surface", "transform", "filepath", "filepath3mf"];

    private static readonly string[] DescriptorTypes = ["file_name", "wxFontDescriptor_Windows", "wxFontDescriptor_Linux", "wxFontDescriptor_MacOsX"];

    /// <summary>
    /// convert 的载荷：<c>{op:"convert", object, part, fontPath, params?, ownedPath}</c>；<c>params</c> 只收 <c>minWall</c>（0–3）与 <c>edge</c>（0.01–0.2）。
    /// 不合时 null（InvalidArgument）。字体的可读性在目标检查之后查。
    /// </summary>
    private static DecalEditRequest? DecodeConvert(JsonElement p, string owned, out string? error)
    {
        error = "Decal convert requires object, part, an absolute fontPath and optional params {minWall, edge}.";
        foreach (string absent in (string[])["decal", "source", "groups", "placement"])
        {
            if (p.TryGetProperty(absent, out _))
            {
                return null;
            }
        }

        if (!p.TryGetProperty("object", out JsonElement o) || o.ValueKind != JsonValueKind.Number || !o.TryGetUInt32(out uint oi)
            || !p.TryGetProperty("part", out JsonElement pv) || pv.ValueKind != JsonValueKind.Number || !pv.TryGetUInt64(out ulong part)
            || !p.TryGetProperty("fontPath", out JsonElement fv) || Str(fv) is not { Length: > 0 and <= 4096 } font || !Path.IsPathFullyQualified(font)
            || font.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        ImmutableSortedDictionary<string, string> parameters = DecalGuards.EmptyMap;
        if (p.TryGetProperty("params", out JsonElement prm))
        {
            if (prm.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (JsonProperty f in prm.EnumerateObject())
            {
                (double min, double max) = f.Name switch
                {
                    "minWall" => (DecalSolid.MinWallMin, DecalSolid.MinWallMax),
                    "edge" => (DecalPainter.MinEdge, DecalPainter.MaxEdge),
                    _ => (double.NaN, double.NaN),
                };
                if (double.IsNaN(min) || parameters.ContainsKey(f.Name) || f.Value.ValueKind != JsonValueKind.Number || !f.Value.TryGetDouble(out double x)
                    || !double.IsFinite(x) || x < min || x > max)
                {
                    return null;
                }

                parameters = parameters.Add(f.Name, XmlText.Number(x));
            }
        }

        error = null;
        return new DecalEditRequest(DecalEditOp.Convert, (int)Math.Min(oi, int.MaxValue), null, null, [], parameters, owned) { PartId = part, FontPath = font };
    }

    private static SessionOutcome ConvertPart(DocumentState current, DecalEditRequest r, PlateLayout? layout, System.Threading.CancellationToken cancel)
    {
        if (r.ObjectIndex is not int target || target < 0 || target >= current.Objects.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", "Decal target outside model");
        }

        DocumentObject obj = current.Objects[target];
        int vi = PartIndex(obj, r.PartId);
        if (vi < 0)
        {
            return SessionOutcome.Fail("InvalidArgument", "Text part is not in this object");
        }

        foreach (int? plate in InstanceTransformEdit.Membership(current.Objects, layout)[target])
        {
            if (InstanceTransformEdit.IsLocked(current, layout, plate))
            {
                return SessionOutcome.Fail("InvalidArgument", "Objects on a locked plate cannot be edited");
            }
        }

        if (obj.Manifest is { Status: DecalStatus.NeedsConfirmation })
        {
            return SessionOutcome.Fail("InvalidArgument", DecalGuards.ConfirmFirstMessage);
        }

        TextPartAnalysis a = Analyze(obj, vi);
        if (a.Reason is { } reason)
        {
            return SessionOutcome.Fail("Unsupported", NotConvertibleMessage + reason);
        }

        if (ReadFont(r.FontPath!, out string? unreadable) is not { } font)
        {
            return SessionOutcome.Fail("InvalidArgument", unreadable!);
        }

        return BuildConversion(current, target, a, font, Path.GetFileName(r.FontPath!), r.Params, layout, inspect: false, cancel).Outcome;
    }

    /// <summary>对象里 volume_id 为 <paramref name="part"/> 的零件下标；没有为 −1。</summary>
    internal static int PartIndex(DocumentObject o, ulong? part)
    {
        for (int i = 0; i < o.Volumes.Length; i++)
        {
            if (o.Volumes[i].Id == part)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// 编译与字体核对 → 换零件、刷新、带配置 → 落点与位置核对 → 保持各实例最低点、不进锁定盘。<paramref name="inspect"/> 时不在第一个失败处停下，
    /// 尽量算出对比（只读，结果状态不用）。
    /// </summary>
    internal static ConvertResult BuildConversion(DocumentState current, int target, TextPartAnalysis a, byte[] font, string fontFile,
        ImmutableSortedDictionary<string, string> extra, PlateLayout? layout, bool inspect, System.Threading.CancellationToken cancel = default)
    {
        DocumentObject obj = current.Objects[target];
        DocumentVolume old = obj.Volumes[a.Volume];
        EmbossTextInfo t = a.Text!;
        double[] oldBounds = Bounds(obj.Instances[0].Transform, [old]);
        double oldVolume = Math.Abs(Volume(obj.Instances[0].Transform, old));
        ConvertCompare Partial(string check, double? percent) => new(oldVolume, 0, oldBounds, null, check, percent);

        if (DecalTextLayout.CollectionError(font, t.Layout) is { } collection)
        {
            return new ConvertResult(SessionOutcome.Fail("ImportFailed", collection), "font-outline", Partial("font-outline", null));
        }

        TextOutline outline;
        try
        {
            outline = TextShape.Outline(font, t.Content, DecalTextLayout.Prop(t.Layout));
        }
        catch (TextToolsException e)
        {
            return new ConvertResult(SessionOutcome.Fail("ImportFailed", e.Message), "font-outline", Partial("font-outline", null));
        }

        double zLen = Length(a.Frame.A02, a.Frame.A12, a.Frame.A22);
        double amount = t.Depth * zLen;
        (bool fontOk, string fontCheck, double? percent) = FontCheck(obj, a, outline);
        SessionOutcome? failed = fontOk ? null
            : SessionOutcome.Fail("ImportFailed", fontCheck == "host-coverage" ? CoverageMessage : fontCheck == "native" ? DecalSolid.NativeMessage : FontMismatchMessage);
        string? failedCode = fontOk ? null : fontCheck;
        if (failed is not null && !inspect)
        {
            return new ConvertResult(failed, failedCode, Partial(fontCheck, percent));
        }

        int objectExtruder = Math.Max(1, Extruder(obj.Config));
        int own = Extruder(old.Config);
        int filament = a.Engrave ? objectExtruder : own > 0 ? own : objectExtruder;
        string effect = a.Engrave ? DecalGroups.Engrave : DecalGroups.Raise;
        DecalGroup group = Compile(outline, filament, effect);
        var source = new DecalSource(DecalSourceKind.Text, t.Content, fontFile, System.Convert.ToHexStringLower(SHA256.HashData(font)), t.Layout);
        ulong next = current.NextId;
        var key = Guid.NewGuid();
        string amountText = XmlText.Number(amount);
        DocumentObject edited;
        DecalPlacement placement;
        ImmutableSortedDictionary<string, string> parameters;
        if (a.Standalone)
        {
            // 独立：只有 height 的形式（与平面文字逐顶点相同）；实例变换改为 Iᵢ · T′ · Tr(c)，T′ 为 z 归一后的 T，c 为派生网格的居中量。
            placement = new DecalPlacement(DecalPlacementKind.Standalone);
            parameters = DecalGuards.EmptyMap.Add("height", amountText);
            EmbossMesh raw = TextShape.Extrude(outline, amount);
            double[] coords = new double[raw.Vertices.Length];
            for (int i = 0; i < coords.Length; i++)
            {
                coords[i] = raw.Vertices[i];
            }

            (_, double cx, double cy, double cz) = DocumentImport.NormalizeToFixedPoint(coords, raw.Triangles);
            Affine34 f = a.Frame with { A02 = a.Frame.A02 / zLen, A12 = a.Frame.A12 / zLen, A22 = a.Frame.A22 / zLen };
            Affine34 centre = Affine34.Identity with { A03 = cx, A13 = cy, A23 = cz };
            ImmutableArray<DocumentInstance>.Builder instances = obj.Instances.ToBuilder();
            for (int k = 0; k < instances.Count; k++)
            {
                instances[k] = instances[k] with { Transform = instances[k].Transform.Then(f).Then(centre) };
            }

            ImmutableSortedDictionary<string, string> objConfig = own > 0 ? obj.Config.SetItem("extruder", own.ToString(CultureInfo.InvariantCulture)) : obj.Config;
            edited = obj with { Volumes = obj.Volumes.RemoveAt(a.Volume), Instances = instances.ToImmutable(), Config = objConfig };
        }
        else
        {
            // 投影：Centre = o，Dir = z/|z|，Up = y，平行；L = [[r·x, r·y], [Up·x, Up·y]]，Off = L·(cx, cy)。
            var raw = new DecalProjection(new DecalVec(a.Frame.A03, a.Frame.A13, a.Frame.A23), new DecalVec(a.Frame.A02, a.Frame.A12, a.Frame.A22),
                new DecalVec(a.Frame.A01, a.Frame.A11, a.Frame.A21), false, 0, 1, 0, 0, 1, 0, 0);
            DecalProjection? normal = DecalProjection.Normalize(raw, out _);
            (double gx, double gy) = DecalPainter.GraphicCentre(new DocumentDecal(0, key, source, [group], new DecalPlacement(DecalPlacementKind.Standalone), DecalGuards.EmptyMap));
            if (normal is null)
            {
                return new ConvertResult(SessionOutcome.Fail("Unsupported", NotConvertibleMessage + "frame"), "frame", Partial(fontCheck, percent));
            }

            DecalVec r = normal.Up.Cross(normal.Dir).Normalized();
            var x = new DecalVec(a.Frame.A00, a.Frame.A10, a.Frame.A20);
            var y = new DecalVec(a.Frame.A01, a.Frame.A11, a.Frame.A21);
            double l00 = r.Dot(x), l01 = r.Dot(y), l10 = normal.Up.Dot(x), l11 = normal.Up.Dot(y);
            DecalProjection? projection = DecalProjection.Normalize(normal with
            {
                L00 = l00,
                L01 = l01,
                L10 = l10,
                L11 = l11,
                OffX = (l00 * gx) + (l01 * gy),
                OffY = (l10 * gx) + (l11 * gy),
            }, out _);
            if (projection is null)
            {
                return new ConvertResult(SessionOutcome.Fail("Unsupported", NotConvertibleMessage + "frame"), "frame", Partial(fontCheck, percent));
            }

            placement = new DecalPlacement(DecalPlacementKind.Projection) { Projection = projection };
            parameters = DecalGuards.EmptyMap.Add("profile", "straight");
            parameters = a.Engrave ? parameters.Add("depth", amountText) : parameters.Add("height", amountText).Add("top", t.UseSurface ? "follow" : "flat");
            foreach (KeyValuePair<string, string> kv in extra)
            {
                parameters = parameters.SetItem(kv.Key, kv.Value);
            }

            edited = obj with { Volumes = obj.Volumes.RemoveAt(a.Volume) };
        }

        if (Identities(null, [group], out string? identity) is not { } groups)
        {
            return new ConvertResult(SessionOutcome.Fail("InvalidArgument", identity!), "derive-failed", Partial(fontCheck, percent));
        }

        var decal = new DocumentDecal(next++, key, source, groups.Groups, placement, parameters) { NextGroupKey = groups.Next };
        if (SolidRefusal(decal) is { } refused)
        {
            return new ConvertResult(refused, "derive-failed", Partial(fontCheck, percent));
        }

        edited = edited with { Decals = edited.Decals.Add(decal) };
        DocumentState refreshed = DecalDerivation.RefreshCancellable(current with { Objects = current.Objects.SetItem(target, edited), NextId = next }, cancel);
        DocumentObject built = refreshed.Objects[target];
        if (built.Manifest is not { Status: DecalStatus.Ok })
        {
            return new ConvertResult(SessionOutcome.Fail("ImportFailed", built.Manifest?.Message ?? "Decal could not be generated"), "derive-failed", Partial(fontCheck, percent));
        }

        int main = a.Engrave ? DecalSolid.EngraveSeq : 0;
        ImmutableArray<DocumentVolume>.Builder volumes = built.Volumes.ToBuilder();
        var mine = new List<DocumentVolume>();
        for (int k = 0; k < volumes.Count; k++)
        {
            if (volumes[k].Derived is not { } origin || origin.DecalKey != key)
            {
                continue;
            }

            if (origin.Seq == main)
            {
                ImmutableSortedDictionary<string, string> config = a.Standalone ? old.Config.Remove("extruder") : old.Config;
                ImmutableSortedDictionary<string, string> exact = a.Standalone ? old.Exact.Remove("extruder") : old.Exact;
                volumes[k] = volumes[k] with { Config = config, Exact = exact };
            }

            mine.Add(volumes[k]);
        }

        built = built with { Volumes = volumes.MoveToImmutable() };
        refreshed = refreshed with { Objects = refreshed.Objects.SetItem(target, built) };
        double[] newBounds = Bounds(built.Instances[0].Transform, mine);
        double newVolume = 0;
        foreach (DocumentVolume v in mine)
        {
            newVolume += Math.Abs(Volume(built.Instances[0].Transform, v));
        }

        var compare = new ConvertCompare(oldVolume, newVolume, oldBounds, newBounds, fontCheck, percent);
        if (failed is not null)
        {
            return new ConvertResult(failed, failedCode, compare);
        }

        if (!a.Standalone && !Landed(refreshed, target, key).Succeeded)
        {
            return new ConvertResult(SessionOutcome.Fail("InvalidArgument", LandMessage), "no-landing", compare);
        }

        double tolerance = Math.Max(1, amount);
        for (int k = 0; k < obj.Instances.Length; k++)
        {
            double[] was = Bounds(obj.Instances[k].Transform, [old]);
            double[] now = Bounds(built.Instances[k].Transform, mine);
            double dx = ((was[0] + was[3]) / 2) - ((now[0] + now[3]) / 2);
            double dy = ((was[1] + was[4]) / 2) - ((now[1] + now[4]) / 2);
            double dz = ((was[2] + was[5]) / 2) - ((now[2] + now[5]) / 2);
            if (!(Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz)) <= tolerance))
            {
                return new ConvertResult(SessionOutcome.Fail("ImportFailed", SurfaceMessage), "position", compare);
            }
        }

        SessionOutcome grounded = Grounded(SessionOutcome.Ok(refreshed), current, target, obj, layout);
        return new ConvertResult(grounded, grounded.Succeeded ? null : "locked-result", compare);
    }

    private static int Extruder(ImmutableSortedDictionary<string, string> config) =>
        config.TryGetValue("extruder", out string? v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d)
            ? (int)Math.Clamp(d, int.MinValue, int.MaxValue) : 0;

    internal static TextPartAnalysis Analyze(DocumentObject o, int vi)
    {
        DocumentVolume v = o.Volumes[vi];
        bool standalone = o.Volumes.Length == 1 && v.Type == DocumentVolumeType.ModelPart;
        bool engrave = v.Type == DocumentVolumeType.NegativeVolume;
        ImmutableArray<string> elements = v.Emboss?.Elements ?? [];
        int texts = 0, shapes = 0;
        bool svg = false;
        foreach (string e in elements)
        {
            string name = ElementName(e);
            texts += name == "slic3rpe:text" ? 1 : 0;
            shapes += name == "slic3rpe:shape" ? 1 : 0;
            svg |= name == "slic3rpe:shape" && EmbossXml.Attributes(e).Any(x => x.Name is "filepath" or "filepath3mf");
        }

        string kind = texts > 0 ? "text" : shapes > 0 ? "svg" : "other";
        TextPartAnalysis Refuse(string reason, EmbossTextInfo? info = null, Affine34? frame = null) =>
            new(vi, kind, reason, info, standalone, engrave, frame ?? Affine34.Identity);

        if (texts == 0)
        {
            return Refuse("not-text");
        }

        if (texts > 1 || shapes > 1)
        {
            return Refuse("duplicate-element");
        }

        if (svg)
        {
            return Refuse("not-text");
        }

        SortedDictionary<string, string>? text = null, shape = null;
        bool range = false;
        foreach (string e in elements)
        {
            if (ParseFragment(e) is not { } parsed)
            {
                return Refuse("unknown-attribute");
            }

            if (parsed.Name == "slic3rpe:text")
            {
                text = parsed.Attributes;
            }
            else if (parsed.Name == "slic3rpe:shape")
            {
                shape = parsed.Attributes;
            }
        }

        if (text is null || ReadText(text, shape, out range) is not { } info)
        {
            return Refuse(text is not null && range ? "range" : "unknown-attribute");
        }

        if (info.PerGlyph)
        {
            return Refuse("per-glyph", info);
        }

        if (v.Type is not (DocumentVolumeType.ModelPart or DocumentVolumeType.NegativeVolume))
        {
            return Refuse("volume-type", info);
        }

        if (string.IsNullOrWhiteSpace(info.Content))
        {
            return Refuse("empty-text", info);
        }

        Affine34 fixInverse = ProjectTransform.Inverse(info.Fix);
        Affine34 frame = v.Transform.Then(fixInverse);
        double xl = Length(frame.A00, frame.A10, frame.A20), yl = Length(frame.A01, frame.A11, frame.A21), zl = Length(frame.A02, frame.A12, frame.A22);
        float size = float.Parse(info.Layout[DecalTextLayout.Size], CultureInfo.InvariantCulture);
        double amount = info.Depth * zl;
        if (size < 1 || size > 500 || !(amount >= DecalDeriver.MinHeight && amount <= DecalDeriver.MaxHeight)
            || Encoding.UTF8.GetByteCount(info.Content) > 4096 || info.Content.Contains('\0', StringComparison.Ordinal))
        {
            return Refuse("range", info, frame);
        }

        double zx = ((frame.A02 * frame.A00) + (frame.A12 * frame.A10)) + (frame.A22 * frame.A20);
        double zy = ((frame.A02 * frame.A01) + (frame.A12 * frame.A11)) + (frame.A22 * frame.A21);
        if (!frame.IsFinite || !(xl >= 1e-9 && yl >= 1e-9 && zl >= 1e-9) || Math.Abs(zx / (zl * xl)) > 1e-6 || Math.Abs(zy / (zl * yl)) > 1e-6)
        {
            return Refuse("frame", info, frame);
        }

        if (!standalone)
        {
            bool host = false;
            for (int k = 0; k < o.Volumes.Length; k++)
            {
                host |= k != vi && DecalPainter.IsHost(o.Volumes[k]);
            }

            if (!host)
            {
                return Refuse("no-host", info, frame);
            }
        }

        return new TextPartAnalysis(vi, kind, null, info, standalone, engrave, frame);
    }

    // 元素原文的限定名（'<' 之后到空白、'/' 或 '>'）。
    private static string ElementName(string element)
    {
        int i = 1;
        while (i < element.Length && element[i] is not (' ' or '\t' or '\r' or '\n' or '/' or '>'))
        {
            i++;
        }

        return element.Length > 1 ? element[1..i] : string.Empty;
    }

    /// <summary>
    /// 片段解析：复用 <see cref="XmlReaderFactory.CreateWithSlic3rPrefix(TextReader, long, XmlNameTable, ConformanceLevel)"/> 的预绑定前缀（片段与本库写出的
    /// model_settings 都不声明 <c>slic3rpe</c>），属性值按 XML 规范化读出。解析异常、有子元素或文字内容、多于一个元素时 null。
    /// </summary>
    private static (string Name, SortedDictionary<string, string> Attributes)? ParseFragment(string element)
    {
        try
        {
            using XmlReader r = XmlReaderFactory.CreateWithSlic3rPrefix(new StringReader(element), 4L * 1024 * 1024, new NameTable(), ConformanceLevel.Fragment);
            if (r.MoveToContent() != XmlNodeType.Element)
            {
                return null;
            }

            string name = r.Name;
            var attributes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (r.MoveToFirstAttribute())
            {
                do
                {
                    if (r.NamespaceURI == "http://www.w3.org/2000/xmlns/")
                    {
                        continue; // 命名空间声明（就地声明 slic3rpe 或未用前缀，透传时已核过绑定）不是文字属性
                    }

                    if (!attributes.TryAdd(r.Name, r.Value))
                    {
                        return null;
                    }
                }
                while (r.MoveToNextAttribute());

                r.MoveToElement();
            }

            if (!r.IsEmptyElement)
            {
                int depth = r.Depth;
                while (r.Read() && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
                {
                    if (r.NodeType is not (XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
                    {
                        return null; // 子元素或文字内容
                    }
                }
            }

            while (r.Read())
            {
                if (r.NodeType is not (XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
                {
                    return null;
                }
            }

            return (name, attributes);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// 属性 → 文字设置（读法照原版 <c>read</c> / <c>read_old</c> / <c>read_emboss_shape</c>，缺省同原版）。属性名、描述类型、对齐不认识或数值不能完整解析时 null；
    /// 排版值超出 <see cref="DecalTextLayout"/> 的界限时 null 且 <paramref name="range"/> 为真。
    /// </summary>
    private static EmbossTextInfo? ReadText(SortedDictionary<string, string> text, SortedDictionary<string, string>? shape, out bool range)
    {
        range = false;
        if (text.Keys.Any(k => Array.IndexOf(TextAttributes, k) < 0) || (shape is not null && shape.Keys.Any(k => Array.IndexOf(ShapeAttributes, k) < 0)))
        {
            return null;
        }

        string? Str(string key) => text.TryGetValue(key, out string? s) && s.Length > 0 ? s : null;
        string? type = Str("font_descriptor_type");
        if (type is null || Array.IndexOf(DescriptorTypes, type) < 0)
        {
            return null;
        }

        if (!Int(text, "char_gap", out int charGap) || !Int(text, "line_gap", out int lineGap) || !Int(text, "per_glyph", out int perGlyph)
            || !Int(text, "collection", out int collection) || !Float(text, "line_height", out double lineHeight) || !Float(text, "boldness", out double boldness)
            || !Float(text, "skew", out double skew) || Align(text, "horizontal", ["left", "center", "right"]) is not { } h
            || Align(text, "vertical", ["top", "middle", "bottom"]) is not { } va)
        {
            return null;
        }

        // 旧格式（只有 text）：transform / use_surface / depth 取 text 上的；有 shape 时取 shape 的（depth 为 0 取 10）。
        SortedDictionary<string, string> projection = shape ?? text;
        if (!Int(projection, "use_surface", out int useSurface) || !Float(projection, "depth", out double depth) || !Matrix(projection, out Affine34 fix)
            || (shape is not null && (!Float(shape, "scale", out _) || !Int(shape, "unhealed", out _))))
        {
            return null;
        }

        if (shape is not null && Math.Abs(depth) < 1e-4)
        {
            depth = 10;
        }

        double? scale = shape is not null && shape.ContainsKey("scale") && Float(shape, "scale", out double sc) ? sc : null;

        ImmutableSortedDictionary<string, string> layout = DecalGuards.EmptyMap.Add(DecalTextLayout.Size, XmlText.Number((float)lineHeight));
        if (charGap != 0)
        {
            layout = layout.Add(DecalTextLayout.CharGap, XmlText.Number(charGap));
        }

        if (lineGap != 0)
        {
            layout = layout.Add(DecalTextLayout.LineGap, XmlText.Number(lineGap));
        }

        if (Math.Abs((float)boldness) > float.Epsilon)
        {
            layout = layout.Add(DecalTextLayout.Boldness, XmlText.Number((float)boldness));
        }

        if (Math.Abs((float)skew) > float.Epsilon)
        {
            layout = layout.Add(DecalTextLayout.Skew, XmlText.Number((float)skew));
        }

        layout = h == "center" ? layout : layout.Add(DecalTextLayout.AlignH, h);
        layout = va == "middle" ? layout : layout.Add(DecalTextLayout.AlignV, va);
        if (collection > 0)
        {
            layout = layout.Add(DecalTextLayout.Collection, XmlText.Number(collection));
        }

        if (charGap is < -20000 or > 20000 || lineGap is < -20000 or > 20000 || Math.Abs(boldness) > 5e5 || Math.Abs(skew) > 100) // 不用 Math.Abs(int)：int.MinValue 会溢出
        {
            range = true;
            return null;
        }

        return new EmbossTextInfo(text.GetValueOrDefault("text", string.Empty), Str("style_name"), Str("font_descriptor"), type, Str("family"), Str("face_name"),
            Str("style"), Str("weight"), layout, perGlyph == 1, scale, depth, useSurface == 1, fix);
    }

    // 整数属性：缺省为 0；有值时须完整解析。
    private static bool Int(SortedDictionary<string, string> a, string key, out int value)
    {
        value = 0;
        return !a.TryGetValue(key, out string? s) || int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    // 浮点属性：缺省为 0；有值时须完整解析为有限数。
    private static bool Float(SortedDictionary<string, string> a, string key, out double value)
    {
        value = 0;
        return !a.TryGetValue(key, out string? s) || (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value));
    }

    private static string? Align(SortedDictionary<string, string> a, string key, string[] names)
    {
        if (!a.TryGetValue(key, out string? s) || s.Length == 0)
        {
            return names[1];
        }

        return Array.IndexOf(names, s) >= 0 ? s : s is "0" or "1" or "2" ? names[s[0] - '0'] : null;
    }

    // transform：缺省为单位阵；有值时须恰为 12 个数（3MF 列主序 m00 m10 m20 m01 … m23，同 bbs_get_transform_from_3mf_specs_string）。
    private static bool Matrix(SortedDictionary<string, string> a, out Affine34 m)
    {
        m = Affine34.Identity;
        if (!a.TryGetValue("transform", out string? s))
        {
            return true;
        }

        string[] parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var v = new double[12];
        if (parts.Length != 12)
        {
            return false;
        }

        for (int i = 0; i < 12; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !double.IsFinite(v[i]))
            {
                return false;
            }
        }

        m = new Affine34(v[0], v[3], v[6], v[9], v[1], v[4], v[7], v[10], v[2], v[5], v[8], v[11]);
        return true;
    }

    // ---- 字体核对 ----

    /// <summary>
    /// 字形轮廓核对：候选字体的参考网格（同一生成路径 <see cref="TextShape.Extrude"/>）与旧网格（经 F 变到文字坐标系）在 XY 平面上的投影轮廓求对称差；
    /// 贴表面文字先用宿主投影区 C 同时裁剪两者（C 覆盖旧投影不足 95% 即"host-coverage"）。通过：对称差 ≤ 0.5% 参考面积且 shape 的 <c>scale</c> 相同。
    /// 返回（通过、结果码 <c>pass</c> / <c>font-mismatch</c> / <c>host-coverage</c> / <c>native</c>、对称差占比 %）。
    /// </summary>
    private static (bool Pass, string Code, double? Percent) FontCheck(DocumentObject o, TextPartAnalysis a, TextOutline outline)
    {
        if (!Geo.Region.Clipper.NativeClipper.Enabled)
        {
            return (false, "native", null);
        }

        EmbossTextInfo t = a.Text!;
        DocumentVolume old = o.Volumes[a.Volume];
        EmbossMesh reference = TextShape.Extrude(outline, t.Depth);
        double[] refCoords = new double[reference.Vertices.Length];
        for (int i = 0; i < refCoords.Length; i++)
        {
            refCoords[i] = reference.Vertices[i];
        }

        PolygonSet refSet = Project(refCoords, reference.Triangles, Affine34.Identity, null);
        PolygonSet oldSet = Project(old.Mesh.CoordinatesMm, old.Mesh.Triangles, t.Fix, null);
        var options = default(RegionOptions);
        if (t.UseSurface)
        {
            (long x0, long y0, long x1, long y1) = Box(oldSet);
            long pad = Units(1);
            var window = (x0 - pad, y0 - pad, x1 + pad, y1 + pad);
            Affine34 toText = ProjectTransform.Inverse(a.Frame);
            var rings = new List<Point2[]>();
            for (int k = 0; k < o.Volumes.Length; k++)
            {
                if (k != a.Volume && DecalPainter.IsHost(o.Volumes[k]))
                {
                    Collect(o.Volumes[k].Mesh.CoordinatesMm, o.Volumes[k].Mesh.Triangles, toText.Then(o.Volumes[k].Transform), window, rings);
                }
            }

            PolygonSet c = rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, options);
            PolygonSet covered = RegionOps.Intersection(RingInput.FromSet(oldSet), FillRule.NonZero, RingInput.FromSet(c), FillRule.NonZero, options);
            if ((double)covered.Area2() < MinCoverage * (double)oldSet.Area2())
            {
                return (false, "host-coverage", null);
            }

            oldSet = covered;
            refSet = RegionOps.Intersection(RingInput.FromSet(refSet), FillRule.NonZero, RingInput.FromSet(c), FillRule.NonZero, options);
        }

        double refArea = (double)refSet.Area2();
        double delta = (double)RegionOps.Xor(RingInput.FromSet(oldSet), FillRule.NonZero, RingInput.FromSet(refSet), FillRule.NonZero, options).Area2();
        double? percent = refArea > 0 ? delta / refArea * 100 : null;
        bool scaleOk = t.Scale is not double s || Math.Abs(outline.Scale - s) <= 1e-6 * Math.Abs(s);
        bool pass = refArea > 0 && delta <= MaxDifference * refArea && scaleOk;
        return (pass, pass ? "pass" : "font-mismatch", percent);
    }

    // 网格经 m 变换后三角形在 XY 平面上的投影并集（三角形一律转成逆时针，退化的跳过）。
    private static PolygonSet Project(double[] c, int[] triangles, Affine34 m, (long, long, long, long)? window)
    {
        var rings = new List<Point2[]>(triangles.Length / 3);
        Collect(c, triangles, m, window, rings);
        return rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, default);
    }

    private static void Collect(double[] c, int[] triangles, Affine34 m, (long X0, long Y0, long X1, long Y1)? window, List<Point2[]> rings)
    {
        var p = new Point2[3];
        for (int t = 0; t + 2 < triangles.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                int i = triangles[t + k] * 3;
                (double x, double y, _) = m.Apply(c[i], c[i + 1], c[i + 2]);
                p[k] = new Point2(Units(x), Units(y));
            }

            if (window is { } w && (Math.Max(p[0].X, Math.Max(p[1].X, p[2].X)) < w.X0 || Math.Min(p[0].X, Math.Min(p[1].X, p[2].X)) > w.X1
                || Math.Max(p[0].Y, Math.Max(p[1].Y, p[2].Y)) < w.Y0 || Math.Min(p[0].Y, Math.Min(p[1].Y, p[2].Y)) > w.Y1))
            {
                continue;
            }

            Int128 area = ((Int128)(p[1].X - p[0].X) * (p[2].Y - p[0].Y)) - ((Int128)(p[1].Y - p[0].Y) * (p[2].X - p[0].X));
            if (area == 0)
            {
                continue;
            }

            rings.Add(area > 0 ? [p[0], p[1], p[2]] : [p[0], p[2], p[1]]);
        }
    }

    private static (long X0, long Y0, long X1, long Y1) Box(PolygonSet s)
    {
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2 q in s[i].Outer)
            {
                x0 = Math.Min(x0, q.X);
                y0 = Math.Min(y0, q.Y);
                x1 = Math.Max(x1, q.X);
                y1 = Math.Max(y1, q.Y);
            }
        }

        return s.Count == 0 ? (0, 0, 0, 0) : (x0, y0, x1, y1);
    }

    private static long Units(double mm) => DecalSolid.Llround(mm / ProjectionUnit);

    private static double Length(double x, double y, double z) => Math.Sqrt((x * x) + (y * y) + (z * z));

    // 零件在实例下的有向体积（mm³）。
    private static double Volume(Affine34 instance, DocumentVolume v)
    {
        Affine34 m = instance.Then(v.Transform);
        double[] c = v.Mesh.CoordinatesMm;
        int[] t = v.Mesh.Triangles;
        double sum = 0;
        for (int i = 0; i + 2 < t.Length; i += 3)
        {
            (double ax, double ay, double az) = m.Apply(c[t[i] * 3], c[(t[i] * 3) + 1], c[(t[i] * 3) + 2]);
            (double bx, double by, double bz) = m.Apply(c[t[i + 1] * 3], c[(t[i + 1] * 3) + 1], c[(t[i + 1] * 3) + 2]);
            (double cx, double cy, double cz) = m.Apply(c[t[i + 2] * 3], c[(t[i + 2] * 3) + 1], c[(t[i + 2] * 3) + 2]);
            sum += (ax * ((by * cz) - (bz * cy))) - (ay * ((bx * cz) - (bz * cx))) + (az * ((bx * cy) - (by * cx)));
        }

        return sum / 6;
    }

    // 零件集合在实例下的世界包围盒 [minX, minY, minZ, maxX, maxY, maxZ]。
    private static double[] Bounds(Affine34 instance, IEnumerable<DocumentVolume> volumes)
    {
        double[] b = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
        foreach (DocumentVolume v in volumes)
        {
            Affine34 m = instance.Then(v.Transform);
            double[] c = v.Mesh.CoordinatesMm;
            for (int i = 0; i + 2 < c.Length; i += 3)
            {
                (double x, double y, double z) = m.Apply(c[i], c[i + 1], c[i + 2]);
                b[0] = Math.Min(b[0], x);
                b[1] = Math.Min(b[1], y);
                b[2] = Math.Min(b[2], z);
                b[3] = Math.Max(b[3], x);
                b[4] = Math.Max(b[4], y);
                b[5] = Math.Max(b[5], z);
            }
        }

        return b;
    }
}
