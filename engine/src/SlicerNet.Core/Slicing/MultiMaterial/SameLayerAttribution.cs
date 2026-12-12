using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing.MultiMaterial;

/// <summary>
/// 同一高度上不同打印区域零件重叠的归属，照原版逐行移植〔Lix PrintObjectSlice.cpp slices_to_regions 第二遍〕：
/// 按原版体积区域项的次序（<see cref="IRegionCombos.VolumeRegions"/>；无组合表时即 π 中的可打印零件与负体积）逐项处理。各项初始截面为该项体积在本层的切片：
/// 可打印零件为未减负体积的原始截面，修饰体只有该修饰体的项有截面，负体积为自身截面。
/// 修饰体项：从父项中切出与修饰体截面的交给本项（派生区域），父项减去修饰体截面。
/// 可打印零件与负体积项：处理前按各项<b>当前</b>截面重算各区域的面积和（双精度 <c>area()</c> 逐项累加，未处理的项取初始截面），再对每个排在它之前、当前截面非空、不是负体积、包围盒相交的项：
/// 本项是负体积：从前项中减去（负体积排在两个重叠零件之后时，两者比较所用的面积和含尚未减去的负体积部分）；
/// 打印区域不同：面积比 <c>max / min &lt; 1.5</c>（双精度除法）时区域号小的一方胜，否则面积小的一方胜（相等时本项胜），胜者从负者中减去；
/// 同一打印区域：本项从前项中减去，但两者最后并入同一区域组、并集不变，所以只更新面积和所用的截面（<c>tracked</c>），不改输出的零件截面，避免同色多零件件的逐字节变化。
/// 输出截面（<c>current</c>）与输入同为已减负体积的截面；负体积只作用于 <c>tracked</c>；修饰体项把输出截面同样切开，结果按根零件求并。
/// 区域间减除用带余量的 <see cref="TrackedRegion.SubtractWithMargin"/>（原版为 diff_ex），
/// 只在两截面内部相交（<see cref="Predicates.InteriorsIntersect"/>）时施加。各单元对同一输入用同一函数求出同一结果。
/// </summary>
internal static class SameLayerAttribution
{
    /// <summary>本层的全部体积截面（原版 slices_to_regions 的 volume_slices）：可打印零件的原始截面（未减负体积）、负体积与修饰体截面；同一零件只取第一份。
    /// <see cref="Entries"/> 为组合物体的体积区域项。</summary>
    internal sealed class LayerVolumes
    {
        private readonly Dictionary<PartIndex, PolygonSet> _raw = [];
        private readonly List<(PartIndex Part, PolygonSet Section)> _negatives = [];
        private readonly Dictionary<PartIndex, PolygonSet> _modifiers = [];

        /// <summary>组合物体在本层所在高度范围段的体积区域项；null 时按 π 中的可打印零件与负体积。</summary>
        internal IReadOnlyList<VolumeRegionEntry>? Entries { get; set; }

        internal void Add(ReadOnlySpan<PartSection> sections)
        {
            foreach (PartSection s in sections)
            {
                switch (s.Role)
                {
                    case PartRole.Printable:
                        _raw.TryAdd(s.Part, s.Section);
                        break;
                    case PartRole.Negative:
                        if (!_negatives.Exists(x => x.Part == s.Part))
                        {
                            _negatives.Add((s.Part, s.Section));
                        }

                        break;
                    case PartRole.Modifier:
                        _modifiers.TryAdd(s.Part, s.Section);
                        HasModifiers |= s.Section.Count > 0;
                        break;
                }
            }
        }

        internal void Add(SliceRawResult unit) => Add(unit.Parts);

        internal bool HasNegatives => _negatives.Exists(x => x.Section.Count > 0);

        internal bool HasModifiers { get; private set; }

        internal PolygonSet? RawOf(PartIndex part) => _raw.TryGetValue(part, out PolygonSet? r) ? r : null;

        internal PolygonSet ModifierOf(PartIndex part) => _modifiers.TryGetValue(part, out PolygonSet? m) ? m : PolygonSet.Empty;

        internal PolygonSet NegativeOf(PartIndex part)
        {
            foreach ((PartIndex p, PolygonSet section) in _negatives)
            {
                if (p == part)
                {
                    return section;
                }
            }

            return PolygonSet.Empty;
        }

        internal IEnumerable<PartIndex> Negatives => _negatives.Select(x => x.Part);
    }

    /// <summary>一个体积区域项：类别、体积、根零件在输入中的下标（不在输入中为 −1）、父项下标、打印区域号（负体积 −1）。</summary>
    private readonly record struct Item(PartRole Role, PartIndex Volume, int Root, int Parent, int Region);

    /// <summary>
    /// <paramref name="parts"/> 按零件序升序（π）；<paramref name="fixedParts"/> 非空时，标为 true 的项是已定形的粗层截面：参与面积和与胜负，
    /// 但从不被减，与它内部相交的其他零件总是减去它（保证与粗层实际打印的公共形状不重叠）。返回各零件施加后的截面（与输入同序）以及是否发生过区域间减除。
    /// <paramref name="regionOf"/> 非空时给出本层各零件的打印区域号（组合物体按零件自身的区域配置编号，<see cref="ComboRegionIds"/>），
    /// 否则取 <paramref name="ownership"/> 的按耗材编号。
    /// <paramref name="volumes"/> 非空时给出本层的负体积、修饰体与零件原始截面（照原版逐项处理，本类摘要）；为空时只按输入的零件截面（没有负体积与修饰体时结果相同）。
    /// </summary>
    internal static (TrackedRegion[] Sections, bool Applied) Apply(IReadOnlyList<(int Group, PartIndex Part, TrackedRegion Section)> parts, OwnershipTable ownership, ObjectIndex obj, InstanceIndex instance, in RegionOptions options,
        IReadOnlyList<bool>? fixedParts = null, Func<PartIndex, int>? regionOf = null, LayerVolumes? volumes = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(ownership);
        int n = parts.Count;
        var partRegion = new int[n];
        for (int k = 0; k < n; k++)
        {
            partRegion[k] = regionOf is null ? ownership.RegionOf(obj, instance, parts[k].Part) : regionOf(parts[k].Part);
            if (partRegion[k] < 0)
            {
                throw new InvalidOperationException("internal error: part " + parts[k].Part.Value.ToString(CultureInfo.InvariantCulture) + " has no print region (S-MT-002 3.6)");
            }
        }

        RegionOptions opts = options; // 局部函数不能捕获 in 参数
        List<Item> items = Items(parts, partRegion, volumes, regionOf is not null);
        int m = items.Count;
        bool useRaw = volumes is not null && volumes.HasNegatives;
        var empty = new TrackedRegion(PolygonSet.Empty, 0, RegionLineage.None);
        var current = new TrackedRegion[m];
        var tracked = new TrackedRegion[m]; // 原版 temp_slices 的状态（含同区域减除与负体积），只用于面积和与非空判定
        var partItem = new int[n];
        for (int e = 0; e < m; e++)
        {
            Item it = items[e];
            current[e] = empty;
            tracked[e] = empty;
            if (it.Role == PartRole.Printable)
            {
                if (it.Root < 0)
                {
                    continue;
                }

                partItem[it.Root] = e;
                current[e] = parts[it.Root].Section;
                tracked[e] = useRaw && !(fixedParts is not null && fixedParts[it.Root]) && volumes!.RawOf(parts[it.Root].Part) is { } raw
                    ? new TrackedRegion(raw, CrossGroupYield.SectionOpCount, RegionLineage.None) : current[e];
            }
            else if (it.Role == PartRole.Modifier)
            {
                // 同一修饰体只有第一项带截面，后续项在前一项处理后接用（450–453）。
                if (e == 0 || items[e - 1].Role != PartRole.Modifier || items[e - 1].Volume != it.Volume)
                {
                    current[e] = TrackedRegion.FromP3(volumes!.ModifierOf(it.Volume), CrossGroupYield.SectionOpCount);
                    tracked[e] = current[e];
                }
            }
            else
            {
                tracked[e] = new TrackedRegion(volumes!.NegativeOf(it.Volume), 0, RegionLineage.None);
            }
        }

        // 修饰体切开之后各根零件的输出：切开之前的截面（snapshot），之后再被减过（dirty）即按项求并。
        TrackedRegion?[]? snapshot = null;
        bool[]? dirty = null;
        bool applied = false;
        var area = new Dictionary<int, double>();
        for (int q = 0; q < m; q++)
        {
            if (tracked[q].Region.Count == 0)
            {
                continue;
            }

            Item iq = items[q];
            if (iq.Role == PartRole.Modifier)
            {
                CutForModifier(q);
                continue;
            }

            // 459–465：各区域的面积和，按当前状态逐项重算（双精度 area() 累加）。
            area.Clear();
            for (int k = 0; k < m; k++)
            {
                if (items[k].Region >= 0 && tracked[k].Region.Count > 0)
                {
                    area[items[k].Region] = (area.TryGetValue(items[k].Region, out double a) ? a : 0.0) + Area(tracked[k].Region);
                }
            }

            for (int p = 0; p < q; p++)
            {
                Item ip = items[p];
                if (ip.Role == PartRole.Negative)
                {
                    continue; // 468：负体积不被减
                }

                // 非空判定按原版状态（tracked）；输出截面（current）可能仍保留同区域已让给后者的部分，所以输出侧另按 current 判定，
                // 保证区域间减除也作用到这部分（否则同色重复零件里会留下他色零件的重叠）。
                bool trackedLive = tracked[p].Region.Count > 0 && tracked[q].Region.Count > 0;
                bool currentLive = iq.Role == PartRole.Printable && current[p].Region.Count > 0 && current[q].Region.Count > 0;
                if (!trackedLive && !currentLive)
                {
                    continue;
                }

                if (ip.Role == PartRole.Printable && iq.Role == PartRole.Printable && !ownership.BoxesIntersect(obj, instance, parts[ip.Root].Part, parts[iq.Root].Part))
                {
                    // 原版包围盒不相交即跳过（overlap_in_xy）。截面经切片及后续区域运算取整后可越出网格包围盒几 nm，所以只差 1 nm 的两包围盒之间
                    // 截面仍可有 nm 级重叠（点接触的零件）；照原版不减，只把超过容差 d 的重叠当作内部错误。
                    if (currentLive && Predicates.InteriorsIntersect(current[p].Region, current[q].Region)
                        && RegionChecks.OverlapsBeyondTolerance(current[p].Region, current[q].Region, MultiMaterialRules.RegionOverlapTolerance))
                    {
                        throw new InvalidOperationException("internal error: parts " + parts[ip.Root].Part.Value.ToString(CultureInfo.InvariantCulture) + " and "
                            + parts[iq.Root].Part.Value.ToString(CultureInfo.InvariantCulture) + " overlap but their bounding boxes do not (S-MT-002 3.6)");
                    }

                    continue;
                }

                if (iq.Role == PartRole.Negative)
                {
                    // 471–473：负体积从前项中减去（输出截面已减过，只更新 tracked）。
                    if (trackedLive && Predicates.InteriorsIntersect(tracked[p].Region, tracked[q].Region))
                    {
                        tracked[p] = TrackedRegion.Subtract(tracked[p], tracked[q], options);
                    }

                    continue;
                }

                bool fixedP = IsFixed(p), fixedQ = IsFixed(q);
                if (ip.Region == iq.Region)
                {
                    // 491–494：同一打印区域，后面的减去前面的（只更新 tracked）。
                    if (trackedLive && !fixedP && Predicates.InteriorsIntersect(tracked[p].Region, tracked[q].Region))
                    {
                        tracked[p] = TrackedRegion.Subtract(tracked[p], tracked[q], options);
                    }

                    continue;
                }

                // 区域不同，按本层面积和判胜负，与原版同一比较（双精度除法，max / min < 1.5）。
                double aq = area.TryGetValue(iq.Region, out double x) ? x : 0.0;
                double ap = area.TryGetValue(ip.Region, out double y) ? y : 0.0;
                // 开关关（2.4.2 缺省、OrcaSlicer 2.5.2）：排在后面的本项胜（"last listed wins"，2.4.2 PrintObjectSlice.cpp 474–477）。
                bool qWins = !ownership.AreaCarving || (Max(aq, ap) / Min(aq, ap) < 1.5 ? iq.Region <= ip.Region : aq <= ap);
                if (fixedP || fixedQ)
                {
                    qWins = fixedQ; // 第 3a 步：粗层公共形状不被减（两者都定形时互不相交，不施加）
                    if (fixedP && fixedQ)
                    {
                        continue;
                    }
                }

                bool sameObject = ReferenceEquals(tracked[p].Region, current[p].Region) && ReferenceEquals(tracked[q].Region, current[q].Region);
                if (currentLive && Predicates.InteriorsIntersect(current[p].Region, current[q].Region))
                {
                    if (qWins)
                    {
                        Carve(p, TrackedRegion.SubtractWithMargin(current[p], current[q], options, out _));
                    }
                    else
                    {
                        Carve(q, TrackedRegion.SubtractWithMargin(current[q], current[p], options, out _));
                    }

                    applied = true;
                }

                if (sameObject)
                {
                    tracked[p] = current[p];
                    tracked[q] = current[q];
                }
                else if (trackedLive && Predicates.InteriorsIntersect(tracked[p].Region, tracked[q].Region))
                {
                    if (qWins)
                    {
                        tracked[p] = TrackedRegion.SubtractWithMargin(tracked[p], tracked[q], options, out _);
                    }
                    else
                    {
                        tracked[q] = TrackedRegion.SubtractWithMargin(tracked[q], tracked[p], options, out _);
                    }
                }
            }
        }

        var result = new TrackedRegion[n];
        for (int k = 0; k < n; k++)
        {
            if (snapshot?[k] is not { } snap)
            {
                result[k] = current[partItem[k]];
                continue;
            }

            if (!dirty![k])
            {
                result[k] = snap;
                continue;
            }

            var pieces = new List<TrackedRegion>();
            for (int e = 0; e < m; e++)
            {
                if (items[e].Root == k && items[e].Role != PartRole.Negative && current[e].Region.Count > 0)
                {
                    pieces.Add(current[e]);
                }
            }

            result[k] = pieces.Count == 0 ? new TrackedRegion(PolygonSet.Empty, snap.OpCount + 1, snap.Lineage | RegionLineage.Boolean)
                : pieces.Count == 1 ? pieces[0] : TrackedRegion.Union([.. pieces], options);
        }

        return (result, applied);

        bool IsFixed(int e) => fixedParts is not null && items[e].Root >= 0 && fixedParts[items[e].Root];

        void Carve(int e, TrackedRegion value)
        {
            current[e] = value;
            if (snapshot is not null && items[e].Root >= 0 && snapshot[items[e].Root] is not null)
            {
                dirty![items[e].Root] = true;
            }
        }

        // 445–454：修饰体项从父项切出与修饰体截面的交，父项减去修饰体截面；同一修饰体的下一项接用修饰体截面。
        void CutForModifier(int q)
        {
            int par = items[q].Parent;
            TrackedRegion source = tracked[q], sourceOut = current[q];
            bool sync = ReferenceEquals(tracked[par].Region, current[par].Region);
            if (tracked[par].Region.Count == 0 || !Predicates.InteriorsIntersect(tracked[par].Region, source.Region))
            {
                tracked[q] = empty;
            }
            else
            {
                tracked[q] = TrackedRegion.Intersect(tracked[par], source, opts);
                tracked[par] = TrackedRegion.Subtract(tracked[par], source, opts);
            }

            if (sync)
            {
                if (tracked[q].Region.Count > 0)
                {
                    Split(q, par, tracked[q], tracked[par]);
                }
                else
                {
                    current[q] = empty;
                }
            }
            else if (current[par].Region.Count == 0 || !Predicates.InteriorsIntersect(current[par].Region, sourceOut.Region))
            {
                current[q] = empty;
            }
            else
            {
                Split(q, par, TrackedRegion.Intersect(current[par], sourceOut, opts), TrackedRegion.Subtract(current[par], sourceOut, opts));
            }

            if (q + 1 < m && items[q + 1].Role == PartRole.Modifier && items[q + 1].Volume == items[q].Volume)
            {
                tracked[q + 1] = source;
                current[q + 1] = sourceOut;
            }
        }

        void Split(int q, int par, TrackedRegion inside, TrackedRegion outside)
        {
            int root = items[q].Root;
            if (root >= 0)
            {
                snapshot ??= new TrackedRegion?[n];
                dirty ??= new bool[n];
                snapshot[root] ??= current[partItem[root]]; // 第一次切开之前该零件只有零件项一项
            }

            current[q] = inside;
            current[par] = outside;
        }
    }

    /// <summary>
    /// 体积区域项：组合物体（区域号按原版区域号，<paramref name="comboRegions"/>）有修饰体截面时取 <see cref="LayerVolumes.Entries"/>（原版 volume_regions 次序；
    /// 输入中的每个零件都须在其中，否则退回下一种）；否则为 π 中的可打印零件，有负体积截面时按零件序插入负体积项。
    /// </summary>
    private static List<Item> Items(IReadOnlyList<(int Group, PartIndex Part, TrackedRegion Section)> parts, int[] partRegion, LayerVolumes? volumes, bool comboRegions)
    {
        var index = new Dictionary<PartIndex, int>(parts.Count);
        for (int k = 0; k < parts.Count; k++)
        {
            index[parts[k].Part] = k;
        }

        if (comboRegions && volumes?.Entries is { } entries && volumes.HasModifiers)
        {
            var items = new List<Item>(entries.Count);
            int found = 0;
            foreach (VolumeRegionEntry e in entries)
            {
                int root = index.TryGetValue(e.Part, out int k) && e.Role != PartRole.Negative ? k : -1;
                found += e.Role == PartRole.Printable && root >= 0 ? 1 : 0;
                items.Add(new Item(e.Role, e.Volume, root, e.Parent, e.Role == PartRole.Printable && root >= 0 ? partRegion[root] : e.Region));
            }

            if (found == parts.Count)
            {
                return items;
            }
        }

        var list = new List<Item>(parts.Count);
        for (int k = 0; k < parts.Count; k++)
        {
            list.Add(new Item(PartRole.Printable, parts[k].Part, k, -1, partRegion[k]));
        }

        if (volumes is not null && volumes.HasNegatives)
        {
            foreach (PartIndex neg in volumes.Negatives)
            {
                int at = 0;
                while (at < list.Count && list[at].Volume.CompareTo(neg) < 0)
                {
                    at++;
                }

                list.Insert(at, new Item(PartRole.Negative, neg, -1, -1, -1));
            }
        }

        return list;
    }

    /// <summary>原版 <c>area(const ExPolygons&amp;)</c>〔Lix ExPolygon.hpp / Polygon.cpp〕：逐个带孔多边形累加（外轮廓面积减孔），双精度。</summary>
    private static double Area(PolygonSet set)
    {
        double s = 0.0;
        for (int i = 0; i < set.Count; i++)
        {
            Polygon poly = set[i];
            double a = RingArea(poly.Outer);
            for (int h = 0; h < poly.HoleCount; h++)
            {
                a -= -RingArea(poly.Hole(h)); // 孔为顺时针，面积为负
            }

            s += a;
        }

        return s;
    }

    /// <summary>原版 <c>Polygon::area(const Points&amp;)</c>：p1 取最后一点，逐点累加 cross2(p1, p2)（双精度），乘 0.5。</summary>
    private static double RingArea(ReadOnlySpan<Point2> points)
    {
        double a = 0.0;
        if (points.Length >= 3)
        {
            double p1x = points[^1].X, p1y = points[^1].Y;
            foreach (Point2 p in points)
            {
                double p2x = p.X, p2y = p.Y;
                a += p1x * p2y - p1y * p2x;
                p1x = p2x;
                p1y = p2y;
            }
        }

        return 0.5 * a;
    }

    /// <summary>std::max：(a &lt; b) ? b : a。</summary>
    private static double Max(double a, double b) => a < b ? b : a;

    /// <summary>std::min：(b &lt; a) ? b : a。</summary>
    private static double Min(double a, double b) => b < a ? b : a;

    /// <summary>组合物体在切片高度 <paramref name="lookupZ"/>（物体坐标，相对 z_b）上的打印区域号，
    /// 照原版 PrintRegion 编号〔Lix PrintApply.cpp get_create_region〕：可打印零件的区域 = 它自身（不含修饰体）的解析结果（表项，区域耗材，用途耗材），
    /// 号 = 该区域在物体中的原版区域号（<see cref="IRegionCombos.RegionOrder"/>：修饰体派生的区域同样占号，各高度范围段共用一张区域表）；查不到时退回该结果在 π 中首次出现的名次。
    /// 同一耗材、配置不同的零件由此分属不同区域，按面积互判。<paramref name="present"/> 中任一零件查不到解析结果时返回 null（调用方按耗材编号）。</summary>
    internal static Func<PartIndex, int>? ComboRegionIds(IRegionCombos combos, OwnershipTable ownership, ObjectIndex obj, InstanceIndex instance, long lookupZ, IEnumerable<PartIndex> present)
    {
        ArgumentNullException.ThrowIfNull(combos);
        ArgumentNullException.ThrowIfNull(ownership);
        var keys = new List<(int Config, FilamentId Filament, RoleFilaments Roles)>();
        var ids = new Dictionary<PartIndex, int>();
        var ranks = new Dictionary<PartIndex, int>();
        bool ranked = true;
        foreach (PartIndex part in ownership.PartsOf(obj, instance))
        {
            if (combos.Resolve(obj, lookupZ, part, []) is not { } r)
            {
                continue;
            }

            (int, FilamentId, RoleFilaments) key = (r.Config.Index, r.Filament, r.Roles);
            int id = keys.IndexOf(key);
            if (id < 0)
            {
                id = keys.Count;
                keys.Add(key);
            }

            ids[part] = id;
            int rank = combos.RegionOrder(obj, r);
            ranked &= rank >= 0;
            ranks[part] = rank;
        }

        if (ranked)
        {
            ids = ranks;
        }

        foreach (PartIndex part in present)
        {
            if (!ids.ContainsKey(part))
            {
                return null;
            }
        }

        return part => ids.TryGetValue(part, out int id) ? id
            : throw new InvalidOperationException("internal error: part " + part.Value.ToString(CultureInfo.InvariantCulture) + " has no print region (S-MT-002 3.6)");
    }
}
