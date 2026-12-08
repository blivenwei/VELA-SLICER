using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Walls.Arachne;

/// <summary>变线宽墙的内—外—内墙序，照 OrcaSlicer 2.5.2
/// 翻译〔`PerimeterGenerator.cpp`〕：外墙先排好的墙线中，外轮廓的外墙移到前面（稳定）；按邻接重排：逐级取与上一级相触的下一圈墙线（两线中心线距离不超过两处线宽之和的一半，下限为名义阈值）；逐岛夹心：第 2
/// 圈及更深的墙线由内向外先打，再按原次序打外墙与第 1 圈。原版 <c>std::unordered_set&lt;int&gt;</c> 的遍历次序照 MSVC STL（<see cref="MsvcHashMap{TKey,
/// TValue}"/>）。</summary>
internal static class ArachneInnerOuterInner
{
    private readonly record struct Entity(ExtrusionLine Line, bool IsContour);

    /// <summary>夹心重排：<paramref name="ordered"/> 为按外墙先排好的墙线；墙线不多于 2 条时不变。</summary>
    internal static List<ExtrusionLine> Reorder(List<ExtrusionLine> ordered, long extSpacing, long perimeterSpacing)
    {
        if (ordered.Count <= 2)
        {
            return ordered;
        }

        var entities = new List<Entity>(ordered.Count);
        foreach (ExtrusionLine l in ordered)
        {
            entities.Add(new Entity(l, l.IsContour()));
        }

        // bringContoursToFront（std::stable_partition）。
        entities = StablePartition(entities, static e => e.IsContour && e.Line.InsetIdx == 0);

        // 阈值：外墙为外墙线距 / 2 + 内墙线距 / 2（精确外墙只在内墙先时生效，此处不施加），内墙为内墙线距〔2.5.2〕。
        long thresholdExternal = (long)((extSpacing / 2.0) + (perimeterSpacing / 2.0));
        long thresholdInternal = perimeterSpacing;
        entities = ReorderByProximity(entities, thresholdExternal, thresholdInternal);
        var re = new List<Entity>(entities); // 原版 reordered_extrusions：读出用的副本

        int position = 0;
        int arrI = 0;
        while (position < re.Count)
        {
            int outer = -1, firstInternal = -1, secondInternal = -1, current = -1;
            int maxInternal = re.Count - 1;
            for (arrI = position; arrI < re.Count; ++arrI)
            {
                switch (re[arrI].Line.InsetIdx)
                {
                    case 0:
                        if (outer == -1)
                        {
                            outer = arrI;
                        }

                        break;
                    case 1:
                        if (firstInternal == -1 && arrI > outer && outer != -1)
                        {
                            firstInternal = arrI;
                        }

                        break;
                    case 2:
                        if (secondInternal == -1 && arrI > firstInternal && outer != -1)
                        {
                            secondInternal = arrI;
                        }

                        break;
                }

                if (outer > -1 && firstInternal > -1 && re[arrI].Line.InsetIdx == 0)
                {
                    // 已有第 1 圈之后又遇到外墙：进入下一个岛。
                    arrI--;
                    maxInternal = arrI;
                    break;
                }
            }

            if (outer > -1 && firstInternal > -1 && secondInternal > -1)
            {
                var sandwich = new Entity[maxInternal - position + 1];
                for (int j = maxInternal; j >= position; --j)
                {
                    if (j >= secondInternal)
                    {
                        sandwich[maxInternal - j] = re[j];
                        current++;
                    }
                }

                for (int j = position; j < secondInternal; ++j)
                {
                    sandwich[++current] = re[j];
                }

                for (int j = position; j <= maxInternal; ++j)
                {
                    entities[j] = sandwich[j - position];
                }
            }

            position = arrI + 1;
        }

        var result = new List<ExtrusionLine>(entities.Count);
        foreach (Entity e in entities)
        {
            result.Add(e.Line);
        }

        return result;
    }

    private static List<Entity> StablePartition(List<Entity> items, Func<Entity, bool> front)
    {
        var a = new List<Entity>(items.Count);
        var b = new List<Entity>();
        foreach (Entity e in items)
        {
            (front(e) ? a : b).Add(e);
        }

        a.AddRange(b);
        return a;
    }

    /// <summary>原版 arachne_lines_touch：一线各结点到另一线各段的距离不超过 max(下限, 两处线宽和 / 2)，两个方向任一成立即相触。</summary>
    private static bool LinesTouch(ExtrusionLine a, ExtrusionLine b, double minThreshold) => OneWay(a, b, minThreshold) || OneWay(b, a, minThreshold);

    private static bool OneWay(ExtrusionLine from, ExtrusionLine to, double minThreshold)
    {
        List<Junction> tj = to.Junctions;
        foreach (Junction j in from.Junctions)
        {
            double px = j.P.X, py = j.P.Y;
            for (int k = 0; k + 1 < tj.Count; ++k)
            {
                Junction j0 = tj[k], j1 = tj[k + 1];
                double s0x = j0.P.X, s0y = j0.P.Y;
                double segX = j1.P.X - s0x, segY = j1.P.Y - s0y;
                double l2 = (segX * segX) + (segY * segY);
                double t = l2 > 0.0 ? Math.Clamp((((px - s0x) * segX) + ((py - s0y) * segY)) / l2, 0.0, 1.0) : 0.0;
                double w = j0.W + (t * (double)(j1.W - j0.W));
                double touch = Math.Max(minThreshold, 0.5 * (j.W + w));
                double dx = s0x + (t * segX) - px, dy = s0y + (t * segY) - py;
                if (Math.Sqrt((dx * dx) + (dy * dy)) <= touch)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>MSVC <c>std::hash&lt;int&gt;</c>：4 个字节（小端）的 64 位 FNV-1a。</summary>
    private static ulong HashInt(int key)
    {
        ulong h = 14695981039346656037UL;
        uint k = unchecked((uint)key);
        for (int i = 0; i < 4; i++)
        {
            h ^= (k >> (8 * i)) & 0xFF;
            h = unchecked(h * 1099511628211UL);
        }

        return h;
    }

    /// <summary>原版 <c>std::unordered_set&lt;int&gt;</c> 按插入次序建好后的遍历次序（MSVC）。</summary>
    private static List<int> MsvcSetOrder(IEnumerable<int> inserted)
    {
        var set = new MsvcHashMap<int, bool>(HashInt);
        foreach (int i in inserted)
        {
            if (!set.TryGetValue(i, out _))
            {
                set[i] = true;
            }
        }

        var order = new List<int>(set.Count);
        foreach ((int key, bool _) in set.InOrder())
        {
            order.Add(key);
        }

        return order;
    }

    /// <summary>原版 findAllTouchingPerimeters：取圈号为 <paramref name="insetIdx"/>、不是外墙、不在参照集 <paramref name="references"/> 中、与某条参照墙线相触者，按
    /// unordered_set 的遍历次序返回。</summary>
    private static List<int> FindAllTouching(List<Entity> entities, List<int> references, long thresholdExternal, long thresholdInternal, int insetIdx)
    {
        var refSet = new HashSet<int>(references);
        var touching = new List<int>();
        foreach (int r in references)
        {
            Entity reference = entities[r];
            for (int i = 0; i < entities.Count; ++i)
            {
                if (refSet.Contains(i))
                {
                    continue;
                }

                Entity e = entities[i];
                if (e.Line.InsetIdx == 0 || e.Line.InsetIdx != insetIdx)
                {
                    continue;
                }

                double threshold = reference.Line.InsetIdx == 0 ? thresholdExternal : thresholdInternal;
                if (LinesTouch(reference.Line, e.Line, threshold))
                {
                    touching.Add(i);
                }
            }
        }

        return MsvcSetOrder(touching);
    }

    /// <summary>首个最长者（std::max_element，比较 getLength）。</summary>
    private static int MaxByLength(List<Entity> entities, List<int> indices)
    {
        int best = 0;
        for (int k = 1; k < indices.Count; k++)
        {
            if (entities[indices[best]].Line.Length() < entities[indices[k]].Line.Length())
            {
                best = k;
            }
        }

        return best;
    }

    private static List<Entity> ReorderByProximity(List<Entity> entities, long thresholdExternal, long thresholdInternal)
    {
        var reordered = new List<Entity>(entities.Count);
        var included = new HashSet<int>();

        void FromReference(int referenceIndex)
        {
            // 第 1 级：与外墙相触的第 1 圈墙线；第 1 圈线又触到别的外墙时，那条外墙并入本岛（孔先）。
            var outerIndices = new List<int> { referenceIndex };
            var first = new List<int>();
            for (int next = 0; next < outerIndices.Count; ++next)
            {
                foreach (int idx in FindAllTouching(entities, [outerIndices[next]], thresholdExternal, thresholdInternal, 1))
                {
                    if (first.Contains(idx))
                    {
                        continue;
                    }

                    first.Add(idx);
                    for (int i = 0; i < entities.Count; ++i)
                    {
                        if (entities[i].Line.InsetIdx == 0 && !included.Contains(i) && !outerIndices.Contains(i)
                            && LinesTouch(entities[i].Line, entities[idx].Line, thresholdExternal))
                        {
                            outerIndices.Add(i);
                        }
                    }
                }
            }

            // std::stable_partition：闭合的孔外墙在前。
            var holes = new List<int>();
            var rest = new List<int>();
            foreach (int idx in outerIndices)
            {
                (entities[idx].Line.IsClosed && !entities[idx].IsContour ? holes : rest).Add(idx);
            }

            outerIndices = [.. holes, .. rest];

            if (first.Count > 0)
            {
                int m = MaxByLength(entities, first);
                (first[m], first[^1]) = (first[^1], first[m]); // 最长的第 1 级墙线移到末尾
            }

            foreach (int idx in outerIndices)
            {
                reordered.Add(entities[idx]);
                included.Add(idx);
            }

            foreach (int idx in first)
            {
                if (included.Add(idx))
                {
                    reordered.Add(entities[idx]);
                }
            }

            int inset = 2;
            while (true)
            {
                List<int> currentSet = MsvcSetOrder(first);
                List<int> current = FindAllTouching(entities, currentSet, thresholdExternal, thresholdInternal, inset);
                if (current.Count == 0)
                {
                    break;
                }

                current.RemoveAll(included.Contains);
                if (current.Count > 0)
                {
                    int m = MaxByLength(entities, current);
                    (current[m], current[0]) = (current[0], current[m]); // 最长的移到最前
                }

                foreach (int idx in current)
                {
                    if (included.Add(idx))
                    {
                        reordered.Add(entities[idx]);
                    }
                }

                first = current;
                inset++;
            }
        }

        for (int r = 0; r < entities.Count; ++r)
        {
            if (entities[r].Line.InsetIdx == 0 && !included.Contains(r))
            {
                FromReference(r);
            }
        }

        for (int i = 0; i < entities.Count; ++i)
        {
            if (!included.Contains(i))
            {
                reordered.Add(entities[i]);
            }
        }

        return reordered;
    }
}
