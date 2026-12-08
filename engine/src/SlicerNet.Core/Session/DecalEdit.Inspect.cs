using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SlicerNet.Core.Session;

public static partial class DecalEdit
{
    /// <summary>
    /// <c>decal-inspect</c>（只读）：列出物体 <paramref name="target"/> 里带透传浮雕元数据的零件（给了 <paramref name="part"/> 时只列它）：
    /// 种类、可否转换与原因码、文字、字体描述、放置、效果、提示；给了 <paramref name="fontPath"/> 且可转换时在内存里算一遍，<c>compare</c> 给出旧零件与新派生零件的对比。
    /// 不改状态、不写文件。目标不存在或零件不在该物体时回 null 与 <paramref name="error"/>（InvalidArgument），否则返回 data 的 JSON 字节。
    /// </summary>
    public static byte[]? Inspect(DocumentState s, int target, ulong? part, string? fontPath, out string? error)
    {
        using var m = new MemoryStream();
        using (var w = new Utf8JsonWriter(m))
        {
            if (!Inspect(s, target, part, fontPath, w, out error))
            {
                return null;
            }
        }

        return m.ToArray();
    }

    private static bool Inspect(DocumentState s, int target, ulong? part, string? fontPath, Utf8JsonWriter w, out string? error)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(w);
        error = "Decal target outside model";
        if (target < 0 || target >= s.Objects.Length)
        {
            return false;
        }

        DocumentObject obj = s.Objects[target];
        if (part is not null && PartIndex(obj, part) < 0)
        {
            error = "Text part is not in this object";
            return false;
        }

        error = null;
        byte[]? font = null;
        string? unreadable = null;
        if (fontPath is not null)
        {
            font = ReadFont(fontPath, out unreadable);
        }

        PlateLayout? layout = PlateLayout.TryCreate(s.Config, s.Plates.Length);
        w.WriteStartObject();
        w.WriteStartArray("parts");
        for (int vi = 0; vi < obj.Volumes.Length; vi++)
        {
            DocumentVolume v = obj.Volumes[vi];
            if (v.Emboss is null || (part is not null && v.Id != part))
            {
                continue;
            }

            TextPartAnalysis a = Analyze(obj, vi);
            w.WriteStartObject();
            w.WriteNumber("part", v.Id);
            w.WriteString("kind", a.Kind);
            w.WriteBoolean("convertible", a.Reason is null);
            Nullable(w, "reason", a.Reason);
            Nullable(w, "text", a.Text?.Content);
            if (a.Text is { } t)
            {
                w.WriteStartObject("font");
                Nullable(w, "descriptor", t.Descriptor);
                Nullable(w, "type", t.DescriptorType);
                Nullable(w, "family", t.Family);
                Nullable(w, "face_name", t.FaceName);
                Nullable(w, "style", t.Style);
                Nullable(w, "weight", t.Weight);
                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("font");
            }

            w.WriteString("placement", a.Standalone ? "standalone" : "projection");
            Nullable(w, "effect", v.Type == DocumentVolumeType.ModelPart ? DecalGroups.Raise : v.Type == DocumentVolumeType.NegativeVolume ? DecalGroups.Engrave : null);
            w.WriteStartArray("warnings");
            if (Painted(v))
            {
                w.WriteStringValue("paint-dropped");
            }

            if (!a.Standalone && obj.Volumes.Where((o, k) => k != vi && DecalPainter.IsHost(o) && o.Emboss is { } e && e.Elements.Any(x => x.StartsWith("<slic3rpe:text", StringComparison.Ordinal))).Any())
            {
                w.WriteStringValue("text-host");
            }

            w.WriteEndArray();
            if (fontPath is not null && a.Reason is null)
            {
                ConvertResult? r = font is null ? null : BuildConversion(s, target, a, font, Path.GetFileName(fontPath), DecalGuards.EmptyMap, layout, inspect: true);
                WriteCompare(w, r, unreadable is null ? null : "font-unreadable");
            }
            else
            {
                w.WriteNull("compare");
            }

            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
        return true;
    }

    private static void WriteCompare(Utf8JsonWriter w, ConvertResult? r, string? fontFailure)
    {
        w.WriteStartObject("compare");
        w.WriteString("result", fontFailure ?? r?.Code ?? "ok");
        ConvertCompare? c = r?.Compare;
        w.WriteString("fontCheck", fontFailure ?? c?.FontCheck ?? "pass");
        if (c?.DifferencePercent is double pct)
        {
            w.WriteNumber("differencePercent", pct);
        }
        else
        {
            w.WriteNull("differencePercent");
        }

        w.WriteStartObject("volume");
        Number(w, "old", c?.OldVolume);
        Number(w, "new", c?.NewBounds is null ? null : c.NewVolume);
        w.WriteEndObject();
        w.WriteStartObject("bounds");
        Box(w, "old", c?.OldBounds);
        Box(w, "new", c?.NewBounds);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void Number(Utf8JsonWriter w, string name, double? v)
    {
        if (v is double x && double.IsFinite(x))
        {
            w.WriteNumber(name, x);
        }
        else
        {
            w.WriteNull(name);
        }
    }

    private static void Box(Utf8JsonWriter w, string name, double[]? b)
    {
        if (b is null || b.Any(x => !double.IsFinite(x)))
        {
            w.WriteNull(name);
            return;
        }

        w.WriteStartArray(name);
        foreach (double x in b)
        {
            w.WriteNumberValue(x);
        }

        w.WriteEndArray();
    }

    private static void Nullable(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, value);
        }
    }

    // 零件带涂色（转换后不保留）。
    private static bool Painted(DocumentVolume v)
    {
        if (!DecalDerivation.AllBlank(v.PaintColor.IsDefault ? [] : v.PaintColor))
        {
            return true;
        }

        foreach (ImmutableArray<string?> other in v.OtherPaint.Values)
        {
            if (!DecalDerivation.AllBlank(other.IsDefault ? [] : other))
            {
                return true;
            }
        }

        return false;
    }
}
