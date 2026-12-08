using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>多头独立层高下按曲线 / 高度范围求层。原版多头时物体层仍由 <c>layer_height_profile</c> 生成，物体层高改写为 <c>effective_object_layer_height</c>（= G_o）
/// ；只有合层区域的物体在自定层高不固定时拒切〔Lix PrintObject.cpp、Print.cpp〕。P2 判定与 P3 出层用同一份层表与细层求法。</summary>
public static class MultiHeadLayering
{
    /// <summary>物体层高表：<paramref name="objectLayers"/> 之上，规划内各物体改为 G_o。</summary>
    public static Dictionary<int, long> ObjectLayers(GridPlan plan, IReadOnlyDictionary<int, long>? objectLayers)
    {
        System.ArgumentNullException.ThrowIfNull(plan);
        var result = objectLayers is null ? new Dictionary<int, long>() : new Dictionary<int, long>(objectLayers);
        foreach (ObjectGridPlan o in plan.Objects)
        {
            if (o.GridNm > 0)
            {
                result[o.Index.Value] = o.GridNm;
            }
        }

        return result;
    }

    /// <summary>物体实例的细层：C 类物体（自定层高不固定）取曲线求出的层顶，其余为 G_o 的均匀细网格。</summary>
    internal static FineGrid FineOf(SliceSettings settings, ObjectIndex obj, InstanceIndex inst, long gridNm, long zTopNm)
    {
        long lift = settings.RaftLiftOf(obj);
        if (lift > 0)
        {
            // 有筏：首层不固定、厚 = G_o，层从物体坐标 0 起（C 类物体按 PlanRaft），整体抬升 object_print_z_min〔Lix Slicing.cpp、PrintObjectSlice.cpp〕。
            return RaftGrid(settings, obj, zTopNm, inst.Value) is { } custom
                ? FineGrid.FromTops(gridNm, gridNm, custom, lift)
                : FineGrid.Create(gridNm, gridNm, zTopNm, lift);
        }

        if (settings.MultiHeadLayering is { } layering && layering.IsCustom(obj.Value, zTopNm, inst.Value))
        {
            return FineGrid.FromTops(settings.Slice.FirstLayerNm, gridNm, layering.PlanObject(obj.Value, zTopNm, inst.Value));
        }

        return FineGrid.Create(settings.Slice.FirstLayerNm, gridNm, zTopNm);
    }

    /// <summary>有筏的 C 类物体（自定层高）按曲线求出的层（物体坐标、未抬升；首层不固定，<see cref="ObjectLayerHeights.PlanRaft"/>）；与 G_o 均匀网格相同或没有自定分层时为 null。
    /// 混色改写按 <paramref name="instanceIndex"/> 所在组求。</summary>
    internal static LayerGrid? RaftGrid(SliceSettings settings, ObjectIndex obj, long zTopNm, int instanceIndex) =>
        settings.MultiHeadLayering is { } layering && layering.IsRaftCustom(obj.Value, zTopNm, instanceIndex) ? layering.PlanRaft(obj.Value, zTopNm, instanceIndex) : null;
}
