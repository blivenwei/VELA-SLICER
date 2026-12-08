using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Mesh;

/// <summary>
/// 任务级平移：按给定的固定顺序合并全部零件的包围盒，只平移越域的轴；某轴跨度超过允许域即 E-MESH-PLACEMENT-SPAN。
/// </summary>
public static class ScenePlacement
{
    /// <summary>
    /// <paramref name="parts"/> 须已按（实例序号，零件序号）排好。成功时原地平移全部零件并返回平移量。
    /// 失败时不修改任何零件，返回 false 并给出轴与跨度。
    /// </summary>
    public static bool TryTranslate(IReadOnlyList<PlacedMesh> parts, out Point3 offset, out int spanAxis, out Int128 span)
    {
        ArgumentNullException.ThrowIfNull(parts);
        BoundingBox3 box = BoundingBox3.Empty;
        foreach (PlacedMesh p in parts)
        {
            box = box.Union(p.Bounds());
        }

        offset = default;
        spanAxis = -1;
        span = 0;
        if (box.IsEmpty)
        {
            return true;
        }

        OffsetResult r = Translation.ChooseOffset(box);
        if (!r.IsOk)
        {
            spanAxis = r.RejectedAxis;
            span = r.RejectedSpan;
            return false;
        }

        offset = r.Offset;
        if (offset != default)
        {
            foreach (PlacedMesh p in parts)
            {
                p.Translate(offset);
            }
        }

        return true;
    }
}
