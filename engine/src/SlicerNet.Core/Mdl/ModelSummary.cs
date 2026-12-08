using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mdl;

public enum SummaryFailure
{
    None = 0,
    Import = 1,
    Placement = 2,
}

/// <summary><c>slicernet inspect --json</c> 的模型摘要：每个零件给出零件网格自身坐标下的三角形数、包围盒、体积与边计数，每个（实例，零件）给出放置后的包围盒。JSON：UTF-8 无 BOM、LF、键按字节序；体积 mm³
/// 由精确六倍体积一次舍入到 5 位小数。同机重复运行逐字节相同。</summary>
public static class ModelSummary
{
    public const int Format = 1;
    public const int VolumeDecimals = 5;

    /// <summary>生成摘要 JSON；失败时返回错误 JSON 与失败类别。</summary>
    public static byte[] Build(Scene scene, string inputName, out SummaryFailure failure)
    {
        ArgumentNullException.ThrowIfNull(scene);
        failure = SummaryFailure.None;
        var placedAll = new List<PlacedMesh>();
        var objectsJson = new List<Action<Utf8JsonWriter>>();
        for (int oi = 0; oi < scene.Objects.Count; oi++)
        {
            ModelObject o = scene.Objects[oi];
            var partStats = new List<MeshStats>();
            foreach (Part p in o.Parts)
            {
                PlacedMesh local = Placement.Place(p.Mesh.Coordinates, p.Mesh.Triangles, p.Subset, p.Mesh.NmPerUnit, [], out PlacementError e, out int v, out int axis, translationInMm: p.Mesh.TranslationInMm)
                    ?? throw PlacementFailure(e, o, p, -1, v, axis);
                partStats.Add(MeshStats.Compute(local));
            }

            var placedBoxes = new List<BoundingBox3[]>();
            foreach (Instance inst in o.Instances)
            {
                var boxes = new BoundingBox3[o.Parts.Count];
                for (int pi = 0; pi < o.Parts.Count; pi++)
                {
                    Part p = o.Parts[pi];
                    PlacedMesh pm = Placement.Place(p.Mesh.Coordinates, p.Mesh.Triangles, p.Subset, p.Mesh.NmPerUnit, p.PlacementChain(inst), out PlacementError e, out int v, out int axis, translationInMm: p.Mesh.TranslationInMm)
                        ?? throw PlacementFailure(e, o, p, inst.Index, v, axis);
                    boxes[pi] = pm.Bounds();
                    placedAll.Add(pm);
                }

                placedBoxes.Add(boxes);
            }

            ModelObject obj = o;
            int index = oi; // 闭包不能捕获 for 循环变量
            objectsJson.Add(w => WriteObject(w, obj, partStats, placedBoxes, scene, index));
        }

        if (!ScenePlacement.TryTranslate(placedAll, out Point3 offset, out int spanAxis, out Int128 span))
        {
            failure = SummaryFailure.Placement;
            return ErrorJson("E-MESH-PLACEMENT-SPAN", string.Create(CultureInfo.InvariantCulture, $"axis {"xyz"[spanAxis]} span {span} nm cannot be translated into the allowed domain"), null);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false, SkipValidation = false }))
        {
            w.WriteStartObject();
            w.WriteNumber("format", Format);
            w.WriteString("input", inputName);
            w.WritePropertyName("objects");
            w.WriteStartArray();
            foreach (Action<Utf8JsonWriter> write in objectsJson)
            {
                write(w);
            }

            w.WriteEndArray();
            w.WriteString("style", scene.Style switch { ProjectStyle.StyleA => "A", ProjectStyle.StyleB => "B", _ => "core" });
            w.WritePropertyName("task_offset_mm");
            WriteVector(w, offset);
            w.WritePropertyName("warnings");
            WriteWarnings(w, scene.Report);
            w.WriteEndObject();
        }

        return Finish(buffer);
    }

    /// <summary>错误 JSON：<c>{"error":{"code","message","part"}}</c>。</summary>
    public static byte[] ErrorJson(string code, string message, string? part)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WritePropertyName("error");
            w.WriteStartObject();
            w.WriteString("code", code);
            w.WriteString("message", message);
            if (part is not null)
            {
                w.WriteString("part", part);
            }

            w.WriteEndObject();
            w.WriteNumber("format", Format);
            w.WriteEndObject();
        }

        return Finish(buffer);
    }

    /// <summary>六倍体积（nm³）→ mm³ 文本，一次舍入（中点向 +∞）到 <see cref="VolumeDecimals"/> 位并去尾零。</summary>
    public static string FormatVolume(MeshStats s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return FormatScaled(s.VolumeScaled(VolumeDecimals), VolumeDecimals);
    }

    internal static string FormatScaled(BigInteger scaled, int decimals)
    {
        if (scaled >= (BigInteger)Int128.MinValue && scaled <= (BigInteger)Int128.MaxValue)
        {
            Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
            int n = NumberFormatter.FormatFixed((Int128)scaled, decimals, buf);
            return Encoding.ASCII.GetString(buf[..n]);
        }

        bool neg = scaled.Sign < 0;
        string digits = BigInteger.Abs(scaled).ToString(CultureInfo.InvariantCulture);
        string ip = digits[..^decimals];
        string fp = digits[^decimals..].TrimEnd('0');
        return (neg ? "-" : string.Empty) + ip + (fp.Length > 0 ? "." + fp : string.Empty);
    }

    private sealed class PlacementException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>导入 + 摘要；把导入错误与放置期错误分别映射为失败类别（CLI 4 / 5）。</summary>
    public static byte[] Inspect(SlicerNet.Core.Mdl.Zip.IPackageSource source, string inputName, out SummaryFailure failure) =>
        Inspect(() => ThreeMf.ThreeMfImporter.Import(source, null, inputName), inputName, out failure);

    internal static byte[] Inspect(Func<Scene> import, string inputName, out SummaryFailure failure)
    {
        ArgumentNullException.ThrowIfNull(import);
        Scene scene;
        try
        {
            scene = import();
        }
        catch (ImportException e)
        {
            failure = SummaryFailure.Import;
            return ErrorJson(e.Error.Code, e.Error.Message, e.Error.PartPath);
        }

        try
        {
            return Build(scene, inputName, out failure);
        }
        catch (PlacementException e)
        {
            failure = SummaryFailure.Placement;
            return ErrorJson(e.Code, e.Message, null);
        }
    }

    private static PlacementException PlacementFailure(PlacementError e, ModelObject o, Part p, int instance, int vertex, int axis)
    {
        string code = e switch
        {
            PlacementError.NonFinite => "E-MESH-PLACEMENT-NONFINITE",
            PlacementError.Singular => "E-MESH-PLACEMENT-SINGULAR",
            PlacementError.Span => "E-MESH-PLACEMENT-SPAN",
            _ => "E-MESH-PLACEMENT-RANGE",
        };
        string where = string.Create(CultureInfo.InvariantCulture, $"object {o.Id}, part {p.Id}, instance {instance}");
        if (axis >= 0)
        {
            where += string.Create(CultureInfo.InvariantCulture, $", vertex {vertex}, axis {"xyz"[axis]}");
        }

        return new PlacementException(code, where);
    }

    private static void WriteObject(Utf8JsonWriter w, ModelObject o, List<MeshStats> stats, List<BoundingBox3[]> placed, Scene scene, int oi)
    {
        w.WriteStartObject();
        w.WriteString("id", o.Id);
        w.WritePropertyName("instances");
        w.WriteStartArray();
        for (int i = 0; i < o.Instances.Count; i++)
        {
            Instance inst = o.Instances[i];
            w.WriteStartObject();
            w.WriteNumber("index", inst.Index);
            w.WritePropertyName("parts_bbox_mm");
            w.WriteStartArray();
            foreach (BoundingBox3 b in placed[i])
            {
                WriteBox(w, b);
            }

            w.WriteEndArray();
            w.WriteNumber("plate", PlateOfInstance(scene, oi, i));
            w.WriteBoolean("printable", inst.Printable);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteString("name", o.Name);
        w.WritePropertyName("parts");
        w.WriteStartArray();
        for (int pi = 0; pi < o.Parts.Count; pi++)
        {
            Part p = o.Parts[pi];
            MeshStats s = stats[pi];
            w.WriteStartObject();
            w.WriteNumber("boundary_edges", s.BoundaryEdges);
            w.WriteBoolean("closed", s.Closed);
            w.WriteString("id", p.Id);
            w.WriteString("kind", p.Kind switch { PartKind.Printable => "printable", PartKind.Modifier => "modifier", PartKind.SupportBlocker => "support_blocker", PartKind.SupportEnforcer => "support_enforcer", PartKind.NegativeVolume => "negative_volume", PartKind.PreciseSeamCenter => "precise_seam_center", PartKind.PreciseSeamLeft => "precise_seam_left", PartKind.PreciseSeamRight => "precise_seam_right", PartKind.PreciseSeamEnforced => "precise_seam_enforced", PartKind.PreciseSeamBlocked => "precise_seam_blocked", PartKind.PreciseSeamNeutral => "precise_seam_neutral", _ => "unknown" });
            w.WriteNumber("manifold_edges", s.ManifoldEdges);
            w.WritePropertyName("mesh_bbox_mm");
            WriteBox(w, s.Bounds);
            w.WriteString("name", p.Name);
            w.WriteNumber("non_manifold_edges", s.NonManifoldEdges);
            w.WriteBoolean("pre_normalization", true);
            w.WriteNumber("triangles", s.TriangleCount);
            w.WriteString("type", p.KindText);
            w.WritePropertyName("volume_mm3");
            w.WriteRawValue(FormatVolume(s), skipInputValidation: true);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static int PlateOfInstance(Scene scene, int oi, int ii)
    {
        foreach (Plate p in scene.Plates)
        {
            foreach ((int o, int i) in p.Members)
            {
                if (o == oi && i == ii)
                {
                    return p.Number;
                }
            }
        }

        return 0;
    }

    private static void WriteBox(Utf8JsonWriter w, BoundingBox3 b)
    {
        w.WriteStartArray();
        if (!b.IsEmpty)
        {
            Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
            foreach (long v in (ReadOnlySpan<long>)[b.Min.X, b.Min.Y, b.Min.Z, b.Max.X, b.Max.Y, b.Max.Z])
            {
                w.WriteRawValue(buf[..NumberFormatter.FormatLengthMm(v, buf)], skipInputValidation: true);
            }
        }

        w.WriteEndArray();
    }

    private static void WriteVector(Utf8JsonWriter w, Point3 p)
    {
        w.WriteStartArray();
        Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
        foreach (long v in (ReadOnlySpan<long>)[p.X, p.Y, p.Z])
        {
            w.WriteRawValue(buf[..NumberFormatter.FormatLengthMm(v, buf)], skipInputValidation: true);
        }

        w.WriteEndArray();
    }

    private static void WriteWarnings(Utf8JsonWriter w, ImportReport report)
    {
        w.WriteStartArray();
        foreach ((string code, string path, int count) in report.Summary())
        {
            w.WriteStartObject();
            w.WriteString("code", code);
            w.WriteNumber("count", count);
            w.WriteString("part", path);
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    private static byte[] Finish(ArrayBufferWriter<byte> buffer)
    {
        var result = new byte[buffer.WrittenCount + 1];
        buffer.WrittenSpan.CopyTo(result);
        result[^1] = (byte)'\n';
        return result;
    }
}
