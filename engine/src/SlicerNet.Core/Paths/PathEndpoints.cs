using System;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 路径与块的入口、出口。不另存，按几何从 <c>Points</c> 推得：路径入口 = <c>Points[0]</c>；闭合路径出口 = <c>Points[0]</c>（绕行一周回到入口）；
/// 开放路径（含带接缝间隙的墙）出口 = 定向后的 <c>Points[^1]</c>。块的首入口 = 第一个片段第一条路径的入口；末出口 = 最后一个片段最后一条路径的出口。
/// </summary>
public static class PathEndpoints
{
    public static Point2 Entry(ExtrusionPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Points[0];
    }

    public static Point2 Exit(ExtrusionPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Closed ? path.Points[0] : path.Points[^1];
    }

    /// <summary>块的首入口；块内没有路径时返回 false（P7 只对只换刀的块产生空块）。</summary>
    public static bool TryFirstEntry(ToolBlock block, out Point2 entry)
    {
        ArgumentNullException.ThrowIfNull(block);
        foreach (PathSegment s in block.Segments)
        {
            if (s.Paths.Length > 0)
            {
                entry = Entry(s.Paths[0]);
                return true;
            }
        }

        entry = default;
        return false;
    }

    /// <summary>块的末出口；块内没有路径时返回 false。</summary>
    public static bool TryLastExit(ToolBlock block, out Point2 exit)
    {
        ArgumentNullException.ThrowIfNull(block);
        ReadOnlySpan<PathSegment> segments = block.Segments;
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            if (segments[i].Paths.Length > 0)
            {
                exit = Exit(segments[i].Paths[^1]);
                return true;
            }
        }

        exit = default;
        return false;
    }
}
