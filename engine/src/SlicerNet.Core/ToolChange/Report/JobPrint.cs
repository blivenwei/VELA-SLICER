using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange.Report;

/// <summary>作业报告读的切片数据：原版按 PrintObject → Layer → LayerRegion 读 Print〔Core
/// JobReport.cpp、HiddenPrime.cpp〕，本库按区域组单元保存，取每个物体参与切片的最小实例号的单元，按输出层 Z 归到物体的层。区域组的层只在它打印的层出现，层厚即组高，组内合并掉的细层不单独出现。</summary>
internal sealed class JobPrint
{
    private static RegionOptions Opts => default;

    private JobPrint(List<Obj> objects) => Objects = objects;

    /// <summary>一个物体（参与切片的第一个实例）的层。</summary>
    internal sealed class Obj(string name, int instances)
    {
        public string Name { get; } = name;

        /// <summary>参与切片的实例数（原版 <c>PrintObject::instances()</c> 只含可打印实例）。</summary>
        public int Instances { get; } = instances;

        /// <summary>物体各层的 Z（nm，升序，去重）。</summary>
        public List<long> Zs { get; } = [];

        /// <summary>层 Z → 该层的区域（按区域组号）。</summary>
        public Dictionary<long, List<Region>> ByZ { get; } = [];

        public List<Region> All { get; } = [];
    }

    /// <summary>一个区域单元：层顶 Z 与层厚（nm）、外墙与稀疏填充耗材、区域面（原版 <c>slices</c>）、稀疏填充面（原版 <c>stInternal</c>）与密度（%）。</summary>
    internal sealed record Region(RegionGroupId Group, long ZNm, long ThicknessNm, int OuterWall, int Infill, PolygonSet Slices, PolygonSet Sparse, double Density);

    public List<Obj> Objects { get; }

    /// <summary>
    /// 从 P4 区域、P6 填充与输出层表收集：单元的 Z 取其所在输出层的 Z；填充槽位缺失时稀疏面为空。
    /// </summary>
    internal static JobPrint Collect(UnitSlot<SliceUnitResult>[] regions, UnitSlot<InfillUnitResult>[]? infill, OutputLayerPlan layers, ObjectTable objects)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(objects);
        var zOf = new Dictionary<(int Group, int Layer), long>();
        for (int j = 0; j < layers.Count; j++)
        {
            OutputLayer l = layers[j];
            foreach (UnitRef u in l.Units)
            {
                zOf[(u.Group.Value, u.GroupLayer)] = l.ZNm;
            }
        }

        // 每个物体取参与切片的最小实例号作代表，实例数只计参与切片的（不可打印实例不出单元）。
        int n = objects.Objects.Length;
        var first = new int[n];
        var counts = new int[n];
        Array.Fill(first, int.MaxValue);
        var seen = new HashSet<(int Object, int Instance)>();
        foreach (UnitSlot<SliceUnitResult> slot in regions)
        {
            if (slot.Value is not { NotOutput: false } u)
            {
                continue;
            }

            foreach (LayerRegion lr in u.Regions)
            {
                RegionDescriptor d = lr.Descriptor;
                if (d.ObjectIndex.Value < n && seen.Add((d.ObjectIndex.Value, d.Instance.Value)))
                {
                    first[d.ObjectIndex.Value] = Math.Min(first[d.ObjectIndex.Value], d.Instance.Value);
                    counts[d.ObjectIndex.Value]++;
                }
            }
        }

        var list = new List<Obj>(n);
        for (int o = 0; o < n; o++)
        {
            list.Add(new Obj(objects.Objects[o].Name, counts[o]));
        }

        for (int i = 0; i < regions.Length; i++)
        {
            if (regions[i].Value is not { NotOutput: false } unit)
            {
                continue;
            }

            InfillUnitResult? fill = infill is not null && i < infill.Length ? infill[i].Value : null;
            ReadOnlySpan<LayerRegion> rs = unit.Regions;
            for (int r = 0; r < rs.Length; r++)
            {
                RegionDescriptor d = rs[r].Descriptor;
                if (d.ObjectIndex.Value >= list.Count || d.Instance.Value != first[d.ObjectIndex.Value] || !zOf.TryGetValue((d.Group.Value, d.Layer.Index), out long z))
                {
                    continue;
                }

                var sparse = new List<Point2[]>();
                if (fill is not null && r < fill.Regions.Length)
                {
                    foreach (FillArea a in fill.Regions[r].Areas)
                    {
                        if (a.Role == ExtrusionRole.SparseInfill)
                        {
                            AddRings(sparse, a.Area);
                        }
                    }
                }

                double density = fill is not null && r < fill.SparseDensities.Count ? fill.SparseDensities[r] : 0;
                PolygonSet sparseSet = sparse.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(sparse), FillRule.NonZero, Opts);
                var region = new Region(d.Group, z, d.Layer.ThicknessNm, d.FilamentOf(FilamentRole.OuterWall).Value, d.FilamentOf(FilamentRole.Sparse).Value, rs[r].Compensated, sparseSet, density);
                Obj obj = list[d.ObjectIndex.Value];
                obj.All.Add(region);
                if (!obj.ByZ.TryGetValue(z, out List<Region>? atZ))
                {
                    obj.ByZ[z] = atZ = [];
                    obj.Zs.Add(z);
                }

                atZ.Add(region);
            }
        }

        foreach (Obj o in list)
        {
            StableSort.Sort(o.Zs);
            foreach (long z in o.Zs)
            {
                List<Region> atZ = o.ByZ[z];
                StableSort.SortBy(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(atZ), x => x.Group.Value);
            }
        }

        return new JobPrint(list);
    }

    /// <summary>颜色区域〔Core JobReport.cpp color_regions〕：每个物体内，外墙耗材相同、层不断开的一段为一个区域；体积 = 区域面积 × 层厚，外露侧面积 = 区域轮廓落在物体轮廓（层面并集内缩 0.05 mm
    /// 之外）上的长度 × 层厚。</summary>
    internal List<ColorRegion> ColorRegions()
    {
        if (_colorRegionsReady)
        {
            _colorRegionsFailure?.Throw();
            return _colorRegions!;
        }

        return ComputeColorRegions();
    }

    private bool _colorRegionsReady;
    private List<ColorRegion>? _colorRegions;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _colorRegionsFailure;

    /// <summary>在收集切片数据的后台任务里先求颜色区域：只读本对象的切片数据，与装配并行；<see cref="ColorRegions"/> 取用这一份，求值失败时在原调用处照原样抛出。只在发布本对象之前调用。</summary>
    internal void PrepareColorRegions()
    {
        try
        {
            _colorRegions = ComputeColorRegions();
        }
#pragma warning disable CA1031 // 异常记下，在 ColorRegions 的原调用处重抛。
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _colorRegionsFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        }

        _colorRegionsReady = true;
    }

    private List<ColorRegion> ComputeColorRegions()
    {
        var out_ = new List<ColorRegion>();
        const long Inset = 50_000; // scaled(0.05)
        foreach (Obj obj in Objects)
        {
            var open = new Dictionary<int, (int Region, int Last)>(); // 耗材 → (区域, 末层下标)
            for (int idx = 0; idx < obj.Zs.Count; idx++)
            {
                long z = obj.Zs[idx];
                PolygonSet? inside = null;
                foreach (Region r in obj.ByZ[z])
                {
                    if (r.Slices.Count == 0)
                    {
                        continue;
                    }

                    inside ??= Inside(obj, z, Inset);
                    int lo = LowestCovered(obj.Zs, z - r.ThicknessNm);
                    double height = r.ThicknessNm / 1e6;
                    int tool = r.OuterWall;
                    if (open.TryGetValue(tool, out (int Region, int Last) run) && run.Last + 1 < lo)
                    {
                        open.Remove(tool); // 断开：同色的新区域
                    }

                    if (!open.TryGetValue(tool, out run))
                    {
                        run = (out_.Count, idx);
                        out_.Add(new ColorRegion(out_.Count + 1, tool, obj.Name, obj.Instances, (z / 1e6) - height, z / 1e6));
                    }

                    open[tool] = (run.Region, idx);
                    ColorRegion c = out_[run.Region];
                    c.ZMin = Math.Min(c.ZMin, (z / 1e6) - height);
                    c.ZMax = Math.Max(c.ZMax, z / 1e6);
                    c.VolumeMm3 += (double)Infill.Exact.Area2(r.Slices) / 2 / 1e12 * height;
                    double side = 0;
                    PolylineSet outer = RegionOps.ClipPolylines(PolylineInput.FromLines(ClosedLines(r.Slices)), RingInput.FromSet(inside), FillRule.NonZero, ClipKeep.Outside, Opts);
                    for (int p = 0; p < outer.Count; p++)
                    {
                        side += Length(outer[p]) / 1e6;
                    }

                    c.ExposedSideMm2 += side * height;
                }
            }
        }

        foreach (ColorRegion c in out_)
        {
            c.ZMin = JobReport.R3(c.ZMin);
            c.ZMax = JobReport.R3(c.ZMax);
            c.VolumeMm3 = JobReport.R3(c.VolumeMm3);
            c.ExposedSideMm2 = JobReport.R3(c.ExposedSideMm2);
        }

        return out_;
    }

    internal struct Pool
    {
        public double Eligible;
        public double All;
    }

    /// <summary>〔Core HiddenPrime.cpp layer_pool〕：Z = <paramref name="printZ"/> 的各物体层中，稀疏填充耗材的喷嘴直径与换入耗材相同的区域：稀疏面积 × 层厚 × 密度 ×
    /// 实例数；可用部分另与其后两层同一区域组的稀疏面求交。</summary>
    internal Pool LayerPool(double printZ, int to, IReadOnlyList<double> nozzles)
    {
        var pool = new Pool();
        double toNozzle = JobReportContext.GetAt(nozzles, Math.Max(to, 0), 0.4);
        foreach (Obj obj in Objects)
        {
            int n = obj.Zs.Count;
            for (int i = 0; i < n; i++)
            {
                if (Math.Abs((obj.Zs[i] / 1e6) - printZ) > 1e-4)
                {
                    continue;
                }

                foreach (Region r in obj.ByZ[obj.Zs[i]])
                {
                    if (Math.Abs(JobReportContext.GetAt(nozzles, Math.Max(r.Infill, 0), 0.4) - toNozzle) > 1e-6)
                    {
                        continue;
                    }

                    double density = r.Density / 100;
                    double scale = r.ThicknessNm / 1e6 * density * obj.Instances;
                    if (r.Sparse.Count == 0)
                    {
                        continue;
                    }

                    pool.All += AreaMm2(r.Sparse) * scale;
                    if (i + 2 < n)
                    {
                        PolygonSet above = Inter(SparseOf(obj, r.Group, obj.Zs[i + 1]), SparseOf(obj, r.Group, obj.Zs[i + 2]));
                        pool.Eligible += AreaMm2(Inter(r.Sparse, above)) * scale;
                    }
                }

                break;
            }
        }

        return pool;
    }

    private static PolygonSet SparseOf(Obj obj, RegionGroupId group, long z)
    {
        if (obj.ByZ.TryGetValue(z, out List<Region>? atZ))
        {
            foreach (Region r in atZ)
            {
                if (r.Group == group)
                {
                    return r.Sparse;
                }
            }
        }

        return PolygonSet.Empty;
    }

    private static PolygonSet Inter(PolygonSet a, PolygonSet b) =>
        a.Count == 0 || b.Count == 0 ? PolygonSet.Empty : RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, Opts);

    private static double AreaMm2(PolygonSet s) => Math.Abs((double)Infill.Exact.Area2(s)) / 2 / 1e12;

    /// <summary>该层的物体轮廓（原版 <c>lslices</c>）内缩 <paramref name="inset"/>：层区间 (Z − 层厚, Z] 含 <paramref name="z"/> 的全部区域面之并，斜接内缩（原版 offset 缺省）。</summary>
    private static PolygonSet Inside(Obj obj, long z, long inset)
    {
        var rings = new List<Point2[]>();
        foreach (Region r in obj.All)
        {
            if (r.ZNm - r.ThicknessNm < z && z <= r.ZNm)
            {
                AddRings(rings, r.Slices);
            }
        }

        if (rings.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet lslices = RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, Opts);
        return RegionOps.Offset(RingInput.FromSet(lslices), -inset, new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0 });
    }

    /// <summary>Z 大于 <paramref name="bottom"/> 的最低层下标。</summary>
    private static int LowestCovered(List<long> zs, long bottom)
    {
        int lo = 0, hi = zs.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (zs[mid] > bottom)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }

    private static void AddRings(List<Point2[]> rings, PolygonSet set)
    {
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            rings.Add(p.Outer.ToArray());
            for (int h = 0; h < p.HoleCount; h++)
            {
                rings.Add(p.Hole(h).ToArray());
            }
        }
    }

    /// <summary>每个环作闭合折线（首点补到末尾）〔libslic3r to_polylines 用于 diff_pl(Polygons, …)〕。</summary>
    private static List<Point2[]> ClosedLines(PolygonSet set)
    {
        var lines = new List<Point2[]>();
        void Add(ReadOnlySpan<Point2> ring)
        {
            if (ring.Length < 2)
            {
                return;
            }

            var l = new Point2[ring.Length + 1];
            ring.CopyTo(l);
            l[^1] = ring[0];
            lines.Add(l);
        }

        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            Add(p.Outer);
            for (int h = 0; h < p.HoleCount; h++)
            {
                Add(p.Hole(h));
            }
        }

        return lines;
    }

    private static double Length(ReadOnlySpan<Point2> line)
    {
        double sum = 0;
        for (int i = 1; i < line.Length; i++)
        {
            double dx = line[i].X - line[i - 1].X, dy = line[i].Y - line[i - 1].Y;
            sum += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return sum;
    }
}

internal sealed class ColorRegion(int regionId, int tool, string obj, int instances, double zMin, double zMax)
{
    public int RegionId { get; } = regionId;

    public int Tool { get; } = tool;

    public string Object { get; } = obj;

    public int Instances { get; } = instances;

    public double ZMin { get; set; } = zMin;

    public double ZMax { get; set; } = zMax;

    public double VolumeMm3 { get; set; }

    public double ExposedSideMm2 { get; set; }
}
