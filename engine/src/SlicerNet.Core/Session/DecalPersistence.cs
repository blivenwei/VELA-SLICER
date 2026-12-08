using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Session;

/// <summary>
/// 包内条目 <c>Metadata/u1_decals.json</c>：贴花、清单（含 lastGood、failedDecal）、零件序列的结构证明（layout）与基础涂色。对象按包内序号（从 1 起）关联，不存会话 ID。
/// 包封印（<c>seal</c>）：包内除本条目以外全部条目的（名字、未压缩字节 SHA-256）按名字序数排序后再求 SHA-256；读入先校验封印，
/// 不等、版本不认识、条目损坏时整个条目不挂载、原字节透传；封印相等而状态字段、定位或 layout 不合时只把该对象降为待确认。
/// </summary>
internal static class DecalPersistence
{
    public const string MainEntry = "Metadata/u1_decals.json";
    private const string DetachedPrefix = "metadata/u1_decals.detached-";
    private const int FormatVersion = 1;

    /// <summary>有投影贴花或涂色组时写的版本；只有独立贴花的文件仍写 1。</summary>
    private const int PaintFormatVersion = 2;

    /// <summary>体积贴花与组身份的条目版本。</summary>
    private const int SolidFormatVersion = 3;

    /// <summary>条目名是否为本格式的条目（原位置或 <c>u1_decals.detached-*.json</c>，按 ASCII 不区分大小写）。</summary>
    public static bool IsDecalEntry(string entryName)
    {
        string f = PartNames.FoldAscii(entryName);
        return f == "metadata/u1_decals.json" || (f.StartsWith(DetachedPrefix, StringComparison.Ordinal) && f.EndsWith(".json", StringComparison.Ordinal));
    }

    /// <summary>脱钩条目的第 <paramref name="n"/> 个（从 1 起）的条目名。</summary>
    public static string DetachedEntry(int n) => "Metadata/u1_decals.detached-" + n.ToString(CultureInfo.InvariantCulture) + ".json";

    // ---------------------------------------------------------------- 写出

    /// <summary>有对象带贴花或清单（写本版本条目）。</summary>
    public static bool HasCurrent(DocumentState s)
    {
        foreach (DocumentObject o in s.Objects)
        {
            if (DecalGuards.HasDecals(o))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 包封印：条目按名字序数排序，依次把（名字 UTF-8 字节数（8 字节小端）、名字字节、32 字节 SHA-256）送进 SHA-256；十六进制小写。
    /// 写出与读入用同一函数（写出时传已写条目表，读入时传包内除本条目以外的全部条目）。
    /// </summary>
    public static string Seal(IEnumerable<(string Name, byte[] Sha256)> entries)
    {
        var list = new List<(string Name, byte[] Sha256)>(entries);
        Collections.StableSort.Sort(list, Comparer<(string Name, byte[] Sha256)>.Create((a, b) => string.CompareOrdinal(a.Name, b.Name)));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[8];
        foreach ((string name, byte[] sha) in list)
        {
            byte[] n = System.Text.Encoding.UTF8.GetBytes(name);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(length, n.Length);
            hash.AppendData(length);
            hash.AppendData(n);
            hash.AppendData(sha);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>读入时的包封印：包内除本条目（原位置，按 ASCII 不区分大小写）以外的全部条目。读不出时抛（调用方按读入失败处理）。</summary>
    public static string PackageSeal(IPackageSource source)
    {
        var entries = new List<(string, byte[])>();
        foreach (ZipEntry e in ZipDirectory.Read(source).Entries)
        {
            if (PartNames.FoldAscii(e.Name) == "metadata/u1_decals.json")
            {
                continue;
            }

            using var s = new ZipEntryStream(source, e, ZipLimits.Default, 0, Mdl.ThreeMf.ThreeMfImporter.IsModel(e.Name));
            entries.Add((e.Name, SHA256.HashData(s)));
        }

        return Seal(entries);
    }

    /// <summary>本版本的条目（<paramref name="seal"/> 为包封印）。调用方先确认 <see cref="HasCurrent"/>。</summary>
    public static byte[] Write(DocumentState s, string seal)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            bool solid = NeedsSolidVersion(s);
            w.WriteNumber("version", solid ? SolidFormatVersion : NeedsPaintVersion(s) ? PaintFormatVersion : FormatVersion);
            w.WriteString("seal", seal);
            w.WriteStartArray("objects");
            for (int i = 0; i < s.Objects.Length; i++)
            {
                DocumentObject o = s.Objects[i];
                if (!DecalGuards.HasDecals(o))
                {
                    continue;
                }

                w.WriteStartObject();
                w.WriteNumber("object", i + 1);
                w.WriteStartArray("decals");
                foreach (DocumentDecal d in o.Decals)
                {
                    WriteDecal(w, d, solid);
                }

                w.WriteEndArray();
                WriteManifest(w, o, solid);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static bool NeedsSolidVersion(DocumentState s)
    {
        foreach (DocumentObject o in s.Objects)
        {
            foreach (DocumentDecal d in o.Decals.IsDefault ? [] : o.Decals)
            {
                if (UsesSolid(d))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool UsesSolid(DocumentDecal d) => DecalSolid.NeedsSolid(d) || !DecalGroups.CanonicalIdentity(d);

    // 任一贴花为投影或任一组为 paint → 版本 2。
    private static bool NeedsPaintVersion(DocumentState s)
    {
        foreach (DocumentObject o in s.Objects)
        {
            foreach (DocumentDecal d in o.Decals.IsDefault ? [] : o.Decals)
            {
                if (UsesPaint(d))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool UsesPaint(DocumentDecal d)
    {
        if (d.Placement.Kind != DecalPlacementKind.Standalone)
        {
            return true;
        }

        foreach (DecalGroup g in d.Groups.IsDefault ? [] : d.Groups)
        {
            if (g.Effect == "paint")
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteDecal(Utf8JsonWriter w, DocumentDecal d, bool solid)
    {
        w.WriteStartObject();
        w.WriteString("key", d.Key.ToString("D"));
        w.WriteStartObject("source");
        w.WriteString("kind", d.Source.Kind == DecalSourceKind.Text ? "text" : "svg");
        w.WriteString("content", d.Source.Content);
        Nullable(w, "fontFile", d.Source.FontFile);
        Nullable(w, "fontSha256", d.Source.FontSha256);
        Map(w, "layout", d.Source.Layout);
        w.WriteEndObject();
        w.WriteStartArray("groups");
        for (int gi = 0; gi < d.Groups.Length; gi++)
        {
            DecalGroup g = d.Groups[gi];
            w.WriteStartObject();
            if (solid)
            {
                w.WriteNumber("groupKey", DecalGroups.KeyOf(d, gi));
            }

            w.WriteNumber("scale", g.Scale);
            w.WriteNumber("filament", g.Filament);
            w.WriteString("effect", g.Effect);
            w.WriteStartArray("polygons");
            foreach (DecalPolygon p in g.Polygons)
            {
                w.WriteStartObject();
                w.WritePropertyName("contour");
                Ring(w, p.Contour);
                w.WriteStartArray("holes");
                foreach (ImmutableArray<Point2> h in p.Holes)
                {
                    Ring(w, h);
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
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
        Map(w, "params", d.Params);
        if (solid)
        {
            w.WriteNumber("nextGroupKey", DecalGroups.NextKeyOf(d));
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

    private static void WriteManifest(Utf8JsonWriter w, DocumentObject o, bool solid)
    {
        DecalManifest m = o.Manifest!;
        bool pending = m.Status == DecalStatus.NeedsConfirmation;
        var partIndex = new Dictionary<DecalOrigin, int>();
        for (int v = 0; v < o.Volumes.Length; v++)
        {
            if (o.Volumes[v].Derived is { } origin)
            {
                partIndex.TryAdd(origin, v);
            }
        }

        w.WriteStartObject("manifest");
        w.WriteNumber("deriver", m.DeriverVersion);
        w.WriteString("input", m.InputHash);
        w.WriteString("status", m.Status.ToString());
        Nullable(w, "failedDecal", m.FailedDecal?.ToString("D"));
        Nullable(w, "message", m.Message);
        if (m.LastGood is not { } last)
        {
            w.WriteNull("lastGood");
        }
        else
        {
            w.WriteStartObject("lastGood");
            w.WriteString("input", last.InputHash);
            w.WriteStartArray("parts");
            foreach (DerivedPartEntry e in last.Parts)
            {
                w.WriteStartObject();
                w.WriteString("decal", e.DecalKey.ToString("D"));
                w.WriteNumber("seq", e.Seq);
                if (!pending && partIndex.TryGetValue(new DecalOrigin(e.DecalKey, e.Seq), out int at))
                {
                    w.WriteNumber("part", at);
                }
                else
                {
                    w.WriteNull("part");
                }

                Content(w, e.Type, e.Name, e.Matrix, e.Mesh, e.Paint, e.OtherPaint);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray("paint");
            foreach (PaintEntry p in last.Paint)
            {
                int at = IndexOfVolume(o, p.VolumeId);
                if (!pending && at < 0)
                {
                    continue;
                }

                w.WriteStartObject();
                if (pending)
                {
                    w.WriteNull("part");
                }
                else
                {
                    w.WriteNumber("part", at);
                }

                w.WriteString("hash", p.Hash);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            if (solid)
            {
                w.WriteStartArray("warnings");
                foreach (DecalWarning x in last.Warnings)
                {
                    w.WriteStartObject();
                    w.WriteString("decal", x.DecalKey.ToString("D"));
                    w.WriteString("code", x.Code);
                    w.WriteNumber("count", x.Count);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            w.WriteEndObject();
        }

        // layout：保存时全部零件按次序的派生身份与内容（不含配置），读入时证明零件序列没被外部改动。
        w.WriteStartArray("layout");
        foreach (DocumentVolume v in o.Volumes)
        {
            DecalDerivation.VolumeHashes h = DecalDerivation.Hashes(v);
            w.WriteStartObject();
            if (v.Derived is { } origin)
            {
                w.WriteString("decal", origin.DecalKey.ToString("D"));
                w.WriteNumber("seq", origin.Seq);
            }
            else
            {
                w.WriteNull("decal");
                w.WriteNull("seq");
            }

            Content(w, v.Type, v.Name, h.Matrix, h.Mesh, h.Paint, h.OtherPaint);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("basePaint");
        for (int v = 0; v < o.Volumes.Length; v++)
        {
            if (o.Volumes[v].BasePaintColor.IsDefaultOrEmpty)
            {
                continue;
            }

            w.WriteStartObject();
            w.WriteNumber("part", v);
            w.WriteStartArray("strings");
            foreach (string? s in o.Volumes[v].BasePaintColor)
            {
                if (s is null)
                {
                    w.WriteNullValue();
                }
                else
                {
                    w.WriteStringValue(s);
                }
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static int IndexOfVolume(DocumentObject o, ulong id)
    {
        for (int v = 0; v < o.Volumes.Length; v++)
        {
            if (o.Volumes[v].Id == id)
            {
                return v;
            }
        }

        return -1;
    }

    private static void Content(Utf8JsonWriter w, DocumentVolumeType type, string name, string matrix, string mesh, string paint, string otherPaint)
    {
        w.WriteString("type", type.ToString());
        w.WriteString("name", name);
        w.WriteString("matrix", matrix);
        w.WriteString("mesh", mesh);
        w.WriteString("paint", paint);
        w.WriteString("otherPaint", otherPaint);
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

    private static void Map(Utf8JsonWriter w, string name, ImmutableSortedDictionary<string, string> map)
    {
        w.WriteStartObject(name);
        foreach (KeyValuePair<string, string> kv in map)
        {
            w.WriteString(kv.Key, kv.Value);
        }

        w.WriteEndObject();
    }

    private static void Ring(Utf8JsonWriter w, ImmutableArray<Point2> ring)
    {
        w.WriteStartArray();
        foreach (Point2 p in ring)
        {
            w.WriteNumberValue(p.X);
            w.WriteNumberValue(p.Y);
        }

        w.WriteEndArray();
    }

    /// <summary>
    /// 脱钩条目的写出：全部项按（字节的 SHA-256，字节本身）的全序排好；本状态没有本版本的贴花时，来源为原位置的项中最小的一项写回原位置，
    /// 其余依次写成 <c>detached-&lt;n&gt;</c>（n 从 1 连续）。返回（条目名，字节）。
    /// </summary>
    public static List<(string Name, byte[] Bytes)> DetachedLayout(ImmutableArray<DetachedDecalEntry> entries, bool hasCurrent)
    {
        var sorted = new List<(byte[] Hash, DetachedDecalEntry Entry)>();
        foreach (DetachedDecalEntry e in entries.IsDefault ? [] : entries)
        {
            sorted.Add((SHA256.HashData(e.Bytes), e));
        }

        Collections.StableSort.Sort(sorted, Comparer<(byte[] Hash, DetachedDecalEntry Entry)>.Create((a, b) =>
        {
            int c = a.Hash.AsSpan().SequenceCompareTo(b.Hash);
            return c != 0 ? c : a.Entry.Bytes.AsSpan().SequenceCompareTo(b.Entry.Bytes);
        }));

        var result = new List<(string, byte[])>();
        int main = -1;
        if (!hasCurrent)
        {
            main = sorted.FindIndex(x => x.Entry.FromMainPath);
            if (main >= 0)
            {
                result.Add((MainEntry, sorted[main].Entry.Bytes));
            }
        }

        int n = 1;
        for (int k = 0; k < sorted.Count; k++)
        {
            if (k != main)
            {
                result.Add((DetachedEntry(n++), sorted[k].Entry.Bytes));
            }
        }

        return result;
    }

    // ---------------------------------------------------------------- 读入

    /// <summary>读入时一个对象的贴花数据（解析后、挂载前）。</summary>
    internal sealed record ParsedObject(
        int Ordinal,
        ImmutableArray<DocumentDecal> Decals,
        DecalManifest Manifest,
        ImmutableArray<int?> PartHints,
        ImmutableArray<LayoutItem> Layout,
        ImmutableArray<(int Part, ImmutableArray<string?> Strings)> BasePaint,
        bool FailedDecalWellFormed);

    /// <summary>挂载的结果：挂上（含降为待确认的对象）、封印不等（整条目脱钩）、版本不认识或条目损坏（整条目脱钩）。</summary>
    internal enum AttachResult
    {
        Attached,
        SealMismatch,
        Unreadable,
    }

    /// <summary>layout 的一项。</summary>
    internal sealed record LayoutItem(DecalOrigin? Origin, DocumentVolumeType Type, string Name, string Matrix, string Mesh, string Paint, string OtherPaint);

    /// <summary>条目损坏或不合（读入时整条目脱钩）。</summary>
    private sealed class DecalFormatException(string message) : Exception(message);

    /// <summary>读源包里本格式的条目：原位置条目的字节（没有为 null）与各 <c>detached-*</c> 条目的字节。读不出时抛（调用方按读入失败处理）。</summary>
    public static (byte[]? Main, List<byte[]> Detached) ReadEntries(IPackageSource source)
    {
        byte[]? main = null;
        var detached = new List<byte[]>();
        foreach (ZipEntry e in ZipDirectory.Read(source).Entries)
        {
            if (!IsDecalEntry(e.Name))
            {
                continue;
            }

            using var s = new ZipEntryStream(source, e, ZipLimits.Default, 0, false);
            using var m = new MemoryStream();
            s.CopyTo(m);
            if (PartNames.FoldAscii(e.Name) == "metadata/u1_decals.json")
            {
                main ??= m.ToArray();
            }
            else
            {
                detached.Add(m.ToArray());
            }
        }

        return (main, detached);
    }

    /// <summary>
    /// 把条目挂到读入的对象上：<paramref name="ordinals"/>[k] 为 <paramref name="objects"/>[k] 在包内的序号（从 0 起），<paramref name="packageSeal"/> 为对源包算出的封印。
    /// 版本不认识或条目读不成 JSON → <see cref="AttachResult.Unreadable"/>；封印缺失或不等 → <see cref="AttachResult.SealMismatch"/>（在任何挂载、回填之前）；
    /// 封印相等再完整解析，损坏 → Unreadable。这三种情形 <paramref name="objects"/> 不变。否则逐对象挂载：状态字段、定位一对一或 layout 不合的对象降为待确认（不恢复派生标记，LastGood 内容保留）。
    /// </summary>
    public static AttachResult TryAttach(byte[] bytes, string packageSeal, ImmutableArray<DocumentObject>.Builder objects, IReadOnlyList<int> ordinals)
    {
        List<ParsedObject> parsed;
        try
        {
            using (JsonDocument head = JsonDocument.Parse(bytes))
            {
                JsonElement root = head.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out JsonElement version) || version.ValueKind != JsonValueKind.Number
                    || !version.TryGetInt32(out int v) || v is not (FormatVersion or PaintFormatVersion or SolidFormatVersion))
                {
                    return AttachResult.Unreadable;
                }

                if (!root.TryGetProperty("seal", out JsonElement seal) || seal.ValueKind != JsonValueKind.String || seal.GetString() != packageSeal)
                {
                    return AttachResult.SealMismatch;
                }
            }

            parsed = Parse(bytes);
        }
        catch (Exception e) when (e is JsonException or DecalFormatException or FormatException or InvalidOperationException or KeyNotFoundException
            or OverflowException or ArgumentException)
        {
            return AttachResult.Unreadable;
        }

        var at = new Dictionary<int, int>();
        for (int k = 0; k < ordinals.Count; k++)
        {
            at[ordinals[k] + 1] = k;
        }

        var updates = new List<(int Index, DocumentObject Object)>();
        var seen = new HashSet<int>();
        foreach (ParsedObject p in parsed)
        {
            if (!seen.Add(p.Ordinal))
            {
                return AttachResult.Unreadable;
            }

            if (!at.TryGetValue(p.Ordinal, out int index))
            {
                continue; // 该对象没有读入（选盘时不在所选盘上）
            }

            if (Attach(objects[index], p) is not { } attached)
            {
                return AttachResult.Unreadable;
            }

            updates.Add((index, attached));
        }

        foreach ((int index, DocumentObject o) in updates)
        {
            objects[index] = o;
        }

        return AttachResult.Attached;
    }

    /// <summary>挂一个对象；条目损坏（Key 重复、基础涂色不合）时 null。状态字段、定位或 layout 不合时返回降为待确认的对象。</summary>
    private static DocumentObject? Attach(DocumentObject o, ParsedObject p)
    {
        var keys = new HashSet<Guid>();
        foreach (DocumentDecal d in p.Decals)
        {
            if (!keys.Add(d.Key))
            {
                return null; // 同一对象内 Key 重复：条目损坏
            }
        }

        ImmutableArray<DocumentVolume>.Builder volumes = o.Volumes.ToBuilder();
        var baseSeen = new HashSet<int>();
        foreach ((int part, ImmutableArray<string?> strings) in p.BasePaint)
        {
            if (part < 0 || part >= volumes.Count || strings.Length != volumes[part].Mesh.TriangleCount || !baseSeen.Add(part))
            {
                return null;
            }

            volumes[part] = volumes[part] with { BasePaintColor = strings };
        }

        DecalManifest m = p.Manifest;
        DerivedResult? last = m.LastGood;

        // 待确认（持久化如此，或下面任一校验降级而来）：不恢复任何派生标记，零件全部按普通零件，LastGood 内容保留（part 提示作废），状态字段规整；
        // 回填的基础涂色丢掉，零件按文件里的 paint_color 作普通涂色。
        DocumentObject Pending() => o with
        {
            Volumes = DecalDerivation.ClearBasePaint(volumes.ToImmutable()),
            Decals = p.Decals,
            Manifest = m with
            {
                Status = DecalStatus.NeedsConfirmation,
                FailedDecal = null,
                LastGood = last is null ? null : last with { Paint = [.. last.Paint.Select(e => e with { Part = -1, VolumeId = 0 })] },
            },
        };

        // 状态字段：Failed 须有合法且在本对象贴花中的 failedDecal；Ok / 待确认须为 null；Ok 须有 lastGood。
        bool stateOk = p.FailedDecalWellFormed
            && (m.Status == DecalStatus.Failed ? m.FailedDecal is { } fk && keys.Contains(fk) : m.FailedDecal is null)
            && !(m.Status == DecalStatus.Ok && last is null);
        if (m.Status == DecalStatus.NeedsConfirmation || !stateOk)
        {
            return Pending();
        }

        ImmutableArray<DerivedPartEntry> parts = last?.Parts ?? ImmutableArray<DerivedPartEntry>.Empty;
        var used = new HashSet<int>();
        var origins = new HashSet<DecalOrigin>();
        for (int k = 0; k < parts.Length; k++)
        {
            DerivedPartEntry e = parts[k];
            if (p.PartHints[k] is not int part || part < 0 || part >= volumes.Count || !used.Add(part) || e.Seq < 0
                || !origins.Add(new DecalOrigin(e.DecalKey, e.Seq)) || (m.Status == DecalStatus.Ok && !keys.Contains(e.DecalKey)))
            {
                return Pending();
            }
        }

        ImmutableArray<PaintEntry> paint = last?.Paint ?? [];
        var paintParts = new HashSet<int>();
        ImmutableArray<PaintEntry>.Builder resolved = ImmutableArray.CreateBuilder<PaintEntry>(paint.Length);
        foreach (PaintEntry e in paint)
        {
            if (e.Part < 0 || e.Part >= volumes.Count || !paintParts.Add(e.Part) || !baseSeen.Contains(e.Part))
            {
                return Pending();
            }

            resolved.Add(e with { VolumeId = volumes[e.Part].Id });
        }

        // 整个零件序列与 layout 逐项一致（零件数、每个位置的内容哈希、派生身份的位置）。
        if (p.Layout.Length != volumes.Count)
        {
            return Pending();
        }

        for (int v = 0; v < volumes.Count; v++)
        {
            LayoutItem item = p.Layout[v];
            DecalDerivation.VolumeHashes h = DecalDerivation.Hashes(volumes[v]);
            if (item.Type != volumes[v].Type || item.Name != volumes[v].Name || item.Matrix != h.Matrix || item.Mesh != h.Mesh || item.Paint != h.Paint
                || item.OtherPaint != h.OtherPaint || (item.Origin is not null) != used.Contains(v))
            {
                return Pending();
            }
        }

        for (int k = 0; k < parts.Length; k++)
        {
            int part = p.PartHints[k]!.Value;
            DerivedPartEntry e = parts[k];
            if (p.Layout[part].Origin != new DecalOrigin(e.DecalKey, e.Seq) || !DecalDerivation.SameContent(e, volumes[part]))
            {
                return Pending();
            }
        }

        for (int k = 0; k < parts.Length; k++)
        {
            DerivedPartEntry e = parts[k];
            int part = p.PartHints[k]!.Value;
            volumes[part] = volumes[part] with { Derived = new DecalOrigin(e.DecalKey, e.Seq) };
        }

        return o with
        {
            Volumes = volumes.ToImmutable(),
            Decals = p.Decals,
            Manifest = last is null ? m : m with { LastGood = last with { Paint = resolved.MoveToImmutable() } },
        };
    }

    private static List<ParsedObject> Parse(byte[] bytes)
    {
        using JsonDocument doc = JsonDocument.Parse(bytes);
        JsonElement root = doc.RootElement;
        int version = root.ValueKind == JsonValueKind.Object ? Get(root, "version").GetInt32() : 0;
        if (version is not (FormatVersion or PaintFormatVersion or SolidFormatVersion))
        {
            throw new DecalFormatException("unknown decal entry version");
        }

        var result = new List<ParsedObject>();
        foreach (JsonElement o in Array(root, "objects"))
        {
            int ordinal = Get(o, "object").GetInt32();
            var decals = ImmutableArray.CreateBuilder<DocumentDecal>();
            foreach (JsonElement d in Array(o, "decals"))
            {
                DocumentDecal decal = ReadDecal(d, version == SolidFormatVersion);
                if (version == FormatVersion && UsesPaint(decal))
                {
                    throw new DecalFormatException("projected or paint decals need entry version 2"); // 版本 1 的条目里出现投影或 paint：条目损坏
                }

                if (version != SolidFormatVersion && UsesSolid(decal))
                {
                    throw new DecalFormatException("solid decals and group identities need entry version 3"); // 版本 1、2 里出现版本 3 的内容：条目损坏
                }

                decals.Add(decal);
            }

            JsonElement m = Get(o, "manifest");
            DecalStatus status = Get(m, "status").GetString() switch
            {
                "Ok" => DecalStatus.Ok,
                "Failed" => DecalStatus.Failed,
                "NeedsConfirmation" => DecalStatus.NeedsConfirmation,
                _ => throw new DecalFormatException("unknown decal status"),
            };
            Guid? failed = null;
            bool failedWellFormed = false;
            if (m.TryGetProperty("failedDecal", out JsonElement fd))
            {
                if (fd.ValueKind == JsonValueKind.Null)
                {
                    failedWellFormed = true;
                }
                else if (fd.ValueKind == JsonValueKind.String && Guid.TryParseExact(fd.GetString(), "D", out Guid parsedKey))
                {
                    failed = parsedKey;
                    failedWellFormed = true;
                }
            }
            string? message = OptionalString(Get(m, "message"));
            DerivedResult? last = null;
            var hints = ImmutableArray.CreateBuilder<int?>();
            JsonElement lg = Get(m, "lastGood");
            if (lg.ValueKind == JsonValueKind.Object)
            {
                var parts = ImmutableArray.CreateBuilder<DerivedPartEntry>();
                foreach (JsonElement e in Array(lg, "parts"))
                {
                    JsonElement part = Get(e, "part");
                    hints.Add(part.ValueKind == JsonValueKind.Null ? null : part.GetInt32());
                    LayoutItem c = ReadContent(e, new DecalOrigin(Guid.ParseExact(Get(e, "decal").GetString()!, "D"), Get(e, "seq").GetInt32()));
                    parts.Add(new DerivedPartEntry(c.Origin!.Value.DecalKey, c.Origin.Value.Seq, 0, c.Type, c.Name, c.Matrix, c.Mesh, c.Paint, c.OtherPaint));
                }

                var paint = ImmutableArray.CreateBuilder<PaintEntry>();
                foreach (JsonElement e in Array(lg, "paint"))
                {
                    // part 为 null（待确认时写的）记 −1：Ok / Failed 时挂载降为待确认。
                    JsonElement part = Get(e, "part");
                    paint.Add(new PaintEntry(part.ValueKind == JsonValueKind.Null ? -1 : part.GetInt32(), 0, Hex(Get(e, "hash"))));
                }

                last = new DerivedResult(Hex(Get(lg, "input")), parts.ToImmutable(), paint.ToImmutable());
                if (version == SolidFormatVersion)
                {
                    last = last with { Warnings = ReadWarnings(lg) };
                }
                else if (lg.TryGetProperty("warnings", out _))
                {
                    throw new DecalFormatException("warnings need entry version 3");
                }
            }
            else if (lg.ValueKind != JsonValueKind.Null)
            {
                throw new DecalFormatException("lastGood must be an object or null");
            }

            var layout = ImmutableArray.CreateBuilder<LayoutItem>();
            foreach (JsonElement e in Array(m, "layout"))
            {
                JsonElement key = Get(e, "decal");
                DecalOrigin? origin = key.ValueKind == JsonValueKind.Null
                    ? NullOnly(Get(e, "seq"), (DecalOrigin?)null)
                    : new DecalOrigin(Guid.ParseExact(key.GetString()!, "D"), Get(e, "seq").GetInt32());
                layout.Add(ReadContent(e, origin));
            }

            var basePaint = ImmutableArray.CreateBuilder<(int, ImmutableArray<string?>)>();
            foreach (JsonElement e in Array(m, "basePaint"))
            {
                var strings = ImmutableArray.CreateBuilder<string?>();
                foreach (JsonElement s in Array(e, "strings"))
                {
                    strings.Add(OptionalString(s));
                }

                basePaint.Add((Get(e, "part").GetInt32(), strings.ToImmutable()));
            }

            var manifest = new DecalManifest(Get(m, "deriver").GetInt32(), Hex(Get(m, "input")), status, failed, message, last);
            result.Add(new ParsedObject(ordinal, decals.ToImmutable(), manifest, hints.ToImmutable(), layout.ToImmutable(), basePaint.ToImmutable(), failedWellFormed));
        }

        return result;
    }

    private static ImmutableArray<DecalWarning> ReadWarnings(JsonElement lg)
    {
        var b = ImmutableArray.CreateBuilder<DecalWarning>();
        foreach (JsonElement e in Array(lg, "warnings"))
        {
            string code = Get(e, "code").GetString() ?? throw new DecalFormatException("code");
            if (System.Array.IndexOf(DecalSolid.WarningCodes, code) < 0)
            {
                throw new DecalFormatException("unknown warning code");
            }

            int count = Get(e, "count").GetInt32();
            if (count < 1)
            {
                throw new DecalFormatException("warning count must be positive");
            }

            b.Add(new DecalWarning(Guid.ParseExact(Get(e, "decal").GetString()!, "D"), code, count));
        }

        return b.ToImmutable();
    }

    private static DocumentDecal ReadDecal(JsonElement d, bool solid)
    {
        JsonElement src = Get(d, "source");
        DecalSourceKind kind = Get(src, "kind").GetString() switch
        {
            "text" => DecalSourceKind.Text,
            "svg" => DecalSourceKind.Svg,
            _ => throw new DecalFormatException("unknown decal source"),
        };
        var source = new DecalSource(kind, Get(src, "content").GetString() ?? throw new DecalFormatException("content"), OptionalString(Get(src, "fontFile")),
            OptionalString(Get(src, "fontSha256")), ReadMap(Get(src, "layout")));
        var groups = ImmutableArray.CreateBuilder<DecalGroup>();
        foreach (JsonElement g in Array(d, "groups"))
        {
            var polygons = ImmutableArray.CreateBuilder<DecalPolygon>();
            foreach (JsonElement p in Array(g, "polygons"))
            {
                var holes = ImmutableArray.CreateBuilder<ImmutableArray<Point2>>();
                foreach (JsonElement h in Array(p, "holes"))
                {
                    holes.Add(ReadRing(h));
                }

                polygons.Add(new DecalPolygon(ReadRing(Get(p, "contour")), holes.ToImmutable()));
            }

            double scale = Get(g, "scale").GetDouble();
            var group = new DecalGroup(polygons.ToImmutable(), scale, Get(g, "filament").GetInt32(), Get(g, "effect").GetString() ?? throw new DecalFormatException("effect"));
            if (solid)
            {
                group = group with { GroupKey = Get(g, "groupKey").GetInt32() };
            }
            else if (g.TryGetProperty("groupKey", out _))
            {
                throw new DecalFormatException("groupKey needs entry version 3");
            }

            groups.Add(group);
        }

        var decal = new DocumentDecal(0, Guid.ParseExact(Get(d, "key").GetString()!, "D"), source, groups.ToImmutable(), ReadPlacement(Get(d, "placement")),
            DecalSolid.ClampParams(ReadMap(Get(d, "params"))));
        if (solid)
        {
            decal = decal with { NextGroupKey = Get(d, "nextGroupKey").GetInt32() };
            if (DecalSolid.IdentityError(decal) is { } bad)
            {
                throw new DecalFormatException(bad);
            }
        }
        else if (d.TryGetProperty("nextGroupKey", out _))
        {
            throw new DecalFormatException("nextGroupKey needs entry version 3");
        }

        return decal;
    }

    private static DecalPlacement ReadPlacement(JsonElement e)
    {
        string? kind = Get(e, "kind").GetString();
        if (kind == "standalone")
        {
            return new DecalPlacement(DecalPlacementKind.Standalone);
        }

        if (kind != "projection")
        {
            throw new DecalFormatException("unknown decal placement");
        }

        double[] c = ReadNumbers(e, "centre", 3), d = ReadNumbers(e, "dir", 3), u = ReadNumbers(e, "up", 3), l = ReadNumbers(e, "lin", 4), off = ReadNumbers(e, "off", 2);
        JsonElement perspective = Get(e, "perspective");
        if (perspective.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new DecalFormatException("perspective must be a boolean");
        }

        var p = new DecalProjection(new DecalVec(c[0], c[1], c[2]), new DecalVec(d[0], d[1], d[2]), new DecalVec(u[0], u[1], u[2]), perspective.GetBoolean(),
            Get(e, "eyeDistance").GetDouble(), l[0], l[1], l[2], l[3], off[0], off[1]);
        if (DecalProjection.Validate(p) is { } error)
        {
            throw new DecalFormatException(error);
        }

        return new DecalPlacement(DecalPlacementKind.Projection) { Projection = p };
    }

    private static double[] ReadNumbers(JsonElement e, string name, int count)
    {
        JsonElement a = Get(e, name);
        if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != count)
        {
            throw new DecalFormatException(name + " must have " + count.ToString(CultureInfo.InvariantCulture) + " numbers");
        }

        var r = new double[count];
        int k = 0;
        foreach (JsonElement x in a.EnumerateArray())
        {
            r[k++] = x.GetDouble();
        }

        return r;
    }

    private static LayoutItem ReadContent(JsonElement e, DecalOrigin? origin)
    {
        string? name = Get(e, "type").GetString();
        DocumentVolumeType? type = null;
        foreach (DocumentVolumeType t in Enum.GetValues<DocumentVolumeType>())
        {
            if (t.ToString() == name)
            {
                type = t;
            }
        }

        if (type is null)
        {
            throw new DecalFormatException("unknown part type");
        }

        return new LayoutItem(origin, type.Value, Get(e, "name").GetString() ?? throw new DecalFormatException("name"), Hex(Get(e, "matrix")), Hex(Get(e, "mesh")),
            Hex(Get(e, "paint")), Hex(Get(e, "otherPaint")));
    }

    private static ImmutableArray<Point2> ReadRing(JsonElement ring)
    {
        if (ring.ValueKind != JsonValueKind.Array || ring.GetArrayLength() % 2 != 0)
        {
            throw new DecalFormatException("ring must be an even array");
        }

        var b = ImmutableArray.CreateBuilder<Point2>(ring.GetArrayLength() / 2);
        using JsonElement.ArrayEnumerator it = ring.EnumerateArray();
        while (it.MoveNext())
        {
            long x = it.Current.GetInt64();
            it.MoveNext();
            b.Add(new Point2(x, it.Current.GetInt64()));
        }

        return b.MoveToImmutable();
    }

    private static ImmutableSortedDictionary<string, string> ReadMap(JsonElement map)
    {
        if (map.ValueKind != JsonValueKind.Object)
        {
            throw new DecalFormatException("map must be an object");
        }

        ImmutableSortedDictionary<string, string>.Builder b = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty p in map.EnumerateObject())
        {
            if (b.ContainsKey(p.Name))
            {
                throw new DecalFormatException("duplicate key");
            }

            b[p.Name] = p.Value.GetString() ?? throw new DecalFormatException("map value");
        }

        return b.ToImmutable();
    }

    private static JsonElement Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) ? v : throw new DecalFormatException("missing " + name);

    private static JsonElement.ArrayEnumerator Array(JsonElement e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : throw new DecalFormatException(name + " must be an array");

    private static string? OptionalString(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : e.GetString();

    private static T NullOnly<T>(JsonElement e, T value) => e.ValueKind == JsonValueKind.Null ? value : throw new DecalFormatException("expected null");

    private static string Hex(JsonElement e)
    {
        string s = e.GetString() ?? throw new DecalFormatException("hash");
        foreach (char c in s)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                throw new DecalFormatException("hash must be lowercase hex");
            }
        }

        return s;
    }
}
