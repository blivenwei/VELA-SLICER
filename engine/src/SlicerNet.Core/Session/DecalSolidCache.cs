using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 按贴花缓存体积派生：派生只读宿主零件的网格与变换、实例线性部分与该贴花本身，所以按“宿主 + 实例 + 该贴花”做键，命中时与重新派生逐字节相同。
/// 凡是进入 <see cref="DecalSolid.Result"/> 的输入都进键，还有派生器版本与影响结果的进程级开关；宿主涂色、其他贴花、物体配置不进键。
/// 进程内“最近使用”表，按缓存结果的派生零件总面数限额（<see cref="TriangleBudget"/>），超出淘汰最久未用的。派生失败与取消都不缓存。
/// </summary>
internal static class DecalSolidCache
{
    /// <summary>缓存结果的派生零件总面数上限（约合 50 万面宿主上 20 个贴花）。</summary>
    internal const long DefaultTriangleBudget = 4_000_000;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, LinkedListNode<Entry>> Index = new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Order = new(); // 新的在前
    private static readonly ConditionalWeakTable<DocumentVolume, byte[]> HostDigests = new();
    private static long triangles;
    private static long solidDerivations;

    private sealed record Entry(string Key, DecalSolid.Result Result, long Cost);

    /// <summary>（测试用）限额；null 为 <see cref="DefaultTriangleBudget"/>。</summary>
    internal static long? TriangleBudgetOverride { get; set; }

    internal static long TriangleBudget => TriangleBudgetOverride ?? DefaultTriangleBudget;

    /// <summary>调用 <see cref="DecalSolid.Derive(DocumentObject, DocumentDecal, CancellationToken)"/> 的次数（未命中才调，测试用）。</summary>
    internal static long DerivationCount => Interlocked.Read(ref solidDerivations);

    /// <summary>当前缓存条目数与总面数（测试用）。</summary>
    internal static (int Entries, long Triangles) Stats
    {
        get
        {
            lock (Gate)
            {
                return (Index.Count, triangles);
            }
        }
    }

    /// <summary>（测试用）清空。</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            Index.Clear();
            Order.Clear();
            triangles = 0;
        }
    }

    /// <summary>该贴花的派生结果：命中时取缓存的副本，否则派生（<paramref name="onDerive"/> 在真正派生前调）并在成功后写入。失败抛 <see cref="DecalDeriveException"/>，取消抛 <see cref="OperationCanceledException"/>。</summary>
    internal static DecalSolid.Result Derive(DocumentObject o, DocumentDecal d, Action? onDerive, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(d);
        string key = Key(o, d);
        if (TryGet(key) is { } hit)
        {
            return hit;
        }

        onDerive?.Invoke();
        Interlocked.Increment(ref solidDerivations);
        DecalSolid.Result result = DecalSolid.Derive(o, d, cancel);
        Put(key, result);
        return Copy(result);
    }

    /// <summary>键里有该贴花的结果（测试用）。</summary>
    internal static bool Contains(DocumentObject o, DocumentDecal d)
    {
        string key = Key(o, d);
        lock (Gate)
        {
            return Index.ContainsKey(key);
        }
    }

    private static DecalSolid.Result? TryGet(string key)
    {
        lock (Gate)
        {
            if (!Index.TryGetValue(key, out LinkedListNode<Entry>? node))
            {
                return null;
            }

            Order.Remove(node);
            Order.AddFirst(node);
            return Copy(node.Value.Result);
        }
    }

    private static void Put(string key, DecalSolid.Result result)
    {
        long cost = 1;
        foreach (DerivedVolume v in result.Parts)
        {
            cost += v.Mesh.TriangleCount;
        }

        lock (Gate)
        {
            if (Index.Remove(key, out LinkedListNode<Entry>? old))
            {
                Order.Remove(old);
                triangles -= old.Value.Cost;
            }

            if (cost > TriangleBudget)
            {
                return; // 单个结果超出整个限额：不缓存
            }

            Index[key] = Order.AddFirst(new Entry(key, Copy(result), cost));
            triangles += cost;
            while (triangles > TriangleBudget && Order.Last is { } last)
            {
                Order.RemoveLast();
                Index.Remove(last.Value.Key);
                triangles -= last.Value.Cost;
            }
        }
    }

    /// <summary>结果的容器（零件表、提示表）是可变集合：存取都给副本，零件本身不可变、共用。</summary>
    private static DecalSolid.Result Copy(DecalSolid.Result r) =>
        r with { Parts = [.. r.Parts], Warnings = new SortedDictionary<string, int>(r.Warnings, StringComparer.Ordinal) };

    // ---------------------------------------------------------------- 键

    /// <summary>
    /// 键：SHA-256 规范流（整数 8 字节小端、浮点按原始位、文本为 UTF-8 字节数 + 字节）。依次为派生器版本与进程级开关；宿主零件（<see cref="DecalPainter.IsHost"/>，按次序）
    /// 网格坐标、三角形下标与变换的原始位摘要（按零件实例记忆）；全部实例变换的线性部分；该贴花的 Key、来源种类与原文、放置（种类、16 个双精度与平行 / 透视）、
    /// 各组（缩放、效果、耗材、GroupKey、多边形）与参数。浮点一律原样（不把 −0 记为 +0、不量化）：派生读原始值。
    /// </summary>
    internal static string Key(DocumentObject o, DocumentDecal d)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var w = new Writer(hash);
        w.Text("u1-decal-solid-key-v1");
        w.Int(DecalSolid.EffectiveVersion);
        w.Int(DecalSolid.StrictChecks ? 1 : 0);
        w.Int(DecalSolid.SelfChecks ? 1 : 0);
        w.Int(DecalSolid.TriangleLimitOverride ?? -1);
        w.Int(DecalPainter.BudgetOverride ?? -1);
        w.Int((int)GeoBackendSelection.Current);
        w.Text(GeoBackendSelection.Clipper2Notice);

        int hosts = 0;
        foreach (DocumentVolume v in o.Volumes)
        {
            if (DecalPainter.IsHost(v))
            {
                hosts++;
                w.Text("h");
                hash.AppendData(HostDigest(v));
            }
        }

        w.Int(hosts);
        w.Int(o.Instances.IsDefault ? -1 : o.Instances.Length);
        foreach (DocumentInstance i in o.Instances.IsDefault ? [] : o.Instances)
        {
            Affine34 t = i.Transform;
            foreach (double x in (ReadOnlySpan<double>)[t.A00, t.A01, t.A02, t.A10, t.A11, t.A12, t.A20, t.A21, t.A22])
            {
                w.Double(x);
            }
        }

        w.Text("d");
        w.Text(d.Key.ToString("D"));
        w.Int((int)d.Source.Kind);
        w.Text(d.Source.Content);
        w.Int((int)d.Placement.Kind);
        if (d.Placement.Projection is { } p)
        {
            foreach (double x in (ReadOnlySpan<double>)[p.Centre.X, p.Centre.Y, p.Centre.Z, p.Dir.X, p.Dir.Y, p.Dir.Z, p.Up.X, p.Up.Y, p.Up.Z, p.EyeDistance,
                p.L00, p.L01, p.L10, p.L11, p.OffX, p.OffY])
            {
                w.Double(x);
            }

            w.Int(p.Perspective ? 1 : 0);
        }
        else
        {
            w.Int(-1);
        }

        w.Int(d.Groups.IsDefault ? -1 : d.Groups.Length);
        for (int g = 0; g < (d.Groups.IsDefault ? 0 : d.Groups.Length); g++)
        {
            DecalGroup group = d.Groups[g];
            w.Double(group.Scale);
            w.Text(group.Effect);
            w.Int(group.Filament); // 派生零件的起始配置带 extruder
            w.Int(DecalGroups.KeyOf(d, g));
            w.Int(group.Polygons.IsDefault ? -1 : group.Polygons.Length);
            foreach (DecalPolygon poly in group.Polygons.IsDefault ? [] : group.Polygons)
            {
                w.Ring(poly.Contour);
                w.Int(poly.Holes.IsDefault ? -1 : poly.Holes.Length);
                foreach (System.Collections.Immutable.ImmutableArray<Point2> hole in poly.Holes.IsDefault ? [] : poly.Holes)
                {
                    w.Ring(hole);
                }
            }
        }

        w.Int(d.Params.Count);
        foreach (KeyValuePair<string, string> kv in d.Params)
        {
            w.Text(kv.Key);
            w.Text(kv.Value);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>宿主零件的原始位摘要（类型、坐标与三角形下标的原始字节、变换 12 个 binary64 的原始位），按零件实例记忆。</summary>
    private static byte[] HostDigest(DocumentVolume v)
    {
        if (HostDigests.TryGetValue(v, out byte[]? memo))
        {
            return memo;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var w = new Writer(hash);
        w.Int((int)v.Type);
        w.Int(v.Mesh.CoordinatesMm.Length);
        hash.AppendData(MemoryMarshal.AsBytes(v.Mesh.CoordinatesMm.AsSpan()));
        w.Int(v.Mesh.Triangles.Length);
        hash.AppendData(MemoryMarshal.AsBytes(v.Mesh.Triangles.AsSpan()));
        Affine34 a = v.Transform;
        foreach (double x in (ReadOnlySpan<double>)[a.A00, a.A01, a.A02, a.A03, a.A10, a.A11, a.A12, a.A13, a.A20, a.A21, a.A22, a.A23])
        {
            w.Double(x);
        }

        byte[] digest = hash.GetHashAndReset();
        HostDigests.AddOrUpdate(v, digest);
        return digest;
    }

    private readonly struct Writer(IncrementalHash hash)
    {
        public void Int(long value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(b, value);
            hash.AppendData(b);
        }

        public void Double(double value) => Int(BitConverter.DoubleToInt64Bits(value));

        public void Text(string? s)
        {
            if (s is null)
            {
                Int(-1);
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(s);
            Int(bytes.Length);
            hash.AppendData(bytes);
        }

        public void Ring(System.Collections.Immutable.ImmutableArray<Point2> ring)
        {
            Int(ring.IsDefault ? -1 : ring.Length);
            foreach (Point2 p in ring.IsDefault ? [] : ring)
            {
                Int(p.X);
                Int(p.Y);
            }
        }
    }
}
