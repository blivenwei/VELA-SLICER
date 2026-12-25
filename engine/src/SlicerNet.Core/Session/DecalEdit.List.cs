using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;

namespace SlicerNet.Core.Session;

public static partial class DecalEdit
{
    /// <summary>
    /// <c>decal-list</c>（只读）：按物体次序列出带贴花或清单的物体（<see cref="DecalGuards.HasDecals"/>），给了 <paramref name="target"/> 时只看该物体。
    /// <paramref name="target"/> 越界时回 null 与 <paramref name="error"/>（InvalidArgument），否则返回 data <c>{objects:[…]}</c> 的 JSON 字节。
    /// <paramref name="outlines"/> 时每个贴花项加 <c>outline</c>（<see cref="OutlineGroups"/>，形状同 <c>decal-outline</c> 的 <c>groups</c>），算不出时为 null。
    /// </summary>
    public static byte[]? List(DocumentState s, int? target, out string? error, bool outlines = false)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (target is int t && (t < 0 || t >= s.Objects.Length))
        {
            error = "Decal target outside model";
            return null;
        }

        error = null;
        return WriteList(s, target, project: false, outlines);
    }

    /// <summary><c>project-decal-list</c>：实体 <paramref name="objectId"/> 换成下标后同 <see cref="List"/>，物体项写 <c>objectId</c>；实体不存在回 null。</summary>
    public static byte[]? ProjectList(DocumentState state, ulong? objectId, out string? error, bool outlines = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        error = null;
        if (objectId is not ulong id)
        {
            return WriteList(state, null, project: true, outlines);
        }

        for (int o = 0; o < state.Objects.Length; o++)
        {
            if (state.Objects[o].Id == id)
            {
                return WriteList(state, o, project: true, outlines);
            }
        }

        error = "Unknown project object identity";
        return null;
    }

    private static byte[] WriteList(DocumentState s, int? target, bool project, bool outlines)
    {
        using var m = new MemoryStream();
        using (var w = new Utf8JsonWriter(m))
        {
            w.WriteStartObject();
            w.WriteStartArray("objects");
            for (int o = target ?? 0; o < (target is null ? s.Objects.Length : target.Value + 1); o++)
            {
                if (DecalGuards.HasDecals(s.Objects[o]))
                {
                    WriteListObject(w, s.Objects[o], o, project, outlines);
                }
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return m.ToArray();
    }

    private static void WriteListObject(Utf8JsonWriter w, DocumentObject obj, int index, bool project, bool outlines)
    {
        DecalManifest? manifest = obj.Manifest;
        w.WriteStartObject();
        if (project)
        {
            w.WriteNumber("objectId", obj.Id);
        }
        else
        {
            w.WriteNumber("object", index);
        }

        Nullable(w, "status", manifest?.Status.ToString());
        Nullable(w, "message", manifest?.Message);
        Nullable(w, "failedDecal", manifest is { Status: DecalStatus.Failed, FailedDecal: Guid failed } ? failed.ToString("D") : null);
        var keys = new HashSet<Guid>();
        w.WriteStartArray("decals");
        foreach (DocumentDecal d in obj.Decals.IsDefault ? [] : obj.Decals)
        {
            keys.Add(d.Key);
            WriteListDecal(w, obj, d, manifest?.LastGood, outlines);
        }

        w.WriteEndArray();
        w.WriteStartArray("orphanParts");
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Derived is { } origin && !keys.Contains(origin.DecalKey))
            {
                w.WriteNumberValue(v.Id);
            }
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteListDecal(Utf8JsonWriter w, DocumentObject obj, DocumentDecal d, DerivedResult? lastGood, bool outlines)
    {
        w.WriteStartObject();
        w.WriteNumber("decal", d.Id);
        w.WriteString("key", d.Key.ToString("D"));

        // 来源：文字给存储形态（读回不等于请求形态）；SVG 只给种类，原文不进应答。
        w.WriteStartObject("source");
        if (d.Source.Kind == DecalSourceKind.Text)
        {
            w.WriteString("kind", "text");
            w.WriteString("text", d.Source.Content);
            Nullable(w, "fontFile", d.Source.FontFile);
            Nullable(w, "fontSha256", d.Source.FontSha256);
            TextMap(w, "layout", d.Source.Layout);
        }
        else
        {
            w.WriteString("kind", "svg");
        }

        w.WriteEndObject();
        w.WriteStartArray("groups");
        for (int gi = 0; gi < d.Groups.Length; gi++)
        {
            w.WriteStartObject();
            w.WriteNumber("groupKey", DecalGroups.KeyOf(d, gi));
            w.WriteNumber("filament", d.Groups[gi].Filament);
            w.WriteString("effect", d.Groups[gi].Effect);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        TextMap(w, "params", d.Params);

        // 放置：存的规整值，数值写最短往返（同 u1_decals.json）。
        w.WriteStartObject("placement");
        if (d.Placement.Projection is { } proj)
        {
            w.WriteString("kind", "projection");
            Numbers(w, "centre", proj.Centre.X, proj.Centre.Y, proj.Centre.Z);
            Numbers(w, "dir", proj.Dir.X, proj.Dir.Y, proj.Dir.Z);
            Numbers(w, "up", proj.Up.X, proj.Up.Y, proj.Up.Z);
            w.WriteBoolean("perspective", proj.Perspective);
            w.WriteNumber("eyeDistance", proj.EyeDistance);
            Numbers(w, "lin", proj.L00, proj.L01, proj.L10, proj.L11);
            Numbers(w, "off", proj.OffX, proj.OffY);
        }
        else
        {
            w.WriteString("kind", "standalone");
        }

        w.WriteEndObject();
        if (DecalPainter.GraphicBounds(d) is { } bounds)
        {
            Numbers(w, "bounds", bounds);
        }
        else
        {
            w.WriteNull("bounds");
        }

        w.WriteStartArray("warnings");
        foreach (DecalWarning x in lastGood?.Warnings ?? [])
        {
            if (x.DecalKey == d.Key && !DecalDerivation.IsRetiredWarning(x.Code))
            {
                w.WriteStartObject();
                w.WriteString("code", x.Code);
                w.WriteNumber("count", x.Count);
                w.WriteEndObject();
            }
        }

        w.WriteEndArray();
        w.WriteStartArray("parts");
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Derived is { } origin && origin.DecalKey == d.Key)
            {
                w.WriteStartObject();
                w.WriteNumber("part", v.Id);
                w.WriteNumber("seq", origin.Seq);
                w.WriteEndObject();
            }
        }

        w.WriteEndArray();
        if (outlines)
        {
            List<List<OutlinePolygon>>? groups = null;
            try
            {
                groups = d.Groups.IsDefaultOrEmpty ? null : OutlineGroups(d);
            }
            catch (DecalDeriveException)
            {
                groups = null;
            }

            if (groups is null)
            {
                w.WriteNull("outline");
            }
            else
            {
                WriteOutlineGroups(w, "outline", groups);
            }
        }

        w.WriteEndObject();
    }

    /// <summary>
    /// 工程摘要里的 <c>decals</c>（本库扩展，D-PRJ-004 15.14）：照对象里贴花的次序，键按字节序。贴花记录里摘要的 <c>decalKey</c>
    /// （<see cref="DecalDerivation.InputHash"/>）没有盖住的字段都在这里：两项都相同时贴花的记录相同（<see cref="DecalCompare.SameDecals"/>，SVG 原文除外）。
    /// 各值与 <see cref="WriteListDecal"/> 的同名字段相同；<c>nextGroupKey</c> 为 <see cref="DecalGroups.NextKeyOf"/>。
    /// 不写会话 ID、SVG 原文，也不写放置、参数、各组的比例与多边形（哈希已盖住）。应用据此在撤销 / 重做时比较并重放贴花的记录；不进存档。
    /// </summary>
    internal static void WriteSummary(Utf8JsonWriter w, DocumentObject o)
    {
        w.WriteStartArray("decals");
        foreach (DocumentDecal d in o.Decals.IsDefault ? [] : o.Decals)
        {
            w.WriteStartObject();
            w.WriteStartArray("groups");
            for (int gi = 0; gi < d.Groups.Length; gi++)
            {
                w.WriteStartObject();
                w.WriteString("effect", d.Groups[gi].Effect);
                w.WriteNumber("filament", d.Groups[gi].Filament);
                w.WriteNumber("groupKey", DecalGroups.KeyOf(d, gi));
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteString("key", d.Key.ToString("D"));
            w.WriteNumber("nextGroupKey", DecalGroups.NextKeyOf(d));
            w.WriteStartObject("source");
            if (d.Source.Kind == DecalSourceKind.Text)
            {
                Nullable(w, "fontFile", d.Source.FontFile);
                Nullable(w, "fontSha256", d.Source.FontSha256);
                w.WriteString("kind", "text");
                TextMap(w, "layout", d.Source.Layout);
                w.WriteString("text", d.Source.Content);
            }
            else
            {
                w.WriteString("kind", "svg");
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    // 键 → 规整文本，原样写（同 u1_decals.json 的 layout / params）。
    private static void TextMap(Utf8JsonWriter w, string name, ImmutableSortedDictionary<string, string> map)
    {
        w.WriteStartObject(name);
        foreach (KeyValuePair<string, string> kv in map)
        {
            w.WriteString(kv.Key, kv.Value);
        }

        w.WriteEndObject();
    }

    private static void Numbers(Utf8JsonWriter w, string name, params ReadOnlySpan<double> values)
    {
        w.WriteStartArray(name);
        foreach (double v in values)
        {
            w.WriteNumberValue(v);
        }

        w.WriteEndArray();
    }
}
