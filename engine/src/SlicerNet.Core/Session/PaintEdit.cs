using System;
using System.Collections.Generic;
using System.Globalization;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;

namespace SlicerNet.Core.Session;

public enum PaintTarget
{
    Color = 0,
    Support = 1,
    Seam = 2,
    FuzzySkin = 3,
}

/// <summary>
/// 会话的涂色读写：<c>orca-paint/1</c> 整模型文档、<c>orca-paint-delta/1</c> 单部件增量。照 RC2 mmu_paint.inc。涂色串即 3MF <c>paint_color</c> 属性（大写十六进制、一棵
/// 树），多色存 <see cref="DocumentVolume.PaintColor"/>，其余三个存<see cref="DocumentVolume.OtherPaint"/>（<c>paint_supports</c> / <c>
/// paint_seam</c> / <c>paint_fuzzy_skin</c>）。
/// </summary>
public static class PaintEdit
{
    public const string Format = "orca-paint/1";
    public const string DeltaFormat = "orca-paint-delta/1";

    /// <summary>文件上限。</summary>
    private const long FileLimit = 256L << 20;

    /// <summary>一个三角形的串上限。</summary>
    private const int HexLimit = 16 << 20;

    /// <summary>状态上限（原版 <c>EnforcerBlockerType::ExtruderMax</c>）。</summary>
    private const int ExtruderMax = 255;

    private static PaintException Reject(string message) => new(message) { Code = "InvalidArgument" };

    public static string TargetName(PaintTarget target) => target switch
    {
        PaintTarget.Support => "support",
        PaintTarget.Seam => "seam",
        PaintTarget.FuzzySkin => "fuzzy_skin",
        _ => "color",
    };

    internal static string? AttributeName(PaintTarget target) => target switch
    {
        PaintTarget.Support => "paint_supports",
        PaintTarget.Seam => "paint_seam",
        PaintTarget.FuzzySkin => "paint_fuzzy_skin",
        _ => null,
    };

    /// <summary>
    /// 部件某通道的串（与三角形一一对应）；没有时为空数组。多色通道在部件带基础涂色（<see cref="DocumentVolume.BasePaintColor"/> 非空，即带贴花着色）时读基础涂色，否则读
    /// <see cref="DocumentVolume.PaintColor"/>。
    /// </summary>
    public static ImmutableArray<string?> Strings(DocumentVolume volume, PaintTarget target)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ImmutableArray<string?> a = AttributeName(target) is { } name
            ? volume.OtherPaint.TryGetValue(name, out ImmutableArray<string?> other) ? other : []
            : !volume.BasePaintColor.IsDefaultOrEmpty ? volume.BasePaintColor : volume.PaintColor;
        return a.IsDefault || a.Length != volume.Mesh.TriangleCount ? [] : a;
    }

    /// <summary>
    /// 换掉部件某通道的串；<paramref name="strings"/> 为空或全空时清除。多色通道在部件带基础涂色时写基础涂色（有效涂色由贴花刷新重算；清除时存逐三角形的空项，基础涂色保持非空），否则写
    /// <see cref="DocumentVolume.PaintColor"/>。
    /// </summary>
    internal static DocumentVolume WithStrings(DocumentVolume volume, PaintTarget target, ImmutableArray<string?> strings)
    {
        bool any = false;
        foreach (string? s in strings)
        {
            any |= s is not null;
        }

        ImmutableArray<string?> value = any ? strings : [];
        if (AttributeName(target) is { } name)
        {
            return volume with { OtherPaint = any ? volume.OtherPaint.SetItem(name, value) : volume.OtherPaint.Remove(name) };
        }

        return volume.BasePaintColor.IsDefaultOrEmpty
            ? volume with { PaintColor = value }
            : volume with { BasePaintColor = any ? value : [.. new string?[volume.Mesh.TriangleCount]] };
    }

    /// <summary>通道的状态上限：多色为材料数（截到 255），支撑 / 接缝为 2，绒毛为 1。</summary>
    public static int MaxState(PaintTarget target, int materials) =>
        target == PaintTarget.FuzzySkin ? 1 : target != PaintTarget.Color ? 2 : Math.Min(materials, ExtruderMax);

    public static DocumentVolume Volume(DocumentState state, long objectIndex, long volumeIndex)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (objectIndex < 0 || objectIndex >= state.Objects.Length)
        {
            throw Reject("Object index outside the model");
        }

        DocumentObject o = state.Objects[(int)objectIndex];
        if (volumeIndex < 0 || volumeIndex >= o.Volumes.Length)
        {
            throw Reject("Volume index outside the object");
        }

        DocumentVolume v = o.Volumes[(int)volumeIndex];
        if (v.Type != DocumentVolumeType.ModelPart)
        {
            throw Reject("Only model parts can be painted");
        }

        // 派生零件只读：涂色改到贴花上。
        if (v.Derived is not null)
        {
            throw Reject(DecalGuards.DerivedPartMessage);
        }

        return v;
    }

    /// <summary>
    /// 导出：<paramref name="objectIndex"/> / <paramref name="volumeIndex"/> 同为负时为整个模型（只列模型部件），否则为该部件；每个部件按多色、支撑、接缝、绒毛的次序列出非空通道。字节同原版
    /// nlohmann dump（键按字典序、无空白）。<paramref name="effective"/> 为 true 时（只供显示）每个部件只写多色通道，串取有效涂色 <see cref="DocumentVolume.PaintColor"/>（
    /// 含贴花着色），不经 <see cref="Strings"/>；零件范围与下标规则不变。
    /// </summary>
    public static byte[] Export(DocumentState state, int objectIndex, int volumeIndex, bool effective = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        if ((objectIndex < 0) != (volumeIndex < 0))
        {
            throw Reject("Object and volume index must both be -1 or both be set");
        }

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("format", Format);
            w.WriteStartArray("volumes");
            if (objectIndex >= 0)
            {
                WriteVolume(w, objectIndex, volumeIndex, Volume(state, objectIndex, volumeIndex), effective);
            }
            else
            {
                for (int o = 0; o < state.Objects.Length; o++)
                {
                    ImmutableArray<DocumentVolume> volumes = state.Objects[o].Volumes;
                    for (int v = 0; v < volumes.Length; v++)
                    {
                        if (volumes[v].Type == DocumentVolumeType.ModelPart)
                        {
                            WriteVolume(w, o, v, volumes[v], effective);
                        }
                    }
                }
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return ms.ToArray();
    }

    /// <summary>
    /// 整个模型涂色的摘要（本库扩展，<c>paint-export</c> 带 <c>digest: true</c>）：与整模型导出同一范围与次序（只列模型部件、四个通道、非空的才列），
    /// 每项给 object、volume、target（多色不写）、triangleCount 与 sha256；sha256 取该通道按三角形号升序的 <c>号:大写十六进制\n</c> 行（UTF-8）。
    /// 应用撤销后据此判断会话涂色是否已与文档相同，相同时不再整份重放。
    /// </summary>
    public const string DigestFormat = "orca-paint-digest/1";

    public static byte[] Digest(DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("format", DigestFormat);
            w.WriteStartArray("volumes");
            byte[] buffer = new byte[1 << 16];
            for (int o = 0; o < state.Objects.Length; o++)
            {
                ImmutableArray<DocumentVolume> volumes = state.Objects[o].Volumes;
                for (int v = 0; v < volumes.Length; v++)
                {
                    if (volumes[v].Type != DocumentVolumeType.ModelPart)
                    {
                        continue;
                    }

                    foreach (PaintTarget target in (ReadOnlySpan<PaintTarget>)[PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin])
                    {
                        ImmutableArray<string?> strings = Strings(volumes[v], target);
                        if (!HasAny(strings))
                        {
                            continue;
                        }

                        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                        int used = 0;
                        for (int t = 0; t < strings.Length; t++)
                        {
                            if (strings[t] is not { Length: > 0 } text)
                            {
                                continue;
                            }

                            if (used + text.Length + 16 > buffer.Length)
                            {
                                hash.AppendData(buffer, 0, used);
                                used = 0;
                                if (text.Length + 16 > buffer.Length)
                                {
                                    buffer = new byte[text.Length + 16];
                                }
                            }

                            t.TryFormat(buffer.AsSpan(used), out int digits, default, CultureInfo.InvariantCulture);
                            used += digits;
                            buffer[used++] = (byte)':';
                            foreach (char c in text)
                            {
                                buffer[used++] = (byte)char.ToUpperInvariant(c);
                            }

                            buffer[used++] = (byte)'\n';
                        }

                        hash.AppendData(buffer, 0, used);

                        w.WriteStartObject();
                        w.WriteNumber("object", o);
                        w.WriteString("sha256", Convert.ToHexStringLower(hash.GetHashAndReset()));
                        if (target != PaintTarget.Color)
                        {
                            w.WriteString("target", TargetName(target));
                        }

                        w.WriteNumber("triangleCount", volumes[v].Mesh.TriangleCount);
                        w.WriteNumber("volume", v);
                        w.WriteEndObject();
                    }
                }
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return ms.ToArray();
    }

    /// <summary>
    /// 粘贴（<c>append-model</c> 带 <c>members</c>）后的涂色是否逐份照搬（D-PERF-010 第 6 期 I5）：新对象数等于 <paramref name="members"/> 项数，且第 k 个新对象
    /// （<paramref name="after"/> 中接在 <paramref name="before"/> 的对象之后）与 <paramref name="before"/> 中第 members[k].ObjectIndex 个对象部件数相同、各部件类型相同，
    /// 模型部件三角形数相同、四个通道按 <see cref="Digest"/> 的口径（空串同未涂，十六进制不分大小写）逐三角形相同。为 true 时整模型的摘要等于粘贴前的摘要加上这些对象各自
    /// 照搬源对象的条目，应用据此不再导出摘要核对。
    /// </summary>
    public static bool PastedPaintCopies(DocumentState before, DocumentState after, IReadOnlyList<(int ObjectIndex, int InstanceIndex)> members)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(members);
        int first = before.Objects.Length;
        if (members.Count == 0 || after.Objects.Length - first != members.Count)
        {
            return false;
        }

        for (int k = 0; k < members.Count; k++)
        {
            int from = members[k].ObjectIndex;
            if (from < 0 || from >= first || !SamePaint(before.Objects[from], after.Objects[first + k]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SamePaint(DocumentObject source, DocumentObject copy)
    {
        if (source.Volumes.Length != copy.Volumes.Length)
        {
            return false;
        }

        for (int v = 0; v < source.Volumes.Length; v++)
        {
            DocumentVolume a = source.Volumes[v], b = copy.Volumes[v];
            if (a.Type != b.Type)
            {
                return false;
            }

            if (a.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            if (a.Mesh.TriangleCount != b.Mesh.TriangleCount)
            {
                return false;
            }

            foreach (PaintTarget target in (ReadOnlySpan<PaintTarget>)[PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin])
            {
                // 共用同一数组（粘贴本会话剪贴板时的常态）不逐项比。
                ImmutableArray<string?> x = Strings(a, target), y = Strings(b, target);
                if (x != y && !SameStrings(x, y))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void WriteVolume(Utf8JsonWriter w, int o, int v, DocumentVolume volume, bool effective)
    {
        ReadOnlySpan<PaintTarget> targets = effective ? [PaintTarget.Color] : [PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin];
        foreach (PaintTarget target in targets)
        {
            ImmutableArray<string?> strings = effective ? EffectiveColor(volume) : Strings(volume, target);
            if (!HasAny(strings))
            {
                continue;
            }

            w.WriteStartObject();
            w.WritePropertyName("facets");
            WriteFacets(w, strings);
            w.WriteNumber("object", o);
            if (target != PaintTarget.Color)
            {
                w.WriteString("target", TargetName(target));
            }

            w.WriteNumber("triangleCount", volume.Mesh.TriangleCount);
            w.WriteNumber("volume", v);
            w.WriteEndObject();
        }
    }

    // 有效多色涂色：PaintColor；长度与三角形数不符时按空处理（同 Strings）。
    private static ImmutableArray<string?> EffectiveColor(DocumentVolume volume)
    {
        ImmutableArray<string?> a = volume.PaintColor;
        return a.IsDefault || a.Length != volume.Mesh.TriangleCount ? [] : a;
    }

    private static void WriteFacets(Utf8JsonWriter w, ImmutableArray<string?> strings)
    {
        w.WriteStartArray();
        for (int t = 0; t < strings.Length; t++)
        {
            if (strings[t] is { Length: > 0 } s)
            {
                w.WriteStartArray();
                w.WriteNumberValue(t);
                w.WriteStringValue(s.ToUpperInvariant());
                w.WriteEndArray();
            }
        }

        w.WriteEndArray();
    }

    private static bool HasAny(ImmutableArray<string?> strings)
    {
        foreach (string? s in strings)
        {
            if (s is { Length: > 0 })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>读涂色文件：读不出为 IoError，超限或不是 JSON 为 InvalidArgument。</summary>
    public static JsonDocument Read(string path)
    {
        long bytes;
        try
        {
            bytes = new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new PaintException("Paint file cannot be read") { Code = "IoError" };
        }

        if (bytes > FileLimit)
        {
            throw Reject("Paint file exceeds 256 MiB");
        }

        byte[] text;
        try
        {
            text = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new PaintException("Paint file cannot be read") { Code = "IoError" };
        }

        try
        {
            return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 1024 });
        }
        catch (JsonException)
        {
            throw Reject("Paint file is not JSON");
        }
    }

    /// <summary>
    /// 导入：<c>orca-paint-delta/1</c> 只改所列部件通道的所列三角形（空串为擦除）；<c>orca-paint/1</c> 整模型替换：所列通道取所给串，其余模型部件的各通道清空。任何不合即拒，状态不变；没有实际变化时返回原状态（同一
    /// 引用）。<paramref name="materials"/> 为多色状态上限所用的材料数（<see cref="MixedFilamentEdit.MaterialCount"/>）。
    /// </summary>
    public static DocumentState Import(DocumentState state, JsonElement json, int materials)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("format", out JsonElement f) && f.ValueKind == JsonValueKind.String
            && f.GetString() == DeltaFormat)
        {
            return ImportDelta(state, json, materials);
        }

        RequireKeys(json, ["format", "volumes"], [], "Paint document");
        if (json.GetProperty("format") is not { ValueKind: JsonValueKind.String } format || format.GetString() != Format)
        {
            throw Reject("Paint format must be orca-paint/1");
        }

        JsonElement volumes = json.GetProperty("volumes");
        if (volumes.ValueKind != JsonValueKind.Array)
        {
            throw Reject("volumes must be an array");
        }

        var painted = new Dictionary<(int Object, int Volume, PaintTarget Target), ImmutableArray<string?>>();
        foreach (JsonElement entry in volumes.EnumerateArray())
        {
            RequireKeys(entry, ["object", "volume", "triangleCount", "facets"], ["target"], "Paint volume");
            long o = Index(entry.GetProperty("object"), "object");
            long v = Index(entry.GetProperty("volume"), "volume");
            DocumentVolume volume = Volume(state, o, v);
            PaintTarget target = Target(entry);
            int triangles = volume.Mesh.TriangleCount;
            if (Index(entry.GetProperty("triangleCount"), "triangleCount") != triangles)
            {
                throw Reject("triangleCount differs from volume mesh");
            }

            (int, int, PaintTarget) key = ((int)o, (int)v, target);
            if (painted.ContainsKey(key))
            {
                throw Reject("Annotation listed twice");
            }

            painted.Add(key, ParseFacets(entry.GetProperty("facets"), triangles, MaxState(target, materials), false, []));
        }

        // 整模型替换全部通道，含撤销后的显式清除。
        bool changed = false;
        ImmutableArray<DocumentObject>.Builder objects = state.Objects.ToBuilder();
        for (int o = 0; o < objects.Count; o++)
        {
            ImmutableArray<DocumentVolume>.Builder vb = objects[o].Volumes.ToBuilder();
            bool objectChanged = false;
            for (int v = 0; v < vb.Count; v++)
            {
                // 派生零件不清（只读；所列通道指向它们时已在 Volume 处拒绝）。
                if (vb[v].Type != DocumentVolumeType.ModelPart || vb[v].Derived is not null)
                {
                    continue;
                }

                foreach (PaintTarget target in (ReadOnlySpan<PaintTarget>)[PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin])
                {
                    ImmutableArray<string?> now = Strings(vb[v], target);
                    ImmutableArray<string?> next = painted.TryGetValue((o, v, target), out ImmutableArray<string?> given) && HasAny(given) ? given : [];
                    if (!SameStrings(now, next))
                    {
                        vb[v] = WithStrings(vb[v], target, next);
                        objectChanged = true;
                    }
                }
            }

            if (objectChanged)
            {
                objects[o] = objects[o] with { Volumes = vb.ToImmutable() };
                changed = true;
            }
        }

        return changed ? state with { Objects = objects.ToImmutable() } : state;
    }

    private static DocumentState ImportDelta(DocumentState state, JsonElement json, int materials)
    {
        RequireKeys(json, ["format", "object", "volume", "triangleCount", "facets"], ["target"], "Paint delta");
        long o = Index(json.GetProperty("object"), "object");
        long v = Index(json.GetProperty("volume"), "volume");
        DocumentVolume volume = Volume(state, o, v);
        PaintTarget target = Target(json);
        int triangles = volume.Mesh.TriangleCount;
        if (Index(json.GetProperty("triangleCount"), "triangleCount") != triangles)
        {
            throw Reject("triangleCount differs from volume mesh");
        }

        ImmutableArray<string?> previous = Strings(volume, target);
        string?[] next = previous.IsEmpty ? new string?[triangles] : [.. previous];
        ParseFacets(json.GetProperty("facets"), triangles, MaxState(target, materials), true, next);
        ImmutableArray<string?> result = [.. next];
        if (SameStrings(previous, HasAny(result) ? result : []))
        {
            return state;
        }

        DocumentObject obj = state.Objects[(int)o];
        DocumentVolume updated = WithStrings(volume, target, result);
        return state with { Objects = state.Objects.SetItem((int)o, obj with { Volumes = obj.Volumes.SetItem((int)v, updated) }) };
    }

    /// <summary>两份串是否相同（空数组即全部未涂）。</summary>
    internal static bool SameStrings(ImmutableArray<string?> a, ImmutableArray<string?> b)
    {
        bool emptyA = !HasAny(a);
        bool emptyB = !HasAny(b);
        if (emptyA || emptyB)
        {
            return emptyA == emptyB;
        }

        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(Canonical(a[i]), Canonical(b[i]), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;

        static string? Canonical(string? s) => s is { Length: > 0 } ? s.ToUpperInvariant() : null;
    }

    /// <summary>
    /// 解析 facets：每项 [三角形下标, 串]，下标严格递增、在网格内，串为大写十六进制且恰好一棵树，状态不超过上限。<paramref name="allowErasure"/> 时空串为擦除。写入 <paramref name="into"/>（长
    /// 度为三角形数时）；否则返回新数组。
    /// </summary>
    private static ImmutableArray<string?> ParseFacets(JsonElement facets, int triangleCount, int maxState, bool allowErasure, string?[] into)
    {
        if (facets.ValueKind != JsonValueKind.Array)
        {
            throw Reject("facets must be an array");
        }

        string?[] result = into.Length == triangleCount ? into : new string?[triangleCount];
        long previous = -1;
        foreach (JsonElement facet in facets.EnumerateArray())
        {
            if (facet.ValueKind != JsonValueKind.Array || facet.GetArrayLength() != 2)
            {
                throw Reject("Each facet must be [triangleIndex, hex]");
            }

            long index = Index(facet[0], "triangleIndex");
            if (index <= previous)
            {
                throw Reject("Triangle indices must be strictly increasing");
            }

            if (index >= triangleCount)
            {
                throw Reject("Triangle index " + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + " outside the mesh");
            }

            if (facet[1].ValueKind != JsonValueKind.String)
            {
                throw Reject("Paint string must be a string");
            }

            string text = facet[1].GetString()!;
            string at = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (allowErasure && text.Length == 0)
            {
                result[index] = null;
                previous = index;
                continue;
            }

            if (text.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(text) > HexLimit)
            {
                throw Reject("Paint string of triangle " + at + " is empty or too long");
            }

            for (int i = text.Length - 1; i >= 0; i--)
            {
                if (text[i] is not ((>= '0' and <= '9') or (>= 'A' and <= 'F')))
                {
                    throw Reject("Paint string of triangle " + at + " is not uppercase hex");
                }
            }

            if (DecodeStates(text) is not { } states)
            {
                throw Reject("Malformed paint data of triangle " + at);
            }

            for (int s = 0; s < states.Length; s++)
            {
                if (states[s] && s > maxState)
                {
                    throw Reject("Triangle " + at + " uses filament " + s.ToString(System.Globalization.CultureInfo.InvariantCulture) + " of "
                        + maxState.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            result[index] = text;
            previous = index;
        }

        return [.. result];
    }

    /// <summary>
    /// 一棵树的叶状态：串自末字符起每字符 4 比特（低位先）；分割码低 2 位为分割边数（3 以外时高 2 位不得为 3），叶码高 2 位为状态，状态 3 时后续码为 状态 − 3（码 15 表示加 15 再读）。树须恰好用完全部比特；坏串返回 null。
    /// </summary>
    internal static bool[]? DecodeStates(string text)
    {
        var states = new bool[ExtruderMax + 1];
        int at = text.Length - 1;
        int Nibble()
        {
            if (at < 0)
            {
                return -1;
            }

            char c = text[at--];
            return c <= '9' ? c - '0' : c - 'A' + 10;
        }

        for (long pending = 1; pending > 0; --pending)
        {
            int code = Nibble();
            if (code < 0)
            {
                return null;
            }

            int sides = code & 0b11;
            if (sides != 0)
            {
                if (sides != 3 && (code >> 2) == 3)
                {
                    return null;
                }

                pending += sides + 1;
                continue;
            }

            int state = code >> 2;
            if (state == 3)
            {
                int chunk = Nibble();
                if (chunk < 0)
                {
                    return null;
                }

                while (chunk == 0b1111)
                {
                    state += 15;
                    if (state > ExtruderMax || (chunk = Nibble()) < 0)
                    {
                        return null;
                    }
                }

                state += chunk;
                if (state > ExtruderMax)
                {
                    return null;
                }
            }

            states[state] = true;
        }

        return at < 0 ? states : null;
    }

    internal static PaintTarget Target(JsonElement request)
    {
        if (!request.TryGetProperty("target", out JsonElement value))
        {
            return PaintTarget.Color;
        }

        return value.ValueKind != JsonValueKind.String ? throw Reject("Unknown annotation target") : value.GetString() switch
        {
            "color" => PaintTarget.Color,
            "support" => PaintTarget.Support,
            "seam" => PaintTarget.Seam,
            "fuzzy_skin" => PaintTarget.FuzzySkin,
            _ => throw Reject("Unknown annotation target"),
        };
    }

    internal static long Index(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Number && IsIntegerLiteral(value) && value.TryGetInt64(out long i) ? i : throw Reject(name + " must be an integer");

    // nlohmann 只把不带小数点与指数的数读作整数。
    private static bool IsIntegerLiteral(JsonElement value)
    {
        string raw = value.GetRawText();
        return raw.IndexOfAny(['.', 'e', 'E']) < 0;
    }

    internal static void RequireKeys(JsonElement obj, string[] required, string[] optional, string what)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            throw Reject(what + " must be a JSON object");
        }

        foreach (string key in required)
        {
            if (!obj.TryGetProperty(key, out _))
            {
                throw Reject(what + " lacks \"" + key + "\"");
            }
        }

        // nlohmann 的对象按键的字节序遍历：报字节序最小的未知键。
        string? unknown = null;
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (Array.IndexOf(required, p.Name) < 0 && Array.IndexOf(optional, p.Name) < 0
                && (unknown is null || string.CompareOrdinal(p.Name, unknown) < 0))
            {
                unknown = p.Name;
            }
        }

        if (unknown is not null)
        {
            throw Reject(what + " has unknown key \"" + unknown + "\"");
        }
    }
}

/// <summary>涂色请求被拒：<see cref="Code"/> 为应答错误码（InvalidArgument / IoError），状态不变。</summary>
public sealed class PaintException : Exception
{
    public PaintException()
    {
    }

    public PaintException(string message)
        : base(message)
    {
    }

    public PaintException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>应答错误码。</summary>
    public string Code { get; init; } = "InvalidArgument";
}
