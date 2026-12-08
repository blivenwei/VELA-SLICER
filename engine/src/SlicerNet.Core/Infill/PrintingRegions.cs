using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 原版打印区域（<c>PrintRegion</c>）的身份：区域配置表项、身份耗材（混色虚拟号解析前）、身份六用途耗材。
/// 与按区域合层的身份同式（<c>RegionRunPass.RegionIdentity</c>）。
/// </summary>
internal readonly record struct PrintingRegionId(int Config, FilamentId Filament, RoleFilaments Roles);

/// <summary>
/// 一个 <see cref="LayerRegion"/> 中一个打印区域的截面：<paramref name="Part"/> 为墙组成员下标（−1 = 整个区域），
/// <paramref name="Xy"/> 为 R^xy 口径的 M_m，<paramref name="Compensated"/> 为象脚之后口径的 M′_m。
/// </summary>
internal sealed record PrintingRegionSlice(PrintingRegionId Id, int Part, PolygonSet Xy, PolygonSet Compensated);

/// <summary>界面壳（<c>interface_shells</c>）用的打印区域身份与截面查找，P5、P6、支撑共用。</summary>
internal static class PrintingRegions
{
    /// <summary>不带成员的区域的身份。</summary>
    internal static PrintingRegionId Of(LayerRegion region)
    {
        ArgumentNullException.ThrowIfNull(region);
        RegionDescriptor d = region.Descriptor;
        return new PrintingRegionId(d.Config.Index, d.IdentityFilament, d.IdentityRoles);
    }

    /// <summary>墙组成员 <paramref name="part"/> 的身份（同 <c>RegionRunPass</c>）。</summary>
    internal static PrintingRegionId Of(LayerRegion region, FillPart part)
    {
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(part);
        RegionDescriptor d = region.Descriptor;
        return new PrintingRegionId(part.Config.Index, d.IdentityFilament, part.IdentityRoles(d.Filament));
    }

    /// <summary>
    /// 墙组领头成员的身份：生墙配置所取的区域，即 <see cref="RegionDescriptor.Config"/> 所在的成员；
    /// 没有成员时为区域本身。领头成员查不到时取第一个成员。
    /// </summary>
    internal static PrintingRegionId Lead(LayerRegion region)
    {
        ArgumentNullException.ThrowIfNull(region);
        if (region.FillParts.Count == 0)
        {
            return Of(region);
        }

        PrintingRegionId? byConfig = null;
        foreach (FillPart fp in region.FillParts)
        {
            if (fp.Config == region.Descriptor.Config)
            {
                PrintingRegionId id = Of(region, fp);
                if (id.Roles == region.Descriptor.IdentityRoles)
                {
                    return id;
                }

                byConfig ??= id;
            }
        }

        return byConfig ?? Of(region, region.FillParts[0]);
    }

    /// <summary>
    /// 区域按打印区域切开：成员取按原版打印区域单独补偿后的截面（<see cref="FillPart.MemberXyCompensated"/> /
    /// <see cref="FillPart.MemberCompensated"/>）∩ 墙组截面，没有时（无补偿）取成员面 ∩ 墙组截面；墙组截面减去各成员之并的余量归第一个成员
    /// （同 <c>RegionRunPass</c>）。各成员截面两两不交、并起来等于墙组截面。
    /// </summary>
    internal static IReadOnlyList<PrintingRegionSlice> Split(InfillGeometry geo, LayerRegion region)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(region);
        if (region.FillParts.Count == 0)
        {
            return [new PrintingRegionSlice(Of(region), -1, region.XyCompensated, region.Compensated)];
        }

        int n = region.FillParts.Count;
        var xy = new PolygonSet[n];
        var comp = new PolygonSet[n];
        for (int m = 0; m < n; m++)
        {
            FillPart fp = region.FillParts[m];
            xy[m] = geo.Inter(fp.MemberXyCompensated ?? fp.Area, region.XyCompensated);
            comp[m] = geo.Inter(fp.MemberCompensated ?? fp.Area, region.Compensated);
        }

        PolygonSet restXy = geo.Diff(region.XyCompensated, geo.Union(xy));
        if (restXy.Count > 0)
        {
            xy[0] = geo.Union([xy[0], restXy]);
        }

        PolygonSet restComp = geo.Diff(region.Compensated, geo.Union(comp));
        if (restComp.Count > 0)
        {
            comp[0] = geo.Union([comp[0], restComp]);
        }

        var result = new PrintingRegionSlice[n];
        for (int m = 0; m < n; m++)
        {
            result[m] = new PrintingRegionSlice(Of(region, region.FillParts[m]), m, xy[m], comp[m]);
        }

        return result;
    }

    /// <summary>一层的同区域截面 S_j（象脚之后的口径）：身份 → 本层各区域中该身份的截面之并。</summary>
    internal static Dictionary<PrintingRegionId, PolygonSet> SlicesAt(InfillGeometry geo, IEnumerable<LayerRegion> regions)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(regions);
        var parts = new Dictionary<PrintingRegionId, List<PolygonSet>>();
        foreach (LayerRegion r in regions)
        {
            foreach (PrintingRegionSlice s in Split(geo, r))
            {
                if (!parts.TryGetValue(s.Id, out List<PolygonSet>? list))
                {
                    list = [];
                    parts[s.Id] = list;
                }

                list.Add(s.Compensated);
            }
        }

        var result = new Dictionary<PrintingRegionId, PolygonSet>(parts.Count);
        foreach ((PrintingRegionId id, List<PolygonSet> list) in parts)
        {
            result[id] = list.Count == 1 ? list[0] : geo.Union(list);
        }

        return result;
    }

    /// <summary>
    /// 墙组成员 <paramref name="part"/> 在出线、熨烫与多层填充中所占的面：开界面壳且表面分类按区域（<paramref name="byRegion"/>）时取按原版打印区域
    /// 补偿后的成员截面（<see cref="Split"/>；<paramref name="compensated"/> 为象脚之后的口径，否则 R^xy 口径），与表面分类同一口径；否则照旧取成员面 <see cref="FillPart.Area"/>。
    /// </summary>
    internal static PolygonSet MemberFace(InfillGeometry geo, LayerRegion region, int part, bool byRegion, bool compensated = false)
    {
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(region);
        if (!byRegion)
        {
            return region.FillParts[part].Area;
        }

        PrintingRegionSlice s = Split(geo, region)[part];
        return compensated ? s.Compensated : s.Xy;
    }

    internal static PolygonSet Get(IReadOnlyDictionary<PrintingRegionId, PolygonSet> slices, PrintingRegionId id) =>
        slices.TryGetValue(id, out PolygonSet? s) ? s : PolygonSet.Empty;
}
