using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Brim;

/// <summary>一个手绘 brim 耳朵：圆心（任务坐标 nm）与半径（nm）。</summary>
internal readonly record struct PaintedEar(Point2 Center, long RadiusNm);

/// <summary>
/// 手绘 brim 耳朵点 → 各实例的耳朵圆心与半径〔Lix Brim.cpp make_brim_ears；PrintObject.cpp 中心偏移；PrintApply.cpp 实例平移〕。计算次序与类型照原版：
/// 中心偏移 C = 截断(组首实例去掉平移后的模型零件包围盒中心 × 10⁶)；点按组首实例的完整矩阵变到世界坐标（单精度），z &gt; 0 的点不出耳朵；
/// 半径 = 截断(head_front_radius / 10⁻⁶)；圆心 = 截断(单精度(线性部分 · p − C · 10⁻⁶) / 10⁻⁶)；每个实例再平移 shift = 截断(实例平移 × 10⁶) + C。
/// 原版同一 PrintObject 的实例只差平移，共用组首实例的线性部分；线性部分不同的实例各用自己组首实例的矩阵与包围盒，本实现按线性部分分组照此。
/// <c>brim_use_efc_outline</c> = 1 时耳朵投到象脚补偿后的轮廓上，由 brim 阶段按实例做，此处只求原位置。
/// </summary>
internal static class PaintedBrimEars
{
    /// <summary>原版 SCALING_FACTOR = 10⁻⁶（mm → nm）。</summary>
    private const double ScalingFactor = 0.000001;

    /// <param name="obj">物体（取 <see cref="ModelObject.BrimPoints"/> 与各实例矩阵）。</param>
    /// <param name="instanceBounds">各实例模型零件放置后（盘原点平移之前）的包围盒（nm），按实例序号；组首实例的包围盒空时该组不出耳朵。</param>
    /// <param name="taskOffset">任务平移（内部 = 热床 + 偏移）。</param>
    /// <returns>按实例序号的耳朵表；没有点时为 null。</returns>
    internal static List<PaintedEar>[]? Compute(ModelObject obj, BoundingBox3[] instanceBounds, Point3 taskOffset)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(instanceBounds);
        if (obj.BrimPoints.Count == 0 || obj.Instances.Count == 0)
        {
            return null;
        }

        var result = new List<PaintedEar>[obj.Instances.Count];
        var groups = new List<(Affine34 Linear, long Cx, long Cy, List<PaintedEar> Local)>();
        for (int i = 0; i < result.Length; i++)
        {
            Instance inst = obj.Instances[i];
            Affine34 ai = inst.Transform.ToColumnForm();

            // 线性部分相同的实例归同一 PrintObject，共用组首实例的中心偏移与耳朵表〔Lix PrintApply.cpp 实例按去平移矩阵分组〕。
            int g = groups.FindIndex(x => SameLinear(x.Linear, ai));
            if (g < 0)
            {
                groups.Add(LocalEars(obj, ai, i < instanceBounds.Length ? instanceBounds[i] : BoundingBox3.Empty));
                g = groups.Count - 1;
            }

            (Affine34 _, long cx, long cy, List<PaintedEar> local) = groups[g];

            // 5：shift = Point::new_scale(实例平移) + C；盘原点平移、任务平移随后按整数加上（同网格）。
            long sx = (long)(ai.A03 / ScalingFactor) + cx + (inst.PlateShiftNm?.X ?? 0) + (inst.BedDropNm?.X ?? 0) + taskOffset.X;
            long sy = (long)(ai.A13 / ScalingFactor) + cy + (inst.PlateShiftNm?.Y ?? 0) + (inst.BedDropNm?.Y ?? 0) + taskOffset.Y;
            var ears = new List<PaintedEar>(local.Count);
            foreach (PaintedEar e in local)
            {
                ears.Add(e with { Center = new Point2(e.Center.X + sx, e.Center.Y + sy) });
            }

            result[i] = ears;
        }

        return result;
    }

    private static bool SameLinear(Affine34 a, Affine34 b) =>
        a.A00 == b.A00 && a.A01 == b.A01 && a.A02 == b.A02 && a.A10 == b.A10 && a.A11 == b.A11 && a.A12 == b.A12
        && a.A20 == b.A20 && a.A21 == b.A21 && a.A22 == b.A22;

    /// <summary>组首实例 <paramref name="a0"/> 的中心偏移与未平移的耳朵表（步骤 1–4）。</summary>
    private static (Affine34 Linear, long Cx, long Cy, List<PaintedEar> Local) LocalEars(ModelObject obj, Affine34 a0, BoundingBox3 bounds)
    {
        var local = new List<PaintedEar>(obj.BrimPoints.Count);
        if (bounds.IsEmpty)
        {
            return (a0, 0, 0, local);
        }

        // 1：中心偏移。放置后的顶点已含实例平移（取整到 nm），减去平移得去平移的包围盒中心（mm）。
        double cxMm = ((bounds.Min.X + (double)bounds.Max.X) / 2 * ScalingFactor) - a0.A03;
        double cyMm = ((bounds.Min.Y + (double)bounds.Max.Y) / 2 * ScalingFactor) - a0.A13;
        long cx = (long)(cxMm / ScalingFactor);
        long cy = (long)(cyMm / ScalingFactor);

        // 4 的矩阵：model_trsf = get_matrix_no_offset() 再 pretranslate(−unscale(C))。
        double tx = -(cx * ScalingFactor);
        double ty = -(cy * ScalingFactor);

        foreach (BrimPoint pt in obj.BrimPoints)
        {
            // 2：世界坐标 z（单精度）> 0 的点跳过〔Lix BrimEarsPoint.hpp transform：双精度相乘后转单精度〕。
            (double _, double _, double wz) = a0.Apply(pt.X, pt.Y, pt.Z);
            if ((float)wz > 0)
            {
                continue;
            }

            long size = (long)(pt.HeadFrontRadius / ScalingFactor);

            // 4：pos = 单精度(model_trsf · p)，pt_x = (int32_t)scale_(pos.x())。
            float px = (float)((((a0.A00 * pt.X) + (a0.A01 * pt.Y)) + (a0.A02 * pt.Z)) + tx);
            float py = (float)((((a0.A10 * pt.X) + (a0.A11 * pt.Y)) + (a0.A12 * pt.Z)) + ty);
            local.Add(new PaintedEar(new Point2((int)(px / ScalingFactor), (int)(py / ScalingFactor)), size));
        }

        return (a0, cx, cy, local);
    }
}
