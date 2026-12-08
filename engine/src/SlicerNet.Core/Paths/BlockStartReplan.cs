using System;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 块首重排：P7t 定出换刀与塔之后，按输出层、层内步骤的顺序跟踪喷嘴位置，以每块开始时的实际位置重出该块（<see cref="LayerToolpaths.Replan"/>）
/// 〔照 Lix：串接一律从 m_last_pos 起；换刀后 last_pos 为塔段末点，层与层之间沿用上一层末点〕。
/// <list type="bullet">
/// <item>块：以当前位置重出；之后位置 = 块的末出口。</item>
/// <item>换刀：位置 = 该事件冲刷带最后一点（P8 换刀段的末点）。</item>
/// <item>塔收尾段：位置 = 收尾段最后一点（依次为稀疏格、墙、塔 brim）。</item>
/// <item>换层：上一层以块结束时，位置 = 换层回抽擦嘴的终点（<paramref name="layerChangeWipe"/>，没有擦嘴时为 null，位置不变）
/// 〔照 Lix GCode.cpp change_layer 先 retract（含 m_wipe）〕。层内块与块之间不改：原版在其后的 travel_to 里才回抽擦嘴，串接时仍是擦嘴前的出口。</item>
/// </list>
/// 打印开始时位置取床面原点 printStart〔照 Lix：起始模板不写位置时 m_last_pos 保持 (0,0)，首个挤出前的串接与分环均从此点起〕。
/// 片段结构与路径集合不变，P7t 已据此求出的回抽余量、支撑与 brim 占地等不受影响。
/// 另跟踪喷嘴位置是否已定义（原版 <c>m_last_pos_defined</c>）：<c>set_extruder</c> 末尾置为未定义，塔段与预挤之后、挤出与空驶之后为已定义。
/// 打印开始为 <paramref name="startDefined"/>（有预挤时为真），塔外换刀（没有冲刷带出口）之后为假，塔内换刀、塔收尾段、块有出口之后为真；
/// 本层打合并裙边（<paramref name="layerSkirt"/>）时本层第一块块首为真〔原版裙边在本层第一个耗材的 <c>set_extruder</c> 之后、物体之前打〕，
/// 块内第一次访问之前打逐物体裙边（<paramref name="blockStartDefines"/>，按写出次序逐块调用）时块首为真。只影响实例级访问的岛串接起点。
/// </summary>
internal static class BlockStartReplan
{
    internal static void Apply(PlannedLayer[] planned, Point2 printStart, Func<int, Point2?> eventExit, Func<int, Point2?> closureExit, CancellationToken ct,
        bool startDefined = true, Func<int, bool>? layerSkirt = null, Func<int, ToolBlock, bool>? blockStartDefines = null, Func<ToolBlock, Point2?>? layerChangeWipe = null)
    {
        ArgumentNullException.ThrowIfNull(planned);
        ArgumentNullException.ThrowIfNull(eventExit);
        ArgumentNullException.ThrowIfNull(closureExit);
        Point2? pos = printStart;
        bool defined = startDefined;
        ToolBlock? lastBlock = null; // 位置来自块出口时为该块；换刀、塔收尾段之后为 null
        for (int j = 0; j < planned.Length; j++)
        {
            ct.ThrowIfCancellationRequested();
            if (lastBlock is not null && layerChangeWipe?.Invoke(lastBlock) is Point2 wiped)
            {
                pos = wiped;
                lastBlock = null; // 已回抽：其后的空层不再擦嘴
            }

            PlannedLayer pl = planned[j];
            LayerToolpaths layer = pl.Layer;
            ToolBlock[] blocks = layer.Blocks.ToArray();
            bool changed = false;
            bool skirt = layerSkirt?.Invoke(j) ?? false;
            foreach (LayerStep st in pl.Steps)
            {
                switch (st.Kind)
                {
                    case LayerStepKind.Block:
                        defined |= (blockStartDefines?.Invoke(j, blocks[st.Index]) ?? false) | skirt;
                        skirt = false;
                        if (pos is Point2 p && layer.Replan is { } replan)
                        {
                            ToolBlock b = replan(st.Index, p, defined);
                            if (b.Filament != blocks[st.Index].Filament || b.Segments.Length != blocks[st.Index].Segments.Length)
                            {
                                throw new InvalidOperationException("block replan changed the block structure (D-PATH-002 step 3)");
                            }

                            blocks[st.Index] = b;
                            changed = true;
                        }

                        if (PathEndpoints.TryLastExit(blocks[st.Index], out Point2 exit))
                        {
                            pos = exit;
                            defined = true;
                            lastBlock = blocks[st.Index];
                        }

                        break;
                    case LayerStepKind.Toolchange:
                        Point2? tc = eventExit(st.Index);
                        pos = tc ?? pos;
                        lastBlock = null;
                        defined = tc is not null; // 塔外换刀之后位置未定义（原版 set_extruder 末尾）
                        break;
                    case LayerStepKind.TowerClosure:
                        Point2? cl = closureExit(j);
                        pos = cl ?? pos;
                        lastBlock = null;
                        defined |= cl is not null;
                        break;
                }
            }

            if (changed)
            {
                planned[j] = new PlannedLayer(layer.WithBlocks(blocks), pl.Steps.ToArray());
            }
        }
    }

    /// <summary>塔项列表的最后一点（挤出取路径末点、闭合取首点；空移取末点）；没有为 null。</summary>
    internal static Point2? LastPoint(ReadOnlySpan<TowerItem> items)
    {
        for (int i = items.Length - 1; i >= 0; i--)
        {
            if (items[i].Path is ExtrusionPath p)
            {
                return p.Closed ? p.Points[0] : p.Points[^1];
            }

            if (items[i].Travel.Length > 0)
            {
                return items[i].Travel[^1];
            }
        }

        return null;
    }
}
