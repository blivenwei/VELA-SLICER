using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region;

namespace SlicerNet.Core.Session;

public static partial class DecalEdit
{
    /// <summary><c>decal-outline</c> 载荷形状不合时的文字（InvalidArgument）。</summary>
    public const string OutlineShapeMessage = "Decal outline requires a text source, and groups, params and placement together or not at all, as in decal-edit.";

    private static readonly string[] OutlineAllowed = ["source", "groups", "params", "placement"];

    /// <summary>
    /// <c>decal-outline</c>（本库新增只读命令）：按 <c>decal-edit</c> 的同一解码与文字编译得到贴花，再给出派生所用的同一份二维结果（<see cref="OutlineGroups"/>）。
    /// 只有 <c>source</c> 时按“一组凸起、只有高度的独立贴花”编译；<c>groups</c>、<c>params</c>、<c>placement</c> 须同时给出。不读也不改会话状态。
    /// 成功返回 data <c>{bounds, groups}</c> 的 JSON 字节；失败返回 null，<paramref name="code"/> / <paramref name="error"/> 为应答。
    /// </summary>
    public static byte[]? Outline(JsonElement p, out string code, out string? error)
    {
        code = "InvalidArgument";
        error = OutlineShapeMessage;
        if (p.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(p.GetRawText()) > 4 * 1024 * 1024)
        {
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty f in p.EnumerateObject())
        {
            if (Array.IndexOf(OutlineAllowed, f.Name) < 0 || !seen.Add(f.Name))
            {
                return null;
            }
        }

        bool full = seen.Contains("groups");
        if (!seen.Contains("source") || seen.Contains("params") != full || seen.Contains("placement") != full)
        {
            return null;
        }

        // 换成一条 decal-edit create 载荷，走同一个 Decode（同码同文字）；create 带 object 当且仅当投影，下标不用。
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("op", "create");
            JsonElement placement = full ? p.GetProperty("placement") : default;
            if (full && placement.ValueKind == JsonValueKind.Object && placement.TryGetProperty("kind", out JsonElement kind) && Str(kind) == "projection")
            {
                w.WriteNumber("object", 0);
            }

            w.WritePropertyName("source");
            p.GetProperty("source").WriteTo(w);
            if (full)
            {
                w.WritePropertyName("groups");
                p.GetProperty("groups").WriteTo(w);
                w.WritePropertyName("params");
                p.GetProperty("params").WriteTo(w);
                w.WritePropertyName("placement");
                placement.WriteTo(w);
            }
            else
            {
                w.WriteStartArray("groups");
                w.WriteStartObject();
                w.WriteNumber("filament", 1);
                w.WriteString("effect", DecalGroups.Raise);
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteStartObject("params");
                w.WriteNumber("height", 1);
                w.WriteEndObject();
                w.WriteStartObject("placement");
                w.WriteString("kind", "standalone");
                w.WriteEndObject();
            }

            w.WriteEndObject();
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.WrittenMemory);
        if (Decode(doc.RootElement, string.Empty, (int)Paint.EnforcerBlockerType.ExtruderMax, out code, out error) is not { } r)
        {
            if (error == ShapeMessage)
            {
                error = OutlineShapeMessage;
            }

            return null;
        }

        // 组身份同 create：带 groupKey 即拒绝，文字与码相同。
        if (Identities(null, r.Groups, out string? identity) is not { } identified)
        {
            code = "InvalidArgument";
            error = identity;
            return null;
        }

        var decal = new DocumentDecal(0, Guid.Empty, r.Source!, identified.Groups, r.Placement ?? new DecalPlacement(DecalPlacementKind.Standalone), r.Params)
        {
            NextGroupKey = identified.Next,
        };
        if (SolidRefusal(decal) is { } refused)
        {
            code = refused.ErrorCode;
            error = refused.Message;
            return null;
        }

        List<List<OutlinePolygon>> groups;
        try
        {
            groups = OutlineGroups(decal);
        }
        catch (DecalDeriveException e)
        {
            code = "ImportFailed";
            error = e.Message;
            return null;
        }

        code = SessionOutcome.Success;
        error = null;
        using var m = new MemoryStream();
        using (var w = new Utf8JsonWriter(m))
        {
            w.WriteStartObject();
            if (DecalPainter.GraphicBounds(decal) is { } bounds)
            {
                Numbers(w, "bounds", bounds);
            }
            else
            {
                w.WriteNull("bounds");
            }

            WriteOutlineGroups(w, "groups", groups);
            w.WriteEndObject();
        }

        return m.ToArray();
    }

    /// <summary>一个带孔多边形（图形坐标 mm，环为 x0, y0, x1, y1, …；末点不重复首点）。</summary>
    internal sealed record OutlinePolygon(double[] Contour, List<double[]> Holes);

    /// <summary>
    /// 贴花各组（下标对应 <see cref="DocumentDecal.Groups"/>）在派生里实际使用的二维区域，换回图形坐标（mm）：
    /// 走体积派生器的贴花为 <see cref="DecalSolid.Prepare"/> 的结果（规整、偏置、后组覆盖前组差集，被差光的组为空）；其余贴花为编译轮廓原样减图形中心。
    /// 参数或组合不合格、偏置后没有图形、原生多边形库不可用时抛 <see cref="DecalDeriveException"/>。
    /// </summary>
    internal static List<List<OutlinePolygon>> OutlineGroups(DocumentDecal d)
    {
        var result = new List<List<OutlinePolygon>>(d.Groups.Length);
        if (DecalSolid.NeedsSolid(d))
        {
            if (DecalSolid.Check(d, out DecalSolid.SolidParams? p) is { } error)
            {
                throw new DecalDeriveException(error.TrimEnd('.'), d.Key);
            }

            DecalSolid.Plan2D plan = DecalSolid.Prepare(d, p!);
            for (int g = 0; g < d.Groups.Length; g++)
            {
                var polys = new List<OutlinePolygon>();
                PolygonSet? set = d.Groups[g].Effect == DecalGroups.Plate ? plan.Plate : plan.Groups[g];
                if (set is not null)
                {
                    for (int i = 0; i < set.Count; i++)
                    {
                        Polygon poly = set[i];
                        var holes = new List<double[]>(poly.HoleCount);
                        for (int h = 0; h < poly.HoleCount; h++)
                        {
                            holes.Add(CardRingToGraphic(d, poly.Hole(h)));
                        }

                        polys.Add(new OutlinePolygon(CardRingToGraphic(d, poly.Outer), holes));
                    }
                }

                result.Add(polys);
            }

            return result;
        }

        (double cx, double cy) = DecalPainter.GraphicCentre(d);
        foreach (DecalGroup group in d.Groups)
        {
            var polys = new List<OutlinePolygon>();
            foreach (DecalPolygon poly in group.Polygons.IsDefault ? [] : group.Polygons)
            {
                var holes = new List<double[]>();
                foreach (ImmutableArray<Point2> h in poly.Holes.IsDefault ? [] : poly.Holes)
                {
                    holes.Add(RawRing(h, group.Scale, cx, cy));
                }

                polys.Add(new OutlinePolygon(RawRing(poly.Contour, group.Scale, cx, cy), holes));
            }

            result.Add(polys);
        }

        return result;
    }

    private static double[] CardRingToGraphic(DocumentDecal d, ReadOnlySpan<Point2> ring)
    {
        var r = new double[ring.Length * 2];
        for (int i = 0; i < ring.Length; i++)
        {
            (r[2 * i], r[(2 * i) + 1]) = DecalSolid.CardToGraphic(d, ring[i].X * DecalSolid.Unit, ring[i].Y * DecalSolid.Unit);
        }

        return r;
    }

    private static double[] RawRing(ImmutableArray<Point2> ring, double scale, double cx, double cy)
    {
        ImmutableArray<Point2> pts = ring.IsDefault ? [] : ring;
        var r = new double[pts.Length * 2];
        for (int i = 0; i < pts.Length; i++)
        {
            r[2 * i] = (pts[i].X * scale) - cx;
            r[(2 * i) + 1] = (pts[i].Y * scale) - cy;
        }

        return r;
    }

    /// <summary><c>[{polygons:[{contour:[x0,y0,…], holes:[[…]]}]}]</c>，数值最短往返。</summary>
    internal static void WriteOutlineGroups(Utf8JsonWriter w, string name, List<List<OutlinePolygon>> groups)
    {
        w.WriteStartArray(name);
        foreach (List<OutlinePolygon> polys in groups)
        {
            w.WriteStartObject();
            w.WriteStartArray("polygons");
            foreach (OutlinePolygon poly in polys)
            {
                w.WriteStartObject();
                Numbers(w, "contour", poly.Contour);
                w.WriteStartArray("holes");
                foreach (double[] h in poly.Holes)
                {
                    w.WriteStartArray();
                    foreach (double v in h)
                    {
                        w.WriteNumberValue(v);
                    }

                    w.WriteEndArray();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }
}
