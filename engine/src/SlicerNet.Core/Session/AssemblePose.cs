using System;
using System.Collections.Immutable;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>装配视图的位置：原版 <c>ModelInstance</c> / <c>ModelVolume</c> 的 assemble 变换的读取、首次记录与补位。不进切片。</summary>
public static class AssemblePose
{
    /// <summary>
    /// 实例在装配视图里的矩阵：记录的矩阵（未记录为单位阵）的旋转部分配上打印变换的缩放，平移照记录
    /// （原版 <c>m_assemble_scalling_factor_dirty</c>：打印变换一改就把缩放同步过来）。
    /// </summary>
    public static Affine34 Instance(DocumentInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        Affine34 raw = instance.Assemble ?? Affine34.Identity;
        (double sx, double sy, double sz) = PaintLinAlg.ScalingFactor(instance.Transform);
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || !double.IsFinite(sz) || Rotation(raw) is not { } r)
        {
            return raw;
        }

        return new Affine34(
            r[0] * sx, r[1] * sy, r[2] * sz, raw.A03,
            r[3] * sx, r[4] * sy, r[5] * sz, raw.A13,
            r[6] * sx, r[7] * sy, r[8] * sz, raw.A23);
    }

    /// <summary>m · 平移(x, y, z)：平移加上 m 的线性部分作用在 (x, y, z) 上。</summary>
    public static Affine34 Shifted(Affine34 m, double x, double y, double z) => m with
    {
        A03 = m.A03 + (((m.A00 * x) + (m.A01 * y)) + (m.A02 * z)),
        A13 = m.A13 + (((m.A10 * x) + (m.A11 * y)) + (m.A12 * z)),
        A23 = m.A23 + (((m.A20 * x) + (m.A21 * y)) + (m.A22 * z)),
    };

    /// <summary>零件在装配视图里相对实例的矩阵（原版 <c>ModelVolume::get_assemble_transformation</c>：未记录时取零件变换）。</summary>
    public static Affine34 Volume(DocumentVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return volume.Assemble ?? volume.Transform;
    }

    /// <summary>
    /// Eigen <c>computeRotationScaling</c> 的旋转部分（原版 <c>extract_rotation_matrix</c>）：U·diag(1, 1, x)·Vᵀ，
    /// x = sign det(U·Vᵀ)；行主序 3×3。输入非有限时 null。
    /// </summary>
    internal static double[]? Rotation(Affine34 t)
    {
        double[] a = [t.A00, t.A01, t.A02, t.A10, t.A11, t.A12, t.A20, t.A21, t.A22];
        if (!PaintLinAlg.JacobiSvd3(a, out double[] u, out double[] v, out _))
        {
            return null;
        }

        var uvt = new double[9];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                uvt[(i * 3) + j] = (u[(i * 3) + 0] * v[(j * 3) + 0]) + (u[(i * 3) + 1] * v[(j * 3) + 1]) + (u[(i * 3) + 2] * v[(j * 3) + 2]);
            }
        }

        double det = (uvt[0] * ((uvt[4] * uvt[8]) - (uvt[5] * uvt[7]))) - (uvt[3] * ((uvt[1] * uvt[8]) - (uvt[2] * uvt[7])))
            + (uvt[6] * ((uvt[1] * uvt[5]) - (uvt[2] * uvt[4])));
        double x = det < 0 ? -1.0 : 1.0;
        var r = new double[9];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                r[(i * 3) + j] = (u[(i * 3) + 0] * v[(j * 3) + 0]) + (u[(i * 3) + 1] * v[(j * 3) + 1]) + (x * u[(i * 3) + 2] * v[(j * 3) + 2]);
            }
        }

        return r;
    }

    /// <summary>读入或新建模型时记下装配位置：没记录的实例取当前打印变换，没记录的模型零件取当前零件变换。</summary>
    public static DocumentObject Initialize(DocumentObject o)
    {
        ArgumentNullException.ThrowIfNull(o);
        ImmutableArray<DocumentInstance>.Builder? instances = null;
        for (int i = 0; i < o.Instances.Length; i++)
        {
            if (!o.Instances[i].AssembleInitialized)
            {
                instances ??= o.Instances.ToBuilder();
                instances[i] = o.Instances[i] with { Assemble = o.Instances[i].Transform, AssembleInitialized = true };
            }
        }

        ImmutableArray<DocumentVolume>.Builder? volumes = null;
        for (int v = 0; v < o.Volumes.Length; v++)
        {
            if (o.Volumes[v].Assemble is null && o.Volumes[v].Type == DocumentVolumeType.ModelPart)
            {
                volumes ??= o.Volumes.ToBuilder();
                volumes[v] = o.Volumes[v] with { Assemble = o.Volumes[v].Transform };
            }
        }

        if (instances is null && volumes is null)
        {
            return o;
        }

        return o with
        {
            Instances = instances?.ToImmutable() ?? o.Instances,
            Volumes = volumes?.ToImmutable() ?? o.Volumes,
        };
    }

    /// <summary>
    /// 补位（原版进入装配视图前的 "Heal missing assemble poses"）：有实例未记录装配位置的对象依次照 <c>Model::set_assembly_pos</c> 摆放。
    /// 复制、粘贴、切割得到的实例（原版拷贝构造把已记录标志清掉）在提交时走这里。没有这样的对象时原样返回。
    /// </summary>
    public static DocumentState Heal(DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ImmutableArray<DocumentObject> objects = state.Objects;
        bool changed = false;
        for (int o = 0; o < objects.Length; o++)
        {
            bool missing = false;
            foreach (DocumentInstance i in objects[o].Instances)
            {
                missing |= !i.AssembleInitialized && !i.AssembleDeferred;
            }

            if (missing && SetAssemblyPos(objects, o) is { } placed)
            {
                objects = objects.SetItem(o, placed);
                changed = true;
            }
        }

        return changed ? state with { Objects = objects } : state;
    }

    /// <summary>
    /// 原版 <c>Model::set_assembly_pos</c>：只有这一个对象时放在 (0, 0, 高/2)；否则放在其他对象的装配包围盒右侧 10 mm、贴地（z = 高/2），
    /// 第 2 个起的实例沿 Y 依次排开（间隔 = 对象 Y 向尺寸 + 10）。只改平移，旋转照旧。其他对象没有包围盒时不动（null）。
    /// </summary>
    internal static DocumentObject? SetAssemblyPos(ImmutableArray<DocumentObject> objects, int index)
    {
        DocumentObject target = objects[index];
        if (Box(target) is not { } box)
        {
            return null;
        }

        (double sx, double sy, double sz) = (box.Max.X - box.Min.X, box.Max.Y - box.Min.Y, box.Max.Z - box.Min.Z);
        double x, y, z;
        if (objects.Length == 1)
        {
            (x, y, z) = (0, 0, sz / 2);
        }
        else
        {
            Bounds? scene = null;
            for (int o = 0; o < objects.Length; o++)
            {
                if (o != index && Box(objects[o]) is { } b)
                {
                    scene = scene is { } s ? s.Merge(b) : b;
                }
            }

            if (scene is not { } all)
            {
                return null;
            }

            x = ((all.Min.X + all.Max.X) / 2) + ((all.Max.X - all.Min.X) / 2.0 + (sx / 2.0)) + 10;
            y = (all.Min.Y + all.Max.Y) / 2;
            z = sz / 2;
        }

        var instances = target.Instances.ToBuilder();
        for (int i = 0; i < instances.Count; i++)
        {
            if (i >= 1)
            {
                y += sy + 10;
            }

            Affine34 raw = instances[i].Assemble ?? Affine34.Identity;
            instances[i] = instances[i] with { Assemble = raw with { A03 = x, A13 = y, A23 = z }, AssembleInitialized = true };
        }

        return target with { Instances = instances.ToImmutable() };
    }

    /// <summary>
    /// 合并成一个对象后的装配位置（<see cref="AssembleEdit"/>）：<paramref name="all"/> 的最后一项为合并结果，
    /// 其实例装配矩阵取打印变换，平移照 set_assembly_pos 的规则摆到其余对象右侧（其余没有包围盒时放在 (0, 0, 高/2)）；
    /// 零件装配矩阵 = 新实例装配矩阵⁻¹ · <paramref name="world"/>[零件 ID]。
    /// </summary>
    internal static DocumentObject Merged(ImmutableArray<DocumentObject> all, DocumentObject merged, System.Collections.Generic.IReadOnlyDictionary<ulong, Affine34> world)
    {
        DocumentInstance first = merged.Instances[0] with { Assemble = merged.Instances[0].Transform, AssembleInitialized = true };
        DocumentObject target = merged with { Instances = merged.Instances.SetItem(0, first) };
        Bounds? others = null;
        for (int o = 0; o < all.Length - 1; o++)
        {
            if (Box(all[o]) is { } b)
            {
                others = others is { } s ? s.Merge(b) : b;
            }
        }

        if (Box(target) is { } box)
        {
            double sx = box.Max.X - box.Min.X, sz = box.Max.Z - box.Min.Z;
            (double x, double y, double z) = others is { } rest
                ? (((rest.Min.X + rest.Max.X) / 2) + ((rest.Max.X - rest.Min.X) / 2.0) + (sx / 2.0) + 10.0, (rest.Min.Y + rest.Max.Y) / 2, sz / 2.0)
                : (0.0, 0.0, sz / 2.0);
            first = first with { Assemble = first.Assemble!.Value with { A03 = x, A13 = y, A23 = z } };
        }

        Affine34 inverse = GeometryToolsEdit.Inverse(Instance(first));
        var volumes = merged.Volumes.ToBuilder();
        for (int v = 0; v < volumes.Count; v++)
        {
            if (world.TryGetValue(volumes[v].Id, out Affine34 w))
            {
                volumes[v] = volumes[v] with { Assemble = inverse.Then(w) };
            }
        }

        return merged with { Instances = merged.Instances.SetItem(0, first), Volumes = volumes.ToImmutable() };
    }

    /// <summary>两组对象只在装配位置（实例的 <c>Assemble</c>、<c>AssembleInitialized</c>、<c>OffsetToAssembly</c>，零件的 <c>Assemble</c>）与零件 GUID 上不同。</summary>
    public static bool OnlyAssembleChanged(ImmutableArray<DocumentObject> before, ImmutableArray<DocumentObject> after)
    {
        if (before.Length != after.Length)
        {
            return false;
        }

        for (int o = 0; o < before.Length; o++)
        {
            DocumentObject a = before[o], b = after[o];
            if (ReferenceEquals(a, b))
            {
                continue;
            }

            if (a.Instances.Length != b.Instances.Length || a.Volumes.Length != b.Volumes.Length
                || (a with { Instances = b.Instances, Volumes = b.Volumes }) != b)
            {
                return false;
            }

            for (int i = 0; i < a.Instances.Length; i++)
            {
                DocumentInstance x = a.Instances[i], y = b.Instances[i];
                if ((x with { Assemble = y.Assemble, AssembleInitialized = y.AssembleInitialized, OffsetToAssembly = y.OffsetToAssembly }) != y)
                {
                    return false;
                }
            }

            for (int v = 0; v < a.Volumes.Length; v++)
            {
                DocumentVolume y = b.Volumes[v];
                if ((a.Volumes[v] with { Assemble = y.Assemble, PartGuid = y.PartGuid, AssemblySource = y.AssemblySource }) != y)
                {
                    return false;
                }
            }
        }

        return true;
    }

    internal readonly record struct Point(double X, double Y, double Z);

    internal readonly record struct Bounds(Point Min, Point Max)
    {
        public Bounds Merge(Bounds b) => new(
            new(Math.Min(Min.X, b.Min.X), Math.Min(Min.Y, b.Min.Y), Math.Min(Min.Z, b.Min.Z)),
            new(Math.Max(Max.X, b.Max.X), Math.Max(Max.Y, b.Max.Y), Math.Max(Max.Z, b.Max.Z)));
    }

    /// <summary>
    /// 原版 <c>ModelObject::bounding_box_in_assembly_view</c>：模型零件网格按零件（打印）变换的包围盒（<c>raw_mesh_bounding_box</c>），
    /// 其 8 个角再按各实例的装配矩阵变换后合并。没有模型零件时 null。
    /// </summary>
    internal static Bounds? Box(DocumentObject o)
    {
        Bounds? raw = null;
        foreach (DocumentVolume v in o.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            if (VolumeBox(v.Mesh, v.Transform) is { } p)
            {
                raw = raw is { } r ? r.Merge(p) : p;
            }
        }

        if (raw is not { } box)
        {
            return null;
        }

        Bounds? result = null;
        foreach (DocumentInstance i in o.Instances)
        {
            Affine34 m = Instance(i);
            for (int corner = 0; corner < 8; corner++)
            {
                (double x, double y, double z) = m.Apply(
                    (corner & 1) == 0 ? box.Min.X : box.Max.X,
                    (corner & 2) == 0 ? box.Min.Y : box.Max.Y,
                    (corner & 4) == 0 ? box.Min.Z : box.Max.Z);
                var p = new Bounds(new(x, y, z), new(x, y, z));
                result = result is { } r ? r.Merge(p) : p;
            }
        }

        return result;
    }
    /// <summary>
    /// 一个模型零件网格按零件变换的包围盒（没有顶点时 null），按网格与变换的逐位值记忆（D-PERF-010 第 6 期 I1）。原版把 <c>raw_mesh_bounding_box</c> 缓存在对象上
    /// 〔Snapmaker Orca 2.4.1 Model.cpp 1682–1692〕；本库的副本共用网格对象，按网格记忆后克隆的 n 份只扫一次顶点。逐点取最小最大与合并的次序无关，结果与逐点合并逐位相同。
    /// </summary>
    internal static Bounds? VolumeBox(DocumentMesh mesh, Affine34 transform)
    {
        System.Collections.Concurrent.ConcurrentDictionary<TransformBits, Bounds?> boxes = VolumeBoxes.GetValue(mesh, static _ => new());
        var key = new TransformBits(transform);
        if (boxes.TryGetValue(key, out Bounds? hit))
        {
            return hit;
        }

        Bounds? box = null;
        double[] c = mesh.CoordinatesMm;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            (double x, double y, double z) = transform.Apply(c[k], c[k + 1], c[k + 2]);
            var p = new Bounds(new(x, y, z), new(x, y, z));
            box = box is { } r ? r.Merge(p) : p;
        }

        // 同一网格的变换种类一般很少（零件变换改了才多一种）；超过上限时清空重记，记忆不随拖动无限增长。
        if (boxes.Count >= VolumeBoxLimit)
        {
            boxes.Clear();
        }

        boxes[key] = box;
        return box;
    }

    private const int VolumeBoxLimit = 16;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DocumentMesh, System.Collections.Concurrent.ConcurrentDictionary<TransformBits, Bounds?>> VolumeBoxes = new();

    /// <summary>变换的逐位值（区分 +0 与 −0、各种 NaN），作记忆的键。</summary>
    private readonly record struct TransformBits(long A00, long A01, long A02, long A03, long A10, long A11, long A12, long A13, long A20, long A21, long A22, long A23)
    {
        public TransformBits(Affine34 t)
            : this(Bits(t.A00), Bits(t.A01), Bits(t.A02), Bits(t.A03), Bits(t.A10), Bits(t.A11), Bits(t.A12), Bits(t.A13), Bits(t.A20), Bits(t.A21), Bits(t.A22), Bits(t.A23))
        {
        }

        private static long Bits(double d) => BitConverter.DoubleToInt64Bits(d);
    }
}
