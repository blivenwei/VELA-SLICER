using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>一个打印区域的成段参数。</summary>
/// <param name="Multiple">倍数 N（1 = 不合层）〔Lix PrintObject.cpp region_layer_height_multiplier〕。</param>
/// <param name="BeadNm">外墙线宽的一半。</param>
/// <param name="GuardBeadNm">外墙耗材喷嘴直径的一半（色带保护与回填的 bead）。</param>
/// <param name="MinRun">最短段长（行）；只合墙时按墙耗材求。</param>
/// <param name="WallFilament">外墙耗材（filament_on_layer 用）。</param>
/// <param name="WallMultiple">只合墙的倍数（区域倍数不 &gt; 1 时；1 = 不合墙）〔wall_layer_height_multiplier〕。</param>
/// <param name="SplitCoarse">分割墙层高的粗类倍数（1 = 不分割）〔wall_split_pitches〕。</param>
internal sealed record RegionRunRegion(int Multiple, long BeadNm, long GuardBeadNm, int MinRun, int WallFilament, int WallMultiple = 1, int SplitCoarse = 1);

/// <summary>一个（细层，区域）格：原版 <c>LayerRegion</c> 的合层字段〔Lix Layer.hpp〕。</summary>
internal sealed class RegionRunCell
{
    public RegionRunCell(PolygonSet shape) => Shape = shape;

    /// <summary>段顶 = 段长，段内其他行 = 0，其余 1。</summary>
    public int Count { get; set; } = 1;

    /// <summary>本格实际打印的截面（原版 <c>slices</c>）。</summary>
    public PolygonSet Shape { get; set; }

    /// <summary>截面被本步改过（未改的格沿用输入的三套区域）。</summary>
    public bool Modified { get; set; }

    /// <summary><c>m_combined_away_exposed</c>（P6 判顶 / 底面时并入邻层的这部分，经 <c>PlannedInstance.FineExposed</c>）。</summary>
    public PolygonSet Exposed { get; set; } = PolygonSet.Empty;

    /// <summary><c>m_void_fill</c>（同上）。</summary>
    public PolygonSet VoidFill { get; set; } = PolygonSet.Empty;

    /// <summary>只合墙段（<c>m_wall_combined_count</c>）：段顶 = 段长，段内其他行 = 0，其余 1。</summary>
    public int WallCount { get; set; } = 1;

    /// <summary>只合墙段高（<c>m_wall_combined_height</c>，段内各行同值；0 = 不在段内）。</summary>
    public long WallHeightNm { get; set; }

    /// <summary>分割墙粗段（<c>m_wall_split_count</c>）：粗段顶 = 粗类倍数，段内其他行 = 0，其余 1。</summary>
    public int WallSplitCount { get; set; } = 1;

    /// <summary>粗段高（<c>m_wall_split_height</c>，段内各行同值；0 = 不在粗段内）。</summary>
    public long WallSplitHeightNm { get; set; }
}

/// <summary>按区域合层：逐行移植原版 <c>PrintObject::apply_extruder_layer_heights</c>〔Lix PrintObjectSlice.cpp〕中整区域成段（含色带保护、梯级、min_run）
/// 、封闭空腔回填与悬空碎块。输入为物体细网格上每细层每区域的截面（区域剖分、锥体、涂色、补偿之后）与物体总截面 <c>lslices</c>。区域倍数不 &gt; 1 时墙单独成段（walls_only 分支），内外墙分开层高时粗类另按粗段标记。
/// 纯函数、确定性。</summary>
internal static class RegionRunPlanner
{
    /// <summary>第一合层〔Lix Print.hpp first_combined_layer_idx〕。</summary>
    public const int FirstCombinedLayer = 1;

    /// <summary>scale_(0.1)〔Lix PrintObjectSlice.cpp〕。</summary>
    private const long AnchorDistNm = 100_000;

    /// <param name="slices">[细层][区域] 截面；本函数改写其中的元素（调用方传入副本）。</param>
    /// <param name="heights">各细层层厚（nm）。</param>
    /// <param name="lslices">各细层物体总截面（不改）。</param>
    public static RegionRunCell[][] Plan(PolygonSet[][] slices, long[] heights, PolygonSet[] lslices, IReadOnlyList<RegionRunRegion> regions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(slices);
        ArgumentNullException.ThrowIfNull(heights);
        ArgumentNullException.ThrowIfNull(lslices);
        ArgumentNullException.ThrowIfNull(regions);
        int n = slices.Length;
        int nr = regions.Count;
        var cells = new RegionRunCell[n][];
        for (int l = 0; l < n; l++)
        {
            cells[l] = new RegionRunCell[nr];
            for (int r = 0; r < nr; r++)
            {
                cells[l][r] = new RegionRunCell(slices[l][r]);
            }
        }

        bool any = false;
        foreach (RegionRunRegion rr in regions)
        {
            any |= rr.Multiple > 1 || rr.WallMultiple > 1 || rr.SplitCoarse > 1;
        }

        // 935–974：少于两层、无合层区域、或只有首层可合时不做。
        if (n < 2 || nr == 0 || !any || n <= FirstCombinedLayer + 1)
        {
            return cells;
        }

        var g = new Geometry(ct);
        for (int r = 0; r < nr; r++)
        {
            ct.ThrowIfCancellationRequested();
            if (regions[r].Multiple > 1)
            {
                CombineRegion(g, cells, heights, lslices, regions[r], r, ct);
            }
            else
            {
                // 1084–1086：细类倍数为 1（分割墙的细类按物体层高）时没有细段，只做粗段。
                if (regions[r].WallMultiple > 1)
                {
                    MarkWallRuns(g, cells, heights, regions[r], r, ct);
                }

                if (regions[r].SplitCoarse > 1)
                {
                    MarkWallSplits(g, cells, heights, regions[r], r, ct);
                }
            }
        }

        FillEnclosedVoids(g, cells, heights, lslices, regions, ct);
        DropFloatingPieces(g, cells, lslices, ct);
        return cells;
    }

    // 982–1230：一个区域的贪心成段（整区域；walls-only / split 不移植）。
    private static void CombineRegion(Geometry g, RegionRunCell[][] cells, long[] heights, PolygonSet[] lslices, RegionRunRegion region, int r, CancellationToken ct)
    {
        int n = cells.Length;
        int mult = region.Multiple;
        long bead = region.BeadNm;
        long guardBead = region.GuardBeadNm;
        int minRun = region.MinRun;
        const int firstIdx = FirstCombinedLayer;
        PolygonSet Slices(int l) => cells[l][r].Shape;

        // 1025–1043：色带保护所用的原逐层形状（visited 之前保存，已提交段的层只剩公共形状）。
        var original = new PolygonSet[n];
        int pruned = 0, visited = 0;
        PolygonSet OwnAt(int l) => l <= visited ? original[l] ?? PolygonSet.Empty : Slices(l);
        PolygonSet OtherRegionsAt(int l) => g.Diff(lslices[l], original[l] ?? PolygonSet.Empty);

        // 1047–1063
        bool CoveredOrThick(PolygonSet area, int start, int runBottom)
        {
            int nextRunTop = runBottom + (2 * mult) - 1;
            for (int l = start + 1; l <= nextRunTop; l++)
            {
                if (l >= n)
                {
                    return false;
                }

                if (g.Opening(g.Diff(area, lslices[l]), guardBead).Count > 0)
                {
                    return false;
                }

                area = g.Opening(g.Inter(area, OwnAt(l)), guardBead);
                if (area.Count == 0)
                {
                    return true;
                }
            }

            return true;
        }

        // 1064–1083
        bool OnOtherRegion(PolygonSet area, int from, int runBottom)
        {
            PolygonSet rest = area;
            int steps = 0;
            for (int l = from; l >= 0 && steps <= mult; l--, steps++)
            {
                if (l < pruned)
                {
                    return false;
                }

                if (g.Opening(g.Inter(rest, OtherRegionsAt(l)), guardBead).Count > 0)
                {
                    return true;
                }

                if (l < runBottom)
                {
                    rest = g.Diff(rest, Slices(l)); // own printed material
                }

                rest = g.Opening(g.Inter(rest, lslices[l]), guardBead); // over air: resolved
                if (rest.Count == 0)
                {
                    return false;
                }
            }

            return false;
        }

        original[firstIdx - 1] = Slices(firstIdx - 1); // 1084–1087
        visited = firstIdx - 1;
        int idx = firstIdx;
        while (idx < n)
        {
            ct.ThrowIfCancellationRequested();
            for (; pruned + mult + 1 < idx; pruned++)
            {
                original[pruned] = PolygonSet.Empty; // 1094–1095
            }

            PolygonSet merged = Slices(idx);
            original[idx] = merged;
            visited = idx;
            if (merged.Count == 0)
            {
                idx++; // 1101–1105：本层没有本区域
                continue;
            }

            // 1106–1146：向上长段。
            int topIdx = idx;
            while (topIdx + 1 < n && topIdx + 1 - idx < mult)
            {
                int next = topIdx + 1;
                if (heights[next] != heights[idx])
                {
                    break;
                }

                PolygonSet expolys = Slices(next);
                original[next] = expolys;
                visited = next;
                if (expolys.Count == 0)
                {
                    break; // 1118–1120：柱帽
                }

                PolygonSet nextMerged = g.Inter(expolys, merged);
                if (nextMerged.Count == 0)
                {
                    break; // 1121–1124：横向错开
                }

                if (g.Opening(nextMerged, bead).Count == 0)
                {
                    break; // 1125–1129：容不下一道线
                }

                // 1131–1142：色带保护。
                PolygonSet appearing = g.Opening(g.Diff(expolys, merged), guardBead);
                if (appearing.Count > 0 && !CoveredOrThick(appearing, next, idx) && OnOtherRegion(appearing, next - 1, idx))
                {
                    break;
                }

                PolygonSet vanishing = g.Opening(g.Diff(g.Diff(merged, nextMerged), lslices[next]), guardBead);
                if (vanishing.Count > 0 && OnOtherRegion(vanishing, idx - 1, idx))
                {
                    break;
                }

                merged = nextMerged;
                topIdx = next;
            }

            // 1147–1165：梯级。
            int commitLength = topIdx + 1 - idx;
            if (commitLength >= 2)
            {
                int rungLen = mult - ((idx - firstIdx) % mult);
                int minLen = Math.Max(minRun, 2);
                if (rungLen < commitLength)
                {
                    if (rungLen >= minLen)
                    {
                        commitLength = rungLen;
                    }
                    else if (minLen < mult && commitLength > minLen)
                    {
                        commitLength = minLen;
                    }
                }
            }

            // 1166–1179：min_run 余数。
            if (commitLength >= 2 && minRun > 1)
            {
                int above = 0;
                for (int i = idx + commitLength; i < n && above < minRun; i++)
                {
                    if (Slices(i).Count == 0)
                    {
                        break;
                    }

                    above++;
                }

                if (above > 0 && above < minRun)
                {
                    int shift = minRun - above;
                    if (commitLength >= minRun + shift && commitLength - shift >= 2)
                    {
                        commitLength -= shift;
                    }
                }
            }

            if (commitLength < 2)
            {
                idx++; // 1180–1184：按物体层高打印
                continue;
            }

            int commitTop = idx + commitLength - 1;
            if (commitTop != topIdx)
            {
                merged = Slices(idx); // 1186–1191：截短的段重新求公共形状
                for (int i = idx + 1; i <= commitTop; i++)
                {
                    merged = g.Inter(Slices(i), merged);
                }
            }

            // 1209–1226：提交。
            RegionRunCell top = cells[commitTop][r];
            PolygonSet topRemainder = top.Shape;
            top.Shape = merged;
            top.Modified = true;
            top.Count = commitTop - idx + 1;
            top.Exposed = g.Diff(topRemainder, merged);
            for (int i = idx; i < commitTop; i++)
            {
                RegionRunCell away = cells[i][r];
                away.Exposed = g.Diff(away.Shape, merged);
                away.Shape = PolygonSet.Empty;
                away.Modified = true;
                away.Count = 0;
            }

            idx = commitTop + 1;
        }
    }

    // walls_only 分支：只标记墙段，不动截面（各层保留自己的形状、填充与表面）。不做色带保护与梯级，min_run 余数照做。
    private static void MarkWallRuns(Geometry g, RegionRunCell[][] cells, long[] heights, RegionRunRegion region, int r, CancellationToken ct)
    {
        int n = cells.Length;
        int mult = region.WallMultiple;
        long bead = region.BeadNm;
        int minRun = region.MinRun;
        PolygonSet Slices(int l) => cells[l][r].Shape;
        int idx = FirstCombinedLayer;
        while (idx < n)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet merged = Slices(idx);
            if (merged.Count == 0)
            {
                idx++;
                continue;
            }

            int topIdx = idx;
            while (topIdx + 1 < n && topIdx + 1 - idx < mult)
            {
                int next = topIdx + 1;
                if (heights[next] != heights[idx])
                {
                    break;
                }

                PolygonSet expolys = Slices(next);
                if (expolys.Count == 0)
                {
                    break;
                }

                PolygonSet nextMerged = g.Inter(expolys, merged);
                if (nextMerged.Count == 0 || g.Opening(nextMerged, bead).Count == 0)
                {
                    break;
                }

                merged = nextMerged;
                topIdx = next;
            }

            int commitLength = topIdx + 1 - idx;
            if (commitLength >= 2 && minRun > 1)
            {
                int above = 0;
                for (int i = idx + commitLength; i < n && above < minRun; i++)
                {
                    if (Slices(i).Count == 0)
                    {
                        break;
                    }

                    above++;
                }

                if (above > 0 && above < minRun)
                {
                    int shift = minRun - above;
                    if (commitLength >= minRun + shift && commitLength - shift >= 2)
                    {
                        commitLength -= shift;
                    }
                }
            }

            if (commitLength < 2)
            {
                idx++;
                continue;
            }

            // 1196–1206：段内各行都记段高（墙按段高生成），段顶记段长、其余记 0。
            int commitTop = idx + commitLength - 1;
            long height = 0;
            for (int i = idx; i <= commitTop; i++)
            {
                height += heights[i];
            }

            for (int i = idx; i <= commitTop; i++)
            {
                cells[i][r].WallCount = i == commitTop ? commitLength : 0;
                cells[i][r].WallHeightNm = height;
            }

            idx = commitTop + 1;
        }
    }

    // 1229–1278：分割墙层高的粗段。细节奏按粗类倍数分组，粗段顶一次挤出粗类墙；不成粗段处粗类随细节奏。
    private static void MarkWallSplits(Geometry g, RegionRunCell[][] cells, long[] heights, RegionRunRegion region, int r, CancellationToken ct)
    {
        int n = cells.Length;
        int coarse = region.SplitCoarse;
        int fine = Math.Max(1, region.WallMultiple);
        PolygonSet Slices(int l) => cells[l][r].Shape;
        int bottom = FirstCombinedLayer;
        while (bottom + coarse <= n)
        {
            ct.ThrowIfCancellationRequested();

            // 细类成段时粗段须覆盖整数个细段，两类段顶齐平：每个预期的细段顶须是满段。
            bool aligned = true;
            if (fine > 1)
            {
                for (int top = bottom + fine - 1; aligned && top < bottom + coarse; top += fine)
                {
                    aligned = cells[top][r].WallCount == fine;
                }
            }

            if (!aligned)
            {
                bottom++;
                continue;
            }

            // 层厚一致、各层都有本区域、公共形状开运算后仍有一个 bead（同细段）。
            PolygonSet merged = Slices(bottom);
            bool valid = merged.Count > 0;
            for (int i = bottom + 1; valid && i < bottom + coarse; i++)
            {
                PolygonSet expolys = Slices(i);
                merged = expolys.Count == 0 ? PolygonSet.Empty : g.Inter(expolys, merged);
                valid = merged.Count > 0 && heights[i] == heights[bottom];
            }

            if (valid)
            {
                valid = g.Opening(merged, region.BeadNm).Count > 0;
            }

            if (!valid)
            {
                bottom += fine;
                continue;
            }

            int splitTop = bottom + coarse - 1;
            long height = 0;
            for (int i = bottom; i <= splitTop; i++)
            {
                height += heights[i];
            }

            for (int i = bottom; i <= splitTop; i++)
            {
                cells[i][r].WallSplitCount = i == splitTop ? coarse : 0;
                cells[i][r].WallSplitHeightNm = height;
            }

            bottom = splitTop + 1;
        }
    }

    // 1300–1679：封闭空腔回填。
    private static void FillEnclosedVoids(Geometry g, RegionRunCell[][] cells, long[] heights, PolygonSet[] lslices, IReadOnlyList<RegionRunRegion> regions, CancellationToken ct)
    {
        int n = cells.Length;
        int nr = regions.Count;
        const int firstIdx = FirstCombinedLayer;
        var beads = new long[nr];
        var minRuns = new int[nr];
        var multipliers = new int[nr];
        int maxMult = 1;
        long maxBead = 0;
        for (int r = 0; r < nr; r++)
        {
            beads[r] = regions[r].GuardBeadNm; // 1325
            multipliers[r] = regions[r].Multiple;
            minRuns[r] = regions[r].Multiple > 1 ? regions[r].MinRun : 1; // 1326–1335
            maxMult = Math.Max(maxMult, multipliers[r]);
            maxBead = Math.Max(maxBead, beads[r]);
        }

        int CountAt(int l, int r) => cells[l][r].Count;
        PolygonSet ShapeAt(int l, int r) => cells[l][r].Shape;
        int TopOf(int l, int r)
        {
            int t = l;
            while (t < n && CountAt(t, r) == 0)
            {
                t++;
            }

            return t;
        }

        bool AbsentAt(int l, int r) => CountAt(l, r) == 1 && ShapeAt(l, r).Count == 0;
        bool FilamentOnLayer(int l, int f)
        {
            int filament = regions[f].WallFilament;
            for (int r = 0; r < nr; r++)
            {
                if (ShapeAt(l, r).Count > 0 && regions[r].WallFilament == filament)
                {
                    return true;
                }
            }

            return false;
        }

        // 1363–1371
        var printed = new PolygonSet[n];
        for (int l = 0; l < n; l++)
        {
            var p = new List<PolygonSet>();
            for (int r = 0; r < nr; r++)
            {
                int t = TopOf(l, r);
                if (t < n)
                {
                    p.Add(ShapeAt(t, r));
                }
            }

            printed[l] = g.Union(p);
        }

        // 1372–1385
        var voids = new PolygonSet[n];
        for (int l = 0; l < n; l++)
        {
            voids[l] = PolygonSet.Empty;
        }

        for (int l = n - 2; l >= firstIdx; l--)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet free = g.Opening(g.Diff(lslices[l], printed[l]), AnchorDistNm);
            if (free.Count == 0)
            {
                continue;
            }

            voids[l] = g.Inter(free, g.Union([printed[l + 1], voids[l + 1]]));
        }

        var accepted = new PolygonSet[n];
        for (int l = 0; l < n; l++)
        {
            accepted[l] = PolygonSet.Empty;
        }

        void SubtractExposed(int l, PolygonSet area)
        {
            for (int r = 0; r < nr; r++)
            {
                RegionRunCell row = cells[l][r];
                if (row.Exposed.Count > 0)
                {
                    row.Exposed = g.Diff(row.Exposed, area);
                }
            }
        }

        // 1388–1416
        void Give(int f, int bottom, int top, PolygonSet area, bool newRun)
        {
            RegionRunCell fl = cells[top][f];
            if (newRun)
            {
                fl.Shape = area;
                fl.Count = top - bottom + 1;
                for (int l = bottom; l < top; l++)
                {
                    cells[l][f].Count = 0;
                    cells[l][f].Modified = true;
                }
            }
            else
            {
                fl.Shape = Geometry.UnionSafety([fl.Shape, area]);
            }

            fl.Modified = true;
            fl.VoidFill = g.Union([fl.VoidFill, area]);
            for (int l = bottom; l <= top; l++)
            {
                printed[l] = g.Union([printed[l], area]);
                voids[l] = g.Diff(voids[l], area);
                SubtractExposed(l, area);
            }
        }

        // 1419–1429
        int DominantAt(PolygonSet area, int i)
        {
            int best = -1;
            Int128 bestArea = Int128.Zero;
            for (int r = 0; r < nr; r++)
            {
                int t = TopOf(i, r);
                if (t < n)
                {
                    Int128 a = g.Inter(area, ShapeAt(t, r)).Area2();
                    if (a > bestArea)
                    {
                        bestArea = a;
                        best = r;
                    }
                }
            }

            return best;
        }

        // 1430–1438
        int RegionBelow(PolygonSet area, int l)
        {
            for (int i = l - 1; i >= 0 && l - i <= 2 * maxMult; i--)
            {
                int r = DominantAt(area, i);
                if (r >= 0)
                {
                    return r;
                }

                if (g.Inter(area, accepted[i]).Count == 0)
                {
                    break;
                }
            }

            return -1;
        }

        // 1440–1448
        int RegionAbove(PolygonSet area, int l)
        {
            for (int i = l + 1; i < n; i++)
            {
                int r = DominantAt(area, i);
                if (r >= 0)
                {
                    return r;
                }

                if (g.Inter(area, voids[i]).Count == 0)
                {
                    break;
                }
            }

            return -1;
        }

        long skinDepth = 2 * maxBead; // 1450
        bool Abuts(int f, int t, PolygonSet area) => g.Inter(g.OffsetMiter(area, beads[f]), ShapeAt(t, f)).Count > 0; // 1452–1454

        for (int row = firstIdx; row < n; row++)
        {
            if (voids[row].Count == 0)
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            // 1459–1465
            PolygonSet todo = g.Opening(g.Inter(voids[row], g.Union([printed[row - 1], accepted[row - 1]])), AnchorDistNm);
            if (todo.Count == 0)
            {
                continue;
            }

            PolygonSet skin = g.Diff(lslices[row], g.OffsetMiter(lslices[row], -skinDepth)); // 1466

            // 1467–1508：起点恰在本行的现有段。
            {
                var candidates = new List<(int Region, int Top, int Count)>();
                for (int r = 0; r < nr; r++)
                {
                    int t = TopOf(row, r);
                    if (t >= n || ShapeAt(t, r).Count == 0)
                    {
                        continue;
                    }

                    int c = Math.Max(CountAt(t, r), 1);
                    if (t + 1 - c == row)
                    {
                        candidates.Add((r, t, c));
                    }
                }

                int below = candidates.Count == 0 ? -1 : RegionBelow(todo, row);
                var adjacent = new bool[candidates.Count];
                for (int i = 0; i < candidates.Count; i++)
                {
                    adjacent[i] = Abuts(candidates[i].Region, candidates[i].Top, todo);
                }

                var order = new int[candidates.Count];
                for (int i = 0; i < order.Length; i++)
                {
                    order[i] = i;
                }

                // std::stable_sort
                Collections.StableSort.Sort(order.AsSpan(), Comparer<int>.Create((ia, ib) =>
                {
                    if (adjacent[ia] != adjacent[ib])
                    {
                        return adjacent[ia] ? -1 : 1;
                    }

                    (int Region, int Top, int Count) a = candidates[ia], b = candidates[ib];
                    if (a.Count != b.Count)
                    {
                        return a.Count > b.Count ? -1 : 1;
                    }

                    bool ab = a.Region == below, bb = b.Region == below;
                    return ab == bb ? 0 : (ab ? -1 : 1);
                }));
                foreach (int i in order)
                {
                    (int Region, int Top, int Count) c = candidates[i];
                    if (todo.Count == 0)
                    {
                        break;
                    }

                    PolygonSet area = adjacent[i] ? todo : g.Diff(todo, skin);
                    for (int l = row + 1; l <= c.Top && area.Count > 0; l++)
                    {
                        area = g.Inter(area, voids[l]);
                    }

                    area = g.Opening(area, beads[c.Region]);
                    if (area.Count == 0)
                    {
                        continue;
                    }

                    Give(c.Region, row, c.Top, area, false);
                    todo = g.Diff(todo, area);
                }
            }

            if (todo.Count == 0)
            {
                continue;
            }

            // 1511–1541：错一行的段，本行接受原样。
            if (row + 1 < n)
            {
                var stepped = new List<PolygonSet>();
                for (int r = 0; r < nr; r++)
                {
                    int t = TopOf(row + 1, r);
                    if (t >= n || ShapeAt(t, r).Count == 0)
                    {
                        continue;
                    }

                    int c = Math.Max(CountAt(t, r), 1);
                    if (t + 1 - c != row + 1)
                    {
                        continue;
                    }

                    PolygonSet area = todo;
                    for (int l = row + 1; l <= t && area.Count > 0; l++)
                    {
                        area = g.Inter(area, voids[l]);
                    }

                    area = g.Opening(area, beads[r]);
                    if (area.Count > 0 && Abuts(r, t, area))
                    {
                        stepped.Add(area);
                    }
                }

                if (stepped.Count > 0)
                {
                    PolygonSet st = g.Union(stepped);
                    accepted[row] = g.Union([accepted[row], st]);
                    SubtractExposed(row, st);
                    todo = g.Diff(todo, st);
                    if (todo.Count == 0)
                    {
                        continue;
                    }
                }
            }

            // 1551–1560
            int maxLen = 1;
            {
                PolygonSet rest = todo;
                for (int l = row + 1; l < n && maxLen < 2 * maxMult; l++)
                {
                    rest = g.Inter(rest, voids[l]);
                    if (rest.Count == 0)
                    {
                        break;
                    }

                    maxLen++;
                }
            }

            // 1563–1580
            PolygonSet NewRun(int f, int len, PolygonSet area)
            {
                if (multipliers[f] > 1)
                {
                    if (len < 2 || len > multipliers[f] || len < minRuns[f])
                    {
                        return PolygonSet.Empty;
                    }

                    for (int l = row; l < row + len; l++)
                    {
                        if (!AbsentAt(l, f))
                        {
                            return PolygonSet.Empty;
                        }
                    }
                }

                PolygonSet fill = g.Opening(area, beads[f]);
                if (fill.Count == 0)
                {
                    return PolygonSet.Empty;
                }

                if (multipliers[f] > 1)
                {
                    Give(f, row, row + len - 1, fill, true);
                }
                else
                {
                    for (int l = row; l < row + len; l++)
                    {
                        Give(f, l, l, fill, false);
                    }
                }

                return fill;
            }

            // 1583–1611
            PolygonSet TakeOver(int len, PolygonSet area)
            {
                PolygonSet taken = PolygonSet.Empty;
                for (int h = 0; h < nr; h++)
                {
                    if (multipliers[h] <= 1 || CountAt(row, h) != 0)
                    {
                        continue;
                    }

                    int th = TopOf(row, h);
                    if (th >= n || th + 1 - CountAt(th, h) != row)
                    {
                        continue;
                    }

                    PolygonSet fill = g.Diff(area, taken);
                    for (int l = row + len; l <= th && fill.Count > 0; l++)
                    {
                        for (int r = 0; r < nr && fill.Count > 0; r++)
                        {
                            if (multipliers[r] > 1 && r != h)
                            {
                                int t = TopOf(l, r);
                                if (t < n)
                                {
                                    fill = g.Diff(fill, ShapeAt(t, r));
                                }
                            }
                        }
                    }

                    fill = g.Opening(fill, beads[h]);
                    if (fill.Count == 0)
                    {
                        continue;
                    }

                    for (int l = row + len; l <= th; l++)
                    {
                        for (int r = 0; r < nr; r++)
                        {
                            if (multipliers[r] <= 1 && cells[l][r].Shape.Count > 0)
                            {
                                cells[l][r].Shape = g.Diff(cells[l][r].Shape, fill);
                                cells[l][r].Modified = true;
                            }
                        }
                    }

                    Give(h, row, th, fill, false);
                    taken = g.Union([taken, fill]);
                }

                return taken;
            }

            // 1612–1670
            for (int len = maxLen; len >= 1 && todo.Count > 0; len--)
            {
                PolygonSet area = todo;
                for (int l = row + 1; l < row + len && area.Count > 0; l++)
                {
                    area = g.Inter(area, voids[l]);
                }

                if (len == 1 && row + 1 < n)
                {
                    area = g.Diff(area, voids[row + 1]); // exactly one free row: the row above is printed
                }

                if (area.Count == 0)
                {
                    continue;
                }

                int below = RegionBelow(area, row);
                int above = RegionAbove(area, row + len - 1);
                void Take(PolygonSet fill)
                {
                    if (fill.Count > 0)
                    {
                        area = g.Diff(area, fill);
                        todo = g.Diff(todo, fill);
                    }
                }

                if (below >= 0 && multipliers[below] > 1)
                {
                    Take(NewRun(below, len, area));
                }

                if (area.Count > 0 && above >= 0 && multipliers[above] <= 1)
                {
                    Take(TakeOver(len, area));
                }

                if (area.Count > 0 && above >= 0 && multipliers[above] > 1)
                {
                    Take(NewRun(above, len, area));
                }

                if (area.Count > 0 && len == 1)
                {
                    // 1634–1653：段下的单行接受原样。
                    var underRun = new List<PolygonSet>();
                    if (row + 1 < n)
                    {
                        for (int r = 0; r < nr; r++)
                        {
                            int t = TopOf(row + 1, r);
                            if (t < n && CountAt(t, r) >= 2)
                            {
                                underRun.Add(g.Inter(area, ShapeAt(t, r)));
                            }
                        }
                    }

                    PolygonSet ur = g.Union(underRun);
                    if (ur.Count > 0)
                    {
                        accepted[row] = g.Union([accepted[row], ur]);
                        SubtractExposed(row, ur);
                        Take(ur);
                    }
                }

                // 1654–1669
                for (int r = 0; r < nr && area.Count > 0; r++)
                {
                    if (multipliers[r] > 1 && r != below && r != above && FilamentOnLayer(row + len - 1, r))
                    {
                        Take(NewRun(r, len, g.Diff(area, skin)));
                    }
                }

                if (area.Count > 0 && below >= 0 && multipliers[below] <= 1)
                {
                    Take(NewRun(below, len, area));
                }

                for (int r = 0; r < nr && area.Count > 0; r++)
                {
                    if (multipliers[r] <= 1 && r != below && r != above)
                    {
                        bool onLayers = true;
                        for (int l = row; onLayers && l < row + len; l++)
                        {
                            onLayers = FilamentOnLayer(l, r);
                        }

                        if (onLayers)
                        {
                            Take(NewRun(r, len, g.Diff(area, skin)));
                        }
                    }
                }
            }
        }

        // 1672–1678
        for (int l = firstIdx; l < n; l++)
        {
            for (int r = 0; r < nr; r++)
            {
                if (cells[l][r].Exposed.Count > 0)
                {
                    cells[l][r].Exposed = g.Diff(cells[l][r].Exposed, printed[l]);
                }
            }
        }
    }

    // 1680–1762：悬空碎块。
    private static void DropFloatingPieces(Geometry g, RegionRunCell[][] cells, PolygonSet[] lslices, CancellationToken ct)
    {
        int n = cells.Length;
        int nr = n == 0 ? 0 : cells[0].Length;
        PolygonSet PrintedAt(int l)
        {
            var p = new List<PolygonSet>(nr);
            for (int r = 0; r < nr; r++)
            {
                p.Add(cells[l][r].Shape);
            }

            return g.Union(p);
        }

        for (int idx = FirstCombinedLayer; idx < n; idx++)
        {
            ct.ThrowIfCancellationRequested();
            bool combiningNearby = false;
            for (int r = 0; r < nr && !combiningNearby; r++)
            {
                combiningNearby = cells[idx][r].Count != 1 || cells[idx - 1][r].Count != 1;
            }

            if (!combiningNearby)
            {
                continue;
            }

            PolygonSet printedBelow = PrintedAt(idx - 1);
            PolygonSet printedNow = PrintedAt(idx);
            PolygonSet unprintedNow = g.Opening(g.Diff(lslices[idx], printedNow), AnchorDistNm);
            for (int r = 0; r < nr; r++)
            {
                RegionRunCell layerm = cells[idx][r];
                if (layerm.Count != 1 || layerm.WallCount != 1 || layerm.WallSplitCount != 1 || layerm.Shape.Count == 0)
                {
                    continue; // 1697–1701：段成员与只合墙段的行不裁
                }

                PolygonSet own = layerm.Shape;
                PolygonSet floating = g.Diff(own, printedBelow);
                if (floating.Count == 0)
                {
                    continue;
                }

                PolygonSet anchors = g.Diff(printedNow, floating);
                RegionRunCell? fillTarget = null;
                var filled = new List<PolygonSet>();
                var dropped = new List<PolygonSet>();
                for (int q = 0; q < floating.Count; q++)
                {
                    PolygonSet piece = InfillGeometry.Island(floating, q);
                    PolygonSet nearby = g.OffsetMiter(piece, AnchorDistNm);
                    if (g.Inter(nearby, anchors).Count > 0)
                    {
                        // 1713–1731 fill_by_covering_run
                        for (int other = 0; other < nr; other++)
                        {
                            RegionRunCell neighbor = cells[idx][other];
                            if (other == r || neighbor.Count < 2 || g.Inter(nearby, neighbor.Shape).Count == 0)
                            {
                                continue;
                            }

                            int runBottom = idx + 1 - neighbor.Count;
                            if (runBottom > 0 && g.Inter(piece, PrintedAt(runBottom - 1)).Count > 0)
                            {
                                break; // carried below the covering run: the flush bridge is fine
                            }

                            PolygonSet fill = piece;
                            for (int i = runBottom; i <= idx && fill.Count > 0; i++)
                            {
                                fill = g.Inter(fill, lslices[i]);
                            }

                            if (fill.Count > 0)
                            {
                                // 照原版：同一区域同一层只记一个 fill_target（最后一个覆盖段），各块都并到它上面。
                                fillTarget = neighbor;
                                filled.Add(fill);
                            }

                            break;
                        }
                    }
                    else if (g.Inter(nearby, unprintedNow).Count > 0)
                    {
                        dropped.Add(piece); // 1737–1739
                    }
                }

                if (dropped.Count == 0 && filled.Count == 0)
                {
                    continue;
                }

                PolygonSet droppedSet = g.Union(dropped);
                PolygonSet filledSet = g.Union(filled);
                layerm.Shape = g.Diff(own, g.Union([droppedSet, filledSet]));
                layerm.Modified = true;
                layerm.Exposed = g.Union([layerm.Exposed, droppedSet]);
                if (fillTarget is not null)
                {
                    fillTarget.Shape = Geometry.UnionSafety([fillTarget.Shape, filledSet]);
                    fillTarget.Modified = true;
                    for (int i = idx + 1 - fillTarget.Count; i <= idx; i++)
                    {
                        foreach (RegionRunCell row in cells[i])
                        {
                            if (row.Exposed.Count > 0)
                            {
                                row.Exposed = g.Diff(row.Exposed, filledSet);
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>原版 ClipperUtils 的几项运算（opening_ex、offset_ex 缺省斜接限 3，union_safety_offset_ex）。</summary>
    private sealed class Geometry(CancellationToken ct)
    {
        private readonly InfillGeometry _g = new(null, ct);

        public PolygonSet Inter(PolygonSet a, PolygonSet b) => _g.Inter(a, b);

        public PolygonSet Diff(PolygonSet a, PolygonSet b) => _g.Diff(a, b);

        public PolygonSet Union(IReadOnlyList<PolygonSet> sets) => _g.Union(sets);

        public PolygonSet OffsetMiter(PolygonSet a, long d) => _g.OffsetMiter(a, d);

        /// <summary>opening_ex(a, d) = (a ⊖ d) ⊕ d，斜接。</summary>
        public PolygonSet Opening(PolygonSet a, long d) => d <= 0 || a.Count == 0 ? a : _g.OffsetMiter(_g.OffsetMiter(a, -d), d);

        /// <summary>union_safety_offset_ex(Polygons)：各环 miter 外扩 ClipperSafetyOffset（10）后求并，不内缩回来〔Lix ClipperUtils.hpp〕，
        /// 与 lslices 同一求法（<see cref="LayerSlices.SafetyUnion"/>）。</summary>
        public static PolygonSet UnionSafety(IReadOnlyList<PolygonSet> sets) => LayerSlices.SafetyUnion(sets);
    }
}
