using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Session;

/// <summary>贴花来源的种类：文字或 SVG 原文。</summary>
public enum DecalSourceKind
{
    Text,
    Svg,
}

/// <summary>贴花的来源：文字时 <see cref="Content"/> 为文字、<see cref="FontFile"/> 为字体文件名、<see cref="FontSha256"/> 为字体内容的 SHA-256；SVG 时
/// <see cref="Content"/> 为原文。派生只读编译后的 <see cref="DocumentDecal.Groups"/>，来源只用于以后重新编译与显示。</summary>
public sealed record DecalSource(
    DecalSourceKind Kind,
    string Content,
    string? FontFile,
    string? FontSha256,
    ImmutableSortedDictionary<string, string> Layout);

/// <summary>一个带孔多边形（整数坐标，单位由所在组的 <see cref="DecalGroup.Scale"/> 换成毫米）。外轮廓逆时针、孔顺时针（照 Lix ExPolygon 约定，不校验）。</summary>
public sealed record DecalPolygon(ImmutableArray<Point2> Contour, ImmutableArray<ImmutableArray<Point2>> Holes);

/// <summary>一个颜色组：编译后的二维带孔多边形（整数坐标 × <see cref="Scale"/> = 毫米；文字照 <c>TextShape.Outline</c> 的字体单位原样存）、耗材（只作新派生零件的初始配置，不进输入哈希）、
/// 效果（<c>raise</c> / <c>paint</c> / <c>engrave</c> / <c>inlay</c> / <c>plate</c>）。</summary>
public sealed record DecalGroup(ImmutableArray<DecalPolygon> Polygons, double Scale, int Filament, string Effect)
{
    /// <summary>组身份 GroupKey（0..1023，贴花内唯一、跨编辑不变）；null 即组下标。读取一律经 <see cref="DecalGroups.KeyOf"/>。</summary>
    public int? GroupKey { get; init; }
}

/// <summary>贴花放置方式：独立对象，或投影到宿主物体的首个表面。</summary>
public enum DecalPlacementKind
{
    Standalone,
    Projection,
}

/// <summary>贴花放置：种类；投影时 <see cref="Projection"/> 为投影参数（当且仅当 <see cref="Kind"/> 为 <see cref="DecalPlacementKind.Projection"/>）。
/// </summary>
public sealed record DecalPlacement(DecalPlacementKind Kind)
{
    /// <summary>投影参数（物体坐标，已规整）。</summary>
    public DecalProjection? Projection { get; init; }
}

/// <summary>一个贴花。<see cref="Id"/> 为会话 ID（读入与追加时重分配，不持久化）；<see cref="Key"/> 为持久键（创建时随机生成，读入、追加时原样保留，对象内唯一），派生零件与 LastGood 都按它关联。
/// </summary>
public sealed record DocumentDecal(
    ulong Id,
    Guid Key,
    DecalSource Source,
    ImmutableArray<DecalGroup> Groups,
    DecalPlacement Placement,
    ImmutableSortedDictionary<string, string> Params)
{
    /// <summary>下一个可分配的 GroupKey（单调、删组不回收）；null 即组数。读取一律经 <see cref="DecalGroups.NextKeyOf"/>。</summary>
    public int? NextGroupKey { get; init; }
}

/// <summary>贴花组的效果名与组身份。</summary>
public static class DecalGroups
{
    public const string Raise = "raise", Paint = "paint", Engrave = "engrave", Inlay = "inlay", Plate = "plate";

    /// <summary>GroupKey 的上限（含）。</summary>
    public const int MaxKey = 1023;

    /// <summary>组 <paramref name="index"/> 的 GroupKey（未显式给出时为下标）。</summary>
    public static int KeyOf(DocumentDecal d, int index)
    {
        ArgumentNullException.ThrowIfNull(d);
        return d.Groups[index].GroupKey ?? index;
    }

    /// <summary>下一个可分配的 GroupKey（未显式给出时为组数）。</summary>
    public static int NextKeyOf(DocumentDecal d)
    {
        ArgumentNullException.ThrowIfNull(d);
        return d.NextGroupKey ?? (d.Groups.IsDefault ? 0 : d.Groups.Length);
    }

    /// <summary>组身份规范：GroupKey 恰为 0…n−1 且 NextGroupKey = n。</summary>
    public static bool CanonicalIdentity(DocumentDecal d)
    {
        ArgumentNullException.ThrowIfNull(d);
        int n = d.Groups.IsDefault ? 0 : d.Groups.Length;
        for (int i = 0; i < n; i++)
        {
            if (KeyOf(d, i) != i)
            {
                return false;
            }
        }

        return NextKeyOf(d) == n;
    }

    /// <summary>体积效果（派生零件）：raise / engrave / inlay / plate。</summary>
    public static bool IsVolume(string effect) => effect is Raise or Engrave or Inlay or Plate;

    /// <summary>贴花有体积组。</summary>
    public static bool HasVolume(DocumentDecal d)
    {
        ArgumentNullException.ThrowIfNull(d);
        foreach (DecalGroup g in d.Groups.IsDefault ? [] : d.Groups)
        {
            if (IsVolume(g.Effect))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>贴花有 paint 组。</summary>
    public static bool HasPaint(DocumentDecal d)
    {
        ArgumentNullException.ThrowIfNull(d);
        foreach (DecalGroup g in d.Groups.IsDefault ? [] : d.Groups)
        {
            if (g.Effect == Paint)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>派生零件的来源：所属贴花的 Key 与在该贴花输出中的次序。</summary>
public readonly record struct DecalOrigin(Guid DecalKey, int Seq);

/// <summary>派生清单的状态。</summary>
public enum DecalStatus
{
    Ok,
    Failed,
    NeedsConfirmation,
}

/// <summary>LastGood 中的一个派生零件：以内容标识——贴花 Key、Seq、类型、名称、矩阵（12 个 binary64 的位）与网格、涂色的规范哈希；<see cref="VolumeId"/> 只在会话内用，不持久化。不含配置（配置是用户数据，
/// 不被派生覆盖）。</summary>
public sealed record DerivedPartEntry(
    Guid DecalKey,
    int Seq,
    ulong VolumeId,
    DocumentVolumeType Type,
    string Name,
    string Matrix,
    string Mesh,
    string Paint,
    string OtherPaint);

/// <summary>LastGood 中一个着色宿主零件的有效涂色：<see cref="VolumeId"/> 只在会话内用，<see cref="Part"/> 只在写出时按当前序号填、读入时按序号换成 ID（待确认时为 −1）；
/// <see cref="Hash"/> 为该零件有效涂色的规范哈希。</summary>
public sealed record PaintEntry(int Part, ulong VolumeId, string Hash);

/// <summary>一次成功派生的结果：产生它时的输入哈希、派生零件、宿主有效涂色。</summary>
public sealed record DerivedResult(string InputHash, ImmutableArray<DerivedPartEntry> Parts, ImmutableArray<PaintEntry> Paint)
{
    /// <summary>这份零件的提示，按（贴花次序, Code）排序；没有提示为空。</summary>
    public ImmutableArray<DecalWarning> Warnings { get; init; } = [];
}

/// <summary>派生提示：贴花 Key、代码（<c>clipped-backfacing</c>、<c>clipped-outside</c>、<c>steep</c>、<c>thin-wall</c>、<c>thin-detail</c>、
/// <c>column-hits-model</c>、<c>self-check</c>；<c>overlap</c> 只在旧文件里出现）与计数。</summary>
public sealed record DecalWarning(Guid DecalKey, string Code, int Count);

/// <summary>对象的派生清单：<see cref="InputHash"/> 为当前输入的哈希（成功与否都更新）；<see cref="Status"/> 为 Failed 时 <see cref="FailedDecal"/> 为失败贴花的 Key、
/// <see cref="Message"/> 为给用户看的原因；<see cref="LastGood"/> 为上一次成功派生，从未成功为 null。</summary>
public sealed record DecalManifest(int DeriverVersion, string InputHash, DecalStatus Status, Guid? FailedDecal, string? Message, DerivedResult? LastGood);

/// <summary>读入时没有挂上的贴花条目：原始字节与来源提示（是否来自原位置 <c>Metadata/u1_decals.json</c>）。版本不认识、条目损坏、校验不过一律整条目脱钩，原字节保存时写回。</summary>
public sealed record DetachedDecalEntry(byte[] Bytes, bool FromMainPath);

/// <summary>贴花相关的小工具：入口拒绝的文字、对象是否带贴花。</summary>
public static class DecalGuards
{
    /// <summary>按部件改写的编辑遇到派生零件时的拒绝文字。</summary>
    public const string DerivedPartMessage = "Decal parts are generated; edit the decal instead.";

    /// <summary>切割与几何工具遇到带贴花的对象时的拒绝文字。</summary>
    public const string StructuralMessage = "Remove or detach the object's decals first.";

    /// <summary>待确认的对象上改删贴花的拒绝文字。</summary>
    public const string ConfirmFirstMessage = "Confirm or detach the decals of this object first.";

    /// <summary>对象带贴花或清单（含待确认的对象）。</summary>
    public static bool HasDecals(DocumentObject o)
    {
        ArgumentNullException.ThrowIfNull(o);
        return !o.Decals.IsDefaultOrEmpty || o.Manifest is not null;
    }

    /// <summary>切割、几何工具的前提检查：对象带贴花时回 InvalidArgument，否则 null。</summary>
    internal static SessionOutcome? RefuseStructural(DocumentObject o) =>
        HasDecals(o) ? SessionOutcome.Fail("InvalidArgument", StructuralMessage) : null;

    /// <summary>零件变换编辑是否指向派生零件。</summary>
    internal static bool TouchesDerived(ImmutableArray<DocumentObject> objects, List<InstanceTransformEdit.Edit> volumes)
    {
        foreach (InstanceTransformEdit.Edit e in volumes)
        {
            if (objects[e.Object].Volumes[e.Index].Derived is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 耗材重映射作用于贴花组的耗材：<c>paint</c> 组改变输入哈希、触发重派生；<c>raise</c> 组只是初始配置，一并改以免显示错。没有改动时同一引用。
    /// </summary>
    internal static ImmutableArray<DocumentDecal> RemapFilaments(ImmutableArray<DocumentDecal> decals, Func<int, int> map)
    {
        if (decals.IsDefaultOrEmpty)
        {
            return decals;
        }

        ImmutableArray<DocumentDecal>.Builder? b = null;
        for (int k = 0; k < decals.Length; k++)
        {
            DocumentDecal d = decals[k];
            ImmutableArray<DecalGroup>.Builder? g = null;
            for (int i = 0; i < d.Groups.Length; i++)
            {
                int f = map(d.Groups[i].Filament);
                if (f != d.Groups[i].Filament)
                {
                    g ??= d.Groups.ToBuilder();
                    g[i] = d.Groups[i] with { Filament = f };
                }
            }

            if (g is not null)
            {
                b ??= decals.ToBuilder();
                b[k] = d with { Groups = g.MoveToImmutable() };
            }
        }

        return b?.MoveToImmutable() ?? decals;
    }

    internal static ImmutableSortedDictionary<string, string> EmptyMap { get; } = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);
}
