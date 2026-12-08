using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 子模型条目 <c>3D/Objects/object_N.model</c> 的字节缓存。子模型只取决于物体各部件的网格、逐三角形涂色串、
/// 部件编号与物体序号，不含任何矩阵；移动、旋转、缩放、落床后再写出时命中，省去 XML 生成。键全用引用（会话状态不可变：网格与涂色数组建出后不再改），
/// 引用相同即内容相同。进程内"最近使用"表，按字节总量限额；超过限额一半的单个条目不缓存。
/// </summary>
internal static class SubModelCache
{
    internal const long Budget = 256L * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly Dictionary<Key, LinkedListNode<(Key Key, byte[] Bytes)>> Index = [];
    private static readonly LinkedList<(Key Key, byte[] Bytes)> Order = new();
    private static long held;

    /// <summary>命中次数（测试用）。</summary>
    internal static long Hits { get; private set; }

    internal static Key KeyOf(DocumentObject o, int[] volumeIds, int ordinal)
    {
        var refs = new object?[o.Volumes.Length * 3];
        for (int k = 0; k < o.Volumes.Length; k++)
        {
            DocumentVolume v = o.Volumes[k];
            refs[k * 3] = v.Mesh;
            refs[(k * 3) + 1] = v.PaintColor.IsDefault ? null : ImmutableCollectionsMarshal.AsArray(v.PaintColor);
            refs[(k * 3) + 2] = v.OtherPaint;
        }

        return new Key(refs, (int[])volumeIds.Clone(), ordinal);
    }

    internal static bool TryGet(Key key, out byte[] bytes)
    {
        lock (Gate)
        {
            if (Index.TryGetValue(key, out LinkedListNode<(Key Key, byte[] Bytes)>? node))
            {
                Order.Remove(node);
                Order.AddFirst(node);
                bytes = node.Value.Bytes;
                Hits++;
                return true;
            }
        }

        bytes = [];
        return false;
    }

    internal static void Put(Key key, byte[] bytes)
    {
        if (bytes.LongLength > Budget / 2)
        {
            return;
        }

        lock (Gate)
        {
            if (Index.ContainsKey(key))
            {
                return;
            }

            Index[key] = Order.AddFirst((key, bytes));
            held += bytes.LongLength;
            while (held > Budget && Order.Last is { } last)
            {
                Order.RemoveLast();
                Index.Remove(last.Value.Key);
                held -= last.Value.Bytes.LongLength;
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

    /// <summary>引用相等的键：各部件的网格、涂色数组、其他涂色表按引用比，编号与序号按值比。</summary>
    internal sealed class Key(object?[] refs, int[] volumeIds, int ordinal) : IEquatable<Key>
    {
        private readonly int hash = Hash(refs, volumeIds, ordinal);

        public bool Equals(Key? other)
        {
            if (other is null || other.hash != hash || other.ordinal != ordinal || other.refs.Length != refs.Length || other.volumeIds.Length != volumeIds.Length)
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

            return volumeIds.AsSpan().SequenceEqual(other.volumeIds);
        }

        public override bool Equals(object? obj) => Equals(obj as Key);

        public override int GetHashCode() => hash;

        private static int Hash(object?[] refs, int[] ids, int ordinal)
        {
            // 只在进程内的表里用（不进输出）：引用的进程内哈希与编号的简单组合。
            unchecked
            {
                int h = ordinal;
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
        private readonly int ordinal = ordinal;
    }
}
