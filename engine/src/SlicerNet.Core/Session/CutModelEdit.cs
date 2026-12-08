using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mesh.Cut;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>
/// cut-model 的一次请求。<see cref="Plane"/> 为世界坐标的刚体切平面，行优先 4×4。可选项（照 Bambu Studio <c>GLGizmoAdvancedCut::perform_cut</c>）：
/// <see cref="FlipUpper"/> / <see cref="FlipLower"/> 该半转 Rx(π)；<see cref="CutToParts"/> 两半作同一对象的部件；<see cref="SeparateHalves"/>
/// 两半都留时上半沿实例 X 让开。缺省都为假。
/// </summary>
public sealed record CutModelRequest(
    int ObjectIndex, int InstanceIndex, ImmutableArray<double> Plane, bool KeepUpper, bool KeepLower, bool PlaceUpperOnCut, bool PlaceLowerOnCut, string OwnedPath,
    bool FlipUpper = false, bool FlipLower = false, bool CutToParts = false, bool SeparateHalves = false);

/// <summary>
/// cut-model：平面切割一个对象，保留上半 / 下半，可切面落床。只建候选，不发布。行为照原版（Lix CutUtils.cpp <c>Cut::perform_with_plane</c> 等）。
/// 涂色照原版 KeepPaint：切前存各部件的涂色与网格（切割空间），切后按几何重投到各结果部件（Lix <c>remap_painting</c>）。
/// </summary>
public static class CutModelEdit
{
    public const string ShapeMessage = "cut-model requires one object/instance, a rigid world cut plane, side/place flags and ownedPath.";
    public const string PathMessage = "cut-model requires a new absolute owned .3mf path.";
    public const string OwnedMessage = "Cut output cannot replace an existing file or a protected input.";

    private const int MaximumCutBytes = 32768;
    private const double MaximumMatrixMagnitude = 1e6;

    private static readonly string[] Fields = ["object", "instance", "planeTransform", "keepUpper", "keepLower", "placeUpperOnCut", "placeLowerOnCut", "ownedPath"];

    private static readonly string[] CutFields = ["planeTransform", "keepUpper", "keepLower", "placeUpperOnCut", "placeLowerOnCut"];

    /// <summary>可选的布尔字段；缺省为假。</summary>
    private static readonly string[] OptionalFields = ["flipUpper", "flipLower", "cutToParts", "separateHalves"];

    /// <summary>载荷检查（同 RC2 <c>ModelCutProtocol.ValidModel</c>）；返回 null 时 <paramref name="error"/> 为应答文本。</summary>
    public static CutModelRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaximumCutBytes
            || !Index(payload, "object", out int o) || !Index(payload, "instance", out int i)
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } p
            || !Flag(payload, "keepUpper", out bool upper) || !Flag(payload, "keepLower", out bool lower)
            || !Flag(payload, "placeUpperOnCut", out bool placeUpper) || !Flag(payload, "placeLowerOnCut", out bool placeLower)
            || !Options(payload, out (bool FlipUpper, bool FlipLower, bool Parts, bool Separate) options)
            || !(upper || lower) || !PartsConsistent(options, upper, lower, placeUpper, placeLower)
            || RigidMatrix(payload.GetProperty("planeTransform")) is not { } plane)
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
        return new CutModelRequest(o, i, plane, upper, lower, placeUpper, placeLower, full, options.FlipUpper, options.FlipLower, options.Parts, options.Separate);
    }

    /// <summary>在 <paramref name="current"/> 上应用请求；错误码与文本照原版（InvalidArgument / Unsupported / ImportFailed / IoError）。</summary>
    public static SessionOutcome Apply(DocumentState current, CutModelRequest r)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(r);
        if (r.ObjectIndex >= current.Objects.Length || r.InstanceIndex >= current.Objects[r.ObjectIndex].Instances.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", "Cut target outside the model");
        }

        if (Unsupported(current, r) is SessionOutcome refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        if (InstanceTransformEdit.IsLocked(current, layout, InstanceTransformEdit.Membership(current.Objects, layout)[r.ObjectIndex][r.InstanceIndex]))
        {
            return SessionOutcome.Fail("InvalidArgument", "Objects on a locked plate cannot be selected or edited.");
        }

        SessionOutcome built = Build(current, r, out List<int> added);
        if (!built.Succeeded)
        {
            return built;
        }

        ImmutableArray<DocumentObject> objects = built.State!.Objects;
        int?[][] after = InstanceTransformEdit.Membership(objects, layout);
        foreach (int o in added)
        {
            foreach (int? plate in after[o])
            {
                if (InstanceTransformEdit.IsLocked(current, layout, plate))
                {
                    return SessionOutcome.Fail("InvalidArgument", "Cut result would edit a locked plate");
                }
            }
        }

        return built;
    }

    /// <summary>
    /// 工程模式的切割参数（<c>project-cut</c> 的 <c>cut</c>）：恰为五个键、≤ 32768 字节、四个布尔、至少留一侧、刚体平面。
    /// 目标下标由调用方按实体 ID 查出；不合时返回 null。
    /// </summary>
    public static CutModelRequest? ParseCut(JsonElement cut, int objectIndex, int instanceIndex)
    {
        if (!ExactFields(cut, CutFields) || Encoding.UTF8.GetByteCount(cut.GetRawText()) > MaximumCutBytes
            || !Flag(cut, "keepUpper", out bool upper) || !Flag(cut, "keepLower", out bool lower)
            || !Flag(cut, "placeUpperOnCut", out bool placeUpper) || !Flag(cut, "placeLowerOnCut", out bool placeLower)
            || !Options(cut, out (bool FlipUpper, bool FlipLower, bool Parts, bool Separate) options)
            || !(upper || lower) || !PartsConsistent(options, upper, lower, placeUpper, placeLower)
            || RigidMatrix(cut.GetProperty("planeTransform")) is not { } plane)
        {
            return null;
        }

        return new CutModelRequest(objectIndex, instanceIndex, plane, upper, lower, placeUpper, placeLower, string.Empty,
            options.FlipUpper, options.FlipLower, options.Parts, options.Separate);
    }

    /// <summary>原版 <c>bridge_cut_unsupported</c> 的前提检查（模型模式与工程模式共用）；通过时 null。</summary>
    internal static SessionOutcome? Precheck(DocumentState s, CutModelRequest r) => Unsupported(s, r);

    /// <summary>
    /// 原版 <c>bridge_cut_candidate</c>（模型模式与工程模式共用）：成功时为切后的状态（源对象删去，块追加在末尾，ID 从会话计数续分），
    /// <paramref name="added"/> 为新对象的下标；切不成时 ImportFailed。
    /// </summary>
    internal static SessionOutcome Build(DocumentState current, CutModelRequest r, out List<int> added)
    {
        ImmutableArray<DocumentObject> objects;
        ulong next = current.NextId;
        try
        {
            (objects, added) = Candidate(current.Objects, r, ref next);
        }
        catch (InvalidOperationException e)
        {
            added = [];
            return SessionOutcome.Fail("ImportFailed", e.Message);
        }

        return SessionOutcome.Ok(current with { Objects = objects, NextId = next });
    }

    // ---------------------------------------------------------------- 前提

    private static SessionOutcome? Unsupported(DocumentState s, CutModelRequest r)
    {
        DocumentObject o = s.Objects[r.ObjectIndex];
        if (DecalGuards.RefuseStructural(o) is { } decals)
        {
            return decals; // 有贴花的对象不切割、不做几何工具
        }

        if (o.Instances.Length != 1)
        {
            return Refuse("Cut currently requires an object with exactly one instance");
        }

        bool cutInfo = CutInfo.Of(s, o, out bool unreadable) is not null;
        bool ranges = !unreadable && LayerRangesEdit.HasRanges(s, o, out unreadable); // 会话的高度范围；未解析的对象照旧看源包
        if (unreadable)
        {
            return SessionOutcome.Fail("IoError", "The source 3MF changed or cannot be read.");
        }

        if (cutInfo)
        {
            return Refuse("Cutting objects with existing connectors or cut relationships is not supported");
        }

        if (ranges || !o.LayerHeightProfile.IsDefaultOrEmpty)
        {
            return Refuse("Cutting objects with height-range settings or variable layer heights is not supported");
        }


        return null;
    }

    private static SessionOutcome Refuse(string message) => SessionOutcome.Fail("Unsupported", message);

    private static bool IsPainted(DocumentVolume v)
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

            foreach (string? x in a)
            {
                if (!string.IsNullOrEmpty(x))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>原版 <c>ModelObject::is_cut()</c>（对象摘要的 <c>cut</c>；"替换为 STL""从磁盘重新加载"在切割对象上不可用）：判断见 <see cref="CutInfo.IsCut"/>。</summary>
    public static bool IsCutObject(DocumentState s, DocumentObject o) => CutInfo.IsCut(s, o);

    // ---------------------------------------------------------------- 候选

    /// <summary>原版 <c>bridge_cut_candidate</c>：平面须穿过实体部件；按 <c>Cut::perform_with_plane</c> 切；逐块检查实体；删源对象，块依次追加在末尾，各实例只沿 Z 落床（XY 不动）。</summary>
    private static (ImmutableArray<DocumentObject>, List<int>) Candidate(ImmutableArray<DocumentObject> objects, CutModelRequest r, ref ulong next)
    {
        DocumentObject source = objects[r.ObjectIndex];
        DocumentInstance inst = source.Instances[r.InstanceIndex];
        Affine34 plane = FromRowMajor(r.Plane);
        Affine34 planeInverse = RigidInverse(plane);

        double below = double.PositiveInfinity, above = double.NegativeInfinity;
        foreach (DocumentVolume v in source.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            Affine34 t = planeInverse.Then(inst.Transform).Then(v.Transform);
            double[] c = v.Mesh.CoordinatesMm;
            for (int k = 0; k + 2 < c.Length; k += 3)
            {
                // 原版顶点为 float，cast<double>() 后再乘。
                double z = t.Apply((float)c[k], (float)c[k + 1], (float)c[k + 2]).Z;
                if (!double.IsFinite(z))
                {
                    throw new InvalidOperationException("Source geometry must be finite");
                }

                below = Math.Min(below, z);
                above = Math.Max(above, z);
            }
        }

        if (!(below < -1e-6 && above > 1e-6))
        {
            throw new InvalidOperationException("Cut plane must pass through the model's solid bounds");
        }

        Affine34 local = plane with { A03 = plane.A03 - inst.Transform.A03, A13 = plane.A13 - inst.Transform.A13, A23 = plane.A23 - inst.Transform.A23 };
        List<DocumentObject> pieces = PerformWithPlane(source, inst, local, r, ref next);
        if (pieces.Count == 0)
        {
            throw new InvalidOperationException("Cut produced no retained solid");
        }

        if (pieces.Count != (r.CutToParts ? 1 : (r.KeepUpper ? 1 : 0) + (r.KeepLower ? 1 : 0)))
        {
            throw new InvalidOperationException("A requested cut half is empty; move the plane inside the model");
        }

        foreach (DocumentObject piece in pieces)
        {
            bool solid = false;
            foreach (DocumentVolume v in piece.Volumes)
            {
                if (v.Type != DocumentVolumeType.ModelPart || v.Mesh.TriangleCount == 0)
                {
                    continue;
                }

                float[] f = Floats(v.Mesh);
                foreach (float x in f)
                {
                    if (!float.IsFinite(x))
                    {
                        throw new InvalidOperationException("Cut produced nonfinite geometry");
                    }
                }

                double volume6 = 0;
                int[] t = v.Mesh.Triangles;
                for (int k = 0; k + 2 < t.Length; k += 3)
                {
                    int a = t[k] * 3, b = t[k + 1] * 3, c = t[k + 2] * 3;
                    double bx = f[b], by = f[b + 1], bz = f[b + 2], cx = f[c], cy = f[c + 1], cz = f[c + 2];
                    volume6 += (f[a] * ((by * cz) - (bz * cy))) + (f[a + 1] * ((bz * cx) - (bx * cz))) + (f[a + 2] * ((bx * cy) - (by * cx)));
                }

                if (!double.IsFinite(volume6) || Math.Abs(volume6) <= 1e-9 || MeshSplit.OpenEdges(f.Length / 3, t) != 0)
                {
                    throw new InvalidOperationException("Cut produced an empty or non-manifold solid; the original model was kept");
                }

                solid = true;
            }

            if (!solid)
            {
                throw new InvalidOperationException("A requested cut half is empty; move the plane inside the model");
            }
        }

        ImmutableArray<DocumentObject>.Builder builder = objects.ToBuilder();
        builder.RemoveAt(r.ObjectIndex);
        var indices = new List<int>();
        foreach (DocumentObject piece in pieces)
        {
            // 切割结果放到床上：只平移 Z，保留盘上 XY。
            ImmutableArray<DocumentInstance>.Builder dropped = piece.Instances.ToBuilder();
            for (int i = 0; i < dropped.Count; i++)
            {
                double z = InstanceMinZ(piece, dropped[i].Transform);
                if (!double.IsFinite(z))
                {
                    throw new InvalidOperationException("Cut produced invalid bounds");
                }

                dropped[i] = dropped[i] with { Transform = dropped[i].Transform with { A23 = dropped[i].Transform.A23 - z } };
            }

            indices.Add(builder.Count);
            builder.Add(piece with { Instances = dropped.MoveToImmutable() });
        }

        return (builder.ToImmutable(), indices);
    }

    /// <summary>
    /// <c>Cut::perform_with_plane</c>（无连接件、无 KeepAsParts）：实体部件变到切平面坐标切开，各半变回实例坐标作新部件（居中）；
    /// 修饰件不切，带上实例线性部分，按与切平面的位置分到上 / 下半；各半重置实例变换（只留平移，切面落床时转到切面朝下），删去与实体包围盒不相交的修饰件。
    /// 结果次序：上半、下半。
    /// </summary>
    private static List<DocumentObject> PerformWithPlane(DocumentObject mo, DocumentInstance inst, Affine34 cut, CutModelRequest r, ref ulong next)
    {
        Affine34 instanceMatrix = inst.Transform with { A03 = 0, A13 = 0, A23 = 0 };

        // inverse_cut_matrix = R⁻¹ · T(−offset)；切平面为刚体，R⁻¹ = Rᵀ。
        Affine34 rotationInverse = Transpose(cut with { A03 = 0, A13 = 0, A23 = 0 });
        Affine34 inverseCut = rotationInverse.Then(Affine34.Identity with { A03 = -cut.A03, A13 = -cut.A13, A23 = -cut.A23 });

        var upper = new List<DocumentVolume>();
        var lower = new List<DocumentVolume>();
        var saved = new List<SavedPainting>();
        foreach (DocumentVolume volume in mo.Volumes)
        {
            if (SavePainting(volume, instanceMatrix) is { } painting)
            {
                saved.Add(painting);
            }

            if (volume.Type != DocumentVolumeType.ModelPart)
            {
                ModifierCut(volume, instanceMatrix, inverseCut, r, upper, lower, ref next);
            }
            else if (volume.Mesh.TriangleCount != 0)
            {
                SolidPartCut(volume, instanceMatrix, inverseCut, cut, r, upper, lower, ref next);
            }
        }

        var result = new List<DocumentObject>();
        if (r.CutToParts)
        {
            if (upper.Count > 0)
            {
                result.Add(Finish(mo, inst, upper, Affine34.Identity, 0, ref next, deleteModifiers: false));
            }
        }
        else
        {
            // reset_instance_transformation：旋转 = (flip ? Rx(π) : I) · (place_on_cut ? R⁻¹ : I)；上半 flip = FlipUpper，下半 flip =
            // PlaceOnCutLower || FlipLower。
            Affine34 placeUpper = Rotation(r.FlipUpper, r.PlaceUpperOnCut, rotationInverse);
            Affine34 placeLower = Rotation(r.PlaceLowerOnCut || r.FlipLower, r.PlaceLowerOnCut, rotationInverse);

            // separateHalves（Bambu 的两半输出）：两半都在时上半沿源实例的 X 让开 1.1 倍自身宽度，对象名加 _A / _B。不带时同 Lix（不让开、不改名）。
            bool split = r.SeparateHalves && r.KeepUpper && r.KeepLower;
            if (r.KeepUpper && upper.Count > 0)
            {
                result.Add(Finish(mo, inst, upper, placeUpper, split ? 1.1 : 0, ref next, suffix: split ? "_A" : ""));
            }

            if (r.KeepLower && lower.Count > 0)
            {
                result.Add(Finish(mo, inst, lower, placeLower, 0, ref next, suffix: split ? "_B" : ""));
            }
        }

        // Cut::finalize：每份存下的涂色依次叠到每个结果对象的每个模型部件上（keep_existing_paint）。
        foreach (SavedPainting painting in saved)
        {
            for (int i = 0; i < result.Count; i++)
            {
                ImmutableArray<DocumentVolume>.Builder vb = result[i].Volumes.ToBuilder();
                for (int k = 0; k < vb.Count; k++)
                {
                    if (vb[k].Type == DocumentVolumeType.ModelPart)
                    {
                        vb[k] = RestorePainting(vb[k], painting);
                    }
                }

                result[i] = result[i] with { Volumes = vb.MoveToImmutable() };
            }
        }

        return result;
    }

    /// <summary>存下的涂色：切割空间的网格与四个通道的细分数据（次序同 <see cref="PaintTarget"/>）。</summary>
    private sealed record SavedPainting(float[] Vertices, int[] Triangles, TriangleSplittingData?[] Data);

    private static readonly PaintTarget[] Targets = [PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin];

    /// <summary><c>ModelVolume::save_painting</c>：有涂色的非空模型部件，网格乘 实例线性部分 · 部件矩阵（左手系时翻转三角形）。</summary>
    private static SavedPainting? SavePainting(DocumentVolume volume, Affine34 instanceMatrix)
    {
        if (volume.Type != DocumentVolumeType.ModelPart || volume.Mesh.TriangleCount == 0 || !IsPainted(volume))
        {
            return null;
        }

        var data = new TriangleSplittingData?[Targets.Length];
        for (int i = 0; i < Targets.Length; i++)
        {
            data[i] = PaintRender.Data(PaintEdit.Strings(volume, Targets[i]));
        }

        Affine34 m = instanceMatrix.Then(volume.Transform);
        int[] t = (int[])volume.Mesh.Triangles.Clone();
        if (Determinant(m) < 0)
        {
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                (t[k], t[k + 1]) = (t[k + 1], t[k]);
            }
        }

        return new SavedPainting(Transform(Floats(volume.Mesh), m), t, data);
    }

    /// <summary>
    /// <c>ModelVolume::restore_painting(saved, true)</c>：各通道把存下的涂色按几何重投到部件网格上，与部件已有的涂色合并；
    /// 部件网格乘平移（居中量）回到切割空间。重投结果为空时该通道不变。
    /// </summary>
    private static DocumentVolume RestorePainting(DocumentVolume volume, SavedPainting saved)
    {
        float[]? vertices = null;
        for (int i = 0; i < Targets.Length; i++)
        {
            if (saved.Data[i] is not { } source)
            {
                continue;
            }

            vertices ??= Floats(volume.Mesh);
            TriangleSplittingData remapped = TriangleSelector.RemapPainting(
                saved.Vertices, saved.Triangles, source, vertices, volume.Mesh.Triangles,
                Affine34.Identity with { A03 = volume.Transform.A03, A13 = volume.Transform.A13, A23 = volume.Transform.A23 },
                PaintRender.Data(PaintEdit.Strings(volume, Targets[i])));
            if (remapped.Bitstream.Count > 0)
            {
                volume = PaintEdit.WithStrings(volume, Targets[i], PaintStroke.ToStrings(remapped, volume.Mesh.TriangleCount));
            }
        }

        return volume;
    }

    /// <summary>
    /// <c>process_volume_cut</c> + <c>process_solid_part_cut</c>：网格（float）乘 inverse_cut · 实例线性部分 · 部件矩阵，左手系时翻转三角形；
    /// 在 z = 0 处切（封口）；各半乘回切平面矩阵，作新部件（名、设置照源部件），居中。
    /// </summary>
    private static void SolidPartCut(
        DocumentVolume volume, Affine34 instanceMatrix, Affine34 inverseCut, Affine34 cut, CutModelRequest r,
        List<DocumentVolume> upper, List<DocumentVolume> lower, ref ulong next)
    {
        Affine34 m = inverseCut.Then(instanceMatrix).Then(volume.Transform);
        float[] v = Transform(Floats(volume.Mesh), m);
        int[] t = (int[])volume.Mesh.Triangles.Clone();
        if (Determinant(m) < 0)
        {
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                (t[k], t[k + 1]) = (t[k + 1], t[k]);
            }
        }

        // 原版 process_volume_cut 两个输出都要（cut_mesh 的 upper、lower 指针均非空）。
        (CutMesh? up, CutMesh? low) = MeshCut.Cut(v, t, 0f, triangulateCaps: true);
        if (r.CutToParts)
        {
            if (up is { Triangles.Length: > 0 })
            {
                upper.Add(CutVolume(up, volume, cut, ref next, "_A"));
            }

            if (low is { Triangles.Length: > 0 })
            {
                upper.Add(CutVolume(low, volume, cut, ref next, "_B"));
            }

            return;
        }

        if (r.KeepUpper && up is { Triangles.Length: > 0 })
        {
            upper.Add(CutVolume(up, volume, cut, ref next));
        }

        if (r.KeepLower && low is { Triangles.Length: > 0 })
        {
            lower.Add(CutVolume(low, volume, cut, ref next));
        }
    }

    /// <summary><c>add_cut_volume</c>：网格乘切平面矩阵（float 存），<c>add_volume(mesh)</c> 居中（部件变换原为单位阵，平移 = 居中量）。</summary>
    private static DocumentVolume CutVolume(CutMesh mesh, DocumentVolume src, Affine34 cut, ref ulong next, string suffix = "")
    {
        float[] v = Transform(mesh.Vertices, cut);
        (DocumentMesh centred, double cx, double cy, double cz) = Centre(v, mesh.Triangles);
        Affine34 t = Affine34.Identity with { A03 = cx, A13 = cy, A23 = cz };
        return new DocumentVolume(next++, src.Name + suffix, DocumentVolumeType.ModelPart, centred, t, src.Config, [])
        {
            Exact = src.Exact,
            SourceCleared = true,
        };
    }

    /// <summary>
    /// <c>process_modifier_cut</c>：修饰件不切，变换改为 实例线性部分 · 部件矩阵；
    /// 在切平面坐标下包围盒 min z ≥ 0 或跨过平面进上半，max z ≤ 0 或跨过平面进下半。
    /// </summary>
    private static void ModifierCut(
        DocumentVolume volume, Affine34 instanceMatrix, Affine34 inverseCut, CutModelRequest r,
        List<DocumentVolume> upper, List<DocumentVolume> lower, ref ulong next)
    {
        Affine34 matrix = instanceMatrix.Then(volume.Transform);
        if (r.CutToParts)
        {
            upper.Add(volume with { Id = next++, Transform = matrix }); // CutToParts：修饰件全进上半对象
            return;
        }

        (double minZ, double maxZ) = ZRange(volume.Mesh, inverseCut.Then(matrix));
        bool crossed = minZ <= 0 && maxZ >= 0;
        if (r.KeepUpper && (minZ >= 0 || crossed))
        {
            upper.Add(volume with { Id = next++, Transform = matrix });
        }

        if (r.KeepLower && (maxZ <= 0 || crossed))
        {
            lower.Add(volume with { Id = next++, Transform = matrix });
        }
    }

    /// <summary>
    /// <c>clone_for_cut</c> + <c>post_process</c>：对象名、设置照源对象；实例重置为 平移 + <paramref name="rotation"/>
    /// （源实例不保留 Z 旋转与缩放；原版经欧拉角往返，这里直接用旋转矩阵，差在末位）；再删去与实体包围盒不相交的修饰件。
    /// </summary>
    private static DocumentObject Finish(
        DocumentObject mo, DocumentInstance inst, List<DocumentVolume> volumes, Affine34 rotation, double separate, ref ulong next, bool deleteModifiers = true, string suffix = "")
    {
        Affine34 it = rotation with { A03 = inst.Transform.A03, A13 = inst.Transform.A13, A23 = inst.Transform.A23 };
        if (separate > 0)
        {
            // reset_instance_transformation(is_set_offset)：部件网格（未乘部件矩阵）包围盒的 X 宽 × 1.1，沿源实例去缩放（左手系先乘 scale(-1, 1, 1)）后的 X 轴平移。
            (double, double, double, double, double, double)? raw = null;
            foreach (DocumentVolume v in volumes)
            {
                raw = Union(raw, Box(v.Mesh, Affine34.Identity));
            }

            if (raw is { } b)
            {
                Affine34 l = inst.Transform;
                double nx = Math.Sqrt((l.A00 * l.A00) + (l.A10 * l.A10) + (l.A20 * l.A20));
                double sign = Determinant(l) < 0 ? -1 : 1;
                double d = (b.Item4 - b.Item1) * separate * sign / (nx > 0 ? nx : 1);
                it = it with { A03 = it.A03 + (l.A00 * d), A13 = it.A13 + (l.A10 * d), A23 = it.A23 + (l.A20 * d) };
            }
        }

        var kept = new List<DocumentVolume>(volumes);
        (double, double, double, double, double, double)? box = null;
        foreach (DocumentVolume v in kept)
        {
            if (v.Type == DocumentVolumeType.ModelPart)
            {
                box = Union(box, Box(v.Mesh, it.Then(v.Transform)));
            }
        }

        for (int i = kept.Count - 1; i >= 0; i--)
        {
            if (deleteModifiers && kept[i].Type != DocumentVolumeType.ModelPart && (box is not { } b || !Intersects(b, Box(kept[i].Mesh, it.Then(kept[i].Transform)))))
            {
                kept.RemoveAt(i);
            }
        }

        return mo with
        {
            Id = next++,
            Name = mo.Name + suffix,
            LayerHeightProfile = [],
            Volumes = [.. kept],
            Instances = [new DocumentInstance(next, it, inst.Printable, inst.AutoDrop) { LoadedId = next++ }],
            SourceObject = 0,
        };
    }

    /// <summary><c>get_instance_min_z</c>：世界 z 最小值 = 实体部件顶点（float）乘 实例线性部分 · 部件矩阵 的最小 z（原版用凸包，顶点子集，最小值相同）。</summary>
    private static double InstanceMinZ(DocumentObject o, Affine34 instance)
    {
        Affine34 mi = instance with { A03 = 0, A13 = 0, A23 = 0 };
        double min = double.MaxValue;
        foreach (DocumentVolume v in o.Volumes)
        {
            if (v.Type == DocumentVolumeType.ModelPart)
            {
                min = Math.Min(min, ZRange(v.Mesh, mi.Then(v.Transform)).Min);
            }
        }

        // 没有实体部件时按 0（原版 min_z == DBL_MAX 时置 0），再加实例 Z 平移。
        return (min == double.MaxValue ? 0 : min) + instance.A23;
    }

    // ---- 网格与矩阵 ----

    private static float[] Floats(DocumentMesh m)
    {
        double[] c = m.CoordinatesMm;
        var f = new float[c.Length];
        for (int i = 0; i < c.Length; i++)
        {
            f[i] = (float)c[i];
        }

        return f;
    }

    /// <summary><c>its_transform</c>：v = (T · v.cast&lt;double&gt;()).cast&lt;float&gt;()。</summary>
    private static float[] Transform(float[] v, Affine34 m)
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

    /// <summary><c>center_geometry_after_creation</c>：包围盒中心（float 顶点）不为零时网格平移 −(float)中心，返回中心作部件平移。</summary>
    private static (DocumentMesh Mesh, double X, double Y, double Z) Centre(float[] v, int[] t)
    {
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
        bool shift = cx != 0 || cy != 0 || cz != 0;
        float fx = -(float)cx, fy = -(float)cy, fz = -(float)cz;
        var coords = new double[v.Length];
        for (int i = 0; i + 2 < v.Length; i += 3)
        {
            coords[i] = shift ? v[i] + fx : v[i];
            coords[i + 1] = shift ? v[i + 1] + fy : v[i + 1];
            coords[i + 2] = shift ? v[i + 2] + fz : v[i + 2];
        }

        return shift ? (new DocumentMesh(coords, t), cx, cy, cz) : (new DocumentMesh(coords, t), 0, 0, 0);
    }

    private static (double Min, double Max) ZRange(DocumentMesh mesh, Affine34 m)
    {
        double min = double.MaxValue, max = double.MinValue;
        double[] c = mesh.CoordinatesMm;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            double z = m.Apply((float)c[k], (float)c[k + 1], (float)c[k + 2]).Z;
            min = Math.Min(min, z);
            max = Math.Max(max, z);
        }

        return (min, max);
    }

    private static (double, double, double, double, double, double) Box(DocumentMesh mesh, Affine34 m)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
        double[] c = mesh.CoordinatesMm;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            (double x, double y, double z) = m.Apply((float)c[k], (float)c[k + 1], (float)c[k + 2]);
            (x0, y0, z0) = (Math.Min(x0, x), Math.Min(y0, y), Math.Min(z0, z));
            (x1, y1, z1) = (Math.Max(x1, x), Math.Max(y1, y), Math.Max(z1, z));
        }

        return (x0, y0, z0, x1, y1, z1);
    }

    private static (double, double, double, double, double, double) Union(
        (double, double, double, double, double, double)? a, (double X0, double Y0, double Z0, double X1, double Y1, double Z1) b) =>
        a is not { } p ? b : (Math.Min(p.Item1, b.X0), Math.Min(p.Item2, b.Y0), Math.Min(p.Item3, b.Z0), Math.Max(p.Item4, b.X1), Math.Max(p.Item5, b.Y1), Math.Max(p.Item6, b.Z1));

    /// <summary>BoundingBoxBase::intersects：各轴 min ≤ 对方 max 且 max ≥ 对方 min。</summary>
    private static bool Intersects(
        (double X0, double Y0, double Z0, double X1, double Y1, double Z1) a, (double X0, double Y0, double Z0, double X1, double Y1, double Z1) b) =>
        a.X0 <= b.X1 && a.X1 >= b.X0 && a.Y0 <= b.Y1 && a.Y1 >= b.Y0 && a.Z0 <= b.Z1 && a.Z1 >= b.Z0;

    private static Affine34 FromRowMajor(ImmutableArray<double> m) =>
        new(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11]);

    private static Affine34 Transpose(Affine34 m) => new(m.A00, m.A10, m.A20, 0, m.A01, m.A11, m.A21, 0, m.A02, m.A12, m.A22, 0);

    private static Affine34 RigidInverse(Affine34 m)
    {
        Affine34 rt = Transpose(m);
        (double x, double y, double z) = rt.Apply(m.A03, m.A13, m.A23);
        return rt with { A03 = -x, A13 = -y, A23 = -z };
    }

    /// <summary>(flip ? Rx(π) : I) · (place ? R⁻¹ : I)〔Bambu CutUtils.cpp 349–357〕。</summary>
    private static Affine34 Rotation(bool flip, bool place, Affine34 rotationInverse) =>
        (flip ? RotationXPi() : Affine34.Identity).Then(place ? rotationInverse : Affine34.Identity);

    private static Affine34 RotationXPi() => new(1, 0, 0, 0, 0, Math.Cos(Math.PI), -Math.Sin(Math.PI), 0, 0, Math.Sin(Math.PI), Math.Cos(Math.PI), 0);

    private static double Determinant(Affine34 m) =>
        (m.A00 * ((m.A11 * m.A22) - (m.A12 * m.A21))) - (m.A01 * ((m.A10 * m.A22) - (m.A12 * m.A20))) + (m.A02 * ((m.A10 * m.A21) - (m.A11 * m.A20)));

    // ---------------------------------------------------------------- 载荷

    /// <summary>
    /// RC2 <c>ModelCutProtocol.ValidMatrix(rigid: true)</c>：16 个有限数、绝对值 ≤ 1e6、末行 0 0 0 1、行列式 1（±1e-6）、RᵀR 与 I 近似（同 Eigen isApprox 1e-6）。
    /// </summary>
    private static ImmutableArray<double>? RigidMatrix(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 16)
        {
            return null;
        }

        var m = new double[16];
        int i = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out double n) || !double.IsFinite(n) || Math.Abs(n) > MaximumMatrixMagnitude)
            {
                return null;
            }

            m[i++] = n;
        }

        const double epsilon = 1e-6;
        if (m[12] != 0 || m[13] != 0 || m[14] != 0 || m[15] != 1)
        {
            return null;
        }

        double det = (m[0] * ((m[5] * m[10]) - (m[6] * m[9]))) - (m[1] * ((m[4] * m[10]) - (m[6] * m[8]))) + (m[2] * ((m[4] * m[9]) - (m[5] * m[8])));
        if (!double.IsFinite(det) || Math.Abs(det) <= 1e-12 || Math.Abs(det - 1) > epsilon)
        {
            return null;
        }

        double difference = 0, norm = 0;
        for (int a = 0; a < 3; a++)
        {
            for (int b = 0; b < 3; b++)
            {
                double dot = (m[a] * m[b]) + (m[4 + a] * m[4 + b]) + (m[8 + a] * m[8 + b]);
                double delta = dot - (a == b ? 1 : 0);
                difference += delta * delta;
                norm += dot * dot;
            }
        }

        return difference > epsilon * epsilon * Math.Min(norm, 3) ? null : [.. m];
    }

    private static bool Flag(JsonElement value, string key, out bool b)
    {
        JsonElement e = value.GetProperty(key);
        b = e.ValueKind == JsonValueKind.True;
        return e.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    /// <summary>四个可选布尔（缺省假）；给了而不是布尔时不合格。</summary>
    private static bool Options(JsonElement value, out (bool FlipUpper, bool FlipLower, bool Parts, bool Separate) options)
    {
        var v = new bool[OptionalFields.Length];
        for (int k = 0; k < OptionalFields.Length; k++)
        {
            if (value.TryGetProperty(OptionalFields[k], out _) && !Flag(value, OptionalFields[k], out v[k]))
            {
                options = default;
                return false;
            }
        }

        options = (v[0], v[1], v[2], v[3]);
        return true;
    }

    /// <summary>"切割为零件"时两半都留、不落床、不翻转、不让开（Bambu 勾上时强制 keep 两半、清掉 place / rotate；后处理只重置实例变换）。</summary>
    private static bool PartsConsistent((bool FlipUpper, bool FlipLower, bool Parts, bool Separate) o, bool upper, bool lower, bool placeUpper, bool placeLower) =>
        !o.Parts || (upper && lower && !placeUpper && !placeLower && !o.FlipUpper && !o.FlipLower && !o.Separate);

    private static bool Index(JsonElement value, string key, out int n) =>
        (n = 0) == 0 && value.GetProperty(key).ValueKind == JsonValueKind.Number && value.GetProperty(key).TryGetInt32(out n) && n >= 0;

    private static bool ExactFields(JsonElement value, string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new SortedSet<string>(StringComparer.Ordinal);
        int optional = 0;
        foreach (JsonProperty p in value.EnumerateObject())
        {
            bool known = Array.IndexOf(fields, p.Name) >= 0;
            if ((!known && Array.IndexOf(OptionalFields, p.Name) < 0) || !seen.Add(p.Name))
            {
                return false;
            }

            optional += known ? 0 : 1;
        }

        return seen.Count - optional == fields.Length;
    }
}
