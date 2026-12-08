using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 同层各填充组的互裁〔Lix 3bd21e04 `Fill/Fill.cpp` group_fills〕：同层全部区域的各面按 SurfaceFillParams 分组并排序，再逐组处理：
/// 组内面多于一块或前面已有组时，第一组 = 外扩 10 nm 求并（union_safety_offset_ex），其余 = 本组 − (前面各组原面 ⊕ 10 nm)（diff_ex ApplySafetyOffset::Yes）；
/// 本组原面并入"前面各组"。效果：后一组沿与前一组的公共边让出 10 nm，宽不足 20 nm 的细条（如内部桥补带算出的 1 nm 斜边条）整条消失。
/// </summary>
internal static class FillMutualClip
{
    private const long SafetyNm = 10;

    /// <summary>外扩 10 nm（斜接限 3，尖角至多伸出 30 nm）后包围盒的保守外放量。</summary>
    private const long ClipBoxMarginNm = 1000;

    // Lix ExtrusionRole 枚举序（ExtrusionEntity.hpp）：erInternalInfill 4、erSolidInfill 5、erTopSolidInfill 6、erBottomSurface 7、erBridgeInfill 9、erInternalBridgeInfill 10。
    internal enum Kind
    {
        Sparse = 4,
        Combined = 40,
        Solid = 5,
        Top = 6,
        Bottom = 7,
        ExternalBridge = 9,
        InternalBridge = 10,
        ForeignBridge = 11,
        Piece = 12,
    }

    // FillOrder：原版 SurfaceFillParams::fill_order（比较次序在最后〔OrcaSlicer 2.5.2 `Fill/Fill.cpp`〕）。
    // SmoothFactor：原版 SurfaceFillParams::smooth_factor（只稀疏且图案可圆角时非 0，比较次序在用途之后〔Lix 3bd21e04 `Fill/Fill.cpp`〕）。
    private readonly record struct Key(double BridgeDeg, int Extruder, int Pattern, long SpacingNm, double AngleDeg, double Density, long HeightNm, int Role, double SmoothFactor = 0, int FillOrder = 0, bool Fixed = false) : IComparable<Key>
    {
        public int CompareTo(Key o)
        {
            int c = o.BridgeDeg.CompareTo(BridgeDeg); // 桥角降序
            int[] rest =
            [
                Extruder.CompareTo(o.Extruder), Pattern.CompareTo(o.Pattern), SpacingNm.CompareTo(o.SpacingNm), AngleDeg.CompareTo(o.AngleDeg), Fixed.CompareTo(o.Fixed),
                Density.CompareTo(o.Density), HeightNm.CompareTo(o.HeightNm), Role.CompareTo(o.Role), SmoothFactor.CompareTo(o.SmoothFactor), FillOrder.CompareTo(o.FillOrder),
            ];
            foreach (int x in rest)
            {
                if (c != 0)
                {
                    break;
                }

                c = x;
            }

            return c;
        }
    }

    /// <summary>
    /// 原版 group_fills 的角度与 fixed_angle〔OrcaSlicer 2.5.2 `Fill/Fill.cpp`〕：稀疏取稀疏模板角；顶面 top_layer_direction ≥ 0 时取该角，
    /// 底面与外部桥 bottom_layer_direction ≥ 0 时同理（均固定）；其余取本层实心模板角。
    /// </summary>
    internal static (double Deg, bool Fixed) Eff(in InfillParameters p, Kind kind) => kind switch
    {
        Kind.Sparse or Kind.Combined => (p.SparseAngleDeg, p.SparseFixedAngle),
        Kind.Top when p.TopLayerDirectionDeg >= 0 => (p.TopDirectionDeg, true),
        Kind.Bottom or Kind.ExternalBridge when p.BottomLayerDirectionDeg >= 0 => (p.BottomDirectionDeg, true),
        _ => (p.SolidAngleDeg, p.SolidFixedAngle),
    };

    private sealed class Entry(int region, Kind kind, int index, Key key, PolygonSet area)
    {
        public int Region { get; } = region;

        public Kind Kind { get; } = kind;

        public int Index { get; } = index;

        public Key Key { get; } = key;

        public PolygonSet Area { get; set; } = area;

        public bool Changed { get; set; }
    }

    /// <summary>
    /// 对 <paramref name="roles"/> 中非 null 的各区域（同层同实例）做互裁，原地替换。<paramref name="parameters"/>、<paramref name="descriptors"/> 与之同下标。
    /// </summary>
    internal static void Apply(InfillGeometry geo, RolePartition?[] roles, IReadOnlyList<InfillParameters> parameters, IReadOnlyList<RegionDescriptor> descriptors, IReadOnlyList<PolygonSet> fillAreas)
    {
        var entries = new List<Entry>();
        for (int r = 0; r < roles.Length; r++)
        {
            if (roles[r] is not { } rp)
            {
                continue;
            }

            InfillParameters p = parameters[r];
            RegionDescriptor d = descriptors[r];
            PolygonSet fill = fillAreas[r];

            // 本引擎的角色面是区域口径（含墙带），先裁到区域填充区再排序互裁（原版的面都在 fill_surfaces 之内；生成器同样按岛填充区求交）。跨区域内部桥不按本区域裁。
            PolygonSet InFill(PolygonSet a) => a.Count == 0 ? a : geo.InterRecorded(a, fill); // 出线时同一对实例的交直接取回
            int Fil(FilamentRole fr) => d.FilamentOf(fr).Value;
            long solidS = InfillSpacing.LineSpacingNm(p.SolidWidthNm, p.LayerHeightNm);
            long bridgeS = InfillSpacing.LineSpacingNm(p.BridgeWidthNm > 0 ? p.BridgeWidthNm : p.SolidWidthNm, p.LayerHeightNm);
            int bridgePattern = p.Top is InfillPattern.Monotonic or InfillPattern.MonotonicLine ? 0 : 2;
            for (int i = 0; i < rp.ExternalBridges.Count; i++)
            {
                ExternalBridge.Surface s = rp.ExternalBridges[i];
                entries.Add(new Entry(r, Kind.ExternalBridge, i, new Key(Deg(s.AngleDeg), Fil(FilamentRole.Bottom), bridgePattern, bridgeS, Eff(p, Kind.ExternalBridge).Deg, 100, p.LayerHeightNm, (int)Kind.ExternalBridge, Fixed: Eff(p, Kind.ExternalBridge).Fixed), InFill(s.Area)));
            }

            for (int i = 0; i < rp.InternalBridges.Count; i++)
            {
                ExternalBridge.Surface s = rp.InternalBridges[i];
                entries.Add(new Entry(r, Kind.InternalBridge, i, new Key(Deg(s.AngleDeg), Fil(FilamentRole.Solid), bridgePattern, bridgeS, Eff(p, Kind.InternalBridge).Deg, 100, p.LayerHeightNm, (int)Kind.InternalBridge, Fixed: Eff(p, Kind.InternalBridge).Fixed), InFill(s.Area)));
            }

            for (int i = 0; i < rp.ForeignInternalBridges.Count; i++)
            {
                ForeignBridge s = rp.ForeignInternalBridges[i];
                entries.Add(new Entry(r, Kind.ForeignBridge, i, new Key(Deg(s.AngleDeg), Fil(FilamentRole.Solid), bridgePattern, bridgeS, Eff(p, Kind.InternalBridge).Deg, 100, p.LayerHeightNm, (int)Kind.InternalBridge, Fixed: Eff(p, Kind.InternalBridge).Fixed), s.Area));
            }

            long topS = InfillSpacing.LineSpacingNm(p.TopWidthNm > 0 ? p.TopWidthNm : p.SolidWidthNm, p.LayerHeightNm);
            long botS = InfillSpacing.LineSpacingNm(p.BottomWidthNm > 0 ? p.BottomWidthNm : p.SolidWidthNm, p.LayerHeightNm);
            long sparseS = p.SparseFlowSpacingNm > 0 ? p.SparseFlowSpacingNm : InfillSpacing.LineSpacingNm(p.SparseWidthNm, p.LayerHeightNm);
            if (p.TopDensityPercent > 0)
            {
                entries.Add(new Entry(r, Kind.Top, 0, new Key(-1, Fil(FilamentRole.Top), LixPattern(p.Top), topS, Eff(p, Kind.Top).Deg, p.TopDensityPercent, p.LayerHeightNm, (int)Kind.Top, 0, (int)p.FillOrderOf(ExtrusionRole.TopSurface, p.Top), Eff(p, Kind.Top).Fixed), rp.TopClosed ? rp.Top : InFill(rp.Top)));
            }

            entries.Add(new Entry(r, Kind.Bottom, 0, new Key(-1, Fil(FilamentRole.Bottom), LixPattern(p.Bottom), botS, Eff(p, Kind.Bottom).Deg, p.BottomDensityPercent, p.LayerHeightNm, (int)Kind.Bottom, 0, (int)p.FillOrderOf(ExtrusionRole.BottomSurface, p.Bottom), Eff(p, Kind.Bottom).Fixed), rp.BottomClosed ? rp.Bottom : InFill(rp.Bottom)));
            entries.Add(new Entry(r, Kind.Solid, 0, new Key(-1, Fil(FilamentRole.Solid), LixPattern(p.Solid), solidS, Eff(p, Kind.Solid).Deg, 100, p.LayerHeightNm, (int)Kind.Solid, Fixed: Eff(p, Kind.Solid).Fixed), InFill(rp.Solid)));
            if (p.DensityPercent > 0)
            {
                entries.Add(new Entry(r, Kind.Sparse, 0, new Key(-1, Fil(FilamentRole.Sparse), LixPattern(p.Sparse), sparseS, Eff(p, Kind.Sparse).Deg, p.DensityPercent, p.LayerHeightNm, (int)Kind.Sparse, p.SmoothFactor, Fixed: Eff(p, Kind.Sparse).Fixed), InFill(rp.Sparse)));
                if (rp.Combined.Count > 0)
                {
                    entries.Add(new Entry(r, Kind.Combined, 0, new Key(-1, Fil(FilamentRole.Sparse), LixPattern(p.Sparse), sparseS, Eff(p, Kind.Sparse).Deg, p.DensityPercent, rp.CombinedHeightNm, (int)Kind.Sparse, p.SmoothFactor, Fixed: Eff(p, Kind.Sparse).Fixed), InFill(rp.Combined)));
                }
            }

            // 按用途合并的厚面：按自身厚度另成一组（原版 SurfaceFillParams 含流量高度；实心类线距随厚度）。
            for (int i = 0; i < rp.Pieces.Count; i++)
            {
                CombinedPiece c = rp.Pieces[i];
                Key key = c.Role switch
                {
                    ExtrusionRole.TopSurface => new Key(-1, Fil(FilamentRole.Top), LixPattern(p.Top), InfillSpacing.LineSpacingNm(p.TopWidthNm > 0 ? p.TopWidthNm : p.SolidWidthNm, c.HeightNm), Eff(p, Kind.Top).Deg, p.TopDensityPercent, c.HeightNm, (int)Kind.Top, 0, (int)p.FillOrderOf(ExtrusionRole.TopSurface, p.Top), Eff(p, Kind.Top).Fixed),
                    ExtrusionRole.InternalSolidInfill => new Key(-1, Fil(FilamentRole.Solid), LixPattern(p.Solid), InfillSpacing.LineSpacingNm(p.SolidWidthNm, c.HeightNm), Eff(p, Kind.Solid).Deg, 100, c.HeightNm, (int)Kind.Solid, Fixed: Eff(p, Kind.Solid).Fixed),
                    _ => new Key(-1, Fil(FilamentRole.Sparse), LixPattern(p.Sparse), sparseS, Eff(p, Kind.Sparse).Deg, p.DensityPercent, c.HeightNm, (int)Kind.Sparse, p.SmoothFactor, Fixed: Eff(p, Kind.Sparse).Fixed),
                };
                entries.Add(new Entry(r, Kind.Piece, i, key, rp.IsClosed(c.Role) ? c.Area : InFill(c.Area)));
            }
        }

        entries.RemoveAll(e => e.Area.Count == 0);
        if (entries.Count == 0)
        {
            return;
        }

        // std::set<SurfaceFillParams>：按键排序，全等的并成一组（组内保持区域、用途的出现次序）。
        Entry[] sorted = [.. entries];
        StableSort.Sort(sorted, Comparer<Entry>.Create(static (a, b) => a.Key.CompareTo(b.Key)));
        var all = new List<PolygonSet>();
        int g = 0;
        while (g < sorted.Length)
        {
            int end = g + 1;
            while (end < sorted.Length && sorted[end].Key.CompareTo(sorted[g].Key) == 0)
            {
                end++;
            }

            bool last = end == sorted.Length;
            int blocks = 0;
            for (int i = g; i < end && blocks <= 1; i++)
            {
                foreach (PolygonSet _ in InfillGenerator.ComponentsOf(sorted[i].Area))
                {
                    if (++blocks > 1)
                    {
                        break;
                    }
                }
            }

            var originals = new List<PolygonSet>(end - g);
            for (int i = g; i < end; i++)
            {
                originals.Add(sorted[i].Area);
            }

            if (blocks > 1 || all.Count > 0)
            {
                if (all.Count == 0)
                {
                    for (int i = g; i < end; i++)
                    {
                        sorted[i].Area = geo.OffsetMiter(sorted[i].Area, SafetyNm);
                        sorted[i].Changed = true;
                    }
                }
                else
                {
                    // 前面各组的包围盒外扩 ClipBoxMarginNm 后与本组各面都不相交时，差必为被减数（Diff 的包围盒快捷路径），不必求并与外扩。
                    PolygonSet? clip = null;
                    BoundingBox2 allBox = BoundingBox2.Empty;
                    foreach (PolygonSet o in all)
                    {
                        BoundingBox2 ob = InfillGeometry.Box(o);
                        if (!ob.IsEmpty)
                        {
                            allBox = allBox.Include(ob.Min).Include(ob.Max);
                        }
                    }

                    if (!allBox.IsEmpty)
                    {
                        allBox = new BoundingBox2(
                            new Point2(allBox.Min.X - ClipBoxMarginNm, allBox.Min.Y - ClipBoxMarginNm), new Point2(allBox.Max.X + ClipBoxMarginNm, allBox.Max.Y + ClipBoxMarginNm));
                    }

                    for (int i = g; i < end; i++)
                    {
                        if (InfillGeometry.BoxesOverlap(InfillGeometry.Box(sorted[i].Area), allBox))
                        {
                            clip ??= geo.OffsetMiter(geo.Union(all), SafetyNm);
                            sorted[i].Area = geo.Diff(sorted[i].Area, clip);
                        }

                        sorted[i].Changed = true;
                    }
                }

                // 同组的面求并后一起出线〔Fill.cpp：union_safety_offset_ex / diff_ex 的结果是并过的 ExPolygons〕：同区域同类的桥面中相互重叠的块
                // （如内部桥各候选扩出的锚区）并到其中第一块、出成一片，其余块置空；不相交的块各留原条目（与所归的岛），
                // 同原版并后逐块填充、每块按首点归岛〔GCode.cpp〕。
                for (int i = g; i < end; i++)
                {
                    if (sorted[i].Kind is not (Kind.ExternalBridge or Kind.InternalBridge or Kind.ForeignBridge) || sorted[i].Area.Count == 0)
                    {
                        continue;
                    }

                    bool grew = true;
                    while (grew)
                    {
                        grew = false;
                        for (int j = i + 1; j < end; j++)
                        {
                            if (sorted[j].Region == sorted[i].Region && sorted[j].Kind == sorted[i].Kind && sorted[j].Area.Count > 0
                                && InfillGeometry.BoxesOverlap(InfillGeometry.Box(sorted[i].Area), InfillGeometry.Box(sorted[j].Area))
                                && geo.Inter(sorted[i].Area, sorted[j].Area).Count > 0)
                            {
                                sorted[i].Area = geo.Union([sorted[i].Area, sorted[j].Area]);
                                sorted[j].Area = PolygonSet.Empty;
                                grew = true;
                            }
                        }
                    }
                }

                all.AddRange(originals);
            }
            else if (!last)
            {
                all.AddRange(originals);
            }

            g = end;
        }

        // 写回各区域。
        for (int r = 0; r < roles.Length; r++)
        {
            if (roles[r] is not { } rp)
            {
                continue;
            }

            var ext = new List<ExternalBridge.Surface>(rp.ExternalBridges);
            var ib = new List<ExternalBridge.Surface>(rp.InternalBridges);
            var fb = new List<ForeignBridge>(rp.ForeignInternalBridges);
            List<CombinedPiece>? pieces = null;
            PolygonSet top = rp.Top, bottom = rp.Bottom, solid = rp.Solid, sparse = rp.Sparse, combined = rp.Combined;
            foreach (Entry e in entries)
            {
                if (e.Region != r || !e.Changed)
                {
                    continue;
                }

                switch (e.Kind)
                {
                    case Kind.ExternalBridge: ext[e.Index] = ext[e.Index] with { Area = e.Area }; break;
                    case Kind.InternalBridge: ib[e.Index] = ib[e.Index] with { Area = e.Area }; break;
                    case Kind.ForeignBridge: fb[e.Index] = fb[e.Index] with { Area = e.Area }; break;
                    case Kind.Top: top = e.Area; break;
                    case Kind.Bottom: bottom = e.Area; break;
                    case Kind.Solid: solid = e.Area; break;
                    case Kind.Sparse: sparse = e.Area; break;
                    case Kind.Combined: combined = e.Area; break;
                    case Kind.Piece:
                        pieces ??= [.. rp.Pieces];
                        pieces[e.Index] = pieces[e.Index] with { Area = e.Area };
                        break;
                    default: break;
                }
            }

            roles[r] = rp with
            {
                Top = top,
                Bottom = bottom,
                Solid = solid,
                Sparse = sparse,
                Combined = combined,
                ExternalBridges = ext,
                InternalBridges = ib,
                ForeignInternalBridges = fb,
                Pieces = pieces ?? rp.Pieces,
            };
        }
    }

    private static double Deg(double d)
    {
        double x = d % 180;
        return x < 0 ? x + 180 : x;
    }

    /// <summary>图案在原版 InfillPattern 枚举中的序号〔Lix `PrintConfig.hpp`〕。</summary>
    private static int LixPattern(InfillPattern p) => p switch
    {
        InfillPattern.Monotonic => 0,
        InfillPattern.MonotonicLine => 1,
        InfillPattern.Rectilinear => 2,
        InfillPattern.AlignedRectilinear => 3,
        InfillPattern.ZigZag => 4,
        InfillPattern.CrossZag => 5,
        InfillPattern.LockedZag => 6,
        InfillPattern.Line => 7,
        InfillPattern.Grid => 8,
        InfillPattern.Triangles => 9,
        InfillPattern.Stars => 10,
        InfillPattern.Cubic => 11,
        InfillPattern.AdaptiveCubic => 12,
        InfillPattern.QuarterCubic => 13,
        InfillPattern.SupportCubic => 14,
        InfillPattern.Lightning => 15,
        InfillPattern.Honeycomb => 16,
        InfillPattern.Honeycomb3D => 17,
        InfillPattern.LateralHoneycomb => 18,
        InfillPattern.LateralLattice => 19,
        InfillPattern.CrossHatch => 20,
        InfillPattern.TpmsD => 21,
        InfillPattern.TpmsFK => 22,
        InfillPattern.Gyroid => 23,
        InfillPattern.Concentric => 24,
        InfillPattern.SpiralInset => 25,
        InfillPattern.HilbertCurve => 26,
        InfillPattern.ArchimedeanChords => 27,
        InfillPattern.OctagramSpiral => 28,
        InfillPattern.ConcentricInternal => 30,
        _ => 31,
    };
}
