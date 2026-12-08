using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// P7t 输出的构造不变式。违反即引擎缺陷，抛 <see cref="InvalidOperationException"/>（内部错误，退出码 70）。
/// 最重要的一条：塔内运动不越出外轮廓（首层 brim 除外）。
/// </summary>
internal static class ToolchangeInvariants
{
    /// <summary>
    /// 层步骤：每层 Block 恰覆盖全部块各一次，Toolchange 恰引用本层事件各一次；<paramref name="towerLayer"/>(j) 为真的输出层
    /// （有塔片的层）恰有一个 TowerClosure，其余层没有。
    /// </summary>
    public static void CheckSteps(ToolchangePlan plan, Func<int, bool> towerLayer)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ReadOnlySpan<ToolchangeEvent> events = plan.Events;
        var eventSeen = new bool[events.Length];
        for (int j = 0; j < plan.Layers.Length; j++)
        {
            PlannedLayer layer = plan.Layers[j];
            var blockSeen = new bool[layer.Layer.Blocks.Length];
            int closures = 0;
            foreach (LayerStep st in layer.Steps)
            {
                switch (st.Kind)
                {
                    case LayerStepKind.Block:
                        Require(st.Index >= 0 && st.Index < blockSeen.Length && !blockSeen[st.Index], "layer steps must cover every block exactly once");
                        blockSeen[st.Index] = true;
                        break;
                    case LayerStepKind.Toolchange:
                        Require(st.Index >= 0 && st.Index < events.Length && !eventSeen[st.Index], "layer steps must reference every event exactly once");
                        Require(events[st.Index].OutputLayer == j, "a toolchange step must belong to its event's layer");
                        eventSeen[st.Index] = true;
                        break;
                    case LayerStepKind.TowerClosure:
                        closures++;
                        break;
                    default:
                        throw new InvalidOperationException("unknown layer step kind");
                }
            }

            foreach (bool b in blockSeen)
            {
                Require(b, "layer steps must cover every block exactly once");
            }

            Require(closures == (towerLayer(j) ? 1 : 0), "tower layers need exactly one tower closure, other layers none");
        }

        for (int i = 0; i < eventSeen.Length; i++)
        {
            // 预挤事件在预挤块里写出、不进层步骤。
            Require(eventSeen[i] != (events[i].Dest == PurgeDest.Prime), "every toolchange event except priming must appear in the layer steps");
        }
    }

    /// <summary>
    /// 塔：(1) 非 brim 项的全部点在外墙中心线矩形 <see cref="TowerPlan.Outer"/> 内，挤出外缘在 <see cref="TowerPlan.OuterEdge"/> 内；
    /// 首层 brim 项在 brim 外缘矩形内。(2) 线宽、角色、层厚、首层标志。(3) 带深：实际 ≤ d_e，Σ d_e ≤ 内区深度。
    /// </summary>
    public static void CheckTower(TowerPlan t)
    {
        ArgumentNullException.ThrowIfNull(t);
        RectNm outer = t.Outer;
        RectNm outerEdge = t.OuterEdge;
        RectNm firstOutline = WallBounds(t.Layers[0]);
        RectNm firstBrimEdge = ToolchangePlanner.FootprintEdge(t);
        foreach (TowerLayer l in t.Layers)
        {
            // 塔内运动逐层按本层墙框 R_j 查：中心线 ⊆ R_j，挤出外缘 ⊆ R_j ⊕ ⌈w_max/2⌉。
            RectNm body = l.Body ?? outer;
            RectNm bodyEdge = l.Body is RectNm b0 ? b0.Expand((t.WallPitchNm + 1) / 2) : outerEdge;
            long sum = 0;
            foreach (TowerBand b in l.Bands)
            {
                Require(b.ActualDepthNm <= b.DepthNm, "band extrusion must end within its band depth d_e");
                sum = checked(sum + b.DepthNm);
                CheckItems(b.Unload, l, b.UnloadWidthNm, body, bodyEdge);
                CheckItems(b.Wipe, l, b.WipeWidthNm, body, bodyEdge, firstBrimEdge);
                // 分块的块填充：卸料后填充由换出耗材（线宽 w_from）、冲刷后填充由换入耗材（w_to）打，同在本层墙框内。
                CheckItems(b.PostUnloadFill, l, b.FromWidthNm, body, bodyEdge);
                CheckItems(b.PostWipeFill, l, b.WipeWidthNm, body, bodyEdge);
                Require(body.Contains(b.Start) && body.Contains(b.Entry) && body.Contains(b.ChangeAt), "band start, entry and change point must lie inside the layer's tower body");
            }

            long innerDepth = l.Body is RectNm bb ? bb.Depth - (2 * ToolchangePlanner.HalfOf(t.WallPitchNm)) : t.Inner.Depth;
            Require(sum <= innerDepth, "sum of band depths must not exceed the layer's inner depth D_j");
            CheckItems(l.SparseGrid, l, l.ClosureWidthNm, body, bodyEdge);
            // 墙为外形一圈（含肋，可越出 R）；各层外形在首层外形之内（肋逐层收短）。
            // 开墙缺口时墙为若干开折线，段间为回抽 / 空移 / 回填；否则为一个闭合环。
            // 缺口墙也可以只有一条开折线：只有一个缺口、且离当前位置最近的段恰是该段首段时，原版 generate_path 一笔走完、不回抽
            // 〔Snapmaker Orca 2.4.1 WipeTower2.cpp〕；不能按"多于一项"认缺口墙。
            bool closedLoop = l.Walls.Length == 1 && l.Walls[0].Path is { Closed: true };
            Require(closedLoop || HasOpenWallPath(l.Walls),
                "tower wall must be one closed outline loop or open pieces between wall gaps");
            CheckItems(l.Walls, l, l.ClosureWidthNm, firstOutline, firstOutline.Expand(ToolchangePlanner.HalfOf(l.ClosureWidthNm)));
            if (l.Brim.Length > 0)
            {
                // 首层 brim 与倒角 brim 都在首层 brim 外缘之内。
                CheckItems(l.Brim, l, l.ClosureWidthNm, firstBrimEdge, firstBrimEdge);
            }
        }
    }

    /// <summary>首层外形（含肋）的包围矩形：开墙缺口时墙是若干开折线，取全部墙段的点。</summary>
    internal static RectNm WallBounds(TowerLayer first)
    {
        var pts = new List<Point2>();
        foreach (TowerItem i in first.Walls)
        {
            if (i.Path is ExtrusionPath p)
            {
                foreach (Point2 q in p.Points)
                {
                    pts.Add(q);
                }
            }
        }

        return TowerOutline.Bounds(pts.ToArray());
    }

    private static bool HasOpenWallPath(ReadOnlySpan<TowerItem> walls)
    {
        bool any = false;
        foreach (TowerItem i in walls)
        {
            if (i.Family != TowerMotionFamily.Wall || (i.Path is ExtrusionPath p && p.Closed))
            {
                return false;
            }

            any |= i.Path is not null;
        }

        return any;
    }

    private static void CheckItems(ReadOnlySpan<TowerItem> items, TowerLayer l, long width, RectNm centre, RectNm edge, RectNm? footprint = null)
    {
        foreach (TowerItem i in items)
        {
            if (i.Kind == TowerItemKind.Extrude)
            {
                ExtrusionPath p = i.Path ?? throw new InvalidOperationException("extrude item without a path");
                Require(p.WidthNm == width, "tower extrusion width must match its band or closure width");
                Require(p.Role == ExtrusionRole.PrimeTower && p.Source is null, "tower extrusion must be a prime tower path without source");
                Require(p.HeightNm == l.ThicknessNm && p.FirstLayer == l.IsFirst, "tower extrusion height and first-layer flag must match the tower layer");
                long half = ToolchangePlanner.HalfOf(p.WidthNm);
                foreach (Point2 pt in p.Points)
                {
                    Require(centre.Contains(pt), "tower motion leaves the outer wall centreline rectangle (S-TC-001 3.10.2 (3))");
                    Require(edge.Contains(new RectNm(pt.X - half, pt.Y - half, pt.X + half, pt.Y + half)), "tower extrusion edge leaves the tower outline (S-TC-001 3.10.2 (3))");
                }
            }
            else
            {
                Require(i.Path is null, "non-extrusion item must not carry a path");
                foreach (Point2 pt in i.Travel)
                {
                    if (i.Family == TowerMotionFamily.WipeStartIroning)
                    {
                        // 起擦空移（已回抽、不挤出）按塔占地外缘查（塔内运动规则的例外）。
                        Require(footprint is RectNm fe && fe.Contains(pt), "tower start-wipe travel leaves the tower footprint edge (S-TC-001 3.10.2 (3))");
                    }
                    else
                    {
                        Require(centre.Contains(pt), "tower travel leaves the outer wall centreline rectangle (S-TC-001 3.10.2 (3))");
                    }
                }
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("P7t invariant violated: " + message);
        }
    }
}
