using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;

namespace SlicerNet.Core.Slicing.Interlocking;

/// <summary>互锁梁的物体级参数〔照 Lix InterlockingGenerator.cpp〕。</summary>
/// <param name="BeamNm">梁宽 b = scaled(interlocking_beam_width)（截断取整）。</param>
/// <param name="Rotation">θ = float(deg2rad(interlocking_orientation))。</param>
/// <param name="BeamLayers">n = interlocking_beam_layer_count。</param>
/// <param name="Depth">d = interlocking_depth（格）。</param>
/// <param name="Avoidance">a = interlocking_boundary_avoidance（格）。</param>
internal readonly record struct InterlockingSettings(long BeamNm, float Rotation, int BeamLayers, int Depth, int Avoidance)
{
    /// <summary>体素格尺寸：XY 各 2b，Z 为 2n 层。</summary>
    public long CellXy => BeamNm + BeamNm;

    public long CellZ => 2L * BeamLayers;
}

/// <summary>
/// 一对外墙耗材不同的区域之间的互锁梁。照原版行为自写〔Lix InterlockingGenerator.cpp、VoxelUtils.cpp；该部分为 CuraEngine 移植，只取行为〕。
/// 坐标为原版物体坐标（调用方已减去实例锚点），Z 用层号。输入为两区域逐层的截面（XY 补偿之前），就地改写。
/// </summary>
internal sealed class InterlockingBeams
{
    /// <summary>并集闭运算量（原版 ignored_gap_ = 100 个缩放单位）。</summary>
    private const long IgnoredGapNm = 100;

    /// <summary>原版 rounding_errors。</summary>
    private const long RoundingErrorsNm = 5;

    private readonly InfillGeometry _geo;
    private readonly InterlockingSettings _s;
    private readonly long _minLineNm;
    private readonly VoxelGrid _grid;
    private readonly DilationKernel _interface;
    private readonly DilationKernel _air;

    /// <param name="minLineNm">两区域外墙线宽（层高 0.1 mm 的 Flow，scaled_width 截断）的较小者。</param>
    public InterlockingBeams(InfillGeometry geo, InterlockingSettings s, long minLineNm)
    {
        _geo = geo;
        _s = s;
        _minLineNm = minLineNm;
        _grid = new VoxelGrid(s.CellXy, s.CellXy, s.CellZ);
        _interface = DilationKernel.Prism(s.Depth, s.Depth, s.Depth);
        _air = DilationKernel.Prism(s.Avoidance, s.Avoidance, s.Avoidance);
    }

    /// <summary>改写一对区域（<paramref name="a"/>、<paramref name="b"/> 逐层，层数相同）〔照 generateInterlockingStructure〕。</summary>
    public void Apply(PolygonSet[] a, PolygonSet[] b)
    {
        int layers = a.Length;
        HashSet<VoxelCell> cellsA = ShellCells(a, _interface);
        HashSet<VoxelCell> cellsB = ShellCells(b, _interface);
        cellsA.IntersectWith(cellsB);
        if (cellsA.Count == 0)
        {
            return;
        }

        // 两区域之并（闭运算 100，转 θ），顶上另加一层空的虚层〔照 computeUnionedVolumeRegions〕。
        var unioned = new PolygonSet[layers + 1];
        for (int l = 0; l < layers; l++)
        {
            _geo.Cancellation.ThrowIfCancellationRequested();
            PolygonSet both = _geo.Union([a[l], b[l]]);
            unioned[l] = Rotate(_geo.OffsetMiter(_geo.OffsetMiter(both, IgnoredGapNm), -IgnoredGapNm), _s.Rotation);
        }

        unioned[layers] = PolygonSet.Empty;
        if (_s.Avoidance > 0)
        {
            var air = new HashSet<VoxelCell>();
            AddBoundaryCells(unioned, null, _air, air);
            cellsA.ExceptWith(air);
            HandleThinAreas(a, b, cellsA);
        }

        ApplyMicrostructure(a, b, cellsA, unioned);
    }

    /// <summary>一个区域的壳格：各层截面转 θ 后登记〔照 getShellVoxels〕。</summary>
    private HashSet<VoxelCell> ShellCells(PolygonSet[] region, DilationKernel kernel)
    {
        var rotated = new PolygonSet[region.Length];
        var raw = new List<Point2[]>[region.Length];
        for (int l = 0; l < region.Length; l++)
        {
            raw[l] = RotatedRings(region[l], _s.Rotation);
            rotated[l] = raw[l].Count == 0 ? PolygonSet.Empty : _geo.UnionRings(raw[l]);
        }

        var cells = new HashSet<VoxelCell>();
        AddBoundaryCells(rotated, raw, kernel, cells);
        return cells;
    }

    /// <summary>登记轮廓格与顶底面格〔照 addBoundaryCells〕。<paramref name="raw"/> 为转后未重整的环（原版逐点转后直接沿边走）；为 null 时按 <paramref name="layers"/> 的环走。</summary>
    private void AddBoundaryCells(PolygonSet[] layers, List<Point2[]>[]? raw, DilationKernel kernel, HashSet<VoxelCell> cells)
    {
        bool Emplace(VoxelCell p)
        {
            if (p.Z >= 0)
            {
                cells.Add(p);
            }

            return true;
        }

        for (int l = 0; l < layers.Length; l++)
        {
            _geo.Cancellation.ThrowIfCancellationRequested();
            List<Point2[]> rings = raw?[l] ?? InfillGeometry.Rings(layers[l]);
            _grid.WalkDilatedRings(rings, l, kernel, Emplace);
            PolygonSet skin = layers[l];
            if (l > 0)
            {
                skin = Xor(skin, layers[l - 1]);
            }

            // 去掉多余的小块（原版 opening_ex(skin, cell_size.x / 2.f)）。
            skin = Opening(skin, _s.CellXy / 2);
            for (int q = 0; q < skin.Count; q++)
            {
                _grid.WalkDilatedArea(_geo, InfillGeometry.Island(skin, q), l, kernel, Emplace);
            }
        }
    }

    /// <summary>细条处理（只在 a &gt; 0 时）〔照 handleThinAreas〕。</summary>
    private void HandleThinAreas(PolygonSet[] a, PolygonSet[] b, HashSet<VoxelCell> cells)
    {
        int layers = a.Length;
        long detect = (_s.BeamNm * _s.Avoidance) + RoundingErrorsNm;
        long expand = (_s.BeamNm * (_s.Avoidance - 1)) + RoundingErrorsNm;
        long closeGaps = _minLineNm / 4;

        // 近交错区：覆盖本层的格方块（转后坐标）之并，闭运算 5、外扩 detect，再转 +θ（原版即如此，方块本已在转后坐标中）。
        var near = new List<Point2[]>[layers];
        for (int l = 0; l < layers; l++)
        {
            near[l] = [];
        }

        foreach (VoxelCell cell in cells)
        {
            long bottom = _grid.LowerZ(cell.Z);
            for (long l = bottom; l < bottom + _s.CellZ && l < layers; l++)
            {
                if (l >= 0)
                {
                    near[l].Add(_grid.Square(cell));
                }
            }
        }

        var nearSets = new PolygonSet[layers];
        for (int l = 0; l < layers; l++)
        {
            _geo.Cancellation.ThrowIfCancellationRequested();
            PolygonSet closed = near[l].Count == 0 ? PolygonSet.Empty : _geo.OffsetMiter(_geo.OffsetRingsMiter(near[l], RoundingErrorsNm), -RoundingErrorsNm);
            nearSets[l] = Rotate(_geo.OffsetMiter(closed, detect), _s.Rotation);
        }

        for (int l = 0; l < layers; l++)
        {
            _geo.Cancellation.ThrowIfCancellationRequested();
            PolygonSet pa = a[l], pb = b[l];
            (PolygonSet borderA, PolygonSet borderB) = GrowBorderAreasPerpendicular(pa, pb, detect);
            PolygonSet largeA = Opening(pa, detect);
            PolygonSet largeB = Opening(pb, detect);
            PolygonSet thinA = _geo.OffsetMiter(_geo.Inter(_geo.Inter(_geo.Inter(largeB, _geo.OffsetMiter(_geo.Diff(pa, largeA), expand)), nearSets[l]), borderA), RoundingErrorsNm);
            PolygonSet thinB = _geo.OffsetMiter(_geo.Inter(_geo.Inter(_geo.Inter(largeA, _geo.OffsetMiter(_geo.Diff(pb, largeB), expand)), nearSets[l]), borderB), RoundingErrorsNm);
            a[l] = Closing(_geo.Diff(_geo.Union([pa, thinA]), thinB), closeGaps);
            b[l] = Closing(_geo.Diff(_geo.Union([pb, thinB]), thinA), closeGaps);
        }
    }

    /// <summary>两区域贴着对方的边界带，按 min_line 交替外扩、互减〔照 growBorderAreasPerpendicular〕。</summary>
    private (PolygonSet A, PolygonSet B) GrowBorderAreasPerpendicular(PolygonSet a, PolygonSet b, long detect)
    {
        long ml = _minLineNm;
        PolygonSet totalShrunk = _geo.OffsetMiter(_geo.Union([_geo.OffsetMiter(a, ml), _geo.OffsetMiter(b, ml)]), -2 * ml);
        PolygonSet fromA = _geo.Diff(a, totalShrunk);
        PolygonSet fromB = _geo.Diff(b, totalShrunk);
        long rounds = ml > 0 ? (detect / ml) + 2 : 2;
        for (long i = 0; i < rounds; i++)
        {
            PolygonSet ta = _geo.OffsetMiter(fromA, ml);
            PolygonSet tb = _geo.OffsetMiter(fromB, ml);
            fromA = _geo.Diff(ta, tb);
            fromB = _geo.Diff(tb, ta);
        }

        return (fromA, fromB);
    }

    /// <summary>生成梁并改写截面〔照 generateMicrostructure、applyMicrostructureToOutlines〕：每格 A 取 [0, b)、B 取 [b, 2b)，梁层号 l / n 为奇数时 x、y 对调；新截面 =
    /// (本方 − 对方梁) ∪ (本方梁 ∩ 并集)。</summary>
    private void ApplyMicrostructure(PolygonSet[] a, PolygonSet[] b, HashSet<VoxelCell> cells, PolygonSet[] unioned)
    {
        int layers = a.Length;
        long beam = _s.BeamNm;
        long cell = _s.CellXy;
        long middle = cell * beam / (beam + beam);
        int n = _s.BeamLayers;
        int beamLayers = (layers + n - 1) / n;
        var rings = new List<Point2[]>[2, beamLayers];
        for (int m = 0; m < 2; m++)
        {
            for (int k = 0; k < beamLayers; k++)
            {
                rings[m, k] = [];
            }
        }

        foreach (VoxelCell c in cells)
        {
            long x0 = _grid.LowerX(c.X), y0 = _grid.LowerY(c.Y), z0 = _grid.LowerZ(c.Z);
            for (int m = 0; m < 2; m++)
            {
                long offset = m == 1 ? middle : 0;
                long width = m == 1 ? cell - middle : middle;
                for (long l = z0; l < z0 + _s.CellZ && l < layers; l += n)
                {
                    if (l < 0)
                    {
                        continue;
                    }

                    long k = l / n;
                    Point2[] rect =
                    [
                        new(offset, 0), new(offset + width, 0), new(offset + width, cell), new(offset, cell),
                    ];
                    var placed = new Point2[4];
                    for (int v = 0; v < 4; v++)
                    {
                        Point2 p = (k % 2) == 1 ? new Point2(rect[v].Y, rect[v].X) : rect[v];
                        placed[v] = new Point2(p.X + x0, p.Y + y0);
                    }

                    rings[m, k].Add(placed);
                }
            }
        }

        var structure = new PolygonSet[2, beamLayers];
        for (int m = 0; m < 2; m++)
        {
            for (int k = 0; k < beamLayers; k++)
            {
                _geo.Cancellation.ThrowIfCancellationRequested();
                PolygonSet merged = rings[m, k].Count == 0 ? PolygonSet.Empty : _geo.UnionRings(rings[m, k]);
                structure[m, k] = Rotate(merged, -_s.Rotation);
            }
        }

        for (int m = 0; m < 2; m++)
        {
            PolygonSet[] region = m == 0 ? a : b;
            for (int l = 0; l < layers; l++)
            {
                _geo.Cancellation.ThrowIfCancellationRequested();
                PolygonSet outlines = Rotate(unioned[l], -_s.Rotation);
                PolygonSet here = _geo.Inter(structure[m, l / n], outlines);
                PolygonSet other = structure[1 - m, l / n];
                region[l] = _geo.Union([_geo.Diff(region[l], other), here]);
            }
        }
    }

    private PolygonSet Opening(PolygonSet s, long delta) => _geo.OffsetMiter(_geo.OffsetMiter(s, -delta), delta);

    private PolygonSet Closing(PolygonSet s, long delta) => delta <= 0 ? s : _geo.OffsetMiter(_geo.OffsetMiter(s, delta), -delta);

    private PolygonSet Xor(PolygonSet x, PolygonSet y) => _geo.Union([_geo.Diff(x, y), _geo.Diff(y, x)]);

    /// <summary>原版 expolygons_rotate：逐点 round(c·x − s·y)、round(c·y + s·x)，绕原点；转后按非零规则重整。</summary>
    private PolygonSet Rotate(PolygonSet s, float angle)
    {
        List<Point2[]> rings = RotatedRings(s, angle);
        return rings.Count == 0 ? PolygonSet.Empty : _geo.UnionRings(rings);
    }

    private static List<Point2[]> RotatedRings(PolygonSet s, float angle)
    {
        var rings = new List<Point2[]>();
        for (int q = 0; q < s.Count; q++)
        {
            rings.AddRange(LixFillFrame.RotatedRings(s[q], angle, default));
        }

        return rings;
    }
}
