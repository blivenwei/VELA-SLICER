using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 子模型条目 <c>3D/Objects/object_N.model</c> 的压缩字节缓存（D-PERF-010 4.2），只用于引擎自读的包（<see cref="PackageUse.EngineOnly"/>）。
/// 那种包的部件编号取部件自身的 ID（4.1），子模型内容只取决于物体各部件的网格、逐三角形涂色与部件 ID，不含矩阵或物体序号；
/// 移动、旋转、删别的物体后再写出时命中，省去 XML 生成与压缩，压缩后的 deflate 原始流原样写进新包。
/// 键：各部件网格、涂色数组、其他涂色表的引用（会话状态不可变：建出后不再改，引用相同即内容相同）、部件编号与压缩级别。
/// 进程内"最近使用"表，按压缩后字节总量限额；超过限额一半的单个条目不缓存（照常直接流式写出，不整段进内存）。
/// </summary>
internal static class SubModelCache
{
    internal const long Budget = 512L * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly Dictionary<Key, LinkedListNode<(Key Key, Entry Entry)>> Index = [];
    private static readonly LinkedList<(Key Key, Entry Entry)> Order = new();
    private static readonly Dictionary<Key, System.Threading.Tasks.TaskCompletionSource> Pending = [];
    private static long held;

    /// <summary>命中次数（测试用）。</summary>
    internal static long Hits { get; private set; }

    internal static Key KeyOf(DocumentObject o, int[] volumeIds, CompressionLevel level)
    {
        var refs = new object?[o.Volumes.Length * 3];
        for (int k = 0; k < o.Volumes.Length; k++)
        {
            DocumentVolume v = o.Volumes[k];
            refs[k * 3] = v.Mesh;
            refs[(k * 3) + 1] = v.PaintColor.IsDefault ? null : ImmutableCollectionsMarshal.AsArray(v.PaintColor);
            refs[(k * 3) + 2] = v.OtherPaint;
        }

        return new Key(refs, (int[])volumeIds.Clone(), level);
    }

    /// <summary>
    /// 查缓存；不命中时若别的写出正在生成同一条目（D-PERF-010 第 4 期：后台切片检查的暂存写出与剪贴板快照同时写同一网格），等它写完再查，不重复生成。
    /// 返回 false 时 <paramref name="claim"/> 为本次认领，调用方生成后（不论成败）必须 <see cref="Release"/>。
    /// </summary>
    internal static bool TryGetOrClaim(Key key, System.Threading.CancellationToken cancel, out Entry entry, out Claim? claim)
    {
        while (true)
        {
            System.Threading.Tasks.Task pending;
            lock (Gate)
            {
                if (TryGet(key, out entry))
                {
                    claim = null;
                    return true;
                }

                if (!Pending.TryGetValue(key, out System.Threading.Tasks.TaskCompletionSource? other))
                {
                    var mine = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                    Pending[key] = mine;
                    claim = new Claim(key, mine);
                    return false;
                }

                pending = other.Task;
            }

            // 对方写完（成功记入、取消或放弃缓存）后再查一次；放弃时由本方认领、照常生成。
            pending.Wait(cancel);
        }
    }

    /// <summary>撤销 <see cref="TryGetOrClaim"/> 的认领并唤醒等它的写出（条目已 <see cref="Put"/> 或放弃）。</summary>
    internal static void Release(Claim? claim)
    {
        if (claim is null)
        {
            return;
        }

        lock (Gate)
        {
            if (Pending.TryGetValue(claim.Key, out System.Threading.Tasks.TaskCompletionSource? current) && ReferenceEquals(current, claim.Source))
            {
                Pending.Remove(claim.Key);
            }
        }

        claim.Source.TrySetResult();
    }

    /// <summary><see cref="TryGetOrClaim"/> 的认领：键与等它的写出所等的任务。</summary>
    internal sealed record Claim(Key Key, System.Threading.Tasks.TaskCompletionSource Source);

    internal static bool TryGet(Key key, out Entry entry)
    {
        lock (Gate)
        {
            if (Index.TryGetValue(key, out LinkedListNode<(Key Key, Entry Entry)>? node))
            {
                Order.Remove(node);
                Order.AddFirst(node);
                entry = node.Value.Entry;
                Hits++;
                return true;
            }
        }

        entry = null!;
        return false;
    }

    internal static void Put(Key key, Entry entry)
    {
        if (entry.CompressedLength > Budget / 2)
        {
            return;
        }

        lock (Gate)
        {
            if (Index.ContainsKey(key))
            {
                return;
            }

            Index[key] = Order.AddFirst((key, entry));
            held += entry.CompressedLength;
            while (held > Budget && Order.Last is { } last)
            {
                Order.RemoveLast();
                Index.Remove(last.Value.Key);
                held -= last.Value.Entry.CompressedLength;
            }
        }
    }

    /// <summary>清空（测试用）。</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            Index.Clear();
            Order.Clear();
            held = 0;
            Hits = 0;
        }
    }

    /// <summary>
    /// 一个已压缩的子模型：deflate 原始流（按块，末块只用前 <paramref name="LastChunkLength"/> 字节）、CRC-32、未压缩长度与其 SHA-256（包封印用）。
    /// </summary>
    internal sealed record Entry(IReadOnlyList<byte[]> Chunks, int LastChunkLength, long CompressedLength, uint Crc, long Length, byte[] Sha256);

    /// <summary>引用相等的键：各部件的网格、涂色数组、其他涂色表按引用比，部件编号与压缩级别按值比。</summary>
    internal sealed class Key(object?[] refs, int[] volumeIds, CompressionLevel level) : IEquatable<Key>
    {
        private readonly int hash = Hash(refs, volumeIds, level);

        public bool Equals(Key? other)
        {
            if (other is null || other.hash != hash || other.level != level || other.refs.Length != refs.Length || !other.volumeIds.AsSpan().SequenceEqual(volumeIds))
            {
                return false;
            }

            for (int i = 0; i < refs.Length; i++)
            {
                if (!ReferenceEquals(refs[i], other.refs[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as Key);

        public override int GetHashCode() => hash;

        private static int Hash(object?[] refs, int[] ids, CompressionLevel level)
        {
            // 只在进程内的表里用（不进输出）：引用的进程内哈希、部件编号与压缩级别的简单组合。
            unchecked
            {
                int h = (int)level;
                foreach (object? r in refs)
                {
                    h = (h * 31) + (r is null ? 0 : RuntimeHelpers.GetHashCode(r));
                }

                foreach (int id in ids)
                {
                    h = (h * 31) + id;
                }

                return h;
            }
        }

        private readonly object?[] refs = refs;
        private readonly int[] volumeIds = volumeIds;
        private readonly CompressionLevel level = level;
    }
}
