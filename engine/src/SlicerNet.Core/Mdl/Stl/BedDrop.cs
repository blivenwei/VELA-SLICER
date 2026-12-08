using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Mdl.Stl;

/// <summary>
/// STL / OBJ / AMF 实例的居中 + 落床：在放置量化后的 nm 顶点上求整数平移 T，全程整数（Int128）。
/// T_x = r((bx_min + bx_max − min_x − max_x) / 2)，T_y 同理，min_x 等取**全场景**被引用顶点的极值（所有实例共用一个 XY 平移）；r 为最近整数、正中间向 +∞；T_z = −该实例的 min_z。
/// 求值点在 P1 之后、P0 放置之前；施加在 <see cref="SlicePreparation.FromScene"/> 放置之后。
/// </summary>
internal static class BedDrop
{
    /// <summary>仅供测试：为真时求出的 T_z 少 1 nm，用来证明"施加 T 后仍沉入 → 70"的产品断言确实起作用。生产代码不设置；用 <see cref="System.Threading.AsyncLocal{T}"/>，并行测试互不干扰。</summary>
    internal static readonly System.Threading.AsyncLocal<bool> ShortDropFault = new();

    /// <summary>
    /// 对 STL / OBJ / AMF 场景的每个实例求 T 并以 <c>with</c> 写入 <see cref="Instance.BedDropNm"/>，返回新场景。
    /// 放置失败时抛出与 P0 相同的前置条件错误（退出码 5，不被 70 吞掉）；T 不可表示时抛内部错误（70）。
    /// <paramref name="centreXy"/> 为假时只落 Z（T_x = T_y = 0）：XY 已由排布定，或 <c>--arrange 0</c> 照原版保持文件 XY。
    /// </summary>
    public static Scene Apply(Scene scene, ReadOnlySpan<Point2> bed, bool centreXy = true)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!scene.Features.MeshFileInput)
        {
            throw new InvalidOperationException("bed drop applies to STL / OBJ / AMF scenes only (S-MDL-001 3.2.6 item 7)");
        }

        long bxMin = long.MaxValue, bxMax = long.MinValue, byMin = long.MaxValue, byMax = long.MinValue;
        foreach (Point2 p in bed)
        {
            bxMin = Math.Min(bxMin, p.X);
            bxMax = Math.Max(bxMax, p.X);
            byMin = Math.Min(byMin, p.Y);
            byMax = Math.Max(byMax, p.Y);
        }

        // 先放置全部实例并求极值，跨度检查（前置条件，5）先于求 T：跨度超限不得因 T 溢出改报 70。
        var extremes = new List<(long MinX, long MaxX, long MinY, long MaxY, long MinZ)[]>(scene.Objects.Count);
        BoundingBox3 sceneBox = BoundingBox3.Empty;
        long sMinX = long.MaxValue, sMaxX = long.MinValue, sMinY = long.MaxValue, sMaxY = long.MinValue;
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            var perInstance = new (long, long, long, long, long)[obj.Instances.Count];
            for (int i = 0; i < obj.Instances.Count; i++)
            {
                Instance inst = obj.Instances[i];
                long minX = long.MaxValue, maxX = long.MinValue, minY = long.MaxValue, maxY = long.MinValue, minZ = long.MaxValue;
                for (int p = 0; p < obj.Parts.Count; p++)
                {
                    Part part = obj.Parts[p];
                    PlacedMesh? m = Placement.Place(part.Mesh.Coordinates, part.Mesh.Triangles, part.Subset, part.Mesh.NmPerUnit, part.PlacementChain(inst), out PlacementError error, out int vertex, out int axis, translationInMm: part.Mesh.TranslationInMm);
                    if (m is null)
                    {
                        throw SlicePreparation.PlacementFailure(error, vertex, axis, o, i, p, obj, part);
                    }

                    foreach (Point3 v in m.Vertices)
                    {
                        minX = Math.Min(minX, v.X);
                        maxX = Math.Max(maxX, v.X);
                        minY = Math.Min(minY, v.Y);
                        maxY = Math.Max(maxY, v.Y);
                        minZ = Math.Min(minZ, v.Z);
                    }

                    sceneBox = sceneBox.Union(m.Bounds());
                }

                if (minX > maxX)
                {
                    throw Internal("object '" + obj.Id + "' instance " + i.ToString(CultureInfo.InvariantCulture) + " has no placed vertex");
                }

                perInstance[i] = (minX, maxX, minY, maxY, minZ);
                sMinX = Math.Min(sMinX, minX);
                sMaxX = Math.Max(sMaxX, maxX);
                sMinY = Math.Min(sMinY, minY);
                sMaxY = Math.Max(sMaxY, maxY);
            }

            extremes.Add(perInstance);
        }

        SlicePreparation.CheckSpan(sceneBox);
        var objects = new List<ModelObject>(scene.Objects.Count);
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            var instances = new List<Instance>(obj.Instances.Count);
            for (int i = 0; i < obj.Instances.Count; i++)
            {
                long minZ = extremes[o][i].MinZ;
                Point3 t = centreXy ? Compute(bxMin, bxMax, byMin, byMax, sMinX, sMaxX, sMinY, sMaxY, minZ) : Compute(0, 0, 0, 0, 0, 0, 0, 0, minZ);
                if (ShortDropFault.Value)
                {
                    t = t with { Z = t.Z - 1 };
                }

                instances.Add(obj.Instances[i] with { BedDropNm = t });
            }

            objects.Add(new ModelObject(obj.Id, obj.Name, obj.Parts, instances, obj.Settings, obj.HeightRanges, obj.LayerHeightProfile, obj.BrimPoints));
        }

        return new Scene(scene.Style, objects, scene.Plates, scene.Report, scene.Features, scene.PlateSettings, sourceFormat: scene.SourceFormat);
    }

    internal static Point3 Compute(long bxMin, long bxMax, long byMin, long byMax, long minX, long maxX, long minY, long maxY, long minZ)
    {
        Int128 tx = HalfUp((Int128)bxMin + bxMax - minX - maxX);
        Int128 ty = HalfUp((Int128)byMin + byMax - minY - maxY);
        Int128 tz = -(Int128)minZ;
        return new Point3(Narrow(tx), Narrow(ty), Narrow(tz));
    }

    // r(n / 2)：最近整数，正中间向 +∞，即 ⌊(n + 1) / 2⌋。
    private static Int128 HalfUp(Int128 n)
    {
        Int128 m = n + 1;
        Int128 q = m / 2;
        return m < 0 && m % 2 != 0 ? q - 1 : q;
    }

    private static long Narrow(Int128 v) =>
        v >= long.MinValue && v <= long.MaxValue ? (long)v : throw Internal("bed drop translation does not fit in 64 bits");

    internal static PipelineFailureException Internal(string message) =>
        new("bed drop: " + message + " (S-MDL-001 3.2.6)");
}
