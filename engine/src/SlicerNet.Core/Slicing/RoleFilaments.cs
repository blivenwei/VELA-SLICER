using System;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

public enum FilamentRole : byte
{
    OuterWall = 0,
    InnerWall = 1,
    Sparse = 2,
    Solid = 3,
    Top = 4,
    Bottom = 5,
}

/// <summary>
/// 一个区域六个用途的逻辑耗材。没有按用途耗材键的作业六个用途都等于区域耗材。
/// </summary>
public readonly record struct RoleFilaments(FilamentId OuterWall, FilamentId InnerWall, FilamentId Sparse, FilamentId Solid, FilamentId Top, FilamentId Bottom)
{
    /// <summary>六键，按 <see cref="FilamentRole"/> 的次序。</summary>
    public static readonly string[] Keys =
    [
        "outer_wall_filament_id", "inner_wall_filament_id", "sparse_infill_filament_id", "internal_solid_filament_id", "top_surface_filament_id", "bottom_surface_filament_id",
    ];

    public static RoleFilaments Uniform(FilamentId f) => new(f, f, f, f, f, f);

    public FilamentId Of(FilamentRole role) => role switch
    {
        FilamentRole.OuterWall => OuterWall,
        FilamentRole.InnerWall => InnerWall,
        FilamentRole.Sparse => Sparse,
        FilamentRole.Solid => Solid,
        FilamentRole.Top => Top,
        FilamentRole.Bottom => Bottom,
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    /// <summary>六个用途都是 <paramref name="f"/>。</summary>
    public bool IsUniform(FilamentId f) => OuterWall == f && InnerWall == f && Sparse == f && Solid == f && Top == f && Bottom == f;

    public static RoleFilaments FromValues(ReadOnlySpan<int> v) =>
        new(new FilamentId(v[0]), new FilamentId(v[1]), new FilamentId(v[2]), new FilamentId(v[3]), new FilamentId(v[4]), new FilamentId(v[5]));

    public RoleTools ToolsBy(Func<FilamentId, ToolId> toolOf)
    {
        ArgumentNullException.ThrowIfNull(toolOf);
        return new RoleTools(toolOf(OuterWall), toolOf(InnerWall), toolOf(Sparse), toolOf(Solid), toolOf(Top), toolOf(Bottom));
    }

    public override string ToString() => FormattableString.Invariant($"{OuterWall.Value},{InnerWall.Value},{Sparse.Value},{Solid.Value},{Top.Value},{Bottom.Value}");
}

/// <summary>六个用途的物理头，次序同 <see cref="FilamentRole"/>（线宽与喷嘴按实际打印的头取）。</summary>
public readonly record struct RoleTools(ToolId OuterWall, ToolId InnerWall, ToolId Sparse, ToolId Solid, ToolId Top, ToolId Bottom)
{
    public static RoleTools Uniform(ToolId t) => new(t, t, t, t, t, t);

    public ToolId Of(FilamentRole role) => role switch
    {
        FilamentRole.OuterWall => OuterWall,
        FilamentRole.InnerWall => InnerWall,
        FilamentRole.Sparse => Sparse,
        FilamentRole.Solid => Solid,
        FilamentRole.Top => Top,
        FilamentRole.Bottom => Bottom,
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };
}

/// <summary>区域（或墙组成员）六个用途的耗材与物理头。只在六个用途不全等于区域耗材时给出。</summary>
public sealed record RegionRoles(RoleFilaments Filaments, RoleTools Tools)
{
    /// <summary>
    /// 按墙圈分组的手动图案：外墙 / 内墙用途的耗材为分组图案的虚拟号时，本层各墙圈的物理耗材；没有分组图案时为 null。
    /// 这时 <see cref="Filaments"/> 的两个墙用途仍是按整串图案（去掉逗号）的解析〔原版 <c>wall_extruder_id</c>，只有墙间间隙填充按它〕。
    /// </summary>
    internal WallRings? Rings { get; init; }

    /// <summary>
    /// 一个墙实体的打印耗材与头〔照 Lix GCode.cpp <c>split_extrusion_collection_for_multi_perimeter_pattern</c>〕：
    /// 外墙一类（<paramref name="outerClass"/>）取外墙用途，否则内墙用途；该用途为分组图案时按墙圈 <paramref name="ring"/>（外墙 0）取组。
    /// </summary>
    internal (FilamentId Filament, ToolId Tool) WallOf(bool outerClass, int ring)
    {
        if ((outerClass ? Rings?.Outer : Rings?.Inner) is { } t)
        {
            return t.Of(ring);
        }

        return outerClass ? (Filaments.OuterWall, Tools.OuterWall) : (Filaments.InnerWall, Tools.InnerWall);
    }

    /// <summary>规范字节：六个耗材号与六个头号；有墙圈分组时再写分组（没有时字节不变）。</summary>
    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        for (int k = 0; k < RoleFilaments.Keys.Length; k++)
        {
            writer.WriteInt32(Filaments.Of((FilamentRole)k).Value);
            writer.WriteInt32(Tools.Of((FilamentRole)k).Value);
        }

        Rings?.WriteCanonical(writer);
    }
}

/// <summary>
/// 一个墙用途的墙圈分组：<see cref="ByRing"/> 为各组本层的物理耗材与头（下标即组号，第 k 圈取第 min(k, 组数 − 1) 组），
/// <see cref="Ordered"/> 为由外到内去重保序（原版 <c>ordered_perimeter_extruders</c>，工具排序展开它）。
/// </summary>
internal sealed class RingTable : IEquatable<RingTable>
{
    public RingTable((FilamentId Filament, ToolId Tool)[] byRing, (FilamentId Filament, ToolId Tool)[] ordered)
    {
        ByRing = byRing;
        Ordered = ordered;
        Preserves = ordered.Length >= 2;
    }

    public (FilamentId Filament, ToolId Tool)[] ByRing { get; }

    public (FilamentId Filament, ToolId Tool)[] Ordered { get; }

    /// <summary>
    /// 本组展开令层耗材保序（原版 <c>preserve_extruder_order</c>，展开出两个以上耗材时置位，ToolOrdering.cpp）。按展开时（混色槽解析之前）定：
    /// 槽解析成同组已有的分量、<see cref="Ordered"/> 去重后只剩一项时仍保序。
    /// </summary>
    public bool Preserves { get; init; }

    public (FilamentId Filament, ToolId Tool) Of(int ring) => ByRing[Math.Min(Math.Max(0, ring), ByRing.Length - 1)];

    public bool Equals(RingTable? other) =>
        other is not null && Preserves == other.Preserves && ByRing.AsSpan().SequenceEqual(other.ByRing) && Ordered.AsSpan().SequenceEqual(other.Ordered);

    public override bool Equals(object? obj) => Equals(obj as RingTable);

    public override int GetHashCode()
    {
        int h = Ordered.Length;
        foreach ((FilamentId f, ToolId t) in ByRing)
        {
            h = unchecked((h * 31) + (f.Value * 131) + t.Value);
        }

        return h;
    }

    internal void WriteCanonical(CanonicalWriter writer)
    {
        writer.WriteCount(ByRing.Length);
        foreach ((FilamentId f, ToolId t) in ByRing)
        {
            writer.WriteInt32(f.Value);
            writer.WriteInt32(t.Value);
        }

        writer.WriteCount(Ordered.Length);
        foreach ((FilamentId f, ToolId t) in Ordered)
        {
            writer.WriteInt32(f.Value);
            writer.WriteInt32(t.Value);
        }

        if (Preserves != Ordered.Length >= 2)
        {
            writer.WriteBool(Preserves); // 只在槽解析去重后与项数不符时写，其余字节不变
        }
    }
}

/// <summary>
/// 区域两个墙用途的墙圈分组。<see cref="ClassSplit"/>：区域配置的外墙、内墙耗材号不同（原版先按外墙 / 内墙一类拆开再按墙圈拆，
/// 同一耗材收到两类时先外墙一类、再内墙一类）；相同时整份墙按墙圈拆、保持原次序。
/// </summary>
internal sealed record WallRings(RingTable? Outer, RingTable? Inner, bool ClassSplit)
{
    internal void WriteCanonical(CanonicalWriter writer)
    {
        writer.WriteBool(Outer is not null);
        Outer?.WriteCanonical(writer);
        writer.WriteBool(Inner is not null);
        Inner?.WriteCanonical(writer);
        writer.WriteBool(ClassSplit);
    }
}
