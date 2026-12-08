using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>一次涂色操作的结果：新状态（没有变化时为原状态的同一引用）与增量文件内容（请求带 <c>delta</c> 时）。</summary>
public sealed record PaintStrokeResult(DocumentState State, byte[]? Delta, string? DeltaPath);

/// <summary>
/// 交互式涂色：笔刷、三角形、智能填充、桶填充、按高度涂、缝隙填充、清除，以及改耗材槽后的多色状态重映射。照 RC2 mmu_paint.inc，选择本身用移植的 Lix <see cref="TriangleSelector"/>。选择器按（部件、通道）
/// 缓存（最多 4 个），会话中该通道的串换了即按串重建。
/// </summary>
public static class PaintStroke
{
    /// <summary>GLGizmoMmuSegmentation 的 TriangleSelectorPatch 边长下限。</summary>
    private const float EdgeLimit = 0.2f;

    private const int CacheVolumes = 4;

    private const int PointLimit = 4096;

    private sealed class Entry
    {
        public required DocumentMesh Mesh { get; init; }

        public required TriangleSelector Selector { get; init; }

        /// <summary>选择器镜像的串（会话中的数组引用）。</summary>
        public ImmutableArray<string?> Strings { get; set; }

        public ulong Used { get; set; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<(ulong Volume, PaintTarget Target), Entry> Cache = [];
    private static ulong clock;

    private static PaintException Reject(string message) => new(message) { Code = "InvalidArgument" };

    /// <summary>
    /// 一次涂色。键集、次序与消息同原版；<c>delta</c> 给出时返回 <c>orca-paint-delta/1</c> 内容（调用方在换入后写出）。<paramref name="materials"/> 为多色状态上限所用的材料数。
    /// </summary>
    public static PaintStrokeResult Apply(DocumentState state, JsonElement request, int materials)
    {
        ArgumentNullException.ThrowIfNull(state);
        PaintEdit.RequireKeys(request, ["tool", "object", "volume"],
            ["instance", "state", "cursor", "radius", "camera", "points", "angle", "splitting", "delta", "target", "z", "height", "clip", "area", "overhang"], "Stroke");
        string? delta = null;
        if (request.TryGetProperty("delta", out JsonElement d))
        {
            if (d.ValueKind != JsonValueKind.String)
            {
                throw Reject("delta must be a path");
            }

            delta = AbsolutePath(d.GetString()!);
        }

        if (request.GetProperty("tool") is not { ValueKind: JsonValueKind.String } toolValue)
        {
            throw Reject("tool must be a string");
        }

        string tool = toolValue.GetString()!;
        if (tool is not ("brush" or "triangle" or "smart_fill" or "bucket_fill" or "height_range" or "gap_fill" or "clear"))
        {
            throw Reject("Unknown tool: " + tool);
        }

        long objectIndex = PaintEdit.Index(request.GetProperty("object"), "object");
        long volumeIndex = PaintEdit.Index(request.GetProperty("volume"), "volume");
        DocumentVolume volume = PaintEdit.Volume(state, objectIndex, volumeIndex);
        PaintTarget target = PaintEdit.Target(request);
        ImmutableArray<string?> previous = PaintEdit.Strings(volume, target);
        int triangles = volume.Mesh.TriangleCount;
        if (tool == "clear")
        {
            int count = 0;
            foreach (JsonProperty _ in request.EnumerateObject())
            {
                count++;
            }

            if (count != 3 + (delta is null ? 0 : 1) + (request.TryGetProperty("target", out _) ? 1 : 0))
            {
                throw Reject("clear takes only object, volume and delta");
            }

            DocumentState cleared = previous.IsEmpty ? state : Replace(state, (int)objectIndex, (int)volumeIndex, volume, target, []);
            if (!ReferenceEquals(cleared, state))
            {
                Forget(volume.Id);
            }

            return new(cleared, delta is null ? null : DeltaFile((int)objectIndex, (int)volumeIndex, triangles, Diff(previous, [], triangles), target), delta);
        }

        if (tool == "gap_fill")
        {
            return GapFill(state, request, (int)objectIndex, (int)volumeIndex, volume, target, previous, triangles, delta);
        }

        foreach (string key in (ReadOnlySpan<string>)["area"])
        {
            if (request.TryGetProperty(key, out _))
            {
                throw Reject(tool + " takes no " + key);
            }
        }

        DocumentObject obj = state.Objects[(int)objectIndex];
        long instance = request.TryGetProperty("instance", out JsonElement inst) ? PaintEdit.Index(inst, "instance") : 0;
        if (instance < 0 || instance >= obj.Instances.Length)
        {
            throw Reject("Instance index outside the object");
        }

        if (!request.TryGetProperty("state", out JsonElement stateValue) || !request.TryGetProperty("points", out JsonElement points))
        {
            throw Reject("Stroke lacks state or points");
        }

        long newState = PaintEdit.Index(stateValue, "state");
        long filaments = PaintEdit.MaxState(target, materials);
        if (newState < 0 || newState > filaments)
        {
            throw Reject("state " + newState.ToString(CultureInfo.InvariantCulture) + " outside 0.." + filaments.ToString(CultureInfo.InvariantCulture));
        }

        if (points.ValueKind != JsonValueKind.Array || points.GetArrayLength() == 0 || points.GetArrayLength() > PointLimit)
        {
            throw Reject("points must hold 1..4096 entries");
        }

        if (tool is not ("brush" or "triangle") && points.GetArrayLength() != 1)
        {
            throw Reject("Fill tools take exactly one point");
        }

        var hits = new List<(int Facet, Vec3f Hit)>();
        foreach (JsonElement point in points.EnumerateArray())
        {
            PaintEdit.RequireKeys(point, ["facet", "hit"], [], "Stroke point");
            long facet = PaintEdit.Index(point.GetProperty("facet"), "facet");
            if (facet < 0 || facet >= triangles)
            {
                throw Reject("facet outside the mesh");
            }

            hits.Add(((int)facet, Vector(point.GetProperty("hit"), "hit")));
        }

        Affine34 trafo = obj.Instances[(int)instance].Transform.Then(volume.Transform);
        Affine34 noTranslate = trafo with { A03 = 0, A13 = 0, A23 = 0 };
        var stateType = (EnforcerBlockerType)(short)newState;
        // 剖面视图的裁剪面，部件网格坐标 [nx, ny, nz, offset]（原版 get_clipping_plane_in_volume_coordinates）。
        TriangleSelector.ClippingPlane noClipping = request.TryGetProperty("clip", out JsonElement clipValue) ? Clipping(clipValue) : TriangleSelector.ClippingPlane.Inactive;
        TriangleSelector selector = Selector(volume, target, previous);
        // Bambu GLGizmoFdmSupports"仅悬垂区域"：overhang = 悬垂高亮角度（度，0–90），只涂世界法向朝下超过该角度的面；只用于笔刷与智能填充。
        float overhang = 0f;
        if (request.TryGetProperty("overhang", out JsonElement overhangValue))
        {
            if (tool is not ("brush" or "smart_fill"))
            {
                throw Reject(tool + " takes no overhang");
            }

            overhang = Number(overhangValue, "overhang", 0.0, 90.0);
        }

        if (tool != "height_range" && (request.TryGetProperty("z", out _) || request.TryGetProperty("height", out _)))
        {
            throw Reject("Only height_range accepts z and height");
        }

        bool ran = false;
        try
        {
            if (tool == "height_range")
            {
                if (target != PaintTarget.Color)
                {
                    throw Reject("Height range is a color painting tool");
                }

                foreach (string key in (ReadOnlySpan<string>)["radius", "camera", "cursor", "angle", "splitting"])
                {
                    if (request.TryGetProperty(key, out _))
                    {
                        throw Reject("height_range takes no " + key);
                    }
                }

                if (!request.TryGetProperty("z", out JsonElement z) || !request.TryGetProperty("height", out JsonElement height))
                {
                    throw Reject("height_range needs z and height");
                }

                float zWorld = Number(z, "z", -1000000.0, 1000000.0);
                float h = Number(height, "height", 0.01, 1000.0);

                // 世界 Z 带，原版 TriangleSelector::HeightRange，含细分与整个实例 / 部件变换。
                ran = true;
                TriangleSelector.Cursor cursor = TriangleSelector.SinglePointCursor.CursorFactory(zWorld, Vec3f.Zero, h, trafo, noClipping);
                selector.SelectPatch(hits[0].Facet, cursor, stateType, noTranslate, true);
            }
            else if (tool == "triangle")
            {
                foreach (string key in (ReadOnlySpan<string>)["radius", "camera", "cursor", "angle", "splitting"])
                {
                    if (request.TryGetProperty(key, out _))
                    {
                        throw Reject("triangle takes no " + key);
                    }
                }

                // 每个拖动点选中所在的叶三角形（bucket_fill，角度 −1、不扩展）后涂上（照 Orca 2.5 GLGizmoPainterBase）。
                ran = true;
                foreach ((int facet, Vec3f hit) in hits)
                {
                    selector.BucketFillSelectTriangles(hit, facet, noClipping, -1f, false, true);
                    selector.SeedFillApplyOnTriangles(stateType);
                }
            }
            else if (tool == "brush")
            {
                if (request.TryGetProperty("angle", out _))
                {
                    throw Reject("brush takes no angle");
                }

                if (!request.TryGetProperty("radius", out JsonElement radiusValue) || !request.TryGetProperty("camera", out JsonElement cameraValue))
                {
                    throw Reject("brush needs radius and camera");
                }

                float radius = Number(radiusValue, "radius", 0.01, 1000.0);
                Vec3f camera = Vector(cameraValue, "camera");
                TriangleSelector.CursorType cursorType = TriangleSelector.CursorType.Circle;
                if (request.TryGetProperty("cursor", out JsonElement cursorValue))
                {
                    if (cursorValue.ValueKind == JsonValueKind.String && cursorValue.GetString() == "sphere")
                    {
                        cursorType = TriangleSelector.CursorType.Sphere;
                    }
                    else if (cursorValue.ValueKind != JsonValueKind.String || cursorValue.GetString() != "circle")
                    {
                        throw Reject("cursor must be circle or sphere");
                    }
                }

                bool splitting = true;
                if (request.TryGetProperty("splitting", out JsonElement splittingValue))
                {
                    if (splittingValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw Reject("splitting must be boolean");
                    }

                    splitting = splittingValue.GetBoolean();
                }

                // GLGizmoPainterBase：首点一个圆点，之后相邻两点之间一个胶囊。从相机看两端重合的胶囊（指针没动，或沿视线移动）在
                // TriangleSelector::Capsule2D 中退化（方向为零，网格上每一点都算在内，整个部件被涂满），这一步改为新点上的圆点。
                ran = true;
                for (int i = 0; i < hits.Count; i++)
                {
                    TriangleSelector.Cursor cursor = i == 0 || Degenerate(hits[i - 1].Hit, hits[i].Hit, camera, radius)
                        ? TriangleSelector.SinglePointCursor.CursorFactory(hits[i].Hit, camera, radius, cursorType, trafo, noClipping)
                        : TriangleSelector.DoublePointCursor.CursorFactory(hits[i - 1].Hit, hits[i].Hit, camera, radius, cursorType, trafo, noClipping);
                    selector.SelectPatch(hits[i].Facet, cursor, stateType, noTranslate, splitting, overhang);
                }
            }
            else
            {
                foreach (string key in (ReadOnlySpan<string>)["radius", "camera", "cursor", "splitting"])
                {
                    if (request.TryGetProperty(key, out _))
                    {
                        throw Reject(tool + " takes no " + key);
                    }
                }

                // 桶填充的角度 −1 = 关闭边沿检测，只按同色连通（照 Orca 2.5 GLGizmoMmuSegmentation）。
                float angle = !request.TryGetProperty("angle", out JsonElement angleValue) ? 30f
                    : tool == "bucket_fill" && angleValue.ValueKind == JsonValueKind.Number && angleValue.GetDouble() == -1.0 ? -1f
                    : Number(angleValue, "angle", 0.0, 90.0);
                ran = true;
                selector.SeedFillUnselectAllTriangles();
                if (tool == "smart_fill")
                {
                    selector.SeedFillSelectTriangles(hits[0].Hit, hits[0].Facet, noTranslate, noClipping, angle, overhang, true);
                }
                else
                {
                    selector.BucketFillSelectTriangles(hits[0].Hit, hits[0].Facet, noClipping, angle, true, true);
                }

                selector.SeedFillApplyOnTriangles(stateType);
            }
        }
        catch (PaintException) when (ran)
        {
            Forget(volume.Id);
            throw;
        }

        // 原版的 PaintSelector 只重序列化触到的原三角形，结果须与 serialize() 相同（ORCA_PAINT_VERIFY）；这里直接 serialize 再逐三角形比较。
        ImmutableArray<string?> next = ToStrings(selector.Serialize(), triangles);
        List<(int Triangle, string Text)> changed = Diff(previous, next, triangles);
        if (changed.Count == 0)
        {
            return new(state, delta is null ? null : DeltaFile((int)objectIndex, (int)volumeIndex, triangles, changed, target), delta);
        }

        DocumentState result = Replace(state, (int)objectIndex, (int)volumeIndex, volume, target, next);
        lock (Gate)
        {
            if (Cache.TryGetValue((volume.Id, target), out Entry? entry))
            {
                entry.Strings = PaintEdit.Strings(result.Objects[(int)objectIndex].Volumes[(int)volumeIndex], target);
            }
        }

        return new(result, delta is null ? null : DeltaFile((int)objectIndex, (int)volumeIndex, triangles, changed, target), delta);
    }

    /// <summary>
    /// 缝隙填充：<c>{"tool":"gap_fill","object","volume","area"}</c>，作用于整个部件；面积（部件网格坐标 mm²，0–5）小于 area 的同状态色块并入邻块〔Bambu
    /// TriangleSelectorPatch::update_selector_triangles〕。
    /// </summary>
    private static PaintStrokeResult GapFill(DocumentState state, JsonElement request, int objectIndex, int volumeIndex,
        DocumentVolume volume, PaintTarget target, ImmutableArray<string?> previous, int triangles, string? delta)
    {
        foreach (JsonProperty property in request.EnumerateObject())
        {
            if (property.Name is not ("tool" or "object" or "volume" or "delta" or "target" or "instance" or "area"))
            {
                throw Reject("gap_fill takes no " + property.Name);
            }
        }

        if (!request.TryGetProperty("area", out JsonElement areaValue))
        {
            throw Reject("gap_fill needs area");
        }

        float area = Number(areaValue, "area", 0.0, 5.0);
        ImmutableArray<string?> next;
        TriangleSelector selector = Selector(volume, target, previous);
        try
        {
            if (selector.GapFill(area) == 0)
            {
                return new(state, delta is null ? null : DeltaFile(objectIndex, volumeIndex, triangles, [], target), delta);
            }

            next = ToStrings(selector.Serialize(), triangles);
        }
        catch (PaintException)
        {
            Forget(volume.Id);
            throw;
        }

        List<(int Triangle, string Text)> changed = Diff(previous, next, triangles);
        if (changed.Count == 0)
        {
            return new(state, delta is null ? null : DeltaFile(objectIndex, volumeIndex, triangles, changed, target), delta);
        }

        DocumentState result = Replace(state, objectIndex, volumeIndex, volume, target, next);
        lock (Gate)
        {
            if (Cache.TryGetValue((volume.Id, target), out Entry? entry))
            {
                entry.Strings = PaintEdit.Strings(result.Objects[objectIndex].Volumes[volumeIndex], target);
            }
        }

        return new(result, delta is null ? null : DeltaFile(objectIndex, volumeIndex, triangles, changed, target), delta);
    }

    /// <summary>"clip"：[nx, ny, nz, offset]，部件网格坐标，有限数。</summary>
    private static TriangleSelector.ClippingPlane Clipping(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 4)
        {
            throw Reject("clip must be [nx,ny,nz,offset]");
        }

        Span<float> c = stackalloc float[4];
        for (int i = 0; i < 4; i++)
        {
            if (value[i].ValueKind != JsonValueKind.Number || !double.IsFinite(value[i].GetDouble()) || Math.Abs(value[i].GetDouble()) > 1e7)
            {
                throw Reject("clip must be finite");
            }

            c[i] = (float)value[i].GetDouble();
        }

        if (new Vec3f(c[0], c[1], c[2]).Norm() < 1e-9f)
        {
            throw Reject("clip normal must not be zero");
        }

        return TriangleSelector.ClippingPlane.FromArray(c);
    }

    /// <summary>
    /// 改耗材槽后的多色状态重映射：<c>{"origins":[…]}</c> 每个当前槽一项，为原槽号（0 起）或 −1；被删的槽的涂色回到 0。材料数多于槽数时，槽之后的（混色）状态不变。用新建的选择器（缺省边长）反序列化时按表映射，使合并的子三角形照原
    /// 版收拢。
    /// </summary>
    public static DocumentState Remap(DocumentState state, JsonElement request, int slots, int materials)
    {
        ArgumentNullException.ThrowIfNull(state);
        PaintEdit.RequireKeys(request, ["origins"], [], "Remap");
        JsonElement origins = request.GetProperty("origins");
        if (origins.ValueKind != JsonValueKind.Array || origins.GetArrayLength() != slots)
        {
            throw Reject("origins must list one entry per current filament slot (" + slots.ToString(CultureInfo.InvariantCulture) + ")");
        }

        EnforcerBlockerType[] map = EnforcerBlockerTypes.NewStateMap();
        if (materials > slots)
        {
            for (int id = slots + 1; id < map.Length; id++)
            {
                map[id] = (EnforcerBlockerType)(short)id;
            }
        }

        var seen = new bool[(int)EnforcerBlockerType.ExtruderMax + 1];
        int slot = 0;
        foreach (JsonElement o in origins.EnumerateArray())
        {
            long origin = PaintEdit.Index(o, "origin");
            if (origin < -1 || origin >= (long)EnforcerBlockerType.ExtruderMax)
            {
                throw Reject("origin outside -1..254");
            }

            if (origin >= 0)
            {
                if (seen[origin])
                {
                    throw Reject("origins must be distinct");
                }

                seen[origin] = true;
                map[origin + 1] = (EnforcerBlockerType)(short)(slot + 1);
            }

            slot++;
        }

        bool changed = false;
        ImmutableArray<DocumentObject>.Builder objects = state.Objects.ToBuilder();
        for (int oi = 0; oi < objects.Count; oi++)
        {
            ImmutableArray<DocumentVolume>.Builder vb = objects[oi].Volumes.ToBuilder();
            bool objectChanged = false;
            for (int vi = 0; vi < vb.Count; vi++)
            {
                DocumentVolume v = vb[vi];
                ImmutableArray<string?> strings = PaintEdit.Strings(v, PaintTarget.Color);
                if (v.Type != DocumentVolumeType.ModelPart || v.Derived is not null || PaintRender.Data(strings) is not { } data) // 派生零件只读
                {
                    continue;
                }

                var selector = new TriangleSelector(Vertices(v.Mesh), v.Mesh.Triangles);
                selector.Deserialize(data, true, EnforcerBlockerType.ExtruderMax, EnforcerBlockerType.None, EnforcerBlockerType.None, map);
                vb[vi] = PaintEdit.WithStrings(v, PaintTarget.Color, ToStrings(selector.Serialize(), v.Mesh.TriangleCount));
                Forget(v.Id);
                objectChanged = true;
            }

            // 贴花组的耗材按同一映射改。
            ImmutableArray<DocumentDecal> decals = DecalGuards.RemapFilaments(objects[oi].Decals, f => f >= 0 && f < map.Length ? (int)map[f] : f);
            if (objectChanged || decals != objects[oi].Decals)
            {
                objects[oi] = objects[oi] with { Volumes = vb.ToImmutable(), Decals = decals };
                changed = true;
            }
        }

        return changed ? state with { Objects = objects.ToImmutable() } : state;
    }

    /// <summary>当前耗材槽数：<c>filament_diameter</c> 的项数，没有为 1。</summary>
    public static int SlotCount(SessionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.TryGet("filament_diameter", out string text) && NativeOptionCodec.TryGetItems("filament_diameter", text, out string[] items) && items.Length > 0
            ? items.Length : 1;
    }

    /// <summary>把增量写到 <paramref name="path"/>；写不出抛 IoError。</summary>
    public static void WriteDelta(string path, byte[] bytes)
    {
        try
        {
            File.WriteAllBytes(path, bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new PaintException("Paint output cannot be written") { Code = "IoError" };
        }
    }

    private static TriangleSelector Selector(DocumentVolume volume, PaintTarget target, ImmutableArray<string?> strings)
    {
        lock (Gate)
        {
            (ulong, PaintTarget) key = (volume.Id, target);
            if (!Cache.TryGetValue(key, out Entry? entry) || !ReferenceEquals(entry.Mesh, volume.Mesh))
            {
                entry = new Entry { Mesh = volume.Mesh, Selector = new TriangleSelector(Vertices(volume.Mesh), volume.Mesh.Triangles, EdgeLimit), Strings = default };
                Cache[key] = entry;
            }

            entry.Used = ++clock;
            if (entry.Strings.IsDefault || !entry.Strings.Equals(strings))
            {
                if (PaintRender.Data(strings) is { } data)
                {
                    entry.Selector.Deserialize(data);
                }
                else
                {
                    entry.Selector.Reset();
                }

                entry.Strings = strings;
            }

            while (Cache.Count > CacheVolumes)
            {
                (ulong, PaintTarget) oldest = default;
                ulong used = ulong.MaxValue;
                foreach (KeyValuePair<(ulong, PaintTarget), Entry> kv in Cache)
                {
                    if (kv.Value.Used < used)
                    {
                        used = kv.Value.Used;
                        oldest = kv.Key;
                    }
                }

                Cache.Remove(oldest);
            }

            return entry.Selector;
        }
    }

    private static void Forget(ulong volume)
    {
        lock (Gate)
        {
            foreach (PaintTarget t in (ReadOnlySpan<PaintTarget>)[PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin])
            {
                Cache.Remove((volume, t));
            }
        }
    }

    private static DocumentState Replace(DocumentState state, int o, int v, DocumentVolume volume, PaintTarget target, ImmutableArray<string?> strings)
    {
        DocumentObject obj = state.Objects[o];
        return state with { Objects = state.Objects.SetItem(o, obj with { Volumes = obj.Volumes.SetItem(v, PaintEdit.WithStrings(volume, target, strings)) }) };
    }

    /// <summary>原版的退化判定：两点从相机看重合（垂直视线的分量不大于 1e-3 · 半径）。</summary>
    private static bool Degenerate(Vec3f a, Vec3f b, Vec3f camera, float radius)
    {
        Vec3f view = (a - camera).Normalized();
        Vec3f step = b - a;
        Vec3f across = step - (step.Dot(view) * view);
        return !(across.Norm() > 1e-3f * radius);
    }

    internal static ImmutableArray<string?> ToStrings(TriangleSplittingData data, int triangles)
    {
        var result = new string?[triangles];
        bool any = false;
        List<TriangleBitStreamMapping> map = data.TrianglesToSplit;
        for (int i = 0; i < map.Count; i++)
        {
            int begin = map[i].BitstreamStartIdx;
            int end = i + 1 < map.Count ? map[i + 1].BitstreamStartIdx : data.Bitstream.Count;
            var sb = new StringBuilder((end - begin) / 4);
            for (int at = begin; at + 4 <= end; at += 4)
            {
                int code = 0;
                for (int b = 0; b < 4; b++)
                {
                    code |= (data.Bitstream[at + b] ? 1 : 0) << b;
                }

                sb.Insert(0, (char)(code < 10 ? '0' + code : 'A' + code - 10));
            }

            if (sb.Length > 0)
            {
                result[map[i].TriangleIdx] = sb.ToString();
                any = true;
            }
        }

        return any ? [.. result] : [];
    }

    /// <summary>两份串中不同的三角形（现为未涂的写空串），按三角形次序。</summary>
    private static List<(int Triangle, string Text)> Diff(ImmutableArray<string?> before, ImmutableArray<string?> after, int triangles)
    {
        var changed = new List<(int, string)>();
        for (int t = 0; t < triangles; t++)
        {
            string? a = before.IsEmpty ? null : before[t];
            string? b = after.IsEmpty ? null : after[t];
            a = a is { Length: > 0 } ? a.ToUpperInvariant() : null;
            if (!string.Equals(a, b, StringComparison.Ordinal))
            {
                changed.Add((t, b ?? string.Empty));
            }
        }

        return changed;
    }

    /// <summary>增量文件：键按字典序、无空白；<c>target</c> 总是写。</summary>
    private static byte[] DeltaFile(int o, int v, int triangles, List<(int Triangle, string Text)> facets, PaintTarget target)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteStartArray("facets");
            foreach ((int t, string text) in facets)
            {
                w.WriteStartArray();
                w.WriteNumberValue(t);
                w.WriteStringValue(text);
                w.WriteEndArray();
            }

            w.WriteEndArray();
            w.WriteString("format", PaintEdit.DeltaFormat);
            w.WriteNumber("object", o);
            w.WriteString("target", PaintEdit.TargetName(target));
            w.WriteNumber("triangleCount", triangles);
            w.WriteNumber("volume", v);
            w.WriteEndObject();
        }

        return ms.ToArray();
    }

    private static string AbsolutePath(string path)
    {
        if (path.Length == 0 || path.Contains('\0', StringComparison.Ordinal))
        {
            throw Reject("Path must be nonempty UTF-8");
        }

        if (!Path.IsPathFullyQualified(path))
        {
            throw Reject("Path must be absolute");
        }

        return Path.GetFullPath(path);
    }

    /// <summary>三元数组，各为有限数且绝对值不超过 1e7，转 float。</summary>
    private static Vec3f Vector(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
        {
            throw Reject(name + " must be [x,y,z]");
        }

        var c = new float[3];
        for (int i = 0; i < 3; i++)
        {
            if (value[i].ValueKind != JsonValueKind.Number)
            {
                throw Reject(name + " must be numeric");
            }

            double v = value[i].GetDouble();
            if (!double.IsFinite(v) || Math.Abs(v) > 1e7)
            {
                throw Reject(name + " must be finite");
            }

            c[i] = (float)v;
        }

        return new Vec3f(c[0], c[1], c[2]);
    }

    /// <summary>有限数且在范围内；消息里的界照 std::to_string 写六位小数。</summary>
    private static float Number(JsonElement value, string name, double low, double high)
    {
        if (value.ValueKind != JsonValueKind.Number)
        {
            throw Reject(name + " must be a number");
        }

        double v = value.GetDouble();
        if (!double.IsFinite(v) || v < low || v > high)
        {
            throw Reject(name + " outside " + Bound(low) + ".." + Bound(high));
        }

        return (float)v;
    }

    /// <summary>std::to_string(double) 的写法（六位小数）；界只取这里用到的几个常数。</summary>
    private static string Bound(double v) => v switch
    {
        -1000000.0 => "-1000000.000000",
        0.0 => "0.000000",
        5.0 => "5.000000",
        0.01 => "0.010000",
        90.0 => "90.000000",
        1000.0 => "1000.000000",
        1000000.0 => "1000000.000000",
        _ => throw new ArgumentOutOfRangeException(nameof(v)),
    };

    private static float[] Vertices(DocumentMesh mesh)
    {
        var v = new float[mesh.CoordinatesMm.Length];
        for (int i = 0; i < v.Length; i++)
        {
            v[i] = (float)mesh.CoordinatesMm[i];
        }

        return v;
    }
}
