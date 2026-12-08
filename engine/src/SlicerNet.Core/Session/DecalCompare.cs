using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Session;

/// <summary>
/// 保存回读的贴花比较：重开后两侧的贴花（ID 除外，按序号对应）、清单（LastGood 的零件 ID 除外）、透传元数据、派生标记、基础涂色相等；
/// 脱钩条目按字节的多重集比较（次序、路径与来源提示不比）。
/// </summary>
internal static class DecalCompare
{
    /// <summary>相同返回 null，否则返回差异说明。</summary>
    public static string? Difference(DocumentState expected, DocumentState actual)
    {
        int n = Math.Min(expected.Objects.Length, actual.Objects.Length);
        for (int o = 0; o < n; o++)
        {
            DocumentObject e = expected.Objects[o];
            DocumentObject a = actual.Objects[o];
            string where = "object " + (o + 1).ToString(CultureInfo.InvariantCulture) + " (" + e.Name + ")";
            if (!SameDecals(e.Decals, a.Decals))
            {
                return where + ": decals";
            }

            if (!SameManifest(AsWritten(e), a.Manifest))
            {
                return where + ": decal manifest";
            }

            if (!SameMap(e.OpaqueMetadata, a.OpaqueMetadata))
            {
                return where + ": pass-through metadata";
            }

            for (int v = 0; v < Math.Min(e.Volumes.Length, a.Volumes.Length); v++)
            {
                if (e.Volumes[v].Derived != a.Volumes[v].Derived || !SameStrings(e.Volumes[v].BasePaintColor, a.Volumes[v].BasePaintColor))
                {
                    return where + " part " + (v + 1).ToString(CultureInfo.InvariantCulture) + ": decal origin or base paint";
                }
            }
        }

        return SameMultiset(expected.DetachedDecalEntries, actual.DetachedDecalEntries) ? null : "detached decal data";
    }

    internal static bool SameDecals(ImmutableArray<DocumentDecal> x, ImmutableArray<DocumentDecal> y)
    {
        ImmutableArray<DocumentDecal> a = x.IsDefault ? [] : x, b = y.IsDefault ? [] : y;
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int k = 0; k < a.Length; k++)
        {
            if (!SameDecal(a[k], b[k]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameDecal(DocumentDecal a, DocumentDecal b)
    {
        if (a.Key != b.Key || a.Placement != b.Placement || !SameMap(a.Params, b.Params) || a.Source.Kind != b.Source.Kind || a.Source.Content != b.Source.Content
            || a.Source.FontFile != b.Source.FontFile || a.Source.FontSha256 != b.Source.FontSha256 || !SameMap(a.Source.Layout, b.Source.Layout)
            || a.Groups.Length != b.Groups.Length || DecalGroups.NextKeyOf(a) != DecalGroups.NextKeyOf(b))
        {
            return false;
        }

        for (int g = 0; g < a.Groups.Length; g++)
        {
            DecalGroup x = a.Groups[g], y = b.Groups[g];
            if (BitConverter.DoubleToInt64Bits(x.Scale) != BitConverter.DoubleToInt64Bits(y.Scale) || x.Filament != y.Filament || x.Effect != y.Effect
                || DecalGroups.KeyOf(a, g) != DecalGroups.KeyOf(b, g)
                || x.Polygons.Length != y.Polygons.Length)
            {
                return false;
            }

            for (int p = 0; p < x.Polygons.Length; p++)
            {
                DecalPolygon px = x.Polygons[p], py = y.Polygons[p];
                if (!SameRing(px.Contour, py.Contour) || px.Holes.Length != py.Holes.Length)
                {
                    return false;
                }

                for (int h = 0; h < px.Holes.Length; h++)
                {
                    if (!SameRing(px.Holes[h], py.Holes[h]))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    internal static bool SameManifest(DecalManifest? a, DecalManifest? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (a.DeriverVersion != b.DeriverVersion || a.InputHash != b.InputHash || a.Status != b.Status || a.FailedDecal != b.FailedDecal || a.Message != b.Message)
        {
            return false;
        }

        if (a.LastGood is null || b.LastGood is null)
        {
            return a.LastGood is null && b.LastGood is null;
        }

        DerivedResult x = a.LastGood, y = b.LastGood;
        if (x.InputHash != y.InputHash || x.Parts.Length != y.Parts.Length || x.Paint.Length != y.Paint.Length || !System.Linq.Enumerable.SequenceEqual(x.Warnings, y.Warnings))
        {
            return false;
        }

        for (int k = 0; k < x.Parts.Length; k++)
        {
            if (x.Parts[k] with { VolumeId = 0 } != y.Parts[k] with { VolumeId = 0 })
            {
                return false;
            }
        }

        for (int k = 0; k < x.Paint.Length; k++)
        {
            if (x.Paint[k] with { VolumeId = 0 } != y.Paint[k] with { VolumeId = 0 })
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>写出时的清单：<c>LastGood.Paint</c> 的 <c>part</c> 按 <c>VolumeId</c> 取当前序号、零件已删的条目不写；待确认时 <c>part</c> 为 null（−1）。</summary>
    private static DecalManifest? AsWritten(DocumentObject o)
    {
        if (o.Manifest is not { LastGood: { } last } m)
        {
            return o.Manifest;
        }

        bool pending = m.Status == DecalStatus.NeedsConfirmation;
        var paint = ImmutableArray.CreateBuilder<PaintEntry>(last.Paint.Length);
        foreach (PaintEntry p in last.Paint)
        {
            int at = -1;
            for (int v = 0; v < o.Volumes.Length && at < 0; v++)
            {
                at = o.Volumes[v].Id == p.VolumeId ? v : -1;
            }

            if (pending)
            {
                paint.Add(p with { Part = -1 });
            }
            else if (at >= 0)
            {
                paint.Add(p with { Part = at });
            }
        }

        return m with { LastGood = last with { Paint = paint.ToImmutable() } };
    }

    private static bool SameMultiset(ImmutableArray<DetachedDecalEntry> x, ImmutableArray<DetachedDecalEntry> y)
    {
        ImmutableArray<DetachedDecalEntry> a = x.IsDefault ? [] : x, b = y.IsDefault ? [] : y;
        if (a.Length != b.Length)
        {
            return false;
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (DetachedDecalEntry e in a)
        {
            string k = Convert.ToHexStringLower(SHA256.HashData(e.Bytes));
            counts[k] = counts.GetValueOrDefault(k) + 1;
        }

        foreach (DetachedDecalEntry e in b)
        {
            string k = Convert.ToHexStringLower(SHA256.HashData(e.Bytes));
            if (counts.GetValueOrDefault(k) == 0)
            {
                return false;
            }

            counts[k]--;
        }

        return true;
    }

    private static bool SameMap(ImmutableSortedDictionary<string, string> a, ImmutableSortedDictionary<string, string> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out string? v) || v != kv.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameRing(ImmutableArray<Point2> a, ImmutableArray<Point2> b) => a.AsSpan().SequenceEqual(b.AsSpan());

    private static bool SameStrings(ImmutableArray<string?> x, ImmutableArray<string?> y)
    {
        ImmutableArray<string?> a = x.IsDefault ? [] : x, b = y.IsDefault ? [] : y;
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }
}
