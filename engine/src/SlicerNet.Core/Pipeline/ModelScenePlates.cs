using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 模型场景限盘：应用 RC2 起的多盘"模型场景"按盘切片时，盘阵由生效床求出，实例按位置归盘〔RC2 `native/src/model_plates.inc`；盘阵、成员规则移植自 Lix GUI PartPlateList：Lix
/// 3bd21e04 `slic3r/GUI/PartPlate.cpp`〕。
/// 全程 nm 整数：床包围盒、原点各按 mm → nm 换算后相加，与原版双精度相加至多差 1 nm。
/// </summary>
internal static class ModelScenePlates
{
    private const long SceneEpsilonNm = 100;

    private const int MaxPlates = 36;

    private const double Stride = 1.2;

    /// <summary>盘阵：盘数、列数、床包围盒（nm）、两向步长（mm）、可打印高度（nm）。</summary>
    internal sealed record Layout(int Count, int Columns, long BedMinX, long BedMinY, long BedMaxX, long BedMaxY, double StrideXMm, double StrideYMm, long HeightNm)
    {
        public (long X, long Y) Origin(int i) =>
            (PlateOrigin.ToNm((i % Columns) * StrideXMm), PlateOrigin.ToNm(-(i / Columns) * StrideYMm));

        /// <summary>盘框与实例包围盒是否相交：严格不等，三轴都要求 min &lt; 对方 max 且 max &gt; 对方 min〔Lix：BoundingBox.hpp intersects〕。盘框 = 床包围盒 + 原点，四周外扩
        /// SceneEpsilon；z 从 −ε 到 高 + ε。</summary>
        public bool Intersects(int i, BoundingBox3 box)
        {
            (long ox, long oy) = Origin(i);
            long minX = BedMinX + ox - SceneEpsilonNm, maxX = BedMaxX + ox + SceneEpsilonNm;
            long minY = BedMinY + oy - SceneEpsilonNm, maxY = BedMaxY + oy + SceneEpsilonNm;
            long minZ = -SceneEpsilonNm, maxZ = HeightNm + SceneEpsilonNm;
            return minX < box.Max.X && maxX > box.Min.X && minY < box.Max.Y && maxY > box.Min.Y && minZ < box.Max.Z && maxZ > box.Min.Z;
        }
    }

    /// <summary>
    /// 盘阵（RC2 model_plate_layout）：床 = <c>printable_area</c> 各点的包围盒，宽深 int() 截断后乘 1.2 为步长；高 = <c>printable_height</c>；
    /// 盘数 = min(max(1, <paramref name="records"/>), 36)，列数 = ⌈√盘数⌉。<paramref name="config"/> 为不含盘级层的生效配置（原版在盘设置之前求盘阵）。
    /// 读不出、点少于 3 个或宽深截断后不为正时返回 null（原版报 InvalidConfiguration；本库回退）。
    /// </summary>
    internal static Layout? Compute(int records, EffectiveConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        double[]? area = PlateOrigin.Points(config.Get("printable_area")?.Texts);
        if (area is null || area.Length < 6 || config.Get("printable_height") is not { Count: 1 } h || !ConfigNumber.TryParseDouble(h.Texts[0], out double height))
        {
            return null;
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < area.Length; i += 2)
        {
            if (!double.IsFinite(area[i]) || !double.IsFinite(area[i + 1]))
            {
                return null;
            }

            minX = Math.Min(minX, area[i]);
            maxX = Math.Max(maxX, area[i]);
            minY = Math.Min(minY, area[i + 1]);
            maxY = Math.Max(maxY, area[i + 1]);
        }

        int width = (int)(maxX - minX), depth = (int)(maxY - minY);
        if (width <= 0 || depth <= 0 || !double.IsFinite(height))
        {
            return null;
        }

        int count = Math.Min(Math.Max(1, records), MaxPlates);
        return new Layout(count, PlateOrigin.ColumnCount(count), PlateOrigin.ToNm(minX), PlateOrigin.ToNm(minY), PlateOrigin.ToNm(maxX), PlateOrigin.ToNm(maxY),
            width * Stride, depth * Stride, PlateOrigin.ToNm(height));
    }

    /// <summary>
    /// 第 <paramref name="plate"/> 盘（0 起）的成员（物体序号，实例序号），按场景次序：每个实例取可打印零件放置后的包围盒，按盘序找第一个与之相交的盘
    /// （RC2 model_plate_membership；原版 instance_convex_hull_bounding_box 只算模型部件）。盘记录里存的成员不用。
    /// 放置失败时抛出与 P0 相同的前置条件错误。
    /// </summary>
    internal static List<(int Object, int Instance)> Members(Scene scene, Layout layout, int plate)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(layout);
        var members = new List<(int, int)>();
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            for (int i = 0; i < obj.Instances.Count; i++)
            {
                BoundingBox3 box = BoundingBox3.Empty;
                for (int p = 0; p < obj.Parts.Count; p++)
                {
                    Part part = obj.Parts[p];
                    if (part.Kind != PartKind.Printable)
                    {
                        continue;
                    }

                    PlacedMesh? m = Placement.Place(part.Mesh.Coordinates, part.Mesh.Triangles, part.Subset, part.Mesh.NmPerUnit, part.PlacementChain(obj.Instances[i]), out PlacementError error, out int vertex, out int axis, translationInMm: part.Mesh.TranslationInMm);
                    if (m is null)
                    {
                        throw SlicePreparation.PlacementFailure(error, vertex, axis, o, i, p, obj, part);
                    }

                    box = box.Union(m.Bounds());
                }

                if (box.IsEmpty)
                {
                    continue;
                }

                for (int k = 0; k < layout.Count; k++)
                {
                    if (layout.Intersects(k, box))
                    {
                        if (k == plate)
                        {
                            members.Add((o, i));
                        }

                        break;
                    }
                }
            }
        }

        return members;
    }
}
