using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Paths;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>离塔擦嘴：塔段结束、下一步是对象路径时，沿塔计划给出的路径擦嘴并回抽。写出器与层时间模型共用这里的取路径与安全判定，两边产出同一串运动请求。</summary>
internal static class TowerExitWipe
{
    /// <summary>
    /// 收尾段之后的路径：最后一圈闭合路径（有 brim 时为最外一圈 brim，否则为墙）的最后一段反向，
    /// 即从最后写出的点 E 回到它前一个写出点，只取这一段〔Lix：WipeTower2.cpp〕。没有可用的圈时为空。
    /// </summary>
    public static Point2[] ForClosure(TowerLayer tl)
    {
        ArgumentNullException.ThrowIfNull(tl);
        ReadOnlySpan<TowerItem> items = tl.Brim.Length > 0 ? tl.Brim : tl.Walls;
        for (int i = items.Length - 1; i >= 0; i--)
        {
            if (items[i].Kind != TowerItemKind.Extrude)
            {
                continue;
            }

            ExtrusionPath p = items[i].Path!;
            ReadOnlySpan<Point2> pts = p.Points;
            if (p.Closed && pts.Length >= 2)
            {
                return [pts[0], pts[^1]];   // 闭合环写到 P0 收尾，前一个写出点为 P(n−1)
            }

            return pts.Length >= 2 ? [pts[^1], pts[^2]] : [];
        }

        return [];
    }

    /// <summary>
    /// 产出离塔擦嘴的运动请求（截取前 D、回抽分配同对象擦嘴）。截取后的擦嘴点有任一点不在塔占地外缘 <paramref name="footprint"/>（内部坐标，含首层 brim）之内，
    /// 或外缘未知、路径少于两点时，不产出、返回 false，由调用方原地回抽（回抽总量不变）。<paramref name="retractNm"/> 为回抽总量，缺省 r（type1 换刀回抽给 r_tc）。
    /// </summary>
    public static bool TryRequests(
        ReadOnlySpan<Point2> path, FilamentSettings fil, double wipeSpeed, RectNm? footprint, List<MotionRequest> output, long? retractNm = null)
    {
        ArgumentNullException.ThrowIfNull(fil);
        ArgumentNullException.ThrowIfNull(output);
        if (path.Length < 2 || footprint is not RectNm edge)
        {
            return false;
        }

        // 记录给的是擦嘴走向（E 在前）；开放路径的擦嘴从末点反向回走，所以倒序交给 Wipe。
        var reversed = new Point2[path.Length];
        for (int i = 0; i < path.Length; i++)
        {
            reversed[i] = path[path.Length - 1 - i];
        }

        int before = output.Count;
        TravelPlanner.Wipe(reversed, WipePathKind.Open, fil.Wipe, fil.WipeDistanceNm, wipeSpeed, retractNm ?? fil.RetractLengthNm, fil.RetractSpeed, output, false, fil.RetractBeforeWipe, fil.RetractAfterWipe);
        for (int i = before; i < output.Count; i++)
        {
            MotionRequest r = output[i];
            if (r.Kind == MotionKind.WipeMove && !edge.Contains(new Point2(r.X, r.Y)))
            {
                output.RemoveRange(before, output.Count - before);
                return false;
            }
        }

        return true;
    }
}
