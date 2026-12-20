using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mesh.Boolean;

namespace SlicerNet.Core.Session;

/// <summary>geometry-tools 的一次请求（S-WRK-001）。</summary>
public sealed record GeometryToolsRequest(string Operation, int A, int B, int Triangles, int ObjectIndex, int InstanceIndex, string OwnedPath);

/// <summary>geometry-tools（S-WRK-001）：拆成对象、拆成部件、简化、布尔运算（union / difference / intersection，经 snmcut 调 mcut；原生库缺失时回 Unsupported）。只建候选，不发布。
/// 行为照原版〔RC2 model_geometry_tools.inc；Lix MeshBoolean.cpp、Model.cpp〕。</summary>
public static class GeometryToolsEdit
{
    public const string ShapeMessage = "geometry-tools requires one object/instance, a rigid world cut plane, side/place flags and ownedPath.";
    public const string PathMessage = "geometry-tools requires a new absolute owned .3mf path.";
    public const string OwnedMessage = "Geometry output cannot replace an existing file or a protected input.";

    private static readonly string[] Fields = ["operation", "a", "b", "triangles", "object", "instance", "ownedPath"];

    private static readonly string[] OptionFields = ["operation", "a", "b", "triangles"];

    /// <summary>载荷检查（同 RC2 <c>GeometryToolsProtocol.ValidModel</c> 与 Worker 的路径检查）；返回 null 时 <paramref name="error"/> 为应答文本。</summary>
    public static GeometryToolsRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || payload.GetRawText().Length > 32768
            || payload.GetProperty("operation") is not { ValueKind: JsonValueKind.String } op
            || op.GetString() is not ("splitObjects" or "splitParts" or "union" or "difference" or "intersection" or "simplify")
            || !Index(payload, "a", out int a) || !Index(payload, "b", out int b) || !Index(payload, "object", out int o) || !Index(payload, "instance", out int i)
            || payload.GetProperty("triangles") is not { ValueKind: JsonValueKind.Number } t || !t.TryGetInt32(out int triangles) || triangles is < 4 or > 10_000_000
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } p)
        {
            return null;
        }

        string? path = p.GetString();
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32768 || path.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetExtension(path), ".3mf", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = e.Message;
            return null;
        }

        error = OwnedMessage;
        if (File.Exists(full) || Directory.Exists(full) || !Directory.Exists(Path.GetDirectoryName(full)))
        {
            return null;
        }

        error = null;
        return new GeometryToolsRequest(op.GetString()!, a, b, triangles, o, i, full);
    }

    /// <summary>在 <paramref name="current"/> 上应用请求；错误码与文本照原版（InvalidArgument / Unsupported / ImportFailed / IoError）。</summary>
    public static SessionOutcome Apply(DocumentState current, GeometryToolsRequest r)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(r);
        if (r.ObjectIndex >= current.Objects.Length || r.InstanceIndex >= current.Objects[r.ObjectIndex].Instances.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", "Geometry target outside model");
        }

        if (Unsupported(current, r) is SessionOutcome refused)
        {
            return refused;
        }

        // 盘锁〔model_geometry_tools.inc〕：目标实例所在盘锁定，或结果进入锁定盘时拒绝。
        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        if (InstanceTransformEdit.IsLocked(current, layout, InstanceTransformEdit.Membership(current.Objects, layout)[r.ObjectIndex][r.InstanceIndex]))
        {
            return SessionOutcome.Fail("InvalidArgument", "Objects on a locked plate cannot be edited");
        }

        SessionOutcome built = Build(current, r, out List<int> changed);
        if (!built.Succeeded)
        {
            return built;
        }

        ImmutableArray<DocumentObject> objects = built.State!.Objects;
        int?[][] after = InstanceTransformEdit.Membership(objects, layout);
        foreach (int o in changed)
        {
            foreach (int? plate in after[o])
            {
                if (InstanceTransformEdit.IsLocked(current, layout, plate))
                {
                    return SessionOutcome.Fail("InvalidArgument", "Result enters a locked plate");
                }
            }
        }

        return built;
    }

    /// <summary>工程模式的选项（<c>project-geometry-tools</c> 的 <c>options</c>）：恰为 operation、a、b、triangles 四键、≤ 32768 字节、a / b 为非负 int、triangles 为
    /// 4..10000000。不合时返回 null。</summary>
    public static GeometryToolsRequest? ParseOptions(JsonElement options, int objectIndex, int instanceIndex)
    {
        if (!ExactFields(options, OptionFields) || System.Text.Encoding.UTF8.GetByteCount(options.GetRawText()) > 32768
            || options.GetProperty("operation") is not { ValueKind: JsonValueKind.String } op
            || op.GetString() is not ("splitObjects" or "splitParts" or "union" or "difference" or "intersection" or "simplify")
            || !Index(options, "a", out int a) || !Index(options, "b", out int b)
            || options.GetProperty("triangles") is not { ValueKind: JsonValueKind.Number } t || !t.TryGetInt32(out int triangles) || triangles is < 4 or > 10_000_000)
        {
            return null;
        }

        return new GeometryToolsRequest(op.GetString()!, a, b, triangles, objectIndex, instanceIndex, string.Empty);
    }

    /// <summary>原版 <c>geometry_unsupported</c> 的前提检查（模型模式与工程模式共用）；通过时 null。</summary>
    internal static SessionOutcome? Precheck(DocumentState s, GeometryToolsRequest r) => Unsupported(s, r);

    /// <summary>原版 <c>geometry_candidate</c>（模型模式与工程模式共用）：成功时为结果状态，<paramref name="changed"/> 为新建或改动的对象下标（拆成对象时源对象删去、新对象追加在末尾）；做不成时
    /// ImportFailed。</summary>
    internal static SessionOutcome Build(DocumentState current, GeometryToolsRequest r, out List<int> changed)
    {
        ImmutableArray<DocumentObject> objects;
        ulong next = current.NextId;
        try
        {
            (objects, changed) = r.Operation switch
            {
                "splitObjects" => SplitObjects(current.Objects, r.ObjectIndex, ref next),
                "splitParts" => SplitParts(current.Objects, r.ObjectIndex, ref next),
                "simplify" => Simplify(current.Objects, r, ref next),
                _ => Boolean(current.Objects, r, ref next),
            };
        }
        catch (InvalidOperationException e)
        {
            changed = [];
            return SessionOutcome.Fail("ImportFailed", e.Message);
        }

        return SessionOutcome.Ok(current with { Objects = objects, NextId = next });
    }

    // ---------------------------------------------------------------- 前提

    /// <summary>原版 <c>geometry_unsupported</c>〔model_geometry_tools.inc〕；snmcut 原生库缺失时布尔运算另回 Unsupported。</summary>
    private static SessionOutcome? Unsupported(DocumentState s, GeometryToolsRequest r)
    {
        DocumentObject o = s.Objects[r.ObjectIndex];
        if (DecalGuards.RefuseStructural(o) is { } decals)
        {
            return decals; // 有贴花的对象不切割、不做几何工具
        }

        if (o.Instances.Length != 1)
        {
            return Refuse("Topology tools require one whole object with one instance");
        }

        if (!o.LayerHeightProfile.IsDefaultOrEmpty || CutInfo.Of(s, o, out bool unreadable) is not null || (!unreadable && LayerRangesEdit.HasRanges(s, o, out unreadable)))
        {
            return Refuse("Topology tools do not support cut connectors, height ranges or variable layers");
        }

        if (unreadable)
        {
            return SessionOutcome.Fail("IoError", "The source 3MF changed or cannot be read.");
        }

        bool split = r.Operation is "splitObjects" or "splitParts";
        foreach (DocumentVolume v in o.Volumes)
        {
            if (v.Mesh.TriangleCount == 0 || v.Mesh.VertexCount == 0)
            {
                return Refuse("Topology tools require nonempty meshes");
            }

            // 文字 / SVG 浮雕部件（text_configuration、emboss_shape）同拒：导入时带透传的浮雕元数据，原版同样拒绝。
            if (v.Type != DocumentVolumeType.ModelPart || v.Emboss is not null)
            {
                return Refuse("Topology tools require ordinary solid parts, without text, modifiers or negative volumes");
            }

            // 简化不拒涂色：照原版 GLGizmoSimplify::apply_simplify 先 clear_before_change_mesh 清掉整个对象的涂色（见 Simplify）。
            if (!split && r.Operation != "simplify" && IsPainted(v))
            {
                return Refuse("Boolean and simplification cannot preserve facet painting; clear painting first");
            }
        }

        if (r.Operation == "simplify" && r.A >= o.Volumes.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", "Simplify part outside object");
        }

        if (r.Operation is "union" or "difference" or "intersection")
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                float[] verts = Floats(v.Mesh);
                if (MeshSplit.OpenEdges(verts.Length / 3, v.Mesh.Triangles) != 0 || SelfIntersection.DoesSelfIntersect(verts, v.Mesh.Triangles))
                {
                    return Refuse("Boolean requires closed meshes without self intersections");
                }
            }

            if (o.Volumes.Length != 2 || r.A >= 2 || r.B >= 2 || r.A == r.B)
            {
                return Refuse("Boolean requires exactly two ordinary parts in one object");
            }

            if (!SameConfig(o.Volumes[r.A].ExactConfig, o.Volumes[r.B].ExactConfig))
            {
                return Refuse("Boolean parts must have identical material and print settings");
            }

            if (!McutBoolean.Available)
            {
                return Refuse("Mesh booleans are not available in this engine yet");
            }
        }

        return null;
    }

    private static SessionOutcome Refuse(string message) => SessionOutcome.Fail("Unsupported", message);

    private static bool SameConfig(ImmutableSortedDictionary<string, string> a, ImmutableSortedDictionary<string, string> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out string? other) || !string.Equals(kv.Value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsPainted(DocumentVolume v)
    {
        if (Any(v.PaintColor))
        {
            return true;
        }

        foreach (KeyValuePair<string, ImmutableArray<string?>> kv in v.OtherPaint)
        {
            if (Any(kv.Value))
            {
                return true;
            }
        }

        return false;

        static bool Any(ImmutableArray<string?> a)
        {
            if (a.IsDefaultOrEmpty)
            {
                return false;
            }

            foreach (string? s in a)
            {
                if (!string.IsNullOrEmpty(s))
                {
                    return true;
                }
            }

            return false;
        }
    }

    // ---- 拆成对象 ----

    /// <summary>拆成对象〔Lix ModelObject::split〕：多个模型部件时每个部件成一个对象；只有一个时按连通拆块（少于 3 个面的块丢掉）。新对象追加在末尾，原对象删去；对象设置 = 原对象设置叠部件设置，部件设置清空；
    /// 网格居中后部件平移量并入实例平移。</summary>
    private static (ImmutableArray<DocumentObject>, List<int>) SplitObjects(ImmutableArray<DocumentObject> objects, int index, ref ulong next)
    {
        DocumentObject o = objects[index];
        bool multi = o.Volumes.Length > 1;
        var pieces = new List<(DocumentVolume Volume, Piece Mesh, int Count, int Counter)>();
        foreach (DocumentVolume v in o.Volumes)
        {
            if (!multi)
            {
                List<Piece> split = SplitVolume(v, out _);
                var kept = split.FindAll(p => p.Triangles.Length / 3 >= 3);
                for (int k = 0; k < kept.Count; k++)
                {
                    pieces.Add((v, kept[k], kept.Count, k + 1));
                }
            }
            else if (v.Mesh.TriangleCount >= 3)
            {
                pieces.Add((v, Whole(v), 1, 1));
            }
        }

        if (pieces.Count < 2)
        {
            throw new InvalidOperationException("The object has no disconnected shells or separate parts to split");
        }

        DocumentInstance inst = o.Instances[0];
        var builder = objects.ToBuilder();
        builder.RemoveAt(index);
        var changed = new List<int>();
        foreach ((DocumentVolume v, Piece p, int count, int counter) in pieces)
        {
            (DocumentMesh mesh, Affine34 volume) = Centre(p, v.Transform, out (double X, double Y, double Z) centre);
            if (multi)
            {
                // 多零件对象：每个零件原样搬成一个对象，网格不动，只把部件平移并入实例；装配矩阵照抄，装配视图不变。
                mesh = v.Mesh;
                volume = v.Transform;
                centre = (0, 0, 0);
            }


            // 原版：实例平移 += 实例线性部分 · 部件平移，部件平移清零。
            (double sx, double sy, double sz) = Linear(inst.Transform, volume.A03, volume.A13, volume.A23);
            Affine34 it = inst.Transform with { A03 = inst.Transform.A03 + sx, A13 = inst.Transform.A13 + sy, A23 = inst.Transform.A23 + sz };
            volume = volume with { A03 = 0, A13 = 0, A23 = 0 };

            ImmutableSortedDictionary<string, string> cfg = o.Config.SetItems(v.Config);
            ImmutableSortedDictionary<string, string> exact = o.Exact.SetItems(v.Exact);
            ulong oid = next++, vid = next++, iid = next++;
            var volumeNew = new DocumentVolume(vid, v.Name, v.Type, mesh, volume, DocumentState.EmptySettings, Remap(v.PaintColor, p.SourceTriangles))
            {
                // GUID：多零件对象按零件拆成对象时照带；单零件按连通拆块时第一块强制新 GUID、其余块没有（提交时补新的），原零件在装配视图里消失。
                PartGuid = multi ? v.PartGuid : counter == 1 ? Guid.NewGuid().ToString("D") : null,
                OtherPaint = RemapOther(v.OtherPaint, p.SourceTriangles),
                SourceCleared = true,
                // 装配位置不变：零件的装配矩阵照抄原部件的，补上网格居中量〔Bambu Studio Model.cpp〕。
                Assemble = AssemblePose.Shifted(AssemblePose.Volume(v), centre.X, centre.Y, centre.Z),
            };
            var obj = new DocumentObject(
                oid,
                count == 1 ? v.Name : o.Name + "_" + counter.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cfg,
                [],
                [volumeNew],
                [new DocumentInstance(iid, it, inst.Printable, inst.AutoDrop)
                {
                    LoadedId = iid,
                    // 新对象的实例照抄原实例的装配位置；单零件拆出的块进入装配视图时照 set_assembly_pos 摆到右侧。
                    Assemble = inst.Assemble,
                    AssembleInitialized = multi && inst.AssembleInitialized,
                    AssembleDeferred = !multi,
                    OffsetToAssembly = inst.OffsetToAssembly,
                }])
            {
                Exact = exact,
            };
            builder.Add(obj);
            changed.Add(builder.Count - 1);
        }

        return (builder.ToImmutable(), changed);
    }

    // ---- 拆成部件 ----

    /// <summary>拆成部件〔Lix ModelVolume::split〕：拆出的第一块替换原部件，其余紧随其后插入；各块居中后平移 = 居中量 + 原平移，名为 原名_序号，<c>extruder</c> 设为原部件的耗材；之后删去没有三维凸包的部件。
    /// </summary>
    private static (ImmutableArray<DocumentObject>, List<int>) SplitParts(ImmutableArray<DocumentObject> objects, int index, ref ulong next)
    {
        DocumentObject o = objects[index];
        var volumes = new List<DocumentVolume>(o.Volumes);
        int added = 0;
        for (int vi = volumes.Count - 1; vi >= 0; vi--)
        {
            // 删去平面部件后下标可能越界（原版 RC2 同处为未定义行为），越界的跳过。
            if (vi >= volumes.Count)
            {
                continue;
            }

            DocumentVolume v = volumes[vi];
            List<Piece> split = SplitVolume(v, out _);
            if (split.Count <= 1)
            {
                continue;
            }

            int extruder = OwnExtruder(v.Config) is int own && own != 0 ? own : OwnExtruder(o.Config) ?? 0;
            var made = new List<DocumentVolume>();
            int idx = 0;
            foreach (Piece p in split)
            {
                if (p.Triangles.Length == 0)
                {
                    continue;
                }

                Affine34 t0 = v.Transform with { A03 = 0, A13 = 0, A23 = 0 };
                (DocumentMesh mesh, Affine34 t) = Centre(p, t0, out (double X, double Y, double Z) centre);
                t = t with { A03 = t.A03 + v.Transform.A03, A13 = t.A13 + v.Transform.A13, A23 = t.A23 + v.Transform.A23 };
                made.Add(new DocumentVolume(
                    next++,
                    v.Name + "_" + (idx + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    v.Type,
                    mesh,
                    t,
                    v.Config.SetItem("extruder", extruder.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    Remap(v.PaintColor, p.SourceTriangles))
                {
                    OtherPaint = RemapOther(v.OtherPaint, p.SourceTriangles),
                    Exact = v.Exact.Remove("extruder"),
                    SourceCleared = true,
                    // ModelVolume::split：第一块强制新 GUID，其余块没有（提交时补新的）。
                    PartGuid = idx == 0 ? Guid.NewGuid().ToString("D") : null,
                    // 各块的装配矩阵 = 原部件的装配矩阵 · 平移(居中量)〔Bambu Studio Model.cpp〕。
                    Assemble = AssemblePose.Shifted(AssemblePose.Volume(v), centre.X, centre.Y, centre.Z),
                });
                idx++;
            }

            volumes.RemoveAt(vi);
            volumes.InsertRange(vi, made);

            // 原版此后删去该对象所有凸包退化的部件，返回值随之减。
            int removed = volumes.RemoveAll(x => MeshSplit.IsFlat(Floats(x.Mesh)));
            idx -= removed;
            if (idx > 1)
            {
                added += idx - 1;
            }
        }

        if (added == 0)
        {
            throw new InvalidOperationException("The object has no disconnected shells to split into parts");
        }

        DocumentObject edited = o with { Volumes = [.. volumes] };
        return (objects.SetItem(index, edited), [index]);
    }

    private static int? OwnExtruder(ImmutableSortedDictionary<string, string> cfg) =>
        cfg.ContainsKey("extruder") ? SessionLookup.OwnInt(cfg, "extruder") : null;

    // ---------------------------------------------------------------- 简化

    /// <summary>简化〔RC2 model_geometry_tools.inc；Lix QuadricEdgeCollapse.cpp〕：目标须小于当前三角形数；结果须非空、顶点有限，否则保留原网格回 ImportFailed（不要求封闭，同 Bambu
    /// Studio）。换网格前照原版 <c>Plater::clear_before_change_mesh</c>〔Snapmaker Orca 2.4.1 Plater.cpp:23484〕清掉整个对象每个部件的四种涂色（支撑、Z 缝、多色、绒毛表面），
    /// 不只是被简化的部件。</summary>
    private static (ImmutableArray<DocumentObject>, List<int>) Simplify(ImmutableArray<DocumentObject> objects, GeometryToolsRequest r, ref ulong next)
    {
        DocumentObject o = objects[r.ObjectIndex];
        DocumentVolume v = o.Volumes[r.A];
        if (v.Mesh.TriangleCount <= r.Triangles)
        {
            throw new InvalidOperationException("Target must be smaller than current triangle count");
        }

        (float[] verts, int[] tris) = QuadricEdgeCollapse.Simplify(Floats(v.Mesh), v.Mesh.Triangles, (uint)r.Triangles);

        // 简化不要求结果封闭：Bambu 的 apply_simplify 直接 set_mesh，不查开放边；原网格本就有开放边（扫描件、非流形边）时结果也开放。
        DocumentVolume edited = Replaced(v, verts, tris, ref next, requireClosed: false);
        DocumentObject obj = o with { Volumes = ClearedPaint(o.Volumes).SetItem(r.A, edited) };
        return (objects.SetItem(r.ObjectIndex, obj), [r.ObjectIndex]);
    }

    /// <summary>原版 <c>clear_before_change_mesh</c>：每个部件的 supported / seam / mmu_segmentation / fuzzy_skin 涂色清空。</summary>
    private static ImmutableArray<DocumentVolume> ClearedPaint(ImmutableArray<DocumentVolume> volumes)
    {
        ImmutableArray<DocumentVolume>.Builder b = volumes.ToBuilder();
        for (int i = 0; i < b.Count; i++)
        {
            foreach (PaintTarget t in ChangeMeshClears)
            {
                b[i] = PaintEdit.WithStrings(b[i], t, []);
            }
        }

        return b.ToImmutable();
    }

    private static readonly PaintTarget[] ChangeMeshClears = [PaintTarget.Support, PaintTarget.Seam, PaintTarget.Color, PaintTarget.FuzzySkin];

    // ---- 布尔运算 ----

    /// <summary>布尔运算〔Lix MeshBoolean.cpp <c>make_boolean</c>〕：两部件网格按各自部件变换转到对象坐标（float），做 并 / A 减 B / 交，结果按 A 的部件变换逆回去，换入部件 A 后删去部件 B。
    /// 只剩一个部件时照 <c>delete_volume</c> 把部件变换并入实例。</summary>
    private static (ImmutableArray<DocumentObject>, List<int>) Boolean(ImmutableArray<DocumentObject> objects, GeometryToolsRequest r, ref ulong next)
    {
        DocumentObject o = objects[r.ObjectIndex];
        DocumentVolume v = o.Volumes[r.A];
        DocumentVolume w = o.Volumes[r.B];
        string op = r.Operation switch
        {
            "union" => "UNION",
            "difference" => "A_NOT_B",
            _ => "INTERSECTION",
        };
        List<(float[] Vertices, int[] Triangles)> result = McutBoolean.MakeBoolean(
            Transformed(Floats(v.Mesh), v.Transform), v.Mesh.Triangles, Transformed(Floats(w.Mesh), w.Transform), w.Mesh.Triangles, op);
        if (result.Count == 0)
        {
            throw new InvalidOperationException("Boolean produced an empty result; original kept");
        }

        // 原版 TriangleMesh::merge 把其余结果并到第一个（make_boolean 至多给一个）。
        var verts = new List<float>(result[0].Vertices);
        var tris = new List<int>(result[0].Triangles);
        for (int k = 1; k < result.Count; k++)
        {
            int offset = verts.Count / 3;
            verts.AddRange(result[k].Vertices);
            foreach (int t in result[k].Triangles)
            {
                tris.Add(t + offset);
            }
        }

        // 布尔结果是新零件，没有 GUID，提交时补新的：原零件在装配模型里找不到源而删去，结果作为新零件追加。
        DocumentVolume edited = Replaced(v, Transformed([.. verts], Inverse(v.Transform)), [.. tris], ref next) with { PartGuid = null };
        var volumes = o.Volumes.SetItem(r.A, edited).RemoveAt(r.B);
        ImmutableArray<DocumentInstance> instances = o.Instances;
        if (volumes.Length == 1)
        {
            DocumentVolume only = volumes[0];
            instances = instances.Select(i => i with { Transform = i.Transform.Then(only.Transform) }).ToImmutableArray();
            volumes = [only with { Transform = Affine34.Identity, Id = next++ }];
        }

        DocumentObject obj = o with { Volumes = volumes, Instances = instances };
        return (objects.SetItem(r.ObjectIndex, obj), [r.ObjectIndex]);
    }

    /// <summary>换网格的共同收尾：结果须非空、封闭、顶点有限，否则保留原网格回 ImportFailed；换新网格、新 ID、清涂色，部件变换不变。<paramref name="requireClosed"/> 为 false（简化）时只要求非空、顶点有限。
    /// </summary>
    private static DocumentVolume Replaced(DocumentVolume v, float[] verts, int[] tris, ref ulong next, bool requireClosed = true)
    {
        if (tris.Length == 0 || (requireClosed && MeshSplit.OpenEdges(verts.Length / 3, tris) != 0))
        {
            throw new InvalidOperationException("Operation produced an empty or open mesh; original kept");
        }

        foreach (float x in verts)
        {
            if (!float.IsFinite(x))
            {
                throw new InvalidOperationException("Operation produced invalid vertices");
            }
        }

        var coords = new double[verts.Length];
        for (int k = 0; k < verts.Length; k++)
        {
            coords[k] = verts[k];
        }

        return v with
        {
            Id = next++,
            Mesh = new DocumentMesh(coords, tris),
            PaintColor = [],
            OtherPaint = ImmutableSortedDictionary.Create<string, ImmutableArray<string?>>(StringComparer.Ordinal),
        };
    }

    /// <summary>原版 <c>its_transform</c>：每个顶点按 double 施加变换后截为 float（不翻转三角形）。</summary>
    internal static float[] Transformed(float[] v, Affine34 m)
    {
        var o = new float[v.Length];
        for (int i = 0; i + 2 < v.Length; i += 3)
        {
            (double x, double y, double z) = m.Apply(v[i], v[i + 1], v[i + 2]);
            o[i] = (float)x;
            o[i + 1] = (float)y;
            o[i + 2] = (float)z;
        }

        return o;
    }

    /// <summary>仿射逆（Eigen <c>Transform::inverse(Affine)</c>）：线性部分按伴随阵求逆，平移 = −L⁻¹·t。</summary>
    internal static Affine34 Inverse(Affine34 m)
    {
        double c00 = (m.A11 * m.A22) - (m.A12 * m.A21);
        double c10 = (m.A12 * m.A20) - (m.A10 * m.A22);
        double c20 = (m.A10 * m.A21) - (m.A11 * m.A20);
        double det = (m.A00 * c00) + (m.A01 * c10) + (m.A02 * c20);
        double inv = 1 / det;
        double i00 = c00 * inv, i01 = ((m.A02 * m.A21) - (m.A01 * m.A22)) * inv, i02 = ((m.A01 * m.A12) - (m.A02 * m.A11)) * inv;
        double i10 = c10 * inv, i11 = ((m.A00 * m.A22) - (m.A02 * m.A20)) * inv, i12 = ((m.A02 * m.A10) - (m.A00 * m.A12)) * inv;
        double i20 = c20 * inv, i21 = ((m.A01 * m.A20) - (m.A00 * m.A21)) * inv, i22 = ((m.A00 * m.A11) - (m.A01 * m.A10)) * inv;
        double t0 = -((i00 * m.A03) + (i01 * m.A13) + (i02 * m.A23));
        double t1 = -((i10 * m.A03) + (i11 * m.A13) + (i12 * m.A23));
        double t2 = -((i20 * m.A03) + (i21 * m.A13) + (i22 * m.A23));
        return new Affine34(i00, i01, i02, t0, i10, i11, i12, t1, i20, i21, i22, t2);
    }

    // ---- 网格辅助 ----

    private sealed record Piece(float[] Vertices, int[] Triangles, int[] SourceTriangles);

    internal static float[] Floats(DocumentMesh m)
    {
        double[] c = m.CoordinatesMm;
        var f = new float[c.Length];
        for (int i = 0; i < c.Length; i++)
        {
            f[i] = (float)c[i];
        }

        return f;
    }

    private static Piece Whole(DocumentVolume v)
    {
        var src = new int[v.Mesh.TriangleCount];
        for (int i = 0; i < src.Length; i++)
        {
            src[i] = i;
        }

        return new Piece(Floats(v.Mesh), v.Mesh.Triangles, src);
    }

    private static List<Piece> SplitVolume(DocumentVolume v, out int count)
    {
        var list = new List<Piece>();
        foreach (MeshPiece p in MeshSplit.Split(Floats(v.Mesh), v.Mesh.Triangles))
        {
            list.Add(new Piece(p.Vertices, p.Triangles, p.SourceTriangles));
        }

        count = list.Count;
        return list;
    }

    /// <summary>居中〔Lix ModelVolume::center_geometry_after_creation〕：包围盒中心不为零时网格按 float 平移 −中心，部件平移 += 中心（原版直接加在平移上，不乘部件线性部分）。</summary>
    private static (DocumentMesh Mesh, Affine34 Transform) Centre(Piece p, Affine34 transform, out (double X, double Y, double Z) centre)
    {
        float[] v = p.Vertices;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int i = 0; i + 2 < v.Length; i += 3)
        {
            minX = Math.Min(minX, v[i]);
            minY = Math.Min(minY, v[i + 1]);
            minZ = Math.Min(minZ, v[i + 2]);
            maxX = Math.Max(maxX, v[i]);
            maxY = Math.Max(maxY, v[i + 1]);
            maxZ = Math.Max(maxZ, v[i + 2]);
        }

        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2, cz = (minZ + maxZ) / 2;
        centre = (cx, cy, cz);
        var coords = new double[v.Length];
        bool shift = cx != 0 || cy != 0 || cz != 0;
        float fx = -(float)cx, fy = -(float)cy, fz = -(float)cz;
        for (int i = 0; i + 2 < v.Length; i += 3)
        {
            coords[i] = shift ? v[i] + fx : v[i];
            coords[i + 1] = shift ? v[i + 1] + fy : v[i + 1];
            coords[i + 2] = shift ? v[i + 2] + fz : v[i + 2];
        }

        // 优于原版：原版 center_geometry_after_creation 把局部居中量直接加到平移，旋转或缩放的部件拆分后世界几何会移位；这里加 线性部分·居中量，世界几何不动。
        (double lx, double ly, double lz) = Linear(transform, cx, cy, cz);
        Affine34 t = shift ? transform with { A03 = transform.A03 + lx, A13 = transform.A13 + ly, A23 = transform.A23 + lz } : transform;
        return (new DocumentMesh(coords, p.Triangles), t);
    }

    private static (double, double, double) Linear(Affine34 m, double x, double y, double z) => (
        ((m.A00 * x) + (m.A01 * y)) + (m.A02 * z),
        ((m.A10 * x) + (m.A11 * y)) + (m.A12 * z),
        ((m.A20 * x) + (m.A21 * y)) + (m.A22 * z));

    /// <summary>涂色随三角形带到块里（原版按几何重映射，块内三角形与源三角形一一对应时结果相同）。</summary>
    private static ImmutableArray<string?> Remap(ImmutableArray<string?> paint, int[] source)
    {
        if (paint.IsDefaultOrEmpty)
        {
            return paint;
        }

        var b = ImmutableArray.CreateBuilder<string?>(source.Length);
        foreach (int t in source)
        {
            b.Add(t < paint.Length ? paint[t] : null);
        }

        return b.MoveToImmutable();
    }

    private static ImmutableSortedDictionary<string, ImmutableArray<string?>> RemapOther(ImmutableSortedDictionary<string, ImmutableArray<string?>> other, int[] source)
    {
        ImmutableSortedDictionary<string, ImmutableArray<string?>>.Builder b = other.ToBuilder();
        foreach (KeyValuePair<string, ImmutableArray<string?>> kv in other)
        {
            b[kv.Key] = Remap(kv.Value, source);
        }

        return b.ToImmutable();
    }

    private static bool Index(JsonElement value, string key, out int n) =>
        (n = 0) == 0 && value.GetProperty(key).ValueKind == JsonValueKind.Number && value.GetProperty(key).TryGetInt32(out n) && n >= 0;

    private static bool ExactFields(JsonElement value, string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in value.EnumerateObject())
        {
            if (Array.IndexOf(fields, p.Name) < 0 || !seen.Add(p.Name))
            {
                return false;
            }
        }

        return seen.Count == fields.Length;
    }
}
