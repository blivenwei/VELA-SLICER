using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Mdl;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>一个零件按涂色状态分出的严格面片（顶点共用一个池，下标为池序号；每个状态三角形按 3 个下标一组）。</summary>
internal sealed record PaintStrictSet(PaintPoint[] Vertices, int[][] TrianglesByState)
{
    /// <summary>各叶三个顶点在 <see cref="Vertices"/> 中的下标（每叶 3 个，按叶次序；只有前 <see cref="LeafCount"/> 叶有效）。</summary>
    internal int[] LeafIds { get; init; } = [];

    /// <summary>各叶的状态（按叶次序；只有前 <see cref="LeafCount"/> 项有效）。</summary>
    internal int[] LeafStates { get; init; } = [];

    internal int LeafCount { get; init; }

    /// <summary>各叶顶点与其池中顶点逐位相同（池按 <see cref="PaintPoint"/> 相等合并，+0 与 −0 相等）：为真时叶三角形可以直接读池中顶点，与按叶自己的顶点算逐位相同。</summary>
    internal bool LeafExact { get; init; }
}

/// <summary>
/// 严格面片〔Lix TriangleSelector.cpp <c>get_facets_strict</c>〕：每个状态取该状态的叶三角形，叶的边上若有相邻叶细分出的点（T 形接点），把叶拆开使相邻三角形在这些点上共用顶点，面片因此在拓扑上连通。
/// 本引擎按文件坐标精确相等合并顶点（两侧细分同一条边得到的中点逐位相同），T 形接点按"边中点在池中"逐级查找；带接点的叶以其重心为公共顶点扇形拆分（原版按接点个数分 2 ~ 4 块递归拆），几何相同，不影响投影的环。
/// 顶点池为开放寻址的下标表（避免 <c>Dictionary&lt;PaintPoint, int&gt;</c> 在猫头鹰工程 1842 万顶点下约 1 GB 的开销；相等与散列同 <see cref="PaintPoint"/>，下标按首次出现的次序分配）。
/// </summary>
internal static class PaintStrict
{
    /// <summary>T 形接点拆分并行时每块的叶数。</summary>
    private const int JointChunk = 1 << 16;

    public static PaintStrictSet Build(List<PaintFacet> leaves, int states)
    {
        ArgumentNullException.ThrowIfNull(leaves);
        return Build(leaves.Count, visit =>
        {
            foreach (PaintFacet f in leaves)
            {
                visit(f);
            }
        }, states);
    }

    /// <summary>按叶次序由 <paramref name="source"/> 逐个交来的叶建严格面片，不要整张叶表；<paramref name="capacity"/> 为预计叶数（只作初始容量）。顶点池串行建；T 形接点拆分分三遍：
    /// 按叶块并行数出各块各状态的下标数与要加重心的叶 → 按叶次序串行加重心 → 按块并行写进各状态数组。接点只认叶顶点，重心插入不改已有点的号，故两遍找到的接点相同，结果与 <see cref="BuildSerial"/> 逐项相同。
    /// <paramref name="jointChunk"/> 为每块叶数（测试用小块覆盖跨块）。</summary>
    internal static PaintStrictSet Build(int capacity, Action<Action<PaintFacet>> source, int states, int maxParallel = 1, int jointChunk = JointChunk)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(jointChunk, 1);
        capacity = Math.Max(capacity, 1);
        var pool = new PointPool(capacity);
        var leafIds = new int[3 * capacity];
        var leafStates = new int[capacity];
        int count = 0;
        source(f =>
        {
            if (count == leafStates.Length)
            {
                int grown = (int)Math.Min((long)leafStates.Length * 2, Array.MaxLength / 3);
                Array.Resize(ref leafStates, grown);
                Array.Resize(ref leafIds, 3 * grown);
            }

            leafIds[3 * count] = pool.Id(f.A, true);
            leafIds[(3 * count) + 1] = pool.Id(f.B, true);
            leafIds[(3 * count) + 2] = pool.Id(f.C, true);
            leafStates[count] = f.State;
            count++;
        });

        int leafVertices = pool.Count; // 接点只在叶顶点中找，不含后加的重心
        int chunks = (int)(((long)count + jointChunk - 1) / jointChunk);
        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel };

        // 1. 各块各状态输出的下标数、要加重心的叶（块内叶次序）。
        var counts = new long[chunks * states];
        var fans = new int[chunks][];
        Parallel.For(0, chunks, options, c =>
        {
            var boundary = new List<int>();
            var fanLeaves = new List<int>();
            for (int i = c * jointChunk, end = (int)Math.Min(count, ((long)c + 1) * jointChunk); i < end; i++)
            {
                int s = leafStates[i];
                if (s < 0 || s >= states)
                {
                    continue;
                }

                Boundary(leafIds, i, pool, leafVertices, boundary);
                counts[(c * states) + s] += boundary.Count == 3 ? 3 : 3L * boundary.Count; // 无接点的叶 3 个下标，扇形拆分每段 3 个
                if (boundary.Count != 3)
                {
                    fanLeaves.Add(i);
                }
            }

            fans[c] = [.. fanLeaves];
        });

        // 2. 重心按叶次序串行加入池（与逐叶串行时插入的次序相同，编号相同）。
        var centres = new int[chunks][];
        for (int c = 0; c < chunks; c++)
        {
            int[] f = fans[c];
            var ids = new int[f.Length];
            for (int k = 0; k < f.Length; k++)
            {
                int i = f[k];
                PaintPoint pa = pool[leafIds[3 * i]], pb = pool[leafIds[(3 * i) + 1]], pc = pool[leafIds[(3 * i) + 2]];
                ids[k] = pool.Id(new PaintPoint((pa.X + pb.X + pc.X) / 3, (pa.Y + pb.Y + pc.Y) / 3, (pa.Z + pb.Z + pc.Z) / 3), false);
            }

            centres[c] = ids;
            fans[c] = [];
        }

        // 3. 各块在各状态数组中的起点（块次序），各块再找一次接点直接写入。
        var starts = new int[chunks * states];
        var tris = new int[states][];
        for (int s = 0; s < states; s++)
        {
            long total = 0;
            for (int c = 0; c < chunks; c++)
            {
                starts[(c * states) + s] = (int)total;
                total += counts[(c * states) + s];
                if (total > Array.MaxLength)
                {
                    throw new InvalidOperationException("internal error: paint strict facets too large");
                }
            }

            tris[s] = total == 0 ? [] : new int[total];
        }

        Parallel.For(0, chunks, options, c =>
        {
            var boundary = new List<int>();
            var at = new int[states];
            for (int s = 0; s < states; s++)
            {
                at[s] = starts[(c * states) + s];
            }

            int[] ids = centres[c];
            int fan = 0;
            for (int i = c * jointChunk, end = (int)Math.Min(count, ((long)c + 1) * jointChunk); i < end; i++)
            {
                int s = leafStates[i];
                if (s < 0 || s >= states)
                {
                    continue;
                }

                Boundary(leafIds, i, pool, leafVertices, boundary);
                int[] output = tris[s];
                int p = at[s];
                if (boundary.Count == 3)
                {
                    output[p] = boundary[0];
                    output[p + 1] = boundary[1];
                    output[p + 2] = boundary[2];
                    at[s] = p + 3;
                    continue;
                }

                int centre = ids[fan++];
                for (int k = 0; k < boundary.Count; k++)
                {
                    output[p++] = centre;
                    output[p++] = boundary[k];
                    output[p++] = boundary[(k + 1) % boundary.Count];
                }

                at[s] = p;
            }
        });

        return new PaintStrictSet(pool.ToArray(), tris) { LeafIds = leafIds, LeafStates = leafStates, LeafCount = count, LeafExact = pool.Exact };
    }

    /// <summary>叶 <paramref name="i"/> 的边界：a、(a, b) 上的接点、b、(b, c) 上的接点、c、(c, a) 上的接点（同 <see cref="BuildSerial"/>）。只读池。</summary>
    private static void Boundary(int[] leafIds, int i, PointPool pool, int leafVertices, List<int> boundary)
    {
        int a = leafIds[3 * i], b = leafIds[(3 * i) + 1], c = leafIds[(3 * i) + 2];
        boundary.Clear();
        boundary.Add(a);
        AddJoints(a, b, pool, leafVertices, boundary);
        boundary.Add(b);
        AddJoints(b, c, pool, leafVertices, boundary);
        boundary.Add(c);
        AddJoints(c, a, pool, leafVertices, boundary);
    }

    /// <summary><see cref="Build(int, Action{Action{PaintFacet}}, int, int, int)"/> 的原串行实现（逐叶找接点、加重心、追加），只供测试逐项比对。</summary>
    internal static PaintStrictSet BuildSerial(int capacity, Action<Action<PaintFacet>> source, int states)
    {
        ArgumentNullException.ThrowIfNull(source);
        capacity = Math.Max(capacity, 1);
        var pool = new PointPool(capacity);
        var leafIds = new int[3 * capacity];
        var leafStates = new int[capacity];
        int count = 0;
        source(f =>
        {
            if (count == leafStates.Length)
            {
                int grown = (int)Math.Min((long)leafStates.Length * 2, Array.MaxLength / 3);
                Array.Resize(ref leafStates, grown);
                Array.Resize(ref leafIds, 3 * grown);
            }

            leafIds[3 * count] = pool.Id(f.A, true);
            leafIds[(3 * count) + 1] = pool.Id(f.B, true);
            leafIds[(3 * count) + 2] = pool.Id(f.C, true);
            leafStates[count] = f.State;
            count++;
        });

        int leafVertices = pool.Count; // 接点只在叶顶点中找，不含后加的重心
        var byState = new List<int>?[states];
        var boundary = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int s = leafStates[i];
            if (s < 0 || s >= states)
            {
                continue;
            }

            List<int> output = byState[s] ??= [];
            int a = leafIds[3 * i], b = leafIds[(3 * i) + 1], c = leafIds[(3 * i) + 2];
            boundary.Clear();
            boundary.Add(a);
            AddJoints(a, b, pool, leafVertices, boundary);
            boundary.Add(b);
            AddJoints(b, c, pool, leafVertices, boundary);
            boundary.Add(c);
            AddJoints(c, a, pool, leafVertices, boundary);
            if (boundary.Count == 3)
            {
                output.Add(a);
                output.Add(b);
                output.Add(c);
                continue;
            }

            PaintPoint pa = pool[a], pb = pool[b], pc = pool[c];
            int centre = pool.Id(new PaintPoint((pa.X + pb.X + pc.X) / 3, (pa.Y + pb.Y + pc.Y) / 3, (pa.Z + pb.Z + pc.Z) / 3), false);
            for (int k = 0; k < boundary.Count; k++)
            {
                output.Add(centre);
                output.Add(boundary[k]);
                output.Add(boundary[(k + 1) % boundary.Count]);
            }
        }

        var tris = new int[states][];
        for (int s = 0; s < states; s++)
        {
            tris[s] = byState[s] is { } l ? [.. l] : [];
            byState[s] = null; // 逐个状态放掉增长中的表，不与全部定长数组同时在
        }

        return new PaintStrictSet(pool.ToArray(), tris) { LeafIds = leafIds, LeafStates = leafStates, LeafCount = count, LeafExact = pool.Exact };
    }

    /// <summary>边 (a, b) 上的接点，按 a → b 次序追加：中点在池中则先补 (a, 中点) 上的，再补中点，再补 (中点, b) 上的〔<c>triangle_midpoint</c> 逐级〕。</summary>
    private static void AddJoints(int a, int b, PointPool pool, int leafVertices, List<int> output)
    {
        if (!pool.TryGet(PaintPoint.Mid(pool[a], pool[b]), out int m) || m >= leafVertices || m == a || m == b)
        {
            return;
        }

        AddJoints(a, m, pool, leafVertices, output);
        output.Add(m);
        AddJoints(m, b, pool, leafVertices, output);
    }

    /// <summary>顶点池：点按首次出现的次序编号，开放寻址（线性探查）的表只存下标 + 1；相等与散列取 <see cref="PaintPoint"/> 自身的，
    /// 合并与编号与原 <c>Dictionary&lt;PaintPoint, int&gt;</c> 相同。</summary>
    private sealed class PointPool
    {
        private PaintPoint[] _points;
        private int[] _table;
        private int _shift;
        private int _count;

        public PointPool(int capacity)
        {
            _points = new PaintPoint[Math.Max(16, capacity)];
            int bits = 5;
            while ((1L << bits) < 2L * capacity && bits < 30)
            {
                bits++;
            }

            _table = new int[1 << bits];
            _shift = 32 - bits;
        }

        public int Count => _count;

        /// <summary>按相等查到的点都与查找的点逐位相同（见 <see cref="PaintStrictSet.LeafExact"/>）；只记 <c>checkBits</c> 的查找。</summary>
        public bool Exact { get; private set; } = true;

        public PaintPoint this[int i] => _points[i];

        public bool TryGet(PaintPoint p, out int id)
        {
            int mask = _table.Length - 1;
            int slot = Slot(p.GetHashCode());
            while (true)
            {
                int e = _table[slot];
                if (e == 0)
                {
                    id = -1;
                    return false;
                }

                if (_points[e - 1].Equals(p))
                {
                    id = e - 1;
                    return true;
                }

                slot = (slot + 1) & mask;
            }
        }

        public int Id(PaintPoint p, bool checkBits)
        {
            int mask = _table.Length - 1;
            int slot = Slot(p.GetHashCode());
            while (true)
            {
                int e = _table[slot];
                if (e == 0)
                {
                    break;
                }

                if (_points[e - 1].Equals(p))
                {
                    if (checkBits && !SameBits(_points[e - 1], p))
                    {
                        Exact = false;
                    }

                    return e - 1;
                }

                slot = (slot + 1) & mask;
            }

            if (_count == _points.Length)
            {
                Array.Resize(ref _points, (int)Math.Min((long)_points.Length * 2, Array.MaxLength));
            }

            int id = _count++;
            _points[id] = p;
            _table[slot] = id + 1;
            if (2L * _count > _table.Length && _shift > 2)
            {
                Grow();
            }
            else if (_count >= _table.Length - 1)
            {
                throw new InvalidOperationException("internal error: paint vertex pool too large"); // 表已到最大仍将满（约 10 亿个不同顶点）
            }

            return id;
        }

        public PaintPoint[] ToArray() => _points.AsSpan(0, _count).ToArray();

        private int Slot(int hash) => (int)(((uint)hash * 0x9E3779B1u) >> _shift);

        private void Grow()
        {
            _table = new int[_table.Length * 2];
            _shift--;
            int mask = _table.Length - 1;
            for (int i = 0; i < _count; i++)
            {
                int slot = Slot(_points[i].GetHashCode());
                while (_table[slot] != 0)
                {
                    slot = (slot + 1) & mask;
                }

                _table[slot] = i + 1;
            }
        }

        private static bool SameBits(PaintPoint a, PaintPoint b) =>
            BitConverter.DoubleToInt64Bits(a.X) == BitConverter.DoubleToInt64Bits(b.X)
            && BitConverter.DoubleToInt64Bits(a.Y) == BitConverter.DoubleToInt64Bits(b.Y)
            && BitConverter.DoubleToInt64Bits(a.Z) == BitConverter.DoubleToInt64Bits(b.Z);
    }
}
